using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using iLearn.Composition;
using iLearn.Services;
using iLearn.Models;
using iLearn.Navigation;
using iLearn.Notifications;
using iLearn.ViewModels.Windows;
using iLearn.Views.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace iLearn;

public partial class App : Application
{
    private IHost? _host;

    public static IServiceProvider Services =>
        ((App)Current!)._host?.Services
        ?? throw new InvalidOperationException("Application services are not initialized.");

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Light;
        AvaloniaXamlLoader.Load(this);
        RequestedThemeVariant = ThemeVariant.Light;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        _host = Host.CreateDefaultBuilder()
            .ConfigureServices((_, services) => services.AddILearnApp())
            .Build();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Services.GetRequiredService<ILearnApiService>().SessionExpired += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                Services.GetRequiredService<NavigationService>().CurrentCourse = null;
                Services.GetRequiredService<iLearn.ViewModels.Pages.CoursesViewModel>().ClearCourses();
                Services.GetRequiredService<iLearn.ViewModels.Pages.PlayerViewModel>().ClearPlayback();
                Services.GetRequiredService<iLearn.Audio.AudioDownloadViewModel>().ClearCourse();
                Services.GetRequiredService<LoginViewModel>().ResetForSessionExpired();
                var previous = desktop.MainWindow;
                var login = Services.GetRequiredService<LoginWindow>();
                desktop.MainWindow = login;
                login.Show();
                previous?.Close();
            });
            desktop.MainWindow = Services.GetRequiredService<LoginWindow>();
            if (Services.GetRequiredService<AppConfig>().LoadWarning is { } warning)
                Services.GetRequiredService<INotificationService>().Show("设置已恢复", warning, AppNotificationKind.Warning);
            desktop.Exit += (_, _) => _host.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
