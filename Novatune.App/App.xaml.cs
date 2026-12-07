using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Novatune.App.Services;
using Novatune.App.ViewModels;
using System;
using System.IO;

namespace Novatune.App;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    public Window? MainWindow { get; private set; }
    public IServiceProvider Services { get; }
    public static new App Current => (App) Application.Current;

    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        InitializeComponent();
        Services = ConfigureServices();
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var settingsService = Services.GetService<SettingsService>()!;
        var language = settingsService.Settings.Language;
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = language is AppSettings.DefaultLanguage or "vi-VN" ? language : AppSettings.DefaultLanguage;

        MainWindow = new MainWindow(
            Services.GetRequiredService<MediaViewModel>(),
            Services.GetRequiredService<SearchService>(),
            settingsService,
            Services.GetRequiredService<Visualizer.AudioCaptureService>());
        MainWindow.Activate();

        MainWindow.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            _ = Services.GetRequiredService<LibraryViewModel>());
    }

    private static ServiceProvider ConfigureServices()
    {
        string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novatune");
        Directory.CreateDirectory(appDataDir);

        var services = new ServiceCollection();
        services.AddSingleton<MediaViewModel>();
        services.AddSingleton<LibraryViewModel>();
        services.AddSingleton<PlaylistViewModel>();
        services.AddSingleton(new SettingsService(Path.Combine(appDataDir, "settings.json")));
        services.AddSingleton<PlaylistStorageService>();
        services.AddSingleton<LibraryService>();
        services.AddSingleton<DiscordRpcService>();
        services.AddSingleton<Visualizer.AudioCaptureService>();
        services.AddSingleton<StreamResolver>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<YoutubeService>();
        services.AddSingleton<RadioService>();
        services.AddSingleton<TVService>();
        services.AddSingleton<SearchService>();
        services.AddSingleton(new LibraryDatabase(Path.Combine(appDataDir, "novatune.db")));
        services.AddSingleton(new PlaylistDatabase(Path.Combine(appDataDir, "novatune.db")));
        return services.BuildServiceProvider();
    }
}
