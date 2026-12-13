using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using iLearn.Models;
using iLearn.ViewModels.Pages;
using iLearn.Views.Pages;

namespace iLearn.Controls;

public sealed class SubtitleParagraphText : TextBlock
{
    public static readonly StyledProperty<SubtitleCue?> ActiveProperty =
        AvaloniaProperty.Register<SubtitleParagraphText, SubtitleCue?>(nameof(Active));
    public static readonly StyledProperty<string?> QueryProperty =
        AvaloniaProperty.Register<SubtitleParagraphText, string?>(nameof(Query));

    public SubtitleCue? Active { get => GetValue(ActiveProperty); set => SetValue(ActiveProperty, value); }
    public string? Query { get => GetValue(QueryProperty); set => SetValue(QueryProperty, value); }

    private static readonly IBrush CurrentBrush = Brush.Parse("#AEE8DF");
    private static readonly IBrush HoverBrush = Brush.Parse("#E2F1F0");
    private static readonly IBrush SearchBrush = Brush.Parse("#FFE395");
    private SubtitleCue? _hover;

    static SubtitleParagraphText() => AffectsRender<SubtitleParagraphText>(ActiveProperty, QueryProperty);

    public SubtitleParagraphText()
    {
        PointerMoved += (_, e) => SetHover(SentenceAt(e.GetPosition(this)));
        PointerExited += (_, _) => SetHover(null);
        DataContextChanged += (_, _) => SetHover(null);
        Tapped += (_, e) =>
        {
            if (SentenceAt(e.GetPosition(this)) is not { } cue ||
                this.FindAncestorOfType<PlayerPage>()?.DataContext is not PlayerViewModel player) return;
            player.SeekToSubtitleCommand.Execute(cue);
            e.Handled = true;
        };
    }

    private SubtitleCue? SentenceAt(Point point)
    {
        var hit = TextLayout.HitTestPoint(point);
        return hit.IsInside && DataContext is SubtitleParagraph paragraph
            ? paragraph.At(hit.CharacterHit.FirstCharacterIndex) : null;
    }

    private void SetHover(SubtitleCue? cue)
    {
        if (ReferenceEquals(_hover, cue)) return;
        _hover = cue;
        InvalidateVisual();
    }

    public void Follow(SubtitleCue cue)
    {
        if (DataContext is not SubtitleParagraph paragraph) return;
        var range = paragraph.Range(cue);
        if (range.Length == 0) return;
        var lines = TextLayout.HitTestTextRange(range.Start, range.Length).ToArray();
        if (lines.Length == 0) return;
        this.BringIntoView(lines[0].Union(lines[^1]).Inflate(new Thickness(0, 6)));
    }

    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        if (DataContext is SubtitleParagraph paragraph)
        {
            if (_hover is not null) Highlight(paragraph.Range(_hover), HoverBrush);
            if (Active is not null) Highlight(paragraph.Range(Active), CurrentBrush);
            if (Query?.Trim() is { Length: > 0 } query)
            {
                var start = 0;
                while ((start = paragraph.Text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    Highlight((start, query.Length), SearchBrush);
                    start += query.Length;
                }
            }
        }
        base.RenderTextLayout(context, origin);

        void Highlight((int Start, int Length) range, IBrush brush)
        {
            if (range.Length == 0) return;
            foreach (var rect in TextLayout.HitTestTextRange(range.Start, range.Length))
                context.DrawRectangle(brush, null, rect.Translate((Vector)origin), 3, 3);
        }
    }
}
