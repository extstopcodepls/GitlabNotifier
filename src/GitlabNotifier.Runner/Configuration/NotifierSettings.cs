namespace GitlabNotifier.Runner.Configuration;

public sealed record NotifierSettings(
    int NotificationDurationSeconds,
    int? NotificationDisplayLimit,
    int NotificationReminderIntervalSeconds,
    int PollIntervalSeconds,
    bool HasApiKey,
    string GitlabUrl,
    bool IgnoreOwnActions = false)
{
    public bool CanMonitor => HasApiKey && TryNormalizeGitlabUrl(GitlabUrl, out _);

    public static bool TryNormalizeGitlabUrl(string? input, out string url)
    {
        url = string.Empty;
        if (!Uri.TryCreate(input?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        url = uri.AbsoluteUri.TrimEnd('/') + "/";
        return true;
    }
}
