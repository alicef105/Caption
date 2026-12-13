using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using iLearn.Audio;

namespace iLearn.Controls;

public sealed class AudioWaveformControl : Control
{
    public static readonly StyledProperty<double> SelectionStartProperty = AvaloniaProperty.Register<AudioWaveformControl, double>(nameof(SelectionStart), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<double> SelectionEndProperty = AvaloniaProperty.Register<AudioWaveformControl, double>(nameof(SelectionEnd), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<double> DurationProperty = AvaloniaProperty.Register<AudioWaveformControl, double>(nameof(Duration));
    public static readonly StyledProperty<double> ZoomProperty = AvaloniaProperty.Register<AudioWaveformControl, double>(nameof(Zoom), 1);
    public static readonly StyledProperty<double> OffsetProperty = AvaloniaProperty.Register<AudioWaveformControl, double>(nameof(Offset));
    public static readonly StyledProperty<float[]?> PeaksProperty = AvaloniaProperty.Register<AudioWaveformControl, float[]?>(nameof(Peaks));
    public static readonly StyledProperty<double> PositionProperty = AvaloniaProperty.Register<AudioWaveformControl, double>(nameof(Position), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<AudioClipRange[]?> ClipRangesProperty = AvaloniaProperty.Register<AudioWaveformControl, AudioClipRange[]?>(nameof(ClipRanges));
    public double SelectionStart { get => GetValue(SelectionStartProperty); set => SetValue(SelectionStartProperty, value); }
    public double SelectionEnd { get => GetValue(SelectionEndProperty); set => SetValue(SelectionEndProperty, value); }
    public double Duration { get => GetValue(DurationProperty); set => SetValue(DurationProperty, value); }
    public double Zoom { get => GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }
    public double Offset { get => GetValue(OffsetProperty); set => SetValue(OffsetProperty, value); }
    public float[]? Peaks { get => GetValue(PeaksProperty); set => SetValue(PeaksProperty, value); }
    public double Position { get => GetValue(PositionProperty); set => SetValue(PositionProperty, value); }
    public AudioClipRange[]? ClipRanges { get => GetValue(ClipRangesProperty); set => SetValue(ClipRangesProperty, value); }
    public event Action<double,double>? BoundaryMoved;
    private double? _boundary;
    private double? _anchor;
    private double _pointerStart;
    private DragPart _dragPart;
    private enum DragPart { Selection, Playhead, Start, End }
    public event EventHandler? ScrubStarted;
    public event EventHandler? ScrubEnded;
    static AudioWaveformControl() => AffectsRender<AudioWaveformControl>(SelectionStartProperty, SelectionEndProperty, DurationProperty, ZoomProperty, OffsetProperty, PeaksProperty, PositionProperty, ClipRangesProperty);
    private double Window => Duration / Math.Max(1, Zoom);
    private double Left => Math.Max(0, Duration - Window) * Math.Clamp(Offset, 0, 1);
    private double X(double seconds) => Window > 0 ? (seconds - Left) / Window * Bounds.Width : 0;
    public override void Render(DrawingContext context)
    {
        context.FillRectangle(new SolidColorBrush(Color.Parse("#F0F7F7")), new Rect(Bounds.Size));
        if (Peaks is not { Length: > 0 } peaks || Duration <= 0) return;
        using (context.PushClip(new Rect(Bounds.Size)))
        {
            var clipBrush = new SolidColorBrush(Color.Parse("#666686C7"));
            foreach (var range in ClipRanges ?? [])
            {
                context.FillRectangle(range.Skip ? new SolidColorBrush(Color.Parse("#55DA503B")) : clipBrush,
                    new Rect(new Point(X(range.Start), 0), new Point(X(range.End), Bounds.Height)));
                context.DrawLine(new Pen(Brushes.SlateBlue, 2), new Point(X(range.End), 0), new Point(X(range.End), Bounds.Height));
            }
            var step = new[] { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1200, 3600 }.FirstOrDefault(n => n * Bounds.Width / Window >= 76, 3600);
            for (var t = Math.Ceiling(Left / step) * step; t < Left + Window; t += step)
            {
                var label = new FormattedText(TimeSpan.FromSeconds(t).ToString(@"hh\:mm\:ss"),
                    System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, Brushes.SlateGray);
                context.DrawText(label, new Point(X(t) + 2, 0));
            }
            context.FillRectangle(new SolidColorBrush(Color.Parse("#4034B3A2")), new Rect(new Point(X(SelectionStart), 0), new Point(X(SelectionEnd), Bounds.Height)));
            var pen = new Pen(new SolidColorBrush(Color.Parse("#0F766E")), 1);
            for (var x = 0; x < Bounds.Width; x += 2)
            {
                var start = Math.Clamp((int)((Left + x / Bounds.Width * Window) / Duration * peaks.Length), 0, peaks.Length - 1);
                var end = Math.Clamp((int)((Left + (x + 2) / Bounds.Width * Window) / Duration * peaks.Length), start + 1, peaks.Length);
                var max = 0f;
                for (var i = start; i < end; i++) max = Math.Max(max, peaks[i]);
                var amplitude = Math.Max(1, max * (Bounds.Height / 2 - 12));
                context.DrawLine(pen, new Point(x, Bounds.Height / 2 - amplitude), new Point(x, Bounds.Height / 2 + amplitude));
            }
            foreach (var boundary in new[] { SelectionStart, SelectionEnd })
                context.DrawLine(new Pen(Brushes.Teal, 2), new Point(X(boundary), 0), new Point(X(boundary), Bounds.Height));
            context.DrawLine(new Pen(Brushes.OrangeRed, 2), new Point(X(Position), 0), new Point(X(Position), Bounds.Height));
        }
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (Duration <= 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _anchor = Time(e);
        _pointerStart = e.GetPosition(this).X;
        _boundary = ClipRanges?.FirstOrDefault(r => r.Linked && r.End < Duration && Math.Abs(X(r.End) - _pointerStart) <= 5)?.End;
        _dragPart = _boundary != null ? DragPart.Playhead : Math.Abs(_pointerStart - X(Position)) <= 7 ? DragPart.Playhead
            : Math.Abs(_pointerStart - X(SelectionStart)) <= 7 ? DragPart.Start
            : Math.Abs(_pointerStart - X(SelectionEnd)) <= 7 ? DragPart.End
            : DragPart.Selection;
        ScrubStarted?.Invoke(this, EventArgs.Empty);
        SetCurrentValue(PositionProperty, _anchor.Value);
        e.Pointer.Capture(this);
        e.Handled = true;
    }
    private double Time(PointerEventArgs e) => Math.Clamp(Left + e.GetPosition(this).X / Math.Max(1, Bounds.Width) * Window, 0, Duration);
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_anchor is not { } anchor) return;
        var current = Time(e);
        switch (_dragPart)
        {
            case DragPart.Start:
                current = Math.Min(current, SelectionEnd);
                SetCurrentValue(SelectionStartProperty, current);
                break;
            case DragPart.End:
                current = Math.Max(current, SelectionStart);
                SetCurrentValue(SelectionEndProperty, current);
                break;
            case DragPart.Selection when Math.Abs(e.GetPosition(this).X - _pointerStart) >= 4:
                SetCurrentValue(SelectionStartProperty, Math.Min(anchor, current));
                SetCurrentValue(SelectionEndProperty, Math.Max(anchor, current));
                break;
        }
        SetCurrentValue(PositionProperty, current);
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        FinishScrub();
        e.Pointer.Capture(null);
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        FinishScrub();
        base.OnPointerCaptureLost(e);
    }
    private void FinishScrub()
    {
        if (_anchor is null) return;
        if (_boundary is { } boundary && Math.Abs(X(Position) - _pointerStart) >= 3)
            BoundaryMoved?.Invoke(boundary, Position);
        _boundary = null;
        _anchor = null;
        ScrubEnded?.Invoke(this, EventArgs.Empty);
    }
}
