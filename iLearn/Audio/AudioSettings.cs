using System.Text.Json;

namespace iLearn.Audio;

public sealed class AudioSettings
{
    public string PythonPath { get; set; } = "python";
    public string FfmpegPath { get; set; } = "";
    public string TencentAppId { get; set; } = "";
    public string TencentSecretId { get; set; } = "";
    public string TencentSecretKey { get; set; } = "";
    public string BaiduApiKey { get; set; } = "";
    public string BaiduSecretKey { get; set; } = "";
    public string BosAccessKey { get; set; } = "";
    public string BosSecretKey { get; set; } = "";
    public string BosEndpoint { get; set; } = "https://bj.bcebos.com";
    public string BosBucket { get; set; } = "";
    public string XunfeiAppId { get; set; } = "";
    public string XunfeiSecretKey { get; set; } = "";
    public string LocalEndpoint { get; set; } = "http://127.0.0.1:8000/v1/audio/transcriptions";
    public string LocalModel { get; set; } = "";
    public string LocalLanguage { get; set; } = "zh";
    public string LocalApiKey { get; set; } = "";
    public static string? CloudPackages { get; private set; }
    public static string SettingsPath => Path.Combine(Models.AppConfig.DataDirectory, "audio-settings.json");

    public static AudioSettings Load()
    {
        var settings = File.Exists(SettingsPath)
            ? JsonSerializer.Deserialize<AudioSettings>(File.ReadAllText(SettingsPath)) ?? new() : new();
        var runtime = Path.Combine(AppContext.BaseDirectory, "Speech", "runtime.json");
        if (File.Exists(runtime))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(runtime).TrimStart('\uFEFF'));
            if (document.RootElement.TryGetProperty("CloudPackages", out var packages) && Directory.Exists(packages.GetString()))
                CloudPackages = packages.GetString();
            if (document.RootElement.TryGetProperty("PythonPath", out var path) &&
                (settings.PythonPath == "python" || IsRetired(settings.PythonPath)))
                settings.PythonPath = path.GetString() ?? "python";
        }
        if (IsRetired(settings.PythonPath)) settings.PythonPath = "python";
        if (IsRetired(settings.FfmpegPath)) settings.FfmpegPath = "";
        return settings;

        static bool IsRetired(string? path) => string.IsNullOrWhiteSpace(path) || !File.Exists(path) &&
            (path.Contains(".venv-audio", StringComparison.OrdinalIgnoreCase) || path.Contains(".audio-env", StringComparison.OrdinalIgnoreCase));
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, SettingsPath, true);
    }
}

public sealed record AudioEntry(string FullPath)
{
    private AudioMetadata? _metadata;
    private AudioMetadata Metadata => _metadata ??= AudioMetadataService.Read(FullPath);
    public string Name => Path.GetFileName(FullPath);
    public string CourseTitle => Metadata.ResourceId is not null ? Metadata.Title ?? "" : "";
    public string DurationText => Metadata.Duration is double duration && duration > 0 && duration < TimeSpan.MaxValue.TotalSeconds
        ? TimeSpan.FromSeconds(duration).ToString(@"hh\:mm\:ss") : "";
    public bool Matches(string search) => string.IsNullOrWhiteSpace(search) || (Name + " " + CourseTitle).Contains(search.Trim(), StringComparison.OrdinalIgnoreCase);
    public override string ToString() => Name;
}

public sealed record AudioWaveform(double Duration, float[] Peaks);
