using System.Net.Http.Headers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using GitlabNotifier.Data;
using GitlabNotifier.Runner.Configuration;
using GitlabNotifier.Runner.Notifications;
using GitlabNotifier.Runner.Services;
using GitlabNotifier.Runner.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args) => AppMain(args);

    static void AppMain(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = File.Exists("appsettings.json") ? null : AppContext.BaseDirectory
        });

        builder.Logging.ClearProviders();
        builder.Logging.AddConfiguration(builder.Configuration.GetRequiredSection("Logging"));
        builder.Logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
        });

        builder.Services.AddDbContext<GitlabNotifierDbContext>(options =>
            options.UseSqlite(builder.Configuration.GetConnectionString("GitlabNotifier")
                ?? "Data Source=gitlab-notifier.db"));

        builder.Services.AddHttpClient("GitLab", httpClient =>
            httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json")))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        builder.Services.AddScoped<SettingsStore>();
        builder.Services.AddTransient<GitlabNotifierDatabaseInitializer>();
        builder.Services.AddTransient<GitlabMergeRequestCacheUpdater>();
        builder.Services.AddSingleton<GitlabMergeRequestNotificationService>();
        builder.Services.AddSingleton<GitlabPullerWorker>();
        builder.Services.AddHostedService(
            serviceProvider => serviceProvider.GetRequiredService<GitlabPullerWorker>());

        using var host = builder.Build();

        // Initialize the dispatcher on the main STA thread before any worker can use it.
        using var desktopLifetime = new ClassicDesktopStyleApplicationLifetime
        {
            Args = args,
            ShutdownMode = ShutdownMode.OnExplicitShutdown
        };
        AppBuilder.Configure<GitlabNotifier.Runner.App>()
            .UsePlatformDetect()
            .LogToTrace()
            .SetupWithLifetime(desktopLifetime);

        var uiDispatcher = Dispatcher.UIThread;
        var applicationLifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using var stoppingRegistration = applicationLifetime.ApplicationStopping.Register(() =>
            uiDispatcher.Post(() => desktopLifetime.Shutdown()));

        try
        {
            // Keep host startup off the UI synchronization context while preserving
            // the main thread for Avalonia's event loop.
            var settings = Task.Run(async () =>
            {
                using var scope = host.Services.CreateScope();
                var databaseInitializer = scope.ServiceProvider.GetRequiredService<GitlabNotifierDatabaseInitializer>();
                await databaseInitializer.EnsureInitializedAsync();
                var savedSettings = await scope.ServiceProvider.GetRequiredService<SettingsStore>().LoadAsync();
                await host.StartAsync();
                return savedSettings;
            }).GetAwaiter().GetResult();

            RunDesktop(desktopLifetime, host.Services, settings, args);
        }
        finally
        {
            Task.Run(() => host.StopAsync()).GetAwaiter().GetResult();
        }
    }

    private static void RunDesktop(
        ClassicDesktopStyleApplicationLifetime desktop, IServiceProvider services, NotifierSettings settings, string[] args)
    {
        var worker = services.GetRequiredService<GitlabPullerWorker>();
        var notifications = services.GetRequiredService<GitlabMergeRequestNotificationService>();
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        var logger = services.GetRequiredService<ILogger<SettingsWindow>>();
        SettingsWindow? window = null;
        var monitoringRequested = settings.CanMonitor;

        void OpenSettings()
        {
            if (window is not null)
            {
                window.WindowState = WindowState.Normal;
                window.Activate();
                return;
            }

            var openedWindow = new SettingsWindow(settings, monitoringRequested, scopeFactory, logger);
            window = openedWindow;
            openedWindow.Closed += (_, _) => window = null;
            openedWindow.MonitoringChanged += (_, _) =>
            {
                if (monitoringRequested)
                {
                    worker.Pause();
                    notifications.CloseActiveWindow();
                }

                settings = openedWindow.SavedSettings;
                monitoringRequested = openedWindow.MonitoringRequested;
                if (monitoringRequested)
                {
                    worker.Resume(settings);
                }
            };
            openedWindow.Show();
        }

        var openMenuItem = new NativeMenuItem("Ustawienia");
        openMenuItem.Click += (_, _) => OpenSettings();
        var exitMenuItem = new NativeMenuItem("Zakończ");
        exitMenuItem.Click += (_, _) => desktop.Shutdown();
        using var iconStream = AssetLoader.Open(new Uri("avares://GitlabNotifier.Runner/Assets/gitlab-logo.ico"));
        using var trayIcon = new TrayIcon
        {
            Icon = new WindowIcon(iconStream),
            ToolTipText = "GitLab Notifier",
            Menu = new NativeMenu { Items = { openMenuItem, exitMenuItem } }
        };
        trayIcon.Clicked += (_, _) => OpenSettings();
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { trayIcon });
        desktop.Startup += (_, _) =>
        {
            if (monitoringRequested)
            {
                worker.Resume(settings);
            }
            else
            {
                OpenSettings();
            }
        };
        desktop.Start(args);
    }
}
