using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace iLearn.Audio;

public sealed class AudioTools(AudioSettings settings)
{
    private string? _resolvedFfmpeg;
    private string? _resolvedPython;
    private readonly SemaphoreSlim _resolveGate = new(1);
    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    public static ProcessStartInfo StartInfo(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (AudioSettings.CloudPackages is { } packages)
        {
            info.Environment["PYTHONPATH"] = packages;
            info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        }
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    public static async Task<string> RunTextAsync(ProcessStartInfo info, CancellationToken token)
    {
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动音频工具");
        using var registration = token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var result = await output;
        var errorText = await error;
        if (process.ExitCode != 0) throw new InvalidOperationException($"音频工具失败：{errorText[..Math.Min(errorText.Length, 1500)]}");
        return result.Trim();
    }

    public async Task<string> FfmpegAsync(CancellationToken token = default)
    {
        if (!string.IsNullOrWhiteSpace(settings.FfmpegPath)) return settings.FfmpegPath;
        await _resolveGate.WaitAsync(token);
        try
        {
            var python = settings.PythonPath;
            if (_resolvedFfmpeg is not null && _resolvedPython == python) return _resolvedFfmpeg;
            var bundled = Path.Combine(AppContext.BaseDirectory, "Tools", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            if (File.Exists(bundled)) return bundled;
            try
            {
                var resolved = await RunTextAsync(StartInfo(python, "-c", "import imageio_ffmpeg; print(imageio_ffmpeg.get_ffmpeg_exe())"), token);
                _resolvedPython = python;
                return _resolvedFfmpeg = resolved;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException("请在音频设置中指定 FFmpeg，或在所选 Python 环境安装 imageio-ffmpeg。", ex);
            }
        }
        finally { _resolveGate.Release(); }
    }

    public async Task<double> SaveClipAsync(string source, string destination, double start, double? end, CancellationToken token = default)
    {
        if (!double.IsFinite(start) || start < 0 || (end.HasValue && (!double.IsFinite(end.Value) || end <= start)))
            throw new ArgumentException("裁剪结束时间必须大于开始时间");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".writing-" + Guid.NewGuid().ToString("N") + ".mp3");
        try
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-ss", Number(start), "-i", source };
            if (end.HasValue) args.AddRange(["-t", Number(end.Value - start)]);
            args.AddRange(["-map", "0:a:0", "-vn", "-ac", "1", "-ar", "16000", "-c:a", "libmp3lame", "-b:a", "64k",
                "-progress", "pipe:1", "-nostats", temporary]);
            var progress = await RunTextAsync(StartInfo(await FfmpegAsync(token), args.ToArray()), token);
            var time = progress.Split('\n').LastOrDefault(line => line.StartsWith("out_time_us=", StringComparison.Ordinal));
            var duration = time is not null && long.TryParse(time.AsSpan("out_time_us=".Length), out var microseconds)
                ? Math.Max(0, microseconds / 1_000_000d) : 0;
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, true);
            return duration;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public async Task<AudioWaveform> WaveformAsync(string path, CancellationToken token)
    {
        // Stream low-rate PCM and retain only 20 peak values per second.
        using var process = Process.Start(StartInfo(await FfmpegAsync(token), "-hide_banner", "-loglevel", "error", "-nostdin", "-i", path,
            "-vn", "-ac", "1", "-ar", "8000", "-f", "s16le", "pipe:1"))!;
        using var registration = token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
        var errors = process.StandardError.ReadToEndAsync(token);
        var peaks = new List<float>();
        var buffer = new byte[16000];
        long samples = 0;
        var windowSamples = 0;
        var peak = 0f;
        int pendingByte = -1;
        int count;
        while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer, token)) > 0)
        {
            for (var i = 0; i < count; i++)
            {
                if (pendingByte < 0) { pendingByte = buffer[i]; continue; }
                var sample = (short)(pendingByte | buffer[i] << 8);
                pendingByte = -1;
                peak = Math.Max(peak, Math.Abs((float)sample / 32768));
                samples++;
                if (++windowSamples == 400) { peaks.Add(peak); peak = 0; windowSamples = 0; }
            }
        }
        if (windowSamples > 0) peaks.Add(peak);
        await process.WaitForExitAsync(token);
        var error = await errors;
        if (process.ExitCode != 0) throw new InvalidOperationException("音频解码失败：" + error[..Math.Min(error.Length, 1000)]);
        return new AudioWaveform(samples / 8000.0, peaks.ToArray());
    }
}
