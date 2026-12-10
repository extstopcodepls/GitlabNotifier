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
        if (await dbContext.NotifierSettings.AnyAsync(cancellationToken))
        {
            return;
        }

        var defaults = new NotifierSettingsEntity();
        var legacyApiKey = configuration["Gitlab:ApiKey"];
        if (!string.IsNullOrWhiteSpace(legacyApiKey))
        {
            defaults.ProtectedApiKey = await ProtectApiKeyAsync(legacyApiKey);
        }

        dbContext.NotifierSettings.Add(defaults);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public Task<NotifierSettings> LoadAsync() => dbContext.NotifierSettings
        .Where(settings => settings.Id == NotifierSettingsEntity.DefaultId)
        .Select(settings => new NotifierSettings(
            settings.NotificationDurationSeconds,
            settings.NotificationDisplayLimit,
            settings.NotificationReminderIntervalSeconds,
            settings.PollIntervalSeconds,
            settings.ProtectedApiKey != null))
        .SingleAsync();

    public async Task<NotifierSettings> SaveAsync(NotifierSettings settings, string? newApiKey)
    {
        var row = await dbContext.NotifierSettings.SingleAsync(row => row.Id == NotifierSettingsEntity.DefaultId);
        if (!string.IsNullOrWhiteSpace(newApiKey))
        {
            row.ProtectedApiKey = await ProtectApiKeyAsync(newApiKey);
        }

        row.NotificationDurationSeconds = settings.NotificationDurationSeconds;
        row.NotificationDisplayLimit = settings.NotificationDisplayLimit;
        row.NotificationReminderIntervalSeconds = settings.NotificationReminderIntervalSeconds;
        row.PollIntervalSeconds = settings.PollIntervalSeconds;
        await dbContext.SaveChangesAsync();
        return settings with { HasApiKey = row.ProtectedApiKey is not null };
    }

    public async Task<string> ReadApiKeyAsync(CancellationToken cancellationToken)
    {
        var protectedKey = await dbContext.NotifierSettings
            .Where(settings => settings.Id == NotifierSettingsEntity.DefaultId)
            .Select(settings => settings.ProtectedApiKey)
            .SingleAsync(cancellationToken);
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
