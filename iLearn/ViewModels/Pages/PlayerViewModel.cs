using Avalonia.Threading;
using iLearn.Audio;
using iLearn.Models;
using iLearn.Navigation;
using iLearn.Services;
using LibVLCSharp.Shared;

namespace iLearn.ViewModels.Pages;

public sealed partial class PlayerViewModel : ObservableObject, IDisposable
{
    private readonly NavigationService _navigation;
    private readonly ILearnApiService _api;
    private readonly CourseMediaService _courseMedia;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _session;
    private LibVLC? _vlc;
    private NativeMediaPlayback? _playback;
    private NativeMediaPlayback? _sound;
    private List<SubtitleCue> _cues = [];
    private List<SubtitleParagraph> _paragraphs = [];
    private readonly List<SubtitleParagraph> _paragraphBySentence = [];
    public SubtitleParagraph? ActiveParagraph { get; private set; }
    private AppRoute _returnRoute;
    private string? _hdmi;
    private string? _teacher;
    private string? _localSource;
    private string? _hdmiAudio;
    private string? _resourceId;
    private double _initialTime;
    private double _localOffset;
    private readonly CourseLibrary? _library;
    private bool _pendingPlayback;
    private bool _attached;
    private bool _dragging;
    private bool _updatingPosition;
    private bool _soundHeld;
    private bool _opening;
    private bool _refreshing;
    private bool _retried;
    private long _openedAt;
    private long _lastSync;

    public MediaPlayer? VideoPlayer => _playback?.Player;
    public event EventHandler? PlaybackPrepared;
    public IReadOnlyList<double> Rates { get; } = [0.5, 0.75, 1, 1.25, 1.5, 2, 2.5, 3];
    public bool CanUseHdmi => _hdmi is not null;
    public bool CanUseTeacher => _teacher is not null;
    public bool HasVideo => CanUseHdmi || CanUseTeacher;

    [ObservableProperty] private string _title = "播放器";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private bool _hasMedia;
    [ObservableProperty] private bool _isHdmi;
    [ObservableProperty] private bool _isTeacher;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _playbackStatus = "";
    [ObservableProperty] private double _positionSeconds;
    [ObservableProperty] private double _durationSeconds;
    [ObservableProperty] private double _playbackRate = 1;
    [ObservableProperty] private int _volume = 80;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _showSubtitlePanel = true;
    [ObservableProperty] private bool _showCaptions = true;
    [ObservableProperty] private string _subtitleQuery = "";
    [ObservableProperty] private string _subtitleStatus = "暂无字幕";
    [ObservableProperty] private string _currentCaption = "";
    [ObservableProperty] private SubtitleCue? _activeSubtitle;

    public PlayerViewModel(NavigationService navigation, ILearnApiService api, CourseMediaService courseMedia, CourseLibrary? library = null)
    {
        _navigation = navigation;
        _api = api;
        _courseMedia = courseMedia;
        _library = library;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick += (_, _) => UpdatePlayback();
    }

    public string PlayButtonText => IsPlaying ? "暂停" : "播放";
    public string MuteButtonText => IsMuted ? "取消静音" : "静音";
    public string PositionText => FormatTime(PositionSeconds);
    public string DurationText => FormatTime(DurationSeconds);
    public IEnumerable<SubtitleParagraph> FilteredSubtitles => string.IsNullOrWhiteSpace(SubtitleQuery)
        ? _paragraphs : _paragraphs.Where(p => p.Text.Contains(SubtitleQuery.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
    public bool CaptionVisible => ShowCaptions && CurrentCaption.Length > 0;
    public bool ShowStatus => PlaybackStatus is not ("" or "已暂停" or "正在播放");

    private async Task<CourseMedia> GetMediaAsync(string id, CancellationToken token)
    {
        var hdmi = _library?.Find(id, "hdmi")?.Path;
        var teacher = _library?.Find(id, "teacher")?.Path;
        var subtitles = _library?.Find(id, "subtitle")?.Path;
        CourseMedia? online = null;
        if (hdmi == null || teacher == null || subtitles == null)
        {
            try { online = await _courseMedia.GetAsync(id, token); }
            catch (Exception ex) when (!token.IsCancellationRequested) { AppLog.Write("Course unavailable", ex); }
        }
        token.ThrowIfCancellationRequested();
        return new CourseMedia(hdmi ?? online?.Hdmi, teacher ?? online?.Teacher, online?.Title,
            _library?.Find(id, "audio")?.Path ?? online?.Audio, subtitles ?? online?.Subtitle);
    }

    public async Task OpenLessonAsync(LiveAndRecordInfo lesson, string? audio, AppRoute route, CancellationToken token)
    {
        var media = await GetMediaAsync(lesson.ResourceId, token);
        audio ??= media.Audio;
        if (media.Hdmi == null && media.Teacher == null && audio == null)
            throw new InvalidOperationException("暂无可用视频或音频。");
        token.ThrowIfCancellationRequested();
        _localOffset = 0;
        var session = Prepare(lesson.LiveRecordName, lesson.TeacherName, route, media.Hdmi, media.Teacher, audio, audio,
            0, lesson.ResourceId, []);
        _ = LoadLessonSubtitlesAsync(lesson.ResourceId, media.Subtitle, session);
    }

    public async Task OpenTranscriptAsync(SpeechTaskItem item, AppRoute returnRoute, CancellationToken token)
    {
        var metadata = AudioMetadataService.Read(item.Source);
        CourseMedia? course = null;
        if (metadata.Calibrated && metadata.ResourceId is { } id)
        {
            try { course = await GetMediaAsync(id, token); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                AppLog.Write("Course video unavailable, opening local audio", ex);
            }
        }

        var courseTimeline = course is not null && (course.Hdmi is not null || course.Teacher is not null);
        List<SubtitleCue> cues;
        var subtitleFailed = false;
        var clipStart = item.StartMs / 1000d;
        var start = (courseTimeline ? metadata.Start : 0) + clipStart;
        try { cues = await SubtitleService.LoadTranscriptAsync(item.Output, start, true, token, preferRelative: true); }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            AppLog.Write("Local transcript could not be opened", ex);
            cues = [];
            subtitleFailed = true;
        }
        token.ThrowIfCancellationRequested();

        var fullAudio = courseTimeline ? AudioMetadataService.FindFullCourseAudio(item.Source, metadata) : null;
        var title = !string.IsNullOrWhiteSpace(course?.Title) ? course.Title : metadata.Title;
        _localOffset = courseTimeline ? metadata.Start : 0;
        Prepare(title ?? item.Name, courseTimeline ? "转写字幕" : "本地音频", returnRoute,
            course?.Hdmi, course?.Teacher, item.Source, fullAudio ?? course?.Audio,
            start, courseTimeline ? metadata.ResourceId : null, cues);
        if (subtitleFailed) SubtitleStatus = "本地字幕加载失败";
    }

    public async Task OpenAsync(string title, string description, string primarySource, string? secondarySource,
        string? subtitleSource, AppRoute returnRoute, string primaryLabel = "课件", string secondaryLabel = "教师",
        string? resourceId = null)
    {
        if (string.IsNullOrWhiteSpace(primarySource)) throw new InvalidOperationException("该资源没有可播放的视频地址");
        var teacherFirst = primaryLabel == "教师";
        var token = Prepare(title, description, returnRoute, teacherFirst ? secondarySource : primarySource,
            teacherFirst ? primarySource : secondarySource, null, null, 0, resourceId, []);
        await LoadLessonSubtitlesAsync(resourceId, subtitleSource, token);
    }

    private async Task LoadLessonSubtitlesAsync(string? resourceId, string? subtitleSource, CancellationToken token)
    {
        SubtitleStatus = "正在加载字幕…";
        if (!string.IsNullOrWhiteSpace(resourceId))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var cues = await _api.GetCourseSubtitlesAsync(resourceId, timeout.Token);
                if (token.IsCancellationRequested) return;
                if (cues.Count > 0)
                {
                    SetSubtitles(cues);
                    return;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { AppLog.Write("Course paragraphs unavailable", ex); }
        }
        if (token.IsCancellationRequested) return;
        if (string.IsNullOrWhiteSpace(subtitleSource))
        {
            SubtitleStatus = "暂无字幕";
            return;
        }
        try
        {
            var uri = Uri.TryCreate(subtitleSource, UriKind.Absolute, out var parsed)
                ? parsed : new Uri(Path.GetFullPath(subtitleSource));
            var content = uri.IsFile ? await File.ReadAllTextAsync(uri.LocalPath, token)
                : await _api.GetSubtitleTextAsync(subtitleSource, token);
            if (!token.IsCancellationRequested) SetSubtitles(SubtitleService.Parse(content));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            AppLog.Write("Player subtitle load failed", ex);
            SubtitleStatus = "字幕加载失败";
        }
    }

    private CancellationToken Prepare(string title, string description, AppRoute returnRoute, string? hdmi,
        string? teacher, string? localSource, string? hdmiAudio, double start, string? resourceId,
        List<SubtitleCue> cues)
    {
        Release();
        _session = new CancellationTokenSource();
        var token = _session.Token;
        _returnRoute = returnRoute;
        Title = title;
        Description = description;
        _localSource = localSource;
        _hdmiAudio = hdmiAudio;
        _resourceId = resourceId;
        _initialTime = start;
        _retried = false;
        SetCameras(hdmi, teacher);
        IsHdmi = CanUseHdmi;
        IsTeacher = !IsHdmi && CanUseTeacher;
        HasMedia = true;
        DurationSeconds = start;
        SetPosition(start);
        SubtitleQuery = "";
        SetSubtitles(cues);
        PlaybackStatus = "正在准备播放…";
        Core.Initialize();
        _vlc = new LibVLC("--no-video-title-show", "--no-osd");
        _playback = new NativeMediaPlayback(_vlc);
        _pendingPlayback = true;
        _navigation.NavigateTo(AppRoute.Player);
        PlaybackPrepared?.Invoke(this, EventArgs.Empty);
        return token;
    }

    private void SetCameras(string? hdmi, string? teacher)
    {
        _hdmi = string.IsNullOrWhiteSpace(hdmi) ? null : hdmi;
        _teacher = string.IsNullOrWhiteSpace(teacher) || teacher == hdmi ? null : teacher;
        OnPropertyChanged(nameof(CanUseHdmi));
        OnPropertyChanged(nameof(CanUseTeacher));
        OnPropertyChanged(nameof(HasVideo));
    }

    private void SetSubtitles(List<SubtitleCue> cues)
    {
        _cues = cues;
        _paragraphs = [];
        _paragraphBySentence.Clear();
        for (var i = 0; i < cues.Count;)
        {
            var start = i++;
            while (i < cues.Count && !cues[i].StartsParagraph) i++;
            var paragraph = new SubtitleParagraph(cues.GetRange(start, i - start));
            _paragraphs.Add(paragraph);
            for (var j = start; j < i; j++) _paragraphBySentence.Add(paragraph);
        }
        OnPropertyChanged(nameof(FilteredSubtitles));
        SubtitleStatus = cues.Count == 0 ? "暂无字幕" : _paragraphs.Count == cues.Count
            ? $"{cues.Count} 句" : $"{_paragraphs.Count} 段 · {cues.Count} 句";
        UpdateSubtitle(PositionSeconds);
    }

    public void Activate()
    {
        if (!HasMedia) return;
        _attached = true;
        _timer.Start();
        if (!_pendingPlayback) return;
        _pendingPlayback = false;
        StartSource(_initialTime, true);
    }

    public void Deactivate()
    {
        _attached = false;
        ClearPlayback();
    }

    public void ClearPlayback()
    {
        _timer.Stop();
        Release();
        HasMedia = false;
        IsPlaying = false;
    }

    private void Release()
    {
        _session?.Cancel();
        _session?.Dispose();
        _session = null;
        _sound?.Dispose();
        _sound = null;
        var playback = _playback;
        _playback = null;
        OnPropertyChanged(nameof(VideoPlayer));
        playback?.Dispose();
        _vlc?.Dispose();
        _vlc = null;
        _opening = _refreshing = _pendingPlayback = _dragging = _soundHeld = false;
    }

    private void StartSource(double time, bool play)
    {
        if (!_attached || _playback is null || _vlc is null) return;
        var source = IsHdmi ? _hdmi : IsTeacher ? _teacher : _localSource;
        if (source is null) return;
        var milliseconds = (long)(time * 1000);
        _sound?.Clear();
        if (IsHdmi && _hdmiAudio is { } audio)
        {
            _sound ??= new NativeMediaPlayback(_vlc);
            if (!_sound.Open(audio, milliseconds, false, audioOnly: true)) _sound.Clear();
        }
        _soundHeld = _sound?.HasMedia == true;
        ApplySettings();
        IsPlaying = play;
        _opening = _playback.Open(source, milliseconds, play, noAudio: _soundHeld, audioOnly: !HasVideo);
        _openedAt = Environment.TickCount64;
        PlaybackStatus = _opening ? "正在缓冲…" : "媒体加载失败";
        SetPosition(time);
        UpdateSubtitle(time);
        if (!_opening) _ = RecoverPlaybackAsync();
    }

    [RelayCommand] private void UseHdmi() => SwitchCamera(true);
    [RelayCommand] private void UseTeacher() => SwitchCamera(false);
    private void SwitchCamera(bool hdmi)
    {
        if (_refreshing) return;
        if (hdmi ? !CanUseHdmi || IsHdmi : !CanUseTeacher || IsTeacher) return;
        IsHdmi = hdmi;
        IsTeacher = !hdmi;
        _retried = false;
        StartSource(_dragging || _playback?.HasMedia != true ? PositionSeconds : _playback.Time / 1000d, IsPlaying);
    }

    [RelayCommand]
    private void TogglePlay()
    {
        if (!_attached || _playback is null || _refreshing) return;
        if (!_playback.HasMedia || _playback.State is VLCState.Ended or VLCState.Error)
        {
            _retried = false;
            StartSource(_playback.State == VLCState.Ended ? _initialTime : PositionSeconds, true);
            return;
        }
        IsPlaying = !IsPlaying;
        _playback.Pause(!IsPlaying);
        if (!_soundHeld) _sound?.Pause(!IsPlaying);
        if (!_opening) PlaybackStatus = IsPlaying ? "正在播放" : "已暂停";
    }

    public void BeginSeek() => _dragging = true;
    public void EndSeek()
    {
        if (!_dragging) return;
        _dragging = false;
        Seek(PositionSeconds);
    }

    [RelayCommand] private void SkipBack() => Seek(PositionSeconds - 10);
    [RelayCommand] private void SkipForward() => Seek(PositionSeconds + 10);
    [RelayCommand] private void ToggleMute() => IsMuted = !IsMuted;
    [RelayCommand] private void Back() => _navigation.NavigateTo(_returnRoute);
    [RelayCommand] private void ToggleSubtitlePanel() => ShowSubtitlePanel = !ShowSubtitlePanel;
    [RelayCommand] private void SeekToSubtitle(SubtitleCue? cue)
    {
        if (cue is null) return;
        Seek(cue.Start);
        if (!IsPlaying) TogglePlay();
    }

    private void Seek(double time)
    {
        if (_playback is null) return;
        time = Math.Max(0, DurationSeconds > 0 && !_opening ? Math.Min(time, DurationSeconds) : time);
        SetPosition(time);
        UpdateSubtitle(time);
        var milliseconds = (long)(time * 1000);
        if (_playback.State == VLCState.Ended)
        {
            StartSource(time, IsPlaying);
            return;
        }
        _playback.Seek(milliseconds);
        _sound?.Seek(milliseconds);
    }

    private void SetPosition(double time)
    {
        _updatingPosition = true;
        try { PositionSeconds = time; }
        finally { _updatingPosition = false; }
    }

    private void UpdatePlayback()
    {
        if (_playback is not { HasMedia: true } playback || _refreshing) return;
        playback.Tick();
        _sound?.Tick();
        var now = Environment.TickCount64;
        if (playback.State == VLCState.Error || (_opening && now - _openedAt > 20_000))
        {
            _ = RecoverPlaybackAsync();
            return;
        }
        if (_sound is { HasMedia: true, State: VLCState.Error } ||
            (_soundHeld && now - _openedAt > 12_000))
        {
            _hdmiAudio = null;
            StartSource(PositionSeconds, IsPlaying);
            return;
        }
        if (playback.Length > 0) DurationSeconds = playback.Length / 1000d;
        _opening = playback.IsOpening;
        if (playback.State == VLCState.Ended)
        {
            IsPlaying = false;
            _sound?.Pause(true);
            PlaybackStatus = "播放结束";
            if (!_dragging) SetPosition(DurationSeconds);
            UpdateSubtitle(PositionSeconds);
            return;
        }
        var buffering = _opening || playback.State is VLCState.Buffering or VLCState.Opening;
        if (_sound is { HasMedia: true } sound)
        {
            if (buffering != _soundHeld && (buffering || !sound.IsSeeking))
            {
                _soundHeld = buffering;
                if (!buffering) sound.Seek(playback.Time);
                sound.Pause(buffering || !IsPlaying);
            }
            if (IsPlaying && !_soundHeld && now - _lastSync >= 300 && Math.Abs(sound.Time - playback.Time) > 500)
            {
                sound.Seek(playback.Time);
                _lastSync = now;
            }
        }
        if (!_dragging)
        {
            SetPosition(playback.Time / 1000d);
            UpdateSubtitle(PositionSeconds);
        }
        PlaybackStatus = buffering ? "正在缓冲…" : IsPlaying ? "正在播放" : "已暂停";
    }

    private async Task RecoverPlaybackAsync()
    {
        if (_refreshing || _session is null) return;
        var token = _session.Token;
        var play = IsPlaying;
        var time = PositionSeconds;
        var selectedHdmi = IsHdmi;
        _playback?.Clear();
        _sound?.Clear();
        if (!_retried && _resourceId is { } id)
        {
            _retried = _refreshing = true;
            PlaybackStatus = "正在重新获取课程视频…";
            try
            {
                var course = await _courseMedia.GetAsync(id, token);
                token.ThrowIfCancellationRequested();
                SetCameras(course.Hdmi, course.Teacher);
                if (HasVideo)
                {
                    if (!File.Exists(_hdmiAudio)) _hdmiAudio = course.Audio;
                    IsHdmi = CanUseHdmi && (selectedHdmi || !CanUseTeacher);
                    IsTeacher = !IsHdmi && CanUseTeacher;
                    _refreshing = false;
                    StartSource(time, play);
                    return;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { AppLog.Write("Course video refresh failed", ex); }
            finally { if (!token.IsCancellationRequested) _refreshing = false; }
        }
        if (token.IsCancellationRequested) return;
        if (_resourceId is not null && _localSource is { } source && File.Exists(source))
        {
            var offset = _localOffset;
            var position = Math.Round(time - offset, 3);
            var local = AudioMetadataService.Read(source);
            if (position < 0 || local.Duration is > 0 && position > local.Duration)
            {
                if (_library?.Find(_resourceId, "audio") is { } complete)
                {
                    _localSource = complete.Path; position = time; offset = 0;
                }
                else { PlaybackStatus = "当前时间超出本地片段范围。"; IsPlaying = false; return; }
            }
            _resourceId = null;
            _initialTime = 0;
            _hdmiAudio = null;
            IsHdmi = IsTeacher = false;
            SetCameras(null, null);
            DurationSeconds = 0;
            SetSubtitles(_cues.Select(cue => cue with { Start = Math.Max(0, cue.Start - offset), End = cue.End - offset })
                .Where(cue => cue.End > cue.Start).ToList());
            Description = "课件暂不可用，播放本地音频";
            StartSource(position, play);
            return;
        }
        IsPlaying = false;
        PlaybackStatus = "媒体加载失败，可切换机位或返回重试。";
    }

    private void UpdateSubtitle(double time)
    {
        var low = 0;
        var high = _cues.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (_cues[middle].Start <= time) low = middle + 1;
            else high = middle - 1;
        }
        var cue = high >= 0 && time < _cues[high].End ? _cues[high] : null;
        ActiveParagraph = cue is null ? null : _paragraphBySentence[high];
        ActiveSubtitle = cue;
        CurrentCaption = cue?.Text ?? "";
    }

    private void ApplySettings()
    {
        _playback?.SetSettings(PlaybackRate, Volume, IsMuted);
        _sound?.SetSettings(PlaybackRate, Volume, IsMuted);
    }

    partial void OnPositionSecondsChanged(double value)
    {
        OnPropertyChanged(nameof(PositionText));
        if (_dragging) UpdateSubtitle(value);
        else if (!_updatingPosition) Seek(value);
    }
    partial void OnDurationSecondsChanged(double value) => OnPropertyChanged(nameof(DurationText));
    partial void OnCurrentCaptionChanged(string value) => OnPropertyChanged(nameof(CaptionVisible));
    partial void OnShowCaptionsChanged(bool value) => OnPropertyChanged(nameof(CaptionVisible));
    partial void OnPlaybackStatusChanged(string value) => OnPropertyChanged(nameof(ShowStatus));
    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(PlayButtonText));
    partial void OnVolumeChanged(int value) => ApplySettings();
    partial void OnIsMutedChanged(bool value) { ApplySettings(); OnPropertyChanged(nameof(MuteButtonText)); }
    partial void OnPlaybackRateChanged(double value) => ApplySettings();
    partial void OnSubtitleQueryChanged(string value) => OnPropertyChanged(nameof(FilteredSubtitles));
    private static string FormatTime(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds))
        .ToString(seconds >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss");

    public void Dispose() => ClearPlayback();
}
