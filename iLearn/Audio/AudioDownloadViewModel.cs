using CommunityToolkit.Mvvm.Messaging;
using iLearn.Downloads;
using iLearn.Helpers.Messages;
using iLearn.Models;
using iLearn.Navigation;
using iLearn.Notifications;
using iLearn.Services;
using iLearn.ViewModels.Pages;
using System.Collections.ObjectModel;

namespace iLearn.Audio;

public sealed record LessonSubtitleOption(SpeechTaskItem? Transcript)
{
    public string VersionLabel => Transcript?.VersionLabel ?? "网站字幕";
    public string Name => Transcript?.Name ?? "优先显示网站原始段落";
    public string Id => Transcript?.Id ?? "website";
}

public sealed partial class CourseAudioLesson(LiveAndRecordInfo lesson) : ObservableObject
{
    public LiveAndRecordInfo Lesson { get; } = lesson;
    [ObservableProperty] private string _audioStatus = "未下载";
    [ObservableProperty] private string _subtitleStatus = "无本地字幕";
    [ObservableProperty] private string? _localPath;
    [ObservableProperty] private LessonSubtitleOption? _selectedVersion;
    [ObservableProperty] private LessonSubtitleOption[] _versions = [];
    public bool HasAudio => LocalPath != null;
    public bool HasVersions => Versions.Length > 0;
    partial void OnLocalPathChanged(string? value) => OnPropertyChanged(nameof(HasAudio));
    partial void OnVersionsChanged(LessonSubtitleOption[] value) => OnPropertyChanged(nameof(HasVersions));
}

public sealed partial class AudioDownloadViewModel : ObservableObject, IDisposable
{
    readonly ILearnApiService _api;
    readonly DownloadQueueService _queue;
    readonly AppConfig _config;
    readonly INotificationService _notifications;
    readonly NavigationService _navigation;
    readonly SpeechTaskService _speech;
    readonly PlayerViewModel _player;
    readonly CourseLibrary _library;
    readonly AudioWorkspaceViewModel _editor;
    CancellationTokenSource? _playerCancellation;
    int _version;
    ClassInfo? _course;
    public ObservableCollection<CourseAudioLesson> Lessons { get; } = [];
    [ObservableProperty] private string _status = "请先选择课程。";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _isBusy;
    bool _updatingSelection;
    [ObservableProperty] private bool _allSelected;
    [ObservableProperty] private bool _onlyMissing;
    [ObservableProperty] private bool _autoFill;
    [ObservableProperty] private bool _allowVideoSource;
    public IEnumerable<CourseAudioLesson> FilteredLessons => Lessons.Where(item =>
        (!OnlyMissing || !item.HasAudio) && ((_course?.CourseName ?? "") + item.Lesson.LiveRecordName +
            item.Lesson.TeacherName + item.Lesson.CurrentDate + item.Lesson.TimeRange).Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase));
    public string CountText => $"显示 {FilteredLessons.Count()} 节 · 选中 {FilteredLessons.Count(x => x.Lesson.IsTeacherSelected)} 节" +
        $" · 隐藏选中 {Lessons.Except(FilteredLessons).Count(x => x.Lesson.IsTeacherSelected)} 节";
    string AutoKey => $"auto/{_course?.TermId}/{_course?.ClassId}";

    public AudioDownloadViewModel(ILearnApiService api, DownloadQueueService queue, AppConfig config,
        INotificationService notifications, NavigationService navigation, SpeechTaskService speech, PlayerViewModel player,
        CourseLibrary library, AudioWorkspaceViewModel editor)
    {
        _api = api; _queue = queue; _config = config; _notifications = notifications;
        _navigation = navigation; _speech = speech; _player = player; _library = library; _editor = editor;
        _speech.Completed += OnSpeechCompleted;
        _library.Changed += RefreshPlaybackOptions;
        _queue.StatusChanged += QueueUpdated;
        WeakReferenceMessenger.Default.Register<CourseMessage>(this, (_, message) => _ = LoadAsync(message.classInfo));
        if (navigation.CurrentCourse is { } course) _ = LoadAsync(course);
    }

    void FilterChanged()
    {
        OnPropertyChanged(nameof(FilteredLessons));
        UpdateCount();
    }
    void UpdateCount()
    {
        if (_updatingSelection) return;
        _updatingSelection = true;
        try { AllSelected = FilteredLessons.Any() && FilteredLessons.All(x => x.Lesson.IsTeacherSelected); }
        finally { _updatingSelection = false; }
        OnPropertyChanged(nameof(CountText));
    }
    partial void OnSearchChanged(string value) => FilterChanged();
    partial void OnOnlyMissingChanged(bool value) => FilterChanged();
    partial void OnAutoFillChanged(bool value) { if (_course != null) _library.Remember(AutoKey, value ? "1" : "0"); }
    partial void OnAllSelectedChanged(bool value)
    {
        if (_updatingSelection) return;
        _updatingSelection = true;
        try { foreach (var item in FilteredLessons.ToList()) item.Lesson.IsTeacherSelected = value; }
        finally { _updatingSelection = false; }
        UpdateCount();
    }
    public void ClearCourse()
    {
        CancelOpeningPlayer();
        _version++; _course = null;
        Lessons.Clear(); FilterChanged();
        Status = "请先选择课程。";
        IsBusy = false;
    }
    [RelayCommand] private Task ReloadAsync() => _course == null ? Task.CompletedTask : LoadAsync(_course);
    async Task LoadAsync(ClassInfo course)
    {
        var version = ++_version;
        CancelOpeningPlayer();
        if (_course?.ClassId != course.ClassId) { Search = ""; OnlyMissing = false; AllowVideoSource = false; }
        _course = course;
        Lessons.Clear(); FilterChanged(); IsBusy = true;
        Status = "正在加载录播…";
        try
        {
            AutoFill = _library.Preference(AutoKey) == "1";
            var items = await _api.GetLiveAndRecordInfoAsync(course.TermId ?? "", course.ClassId);
            if (version != _version) return;
            _library.Cache(course, items);
            await _library.RefreshAsync();
            if (version != _version) return;
            foreach (var item in items.Where(x => !string.IsNullOrWhiteSpace(x.ResourceId)).DistinctBy(x => x.ResourceId))
            {
                item.IsTeacherSelected = false;
                item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(item.IsTeacherSelected)) UpdateCount(); };
                Lessons.Add(new CourseAudioLesson(item));
            }
            RefreshPlaybackOptions();
            Status = $"{course.CourseName} · {Lessons.Count} 节";
            if (AutoFill && version == _version) await SubmitAsync(Lessons.Where(x => !x.HasAudio).ToArray(), true, false);
        }
        catch (Exception ex) { if (version == _version) Status = "加载失败：" + ex.Message; }
        finally { if (version == _version) IsBusy = false; }
    }

    [RelayCommand]
    private async Task EstimateAsync()
    {
        if (IsBusy) return;
        var version = _version;
        var allow = AllowVideoSource;
        var rows = FilteredLessons.Where(x => !x.HasAudio).ToArray();
        if (rows.Any(x => x.Lesson.IsTeacherSelected)) rows = rows.Where(x => x.Lesson.IsTeacherSelected).ToArray();
        if (rows.Length == 0) { Status = "当前列表无需下载。"; return; }
        IsBusy = true;
        Status = $"正在检查 {rows.Length} 节课的来源与大小…";
        try
        {
            long bytes = 0;
            int unknown = 0, videos = 0, missing = 0;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            foreach (var batch in rows.Chunk(3))
            {
                if (version != _version) return;
                var results = await Task.WhenAll(batch.Select(async row =>
                {
                    try
                    {
                        var info = await _api.GetVideoInfoAsync(row.Lesson.ResourceId);
                        var audio = Uri.TryCreate(info.AudioPath, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";
                        var video = info.GetVideo("teacher");
                        var url = audio ? info.AudioPath : allow ? video?.VideoPath : null;
                        if (string.IsNullOrEmpty(url)) return (0L, 0);
                        if (!audio && long.TryParse(video?.VideoSize, out var size) && size > 0) return (size, 2);
                        using var request = new HttpRequestMessage(HttpMethod.Head, url);
                        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                        return (response.IsSuccessStatusCode ? response.Content.Headers.ContentLength ?? 0L : 0L, audio ? 1 : 2);
                    }
                    catch (Exception) { return (0L, -1); }
                }));
                if (version != _version) return;
                foreach (var (size, kind) in results)
                {
                    bytes += size;
                    if (kind == 2) videos++;
                    if (kind == 0) missing++;
                    else if (size <= 0) unknown++;
                }
            }
            Status = $"预估传输 {bytes / 1048576d:F1} MB · 教师视频 {videos} 节 · 大小未知 {unknown} 节 · 无可用来源 {missing} 节";
        }
        finally { if (version == _version) IsBusy = false; }
    }

    [RelayCommand] private Task DownloadAsync() => SubmitAsync(FilteredLessons.Where(x => x.Lesson.IsTeacherSelected).ToArray(), false, false);
    [RelayCommand] private Task FillAsync() => SubmitAsync(FilteredLessons.Where(x => !x.HasAudio).ToArray(), false, false);
    [RelayCommand] private Task ReplaceAsync(CourseAudioLesson row) => SubmitAsync([row], false, true);

    async Task SubmitAsync(CourseAudioLesson[] selected, bool automatic, bool replace)
    {
        if (IsBusy && !automatic) return;
        if (selected.Length == 0) { if (!automatic) Status = "当前列表没有要下载的录音。"; return; }
        var version = _version;
        var allow = !automatic && AllowVideoSource;
        int count = 0, skipped = 0;
        var errors = new List<string>();
        IsBusy = true;
        try
        {
            foreach (var entry in selected)
            {
                if (version != _version) return;
                var lesson = entry.Lesson;
                try
                {
                    var prior = _queue.Tasks.FirstOrDefault(x => x.ResourceId == lesson.ResourceId &&
                        (x.CanPause || x.Status is DownloadTaskStatus.Paused or DownloadTaskStatus.Cancelling));
                    if (prior != null)
                    {
                        if (prior.Status == DownloadTaskStatus.Paused && !automatic) { await _queue.RetryAsync(prior.Id); count++; }
                        else skipped++;
                        continue;
                    }
                    if (!replace && entry.HasAudio) { skipped++; continue; }
                    if (automatic && _queue.Tasks.Any(x => x.ResourceId == lesson.ResourceId &&
                        x.Status is DownloadTaskStatus.Cancelled or DownloadTaskStatus.Failed)) { skipped++; continue; }
                    var folder = Path.Combine(_config.DownloadPath, "Courses", FileNameService.SanitizeFileName(lesson.ResourceId));
                    var name = FileNameService.SanitizeFileName(lesson.LiveRecordName) + ".mp3";
                    if (replace && entry.LocalPath is { } existing && Path.GetDirectoryName(existing) == folder) name = Path.GetFileName(existing);
                    if (version != _version) return;
                    await _queue.EnqueueAsync(new DownloadRequest(Guid.NewGuid().ToString("N"), "", name, folder,
                        lesson.LiveRecordName, "独立音频", ExtractAudio: true, ResourceId: lesson.ResourceId,
                        CourseId: _course?.CourseId, AllowTeacher: allow, Chunks: _config.ChunkCount, Replace: replace, Automatic: automatic));
                    lesson.IsTeacherSelected = false;
                    count++;
                }
                catch (Exception ex) { errors.Add(lesson.LiveRecordName + "：" + ex.Message); }
            }
            if (version != _version) return;
            Status = $"{_course?.CourseName} · 已加入 {count} 节，跳过 {skipped} 节，失败 {errors.Count} 节";
            if (errors.Count > 0) _notifications.Show("部分任务未加入", string.Join("\n", errors.Take(3)), AppNotificationKind.Warning);
        }
        finally { if (version == _version) IsBusy = false; }
    }

    private bool _refreshPending;
    private void QueueUpdated()
    {
        if (_refreshPending) return;
        _refreshPending = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _refreshPending = false;
            RefreshPlaybackOptions();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    public void RefreshPlaybackOptions()
    {
        if (Lessons.Count == 0) return;
        var files = _library.Files().Where(x => x.Present).ToList();
        var byResource = files.ToLookup(x => x.ResourceId);
        var byPath = files.ToDictionary(x => x.Id);
        var transcripts = _speech.Tasks.Where(t => (t.Account == null || t.Account == _library.Account) && t.IsCompleted && t.IsCurrentSource(byPath.GetValueOrDefault(CourseLibrary.PathKey(t.Source))))
            .ToLookup(t => byPath.GetValueOrDefault(CourseLibrary.PathKey(t.Source))?.ResourceId);
        foreach (var row in Lessons)
        {
            var id = row.Lesson.ResourceId;
            var local = byResource[id].ToArray();
            var latest = _queue.Tasks.Where(x => x.ResourceId == id).OrderByDescending(x => x.Updated).FirstOrDefault();
            row.LocalPath = local.FirstOrDefault(x => x.Kind == "audio" && !x.IsClip)?.Path;
            var clips = local.Count(x => x.Kind == "audio" && x.IsClip);
            row.AudioStatus = latest is { CanPause: true } || latest?.Status == DownloadTaskStatus.Paused ? latest.StatusText :
                row.HasAudio ? "整课已下载" : clips > 0 ? $"仅有 {clips} 个片段" : latest?.StatusText ?? "未下载";
            var versions = transcripts[id].OrderBy(t => t.IsMerged ? 1 : t.EndMs != null || byPath[CourseLibrary.PathKey(t.Source)].IsClip ? 2 : 0).ToArray();
            if (!row.Versions.Where(v => v.Transcript != null).Select(v => v.Transcript).SequenceEqual(versions))
            {
                var preferred = row.SelectedVersion?.Id ?? _library.Preference("sub/" + id);
                row.Versions = versions.Length == 0 ? [] :
                    [.. versions.Select(t => new LessonSubtitleOption(t)), new LessonSubtitleOption(null)];
                row.SelectedVersion = row.Versions.FirstOrDefault(v => v.Id == preferred) ?? row.Versions.FirstOrDefault();
            }
            row.SubtitleStatus = versions.Length > 0 ? $"本地转写 · {versions.Length}" :
                local.Any(x => x.Kind == "subtitle") ? "本地字幕" : "未转写";
        }
        FilterChanged();
    }

    [RelayCommand] private void Edit(CourseAudioLesson row)
    {
        if (row.LocalPath == null) return;
        _editor.EditorTab = 0;
        _navigation.NavigateTo(AppRoute.LocalVideos);
        _editor.SelectDownloadedFile(row.LocalPath);
    }
    [RelayCommand] private void Back() => _navigation.NavigateTo(AppRoute.Courses);
    private void OnSpeechCompleted(object? sender, SpeechTaskItem item) => RefreshPlaybackOptions();
    [RelayCommand] private async Task PlayLessonAsync(CourseAudioLesson? row)
    {
        if (row == null) return;
        CancelOpeningPlayer();
        using var cancellation = new CancellationTokenSource();
        _playerCancellation = cancellation;
        try
        {
            if (row.SelectedVersion is { } selected)
                _library.Remember("sub/" + row.Lesson.ResourceId, selected.Id);
            if (row.SelectedVersion?.Transcript is { } task && task.IsCompleted && File.Exists(task.Source) && task.IsCurrentSource(_library.Lookup(task.Source)))
            {
                await _player.OpenTranscriptAsync(task, _navigation.CurrentRoute, cancellation.Token);
            }
            else await _player.OpenLessonAsync(row.Lesson, row.LocalPath, _navigation.CurrentRoute, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { _notifications.Show("播放失败", ex.Message, AppNotificationKind.Error); }
        finally { if (ReferenceEquals(_playerCancellation, cancellation)) _playerCancellation = null; }
    }
    public void CancelOpeningPlayer() => _playerCancellation?.Cancel();
    public void Dispose()
    {
        _library.Changed -= RefreshPlaybackOptions;
        _queue.StatusChanged -= QueueUpdated;
        _speech.Completed -= OnSpeechCompleted;
        CancelOpeningPlayer();
    }
}
