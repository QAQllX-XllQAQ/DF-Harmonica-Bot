using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using DFHarmonicaBot.Harmonica;

namespace DFHarmonicaBot.Controls;

/// <summary>
/// Skia 迷你钢琴卷帘时间轴：展示排程后的旋律轮廓与实时播放指针，支持明暗主题自适应与点击跳转。
/// </summary>
public sealed class NoteTimelineControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<TimedNote>?> NotesProperty =
        AvaloniaProperty.Register<NoteTimelineControl, IReadOnlyList<TimedNote>?>(nameof(Notes));

    public static readonly StyledProperty<double> TotalDurationMsProperty =
        AvaloniaProperty.Register<NoteTimelineControl, double>(nameof(TotalDurationMs));

    public static readonly StyledProperty<double> PlayheadMsProperty =
        AvaloniaProperty.Register<NoteTimelineControl, double>(nameof(PlayheadMs));

    public static readonly StyledProperty<int> BaseNoteProperty =
        AvaloniaProperty.Register<NoteTimelineControl, int>(nameof(BaseNote), 60);

    // Dark palette
    private static readonly IBrush DarkBg = new SolidColorBrush(Color.Parse("#0F172A"));
    private static readonly Pen DarkBorderPen = new(new SolidColorBrush(Color.Parse("#334155")), 1);
    private static readonly Pen DarkGridPen = new(new SolidColorBrush(Color.Parse("#1E293B")), 1);
    private static readonly IBrush DarkNoteBrush = new SolidColorBrush(Color.Parse("#14B8A6"));
    private static readonly IBrush DarkPlayedNoteBrush = new SolidColorBrush(Color.Parse("#5EEAD4"));

    // Light palette
    private static readonly IBrush LightBg = new SolidColorBrush(Color.Parse("#F8FAFC"));
    private static readonly Pen LightBorderPen = new(new SolidColorBrush(Color.Parse("#CBD5E1")), 1);
    private static readonly Pen LightGridPen = new(new SolidColorBrush(Color.Parse("#E2E8F0")), 1);
    private static readonly IBrush LightNoteBrush = new SolidColorBrush(Color.Parse("#0D9488"));
    private static readonly IBrush LightPlayedNoteBrush = new SolidColorBrush(Color.Parse("#0F766E"));

    private static readonly Pen HeadPen = new(new SolidColorBrush(Color.Parse("#F59E0B")), 2);

    static NoteTimelineControl()
    {
        AffectsRender<NoteTimelineControl>(NotesProperty, TotalDurationMsProperty, PlayheadMsProperty, BaseNoteProperty);
    }

    public NoteTimelineControl()
    {
        MinHeight = 56;
        Cursor = new Cursor(StandardCursorType.Hand);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public event Action<double>? SeekRequested;

    public IReadOnlyList<TimedNote>? Notes
    {
        get => GetValue(NotesProperty);
        set => SetValue(NotesProperty, value);
    }

    public double TotalDurationMs
    {
        get => GetValue(TotalDurationMsProperty);
        set => SetValue(TotalDurationMsProperty, value);
    }

    public double PlayheadMs
    {
        get => GetValue(PlayheadMsProperty);
        set => SetValue(PlayheadMsProperty, value);
    }

    public int BaseNote
    {
        get => GetValue(BaseNoteProperty);
        set => SetValue(BaseNoteProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 20 || h < 20)
            return;

        var isLight = ActualThemeVariant == ThemeVariant.Light;
        var bg = isLight ? LightBg : DarkBg;
        var borderPen = isLight ? LightBorderPen : DarkBorderPen;
        var gridPen = isLight ? LightGridPen : DarkGridPen;
        var noteBrush = isLight ? LightNoteBrush : DarkNoteBrush;
        var playedBrush = isLight ? LightPlayedNoteBrush : DarkPlayedNoteBrush;

        context.DrawRectangle(bg, borderPen, new Rect(0, 0, w, h), 6, 6);

        var minPitch = BaseNote + HarmonicaKeyMap.MinOffset;
        var pitchSpan = HarmonicaKeyMap.SemitoneCount;
        for (var oct = 1; oct <= 2; oct++)
        {
            var y = h - ((oct * 12.0) / pitchSpan) * (h - 8) - 4;
            context.DrawLine(gridPen, new Point(2, y), new Point(w - 2, y));
        }

        var notes = Notes;
        var duration = Math.Max(1.0, TotalDurationMs);
        var playhead = PlayheadMs;

        if (notes != null && notes.Count > 0)
        {
            const double padX = 4.0;
            var usableW = w - padX * 2;
            var usableH = h - 10;

            for (var i = 0; i < notes.Count; i++)
            {
                var n = notes[i];
                var x1 = padX + Math.Clamp(n.StartMs / duration, 0, 1) * usableW;
                var x2 = padX + Math.Clamp(n.EndMs / duration, 0, 1) * usableW;
                var barW = Math.Max(2.0, x2 - x1);
                var normY = Math.Clamp((n.NoteNumber - minPitch) / (double)(pitchSpan - 1), 0, 1);
                var y = 4 + (1.0 - normY) * (usableH - 4);
                context.DrawRectangle(n.StartMs <= playhead ? playedBrush : noteBrush, null, new Rect(x1, y, barW, 3.5), 1.5, 1.5);
            }
        }

        var headX = 4.0 + Math.Clamp(playhead / duration, 0, 1) * (w - 8.0);
        context.DrawLine(HeadPen, new Point(headX, 2), new Point(headX, h - 2));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (TotalDurationMs <= 0 || Bounds.Width <= 8)
            return;

        var pt = e.GetPosition(this);
        var ratio = Math.Clamp((pt.X - 4.0) / (Bounds.Width - 8.0), 0, 1);
        SeekRequested?.Invoke(ratio * TotalDurationMs);
    }
}
