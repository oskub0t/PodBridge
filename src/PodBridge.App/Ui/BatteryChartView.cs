using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using PodBridge.Core.Battery;

namespace PodBridge.App.Ui;

/// <summary>
/// The last 24 hours of battery as rounded bars, in the spirit of the iPhone's battery chart: one
/// bar per half hour, green (orange ≤ 20 %, red ≤ 10 %), a soft green wash with a small bolt where
/// it was charging, nothing where the AirPods weren't heard. Hairlines at 0 / 50 / 100 %, a few time
/// labels, no legend. Drawn here (no chart library), snapped to device pixels so it stays crisp at
/// any scale, and themed through the palette brushes. Hover shows a bar's time and level.
/// </summary>
public sealed class BatteryChartView : FrameworkElement
{
    private const double TopPad = 16;     // room for the charging bolts
    private const double BottomPad = 20;  // time labels
    private const double AxisWidth = 36;  // 100 % / 50 % / 0 % on the right
    private const double LabelSize = 11;
    private const double MaxBar = 10, BarGap = 3, Corner = 3;

    private static readonly Geometry Bolt = Geometry.Parse("M5,0 L0,7 L3.6,7 L2.6,12 L8,4.6 L4.4,4.6 Z");

    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(
        nameof(Data), typeof(ChartData), typeof(BatteryChartView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static DependencyProperty BrushProp(string name) => DependencyProperty.Register(
        name, typeof(Brush), typeof(BatteryChartView),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty GoodBrushProperty = BrushProp("GoodBrush");
    private static readonly DependencyProperty WarnBrushProperty = BrushProp("WarnBrush");
    private static readonly DependencyProperty LowBrushProperty = BrushProp("LowBrush");
    private static readonly DependencyProperty GridBrushProperty = BrushProp("GridBrush");
    private static readonly DependencyProperty ChargeBrushProperty = BrushProp("ChargeBrush");
    private static readonly DependencyProperty TextBrushProperty = BrushProp("TextBrush");
    private static readonly DependencyProperty HoverBrushProperty = BrushProp("HoverBrush");
    private static readonly DependencyProperty FontProperty = DependencyProperty.Register(
        "Font", typeof(FontFamily), typeof(BatteryChartView),
        new FrameworkPropertyMetadata(new FontFamily("Segoe UI"), FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly ToolTip _tip = new() { Placement = PlacementMode.Relative };
    private int? _hover;

    public BatteryChartView()
    {
        Height = 132;
        SnapsToDevicePixels = true;
        SetResourceReference(GoodBrushProperty, "GoodBrush");
        SetResourceReference(WarnBrushProperty, "WarnBrush");
        SetResourceReference(LowBrushProperty, "LowBrush");
        SetResourceReference(GridBrushProperty, "ChartGridBrush");
        SetResourceReference(ChargeBrushProperty, "ChartChargeBrush");
        SetResourceReference(TextBrushProperty, "SecondaryLabelBrush");
        SetResourceReference(HoverBrushProperty, "FillHoverBrush");
        SetResourceReference(FontProperty, "TextFont");
        ToolTip = _tip;
        ToolTipService.SetInitialShowDelay(this, 0);
        ToolTipService.SetBetweenShowDelay(this, 0);
        _tip.PlacementTarget = this;
    }

    public ChartData? Data { get => (ChartData?)GetValue(DataProperty); set => SetValue(DataProperty, value); }

    /// <summary>"18:00" or "6 PM", following the user's clock style.</summary>
    public static string AxisTime(DateTimeOffset t)
    {
        var fmt = CultureInfo.CurrentCulture.DateTimeFormat;
        return fmt.ShortTimePattern.Contains('h') // 12-hour clock
            ? t.ToString(t.Minute == 0 ? "h tt" : "h:mm tt", CultureInfo.CurrentCulture)
            : t.ToString("HH:mm", CultureInfo.CurrentCulture);
    }

    /// <summary>A clock time as the user writes it (for the screen-reader summary and the tooltip).</summary>
    public static string ClockTime(DateTimeOffset t) => t.ToString("t", CultureInfo.CurrentCulture);

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 320 : available.Width, double.IsNaN(Height) ? 132 : Height);

    protected override AutomationPeer OnCreateAutomationPeer() => new ChartPeer(this);

    private sealed class ChartPeer(BatteryChartView owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(BatteryChartView);
        protected override bool IsContentElementCore() => true;
    }

    // ---------------- Geometry ----------------

    private double Dip => VisualTreeHelper.GetDpi(this).PixelsPerDip;
    private double Snap(double v) => Math.Round(v * Dip) / Dip;
    private (double Left, double Right, double Top, double Bottom) Plot =>
        (0, Math.Max(0, ActualWidth - AxisWidth), TopPad, Math.Max(TopPad, ActualHeight - BottomPad));

    private (double X, double Width) Bar(int k, int n)
    {
        var (left, right, _, _) = Plot;
        double slot = (right - left) / n;
        double w = Snap(Math.Clamp(slot - BarGap, 2, MaxBar));
        return (Snap(left + k * slot + (slot - w) / 2), w);
    }

    private double Y(double percent)
    {
        var (_, _, top, bottom) = Plot;
        return Snap(bottom - percent / 100 * (bottom - top));
    }

    // ---------------- Drawing ----------------

    protected override void OnRender(DrawingContext dc)
    {
        // Transparent background so the whole area takes the mouse (hover, tooltip).
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var (left, right, top, bottom) = Plot;
        if (right - left < 40 || bottom - top < 20) return;

        var text = (Brush)GetValue(TextBrushProperty);
        var grid = new Pen((Brush)GetValue(GridBrushProperty), 1 / Dip);
        grid.Freeze();
        double half = 0.5 / Dip; // centre a one-pixel line on a pixel row

        foreach (int pct in new[] { 100, 50, 0 })
        {
            double y = Y(pct) + (pct == 0 ? -half : half);
            dc.DrawLine(grid, new Point(left, y), new Point(right, y));
            var label = Text($"{pct}%", text);
            dc.DrawText(label, new Point(Snap(right + 6), Snap(y - label.Height / 2)));
        }

        var d = Data;
        if (d is null || !d.HasAny)
        {
            var empty = Text("No readings in the last 24 hours", text, 12);
            dc.DrawText(empty, new Point(Snap((left + right - empty.Width) / 2), Snap((top + bottom) / 2 - empty.Height - 4)));
            DrawTimeLabels(dc, d, text, grid);
            return;
        }

        int n = d.Slots.Count;
        if (_hover is int hv && hv < n)
        {
            var (x, w) = Bar(hv, n);
            dc.DrawRoundedRectangle((Brush)GetValue(HoverBrushProperty), null,
                new Rect(x - 2, top - 2, w + 4, bottom - top + 2), Corner + 1, Corner + 1);
        }

        // Charging runs: one soft rounded wash behind the bars, with a bolt above it.
        var wash = (Brush)GetValue(ChargeBrushProperty);
        var good = (Brush)GetValue(GoodBrushProperty);
        for (int k = 0; k < n; k++)
        {
            if (!IsCharging(d, k)) continue;
            int end = k;
            while (end + 1 < n && IsCharging(d, end + 1)) end++;
            var (x0, _) = Bar(k, n);
            var (x1, w1) = Bar(end, n);
            dc.DrawRoundedRectangle(wash, null, new Rect(x0 - 1.5, top, x1 + w1 - x0 + 3, bottom - top), Corner, Corner);
            double cx = (x0 + x1 + w1) / 2;
            dc.PushTransform(new TranslateTransform(Snap(cx - 4 * 0.85), Snap(top - 13)));
            dc.PushTransform(new ScaleTransform(0.85, 0.85));
            dc.DrawGeometry(good, null, Bolt);
            dc.Pop();
            dc.Pop();
            k = end;
        }

        for (int k = 0; k < n; k++)
        {
            if (d.Slots[k].Percent is not int p) continue;
            var (x, w) = Bar(k, n);
            double y = Math.Min(Y(p), bottom - 2); // even 0 % shows a sliver
            var brush = p <= 10 ? (Brush)GetValue(LowBrushProperty)
                      : p <= 20 ? (Brush)GetValue(WarnBrushProperty)
                      : good;
            dc.DrawGeometry(brush, null, TopRounded(new Rect(x, y, w, bottom - y), Math.Min(Corner, w / 2)));
        }

        DrawTimeLabels(dc, d, text, grid);
    }

    private static bool IsCharging(ChartData d, int k) => d.Slots[k] is { Percent: not null, Charging: true };

    private void DrawTimeLabels(DrawingContext dc, ChartData? d, Brush brush, Pen grid)
    {
        if (d is null) return;
        var (left, right, top, bottom) = Plot;
        double span = (d.To - d.From).TotalSeconds;
        foreach (var t in d.Ticks(TimeSpan.FromHours(6)))
        {
            double x = Snap(left + (t - d.From).TotalSeconds / span * (right - left)) + 0.5 / Dip;
            dc.PushOpacity(0.5); // time rules stay quieter than the level lines
            dc.DrawLine(grid, new Point(x, top), new Point(x, bottom));
            dc.Pop();
            var label = Text(AxisTime(t), brush);
            double lx = Math.Min(x + 3, right - label.Width);
            dc.DrawText(label, new Point(Snap(lx), Snap(bottom + 4)));
        }
    }

    /// <summary>A bar with rounded top corners and a square foot on the baseline.</summary>
    private static Geometry TopRounded(Rect r, double radius)
    {
        radius = Math.Min(radius, r.Height);
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(r.Left, r.Bottom), true, true);
            c.LineTo(new Point(r.Left, r.Top + radius), false, false);
            c.ArcTo(new Point(r.Left + radius, r.Top), new Size(radius, radius), 0, false, SweepDirection.Clockwise, false, false);
            c.LineTo(new Point(r.Right - radius, r.Top), false, false);
            c.ArcTo(new Point(r.Right, r.Top + radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise, false, false);
            c.LineTo(new Point(r.Right, r.Bottom), false, false);
        }
        g.Freeze();
        return g;
    }

    private FormattedText Text(string s, Brush brush, double size = LabelSize) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface((FontFamily)GetValue(FontProperty), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            size, brush, Dip);

    // ---------------- Hover ----------------

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Data is not { } d || d.Slots.Count == 0) return;
        var (left, right, _, _) = Plot;
        double x = e.GetPosition(this).X;
        int k = (int)Math.Floor((x - left) / ((right - left) / d.Slots.Count));
        int? hover = k >= 0 && k < d.Slots.Count ? k : null;
        if (hover == _hover) return;
        _hover = hover;
        if (hover is int i)
        {
            var s = d.Slots[i];
            _tip.Content = $"{ClockTime(s.Start)}–{ClockTime(s.End)}  ·  " +
                           (s.Percent is int p ? $"{p}%{(s.Charging ? ", charging" : "")}" : "not heard");
            var (bx, bw) = Bar(i, d.Slots.Count);
            _tip.HorizontalOffset = bx + bw / 2 - 40;
            _tip.VerticalOffset = -30;
            _tip.Visibility = Visibility.Visible;
        }
        else _tip.Visibility = Visibility.Collapsed;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = null;
        InvalidateVisual();
    }
}
