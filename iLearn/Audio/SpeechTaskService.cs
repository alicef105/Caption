using Avalonia.Threading;
using System.Text.Json.Serialization;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace iLearn.Audio;

public sealed record SpeechProvider(string Id, string Name, int SettingsTab)
{
    public static IReadOnlyList<SpeechProvider> All { get; } =
    [
        new("tencent-standard", "腾讯云录音文件识别（普通版）", 0),
        new("tencent", "腾讯云录音文件识别（极速版）", 0),
        new("baidu", "百度录音文件识别", 1),
        new("xunfei", "讯飞录音文件转写（标准版）", 2),
        new("baidu-short", "百度短语音识别", 1),
        new("local", "本地识别（兼容 Whisper API）", 3)
    ];
}

public sealed partial class SpeechTaskItem : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Source { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Output { get; set; } = "";
    public long StartMs { get; set; }
    public long? EndMs { get; set; }
    public string? SourceHash { get; set; }
    public string? GroupId { get; set; }
    public bool IsMerged { get; set; }
    public string? SegmentName { get; set; }
    public string? ResourceId { get; set; }
    public string? Account { get; set; }
    public string? LastState { get; set; }
    [JsonIgnore] public string Key => $"{Source}|{Provider}|{StartMs}|{EndMs}";
    [JsonIgnore] public string Name => Path.GetFileName(Source) + (IsMerged ? " · 合并字幕" : "") + (EndMs != null ? $" · {SegmentName} {RangeLabel}" : "");
    [JsonIgnore] public string RangeLabel => EndMs is long end ? $"{TimeSpan.FromMilliseconds(StartMs):hh\\:mm\\:ss}–{TimeSpan.FromMilliseconds(end):hh\\:mm\\:ss}" : "完整文件";
    [JsonIgnore] public string VersionLabel => IsMerged ? $"片段合集 · {ProviderName}" : $"{(EndMs == null ? Path.GetFileNameWithoutExtension(Source) : RangeLabel)} · {ProviderName}";
    [JsonIgnore] public bool CanRetry => !IsMerged && Provider != "paraformer" && !IsCompleted && LastState is "cancelled" or "failed" or "interrupted";
    [JsonIgnore] public bool CanCancel => !IsCompleted && LastState is "queued" or "running";
    public bool IsCurrentSource(MediaRecord? media) => media is { Present: true, Calibrated: true } &&
        (string.IsNullOrEmpty(SourceHash) || media.Fingerprint == SourceHash) && (ResourceId == null || media.ResourceId == ResourceId);
    public void State(string value)
    {
        LastState = value;
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(IsCompleted));
    }
    [JsonIgnore]
    public string ProviderName => Provider == "paraformer" ? "历史字幕" :
        SpeechProvider.All.FirstOrDefault(p => p.Id == Provider)?.Name ?? Provider;
    [JsonIgnore]
    public bool IsCompleted => (LastState == "completed" || LastState == null) && Progress >= 100 && (File.Exists(Path.Combine(Output, "transcript-original-time.srt")) ||
        File.Exists(Path.Combine(Output, "transcript.json")) || File.Exists(Path.Combine(Output, "transcript.srt")));
    [ObservableProperty] private string _status = "等待中";
    [ObservableProperty] private double _progress;
    partial void OnProgressChanged(double value) => OnPropertyChanged(nameof(IsCompleted));
}

public sealed class SpeechTaskService : IDisposable
{
    private readonly AudioSettings _settings;
    private readonly AudioTools _tools;
    private readonly CourseLibrary _library;
    private readonly object _saveGate = new();
    private Task _saving = Task.CompletedTask;
    private long _lastSave;
    private readonly Channel<SpeechTaskItem> _queue = Channel.CreateUnbounded<SpeechTaskItem>();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _active;
    private SpeechTaskItem? _activeItem;
    private Process? _worker;
    private string? _workerPython;
    private readonly HashSet<string> _pending = [];
    private static string HistoryPath => Path.Combine(Path.GetDirectoryName(AudioSettings.SettingsPath)!, "speech-tasks.json");
    public ObservableCollection<SpeechTaskItem> Tasks { get; } = [];
    public event EventHandler<SpeechTaskItem>? Completed;
    public event Action? Changed;

    public SpeechTaskService(AudioSettings settings, AudioTools tools, CourseLibrary library)
    {
        _settings = settings;
        _tools = tools;
        _library = library;
        library.Changed += RestorePaths;
        if (File.Exists(HistoryPath))
        {
            try
            {
                foreach (var item in JsonSerializer.Deserialize<List<SpeechTaskItem>>(File.ReadAllText(HistoryPath)) ?? [])
                {
                    if (!item.IsCompleted && item.LastState is not ("failed" or "cancelled"))
                    {
                        item.State("interrupted");
                        item.Status = item.Provider == "paraformer" ? "历史任务，无法继续" : "已中断，可重试";
                    }
                    Tasks.Add(item);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException) { Services.AppLog.Write("Speech history load failed", ex); }
        }
        _ = ProcessQueueAsync();
    }

    private void RestorePaths()
    {
        var files = _library.Files().Where(f => f.Present && f.Kind == "audio").ToArray();
        var changed = false;
        foreach (var task in Tasks.Where(t => !_pending.Contains(t.Key) && (t.Account == null || t.Account == _library.Account)))
        {
            var media = files.FirstOrDefault(f => f.Path == task.Source);
            if (media == null && task.SourceHash != null)
            {
                var options = files.Where(f => f.Fingerprint == task.SourceHash && f.ResourceId == task.ResourceId).ToArray();
                if (options.Length == 1) { media = options[0]; task.Source = media.Path; changed = true; }
            }
            if (media == null) continue;
            if (task.SourceHash == null) { task.SourceHash = media.Fingerprint; changed = true; }
            if (task.SourceHash == media.Fingerprint && task.ResourceId != media.ResourceId)
            { task.ResourceId = media.ResourceId; changed = true; }
        }
        if (changed) SaveHistory();
    }

    public bool Enqueue(string source, string provider, AudioClipRange? range = null, string? group = null)
    {
        if (provider == "local" && (string.IsNullOrWhiteSpace(_settings.LocalEndpoint) || string.IsNullOrWhiteSpace(_settings.LocalModel)))
            throw new InvalidOperationException("请先在“语音识别配置 → 本地识别”填写本机接口地址和模型名称。");
        var full = Path.GetFullPath(source);
        if (!File.Exists(full)) throw new FileNotFoundException("音频文件不存在", full);
        var media = _library.Lookup(full);
        var task = new SpeechTaskItem
        {
            Source = full, Provider = provider, StartMs = (long)Math.Round((range?.Start ?? 0) * 1000),
            EndMs = range == null ? null : (long)Math.Round(range.End * 1000), SegmentName = range?.Name, GroupId = group,
            SourceHash = media?.Fingerprint, ResourceId = media?.ResourceId, Account = _library.Account,
            Output = Path.Combine(Path.GetDirectoryName(full)!, "Transcripts", Path.GetFileNameWithoutExtension(full) + "-" + provider + "-" + Guid.NewGuid().ToString("N")[..8])
        };
        if (!_pending.Add(task.Key)) return false;
        task.State("queued");
        Tasks.Insert(0, task);
        SaveHistory();
        return _queue.Writer.TryWrite(task);
    }

    public void Retry(SpeechTaskItem item)
    {
        if (item.Provider == "paraformer") { item.Status = "仅保留历史结果，请在音频库选择识别方式重新识别"; return; }
        if (!item.CanRetry || !_pending.Add(item.Key)) return;
        item.State("queued");
        item.Status = "等待重试";
        item.Progress = 0;
        SaveHistory();
        _queue.Writer.TryWrite(item);
    }

    public void Cancel(SpeechTaskItem item)
    {
        if (!item.CanCancel) return;
        item.State("cancelled");
        if (item == _activeItem) _active?.Cancel();
        else if (_pending.Contains(item.Key)) item.Status = "已取消";
        SaveHistory();
    }

    private void SaveHistory()
    {
        Changed?.Invoke();
        var json = JsonSerializer.Serialize(Tasks);
        lock (_saveGate)
        {
            _saving = _saving.ContinueWith(_ =>
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
                    File.WriteAllText(HistoryPath + ".tmp", json);
                    File.Move(HistoryPath + ".tmp", HistoryPath, true);
                }
                catch (Exception ex) { Services.AppLog.Write("Speech history save failed", ex); }
            }, TaskScheduler.Default);
        }
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            await foreach (var item in _queue.Reader.ReadAllAsync(_lifetime.Token))
            {
                var cancelled = await Dispatcher.UIThread.InvokeAsync(() => item.Status == "已取消");
                if (cancelled)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { _pending.Remove(item.Key); SaveHistory(); });
                    continue;
                }
                _activeItem = item;
                _active = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                try { await Dispatcher.UIThread.InvokeAsync(() => item.State("running")); await RunAsync(item, _active.Token); }
                catch (Exception) when (_active.IsCancellationRequested) { await UpdateAsync(item, "已取消，可重试", state: "cancelled"); }
                catch (Exception ex) { await UpdateAsync(item, "失败：" + ex.Message, state: "failed"); StopWorker(); }
                finally
                {
                    if (_active.IsCancellationRequested) CleanWorkingAudio(item.Output);
                    _active.Dispose();
                    _active = null;
                    _activeItem = null;
                    await Dispatcher.UIThread.InvokeAsync(() => { _pending.Remove(item.Key); SaveHistory(); });
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private Task UpdateAsync(SpeechTaskItem item, string status, double? progress = null, string? state = null) => Dispatcher.UIThread.InvokeAsync(() =>
    {
        item.Status = status;
        if (progress.HasValue) item.Progress = progress.Value;
        if (state != null) item.State(state);
        if (state != null || Environment.TickCount64 - _lastSave >= 3000)
        {
            _lastSave = Environment.TickCount64;
            SaveHistory();
        }
    }).GetTask();

    private async Task MergeSubtitlesAsync(SpeechTaskItem item)
    {
        if (item.GroupId == null) return;
        var parts = await Dispatcher.UIThread.InvokeAsync(() => Tasks.Where(x => x.GroupId == item.GroupId).OrderBy(x => x.StartMs).ToArray());
        if (parts.Length < 2 || parts.Any(x => x.IsMerged || !x.IsCompleted)) return;
        var folder = Path.Combine(Path.GetDirectoryName(item.Output)!, "merged-" + item.GroupId);
        Directory.CreateDirectory(folder);
        var cues = new List<iLearn.Models.SubtitleCue>();
        foreach (var part in parts)
        {
            var lines = await Services.SubtitleService.LoadTranscriptAsync(part.Output, part.StartMs / 1000d, true,
                CancellationToken.None, preferRelative: true);
            cues.AddRange(lines);
        }
        static string Stamp(double seconds) => TimeSpan.FromMilliseconds(Math.Round(seconds * 1000)).ToString(@"hh\:mm\:ss\,fff");
        string Srt(double offset) => string.Join("\n\n", cues.Select((x, i) =>
            $"{i + 1}\n{Stamp(x.Start + offset)} --> {Stamp(x.End + offset)}\n{x.Text}")) + "\n";
        await File.WriteAllTextAsync(Path.Combine(folder, "transcript.txt"), string.Join("\n", cues.Select(x => x.Text)));
        await File.WriteAllTextAsync(Path.Combine(folder, "transcript.srt"), Srt(0));
        var metadata = AudioMetadataService.Read(item.Source);
        if (metadata.Start > 0)
            await File.WriteAllTextAsync(Path.Combine(folder, "transcript-original-time.srt"), Srt(metadata.Start));
        var result = new SpeechTaskItem
        {
            Source = item.Source, SourceHash = item.SourceHash, ResourceId = item.ResourceId, Account = item.Account,
            Provider = item.Provider, Output = folder, Status = $"已合并 {parts.Length} 段，保留原时间间隔",
            Progress = 100, GroupId = item.GroupId, IsMerged = true, LastState = "completed"
        };
        await Dispatcher.UIThread.InvokeAsync(() => { Tasks.Insert(0, result); SaveHistory(); Completed?.Invoke(this, result); });
    }

    private async Task RunAsync(SpeechTaskItem item, CancellationToken token)
    {
        await UpdateAsync(item, "正在启动识别…");
        var snapshot = await Dispatcher.UIThread.InvokeAsync(() => JsonSerializer.Deserialize<AudioSettings>(JsonSerializer.Serialize(_settings))!);
        snapshot.FfmpegPath = await _tools.FfmpegAsync(token);
        if (_worker is null || _worker.HasExited || _workerPython != snapshot.PythonPath)
        {
            StopWorker();
            var script = Path.Combine(AppContext.BaseDirectory, "Speech", "worker.py");
            var info = AudioTools.StartInfo(snapshot.PythonPath, "-u", script);
            info.RedirectStandardInput = true;
            info.Environment["PYTHONIOENCODING"] = "utf-8";
            info.Environment["PYTHONUTF8"] = "1";
            _worker = Process.Start(info) ?? throw new InvalidOperationException("无法启动 Python");
            _workerPython = snapshot.PythonPath;
            // Keep worker diagnostics separate from the JSON protocol.
            var worker = _worker;
            _ = Task.Run(async () => { try { while (await worker.StandardError.ReadLineAsync() is not null) { } } catch (Exception) { } });
        }
        using var registration = token.Register(StopWorker);
        var process = _worker ?? throw new OperationCanceledException(token);
        var metadata = AudioMetadataService.Read(item.Source);
        if (item.EndMs is long end)
            metadata = metadata with { Start = metadata.Start + item.StartMs / 1000d, End = metadata.Start + end / 1000d,
                IsClip = true, Duration = (end - item.StartMs) / 1000d };
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
        {
            source = item.Source, output = item.Output, provider = item.Provider, settings = snapshot, metadata, startMs = item.StartMs, endMs = item.EndMs
        }));
        await process.StandardInput.FlushAsync(token);
        while (await process.StandardOutput.ReadLineAsync(token) is { } line)
        {
            JsonDocument message;
            try { message = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (message)
            {
                var data = message.RootElement;
                if (!data.TryGetProperty("type", out var type)) continue;
                var text = data.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                var progress = data.TryGetProperty("progress", out var p) ? p.GetDouble() : (double?)null;
                await UpdateAsync(item, text, progress, type.GetString() == "completed" ? "completed" : null);
                if (type.GetString() == "completed")
                {
                    await Dispatcher.UIThread.InvokeAsync(() => Completed?.Invoke(this, item));
                    try { await MergeSubtitlesAsync(item); }
                    catch (Exception ex) { Services.AppLog.Write("Subtitle merge", ex); await UpdateAsync(item, "已识别，合并失败，请查看各片段字幕"); }
                    return;
                }
                if (type.GetString() == "error") throw new InvalidOperationException(text);
            }
        }
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("识别进程意外退出，请检查 Python 环境及依赖安装");
    }

    private static void CleanWorkingAudio(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (var folder in Directory.EnumerateDirectories(directory, ".asr-*"))
                foreach (var path in Directory.EnumerateFiles(folder, "*.wav"))
                    if (Path.GetFileName(path) is "normalized.wav" or "normalizing.wav" || Path.GetFileName(path).StartsWith("chunk-"))
                        File.Delete(path);
        }
        catch (Exception ex) { Services.AppLog.Write("Clean speech temporary audio", ex); }
    }

    private void StopWorker()
    {
        var worker = Interlocked.Exchange(ref _worker, null);
        if (worker is null) return;
        try { if (!worker.HasExited) worker.Kill(true); } catch (InvalidOperationException) { }
        worker.Dispose();
    }
    public void Dispose()
    {
        _library.Changed -= RestorePaths;
        _lifetime.Cancel(); StopWorker(); _lifetime.Dispose();
        _saving.GetAwaiter().GetResult();
    }
}
