using iLearn.Navigation;
using iLearn.Notifications;
using System.Collections.ObjectModel;

namespace iLearn.ViewModels;

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly NavigationService _navigation;

    public ShellViewModel(NavigationService navigation, INotificationService notifications)
    {
        _navigation = navigation;
        Notifications = notifications;
        Items =
        [
            new NavigationItemViewModel(AppRoute.Courses, "我的课程", "Home"),
            new NavigationItemViewModel(AppRoute.LocalVideos, "音频库", "Folder"),
            new NavigationItemViewModel(AppRoute.Downloads, "任务中心", "ListChecks"),
            new NavigationItemViewModel(AppRoute.Settings, "设置", "Settings")
        ];
        SelectRoute(_navigation.CurrentRoute);
        _navigation.RouteChanged += (_, route) => SelectRoute(route);
    }

    public ObservableCollection<NavigationItemViewModel> Items { get; }

    public INotificationService Notifications { get; }

    [ObservableProperty]
    private AppRoute _currentRoute = AppRoute.Courses;

    public string CurrentRouteTitle => CurrentRoute switch
    {
        AppRoute.Media or AppRoute.DownloadSelection => "课程录播",
        AppRoute.Player => "",
        _ => Items.FirstOrDefault(item => item.IsSelected)?.Title ?? "课笺 Caption"
    };
    public bool IsSettings => CurrentRoute is AppRoute.Settings or AppRoute.CloudSpeechSettings or AppRoute.ToolsSettings;
    public bool IsTasks => CurrentRoute is AppRoute.Downloads or AppRoute.SpeechTasks;
    [RelayCommand] private void OpenDownloads() => _navigation.NavigateTo(AppRoute.Downloads);
    [RelayCommand] private void OpenSpeech() => _navigation.NavigateTo(AppRoute.SpeechTasks);
    [RelayCommand] private void OpenGeneral() => _navigation.NavigateTo(AppRoute.Settings);
    [RelayCommand] private void OpenApi() => _navigation.NavigateTo(AppRoute.CloudSpeechSettings);
    [RelayCommand] private void OpenTools() => _navigation.NavigateTo(AppRoute.ToolsSettings);

    [RelayCommand]
    private void Navigate(NavigationItemViewModel item)
    {
        _navigation.NavigateTo(item.Route);
    }

    private void SelectRoute(AppRoute route)
    {
        CurrentRoute = route;
        var section = IsSettings ? AppRoute.Settings : IsTasks ? AppRoute.Downloads :
            route is AppRoute.DownloadSelection or AppRoute.Media ? AppRoute.Courses : route;
        foreach (var item in Items) item.IsSelected = item.Route == section;
        OnPropertyChanged(nameof(CurrentRouteTitle));
        OnPropertyChanged(nameof(IsSettings));
        OnPropertyChanged(nameof(IsTasks));
    }
}
