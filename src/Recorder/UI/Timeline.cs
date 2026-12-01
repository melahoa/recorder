using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Recorder.UI;

/// <summary>Trim timeline: track with in/out handles, the kept range highlighted, a playhead, and
/// time ticks. Drag a handle to trim, click or drag anywhere else to scrub.</summary>
public sealed class Timeline : FrameworkElement
{
    private const double TrackTop = 4, TrackHeight = 30, HandleWidth = 7;

    public double Duration { get; set; }
    public double In { get; private set; }
    public double Out { get; private set; }
    public double Position { get; private set; }
    public double FrameDuration { get; set; } = 1 / 60.0;

    public event Action<double>? Scrubbed;        // user clicked or dragged the playhead
    public event Action<double>? HandleDragged;   // user is dragging the start or end handle
    public event Action? RangeChanged;

    private enum Drag { None, In, Out, Playhead }
    private Drag _drag;
    public bool IsDragging => _drag != Drag.None;

    private static readonly Brush TrackBrush = Frozen(0x1E, 0x1E, 0x22);
    private static readonly Brush KeptBrush = Frozen(0x34, 0x34, 0x3B);
    private static readonly Brush HandleBrush = Frozen(0xE7, 0xE7, 0xEA);
    private static readonly Brush TickBrush = Frozen(0x3A, 0x3A, 0x42);
    private static readonly Brush LabelBrush = Frozen(0x6B, 0x6B, 0x73);
    private static readonly Pen PlayheadPen = FrozenPen(Color.FromRgb(0xE5, 0x48, 0x4D), 2);
    private static readonly Pen BorderPen = FrozenPen(Color.FromRgb(0x2E, 0x2E, 0x34), 1);
    private static readonly Typeface Mono = new("Cascadia Mono");

    public Timeline()
    {
        Height = 56;
        Focusable = false;
        Cursor = Cursors.Arrow;
    }

    private static Brush Frozen(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
    private static Pen FrozenPen(Color c, double w) { var p = new Pen(new SolidColorBrush(c), w); p.Freeze(); return p; }

    public void Reset(double duration)
    {
        Duration = duration;
        In = 0;
        Out = duration;
        Position = 0;
        InvalidateVisual();
    }

    public void SetPosition(double t) { Position = Math.Clamp(t, 0, Duration); InvalidateVisual(); }
    public void SetIn(double t) { In = Math.Clamp(t, 0, Math.Max(0, Out - FrameDuration)); InvalidateVisual(); RangeChanged?.Invoke(); }
    public void SetOut(double t) { Out = Math.Clamp(t, In + FrameDuration, Duration); InvalidateVisual(); RangeChanged?.Invoke(); }

    private double X(double t) => Duration <= 0 ? 0 : HandleWidth + (ActualWidth - 2 * HandleWidth) * t / Duration;
    private double T(double x) => Duration <= 0 ? 0 : Math.Clamp((x - HandleWidth) / (ActualWidth - 2 * HandleWidth) * Duration, 0, Duration);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));
        var track = new Rect(HandleWidth, TrackTop, Math.Max(0, w - 2 * HandleWidth), TrackHeight);
        dc.DrawRectangle(TrackBrush, BorderPen, track);
        if (Duration <= 0) return;

        double xi = X(In), xo = X(Out);
        dc.DrawRectangle(KeptBrush, null, new Rect(xi, TrackTop, Math.Max(0, xo - xi), TrackHeight));

        // Ticks: pick a step that keeps labels at least ~70 px apart.
        double[] steps = { 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800 };
        double pxPerSec = track.Width / Duration;
        double step = steps.FirstOrDefault(s => s * pxPerSec >= 70, 3600);
        for (double t = 0; t <= Duration + 1e-6; t += step)
        {
            double x = Math.Round(X(t)) + 0.5;
            dc.DrawRectangle(TickBrush, null, new Rect(x, TrackTop + TrackHeight, 1, 4));
            var ft = new FormattedText(Label(t, step), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, 10, LabelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            double lx = Math.Clamp(x - ft.Width / 2, 0, w - ft.Width);
            dc.DrawText(ft, new Point(lx, TrackTop + TrackHeight + 6));
        }

        // Handles sit just outside the kept range.
        dc.DrawRectangle(HandleBrush, null, new Rect(xi - HandleWidth, TrackTop, HandleWidth, TrackHeight));
        dc.DrawRectangle(HandleBrush, null, new Rect(xo, TrackTop, HandleWidth, TrackHeight));
        var grip = FrozenPen(Color.FromRgb(0x14, 0x14, 0x16), 1);
        dc.DrawLine(grip, new Point(xi - HandleWidth / 2, TrackTop + 10), new Point(xi - HandleWidth / 2, TrackTop + TrackHeight - 10));
        dc.DrawLine(grip, new Point(xo + HandleWidth / 2, TrackTop + 10), new Point(xo + HandleWidth / 2, TrackTop + TrackHeight - 10));

        double xp = Math.Round(X(Position));
        dc.DrawLine(PlayheadPen, new Point(xp, TrackTop - 3), new Point(xp, TrackTop + TrackHeight + 3));
    }

    private static string Label(double t, double step)
    {
        var ts = TimeSpan.FromSeconds(t);
        if (step < 1) return $"{(int)ts.TotalMinutes}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : $"{(int)ts.TotalMinutes}:{ts.Seconds:00}";
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Duration <= 0) return;
        double x = e.GetPosition(this).X;
        double xi = X(In), xo = X(Out);
        if (x >= xi - HandleWidth - 3 && x <= xi + 2) _drag = Drag.In;
        else if (x >= xo - 2 && x <= xo + HandleWidth + 3) _drag = Drag.Out;
        else { _drag = Drag.Playhead; Scrub(x); }
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        double x = e.GetPosition(this).X;
        if (_drag == Drag.None)
        {
            double xi = X(In), xo = X(Out);
            Cursor = (x >= xi - HandleWidth - 3 && x <= xi + 2) || (x >= xo - 2 && x <= xo + HandleWidth + 3) ? Cursors.SizeWE : Cursors.Arrow;
            return;
        }
        switch (_drag)
        {
            case Drag.In: SetIn(Snap(T(x))); HandleDragged?.Invoke(In); Position = In; break;
            case Drag.Out: SetOut(Snap(T(x))); HandleDragged?.Invoke(Math.Max(In, Out - FrameDuration)); Position = Math.Max(In, Out - FrameDuration); break;
            case Drag.Playhead: Scrub(x); break;
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _drag = Drag.None;
        ReleaseMouseCapture();
    }

    private void Scrub(double x)
    {
        Position = Snap(T(x));
        Scrubbed?.Invoke(Position);
        InvalidateVisual();
    }

    private double Snap(double t) => Math.Round(t / FrameDuration) * FrameDuration;
}
