using System.Collections.ObjectModel;
using System.Threading.Channels;
using iLearn.Models;

namespace iLearn.Downloads;

public sealed class DownloadQueueService
{
    private readonly IDownloadEngine _engine;
    private readonly DownloadHistory? _history;
    private readonly Dictionary<string, DownloadRecord> _records = new();
    public event Action? StatusChanged;
    public IEnumerable<DownloadTaskSnapshot> History => _history == null ? Tasks : _records.Values.OrderByDescending(x => x.Updated).Select(x => x.Snapshot());
    private readonly AppConfig _appConfig;
    private readonly Channel<QueuedDownload> _channel = Channel.CreateUnbounded<QueuedDownload>();
    private readonly ObservableCollection<DownloadTaskSnapshot> _tasks = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DownloadRequest> _requests = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> _cancellations = new();
    private readonly Dictionary<string, Guid> _activeRuns = new();
    private readonly HashSet<string> _removedActiveRuns = [];
    private readonly HashSet<Guid> _pauseRequests = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _concurrencyGate = new();
    private readonly object _tasksGate = new();
    private readonly SynchronizationContext? _collectionContext;
    private TaskCompletionSource _capacityChanged = CreateCapacityChangedSignal();
    private int _runningDownloads;
    private int _processorStarted;

    public DownloadQueueService(IDownloadEngine engine)
        : this(engine, new AppConfig())
    {
    }

    public DownloadQueueService(IDownloadEngine engine, AppConfig appConfig, DownloadHistory? history = null)
    {
        _engine = engine;
        _appConfig = appConfig;
        _collectionContext = SynchronizationContext.Current;
        Tasks = new ReadOnlyObservableCollection<DownloadTaskSnapshot>(_tasks);
        _history = history;
        if (history != null)
        {
            history.Library.AccountChanged += Restore;
            history.Library.Changed += RelinkCompleted;
            Restore();
        }
    }

    private void Restore()
    {
        foreach (var token in _cancellations.Values) token.Cancel();
        _records.Clear();
        _requests.Clear();
        _tasks.Clear();
        foreach (var row in _history!.Load())
        {
            _records[row.Id] = row;
            _requests[row.Id] = row.Request();
            _tasks.Add(row.Snapshot());
        }
        StatusChanged?.Invoke();
    }

    private void RelinkCompleted()
    {
        if (_history == null || _records.Count == 0) return;
        var files = _history.Library.Files();
        foreach (var row in _records.Values.Where(r => r.Status == DownloadTaskStatus.Completed && !File.Exists(r.Path)))
        {
            var old = files.FirstOrDefault(x => x.Path == row.Path);
            if (old == null || string.IsNullOrEmpty(old.Fingerprint)) continue;
            var matches = files.Where(x => x.Present && !x.IsClip && x.ResourceId == row.ResourceId &&
                x.Fingerprint == old.Fingerprint && File.Exists(x.Path)).ToArray();
            if (matches.Length != 1) continue;
            row.Path = matches[0].Path;
            _history.Save(row);
            _requests[row.Id] = row.Request();
            if (GetStatus(row.Id) != null) Upsert(row.Snapshot());
        }
        StatusChanged?.Invoke();
    }

    public async Task ForgetAsync(string id)
    {
        await _gate.WaitAsync();
        try
        {
            if (_activeRuns.ContainsKey(id)) return;
            if (_records.TryGetValue(id, out var row) && row.Status is DownloadTaskStatus.Failed or DownloadTaskStatus.Paused &&
                !_requests.Values.Any(x => x.Id != id && x.ResourceId == row.ResourceId &&
                    (_activeRuns.ContainsKey(x.Id) || GetStatus(x.Id) == DownloadTaskStatus.Paused)))
                RemoveCancelledParts(row.Path);
            _history?.Delete(id);
            _records.Remove(id);
            _requests.TryRemove(id, out _);
            Remove(id);
            StatusChanged?.Invoke();
        }
        finally { _gate.Release(); }
    }

    private void EnsureAvailable(DownloadRequest request)
    {
        if (request.ResourceId == null) return;
        if (_requests.Values.Any(x => x.ResourceId == request.ResourceId && x.Id != request.Id &&
            (_activeRuns.ContainsKey(x.Id) || GetStatus(x.Id) == DownloadTaskStatus.Paused)))
            throw new InvalidOperationException("此录音已加入队列，请在任务中心继续。");
        if (!request.Replace && File.Exists(Path.Combine(request.OutputDirectory, request.FileName)))
            throw new InvalidOperationException("整课录音已存在。");
    }

    public ReadOnlyObservableCollection<DownloadTaskSnapshot> Tasks { get; }

    public int ActiveCount => CountByStatus(DownloadTaskStatus.Downloading);

    public int FailedCount => CountByStatus(DownloadTaskStatus.Failed);

    public int CompletedCount => CountByStatus(DownloadTaskStatus.Completed);

    public double TotalBytesPerSecond
    {
        get
        {
            lock (_tasksGate)
            {
                return _tasks
                    .Where(item => item.Status == DownloadTaskStatus.Downloading)
                    .Sum(item => item.BytesPerSecond);
            }
        }
    }

    public async Task EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        CancellationTokenSource downloadCancellation;
        Guid runId;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_activeRuns.ContainsKey(request.Id))
            {
                throw new InvalidOperationException($"Download task '{request.Id}' already exists.");
            }

            EnsureAvailable(request);
            Directory.CreateDirectory(request.OutputDirectory);
            _requests[request.Id] = request;
            downloadCancellation = new CancellationTokenSource();
            _cancellations[request.Id] = downloadCancellation;
            runId = Guid.NewGuid();
            _activeRuns[request.Id] = runId;
            Upsert(DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Queued));
        }
        finally
        {
            _gate.Release();
        }

        await _channel.Writer.WriteAsync(new QueuedDownload(request, downloadCancellation, runId));
        EnsureProcessorStarted();
    }

    public async Task CancelAsync(string id, CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? cancellation = null;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_activeRuns.ContainsKey(id))
                return;

            _cancellations.TryGetValue(id, out cancellation);
            if (_history != null && _requests.TryGetValue(id, out var request) && request.ResourceId != null && !_removedActiveRuns.Contains(id))
                Upsert(DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Cancelled));
            _requests.TryRemove(id, out _);
            _removedActiveRuns.Add(id);
            if (_history == null) Remove(id);
            cancellation?.Cancel();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CancelAllAsync(CancellationToken cancellationToken = default)
    {
        string[] ids;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ids = _activeRuns.Keys.ToArray();
        }
        finally
        {
            _gate.Release();
        }
        foreach (var id in ids)
            await CancelAsync(id, cancellationToken);
    }

    public async Task PauseAsync(string id)
    {
        await _gate.WaitAsync();
        try
        {
            if (!_activeRuns.TryGetValue(id, out var runId) || _removedActiveRuns.Contains(id)) return;
            _pauseRequests.Add(runId);
            var request = _requests[id];
            Upsert(DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Cancelling));
            _cancellations[id].Cancel();
        }
        finally { _gate.Release(); }
    }

    public void UpdateMaxConcurrentDownloads(int value)
    {
        if (value < 1)
            return;

        _appConfig.MaxConcurrentDownloads = Math.Clamp(value, 1, 10);
        SignalCapacityChanged();
    }

    public void ClearCompleted()
    {
        if (_collectionContext is not null && SynchronizationContext.Current != _collectionContext)
        {
            _collectionContext.Post(_ => ClearCompletedCore(), null);
            return;
        }

        ClearCompletedCore();
    }

    public async Task RetryFailedAsync(CancellationToken cancellationToken = default)
    {
        List<string> failedIds;
        lock (_tasksGate)
        {
            failedIds = _tasks
                .Where(item => item.Status == DownloadTaskStatus.Failed)
                .Select(item => item.Id)
                .ToList();
        }

        foreach (var id in failedIds)
            await RetryAsync(id, cancellationToken);
    }

    public async Task RetryAsync(string id, CancellationToken cancellationToken = default)
    {
        DownloadRequest request;
        CancellationTokenSource downloadCancellation;
        Guid runId;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_requests.TryGetValue(id, out var storedRequest))
                throw new InvalidOperationException($"Download task '{id}' does not exist.");

            request = storedRequest;
            EnsureAvailable(request);

            if (_activeRuns.ContainsKey(id))
                throw new InvalidOperationException($"Download task '{id}' is still active.");

            if (GetStatus(id) is not DownloadTaskStatus.Failed and not DownloadTaskStatus.Cancelled and not DownloadTaskStatus.Paused &&
                !(GetStatus(id) == DownloadTaskStatus.Completed && !File.Exists(Path.Combine(request.OutputDirectory, request.FileName))))
                throw new InvalidOperationException($"Download task '{id}' cannot be retried.");

            downloadCancellation = new CancellationTokenSource();
            _cancellations[id] = downloadCancellation;
            runId = Guid.NewGuid();
            _activeRuns[id] = runId;
            Upsert(DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Queued));
        }
        finally
        {
            _gate.Release();
        }

        await _channel.Writer.WriteAsync(new QueuedDownload(request, downloadCancellation, runId));
        EnsureProcessorStarted();
    }

    private void EnsureProcessorStarted()
    {
        if (Interlocked.Exchange(ref _processorStarted, 1) == 0)
            _ = Task.Run(ProcessQueueAsync);
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var queuedDownload in _channel.Reader.ReadAllAsync())
        {
            try
            {
                await WaitForDownloadSlotAsync(queuedDownload.Cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                await CompleteActiveRunAsync(queuedDownload.Request.Id, queuedDownload.RunId,
                    queuedDownload.Cancellation,
                    DownloadTaskSnapshot.FromRequest(queuedDownload.Request, DownloadTaskStatus.Cancelled));
                continue;
            }
            _ = Task.Run(() => ProcessRequestAsync(queuedDownload));
        }
    }

    private async Task ProcessRequestAsync(QueuedDownload queuedDownload)
    {
        var request = queuedDownload.Request;
        var cancellation = queuedDownload.Cancellation;
        var runId = queuedDownload.RunId;
        var finalSnapshot = DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Cancelled);
        var lastSnapshot = finalSnapshot;
        var outputPath = Path.Combine(request.OutputDirectory, request.FileName);
        try
        {
            if (cancellation.IsCancellationRequested)
                throw new OperationCanceledException(cancellation.Token);

            TryUpsertForRun(request.Id, runId, DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Downloading));
            await _engine.DownloadAsync(
                request,
                outputPath,
                new InlineProgress(snapshot =>
                {
                    lastSnapshot = snapshot;
                    TryUpsertForRun(request.Id, runId, snapshot);
                }),
                cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            var savedFile = new FileInfo(outputPath);
            finalSnapshot = lastSnapshot with
            {
                Status = DownloadTaskStatus.Completed, BytesPerSecond = 0, ErrorMessage = null,
                SavedFileBytes = request.ExtractAudio && savedFile.Exists ? savedFile.Length : null
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            finalSnapshot = lastSnapshot with { Status = DownloadTaskStatus.Cancelled, BytesPerSecond = 0 };
        }
        catch (Exception ex)
        {
            finalSnapshot = lastSnapshot with
            {
                Status = DownloadTaskStatus.Failed,
                BytesPerSecond = 0,
                ErrorMessage = $"{request.FileName}: {ex.Message}"
            };
        }
        finally
        {
            await CompleteActiveRunAsync(request.Id, runId, cancellation, finalSnapshot);
            ReleaseDownloadSlot();
        }
    }

    private async Task WaitForDownloadSlotAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task waitForCapacity;
            lock (_concurrencyGate)
            {
                if (_runningDownloads < GetMaxConcurrentDownloads())
                {
                    _runningDownloads++;
                    return;
                }

                waitForCapacity = _capacityChanged.Task;
            }

            await waitForCapacity.WaitAsync(cancellationToken);
        }
    }

    private void ReleaseDownloadSlot()
    {
        lock (_concurrencyGate)
        {
            if (_runningDownloads > 0)
                _runningDownloads--;
        }

        SignalCapacityChanged();
    }

    private int GetMaxConcurrentDownloads()
    {
        return Math.Clamp(_appConfig.MaxConcurrentDownloads, 1, 10);
    }

    private void SignalCapacityChanged()
    {
        lock (_concurrencyGate)
        {
            _capacityChanged.TrySetResult();
            _capacityChanged = CreateCapacityChangedSignal();
        }
    }

    private static TaskCompletionSource CreateCapacityChangedSignal()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task CompleteActiveRunAsync(
        string id,
        Guid runId,
        CancellationTokenSource cancellation,
        DownloadTaskSnapshot finalSnapshot)
    {
        await _gate.WaitAsync();
        try
        {
            if (_activeRuns.TryGetValue(id, out var currentRun)
                && currentRun == runId)
            {
                var paused = _pauseRequests.Remove(runId);
                if (_removedActiveRuns.Remove(id))
                {
                    if (finalSnapshot.ResourceId != null || finalSnapshot.OutputPath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                        RemoveCancelledParts(finalSnapshot.OutputPath);
                }
                else Upsert(paused && finalSnapshot.Status == DownloadTaskStatus.Cancelled
                        ? finalSnapshot with { Status = DownloadTaskStatus.Paused } : finalSnapshot);
                _activeRuns.Remove(id);
            }

            if (_cancellations.TryGetValue(id, out var current)
                && ReferenceEquals(current, cancellation))
            {
                _cancellations.TryRemove(id, out _);
                current.Dispose();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void RemoveCancelledParts(string output)
    {
        try
        {
            foreach (var part in new[] { output + ".part", output + ".teacher.part" })
                foreach (var path in new[] { part, part + ".resume.json", part + ".ready" }) File.Delete(path);
        }
        catch (Exception ex) { iLearn.Services.AppLog.Write("Remove cancelled download", ex); }
    }

    private void TryUpsertForRun(string id, Guid runId, DownloadTaskSnapshot snapshot)
    {
        _gate.Wait();
        try
        {
            if (!_activeRuns.TryGetValue(id, out var currentRun) || currentRun != runId ||
                _removedActiveRuns.Contains(id) || _pauseRequests.Contains(runId))
                return;

            Upsert(snapshot);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Upsert(DownloadTaskSnapshot snapshot)
    {
        if (_collectionContext is not null && SynchronizationContext.Current != _collectionContext)
        {
            _collectionContext.Post(_ => UpsertCore(snapshot), null);
            return;
        }

        UpsertCore(snapshot);
    }

    private void Remove(string id)
    {
        if (_collectionContext is not null && SynchronizationContext.Current != _collectionContext)
        {
            _collectionContext.Post(_ => RemoveCore(id), null);
            return;
        }

        RemoveCore(id);
    }

    private void UpsertCore(DownloadTaskSnapshot snapshot)
    {
        if (_history != null)
        {
            if (!_records.TryGetValue(snapshot.Id, out var row))
            {
                if (!_requests.TryGetValue(snapshot.Id, out var request)) return;
                if (request.ResourceId != null) _records[request.Id] = row = _history.Start(request);
            }
            if (row != null)
            {
                if (row.Status == DownloadTaskStatus.Cancelled && snapshot.Status != DownloadTaskStatus.Queued) return;
                var save = row.Status != snapshot.Status || (DateTime.Now - row.Updated).TotalSeconds >= 3;
                if (snapshot.Status == DownloadTaskStatus.Queued) row.Attempts++;
                if (snapshot.BytesReceived > 0 || snapshot.TotalBytes > 0)
                {
                    row.Received = snapshot.BytesReceived;
                    row.Total = snapshot.TotalBytes;
                    row.Source = snapshot.Perspective;
                }
                row.Status = snapshot.Status;
                row.Error = snapshot.ErrorMessage;
                row.Saved = snapshot.SavedFileBytes;
                if (save)
                {
                    row.Updated = DateTime.Now;
                    try { _history.Save(row); }
                    catch (Exception ex) { iLearn.Services.AppLog.Write("Download history", ex); }
                    if (snapshot.Status == DownloadTaskStatus.Completed) _ = _history.IndexAsync(row.Path);
                }
                snapshot = snapshot with { Updated = row.Updated, Attempts = row.Attempts, ResourceId = row.ResourceId,
                    BytesReceived = row.Received, TotalBytes = row.Total, Perspective = row.Source };
            }
        }
        lock (_tasksGate)
        {
            for (var index = 0; index < _tasks.Count; index++)
            {
                if (_tasks[index].Id == snapshot.Id)
                {
                    var prior = _tasks[index].Status;
                    _tasks[index] = snapshot;
                    if (prior != snapshot.Status) StatusChanged?.Invoke();
                    return;
                }
            }

            _tasks.Add(snapshot);
            StatusChanged?.Invoke();
        }
    }

    private DownloadTaskStatus? GetStatus(string id)
    {
        lock (_tasksGate)
        {
            return _tasks.FirstOrDefault(task => task.Id == id)?.Status;
        }
    }

    private void RemoveCore(string id)
    {
        lock (_tasksGate)
        {
            var item = _tasks.FirstOrDefault(task => task.Id == id);
            if (item is not null)
                _tasks.Remove(item);
        }
    }

    private int CountByStatus(DownloadTaskStatus status)
    {
        lock (_tasksGate)
        {
            return _tasks.Count(item => item.Status == status);
        }
    }

    private void ClearCompletedCore()
    {
        lock (_tasksGate)
        {
            foreach (var item in _tasks.Where(item => item.Status == DownloadTaskStatus.Completed).ToList())
                _tasks.Remove(item);
        }
    }

    private sealed class InlineProgress : IProgress<DownloadTaskSnapshot>
    {
        private readonly Action<DownloadTaskSnapshot> _report;

        public InlineProgress(Action<DownloadTaskSnapshot> report)
        {
            _report = report;
        }

        public void Report(DownloadTaskSnapshot value)
        {
            _report(value);
        }
    }

    private sealed record QueuedDownload(DownloadRequest Request, CancellationTokenSource Cancellation, Guid RunId);
}
