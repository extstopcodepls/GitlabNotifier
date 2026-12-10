using Avalonia.Controls;
using Avalonia.Interactivity;
using GitlabNotifier.Runner.Configuration;
using GitlabNotifier.Runner.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GitlabNotifier.Runner.Settings;

public sealed partial class SettingsWindow : Window
{
    private const int MaxIntervalSeconds = int.MaxValue / 1000;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SettingsWindow> _logger;
    private bool _saving;

    public SettingsWindow(
        NotifierSettings settings, bool monitoringRequested, IServiceScopeFactory scopeFactory, ILogger<SettingsWindow> logger)
    {
        InitializeComponent();
        _scopeFactory = scopeFactory;
        _logger = logger;
        SavedSettings = settings;
        MonitoringRequested = monitoringRequested;

        GitlabUrl.Text = settings.GitlabUrl;
        NotificationDuration.Text = settings.NotificationDurationSeconds.ToString();
        DisplayLimit.Text = (settings.NotificationDisplayLimit ?? 1).ToString();
        UnlimitedDisplays.IsChecked = settings.NotificationDisplayLimit is null;
        ReminderInterval.Text = settings.NotificationReminderIntervalSeconds.ToString();
        PollInterval.Text = settings.PollIntervalSeconds.ToString();
        RefreshApiKeyPlaceholder();
        RefreshMonitoringStatus();
    }

    public NotifierSettings SavedSettings { get; private set; }
    public bool MonitoringRequested { get; private set; }

    private void ToggleMonitoringClicked(object? sender, RoutedEventArgs e)
    {
        if (!MonitoringRequested && !SavedSettings.HasApiKey)
        {
            SaveStatus.Text = "Zapisz klucz API dla tej instancji, aby uruchomić monitorowanie.";
            ApiKey.Focus();
            return;
        }

        MonitoringRequested = !MonitoringRequested;
        RefreshMonitoringStatus();
    }

    private async void SaveClicked(object? sender, RoutedEventArgs e)
    {
        if (!NotifierSettings.TryNormalizeGitlabUrl(GitlabUrl.Text, out var gitlabUrl))
        {
            SaveStatus.Text = "Wpisz pełny adres instancji GitLaba, zaczynający się od https:// lub http://.";
            GitlabUrl.Focus();
            return;
        }

        var unlimited = UnlimitedDisplays.IsChecked == true;
        var displayLimit = 0;
        if (!TryReadPositiveInteger(NotificationDuration, MaxIntervalSeconds, out var duration)
            || (!unlimited && !TryReadPositiveInteger(DisplayLimit, int.MaxValue, out displayLimit))
            || !TryReadPositiveInteger(ReminderInterval, MaxIntervalSeconds, out var reminder)
            || !TryReadPositiveInteger(PollInterval, MaxIntervalSeconds, out var pollInterval))
        {
            return;
        }

        var apiKey = ApiKey.Text?.Trim();
        if (apiKey?.Any(char.IsWhiteSpace) == true)
        {
            SaveStatus.Text = "Klucz API nie może zawierać białych znaków.";
            ApiKey.Focus();
            return;
        }

        _saving = true;
        SaveButton.IsEnabled = false;
        ToggleMonitoring.IsEnabled = false;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var settingsStore = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            var instanceChanged = gitlabUrl != SavedSettings.GitlabUrl;
            SavedSettings = await settingsStore.SaveAsync(
                new NotifierSettings(duration, unlimited ? null : displayLimit, reminder, pollInterval, SavedSettings.HasApiKey, gitlabUrl),
                apiKey);
            GitlabUrl.Text = SavedSettings.GitlabUrl;
            ApiKey.Clear();
            RefreshApiKeyPlaceholder();
            if (!SavedSettings.HasApiKey)
            {
                MonitoringRequested = false;
                RefreshMonitoringStatus();
            }
            SaveStatus.Text = instanceChanged && !SavedSettings.HasApiKey
                ? "Ustawienia zostały zapisane. Dodaj klucz API dla tej instancji, aby uruchomić monitorowanie."
                : "Ustawienia zostały zapisane.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save notifier settings.");
            SaveStatus.Text = "Nie udało się zapisać ustawień. Spróbuj ponownie.";
        }
        finally
        {
            _saving = false;
            SaveButton.IsEnabled = true;
            ToggleMonitoring.IsEnabled = true;
        }
    }

    private bool TryReadPositiveInteger(TextBox input, int maximum, out int value)
    {
        if (int.TryParse(input.Text, out value) && value >= 1 && value <= maximum)
        {
            return true;
        }

        SaveStatus.Text = $"Wpisz liczbę całkowitą od 1 do {maximum:N0}.";
        input.Focus();
        return false;
    }

    private void RefreshApiKeyPlaceholder() =>
        ApiKey.PlaceholderText = SavedSettings.HasApiKey ? "**********" : "Wpisz klucz";

    private void RefreshMonitoringStatus()
    {
        ToggleMonitoring.Content = MonitoringRequested ? "Stop" : "Start";
        MonitoringStatus.Text = MonitoringRequested
            ? "Monitorowanie wznowi się po zamknięciu ustawień."
            : "Monitorowanie jest zatrzymane.";
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_saving && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            e.Cancel = true;
        }
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
