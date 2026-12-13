using iLearn.Downloads;
using iLearn.Models;
using iLearn.Navigation;
using iLearn.Notifications;
using iLearn.Platform;
using iLearn.Security;
using iLearn.Services;
using iLearn.Updates;
using iLearn.ViewModels;
using iLearn.ViewModels.Pages;
using iLearn.ViewModels.Windows;
using iLearn.Views.Pages;
using iLearn.Views.Windows;
using Microsoft.Extensions.DependencyInjection;

namespace iLearn.Composition;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddILearnApp(this IServiceCollection services)
    {
        services.AddSingleton<NavigationService>();
        services.AddSingleton<INotificationService, NotificationService>();
        services.AddSingleton<IPlatformLauncher, PlatformLauncher>();
        services.AddSingleton(_ =>
        {
            var configPath = Path.Combine(
                AppConfig.DataDirectory,
                "config.json");
            return new AppConfig(configPath);
        });
        services.AddSingleton<iLearn.Audio.CourseLibrary>();
        services.AddSingleton<DownloadHistory>();
        services.AddSingleton<IDownloadEngine>(sp => new HttpRangeDownloadEngine(
            new HttpClient { Timeout = TimeSpan.FromMinutes(10) },
            sp.GetRequiredService<AppConfig>(), sp.GetRequiredService<ILearnApiService>()));
        services.AddSingleton(sp => new DownloadQueueService(
            sp.GetRequiredService<IDownloadEngine>(),
            sp.GetRequiredService<AppConfig>(), sp.GetRequiredService<DownloadHistory>()));
        services.AddSingleton<ILearnApiService>();
        services.AddSingleton<IUpdateManifestClient>(_ => new HttpUpdateManifestClient(
            new HttpClient(),
            UpdateService.ManifestUrl));
        services.AddSingleton<IUpdateService>(sp => new UpdateService(
            sp.GetRequiredService<IUpdateManifestClient>(),
            typeof(App).Assembly.GetName().Version ?? new Version(1, 0, 0)));
        services.AddSingleton<ShellViewModel>();
        services.AddSingleton(_ => iLearn.Audio.AudioSettings.Load());
        services.AddSingleton<iLearn.Audio.AudioTools>();
        services.AddSingleton<iLearn.Audio.SpeechTaskService>();
        services.AddSingleton<iLearn.Audio.AudioWorkspaceViewModel>();
        services.AddSingleton<iLearn.Audio.AudioDownloadViewModel>();
        services.AddTransient<AudioWorkspacePage>();
        services.AddTransient<AudioDownloadPage>();
        services.AddSingleton<LoginViewModel>();
        services.AddSingleton<CoursesViewModel>();
        services.AddSingleton<DownloadManageViewModel>();
        services.AddSingleton<SettingViewModel>();
        services.AddSingleton<PlayerViewModel>();
        services.AddSingleton<CourseMediaService>();
        services.AddTransient<LoginWindow>();
        services.AddTransient<MainWindow>();
        services.AddTransient<CoursesPage>();
        services.AddTransient<DownloadManagePage>();
        services.AddTransient<SettingPage>();
        services.AddTransient<PlayerPage>();
        services.AddSingleton<ISecretStore>(_ =>
        {
            var secretsPath = Path.Combine(
                AppConfig.DataDirectory,
                "secrets.json");
            return new FileSecretStore(secretsPath);
        });

        return services;
    }
}
