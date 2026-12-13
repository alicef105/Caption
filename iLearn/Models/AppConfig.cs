using System.Text.Json;
using System.Text.Json.Serialization;

namespace iLearn.Models;

public class AppConfig
{
    public static string DataDirectory { get; } = ResolveDataDirectory();

    private static string ResolveDataDirectory()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var current = Path.Combine(root, "Caption");
        var previous = Path.Combine(root, "iLearn");
        // Keep the existing audio library, drafts and account settings together.
        return !Directory.Exists(current) && (File.Exists(Path.Combine(previous, "library.db")) ||
            File.Exists(Path.Combine(previous, "audio-settings.json"))) ? previous : current;
    }

    public string? UserName { get; set; }
    public bool IsRememberMeEnabled { get; set; }
    public bool IsAutoLoginEnabled { get; set; }
    public int MaxConcurrentDownloads { get; set; } = 2;
    public int ChunkCount { get; set; } = 4;
    public long SpeedLimitBytesPerSecond { get; set; }
    public string DownloadPath { get; set; } = GetDefaultDownloadPath();

    [JsonIgnore]
    public string? LoadWarning { get; private set; }

    private readonly string? _filePath;

    public AppConfig() { }

    public AppConfig(string filePath)
    {
        _filePath = filePath;
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        if (File.Exists(filePath))
        {
            try
            {
                var config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(filePath));
                if (config is null) throw new JsonException("配置内容为空");
                UserName = config.UserName;
                IsRememberMeEnabled = config.IsRememberMeEnabled;
                IsAutoLoginEnabled = config.IsAutoLoginEnabled;
                MaxConcurrentDownloads = Math.Clamp(config.MaxConcurrentDownloads, 1, 10);
                ChunkCount = Math.Clamp(config.ChunkCount, 1, 32);
                SpeedLimitBytesPerSecond = Math.Max(0, config.SpeedLimitBytesPerSecond);
                DownloadPath = string.IsNullOrWhiteSpace(config.DownloadPath)
                    ? GetDefaultDownloadPath() : config.DownloadPath;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                LoadWarning = $"配置读取失败，已使用默认设置：{ex.Message}";
                if (ex is JsonException)
                {
                    try
                    {
                        File.Copy(filePath, filePath + ".invalid-" + Guid.NewGuid().ToString("N"));
                    }
                    catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException)
                    {
                        LoadWarning += $"；配置备份失败：{backupError.Message}";
                    }
                }
            }
        }
        try
        {
            Directory.CreateDirectory(DownloadPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            DownloadPath = Path.Combine(directory ?? Path.GetTempPath(), "Downloads");
            Directory.CreateDirectory(DownloadPath);
            LoadWarning = $"原下载目录不可用，已改为 {DownloadPath}：{ex.Message}";
        }
        if (!File.Exists(filePath)) Save();
    }

    public void Save()
    {
        if (_filePath is null) return;
        var tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    internal static string GetDefaultDownloadPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "CaptionAudio");
}
