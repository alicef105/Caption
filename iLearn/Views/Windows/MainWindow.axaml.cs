using Avalonia.Controls;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using iLearn.Navigation;
using iLearn.ViewModels;
using iLearn.Views.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace iLearn.Views.Windows;

public partial class MainWindow : Window
{
    private IServiceProvider? _services;
    private WindowState? _previousWindowState;
    private bool? _sidebarPreference;
    public bool IsPlayerFullscreen => _previousWindowState.HasValue;

    public MainWindow()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateSidebar();
        AddHandler(KeyDownEvent, HandleSidebarShortcut, RoutingStrategies.Tunnel);
    }

    public MainWindow(ShellViewModel viewModel, NavigationService navigation, IServiceProvider services)
        : this()
    {
        _services = services;
        DataContext = viewModel;
        navigation.NavigateTo(AppRoute.Courses);
        navigation.RouteChanged += OnRouteChanged;
        Closed += (_, _) => navigation.RouteChanged -= OnRouteChanged;
        ShowRoute(AppRoute.Courses);
    }

    private void OnRouteChanged(object? sender, AppRoute route)
    {
        if (route != AppRoute.Player) SetPlayerFullscreen(false);
        ShowRoute(route);
    }

    public void SetPlayerFullscreen(bool enabled)
    {
        if (enabled == IsPlayerFullscreen) return;
        if (enabled)
        {
            _previousWindowState = WindowState;
            WindowState = WindowState.FullScreen;
        }
        else
        {
            WindowState = _previousWindowState ?? WindowState.Normal;
            _previousWindowState = null;
        }
        if (PageHost.Content is PlayerPage player)
        {
            PagePadding.Padding = new Thickness(enabled ? 0 : 12);
            player.SetFullscreen(enabled);
        }
        UpdateSidebar();
    }

    internal void HandleSidebarShortcut(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.B || args.KeyModifiers != KeyModifiers.Control || IsPlayerFullscreen) return;
        args.Handled = true;
        _sidebarPreference = !Sidebar.IsVisible;
        UpdateSidebar();
    }

    private void UpdateSidebar()
    {
        Sidebar.IsVisible = !IsPlayerFullscreen && (_sidebarPreference ?? Bounds.Width >= 1150);
        ShellLayout.ColumnDefinitions[0].Width = new GridLength(Sidebar.IsVisible ? 184 : 0);
    }

    private void ShowRoute(AppRoute route)
    {
        if (_services is null)
        {
            return;
        }

        PageHeader.IsVisible = route != AppRoute.Player;
        PagePadding.Padding = new Thickness(route == AppRoute.Player ? 12 : 16);
        PageHost.Content = route switch
        {
            AppRoute.Courses => _services.GetRequiredService<CoursesPage>(),
            AppRoute.Media => _services.GetRequiredService<AudioDownloadPage>(),
            AppRoute.DownloadSelection => _services.GetRequiredService<AudioDownloadPage>(),
            AppRoute.Downloads => _services.GetRequiredService<DownloadManagePage>(),
            AppRoute.LocalVideos or AppRoute.CloudSpeechSettings or AppRoute.ToolsSettings or AppRoute.SpeechTasks => OpenAudioPage(route),
            AppRoute.Settings => _services.GetRequiredService<SettingPage>(),
            AppRoute.Player => _services.GetRequiredService<PlayerPage>(),
            _ => _services.GetRequiredService<CoursesPage>()
        };
    }

    private AudioWorkspacePage OpenAudioPage(AppRoute route)
    {
        var services = _services!;
        var page = services.GetRequiredService<AudioWorkspacePage>();
        page.ShowTab(route switch
        {
            AppRoute.CloudSpeechSettings => 2,
            AppRoute.ToolsSettings => 3,
            AppRoute.SpeechTasks => 1,
            _ => 0
        });
        return page;
    }
}
