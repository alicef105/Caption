using iLearn.Downloads;
using iLearn.Models;
using iLearn.Notifications;
using iLearn.Platform;
using iLearn.Audio;
using iLearn.Navigation;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace iLearn.ViewModels.Pages;

public partial class DownloadManageViewModel : ObservableObject
{
    private readonly DownloadQueueService _downloadQueue;
    private readonly INotificationService _notifications;
    private readonly IPlatformLauncher _launcher;
    private readonly AppConfig _appConfig;
    private int _lastFailedDownloadsCount;

    public DownloadManageViewModel(
        DownloadQueueService downloadQueue,
        INotificationService notifications,
        IPlatformLauncher launcher,
        AppConfig appConfig)
    {
        _downloadQueue = downloadQueue;
        _notifications = notifications;
        _launcher = launcher;
        _appConfig = appConfig;
        Downloads = _downloadQueue.Tasks;

        if (Downloads is INotifyCollectionChanged collectionChanged)
            collectionChanged.CollectionChanged += (_, _) => RaiseSummaryChanged();
        _downloadQueue.StatusChanged += RefreshList;
    }

    public ReadOnlyObservableCollection<DownloadTaskSnapshot> Downloads { get; }

    public IReadOnlyList<string> Filters { get; } = ["全部任务", "进行中", "需处理", "历史记录"];
    [ObservableProperty] private int _filter;
    [ObservableProperty] private string _query = "";
    public IEnumerable<DownloadTaskSnapshot> VisibleTasks => (Filter == 3 ? _downloadQueue.History : Downloads)
        .Where(x => Filter switch {
            1 => x.CanPause || x.Status == DownloadTaskStatus.Cancelling,
            2 => x.CanRetry,
            3 => x.Status is DownloadTaskStatus.Completed or DownloadTaskStatus.Cancelled or DownloadTaskStatus.Failed,
            _ => true
        }).Where(x => (x.DisplayName + " " + x.FileName).Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase));
    partial void OnFilterChanged(int value) => RefreshList();
    partial void OnQueryChanged(string value) => RefreshList();
    private void RefreshList() => OnPropertyChanged(nameof(VisibleTasks));
    [RelayCommand] private async Task ForgetAsync(DownloadTaskSnapshot item)
    {
        await _downloadQueue.ForgetAsync(item.Id);
        RefreshList();
    }

    public int ActiveDownloadsCount => Downloads.Count(download => download.Status == DownloadTaskStatus.Downloading);

    public int CompletedDownloadsCount => Downloads.Count(download => download.Status == DownloadTaskStatus.Completed);

    public int QueuedDownloadsCount => Downloads.Count(download => download.Status is DownloadTaskStatus.Queued or DownloadTaskStatus.Waiting);

    public int FailedDownloadsCount => Downloads.Count(download => download.Status == DownloadTaskStatus.Failed);

    public bool HasDownloads => Downloads.Count > 0;

    public bool HasNoDownloads => !HasDownloads;

    public bool HasDownloadingItems => Downloads.Any(download => download.Status == DownloadTaskStatus.Downloading);

    public string TotalDownloadSpeed => FormatBytesPerSecond(
        Downloads.Where(download => download.Status == DownloadTaskStatus.Downloading).Sum(download => download.BytesPerSecond));

    [RelayCommand]
    private async Task CancelAllDownload()
    {
        await _downloadQueue.CancelAllAsync();
    }

    [RelayCommand]
    private void ClearCompleted()
    {
        _downloadQueue.ClearCompleted();
        _notifications.Show("已收起", "可在历史记录中查看已完成的下载", AppNotificationKind.Success);
    }

    [RelayCommand]
    private async Task RetryFailed()
    {
        foreach (var task in Downloads.Where(t => t.Status == DownloadTaskStatus.Failed).ToArray())
            await RetryDownload(task);
    }

    [RelayCommand]
    private async Task RetryDownload(DownloadTaskSnapshot item)
    {
        try
        {
            await _downloadQueue.RetryAsync(item.Id);
            _notifications.Show("重试开始", item.FileName, AppNotificationKind.Info);
        }
        catch (Exception ex)
        {
            _notifications.Show("重试失败", ex.Message, AppNotificationKind.Error);
        }
    }

    [RelayCommand]
    private async Task CancelDownload(DownloadTaskSnapshot item)
    {
        await _downloadQueue.CancelAsync(item.Id);
        _notifications.Show("下载已取消", item.FileName, AppNotificationKind.Warning);
    }

    [RelayCommand]
    private Task PauseDownload(DownloadTaskSnapshot item) => _downloadQueue.PauseAsync(item.Id);

    [RelayCommand]
    private async Task OpenDownloadFile(DownloadTaskSnapshot item)
    {
        try
        {
            if (!File.Exists(item.OutputPath))
                throw new FileNotFoundException("音频文件尚未生成或已被移动。");
            if (Path.GetExtension(item.OutputPath).Equals(".mp3", StringComparison.OrdinalIgnoreCase) &&
                Avalonia.Application.Current is App)
            {
                var services = App.Services;
                var navigation = services.GetRequiredService<NavigationService>();
                var workspace = services.GetRequiredService<AudioWorkspaceViewModel>();
                workspace.EditorTab = 0;
                navigation.NavigateTo(AppRoute.LocalVideos);
                workspace.SelectDownloadedFile(item.OutputPath);
                return;
            }
            await _launcher.OpenFileAsync(item.OutputPath);
        }
        catch (Exception ex)
        {
            iLearn.Services.AppLog.Write("Open download failed", ex);
            _notifications.Show("无法打开文件", ex.Message, AppNotificationKind.Error);
        }
    }

    [RelayCommand]
    private async Task OpenDownloadsFolder()
    {
        try { await _launcher.OpenFolderAsync(_appConfig.DownloadPath); }
        catch (Exception ex) { _notifications.Show("无法打开目录", ex.Message, AppNotificationKind.Error); }
    }

    private void RaiseSummaryChanged()
    {
        if (Filter != 3) RefreshList();
        var failedCount = FailedDownloadsCount;
        if (failedCount > _lastFailedDownloadsCount)
            _notifications.Show("下载失败", "有任务下载失败，可在下载管理中重试", AppNotificationKind.Error);
        _lastFailedDownloadsCount = failedCount;

        OnPropertyChanged(nameof(ActiveDownloadsCount));
        OnPropertyChanged(nameof(CompletedDownloadsCount));
        OnPropertyChanged(nameof(QueuedDownloadsCount));
        OnPropertyChanged(nameof(FailedDownloadsCount));
        OnPropertyChanged(nameof(HasDownloads));
        OnPropertyChanged(nameof(HasNoDownloads));
        OnPropertyChanged(nameof(HasDownloadingItems));
        OnPropertyChanged(nameof(TotalDownloadSpeed));
    }

    private static string FormatBytesPerSecond(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024 * 1024)
            return $"{bytesPerSecond / 1024 / 1024:0.##} MB/s";
        if (bytesPerSecond >= 1024)
            return $"{bytesPerSecond / 1024:0.##} KB/s";
        return $"{bytesPerSecond:0} B/s";
    }
}
