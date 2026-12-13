using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using iLearn.Models;
using iLearn.Services;
using LiteDB;

namespace iLearn.Audio;

public sealed class LessonRecord
{
    public string Id { get; set; } = "";
    public string ResourceId { get; set; } = "";
    public string CourseId { get; set; } = "";
    public string ClassId { get; set; } = "";
    public string Term { get; set; } = "";
    public string Course { get; set; } = "";
    public string Title { get; set; } = "";
    public string Teacher { get; set; } = "";
    public string Date { get; set; } = "";
    public string Time { get; set; } = "";
    public string Section { get; set; } = "";
    public string Label => $"{Course} · {Date} {Time} · {Title} · {Teacher}";
}

public sealed class MediaRecord
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public long Length { get; set; }
    public long Stamp { get; set; }
    public long SidecarStamp { get; set; }
    public string Fingerprint { get; set; } = "";
    public string? ResourceId { get; set; }
    public string OriginalName { get; set; } = "";
    public string Kind { get; set; } = "";
    public string CatalogVersion { get; set; } = "";
    public string Reason { get; set; } = "";
    public bool Calibrated { get; set; } = true;
    public bool IsClip { get; set; }
    public double Start { get; set; }
    public double? Duration { get; set; }
    public bool Present { get; set; }
}

public sealed class CourseLibrary(AppConfig config) : IDisposable
{
    readonly SemaphoreSlim scan = new(1);
    readonly Lazy<LiteDatabase> database = new(() =>
    {
        var directory = System.IO.Path.GetDirectoryName(AudioSettings.SettingsPath)!;
        Directory.CreateDirectory(directory);
        return new LiteDatabase(new ConnectionString { Filename = Path.Combine(directory, "library.db"), Connection = ConnectionType.Shared });
    });
    internal LiteDatabase Db => database.Value;
    public string Account { get; private set; } = "local";
    public string Collection(string type) => type + "_" + Account;
    public event Action? Changed;
    public event Action? AccountChanged;
    public void UseAccount(string account)
    {
        var id = Hash(account)[..16];
        if (Account == id) return;
        preferences.Clear();
        Account = id;
        AccountChanged?.Invoke();
        Changed?.Invoke();
    }

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string PathKey(string path) => Hash(OperatingSystem.IsWindows() ? Path.GetFullPath(path).ToUpperInvariant() : Path.GetFullPath(path));
    public IReadOnlyList<LessonRecord> Lessons => Db.GetCollection<LessonRecord>(Collection("lessons")).FindAll().OrderByDescending(r => r.Date).ToList();
    public List<MediaRecord> Files() => Db.GetCollection<MediaRecord>(Collection("media")).FindAll().ToList();
    public MediaRecord? Lookup(string path) => Db.GetCollection<MediaRecord>(Collection("media")).FindById(PathKey(path));
    public MediaRecord? Find(string id, string kind) => Files().FirstOrDefault(x => x.Present && x.ResourceId == id &&
        x.Kind == kind && !x.IsClip && File.Exists(x.Path));
    readonly Dictionary<string, string?> preferences = new();
    public string? Preference(string key)
    {
        var id = Hash(key);
        if (!preferences.TryGetValue(id, out var value))
            preferences[id] = value = Db.GetCollection(Collection("prefs")).FindById(id)?["value"].AsString;
        return value;
    }
    public void Remember(string key, string value)
    {
        var id = Hash(key);
        if (preferences.GetValueOrDefault(id) == value) return;
        Db.GetCollection(Collection("prefs")).Upsert(new BsonDocument { ["_id"] = id, ["value"] = value });
        preferences[id] = value;
    }

    public void Cache(ClassInfo course, IEnumerable<LiveAndRecordInfo> rows)
    {
        var records = rows.Where(r => !string.IsNullOrWhiteSpace(r.ResourceId)).DistinctBy(r => r.ResourceId).Select(r => new LessonRecord {
            Id = r.ResourceId, ResourceId = r.ResourceId, ClassId = course.ClassId, Term = course.TermId ?? "",
            CourseId = course.CourseId, Course = course.CourseName, Teacher = r.TeacherName, Title = r.LiveRecordName,
            Date = r.CurrentDate, Time = r.TimeRange, Section = r.Section
        }).ToArray();
        if (records.Length > 0) Db.GetCollection<LessonRecord>(Collection("lessons")).Upsert(records);
    }

    static string Normalize(string value) => new string(value.Normalize(NormalizationForm.FormKC)
        .Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    static readonly Regex Day = new(@"(?<!\d)(20\d{2})[-./年_]?(\d{1,2})[-./月_]?(\d{1,2})(?:日|\b|(?=_))", RegexOptions.Compiled);
    static readonly Regex Clock = new(@"(?<!\d)([012]?\d)[:_时]([0-5]\d)\s*[-~至–—]\s*([012]?\d)[:_时]([0-5]\d)", RegexOptions.Compiled);
    static string Token(Regex regex, string text)
    {
        var m = regex.Match(text.Normalize(NormalizationForm.FormKC));
        return m.Success ? string.Concat(m.Groups.Cast<Group>().Skip(1).Select(x => x.Value.PadLeft(2, '0'))) : "";
    }

    public static LessonRecord[] Candidates(string name, IEnumerable<LessonRecord> lessons, bool strict)
    {
        var stem = Path.GetFileNameWithoutExtension(name).Normalize(NormalizationForm.FormKC);
        stem = Regex.Replace(stem, @"(?i)(?:_HDMI|_教师|_teacher|_片段(?:-\d+)?(?:-[0-9a-f]{6})?)$", "");
        var key = Normalize(stem.Trim());
        var day = Token(Day, stem);
        var time = Token(Clock, stem);
        return lessons.Where(x =>
        {
            var title = Normalize(x.Title);
            var course = Normalize(x.Course);
            var exact = title.Length > 0 && key == title;
            if (!exact && !(course.Length > 0 && key.StartsWith(course, StringComparison.Ordinal))) return false;
            if (!exact && strict && key.Length > course.Length && char.IsDigit(key[course.Length]) &&
                !key[course.Length..].StartsWith(day.Length > 0 ? day : "-", StringComparison.Ordinal)) return false;
            var d = Token(Day, x.Date + " " + x.Title);
            var t = Token(Clock, x.Time + " " + x.Title);
            if (day != "" && d != "" && day != d || time != "" && t != "" && time != t) return false;
            if (!strict) return true;
            if (exact && (day != "" || Regex.IsMatch(stem, @"第[一二三四五六七八九十百零\d]+[讲节次]"))) return true;
            var section = Regex.Match(stem, @"第(\d+(?:-\d+)?)节");
            return day != "" && d == day && (time != "" && t == time ||
                section.Success && section.Groups[1].Value == x.Section);
        }).ToArray();
    }

    public async Task RefreshAsync(IEnumerable<string>? extra = null)
    {
        var owner = Account;
        var root = config.DownloadPath;
        var additional = extra?.ToArray() ?? [];
        await scan.WaitAsync();
        try
        {
            if (Account != owner) return;
            var media = Db.GetCollection<MediaRecord>(Collection("media"));
            var lessons = Lessons;
            var catalogVersion = Hash(string.Join("|", lessons.Select(l => l.ResourceId + l.Label)));
            await Task.Run(async () =>
            {
                var old = media.FindAll().ToDictionary(m => m.Id);
                var byHash = old.Values.Where(m => m.Fingerprint.Length > 0 && m.ResourceId != null).ToLookup(m => m.Fingerprint);
                var changed = new List<MediaRecord>();
                var paths = Enumerate(root).Concat(old.Values.Select(x => x.Path)).Concat(additional);
                foreach (var path in paths.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                {
                    if (owner != Account) return;
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    var key = PathKey(path);
                    old.TryGetValue(key, out var previous);
                    if (!File.Exists(path))
                    {
                        if (previous is { Present: true }) { previous.Present = false; changed.Add(previous); }
                        continue;
                    }
                    try
                    {
                        var file = new FileInfo(path);
                        var stamp = File.GetLastWriteTimeUtc(path + ".audio.json").Ticks;
                        var same = previous != null && previous.Length == file.Length && previous.Stamp == file.LastWriteTimeUtc.Ticks;
                        if (same && previous!.Present && previous.SidecarStamp == stamp &&
                            (previous.CatalogVersion == catalogVersion || previous.ResourceId != null && previous.Reason != "名称匹配" || previous.Reason == "已解除")) continue;
                        var kind = Kind(file);
                        if (kind == "" || file.Length == 0) continue;
                        var hash = same ? previous!.Fingerprint : "";
                        if (hash == "" && kind == "audio")
                        {
                            using var input = file.OpenRead();
                            hash = Convert.ToHexString(SHA256.HashData(input));
                        }
                        var meta = AudioMetadataService.Read(path);
                        if (meta.OriginalName == null && file.Directory?.Name == "Imported")
                            meta = meta with { OriginalName = Regex.Replace(file.Name, @"-[a-f0-9]{6}(?=\.[^.]+$)", "", RegexOptions.IgnoreCase) };
                        var name = meta.OriginalName ?? file.Name;
                        var clip = meta.IsClip || name.Contains("_片段");
                        var id = meta.ResourceId;
                        var reason = meta.Manual ? id == null ? "已解除" : "手动匹配" : id == null ? "待匹配" : "资源 ID";
                        if (previous?.Reason == "名称匹配" && !meta.Manual && same && previous.SidecarStamp == stamp) id = null;
                        if (!same && previous != null && previous.SidecarStamp == stamp && previous.Fingerprint != hash &&
                            previous.Reason is "名称匹配" or "内容一致") id = null;
                        if (!meta.Manual && id == null)
                        {
                            var known = byHash[hash].Where(x => x.Id != key && (x.Reason != "名称匹配" || !File.Exists(x.Path))).ToArray();
                            var dir = file.Directory?.Name;
                            if (lessons.Any(x => x.ResourceId == dir)) { id = dir; reason = "资源 ID"; }
                            else if (known.Length > 0 && known.Select(m => (m.ResourceId, m.Start, m.IsClip)).Distinct().Count() == 1)
                            {
                                var match = known[0];
                                id = match.ResourceId; clip = match.IsClip; reason = "内容一致";
                                meta = meta with { Start = match.Start, Duration = match.Duration,
                                    End = match.Start + (match.Duration ?? 0), IsClip = clip, Calibrated = match.Calibrated };
                            }
                            else
                            {
                                var matches = Candidates(name, lessons, true);
                                id = matches.Length == 1 ? matches[0].ResourceId : null;
                                reason = id != null ? "名称匹配" : Candidates(name, lessons, false).Length > 0 ? "待确认" : "待匹配";
                            }
                            if (kind == "audio" && (id != null || previous?.Reason == "名称匹配"))
                            {
                                var lesson = lessons.FirstOrDefault(x => x.ResourceId == id);
                                meta = meta with { ResourceId = id, CourseId = lesson?.CourseId, Title = lesson?.Title,
                                    OriginalName = name, IsClip = clip, Calibrated = !clip || meta.IsClip && meta.Calibrated };
                                if (!File.Exists(path + ".audio.json") || AudioMetadataService.Read(path) != meta)
                                    await AudioMetadataService.WriteAsync(path, meta);
                            }
                        }
                        changed.Add(new MediaRecord { Id = key, Path = path, Present = true, Length = file.Length, CatalogVersion = catalogVersion,
                            Stamp = file.LastWriteTimeUtc.Ticks, Fingerprint = hash, ResourceId = id, OriginalName = name,
                            IsClip = clip, Calibrated = meta.Calibrated, Start = meta.Start, Duration = meta.Duration,
                            SidecarStamp = File.GetLastWriteTimeUtc(path + ".audio.json").Ticks, Kind = kind, Reason = reason });
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Write("Media scan", ex); }
                }
                if (changed.Count > 0) media.Upsert(changed);
            });
            if (owner == Account) await Dispatcher.UIThread.InvokeAsync(() => Changed?.Invoke());
        }
        finally { scan.Release(); }
    }

    static string Kind(FileInfo file) => file.Extension.ToLowerInvariant() switch
    {
        ".mp3" or ".wav" or ".m4a" or ".ogg" or ".aac" or ".flac" => "audio",
        ".vtt" or ".srt" => "subtitle",
        ".mp4" when file.Name.EndsWith("_HDMI.mp4", StringComparison.OrdinalIgnoreCase) => "hdmi",
        ".mp4" when Regex.IsMatch(file.Name, @"_(教师|teacher)\.mp4$", RegexOptions.IgnoreCase) => "teacher",
        _ => ""
    };

    static IEnumerable<string> Enumerate(string directory)
    {
        if (!Directory.Exists(directory)) yield break;
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
        {
            if (file.Name.StartsWith('.') || file.Name == "Transcripts") continue;
            if (file is DirectoryInfo folder)
            {
                foreach (var path in Enumerate(folder.FullName)) yield return path;
            }
            else if (file is FileInfo info && Kind(info) != "") yield return file.FullName;
        }
    }

    public void Dispose() { if (database.IsValueCreated) database.Value.Dispose(); }
}
