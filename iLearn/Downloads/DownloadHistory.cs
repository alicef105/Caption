using iLearn.Audio;
using iLearn.Services;

namespace iLearn.Downloads;

internal sealed class DownloadRecord
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string ResourceId { get; set; } = "";
    public string? CourseId { get; set; }
    public string Path { get; set; } = "";
    public string Source { get; set; } = "";
    public bool AllowTeacher { get; set; }
    public bool Replace { get; set; }
    public bool Automatic { get; set; }
    public int Chunks { get; set; }
    public int Attempts { get; set; }
    public long Received { get; set; }
    public long Total { get; set; }
    public long? Saved { get; set; }
    public DateTime Updated { get; set; }
    public DownloadTaskStatus Status { get; set; }
    public string? Error { get; set; }

    public DownloadRequest Request() => new(Id, "", System.IO.Path.GetFileName(Path), System.IO.Path.GetDirectoryName(Path)!,
        Title, Source, true, ResourceId: ResourceId, CourseId: CourseId, AllowTeacher: AllowTeacher,
        Chunks: Chunks, Replace: Replace, Automatic: Automatic);

    public DownloadTaskSnapshot Snapshot() => DownloadTaskSnapshot.FromRequest(Request(), Status, Error) with
    {
        BytesReceived = Received, TotalBytes = Total, SavedFileBytes = Saved, Updated = Updated, Attempts = Attempts
    };
}

public sealed class DownloadHistory(CourseLibrary library)
{
    public CourseLibrary Library => library;
    internal List<DownloadRecord> Load()
    {
        var store = library.Db.GetCollection<DownloadRecord>(library.Collection("downloads"));
        var rows = store.FindAll().OrderByDescending(r => r.Updated).ToList();
        foreach (var r in rows)
        {
            if (r.Status is DownloadTaskStatus.Downloading or DownloadTaskStatus.Queued or DownloadTaskStatus.Cancelling)
            {
                r.Status = DownloadTaskStatus.Paused;
                r.Error = "上次下载中断。继续时会校验已有进度。";
                store.Update(r);
            }
        }
        return rows;
    }

    internal DownloadRecord Start(DownloadRequest request) => new()
    {
        Id = request.Id, ResourceId = request.ResourceId!, CourseId = request.CourseId, Title = request.DisplayName,
        Path = System.IO.Path.Combine(request.OutputDirectory, request.FileName), Source = request.Perspective,
        AllowTeacher = request.AllowTeacher, Chunks = request.Chunks, Replace = request.Replace, Automatic = request.Automatic
    };

    internal void Save(DownloadRecord record) => library.Db.GetCollection<DownloadRecord>(library.Collection("downloads")).Upsert(record);
    internal void Delete(string id) => library.Db.GetCollection<DownloadRecord>(library.Collection("downloads")).Delete(id);
    internal async Task IndexAsync(string path)
    {
        try { await library.RefreshAsync([path]); }
        catch (Exception ex) { AppLog.Write("Download index update", ex); }
    }
}
