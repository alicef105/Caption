using CommunityToolkit.Mvvm.Messaging;
using iLearn.Helpers.Messages;
using iLearn.Models;
using iLearn.Navigation;
using iLearn.Notifications;
using iLearn.Services;
using iLearn.ViewModels;
using System.Collections.ObjectModel;

namespace iLearn.ViewModels.Pages;

public sealed partial class CoursesViewModel : AppViewModelBase
{
    private readonly ILearnApiService _ilearnApiService;
    private readonly NavigationService _navigationService;
    private readonly INotificationService _notifications;
    private int _courseLoadVersion;
    private int _termLoadVersion;

    [ObservableProperty]
    private ObservableCollection<TermInfo> _termsOptions = [];

    [ObservableProperty]
    private TermInfo? _selectedTerm;

    [ObservableProperty]
    private ObservableCollection<ClassInfo> _myCourses = [];

    public CoursesViewModel(
        ILearnApiService ilearnApiService,
        NavigationService navigationService,
        INotificationService notifications)
    {
        _ilearnApiService = ilearnApiService;
        _navigationService = navigationService;
        _notifications = notifications;
        _ = InitializeAsync();
    }

    partial void OnSelectedTermChanged(TermInfo? value)
    {
        if (value is not null)
            _ = LoadCoursesAsync(value);
    }

    public void ClearCourses()
    {
        ++_termLoadVersion;
        ++_courseLoadVersion;
        SelectedTerm = null;
        TermsOptions.Clear();
        MyCourses.Clear();
        EndBusy();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await InitializeAsync();
    }

    [RelayCommand]
    private void CourseSelected(ClassInfo? course)
    {
        if (course is null)
        {
            _notifications.Show("无法打开课程", "课程数据为空，请刷新后重试", AppNotificationKind.Warning);
            return;
        }

        _navigationService.CurrentCourse = course;
        WeakReferenceMessenger.Default.Send(new CourseMessage { classInfo = course });
        _navigationService.NavigateTo(AppRoute.DownloadSelection);
    }

    private async Task InitializeAsync()
    {
        var version = ++_termLoadVersion;
        ++_courseLoadVersion;
        SelectedTerm = null;
        MyCourses.Clear();
        BeginBusy("正在加载学期...");
        try
        {
            var terms = await _ilearnApiService.GetTermsAsync();
            if (version != _termLoadVersion)
                return;
            TermsOptions = new ObservableCollection<TermInfo>(terms);
            SelectedTerm = TermsOptions.FirstOrDefault();
            if (SelectedTerm is null)
                MyCourses.Clear();
        }
        catch (Exception ex)
        {
            if (version != _termLoadVersion)
                return;
            _notifications.Show("课程加载失败", ex.Message, AppNotificationKind.Error);
            StatusText = "课程加载失败";
        }
        finally
        {
            if (version == _termLoadVersion && SelectedTerm is null)
                EndBusy();
        }
    }

    private async Task LoadCoursesAsync(TermInfo term)
    {
        var version = ++_courseLoadVersion;
        MyCourses.Clear();
        BeginBusy("正在加载课程...");
        try
        {
            var classes = await _ilearnApiService.GetClassesAsync(term.Year, term.Num);
            if (version != _courseLoadVersion)
                return;
            MyCourses = new ObservableCollection<ClassInfo>(classes);
            StatusText = classes.Count == 0 ? "当前学期没有课程" : $"已加载 {classes.Count} 门课程";
        }
        catch (Exception ex)
        {
            if (version != _courseLoadVersion)
                return;
            _notifications.Show("课程加载失败", ex.Message, AppNotificationKind.Error);
            StatusText = "课程加载失败";
        }
        finally
        {
            if (version == _courseLoadVersion)
                EndBusy();
        }
    }
}
