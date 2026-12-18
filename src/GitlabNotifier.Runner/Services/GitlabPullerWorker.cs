using System.Threading.Channels;
using GitlabNotifier.Data;
using GitlabNotifier.Runner.Api;
using GitlabNotifier.Runner.Configuration;
using GitlabNotifier.Runner.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Refit;

namespace GitlabNotifier.Runner.Services;

public sealed class GitlabPullerWorker(
    IServiceScopeFactory serviceScopeFactory,
    IHttpClientFactory httpClientFactory,
    GitlabMergeRequestNotificationService notificationService,
    ILogger<GitlabPullerWorker> logger)
    : IHostedService
{
    private readonly object _sessionLock = new();
    private CancellationTokenSource? _sessionCancellation;
    private Task _session = Task.CompletedTask;
    private bool _shuttingDown;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Pause()
    {
        lock (_sessionLock)
        {
            CancelSession();
        }
    }

    public void Resume(NotifierSettings settings)
    {
        lock (_sessionLock)
        {
            if (_shuttingDown || _sessionCancellation is not null)
            {
                return;
            }

            var previousSession = _session;
            var cancellation = new CancellationTokenSource();
            _sessionCancellation = cancellation;
            _session = Task.Run(async () =>
            {
                await previousSession;
                await RunSessionAsync(settings, cancellation.Token);
            });
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_sessionLock)
        {
            _shuttingDown = true;
            CancelSession();
            return _session.WaitAsync(cancellationToken);
        }
    }

    private void CancelSession()
    {
        if (_sessionCancellation is not { } cancellation)
        {
            return;
        }

        var cancelling = cancellation.CancelAsync();
        _session = FinishSessionAsync(_session, cancellation, cancelling);
        _sessionCancellation = null;
    }

    private static async Task FinishSessionAsync(Task session, CancellationTokenSource cancellation, Task cancelling)
    {
        using (cancellation)
        {
            await Task.WhenAll(session, cancelling);
        }
    }

    private async Task RunSessionAsync(NotifierSettings settings, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });

        try
        {
            await Task.WhenAll(
                notificationService.RunAsync(settings, changes.Reader, cancellationToken),
                PollAsync(settings, changes.Writer, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task PollAsync(NotifierSettings settings, ChannelWriter<bool> changes, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await PullAndUpdateCacheAsync(settings, changes, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(settings.PollIntervalSeconds), cancellationToken);
        }
    }

    private async Task PullAndUpdateCacheAsync(
        NotifierSettings settings, ChannelWriter<bool> changes, CancellationToken cancellationToken)
    {
        var gitlabUrl = settings.GitlabUrl;
        var startedAt = DateTimeOffset.UtcNow;

        try
        {
            logger.LogInformation("Starting GitLab runner poll iteration at {StartedAt}.", startedAt);

            using var scope = serviceScopeFactory.CreateScope();
            var apiKey = await scope.ServiceProvider.GetRequiredService<SettingsStore>().ReadApiKeyAsync(gitlabUrl, cancellationToken);
            using var httpClient = httpClientFactory.CreateClient("GitLab");
            httpClient.BaseAddress = new Uri(gitlabUrl, UriKind.Absolute);
            httpClient.DefaultRequestHeaders.Add("PRIVATE-TOKEN", apiKey);
            var gitlabDataPuller = new GitlabDataPuller(
                RestService.For<IGitlabApiClient>(httpClient),
                scope.ServiceProvider.GetRequiredService<GitlabNotifierDbContext>(),
                scope.ServiceProvider.GetRequiredService<ILogger<GitlabDataPuller>>());
            var cacheUpdater = scope.ServiceProvider.GetRequiredService<GitlabMergeRequestCacheUpdater>();

            logger.LogInformation("Pulling merge request data from GitLab.");
            var mergeRequests = await gitlabDataPuller.GetMergeRequestsForCurrentUserAsync(
                settings.IgnoreOwnActions, cancellationToken);

            logger.LogInformation(
                "Pulled merge request data. Assigned scope: {AssignedCount}; reviewer scope: {ReviewerCount}. Updating cache.",
                mergeRequests.AssignedToUser.Count,
                mergeRequests.ReviewerForUser.Count);

            var updateResult = await cacheUpdater.UpdateAsync(mergeRequests, settings.IgnoreOwnActions, cancellationToken);

            if (updateResult.HasChanges)
            {
                logger.LogInformation(
                    "GitLab MR cache changed. Added: {AddedCount}; updated: {UpdatedCount}; removed: {RemovedCount}; assigned to me: {AssignedCount}; unassigned from me: {UnassignedCount}; made reviewer: {ReviewerCount}; removed from review: {RemovedReviewerCount}; review requested on assigned MRs: {ReviewRequestedCount}; review re-requested: {ReviewReRequestedCount}; title changes: {TitleChangeCount}.",
                    updateResult.AddedCount,
                    updateResult.UpdatedCount,
                    updateResult.RemovedCount,
                    updateResult.AssignedToMeMergeRequests.Count,
                    updateResult.UnassignedFromMeMergeRequests.Count,
                    updateResult.ReviewerForMeMergeRequests.Count,
                    updateResult.RemovedFromReviewMergeRequests.Count,
                    updateResult.ReviewRequestedOnAssignedMergeRequests.Count,
                    updateResult.ReRequestedReviewMergeRequests.Count,
                    updateResult.TitleChanges.Count);

                changes.TryWrite(true);
            }
            else
            {
                logger.LogInformation("GitLab MR cache is already up to date.");
            }

            logger.LogInformation(
                "Finished GitLab runner poll iteration. Duration: {DurationMs} ms.",
                (DateTimeOffset.UtcNow - startedAt).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("GitLab runner poll iteration was cancelled.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "GitLab puller runner iteration failed.");
        }
    }
}
