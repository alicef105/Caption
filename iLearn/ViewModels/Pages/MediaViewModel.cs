using CommunityToolkit.Mvvm.Messaging;
using iLearn.Helpers.Messages;
using iLearn.Models;
using iLearn.Navigation;
using iLearn.Notifications;
using iLearn.Services;
using iLearn.ViewModels;
using System.Collections.ObjectModel;

namespace iLearn.ViewModels.Pages;

public sealed partial class MediaViewModel : AppViewModelBase
{
    private readonly ILearnApiService _ilearnApiService;
    private readonly INotificationService _notifications;
    private readonly PlayerViewModel _player;
    private readonly List<LiveAndRecordInfo> _sharedLiveAndRecordInfos;
    private List<LiveAndRecordInfo> _allMediaItems = [];
    private int _loadVersion;
    private int _playVersion;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private ObservableCollection<LiveAndRecordInfo> _mediaItems = [];

    [ObservableProperty]
    private ClassInfo? _currentCourse;

    public MediaViewModel(
        ILearnApiService ilearnApiService,
        NavigationService navigationService,
        INotificationService notifications,
        PlayerViewModel player,
        List<LiveAndRecordInfo> liveAndRecordInfos)
    {
        _ilearnApiService = ilearnApiService;
        _notifications = notifications;
        _player = player;
        _sharedLiveAndRecordInfos = liveAndRecordInfos;

        WeakReferenceMessenger.Default.Register<CourseMessage>(this, async (_, message) =>
        {
            CurrentCourse = message.classInfo;
            await LoadDataAsync();
        });
        if (navigationService.CurrentCourse is { } course)
        {
            CurrentCourse = course;
            _ = LoadDataAsync();
        }
    }

    partial void OnSearchQueryChanged(string value)
    {
        ApplySearch();
    }

    public void ClearCourse()
    {
        ++_playVersion;
        ++_loadVersion;
        CurrentCourse = null;
        _allMediaItems = [];
        MediaItems.Clear();
        _sharedLiveAndRecordInfos.Clear();
        EndBusy();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await LoadDataAsync();
    }

    [RelayCommand]
    private async Task OpenMediaAsync(LiveAndRecordInfo? media)
    {
        if (media is null || string.IsNullOrWhiteSpace(media.ResourceId))
        {
            _notifications.Show("无法播放", "该资源没有视频可供播放", AppNotificationKind.Warning);
            return;
        }

        var version = ++_playVersion;
        BeginBusy("正在准备播放器…");
        try
        {
            var videoInfo = await _ilearnApiService.GetVideoInfoAsync(media.ResourceId);
            if (version != _playVersion) return;
            var hdmi = videoInfo.GetVideo("HDMI");
            var teacher = videoInfo.GetVideo("teacher");
            await _player.OpenAsync(media.LiveRecordName, media.TeacherName,
                hdmi?.VideoPath ?? teacher?.VideoPath ?? string.Empty,
                hdmi is null ? null : teacher?.VideoPath,
                videoInfo.PhaseUrl, AppRoute.Media,
                hdmi is null ? "教师" : "课件", "教师", media.ResourceId);
        }
        catch (Exception ex)
        {
            if (version != _playVersion) return;
            AppLog.Write("Unable to open course in native player", ex);
            _notifications.Show("播放失败", ex.Message, AppNotificationKind.Error);
        }
        finally
        {
            if (version == _playVersion) EndBusy();
        }
    }

    private async Task LoadDataAsync()
    {
        ++_playVersion;
        var version = ++_loadVersion;
        _allMediaItems = [];
        MediaItems.Clear();
        _sharedLiveAndRecordInfos.Clear();
        if (CurrentCourse is null)
        {
            MediaItems.Clear();
            StatusText = "请先选择课程";
            return;
        }

        BeginBusy("正在加载课程视频...");
        try
        {
            var items = await _ilearnApiService.GetLiveAndRecordInfoAsync(CurrentCourse.TermId ?? string.Empty, CurrentCourse.ClassId);
            if (version != _loadVersion)
                return;
            _allMediaItems = items;
            _sharedLiveAndRecordInfos.Clear();
            _sharedLiveAndRecordInfos.AddRange(items);
            ApplySearch();
            StatusText = items.Count == 0 ? "该课程暂无视频" : $"已加载 {items.Count} 个视频";
        }
        catch (Exception ex)
        {
            if (version != _loadVersion)
                return;
            _notifications.Show("视频加载失败", ex.Message, AppNotificationKind.Error);
            StatusText = "视频加载失败";
        }
        finally
        {
            if (version == _loadVersion)
                EndBusy();
        }
    }

    private void ApplySearch()
    {
        var query = SearchQuery.Trim();
        var filtered = string.IsNullOrWhiteSpace(query)
            ? _allMediaItems
            : _allMediaItems.Where(item =>
                item.LiveRecordName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.TeacherName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        MediaItems = new ObservableCollection<LiveAndRecordInfo>(filtered);
    }

}
