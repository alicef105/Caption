namespace iLearn.Downloads;

public sealed record DownloadRequest(
    string Id,
    string Url,
    string FileName,
    string OutputDirectory,
    string DisplayName,
    string Perspective,
    bool ExtractAudio = false,
    string? FallbackUrl = null,
    bool RequireAudioResponse = false,
    string? ResourceId = null,
    string? CourseId = null,
    bool AllowTeacher = false,
    int Chunks = 0,
    bool Replace = false,
    bool Automatic = false);
