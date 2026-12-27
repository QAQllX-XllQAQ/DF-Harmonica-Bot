using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using DFHarmonicaBot.Harmonica;

namespace DFHarmonicaBot.Controls;

/// <summary>
/// Skia 实时口琴键盘可视化控件：
/// 显示鼠标三修饰键（随 InvertOctaveButtons 动态交换标签）与 Z..M , 八个音位键，
/// 支持播放/试听/自测同步高亮、明暗主题自适应、零每帧 Pen 分配与鼠标点击单音试吹。
/// </summary>
public sealed class HarmonicaKeyboardControl : Control
{
    public static readonly StyledProperty<HarmonicaKey?> ActiveKeyProperty =
        AvaloniaProperty.Register<HarmonicaKeyboardControl, HarmonicaKey?>(nameof(ActiveKey));

    public static readonly StyledProperty<HarmonicaModifier> ActiveModifiersProperty =
        AvaloniaProperty.Register<HarmonicaKeyboardControl, HarmonicaModifier>(nameof(ActiveModifiers));

    public static readonly StyledProperty<bool> InvertOctaveButtonsProperty =
        AvaloniaProperty.Register<HarmonicaKeyboardControl, bool>(nameof(InvertOctaveButtons));

    private static readonly string[] SolfegeLabels = { "1 do", "2 re", "3 mi", "4 fa", "5 sol", "6 la", "7 si", "1' do'" };

    // Shared active accent colors
    private static readonly IBrush ModActiveLowBrush = new SolidColorBrush(Color.Parse("#2563EB"));
    private static readonly IBrush ModActiveSharpBrush = new SolidColorBrush(Color.Parse("#D97706"));
    private static readonly IBrush ModActiveHighBrush = new SolidColorBrush(Color.Parse("#7C3AED"));
    private static readonly IBrush KeyActiveBrush = new SolidColorBrush(Color.Parse("#0D9488"));
    private static readonly IBrush ActiveTextBrush = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly Pen ActiveModPen = new(new SolidColorBrush(Color.Parse("#5EEAD4")), 1.5);
    private static readonly Pen ActiveKeyPen = new(new SolidColorBrush(Color.Parse("#5EEAD4")), 2.0);

    // Dark palette
    private static readonly IBrush DarkModBg = new SolidColorBrush(Color.Parse("#1E293B"));
    private static readonly IBrush DarkKeyBg = new SolidColorBrush(Color.Parse("#0F172A"));
    private static readonly IBrush DarkTextPrimary = new SolidColorBrush(Color.Parse("#F1F5F9"));
    private static readonly IBrush DarkTextMuted = new SolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly Pen DarkNormalPen = new(new SolidColorBrush(Color.Parse("#475569")), 1.0);

    // Light palette
    private static readonly IBrush LightModBg = new SolidColorBrush(Color.Parse("#E2E8F0"));
    private static readonly IBrush LightKeyBg = new SolidColorBrush(Color.Parse("#F8FAFC"));
    private static readonly IBrush LightTextPrimary = new SolidColorBrush(Color.Parse("#0F172A"));
    private static readonly IBrush LightTextMuted = new SolidColorBrush(Color.Parse("#475569"));
    private static readonly Pen LightNormalPen = new(new SolidColorBrush(Color.Parse("#CBD5E1")), 1.0);

    private static readonly Typeface UiTypeface = new("Microsoft YaHei UI, PingFang SC, Noto Sans CJK SC, Inter, sans-serif");
    private static readonly Typeface BoldTypeface = new("Microsoft YaHei UI, PingFang SC, Noto Sans CJK SC, Inter, sans-serif", FontStyle.Normal, FontWeight.SemiBold);

    private readonly Rect[] _keyRects = new Rect[8];
    private readonly Rect[] _modRects = new Rect[3];
    private HarmonicaModifier _manualModifiers = HarmonicaModifier.None;

    static HarmonicaKeyboardControl()
    {
        AffectsRender<HarmonicaKeyboardControl>(ActiveKeyProperty, ActiveModifiersProperty, InvertOctaveButtonsProperty);
    }

    public HarmonicaKeyboardControl()
    {
        MinHeight = 112;
        Cursor = new Cursor(StandardCursorType.Hand);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public event Action<HarmonicaKey, HarmonicaModifier>? KeyAuditioned;

    public HarmonicaKey? ActiveKey
    {
        get => GetValue(ActiveKeyProperty);
        set => SetValue(ActiveKeyProperty, value);
    }

    public HarmonicaModifier ActiveModifiers
    {
        get => GetValue(ActiveModifiersProperty);
        set => SetValue(ActiveModifiersProperty, value);
    }

    public bool InvertOctaveButtons
    {
        get => GetValue(InvertOctaveButtonsProperty);
        set => SetValue(InvertOctaveButtonsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 100 || h < 60)
            return;

        var isLight = ActualThemeVariant == ThemeVariant.Light;
        var modBg = isLight ? LightModBg : DarkModBg;
        var keyBg = isLight ? LightKeyBg : DarkKeyBg;
        var textPrimary = isLight ? LightTextPrimary : DarkTextPrimary;
        var textMuted = isLight ? LightTextMuted : DarkTextMuted;
        var normalPen = isLight ? LightNormalPen : DarkNormalPen;

        var activeKey = ActiveKey;
        var activeMod = ActiveModifiers | _manualModifiers;
        var invert = InvertOctaveButtons;

        const double gap = 6;
        const double modHeight = 32.0;
        var modWidth = (w - gap * 2) / 3.0;

        var leftMod = invert ? HarmonicaModifier.High : HarmonicaModifier.Low;
        var rightMod = invert ? HarmonicaModifier.Low : HarmonicaModifier.High;

        DrawModifier(context, 0, modWidth, modHeight, gap,
            invert ? "左键 · 升八度 (+12)" : "左键 · 降八度 (-12)",
            (activeMod & leftMod) != 0,
            invert ? ModActiveHighBrush : ModActiveLowBrush,
            modBg, normalPen, textMuted);

        DrawModifier(context, 1, modWidth, modHeight, gap,
            "中键 · 升半音 (#+1)",
            (activeMod & HarmonicaModifier.Sharp) != 0,
            ModActiveSharpBrush,
            modBg, normalPen, textMuted);

        DrawModifier(context, 2, modWidth, modHeight, gap,
            invert ? "右键 · 降八度 (-12)" : "右键 · 升八度 (+12)",
            (activeMod & rightMod) != 0,
            invert ? ModActiveLowBrush : ModActiveHighBrush,
            modBg, normalPen, textMuted);

        var keyTop = modHeight + 8;
        var keyHeight = Math.Max(46, h - keyTop);
        var keyWidth = (w - gap * 7) / 8.0;

        for (var i = 0; i < 8; i++)
        {
            var key = HarmonicaKeyMap.Keys[i];
            var rect = new Rect(i * (keyWidth + gap), keyTop, keyWidth, keyHeight);
            _keyRects[i] = rect;
            var isOn = activeKey.HasValue && activeKey.Value == key;
            context.DrawRectangle(isOn ? KeyActiveBrush : keyBg, isOn ? ActiveKeyPen : normalPen, rect, 6, 6);

            var keyLabel = new FormattedText(
                HarmonicaKeyMap.KeyLabel(key),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                BoldTypeface,
                16,
                isOn ? ActiveTextBrush : textPrimary);
            context.DrawText(keyLabel, new Point(rect.X + (rect.Width - keyLabel.Width) / 2, rect.Y + keyHeight * 0.22));

            var solLabel = new FormattedText(
                SolfegeLabels[i],
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                10.5,
                isOn ? ActiveTextBrush : textMuted);
            context.DrawText(solLabel, new Point(rect.X + (rect.Width - solLabel.Width) / 2, rect.Y + keyHeight * 0.60));
        }
    }

    private void DrawModifier(
        DrawingContext context,
        int index,
        double modWidth,
        double modHeight,
        double gap,
        string label,
        bool isOn,
        IBrush activeBrush,
        IBrush inactiveBg,
        Pen normalPen,
        IBrush mutedText)
    {
        var rect = new Rect(index * (modWidth + gap), 0, modWidth, modHeight);
        _modRects[index] = rect;
        context.DrawRectangle(isOn ? activeBrush : inactiveBg, isOn ? ActiveModPen : normalPen, rect, 6, 6);

        var ft = new FormattedText(
            label,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            isOn ? BoldTypeface : UiTypeface,
            11.5,
            isOn ? ActiveTextBrush : mutedText);
        context.DrawText(ft, new Point(rect.X + (rect.Width - ft.Width) / 2, rect.Y + (rect.Height - ft.Height) / 2));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetPosition(this);
        var invert = InvertOctaveButtons;

        for (var i = 0; i < 3; i++)
        {
            if (!_modRects[i].Contains(pt))
                continue;

            var flag = i switch
            {
                0 => invert ? HarmonicaModifier.High : HarmonicaModifier.Low,
                1 => HarmonicaModifier.Sharp,
                _ => invert ? HarmonicaModifier.Low : HarmonicaModifier.High
            };

            if ((_manualModifiers & flag) != 0)
            {
                _manualModifiers &= ~flag;
            }
            else
            {
                if (flag == HarmonicaModifier.Low) _manualModifiers &= ~HarmonicaModifier.High;
                if (flag == HarmonicaModifier.High) _manualModifiers &= ~HarmonicaModifier.Low;
                _manualModifiers |= flag;
            }

            InvalidateVisual();
            return;
        }

        for (var i = 0; i < 8; i++)
        {
            if (_keyRects[i].Contains(pt))
            {
                KeyAuditioned?.Invoke(HarmonicaKeyMap.Keys[i], ActiveModifiers | _manualModifiers);
                return;
            }
        }
    }
}
