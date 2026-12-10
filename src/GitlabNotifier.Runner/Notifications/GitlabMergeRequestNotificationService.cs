using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Avalonia.Threading;
using GitlabNotifier.Data;
using GitlabNotifier.Data.Entities;
using GitlabNotifier.Runner.Configuration;
using GitlabNotifier.Runner.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GitlabNotifier.Runner.Notifications;

public sealed class GitlabMergeRequestNotificationService(
    IOptions<GitlabOptions> gitlabOptions,
    IServiceScopeFactory serviceScopeFactory,
    ILogger<GitlabMergeRequestNotificationService> logger)
{
    private NotificationWindow? _activeWindow;

    public void CloseActiveWindow() => _activeWindow?.Close();

    public async Task RunAsync(
        NotifierSettings settings, ChannelReader<bool> changes, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                changes.TryRead(out _);
                var (due, nextDisplayAt) = await GetDueNotificationsAsync(settings, cancellationToken);
                if (due.Count > 0)
                {
                    await ShowAsync(due, settings.NotificationDurationSeconds, cancellationToken);
                    continue;
                }

                if (nextDisplayAt is null)
                {
                    await changes.WaitToReadAsync(cancellationToken);
                }
                else
                {
                    var delay = nextDisplayAt.Value - DateTimeOffset.UtcNow;
                    if (delay > TimeSpan.Zero)
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        timeout.CancelAfter(delay);
                        try
                        {
                            await changes.WaitToReadAsync(timeout.Token);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            // A reminder has become due.
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "GitLab MR notification iteration failed.");
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
    }

    private async Task<(List<MergeRequestChangeInfo> Due, DateTimeOffset? NextDisplayAt)> GetDueNotificationsAsync(
        NotifierSettings settings, CancellationToken cancellationToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<GitlabNotifierDbContext>();
        var pending = await dbContext.MergeRequests
            .AsNoTracking()
            .Where(mergeRequest => mergeRequest.HasUnseenChanges)
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var due = new List<MergeRequestChangeInfo>();
        DateTimeOffset? nextDisplayAt = null;
        foreach (var mergeRequest in pending.OrderByDescending(row => row.UnseenChangedAt ?? row.LastSeenAt))
        {
            var isSameEvent = mergeRequest.DisplayedUnseenChangedAt == mergeRequest.UnseenChangedAt;
            if (isSameEvent && settings.NotificationDisplayLimit is int limit && mergeRequest.NotificationDisplayCount >= limit)
            {
                continue;
            }

            var dueAt = isSameEvent
                ? mergeRequest.LastNotificationDisplayedAt?.AddSeconds(settings.NotificationReminderIntervalSeconds)
                : null;
            if (dueAt > now)
            {
                if (nextDisplayAt is null || dueAt < nextDisplayAt)
                {
                    nextDisplayAt = dueAt;
                }
                continue;
            }

            due.Add(new MergeRequestChangeInfo
            {
                Id = mergeRequest.Id,
                Iid = mergeRequest.Iid,
                ProjectId = mergeRequest.ProjectId,
                Title = mergeRequest.Title,
                WebUrl = mergeRequest.WebUrl,
                HasUnseenReviewReRequest = mergeRequest.HasUnseenReviewReRequest,
                UnseenChangedAt = mergeRequest.UnseenChangedAt
            });
        }

        return (due, nextDisplayAt);
    }

    private async Task ShowAsync(
        IReadOnlyCollection<MergeRequestChangeInfo> due, int durationSeconds, CancellationToken cancellationToken)
    {
        var title = due.Count == 1
            ? "GitLab merge request changed"
            : "GitLab merge requests changed";

        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var displayedAt = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var acknowledged = false;
            var window = new NotificationWindow(
                title: title,
                mergeRequests: due,
                autoDismissAfter: TimeSpan.FromSeconds(durationSeconds),
                onActivated: mergeRequest =>
                {
                    acknowledged = true;
                    OpenMergeRequest(mergeRequest);
                },
                onDismissed: () => acknowledged = true);

            window.Closed += (_, _) =>
            {
                _activeWindow = null;
                closed.TrySetResult(acknowledged);
            };
            _activeWindow = window;
            window.Show();
            PlayNotificationSound();
            return DateTimeOffset.UtcNow;
        }, DispatcherPriority.Normal, cancellationToken);

        // A displayed notification still counts when the settings window pauses the session.
        try
        {
            await RecordDisplaysAsync(due, displayedAt);
        }
        finally
        {
            if (await closed.Task.WaitAsync(cancellationToken))
            {
                await MarkMergeRequestsSeenAsync(due);
            }
        }
    }

    private async Task RecordDisplaysAsync(
        IReadOnlyCollection<MergeRequestChangeInfo> displayedMergeRequests, DateTimeOffset displayedAt)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<GitlabNotifierDbContext>();
        await using var transaction = await dbContext.Database.BeginTransactionAsync();
        foreach (var displayed in displayedMergeRequests)
        {
            await FindUnseenEvent(dbContext, displayed).ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.NotificationDisplayCount, row =>
                    row.DisplayedUnseenChangedAt == displayed.UnseenChangedAt ? row.NotificationDisplayCount + 1 : 1)
                .SetProperty(row => row.DisplayedUnseenChangedAt, displayed.UnseenChangedAt)
                .SetProperty(row => row.LastNotificationDisplayedAt, displayedAt));
        }
        await transaction.CommitAsync();
    }

    private static IQueryable<MergeRequestEntity> FindUnseenEvent(
        GitlabNotifierDbContext dbContext, MergeRequestChangeInfo displayed) => dbContext.MergeRequests
        .Where(row => row.Id == displayed.Id && row.HasUnseenChanges && row.UnseenChangedAt == displayed.UnseenChangedAt);

    private void PlayNotificationSound()
    {
        const uint soundAsync = 0x0001;
        const uint soundAlias = 0x00010000;
        const uint soundSystem = 0x00200000;

        try
        {
            // Use the Windows notification sound scheme and System Sounds volume.
            // PlaySound falls back to the default system sound if the alias is unavailable.
            if (!PlaySound("Notification.Default", IntPtr.Zero, soundAsync | soundAlias | soundSystem))
            {
                logger.LogDebug("Windows notification sound could not be played.");
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to play the Windows notification sound.");
        }
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string sound, IntPtr module, uint flags);

    private async Task MarkMergeRequestsSeenAsync(IReadOnlyCollection<MergeRequestChangeInfo> displayedMergeRequests)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<GitlabNotifierDbContext>();
            var acknowledgedCount = 0;
            foreach (var displayed in displayedMergeRequests)
            {
                acknowledgedCount += await FindUnseenEvent(dbContext, displayed)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(mergeRequest => mergeRequest.HasUnseenChanges, false)
                        .SetProperty(mergeRequest => mergeRequest.HasUnseenReviewReRequest, false)
                        .SetProperty(mergeRequest => mergeRequest.UnseenChangedAt, (DateTimeOffset?)null));
            }

            logger.LogInformation(
                "Marked displayed GitLab MRs as seen from notification interaction. Count: {Count}.",
                acknowledgedCount);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to mark GitLab MRs as seen from notification interaction.");
        }
    }

    private void OpenMergeRequest(MergeRequestChangeInfo mergeRequest)
    {
        try
        {
            var url = string.IsNullOrWhiteSpace(mergeRequest.WebUrl)
                ? BuildMergeRequestsDashboardUrl(gitlabOptions.Value.Url)
                : mergeRequest.WebUrl;
            logger.LogInformation("Opening GitLab merge request from notification click. Url: {Url}", url);
            Process.Start(new ProcessStartInfo(url)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to open GitLab merge request {ProjectId}/{Iid}.", mergeRequest.ProjectId, mergeRequest.Iid);
        }
    }

    private static string BuildMergeRequestsDashboardUrl(string gitlabUrl)
    {
        var baseUri = new Uri(gitlabUrl.EndsWith("/", StringComparison.Ordinal)
            ? gitlabUrl
            : $"{gitlabUrl}/");

        return new Uri(baseUri, "dashboard/merge_requests").AbsoluteUri;
    }

}
