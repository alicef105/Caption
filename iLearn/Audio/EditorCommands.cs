using System.Text.Json;
using iLearn.Navigation;
using iLearn.Notifications;
using iLearn.Services;

namespace iLearn.Audio;

public sealed partial class AudioWorkspaceViewModel
{
    readonly CourseLibrary _library;
    readonly Dictionary<string, AudioWaveform> _waves = [];
    readonly Dictionary<AudioClipRange, string> _exported = [];
    readonly Stack<AudioClipRange[]> _undo = [];
    string? _draftKey;
    long _lastScrub;
    [ObservableProperty] private string _rangeName = "";
    [ObservableProperty] private LessonRecord? _matchLesson;
    [ObservableProperty] private double _courseOffset;
    [ObservableProperty] private string _matchSearch = "";
    [ObservableProperty] private string _taskSearch = "";
    [ObservableProperty] private int _taskFilter;
    private bool _retryExport;
    public IReadOnlyList<string> TaskFilters { get; } = ["全部", "进行中", "需处理", "历史记录"];
    public IEnumerable<SpeechTaskItem> VisibleSpeechTasks => Speech.Tasks.Where(t =>
        (t.Account == null || t.Account == _library.Account) && t.Name.Contains(TaskSearch.Trim(), StringComparison.OrdinalIgnoreCase)
        && TaskFilter switch { 1 => t.CanCancel, 2 => t.CanRetry, 3 => t.IsCompleted || t.LastState == "cancelled", _ => true });
    partial void OnTaskFilterChanged(int value) => RefreshSpeech();
    partial void OnTaskSearchChanged(string value) => RefreshSpeech();
    public void RefreshSpeech() => OnPropertyChanged(nameof(VisibleSpeechTasks));
    public string MatchText => SelectedFile == null ? "关联课程" : (_library.Lookup(SelectedFile.FullPath)?.Reason ?? "未匹配") +
        (_metadata?.Calibrated == false ? " · 起点待校准" : "");
    public IEnumerable<LessonRecord> Candidates
    {
        get
        {
            var all = _library.Lessons;
            var suggested = CourseLibrary.Candidates(_metadata?.OriginalName ?? SelectedFile?.Name ?? "", all, false);
            return suggested.Concat(all.Except(suggested)).Where(x => x.Label.Contains(MatchSearch.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }
    partial void OnMatchSearchChanged(string value) => OnPropertyChanged(nameof(Candidates));

    [RelayCommand] private Task BindLessonAsync() => SetAssociationAsync(false);
    [RelayCommand] private Task UnbindLessonAsync() => SetAssociationAsync(true);
    async Task SetAssociationAsync(bool remove)
    {
        if (SelectedFile == null || _metadata == null) return;
        var lesson = remove ? null : MatchLesson;
        if (!remove && lesson == null) { Status = "请选择要关联的课次。"; return; }
        var start = remove ? 0 : CourseOffset;
        if (!double.IsFinite(start) || start < 0 || Duration <= 0) return;
        try
        {
            var path = SelectedFile.FullPath;
            var meta = _metadata with { ResourceId = lesson?.ResourceId, CourseId = lesson?.CourseId,
                Source = path, Title = lesson?.Title, Start = start, End = start + Duration, Duration = Duration,
                IsClip = _metadata.IsClip || start > 0, Manual = true, Calibrated = !remove, AbsoluteTime = true };
            await AudioMetadataService.WriteAsync(path, meta);
            await ScanAsync();
            Status = remove ? "已解除关联。" : $"已关联 {lesson!.Title}";
        }
        catch (Exception e) { Error(e); }
    }

    sealed record Draft(AudioClipRange[] Ranges, double Position, double Zoom, double Offset, string Name,
        double Start, double End);
    void SaveDraft()
    {
        if (_draftKey == null || Duration <= 0) return;
        try
        {
            _library.Remember(_draftKey, JsonSerializer.Serialize(new Draft(ClipRanges.ToArray(), Position, Zoom,
                Offset, ClipName, SelectionStart, SelectionEnd)));
        }
        catch (Exception ex) { AppLog.Write("Save draft", ex); }
    }
    void RestoreDraft()
    {
        _exported.Clear();
        _retryExport = false;
        if (_draftKey == null || _library.Preference(_draftKey) is not { } json) return;
        try
        {
            if (JsonSerializer.Deserialize<Draft>(json) is not { } draft) return;
            foreach (var range in draft.Ranges.Where(IsValid)) ClipRanges.Add(range);
            Zoom = draft.Zoom; Offset = draft.Offset; ClipName = draft.Name;
            SelectionStart = draft.Start; SelectionEnd = draft.End; MovePosition(draft.Position);
        }
        catch (JsonException ex) { AppLog.Write("Restore draft", ex); }
    }
    void RememberEdit() => _undo.Push(ClipRanges.ToArray());
    [RelayCommand] private void Undo()
    {
        if (IsExporting || !_undo.TryPop(out var before)) return;
        SelectedRange = null;
        ClipRanges.Clear();
        foreach (var range in before) ClipRanges.Add(range);
        SaveDraft();
    }

    [RelayCommand] private void Split()
    {
        if (Duration <= 0 || IsExporting) return;
        var cut = Math.Round(Position, 3);
        if (ClipRanges.Any(x => Math.Abs(x.Start-cut) < .001 || Math.Abs(x.End-cut) < .001)) return;
        var current = ClipRanges.FirstOrDefault(x => x.Start < cut && cut < x.End);
        if (current == null && ClipRanges.Count > 0 || cut <= 0 || cut >= Duration) { Status = "请在片段内部选择切点。"; return; }
        RememberEdit();
        current ??= new AudioClipRange(0, Duration);
        int index = Math.Max(0, ClipRanges.IndexOf(current));
        ClipRanges.Remove(current);
        ClipRanges.Insert(index, current with { End = cut, Linked = true });
        var next = current with { Start = cut, Linked = true, Name = "" };
        ClipRanges.Insert(index + 1, next);
        SelectedRange = next;
        SaveDraft();
    }
    [RelayCommand] private void Skip()
    {
        if (IsExporting || SelectedRange is not { } row) return;
        RememberEdit();
        var updated = row with { Skip = !row.Skip };
        ClipRanges[ClipRanges.IndexOf(row)] = updated;
        SelectedRange = updated;
        SaveDraft();
    }
    [RelayCommand] private void Merge()
    {
        if (IsExporting || SelectedRange is not { } row) return;
        int i = ClipRanges.IndexOf(row);
        if (i < 0 || i + 1 >= ClipRanges.Count || Math.Abs(row.End - ClipRanges[i+1].Start) > .001)
        { Status = "请选择与下一段相邻的片段。"; return; }
        RememberEdit();
        var merged = row with { End = ClipRanges[i+1].End, Skip = false };
        ClipRanges.RemoveAt(i+1);
        ClipRanges[i] = merged;
        SelectedRange = merged;
        SaveDraft();
    }

    [RelayCommand] private void UpdateRange() => CommitChanges();
    bool CommitChanges()
    {
        if (IsExporting) return false;
        if (SelectedRange is not { } old) return true;
        var updated = old with { Start = SelectionStart, End = SelectionEnd, Name = RangeName.Trim() };
        if (updated == old) return true;
        var i = ClipRanges.IndexOf(old);
        if (i < 0 || !IsValid(updated)) { Status = "请检查片段起止时间。"; return false; }
        var left = i > 0 && old.Linked && ClipRanges[i-1].Linked && ClipRanges[i-1].End == old.Start;
        var right = i + 1 < ClipRanges.Count && old.Linked && ClipRanges[i+1].Linked && old.End == ClipRanges[i+1].Start;
        if (left && updated.Start <= ClipRanges[i-1].Start || right && updated.End >= ClipRanges[i+1].End)
        { Status = "切点不能越过相邻片段。"; return false; }
        RememberEdit();
        if (left) ClipRanges[i-1] = ClipRanges[i-1] with { End = updated.Start };
        if (right) ClipRanges[i+1] = ClipRanges[i+1] with { Start = updated.End };
        ClipRanges[i] = updated;
        SelectedRange = updated;
        SaveDraft();
        return true;
    }

    public void MoveBoundary(double from, double to)
    {
        var row = ClipRanges.FirstOrDefault(x => x.Linked && x.End == from);
        if (row == null || IsExporting) return;
        SelectedRange = row;
        SelectionEnd = Math.Round(to, 3);
        if (!CommitChanges()) SelectionEnd = row.End;
        MovePosition(to);
    }

    [RelayCommand] private void PreviewCut()
    {
        if (Duration <= 0) return;
        var time = Position;
        SelectedRange = null;
        SelectionStart = Math.Max(0, time - 2);
        SelectionEnd = Math.Min(Duration, time + 2);
        PlaySelection();
    }
    [RelayCommand] private void SuggestBreaks()
    {
        if (Peaks == null || Duration < 60 || IsExporting) return;
        var threshold = Math.Clamp(Peaks.Order().ElementAt(Peaks.Length / 10) * 1.8, .007, .06);
        var gaps = new List<AudioClipRange>();
        int start = 0;
        for (var i = 0; i <= Peaks.Length; i++)
        {
            if (i < Peaks.Length && Peaks[i] <= threshold) continue;
            if (i - start >= 1200) gaps.Add(new(start / 20d, Math.Min(Duration, i / 20d), false, "疑似课间", true));
            start = i + 1;
        }
        if (gaps.Count == 0) { Status = "未发现持续 60 秒的低音量区间。"; return; }
        if (ClipRanges.Count > 0) { Status = "已有片段，保留当前编辑。可先清空片段再分析。"; return; }
        RememberEdit();
        double at = 0;
        foreach (var gap in gaps)
        {
            if (gap.Start > at) ClipRanges.Add(new(at, gap.Start, Linked: true));
            ClipRanges.Add(gap);
            at = gap.End;
        }
        if (at < Duration) ClipRanges.Add(new(at, Duration, Linked: true));
        Status = $"标记了 {gaps.Count} 处疑似课间，试听确认后可点“跳过”。";
        SaveDraft();
    }
    [RelayCommand] private void ClearRanges()
    {
        if (IsExporting || ClipRanges.Count == 0) return;
        RememberEdit(); ClipRanges.Clear(); SelectedRange = null; SaveDraft();
    }
    [RelayCommand] private void OpenApi() => _navigation.NavigateTo(AppRoute.CloudSpeechSettings);
    [RelayCommand] private void RecognizeSelection() => Submit([new(SelectionStart, SelectionEnd)]);
    [RelayCommand] private void RecognizeRanges()
    {
        if (CommitChanges()) Submit(ClipRanges.Where(x => !x.Skip).OrderBy(x => x.Start).ToArray());
    }
    void Submit(AudioClipRange[] ranges)
    {
        if (SelectedFile == null || ranges.Length == 0 || ranges.Any(x => !IsValid(x)))
        { Status = "请选择有效的识别范围。"; return; }
        if (ranges.Zip(ranges.Skip(1)).Any(p => p.First.End > p.Second.Start))
        { Status = "存在重叠区间，请调整后再提交，避免重复计费。"; return; }
        var group = ranges.Length > 1 ? Guid.NewGuid().ToString("N") : null;
        try
        {
            int added = ranges.Count(x => Speech.Enqueue(SelectedFile.FullPath, Provider, x, group));
            Status = $"已提交 {added} 段，跳过 {ranges.Length - added} 个重复任务。";
            RefreshSpeech();
        }
        catch (Exception e) { Error(e); }
    }
    public string RangesSummary => $"保留 {ClipRanges.Count(x => !x.Skip)} 段，共 {TimeSpan.FromSeconds(ClipRanges.Where(x => !x.Skip).Sum(x => x.End-x.Start)):hh\\:mm\\:ss}";
}
