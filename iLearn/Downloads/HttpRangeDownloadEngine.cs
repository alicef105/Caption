using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using iLearn.Audio;
using iLearn.Models;
using iLearn.Services;

namespace iLearn.Downloads;

public sealed class HttpRangeDownloadEngine : IDownloadEngine
{
    private const int BufferSize = 128 * 1024;
    private const int RetryCount = 3;
    private readonly HttpClient _httpClient;
    private readonly ILearnApiService? _api;
    private readonly AppConfig _appConfig;
    private readonly SemaphoreSlim _connections = new(16, 16);
    private readonly ConfiguredSpeedLimiter _limiter;

    public HttpRangeDownloadEngine()
        : this(new HttpClient { Timeout = TimeSpan.FromMinutes(10) }, new AppConfig()) { }

    public HttpRangeDownloadEngine(HttpClient httpClient)
        : this(httpClient, new AppConfig()) { }

    public HttpRangeDownloadEngine(HttpClient httpClient, AppConfig appConfig, ILearnApiService? api = null)
    {
        _api = api;
        _httpClient = httpClient;
        _appConfig = appConfig;
        _limiter = new ConfiguredSpeedLimiter(appConfig);
    }

    public async Task DownloadAsync(DownloadRequest request, string outputPath,
        IProgress<DownloadTaskSnapshot> progress, CancellationToken cancellationToken)
    {
        if (request.ResourceId != null && request.ExtractAudio && _api != null)
        {
            progress.Report(DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Downloading) with { Stage = "获取资源" });
            for (var attempt = 0; ; attempt++)
            {
                var info = await _api.GetVideoInfoAsync(request.ResourceId, cancellationToken);
                var direct = Uri.TryCreate(info.AudioPath, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";
                var teacher = request.AllowTeacher ? info.GetVideo("teacher")?.VideoPath : null;
                if (!direct && string.IsNullOrWhiteSpace(teacher))
                    throw new InvalidOperationException("没有独立音频。可在课程页允许下载教师视频并提取音轨。");
                var resolved = request with { Url = direct ? info.AudioPath : teacher!,
                    FallbackUrl = direct && info.AudioPath != teacher ? teacher : null, RequireAudioResponse = direct,
                    Perspective = direct ? "独立音频" : "教师视频 → 音轨" };
                try { await TransferAsync(resolved, outputPath, progress, cancellationToken); return; }
                catch (HttpRequestException ex) when (attempt == 0 && ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) { }
            }
        }
        else await TransferAsync(request, outputPath, progress, cancellationToken);
    }

    private async Task TransferAsync(DownloadRequest request, string outputPath,
        IProgress<DownloadTaskSnapshot> progress, CancellationToken cancellationToken)
    {
        try
        {
            await DownloadToOutputAsync(request, outputPath, outputPath + ".part", progress, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && request.ExtractAudio &&
            !string.IsNullOrWhiteSpace(request.FallbackUrl) && (ex is NoIndependentAudioException ||
            ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone }))
        {
            var fallback = request with
            {
                Url = request.FallbackUrl, FallbackUrl = null, RequireAudioResponse = false,
                Perspective = "教师视频 → 音轨"
            };
            await DownloadToOutputAsync(fallback, outputPath, outputPath + ".teacher.part", progress, cancellationToken);
        }
    }

    private async Task DownloadToOutputAsync(DownloadRequest request, string outputPath, string tempPath,
        IProgress<DownloadTaskSnapshot> progress, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var checkpointPath = tempPath + ".resume.json";
        var keepPartial = false;
        try
        {
            var ready = tempPath + ".ready";
            bool downloaded = File.Exists(tempPath) && File.Exists(ready) &&
                File.ReadAllText(ready) == request.Id + "|" + new FileInfo(tempPath).Length;
            if (!downloaded)
            {
                var source = await ProbeRangesAsync(request, File.Exists(checkpointPath), cancellationToken);
                if (source is { Length: > 0 })
                {
                    keepPartial = source.Validator is not null;
                    try
                    {
                        await DownloadInChunksAsync(request, tempPath, checkpointPath, source, progress, cancellationToken);
                    }
                    catch (RangeNotSupportedException)
                    {
                        keepPartial = false;
                        File.Delete(checkpointPath);
                        await DownloadSequentiallyAsync(request, tempPath, progress, cancellationToken);
                    }
                }
                else
                {
                    File.Delete(checkpointPath);
                    await DownloadSequentiallyAsync(request, tempPath, progress, cancellationToken);
                }
                if (request.ExtractAudio)
                    await File.WriteAllTextAsync(ready, request.Id + "|" + new FileInfo(tempPath).Length, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (request.ExtractAudio)
            {
                keepPartial = true;
                var bytes = new FileInfo(tempPath).Length;
                var done = DownloadTaskSnapshot.Downloading(request, bytes, bytes, 0, null);
                progress.Report(done with { Stage = "提取音轨" });
                var tools = new AudioTools(AudioSettings.Load());
                var staged = Path.Combine(directory!, ".writing-" + Guid.NewGuid().ToString("N") + ".mp3");
                var backup = outputPath + ".previous";
                try
                {
                    var duration = await tools.SaveClipAsync(tempPath, staged, 0, null, cancellationToken);
                    if (duration <= 0 || new FileInfo(staged).Length == 0) throw new InvalidDataException("未提取到有效音频");
                    progress.Report(done with { Stage = "保存文件" });
                    if (!string.IsNullOrWhiteSpace(request.ResourceId))
                    {
                        var metadata = new AudioMetadata(Path.GetFullPath(outputPath), 0, duration, request.ResourceId,
                            request.Perspective, request.CourseId, request.DisplayName, duration);
                        await AudioMetadataService.WriteAsync(staged, metadata, cancellationToken);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    var existing = File.Exists(outputPath);
                    if (existing && !request.Replace && request.ResourceId != null)
                        throw new IOException("成品已存在，未覆盖。");
                    if (existing) File.Replace(staged, outputPath, backup);
                    else File.Move(staged, outputPath);
                    try
                    {
                        if (File.Exists(staged + ".audio.json")) File.Move(staged + ".audio.json", outputPath + ".audio.json", true);
                    }
                    catch
                    {
                        if (existing) File.Move(backup, outputPath, true);
                        else File.Delete(outputPath);
                        throw;
                    }
                    if (existing) File.Delete(backup);
                }
                finally { File.Delete(staged); File.Delete(staged + ".audio.json"); }
                File.Delete(tempPath);
                File.Delete(ready);
            }
            else File.Move(tempPath, outputPath, overwrite: true);
            File.Delete(checkpointPath);
        }
        catch
        {
            if (!keepPartial && !File.Exists(checkpointPath)) File.Delete(tempPath);
            throw;
        }
    }

    private async Task DownloadSequentiallyAsync(DownloadRequest request, string tempPath,
        IProgress<DownloadTaskSnapshot> progress, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            await _connections.WaitAsync(cancellationToken);
            try
            {
                using var response = await _httpClient.GetAsync(request.Url,
                    HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                ValidateAudioResponse(request, response);
                var totalBytes = response.Content.Headers.ContentLength ?? 0;
                long bytesReceived = 0;
                var stopwatch = Stopwatch.StartNew();
                var lastReport = TimeSpan.Zero;
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var output = File.Create(tempPath);
                var buffer = new byte[BufferSize];
                while (true)
                {
                    var read = await ReadAsync(input, buffer, cancellationToken);
                    if (read == 0) break;
                    await _limiter.ThrottleAsync(read, cancellationToken);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    bytesReceived += read;
                    if (stopwatch.Elapsed - lastReport >= TimeSpan.FromMilliseconds(250))
                    {
                        lastReport = stopwatch.Elapsed;
                        progress.Report(CreateProgressSnapshot(request, bytesReceived, totalBytes, stopwatch));
                    }
                }
                if (totalBytes > 0 && bytesReceived != totalBytes)
                    throw new EndOfStreamException($"Download ended after {bytesReceived} bytes, expected {totalBytes} bytes.");
                progress.Report(CreateProgressSnapshot(request, bytesReceived, totalBytes, stopwatch));
                return;
            }
            catch (Exception ex) when (attempt < RetryCount && IsTransient(ex, cancellationToken))
            {
                // A server without byte ranges requires restarting the temporary file.
            }
            finally
            {
                _connections.Release();
            }
            await RetryDelayAsync(attempt, cancellationToken);
        }
    }

    private async Task DownloadInChunksAsync(DownloadRequest request, string tempPath, string checkpointPath, RangeSource source,
        IProgress<DownloadTaskSnapshot> progress, CancellationToken cancellationToken)
    {
        var totalBytes = source.Length;
        var stopwatch = Stopwatch.StartNew();
        var reportGate = new object();
        var checkpointGate = new object();
        var lastReport = TimeSpan.Zero;
        var ranges = CreateRanges(totalBytes, request.Chunks).ToArray();
        var state = LoadCheckpoint(checkpointPath, tempPath, source, ranges);
        if (state is null)
        {
            File.Delete(checkpointPath);
            await using var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write,
                FileShare.ReadWrite, BufferSize, FileOptions.Asynchronous | FileOptions.RandomAccess);
            output.SetLength(totalBytes);
            state = new RangeCheckpoint(source.Key, totalBytes, ranges.Select(range => range.Start).ToArray());
        }
        var checkpoint = state;
        var initialBytes = ranges.Select((range, index) => checkpoint.Next[index] - range.Start).Sum();
        long bytesReceived = initialBytes;

        void Report()
        {
            var received = Interlocked.Read(ref bytesReceived);
            progress.Report(DownloadTaskSnapshot.Downloading(request, received, totalBytes,
                (received - initialBytes) / Math.Max(1, stopwatch.Elapsed.TotalSeconds), null));
        }
        Report();

        using var siblings = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = ranges.Select((range, index) => DownloadChunkAsync(index, range.Start, range.End)).ToArray();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            // All streams have closed before the sequential fallback can recreate the file.
            cancellationToken.ThrowIfCancellationRequested();
            var failures = tasks.Where(task => task.Exception is not null)
                .SelectMany(task => task.Exception!.Flatten().InnerExceptions).ToList();
            var failure = failures.FirstOrDefault(ex => ex is not OperationCanceledException and not RangeNotSupportedException)
                ?? failures.FirstOrDefault(ex => ex is RangeNotSupportedException);
            if (failure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        }
        if (bytesReceived != totalBytes)
            throw new EndOfStreamException($"Download ended after {bytesReceived} bytes, expected {totalBytes} bytes.");
        Report();

        async Task DownloadChunkAsync(int index, long start, long end)
        {
            var nextByte = checkpoint.Next[index];
            if (nextByte > end) return;
            var savedByte = nextByte;
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    await _connections.WaitAsync(siblings.Token);
                    try
                    {
                        using var message = new HttpRequestMessage(HttpMethod.Get, request.Url);
                        message.Headers.Range = new RangeHeaderValue(nextByte, end);
                        message.Headers.IfRange = source.Validator;
                        using var response = await _httpClient.SendAsync(message,
                            HttpCompletionOption.ResponseHeadersRead, siblings.Token);
                        if (response.StatusCode == HttpStatusCode.OK)
                            throw new RangeNotSupportedException();
                        response.EnsureSuccessStatusCode();
                        ValidateAudioResponse(request, response);
                        var range = response.Content.Headers.ContentRange;
                        if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != nextByte ||
                            range.To != end || range.Length != totalBytes)
                            throw new InvalidDataException("Server returned an inconsistent byte range.");

                        await using var input = await response.Content.ReadAsStreamAsync(siblings.Token);
                        await using var output = new FileStream(tempPath, FileMode.Open, FileAccess.Write,
                            FileShare.ReadWrite, BufferSize, FileOptions.Asynchronous | FileOptions.RandomAccess);
                        output.Seek(nextByte, SeekOrigin.Begin);
                        var buffer = new byte[BufferSize];
                        try
                        {
                            while (nextByte <= end)
                            {
                                var count = (int)Math.Min(buffer.Length, end - nextByte + 1);
                                var read = await ReadAsync(input, buffer.AsMemory(0, count), siblings.Token);
                                if (read == 0) throw new EndOfStreamException($"Range {start}-{end} was truncated.");
                                await _limiter.ThrottleAsync(read, siblings.Token);
                                await output.WriteAsync(buffer.AsMemory(0, read), siblings.Token);
                                nextByte += read;
                                Interlocked.Add(ref bytesReceived, read);
                                if (nextByte - savedByte >= 8L * 1024 * 1024) SaveCheckpoint(output);
                                lock (reportGate)
                                {
                                    if (stopwatch.Elapsed - lastReport >= TimeSpan.FromMilliseconds(250))
                                    {
                                        lastReport = stopwatch.Elapsed;
                                        Report();
                                    }
                                }
                            }
                        }
                        finally { SaveCheckpoint(output); }
                        return;
                    }
                    catch (Exception ex) when (attempt < RetryCount && nextByte <= end && IsTransient(ex, siblings.Token))
                    {
                        // Resume this range at the first byte not yet written.
                    }
                    finally
                    {
                        _connections.Release();
                    }
                    await RetryDelayAsync(attempt, siblings.Token);
                }
            }
            catch
            {
                siblings.Cancel();
                throw;
            }

            void SaveCheckpoint(FileStream output)
            {
                if (source.Validator is null || savedByte == nextByte) return;
                output.Flush(flushToDisk: true);
                lock (checkpointGate)
                {
                    checkpoint.Next[index] = nextByte;
                    File.WriteAllText(checkpointPath + ".tmp", JsonSerializer.Serialize(checkpoint));
                    File.Move(checkpointPath + ".tmp", checkpointPath, overwrite: true);
                }
                savedByte = nextByte;
            }
        }
    }

    private async Task<RangeSource?> ProbeRangesAsync(DownloadRequest request, bool hasCheckpoint, CancellationToken cancellationToken)
    {
        await _connections.WaitAsync(cancellationToken);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, request.Url);
            message.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await _httpClient.SendAsync(message,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var range = response.Content.Headers.ContentRange;
            if (response.IsSuccessStatusCode) ValidateAudioResponse(request, response);
            else if (hasCheckpoint && response.StatusCode != HttpStatusCode.RequestedRangeNotSatisfiable)
                response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != 0 || range.To != 0 || range.Length is not long length)
                return null;
            var validator = response.Headers.ETag is { IsWeak: false } etag ? new RangeConditionHeaderValue(etag)
                : response.Content.Headers.LastModified is { } modified ? new RangeConditionHeaderValue(modified) : null;
            var endpoint = response.RequestMessage?.RequestUri ?? new Uri(request.Url);
            var identity = endpoint.GetLeftPart(UriPartial.Path) + "|" + validator;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            return new RangeSource(length, key, validator);
        }
        catch (HttpRequestException) when (!hasCheckpoint)
        {
            return null;
        }
        catch (OperationCanceledException) when (!hasCheckpoint && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _connections.Release();
        }
    }

    private static RangeCheckpoint? LoadCheckpoint(string path, string partial, RangeSource source, (long Start, long End)[] ranges)
    {
        if (source.Validator is null || !File.Exists(path) || !File.Exists(partial)) return null;
        try
        {
            var state = JsonSerializer.Deserialize<RangeCheckpoint>(File.ReadAllText(path));
            if (state is null || state.Key != source.Key || state.Length != source.Length ||
                new FileInfo(partial).Length != source.Length || state.Next?.Length != ranges.Length)
                return null;
            for (var i = 0; i < ranges.Length; i++)
                if (state.Next[i] < ranges[i].Start || state.Next[i] > ranges[i].End + 1) return null;
            return state;
        }
        catch (JsonException) { return null; }
    }

    private static void ValidateAudioResponse(DownloadRequest request, HttpResponseMessage response)
    {
        if (!request.RequireAudioResponse) return;
        var type = response.Content.Headers.ContentType?.MediaType;
        if (type?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true) return;
        var uri = response.RequestMessage?.RequestUri ?? new Uri(request.Url);
        var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        if ((type is null or "application/octet-stream" or "binary/octet-stream") &&
            extension is ".mp3" or ".aac" or ".m4a" or ".wav" or ".flac" or ".ogg" or ".opus")
            return;
        throw new NoIndependentAudioException();
    }

    private sealed record RangeSource(long Length, string Key, RangeConditionHeaderValue? Validator);
    private sealed record RangeCheckpoint(string Key, long Length, long[] Next);
    private sealed class NoIndependentAudioException()
        : Exception("音频接口未返回可确认的独立音频。需要时请勾选允许从教师视频提取后重新提交。");

    private IEnumerable<(long Start, long End)> CreateRanges(long totalBytes, int chunks)
    {
        var count = (int)Math.Min(chunks > 0 ? Math.Clamp(chunks, 1, 32) : GetChunkCount(), totalBytes);
        var size = totalBytes / count;
        for (var index = 0; index < count; index++)
            yield return (index * size, index == count - 1 ? totalBytes - 1 : (index + 1) * size - 1);
    }

    private int GetChunkCount() => Math.Clamp(_appConfig.ChunkCount, 1, 32);

    private static async Task<int> ReadAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        return await stream.ReadAsync(buffer, timeout.Token);
    }

    private static bool IsTransient(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        return exception switch
        {
            HttpRequestException { StatusCode: { } status } => (int)status is 408 or 429 or 500 or 502 or 503 or 504,
            HttpRequestException => true,
            OperationCanceledException => true,
            EndOfStreamException => true,
            IOException when exception is not InvalidDataException => true,
            _ => false
        };
    }

    private static Task RetryDelayAsync(int attempt, CancellationToken cancellationToken) =>
        Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken);

    private static DownloadTaskSnapshot CreateProgressSnapshot(DownloadRequest request,
        long bytesReceived, long totalBytes, Stopwatch stopwatch) =>
        DownloadTaskSnapshot.Downloading(request, bytesReceived, totalBytes,
            bytesReceived / Math.Max(1, stopwatch.Elapsed.TotalSeconds), null);

    private sealed class RangeNotSupportedException : Exception { }

    private sealed class ConfiguredSpeedLimiter
    {
        private readonly AppConfig _appConfig;
        private readonly SemaphoreSlim _gate = new(1, 1);

        public ConfiguredSpeedLimiter(AppConfig appConfig) => _appConfig = appConfig;

        public async Task ThrottleAsync(int bytesReceived, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var remaining = bytesReceived;
                while (remaining > 0)
                {
                    var limit = _appConfig.SpeedLimitBytesPerSecond;
                    if (limit <= 0) return;
                    // Re-read the setting every 100 ms so lowering or removing a limit takes effect promptly.
                    var portion = (int)Math.Min(remaining, Math.Max(1L, limit / 10));
                    await Task.Delay(TimeSpan.FromSeconds(portion / (double)limit), cancellationToken);
                    remaining -= portion;
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
