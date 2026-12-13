using iLearn.Downloads;
using iLearn.Models;
using iLearn.Notifications;
using iLearn.Platform;
using iLearn.Updates;

namespace iLearn.ViewModels.Pages;

public partial class SettingViewModel : ObservableObject
{
    private readonly AppConfig _appConfig;
    private readonly IPlatformLauncher _launcher;
    private readonly INotificationService _notifications;
    private readonly IUpdateService _updateService;
    private readonly DownloadQueueService _downloadQueue;
    private bool _suppressSave;

    [ObservableProperty]
    private string _appDescription = "课笺 Caption · 学在吉大非官方客户端";

    public bool CanCheckForUpdates => UpdateService.ManifestUrl is not null;

    [ObservableProperty]
    private string _appVersion = GetAppVersion();

    [ObservableProperty]
    private string _lastChecked = "从未检查";

    [ObservableProperty]
    private int _maxConcurrentDownloads;

    [ObservableProperty]
    private int _chunkCount;

    [ObservableProperty]
    private double _speedLimitMBps;

    [ObservableProperty]
    private string _downloadPath = string.Empty;

    public SettingViewModel(
        AppConfig appConfig,
        IPlatformLauncher launcher,
        INotificationService notifications,
        IUpdateService updateService,
        DownloadQueueService downloadQueue)
    {
        _appConfig = appConfig;
        _launcher = launcher;
        _notifications = notifications;
        _updateService = updateService;
        _downloadQueue = downloadQueue;

        _suppressSave = true;
        MaxConcurrentDownloads = _appConfig.MaxConcurrentDownloads;
        ChunkCount = _appConfig.ChunkCount;
        SpeedLimitMBps = _appConfig.SpeedLimitBytesPerSecond / (1024.0 * 1024.0);
        DownloadPath = _appConfig.DownloadPath;
        _suppressSave = false;
    }

    partial void OnMaxConcurrentDownloadsChanged(int value)
    {
        if (_suppressSave || value is < 1 or > 10)
            return;

        _appConfig.MaxConcurrentDownloads = value;
        _downloadQueue.UpdateMaxConcurrentDownloads(value);
        SaveDownloadSettings("同时下载数已更新");
    }

    partial void OnChunkCountChanged(int value)
    {
        if (_suppressSave || value is < 1 or > 32)
            return;

        _appConfig.ChunkCount = value;
        SaveDownloadSettings("分块数已更新");
    }

    partial void OnSpeedLimitMBpsChanged(double value)
    {
        if (_suppressSave || !double.IsFinite(value) || value < 0 || value > long.MaxValue / (1024.0 * 1024.0))
            return;

        _appConfig.SpeedLimitBytesPerSecond = (long)(value * 1024 * 1024);
        SaveDownloadSettings("下载限速已更新");
    }

    [RelayCommand]
    private void SaveDownloadPath()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(DownloadPath))
                throw new ArgumentException("下载目录不能为空");
            var path = Path.GetFullPath(DownloadPath);
            Directory.CreateDirectory(path);
            var previous = _appConfig.DownloadPath;
            _appConfig.DownloadPath = path;
            try
            {
                _appConfig.Save();
            }
            catch
            {
                _appConfig.DownloadPath = previous;
                throw;
            }
            DownloadPath = path;
            _notifications.Show("设置已保存", "下载目录已更新", AppNotificationKind.Success);
        }
        catch (Exception ex)
        {
            _notifications.Show("下载目录保存失败", ex.Message, AppNotificationKind.Error);
        }
    }

    [RelayCommand]
    private async Task OpenDownloadPath()
    {
        try { await _launcher.OpenFolderAsync(_appConfig.DownloadPath); }
        catch (Exception ex) { ReportFolderError(ex); }
    }

    public void ReportFolderError(Exception ex) =>
        _notifications.Show("无法打开音频目录", ex.Message, AppNotificationKind.Error);

    [RelayCommand]
    private void ResetDownloadSettings()
    {
        _suppressSave = true;
        MaxConcurrentDownloads = 2;
        ChunkCount = 4;
        SpeedLimitMBps = 0;
        DownloadPath = AppConfig.GetDefaultDownloadPath();
        _suppressSave = false;

        _downloadQueue.UpdateMaxConcurrentDownloads(MaxConcurrentDownloads);
        _appConfig.ChunkCount = ChunkCount;
        _appConfig.SpeedLimitBytesPerSecond = 0;
        SaveDownloadPath();
        SaveDownloadSettings("下载设置已恢复默认值");
    }

    [RelayCommand]
    private async Task CheckForUpdates()
    {
        LastChecked = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        try
        {
            var result = await _updateService.CheckAsync();
            if (!result.IsUpdateAvailable)
            {
                _notifications.Show("已是最新版本", $"当前版本 {AppVersion}", AppNotificationKind.Success);
                return;
            }

            _notifications.Show(
                "发现新版本",
                result.DownloadUrl is null
                    ? $"最新版本 {result.LatestVersion}，但当前平台暂无下载包"
                    : $"最新版本 {result.LatestVersion}，正在打开下载链接",
                AppNotificationKind.Info);

            if (result.DownloadUrl is not null)
                await _launcher.OpenUrlAsync(result.DownloadUrl);
        }
        catch (Exception ex)
        {
            _notifications.Show("检查更新失败", ex.Message, AppNotificationKind.Error);
        }
    }

    private void SaveDownloadSettings(string message)
    {
        try
        {
            _appConfig.Save();
            _notifications.Show("设置已保存", message, AppNotificationKind.Success);
        }
        catch (Exception ex)
        {
            _notifications.Show("设置保存失败", ex.Message, AppNotificationKind.Error);
        }
    }

    private static string GetAppVersion()
    {
        var version = typeof(SettingViewModel).Assembly.GetName().Version;
        return version is null ? "1.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }
}
