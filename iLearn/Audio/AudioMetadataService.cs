using System.Text.Json;
using iLearn.Services;

namespace iLearn.Audio;

public sealed record AudioMetadata(string Source, double Start, double End, string? ResourceId = null,
    string? SourceKind = null, string? CourseId = null, string? Title = null, double? Duration = null,
    bool IsClip = false, bool Calibrated = true, string? OriginalName = null, bool Manual = false, bool AbsoluteTime = false)
{
    public double ToCourseTime(double audioTime) => Start + audioTime;
}

public static class AudioMetadataService
{
    public static AudioMetadata Read(string audioPath)
    {
        var path = Path.GetFullPath(audioPath);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        return Read(path, seen);
    }

    public static string? FindFullCourseAudio(string audioPath, AudioMetadata metadata)
    {
        if (metadata.ResourceId is null) return null;
        if (File.Exists(metadata.Source) && Read(metadata.Source) is { Start: 0, IsClip: false } &&
            !(metadata.IsClip && string.Equals(metadata.Source, audioPath, StringComparison.OrdinalIgnoreCase)) &&
            (metadata.Start == 0 || !string.Equals(metadata.Source, audioPath, StringComparison.OrdinalIgnoreCase)))
            return metadata.Source;

        var folder = Directory.GetParent(audioPath);
        if (folder?.Name.Equals("Clips", StringComparison.OrdinalIgnoreCase) != true || folder.Parent is null)
            return null;
        var recovered = Path.Combine(folder.Parent.FullName, "Courses",
            FileNameService.SanitizeFileName(metadata.ResourceId), Path.GetFileName(metadata.Source));
        return File.Exists(recovered) ? recovered : null;
    }

    private static AudioMetadata Read(string path, HashSet<string> seen)
    {
        var directory = Directory.GetParent(path);
        var resourceId = directory?.Parent?.Name.Equals("Courses", StringComparison.OrdinalIgnoreCase) == true ? directory.Name : null;
        var fallback = new AudioMetadata(path, 0, 0, resourceId, resourceId is null ? null : "audio",
            Title: Path.GetFileNameWithoutExtension(path),
            IsClip: directory?.Name == "Clips", Calibrated: directory?.Name != "Clips");
        if (!seen.Add(path) || seen.Count > 32) return fallback;

        try
        {
            if (!File.Exists(path + ".audio.json")) return fallback;
            var metadata = JsonSerializer.Deserialize<AudioMetadata>(File.ReadAllText(path + ".audio.json"));
            if (metadata is null || !double.IsFinite(metadata.Start) || !double.IsFinite(metadata.End) ||
                metadata.Start < 0 || metadata.End < metadata.Start) return fallback;
            if (directory?.Name == "Clips" || metadata.Start > 0) metadata = metadata with { IsClip = true };
            var source = string.IsNullOrWhiteSpace(metadata.Source)
                ? path : Path.GetFullPath(metadata.Source, Path.GetDirectoryName(path)!);
            if (resourceId is not null && metadata.Start == 0 && !File.Exists(source)) source = path;
            if (metadata.AbsoluteTime) return metadata with { Source = source };
            if (seen.Contains(source))
                return metadata with { Source = path, ResourceId = metadata.Manual ? metadata.ResourceId : metadata.ResourceId ?? resourceId, Title = metadata.Title ?? fallback.Title };

            // New sidecars point straight to the full recording. Older files can point to a parent clip.
            var parent = Read(source, seen);
            var offset = parent.Start;
            return metadata with
            {
                Source = parent.Source,
                Start = metadata.Start + offset,
                End = metadata.End + offset,
                ResourceId = metadata.ResourceId ?? parent.ResourceId ?? resourceId,
                SourceKind = metadata.SourceKind ?? parent.SourceKind,
                CourseId = metadata.CourseId ?? parent.CourseId,
                Title = metadata.Title ?? parent.Title,
                Duration = metadata.Duration ?? metadata.End - metadata.Start
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            AppLog.Write("Audio metadata could not be read", ex);
            return fallback;
        }
    }

    public static async Task WriteAsync(string audioPath, AudioMetadata metadata, CancellationToken token = default)
    {
        var target = audioPath + ".audio.json";
        var temporary = target + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(metadata), token);
            File.Move(temporary, target, true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
