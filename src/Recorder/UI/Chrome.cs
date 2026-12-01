using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Recorder.Platform;

namespace Recorder.UI;

public static class Chrome
{
    /// <summary>Dark title bar, square window corners, title bar colours matching the window.</summary>
    public static void ApplyDark(Window w)
    {
        IntPtr hwnd = new WindowInteropHelper(w).Handle;
        int on = 1;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, 4);
        int corner = Native.DWMWCP_DONOTROUND;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, 4);
        int caption = 0x1B1818;                        // COLORREF 0x00BBGGRR: #18181B
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_CAPTION_COLOR, ref caption, 4);
        int border = 0x342E2E;                         // #2E2E34
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_BORDER_COLOR, ref border, 4);
        int text = 0xEAE7E7;                           // #E7E7EA
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_TEXT_COLOR, ref text, 4);
    }
}

public enum TrayState { Off, Replay, Recording, Error }

/// <summary>Icons drawn at runtime: a ring, filled red while recording.</summary>
public static class Icons
{
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);

    private static readonly Dictionary<(TrayState, int), Icon> Cache = new();

    public static Icon Tray(TrayState state, int size)
    {
        if (Cache.TryGetValue((state, size), out var icon)) return icon;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            float s = size;
            float stroke = Math.Max(1.5f, s / 10f);
            var ringRect = new RectangleF(stroke / 2 + s * 0.06f, stroke / 2 + s * 0.06f, s - stroke - s * 0.12f, s - stroke - s * 0.12f);
            var ringColor = state switch
            {
                TrayState.Off => System.Drawing.Color.FromArgb(150, 150, 158),
                TrayState.Error => System.Drawing.Color.FromArgb(229, 72, 77),
                _ => System.Drawing.Color.FromArgb(235, 235, 238),
            };
            using (var pen = new System.Drawing.Pen(ringColor, stroke)) g.DrawEllipse(pen, ringRect);
            if (state is TrayState.Replay or TrayState.Recording)
            {
                float d = s * (state == TrayState.Recording ? 0.44f : 0.30f);
                var dot = new RectangleF((s - d) / 2, (s - d) / 2, d, d);
                using var brush = new SolidBrush(state == TrayState.Recording ? System.Drawing.Color.FromArgb(229, 72, 77) : ringColor);
                g.FillEllipse(brush, dot);
            }
        }
        IntPtr h = bmp.GetHicon();
        icon = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        Cache[(state, size)] = icon;
        return icon;
    }

    private static ImageSource? _windowIcon;
    public static ImageSource WindowIcon
    {
        get
        {
            if (_windowIcon != null) return _windowIcon;
            var icon = Tray(TrayState.Replay, 32);
            var src = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return _windowIcon = src;
        }
    }
}
