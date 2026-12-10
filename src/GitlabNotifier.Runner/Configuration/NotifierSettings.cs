namespace GitlabNotifier.Runner.Configuration;

public sealed record NotifierSettings(
    int NotificationDurationSeconds,
    int? NotificationDisplayLimit,
    int NotificationReminderIntervalSeconds,
    int PollIntervalSeconds,
    bool HasApiKey);
