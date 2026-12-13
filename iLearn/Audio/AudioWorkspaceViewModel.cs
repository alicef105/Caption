using Avalonia.Threading;
using iLearn.Models;
using iLearn.Notifications;
using iLearn.Platform;
using iLearn.Services;
using iLearn.Navigation;
using iLearn.ViewModels.Pages;
using LibVLCSharp.Shared;
using System.Collections.ObjectModel;

namespace iLearn.Audio;

public sealed record AudioClipRange(double Start, double End, bool Skip = false, string Name = "", bool Linked = false)
{
    [System.Text.Json.Serialization.JsonIgnore] public string Label => (Skip ? "跳过  " : "") + (Name == "" ? "" : Name + "  ") + $"{TimeSpan.FromSeconds(Start):hh\\:mm\\:ss\\.fff} – {TimeSpan.FromSeconds(End):hh\\:mm\\:ss\\.fff}";
}

public sealed partial class AudioWorkspaceViewModel : ObservableObject, IDisposable
{
    private readonly AppConfig _config;
    private readonly AudioTools _tools;
    private readonly INotificationService _notifications;
    private readonly IPlatformLauncher _launcher;
    private readonly CourseMediaService _courseMedia;
    private readonly PlayerViewModel _coursePlayer;
    private readonly NavigationService _navigation;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _waveCancellation;
    private CancellationTokenSource? _previewCancellation;
    private CancellationTokenSource? _playbackCancellation;
    private readonly SemaphoreSlim _editGate = new(1);
    private AudioVideoSyncService? _sync;
    private AudioMetadata? _metadata;
    private bool _editorActive;
    private bool _reloadedPreview;
    private bool _refreshingFiles;
    private bool _scrubbing;
    private bool _playingSelection;
    private bool _updatingPosition;
    public AudioSettings Settings { get; }
    public SpeechTaskService Speech { get; }
    public ObservableCollection<AudioEntry> Files { get; } = [];
    public ObservableCollection<AudioClipRange> ClipRanges { get; } = [];
    public AudioClipRange[] WaveformRanges => ClipRanges.ToArray();
    public string ExportButtonText => ClipRanges.Count == 0 ? "导出当前选区" : $"导出 {ClipRanges.Count(x => !x.Skip)} 段";
    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private AudioClipRange? _selectedRange;
    public IReadOnlyList<SpeechProvider> Providers => SpeechProvider.All;
    public IReadOnlyList<double> Rates { get; } = [0.5, 0.75, 1, 1.25, 1.5, 2];
    public MediaPlayer? PreviewPlayer => _sync?.VideoPlayer;
    public bool HasCoursePreview => _metadata is { ResourceId: not null, Calibrated: true };
    public int EditorTab { get; set; }
    [ObservableProperty] private string _previewStatus = "";
    [ObservableProperty] private bool _showPreviewVideo;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private double _playbackRate = 1;
    public string PlayButtonText => IsPlaying ? "暂停" : "播放";
    [ObservableProperty] private SpeechProvider? _selectedProvider = SpeechProvider.All[0];
    [ObservableProperty] private AudioEntry? _selectedFile;
    [ObservableProperty] private string _status = "选择音频，拖动波形选择需要保存的区间。";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _duration;
    [ObservableProperty] private double _selectionStart;
    [ObservableProperty] private double _selectionEnd;
    [ObservableProperty] private float[]? _peaks;
    [ObservableProperty] private double _zoom = 1;
    [ObservableProperty] private double _offset;
    [ObservableProperty] private double _position;
    [ObservableProperty] private string _clipName = "";
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _transcript = "";
    [ObservableProperty] private SpeechTaskItem? _selectedTask;
    private string Provider => SelectedProvider?.Id ?? throw new InvalidOperationException("请先选择识别方式。");
    public string SelectionText => $"{TimeSpan.FromSeconds(Math.Max(0, SelectionStart)):hh\\:mm\\:ss\\.fff} — {TimeSpan.FromSeconds(Math.Max(0, SelectionEnd)):hh\\:mm\\:ss\\.fff}，共 {Math.Max(0, SelectionEnd - SelectionStart):F2} 秒";
    public string PlaybackText => $"{TimeSpan.FromSeconds(Math.Max(0, Position)):hh\\:mm\\:ss} / {TimeSpan.FromSeconds(Math.Max(0, Duration)):hh\\:mm\\:ss}";
    public IEnumerable<AudioEntry> FilteredFiles => Files.Where(file => file.Matches(SearchText));

    public AudioWorkspaceViewModel(AppConfig config, AudioSettings settings, AudioTools tools, SpeechTaskService speech,
        INotificationService notifications, IPlatformLauncher launcher, CourseMediaService courseMedia,
        PlayerViewModel coursePlayer, NavigationService navigation, CourseLibrary library)
    {
        _config = config; Settings = settings; _tools = tools; Speech = speech; _notifications = notifications; _launcher = launcher;
        _courseMedia = courseMedia; _coursePlayer = coursePlayer; _navigation = navigation;
        _library = library;
        _library.Changed += SyncFiles;
        Speech.Completed += OnSpeechCompleted;
        Speech.Changed += RefreshSpeech;
        ClipRanges.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(WaveformRanges));
            OnPropertyChanged(nameof(ExportButtonText));
            OnPropertyChanged(nameof(RangesSummary));
        };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => UpdatePlayback();
        Refresh();
    }

    [RelayCommand]
    public void Refresh() => _ = ScanAsync();
    private async Task ScanAsync()
    {
        try { await _library.RefreshAsync(Speech.Tasks.Where(t => t.Account == null || t.Account == _library.Account).Select(t => t.Source)); }
        catch (Exception e) { Error(e); }
    }

    private void SyncFiles()
    {
        var selected = SelectedFile;
        _refreshingFiles = true;
        try
        {
            var indexed = _library.Files().Where(x => x.Present && x.Kind == "audio").OrderByDescending(x => x.Stamp).ToArray();
            Files.Clear();
            foreach (var item in indexed)
                Files.Add(item.Path == selected?.FullPath && _metadata == AudioMetadataService.Read(item.Path) ? selected! : new(item.Path));
            OnPropertyChanged(nameof(FilteredFiles));
            SelectedFile = Files.FirstOrDefault(f => f.FullPath == selected?.FullPath);
            OnPropertyChanged(nameof(Candidates));
        }
        finally { _refreshingFiles = false; }
        if (SelectedFile?.FullPath != selected?.FullPath || SelectedFile != null && _metadata != AudioMetadataService.Read(SelectedFile.FullPath))
            _ = LoadAsync(SelectedFile);
    }

    public async Task ImportAsync(IEnumerable<string> paths)
    {
        var sources = paths.ToArray();
        if (sources.Length == 0) return;
        var folder = Path.Combine(_config.DownloadPath, "Imported");
        Directory.CreateDirectory(folder);
        string? last = null;
        foreach (var path in sources)
        {
            var original = Path.GetFileName(path);
            var known = _library.Files().Where(f => f.Present && f.Kind == "audio" && f.Length == new FileInfo(path).Length).ToList();
            if (known.Count > 0)
            {
                await using var sourceStream = File.OpenRead(path);
                var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(sourceStream));
                var same = known.FirstOrDefault(f => f.Fingerprint == hash && File.Exists(f.Path));
                if (same != null && (AudioMetadataService.Read(path).ResourceId is not { } id || same.ResourceId == id))
                {
                    last = same.Path;
                    continue;
                }
            }
            var target = Path.Combine(folder, FileNameService.SanitizeFileName(original));
            if (Path.GetFullPath(path).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) { last = target; continue; }
            if (File.Exists(target)) target = Path.Combine(folder, Path.GetFileNameWithoutExtension(target) + "-" + Guid.NewGuid().ToString("N")[..6] + Path.GetExtension(target));
            var temp = target + ".importing";
            try
            {
                await using (var input = File.OpenRead(path))
                await using (var output = File.Create(temp)) await input.CopyToAsync(output);
                var meta = AudioMetadataService.Read(path);
                await AudioMetadataService.WriteAsync(target, meta with {
                    Source = meta.Source == Path.GetFullPath(path) ? target : meta.Source, OriginalName = meta.OriginalName ?? original });
                File.Move(temp, target);
                last = target;
            }
            finally { File.Delete(temp); }
        }
        await ScanAsync();
        SearchText = "";
        SelectedFile = Files.FirstOrDefault(file => file.FullPath == last);
    }

    public void SelectDownloadedFile(string path)
    {
        var file = Files.FirstOrDefault(item => item.FullPath == path);
        if (file is null)
        {
            file = new AudioEntry(path);
            Files.Insert(0, file);
        }
        SearchText = "";
        OnPropertyChanged(nameof(FilteredFiles));
        SelectedFile = file;
    }

    partial void OnSelectedFileChanged(AudioEntry? value)
    {
        if (!_refreshingFiles) _ = LoadAsync(value);
    }
    partial void OnSearchTextChanged(string value) => OnPropertyChanged(nameof(FilteredFiles));
    partial void OnSelectionStartChanged(double value) => OnPropertyChanged(nameof(SelectionText));
    partial void OnSelectionEndChanged(double value) => OnPropertyChanged(nameof(SelectionText));
    partial void OnDurationChanged(double value) => OnPropertyChanged(nameof(PlaybackText));
    partial void OnPositionChanged(double value)
    {
        OnPropertyChanged(nameof(PlaybackText));
        if (!_updatingPosition && (!_scrubbing || Environment.TickCount64 - _lastScrub > 150))
        {
            _lastScrub = Environment.TickCount64;
            _sync?.Seek(value);
        }
    }
    partial void OnPlaybackRateChanged(double value) => _sync?.SetRate(value);
    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(PlayButtonText));

    private async Task LoadAsync(AudioEntry? file)
    {
        SaveDraft();
        _draftKey = null;
        _undo.Clear();
        _waveCancellation?.Cancel();
        var cancellation = _waveCancellation = new CancellationTokenSource();
        ReleasePreview();
        ClipRanges.Clear();
        SelectedRange = null;
        _metadata = file is null ? null : AudioMetadataService.Read(file.FullPath);
        OnPropertyChanged(nameof(HasCoursePreview));
        Peaks = null; Duration = 0; SelectionStart = SelectionEnd = Position = 0;
        Zoom = 1; Offset = 0;
        OnPropertyChanged(nameof(Candidates));
        OnPropertyChanged(nameof(MatchText));
        MatchLesson = null;
        CourseOffset = _metadata?.Start ?? 0;
        if (file is null) { IsBusy = false; _waveCancellation = null; cancellation.Dispose(); return; }
        _reloadedPreview = false;
        if (_editorActive) _ = LoadPreviewAsync();
        IsBusy = true;
        Status = "正在生成波形…";
        try
        {
            var info = new FileInfo(file.FullPath);
            var fingerprint = _library.Lookup(file.FullPath)?.Fingerprint;
            var cacheKey = string.IsNullOrEmpty(fingerprint) ? $"{file.FullPath}/{info.Length}/{info.LastWriteTimeUtc.Ticks}" : fingerprint;
            if (!_waves.TryGetValue(cacheKey, out var waveform))
            {
                waveform = await Task.Run(() => _tools.WaveformAsync(file.FullPath, cancellation.Token), cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (_waves.Count >= 3) _waves.Remove(_waves.Keys.First());
                _waves[cacheKey] = waveform;
            }
            cancellation.Token.ThrowIfCancellationRequested();
            Duration = waveform.Duration; Peaks = waveform.Peaks; SelectionEnd = Duration;
            ClipName = Path.GetFileNameWithoutExtension(file.Name) + "_片段";
            _draftKey = "draft/" + cacheKey;
            RestoreDraft();
            Status = "S 分割 · I / O 标记 · Delete 跳过或恢复 · Ctrl+Z 撤销";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cancellation.IsCancellationRequested) Error(ex); }
        finally
        {
            if (ReferenceEquals(_waveCancellation, cancellation)) { IsBusy = false; _waveCancellation = null; }
            cancellation.Dispose();
        }
    }

    public void ActivateEditor()
    {
        if (_editorActive) return;
        _editorActive = true;
        _timer.Start();
        _reloadedPreview = false;
        _ = LoadPreviewAsync();
    }

    public void DeactivateEditor()
    {
        SaveDraft();
        _editorActive = false;
        _timer.Stop();
        _scrubbing = false;
        ReleasePreview();
    }

    public void CancelOpeningPlayer() => _playbackCancellation?.Cancel();

    private void ReleasePreview()
    {
        _previewCancellation?.Cancel();
        _previewCancellation = null;
        Pause();
        ShowPreviewVideo = false;
        var sync = _sync;
        _sync = null;
        OnPropertyChanged(nameof(PreviewPlayer));
        sync?.Dispose();
    }

    private AudioVideoSyncService EnsureSync()
    {
        if (_sync is not null) return _sync;
        _sync = new AudioVideoSyncService();
        _sync.SetRate(PlaybackRate);
        OnPropertyChanged(nameof(PreviewPlayer));
        return _sync;
    }

    private async Task LoadPreviewAsync()
    {
        if (_metadata is not { ResourceId: { } id, Calibrated: true } metadata) return;
        _previewCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _previewCancellation = cancellation;
        var token = cancellation.Token;
        PreviewStatus = "正在加载课件画面…";
        try
        {
            var media = _library.Find(id, "hdmi") is { } hdmi ? new CourseMedia(hdmi.Path, null, null, null) : await _courseMedia.GetAsync(id, token);
            token.ThrowIfCancellationRequested();
            if (media.Hdmi is null)
            {
                PreviewStatus = "该课程无课件画面";
                return;
            }
            var sync = EnsureSync();
            ShowPreviewVideo = true;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            token.ThrowIfCancellationRequested();
            if (!sync.OpenVideo(media.Hdmi, metadata, Position, IsPlaying))
                throw new InvalidOperationException("无法打开课件视频");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            ShowPreviewVideo = false;
            PreviewStatus = "课件画面加载失败，可继续编辑音频。";
            AppLog.Write("Unable to load editor preview", ex);
        }
        finally
        {
            if (ReferenceEquals(_previewCancellation, cancellation)) _previewCancellation = null;
        }
    }

    private void UpdatePlayback()
    {
        if (_sync is not { } sync) return;
        _updatingPosition = true;
        try { if (sync.HasAudio && !_scrubbing) Position = Math.Clamp(sync.AudioTime, 0, Duration); }
        finally { _updatingPosition = false; }
        sync.Tick(Position, IsPlaying);
        if (IsPlaying && (_playingSelection && Position >= SelectionEnd || sync.AudioEnded || sync.AudioFailed))
        {
            var endSelection = _playingSelection && Position >= SelectionEnd;
            Pause();
            if (endSelection) Position = SelectionEnd;
            if (sync.AudioFailed) Status = "音频播放失败。";
        }
        if (!ShowPreviewVideo) return;
        if (sync.VideoFailed)
        {
            sync.ClearVideo();
            ShowPreviewVideo = false;
            PreviewStatus = "课件画面已断开，可继续编辑音频。";
            if (!_reloadedPreview)
            {
                _reloadedPreview = true;
                _ = LoadPreviewAsync();
            }
        }
        else PreviewStatus = sync.VideoBuffering ? "正在缓冲课件画面…" : "课件 HDMI";
    }

    [RelayCommand]
    private void PlaySelection()
    {
        if (SelectedFile is null || Duration <= 0 || SelectionEnd <= SelectionStart) return;
        Position = SelectionStart;
        Play(true);
    }

    private void Play(bool selection)
    {
        if (!_editorActive || SelectedFile is null || Duration <= 0) return;
        try
        {
            if (!EnsureSync().PlayAudio(SelectedFile.FullPath, Position))
                throw new InvalidOperationException("无法播放此音频");
            _playingSelection = selection;
            IsPlaying = true;
        }
        catch (Exception ex) { Error(ex); }
    }

    [RelayCommand] private void TogglePlay()
    {
        if (IsPlaying) Pause();
        else
        {
            if (Position >= Duration - 0.05) Position = 0;
            Play(false);
        }
    }
    public void Pause()
    {
        _sync?.Pause();
        _playingSelection = false;
        IsPlaying = false;
    }
    public void MovePosition(double seconds) => Position = Math.Clamp(seconds, 0, Duration);
    public void BeginScrub() => _scrubbing = true;
    public void EndScrub()
    {
        if (!_scrubbing) return;
        _scrubbing = false;
        _sync?.Seek(Position);
    }
    [RelayCommand] private void GoToStart() => MovePosition(SelectionStart);
    [RelayCommand] private void GoToEnd() => MovePosition(SelectionEnd);
    [RelayCommand] private void SetStart() => SelectionStart = Math.Min(Position, SelectionEnd);
    [RelayCommand] private void SetEnd() => SelectionEnd = Math.Max(Position, SelectionStart);
    [RelayCommand] private void SelectAll() { SelectionStart = 0; SelectionEnd = Duration; }

    private bool IsValid(AudioClipRange range) => double.IsFinite(range.Start) && double.IsFinite(range.End) &&
        range.Start >= 0 && range.End <= Duration && range.End > range.Start;

    [RelayCommand]
    private void AddRange()
    {
        if (IsExporting) return;
        SelectedRange = null;
        var range = new AudioClipRange(SelectionStart, SelectionEnd, Name: RangeName.Trim());
        if (!IsValid(range))
        {
            Status = "请选择有效的音频区间。";
            return;
        }
        if (ClipRanges.Any(x => x.Start == range.Start && x.End == range.End))
        {
            Status = "这个选区已在片段列表里。";
            return;
        }
        RememberEdit();
        var index = 0;
        while (index < ClipRanges.Count && ClipRanges[index].Start <= range.Start) index++;
        ClipRanges.Insert(index, range);
        RangeName = "";
        SaveDraft();
        Status = $"已加入片段，共 {ClipRanges.Count} 段。";
    }

    partial void OnSelectedRangeChanged(AudioClipRange? value)
    {
        if (value is null) return;
        RangeName = value.Name;
        SelectionStart = value.Start;
        SelectionEnd = value.End;
        MovePosition(value.Start);
    }

    [RelayCommand]
    private void RemoveRange()
    {
        if (!IsExporting && SelectedRange is { } range) { RememberEdit(); ClipRanges.Remove(range); SaveDraft(); }
    }

    [RelayCommand]
    private async Task SaveClipAsync()
    {
        var file = SelectedFile;
        if (file is null || Duration <= 0) return;
        if (!CommitChanges() || !await _editGate.WaitAsync(0)) return;
        var queued = ClipRanges.Count > 0;
        var ranges = queued ? ClipRanges.Where(x => !x.Skip).ToArray() : [new AudioClipRange(SelectionStart, SelectionEnd)];
        var outputs = new List<string>(ranges.Length);
        var retry = _retryExport && queued;
        if (!retry) _exported.Clear();
        _retryExport = false;
        IsExporting = true;
        try
        {
            if (ranges.Length == 0 || ranges.Any(range => !IsValid(range))) throw new ArgumentException("请选择有效的音频区间。");
            Pause();
            var parent = AudioMetadataService.Read(file.FullPath);
            var fullSource = AudioMetadataService.FindFullCourseAudio(file.FullPath, parent);
            var name = FileNameService.SanitizeFileName(ClipName);
            var suffix = Guid.NewGuid().ToString("N")[..6];
            var folder = Path.Combine(_config.DownloadPath, "Clips");
            for (var index = 0; index < ranges.Length; index++)
            {
                var range = ranges[index];
                if (retry && _exported.TryGetValue(range, out var existingPath) && File.Exists(existingPath)) continue;
                var number = queued ? $"-{index + 1:00}" : "";
                var title = string.IsNullOrWhiteSpace(range.Name) ? name : FileNameService.SanitizeFileName(range.Name);
                var target = Path.Combine(folder, $"{title}{number}-{suffix}.mp3");
                Status = $"正在导出第 {index + 1}/{ranges.Length} 段…";
                var shift = fullSource == null ? 0 : parent.Start;
                await _tools.SaveClipAsync(fullSource ?? file.FullPath, target, range.Start + shift, range.End + shift);
                try
                {
                    await AudioMetadataService.WriteAsync(target, parent with
                    {
                        Start = parent.ToCourseTime(range.Start), End = parent.ToCourseTime(range.End),
                        Duration = range.End - range.Start, IsClip = true, OriginalName = Path.GetFileName(target),
                        Source = fullSource ?? parent.Source, AbsoluteTime = true
                    });
                }
                catch
                {
                    File.Delete(target);
                    throw;
                }
                outputs.Add(target);
                _exported[range] = target;
            }
            Status = $"已导出 {outputs.Count} 个 MP3 片段。";
        }
        catch (Exception ex)
        {
            _retryExport = queued;
            if (outputs.Count == 0) Error(ex);
            else Error(new InvalidOperationException($"已导出 {outputs.Count} 段，其余片段可重试。{ex.Message}", ex));
        }
        finally
        {
            if (outputs.Count > 0) Refresh();
            IsExporting = false;
            _editGate.Release();
        }
    }

    [RelayCommand]
    private void Recognize()
    {
        if (SelectedFile is null) return;
        try { Status = Speech.Enqueue(SelectedFile.FullPath, Provider) ? "识别任务已加入队列。" : "本任务已在队列中。"; }
        catch (Exception ex) { Error(ex); }
    }

    public void RecognizeBatch(IEnumerable<AudioEntry> files)
    {
        int count = files.Count(file => Speech.Enqueue(file.FullPath, Provider));
        Status = $"已加入 {count} 个整段识别任务。";
    }

    [RelayCommand] private void Retry(SpeechTaskItem item) => Speech.Retry(item);
    [RelayCommand] private void Cancel(SpeechTaskItem item) => Speech.Cancel(item);
    [RelayCommand] private async Task OpenOutputAsync(SpeechTaskItem item)
    {
        try { Directory.CreateDirectory(item.Output); await _launcher.OpenFolderAsync(item.Output); }
        catch (Exception ex) { Error(ex); }
    }
    [RelayCommand]
    private async Task PlayCourseAsync(SpeechTaskItem? item)
    {
        if (item?.IsCompleted != true) return;
        if (!File.Exists(item.Source) || item.SourceHash != null && _library.Lookup(item.Source) is { } file && item.SourceHash != file.Fingerprint)
        {
            Status = "识别任务关联的音频文件已变更或不存在。";
            _notifications.Show("无法打开播放器", Status, AppNotificationKind.Warning);
            return;
        }
        using var cancellation = new CancellationTokenSource();
        _playbackCancellation = cancellation;
        SelectedTask = item;
        try
        {
            await _coursePlayer.OpenTranscriptAsync(item, _navigation.CurrentRoute, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { Error(ex); }
        finally { if (ReferenceEquals(_playbackCancellation, cancellation)) _playbackCancellation = null; }
    }
    [RelayCommand] private async Task OpenLibraryAsync()
    {
        try { await _launcher.OpenFolderAsync(_config.DownloadPath); }
        catch (Exception ex) { Error(ex); }
    }
    [RelayCommand]
    private void SaveSettings()
    {
        try
        {
            Settings.Save();
            Status = "音频与识别设置已保存。";
            _notifications.Show("已保存配置", "可在音频库选择识别方式。", AppNotificationKind.Success);
        }
        catch (Exception ex) { Error(ex); }
    }
    partial void OnSelectedTaskChanged(SpeechTaskItem? value)
    {
        try
        {
            var text = value is null ? "" : Path.Combine(value.Output, "transcript.txt");
            Transcript = File.Exists(text) ? File.ReadAllText(text) : "完成后可在这里查看正文，TXT / SRT 会自动保存在任务输出目录。";
        }
        catch (Exception ex) { Error(ex); }
    }
    private void Error(Exception ex) { Status = ex.Message; _notifications.Show("音频操作失败", ex.Message, AppNotificationKind.Error); }
    private void OnSpeechCompleted(object? sender, SpeechTaskItem item) { if (SelectedTask == item) OnSelectedTaskChanged(item); }
    public void Dispose()
    {
        _library.Changed -= SyncFiles;
        Speech.Completed -= OnSpeechCompleted;
        Speech.Changed -= RefreshSpeech;
        _waveCancellation?.Cancel();
        CancelOpeningPlayer();
        DeactivateEditor();
    }
}
