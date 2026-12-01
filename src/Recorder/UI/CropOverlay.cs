using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Recorder.Media;

namespace Recorder.UI;

/// <summary>Crop rectangle drawn over the preview. Works in video pixels; the editor tells it
/// where the video is displayed inside the control.</summary>
public sealed class CropOverlay : FrameworkElement
{
    public Rect VideoRect { get; set; }          // where the video is drawn, in control coordinates
    public int VideoWidth { get; set; }
    public int VideoHeight { get; set; }
    public double? Aspect { get; private set; } // width / height, null = free
    public CropRect Crop { get; private set; } = new(0, 0, 0, 0);
    public bool Active { get; private set; }

    public event Action? CropChanged;

    private enum Hit { None, Move, N, S, E, W, NE, NW, SE, SW }
    private Hit _drag;
    private Point _dragStart;
    private Rect _startRect;

    private static readonly Brush Shade = Frozen(Color.FromArgb(150, 0, 0, 0));
    private static readonly Brush HandleFill = Frozen(Color.FromRgb(0xE7, 0xE7, 0xEA));
    private static readonly Pen EdgePen = FrozenPen(Color.FromRgb(0xE7, 0xE7, 0xEA), 1);
    private static readonly Pen GuidePen = FrozenPen(Color.FromArgb(70, 255, 255, 255), 1);
    private static readonly Typeface Mono = new("Cascadia Mono");

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static Pen FrozenPen(Color c, double w) { var p = new Pen(new SolidColorBrush(c), w); p.Freeze(); return p; }

    public void Configure(int videoW, int videoH)
    {
        VideoWidth = videoW;
        VideoHeight = videoH;
        Crop = new CropRect(0, 0, videoW, videoH);
        Active = false;
        Aspect = null;
        InvalidateVisual();
    }

    /// <summary>Turn cropping on with an aspect ratio (null = free), or off.</summary>
    public void SetMode(bool active, double? aspect)
    {
        Active = active;
        Aspect = aspect;
        if (active && VideoWidth > 0)
        {
            if (aspect is double a)
            {
                // Largest centred rectangle of that aspect.
                double w = VideoWidth, h = w / a;
                if (h > VideoHeight) { h = VideoHeight; w = h * a; }
                Crop = new CropRect((int)((VideoWidth - w) / 2), (int)((VideoHeight - h) / 2), (int)w, (int)h).Even(VideoWidth, VideoHeight);
            }
            else if (Crop.IsFull(VideoWidth, VideoHeight) || Crop.W == 0)
            {
                Crop = new CropRect(VideoWidth / 10, VideoHeight / 10, VideoWidth * 8 / 10, VideoHeight * 8 / 10).Even(VideoWidth, VideoHeight);
            }
        }
        IsHitTestVisible = active;
        InvalidateVisual();
        CropChanged?.Invoke();
    }

    private double Scale => VideoWidth > 0 ? VideoRect.Width / VideoWidth : 1;

    private Rect ToScreen(CropRect c) => new(VideoRect.X + c.X * Scale, VideoRect.Y + c.Y * Scale, c.W * Scale, c.H * Scale);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (!Active || VideoWidth == 0) return;
        var r = ToScreen(Crop);

        var outside = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(VideoRect), new RectangleGeometry(r));
        dc.DrawGeometry(Shade, null, outside);

        for (int i = 1; i <= 2; i++)
        {
            double gx = r.X + r.Width * i / 3, gy = r.Y + r.Height * i / 3;
            dc.DrawLine(GuidePen, new Point(gx, r.Top), new Point(gx, r.Bottom));
            dc.DrawLine(GuidePen, new Point(r.Left, gy), new Point(r.Right, gy));
        }
        dc.DrawRectangle(null, EdgePen, new Rect(Math.Round(r.X) + 0.5, Math.Round(r.Y) + 0.5, Math.Round(r.Width) - 1, Math.Round(r.Height) - 1));

        const double hs = 8;
        foreach (var p in HandlePoints(r))
            dc.DrawRectangle(HandleFill, null, new Rect(p.X - hs / 2, p.Y - hs / 2, hs, hs));

        var ft = new FormattedText($"{Crop.W}×{Crop.H}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, 11, HandleFill, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var label = new Rect(r.X + 8, r.Y + 8, ft.Width + 10, ft.Height + 4);
        dc.DrawRectangle(Shade, null, label);
        dc.DrawText(ft, new Point(label.X + 5, label.Y + 2));
    }

    private static IEnumerable<Point> HandlePoints(Rect r)
    {
        yield return r.TopLeft; yield return r.TopRight; yield return r.BottomLeft; yield return r.BottomRight;
        yield return new Point(r.X + r.Width / 2, r.Top); yield return new Point(r.X + r.Width / 2, r.Bottom);
        yield return new Point(r.Left, r.Y + r.Height / 2); yield return new Point(r.Right, r.Y + r.Height / 2);
    }

    private Hit HitTest(Point p)
    {
        var r = ToScreen(Crop);
        const double t = 9;
        bool l = Math.Abs(p.X - r.Left) < t, rt = Math.Abs(p.X - r.Right) < t;
        bool tp = Math.Abs(p.Y - r.Top) < t, bt = Math.Abs(p.Y - r.Bottom) < t;
        bool inX = p.X > r.Left - t && p.X < r.Right + t, inY = p.Y > r.Top - t && p.Y < r.Bottom + t;
        if (l && tp) return Hit.NW;
        if (rt && tp) return Hit.NE;
        if (l && bt) return Hit.SW;
        if (rt && bt) return Hit.SE;
        if (tp && inX) return Hit.N;
        if (bt && inX) return Hit.S;
        if (l && inY) return Hit.W;
        if (rt && inY) return Hit.E;
        return r.Contains(p) ? Hit.Move : Hit.None;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_drag == Hit.None)
        {
            Cursor = HitTest(p) switch
            {
                Hit.NW or Hit.SE => Cursors.SizeNWSE,
                Hit.NE or Hit.SW => Cursors.SizeNESW,
                Hit.N or Hit.S => Cursors.SizeNS,
                Hit.E or Hit.W => Cursors.SizeWE,
                Hit.Move => Cursors.SizeAll,
                _ => Cursors.Arrow,
            };
            return;
        }

        double dx = (p.X - _dragStart.X) / Scale, dy = (p.Y - _dragStart.Y) / Scale;
        double x = _startRect.X, y = _startRect.Y, w = _startRect.Width, h = _startRect.Height;
        const double min = 32;
        if (_drag == Hit.Move)
        {
            x = Math.Clamp(x + dx, 0, VideoWidth - w);
            y = Math.Clamp(y + dy, 0, VideoHeight - h);
        }
        else
        {
            double right = x + w, bottom = y + h;
            if (_drag is Hit.W or Hit.NW or Hit.SW) x = Math.Clamp(x + dx, 0, right - min);
            if (_drag is Hit.E or Hit.NE or Hit.SE) right = Math.Clamp(right + dx, x + min, VideoWidth);
            if (_drag is Hit.N or Hit.NW or Hit.NE) y = Math.Clamp(y + dy, 0, bottom - min);
            if (_drag is Hit.S or Hit.SW or Hit.SE) bottom = Math.Clamp(bottom + dy, y + min, VideoHeight);
            w = right - x;
            h = bottom - y;

            if (Aspect is double a)
            {
                // Keep the ratio, anchored on the edge or corner opposite the one being dragged.
                bool horizontalDriver = _drag is Hit.E or Hit.W || (_drag is Hit.NE or Hit.NW or Hit.SE or Hit.SW && Math.Abs(dx) >= Math.Abs(dy));
                if (horizontalDriver) h = w / a; else w = h * a;
                if (_drag is Hit.N or Hit.S) x = _startRect.X + (_startRect.Width - w) / 2;
                if (_drag is Hit.E or Hit.W) y = _startRect.Y + (_startRect.Height - h) / 2;
                if (_drag is Hit.NW or Hit.SW or Hit.W) x = _startRect.Right - w;
                if (_drag is Hit.NW or Hit.NE or Hit.N) y = _startRect.Bottom - h;
                if (x < 0 || y < 0 || x + w > VideoWidth || y + h > VideoHeight) return;
            }
        }
        Crop = new CropRect((int)Math.Round(x), (int)Math.Round(y), (int)Math.Round(w), (int)Math.Round(h)).Even(VideoWidth, VideoHeight);
        InvalidateVisual();
        CropChanged?.Invoke();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!Active) return;
        _drag = HitTest(e.GetPosition(this));
        if (_drag == Hit.None) return;
        _dragStart = e.GetPosition(this);
        _startRect = new Rect(Crop.X, Crop.Y, Crop.W, Crop.H);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _drag = Hit.None;
        ReleaseMouseCapture();
    }
}
