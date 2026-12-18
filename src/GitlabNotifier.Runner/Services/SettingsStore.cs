using GitlabNotifier.Data;
using GitlabNotifier.Data.Entities;
using GitlabNotifier.Runner.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;

namespace GitlabNotifier.Runner.Services;

public sealed class SettingsStore(GitlabNotifierDbContext dbContext, IConfiguration configuration)
{
    public async Task EnsureDefaultsAsync(CancellationToken cancellationToken)
    {
        var row = await dbContext.NotifierSettings.FindAsync([NotifierSettingsEntity.DefaultId], cancellationToken);
        if (row is not null && row.GitlabUrl.Length > 0)
        {
            return;
        }

        var hasConfiguredUrl = NotifierSettings.TryNormalizeGitlabUrl(configuration["Gitlab:Url"], out var configuredUrl);
        var settings = row ?? new NotifierSettingsEntity();
        settings.GitlabUrl = hasConfiguredUrl ? configuredUrl : "https://gitlab.com/";
        if (hasConfiguredUrl)
        {
            if (row is null && configuration["Gitlab:ApiKey"] is { } legacyApiKey && !string.IsNullOrWhiteSpace(legacyApiKey))
            {
                settings.ProtectedApiKey = await ProtectApiKeyAsync(legacyApiKey);
            }

            if (settings.ProtectedApiKey is not null)
            {
                settings.ApiKeyGitlabUrl = settings.GitlabUrl;
            }
        }

        if (row is null)
        {
            dbContext.NotifierSettings.Add(settings);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public Task<NotifierSettings> LoadAsync() => dbContext.NotifierSettings
        .Where(settings => settings.Id == NotifierSettingsEntity.DefaultId)
        .Select(settings => new NotifierSettings(
            settings.NotificationDurationSeconds,
            settings.NotificationDisplayLimit,
            settings.NotificationReminderIntervalSeconds,
            settings.PollIntervalSeconds,
            settings.ProtectedApiKey != null && settings.ApiKeyGitlabUrl == settings.GitlabUrl,
            settings.GitlabUrl,
            settings.IgnoreOwnActions))
        .SingleAsync();

    public async Task<NotifierSettings> SaveAsync(NotifierSettings settings, string? newApiKey)
    {
        var row = await dbContext.NotifierSettings.SingleAsync(row => row.Id == NotifierSettingsEntity.DefaultId);
        if (!string.IsNullOrWhiteSpace(newApiKey))
        {
            row.ProtectedApiKey = await ProtectApiKeyAsync(newApiKey);
            row.ApiKeyGitlabUrl = settings.GitlabUrl;
        }

        row.GitlabUrl = settings.GitlabUrl;
        row.NotificationDurationSeconds = settings.NotificationDurationSeconds;
        row.NotificationDisplayLimit = settings.NotificationDisplayLimit;
        row.NotificationReminderIntervalSeconds = settings.NotificationReminderIntervalSeconds;
        row.PollIntervalSeconds = settings.PollIntervalSeconds;
        row.IgnoreOwnActions = settings.IgnoreOwnActions;
        await dbContext.SaveChangesAsync();
        return settings with { HasApiKey = row.ProtectedApiKey is not null && row.ApiKeyGitlabUrl == row.GitlabUrl };
    }

    public async Task<string> ReadApiKeyAsync(string gitlabUrl, CancellationToken cancellationToken)
    {
        var protectedKey = await dbContext.NotifierSettings
            .Where(settings => settings.Id == NotifierSettingsEntity.DefaultId
                && settings.GitlabUrl == gitlabUrl && settings.ApiKeyGitlabUrl == gitlabUrl)
            .Select(settings => settings.ProtectedApiKey)
            .SingleOrDefaultAsync(cancellationToken);
        if (protectedKey is null)
        {
            throw new InvalidOperationException("GitLab API key must be saved in settings.");
        }

        var provider = new DataProtectionProvider();
        var decrypted = await provider.UnprotectAsync(CryptographicBuffer.CreateFromByteArray(protectedKey))
            .AsTask(cancellationToken);
        return CryptographicBuffer.ConvertBinaryToString(BinaryStringEncoding.Utf8, decrypted);
    }

    private static async Task<byte[]> ProtectApiKeyAsync(string apiKey)
    {
        var provider = new DataProtectionProvider("LOCAL=user");
        var encoded = CryptographicBuffer.ConvertStringToBinary(apiKey, BinaryStringEncoding.Utf8);
        var encrypted = await provider.ProtectAsync(encoded);
        CryptographicBuffer.CopyToByteArray(encrypted, out var protectedKey);
        return protectedKey;
    }
}
