namespace GitlabNotifier.Data.Entities;

public sealed class NotifierSettingsEntity
{
    public const int DefaultId = 1;

    public int Id { get; set; } = DefaultId;
    public int NotificationDurationSeconds { get; set; } = 10;
    public int? NotificationDisplayLimit { get; set; }
    public int NotificationReminderIntervalSeconds { get; set; } = 30;
    public int PollIntervalSeconds { get; set; } = 10;
    public bool IgnoreOwnActions { get; set; }
    public string GitlabUrl { get; set; } = string.Empty;
    public string? ApiKeyGitlabUrl { get; set; }
    public byte[]? ProtectedApiKey { get; set; }
}
