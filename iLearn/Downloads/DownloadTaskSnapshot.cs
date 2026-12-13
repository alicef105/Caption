namespace iLearn.Downloads;

public sealed record DownloadTaskSnapshot(
    string Id,
    string Url,
    string FileName,
    string OutputPath,
    string DisplayName,
    string Perspective,
    DownloadTaskStatus Status,
    long BytesReceived,
    long TotalBytes,
    double BytesPerSecond,
    string? ErrorMessage)
{
    public string? ResourceId { get; init; }
    public string? Stage { get; init; }
    public DateTime Updated { get; init; }
    public int Attempts { get; init; }
    public string Summary => $"{Perspective} · {Updated:MM-dd HH:mm} · 第 {Math.Max(1, Attempts)} 次";
    public bool CanRemove => CanOpen || CanRetry || Status == DownloadTaskStatus.Cancelled;
    public bool Missing => CanOpen && !File.Exists(OutputPath);
    public string Location => Missing ? "文件已移动或删除" : OutputPath;
    public long? SavedFileBytes { get; init; }

    public double Progress => Status == DownloadTaskStatus.Completed ? 100 : TotalBytes <= 0 ? 0 : Math.Clamp(BytesReceived * 100.0 / TotalBytes, 0, 100);

    public string StatusText => Status switch
    {
        DownloadTaskStatus.Waiting => "等待中",
        DownloadTaskStatus.Queued => "排队中",
        DownloadTaskStatus.Downloading => Stage ?? "下载中",
        DownloadTaskStatus.Cancelling => "正在暂停",
        DownloadTaskStatus.Paused => File.Exists(OutputPath + ".part.ready") || File.Exists(OutputPath + ".teacher.part.ready") || File.Exists(OutputPath + ".part.resume.json") || File.Exists(OutputPath + ".teacher.part.resume.json") ? "可继续" : "已暂停 · 需重新下载",
        DownloadTaskStatus.Completed => Missing ? "文件缺失" : "已完成",
        DownloadTaskStatus.Failed => "失败",
        DownloadTaskStatus.Cancelled => "已取消",
        _ => Status.ToString()
    };

    public string SpeedText => Status == DownloadTaskStatus.Downloading && BytesPerSecond > 0
        ? FormatBytesPerSecond(BytesPerSecond)
        : "--";

    public string SizeText => SavedFileBytes is long saved
        ? $"已保存 {FormatBytes(saved)}"
        : TotalBytes > 0
            ? $"{FormatBytes(BytesReceived)} / {FormatBytes(TotalBytes)}"
            : FormatBytes(BytesReceived);

    public string RemainingText
    {
        get
        {
            if (Status != DownloadTaskStatus.Downloading
                || BytesPerSecond <= 0
                || TotalBytes <= 0
                || BytesReceived >= TotalBytes)
            {
                return "--";
            }

            var remainingBytes = TotalBytes - BytesReceived;
            var remaining = TimeSpan.FromSeconds(remainingBytes / BytesPerSecond);
            return remaining.TotalHours >= 1
                ? $"{(int)remaining.TotalHours:00}:{remaining.Minutes:00}:{remaining.Seconds:00}"
                : $"{remaining.Minutes:00}:{remaining.Seconds:00}";
        }
    }

    public bool CanCancel => Status is DownloadTaskStatus.Waiting
        or DownloadTaskStatus.Queued
        or DownloadTaskStatus.Downloading;

    public bool CanPause => CanCancel;
    public bool CanRetry => Status is DownloadTaskStatus.Failed or DownloadTaskStatus.Paused || Missing;
    public string RetryText => Status == DownloadTaskStatus.Paused ? "继续" : "重试";

    public bool CanOpen => Status == DownloadTaskStatus.Completed;

    public static DownloadTaskSnapshot FromRequest(
        DownloadRequest request,
        DownloadTaskStatus status,
        string? errorMessage = null)
    {
        return new DownloadTaskSnapshot(
            request.Id,
            request.Url,
            request.FileName,
            Path.Combine(request.OutputDirectory, request.FileName),
            request.DisplayName,
            request.Perspective,
            status,
            0,
            0,
            0,
            errorMessage);
    }

    public static DownloadTaskSnapshot Downloading(
        DownloadRequest request,
        long bytesReceived,
        long totalBytes,
        double bytesPerSecond,
        string? errorMessage)
    {
        return new DownloadTaskSnapshot(
            request.Id,
            request.Url,
            request.FileName,
            Path.Combine(request.OutputDirectory, request.FileName),
            request.DisplayName,
            request.Perspective,
            DownloadTaskStatus.Downloading,
            bytesReceived,
            totalBytes,
            bytesPerSecond,
            errorMessage);
    }

    private static string FormatBytesPerSecond(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024 * 1024)
            return $"{FormatNumber(bytesPerSecond / 1024 / 1024)} MB/s";
        if (bytesPerSecond >= 1024)
            return $"{FormatNumber(bytesPerSecond / 1024)} KB/s";
        return $"{bytesPerSecond:0} B/s";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
            return "0 B";

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var size = (double)bytes;
        var unitIndex = 0;

        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        return $"{FormatNumber(size)} {units[unitIndex]}";
    }

    private static string FormatNumber(double value)
    {
        return value % 1 == 0 ? $"{value:0}" : $"{value:0.##}";
    }
}
