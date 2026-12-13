using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Text.Json;
using iLearn.Models;

namespace iLearn.Services;

public static class SubtitleService
{
    private static readonly Regex Timing = new(
        @"^(?:(?<h>\d+):)?(?<m>\d{2}):(?<s>\d{2})[.,](?<ms>\d{3})\s*-->\s*" +
        @"(?:(?<eh>\d+):)?(?<em>\d{2}):(?<es>\d{2})[.,](?<ems>\d{3})",
        RegexOptions.Compiled);

    public static List<SubtitleCue> ParseCoursePoints(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("textInfo", out var items) || items.ValueKind != JsonValueKind.Array) return [];

        var cues = new List<SubtitleCue>();
        var newParagraph = true;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            newParagraph |= item.TryGetProperty("isPhase", out var phase) && (phase.ValueKind == JsonValueKind.True || phase.ToString() == "1");
            if (!item.TryGetProperty("text", out var value) || value.ValueKind != JsonValueKind.String ||
                !Milliseconds(item, "startTime", out var start)) continue;
            var text = WebUtility.HtmlDecode(Regex.Replace(value.GetString()!, "<[^>]+>", "")).Trim();
            if (text.Length == 0) continue;
            Milliseconds(item, "endTime", out var end);
            cues.Add(new SubtitleCue(start, end > start ? end : start + 5, text) { StartsParagraph = newParagraph });
            newParagraph = false;
        }

        // The site uses the following sentence's start as the current sentence's end.
        cues = cues.OrderBy(c => c.Start).ToList();
        for (var i = 0; i + 1 < cues.Count; i++)
            if (cues[i + 1].Start > cues[i].Start)
                cues[i] = cues[i] with { End = cues[i + 1].Start };
        return cues;

        static bool Milliseconds(JsonElement item, string key, out double seconds)
        {
            seconds = 0;
            if (!item.TryGetProperty(key, out var value) ||
                !double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ||
                !double.IsFinite(ms) || ms < 0 || ms >= TimeSpan.MaxValue.TotalMilliseconds) return false;
            seconds = ms / 1000;
            return true;
        }
    }

    public static List<SubtitleCue> Parse(string content)
    {
        var cues = new List<SubtitleCue>();
        foreach (var block in Regex.Split(content.TrimStart('\uFEFF'), @"\r?\n\s*\r?\n"))
        {
            var lines = block.Split('\n').Select(line => line.Trim()).ToArray();
            if (lines.Length == 0 || lines[0].StartsWith("NOTE") || lines[0] is "STYLE" or "REGION")
                continue;
            for (var index = 0; index < lines.Length; index++)
            {
                var match = Timing.Match(lines[index]);
                if (!match.Success) continue;
                var start = Seconds(match, "");
                var end = Seconds(match, "e");
                var text = WebUtility.HtmlDecode(Regex.Replace(string.Join('\n', lines.Skip(index + 1)), "<[^>]+>", ""));
                if (end > start && !string.IsNullOrWhiteSpace(text)) cues.Add(new SubtitleCue(start, end, text));
                break;
            }
        }
        return cues.OrderBy(cue => cue.Start).ToList();
    }

    public static async Task<List<SubtitleCue>> LoadTranscriptAsync(string output, double offset, bool courseTimeline,
        CancellationToken token, bool preferRelative = false)
    {
        var originalPath = Path.Combine(output, "transcript-original-time.srt");
        if (File.Exists(originalPath) && (!preferRelative ||
            !File.Exists(Path.Combine(output, "transcript.json")) && !File.Exists(Path.Combine(output, "transcript.srt"))))
        {
            var cues = Parse(await File.ReadAllTextAsync(originalPath, token));
            return Shift(cues, courseTimeline ? 0 : -offset);
        }

        var jsonPath = Path.Combine(output, "transcript.json");
        if (File.Exists(jsonPath))
        {
            try
            {
                await using var stream = File.OpenRead(jsonPath);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
                {
                    var cues = new List<SubtitleCue>();
                    foreach (var item in segments.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object ||
                            !item.TryGetProperty("start", out var start) || start.ValueKind != JsonValueKind.Number ||
                            !item.TryGetProperty("end", out var end) || end.ValueKind != JsonValueKind.Number ||
                            !item.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String) continue;
                        var content = text.GetString();
                        if (start.TryGetDouble(out var from) && end.TryGetDouble(out var to) &&
                            double.IsFinite(from) && double.IsFinite(to) && from >= 0 && to > from &&
                            !string.IsNullOrWhiteSpace(content))
                            cues.Add(new SubtitleCue(from, to, content));
                    }
                    if (cues.Count > 0 || segments.GetArrayLength() == 0)
                        return Shift(cues.OrderBy(cue => cue.Start), courseTimeline ? offset : 0);
                }
            }
            catch (JsonException ex) { AppLog.Write("Transcript JSON could not be read", ex); }
        }

        var srt = Path.Combine(output, "transcript.srt");
        return File.Exists(srt)
            ? Shift(Parse(await File.ReadAllTextAsync(srt, token)), courseTimeline ? offset : 0)
            : [];
    }

    private static List<SubtitleCue> Shift(IEnumerable<SubtitleCue> cues, double offset) =>
        cues.Select(cue => cue with { Start = Math.Max(0, cue.Start + offset), End = cue.End + offset })
            .Where(cue => cue.End > cue.Start).ToList();

    private static double Seconds(Match match, string prefix)
    {
        double Value(string name) => double.TryParse(match.Groups[prefix + name].Value,
            NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
        return Value("h") * 3600 + Value("m") * 60 + Value("s") + Value("ms") / 1000;
    }
}
