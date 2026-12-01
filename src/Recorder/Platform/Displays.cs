using System.Runtime.InteropServices;

namespace Recorder.Platform;

public sealed record DisplayInfo(IntPtr Handle, string DeviceName, int Width, int Height, int RefreshHz, bool Primary)
{
    public string Label => $"{(Primary ? "Primary" : DeviceName.Replace(@"\\.\", ""))} — {Width}×{Height} {RefreshHz} Hz";
}

public static class Displays
{
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref Native.RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY;
        public int dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string device, int mode, ref DEVMODE dm);

    public static List<DisplayInfo> List()
    {
        var list = new List<DisplayInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr hdc, ref Native.RECT r, IntPtr d) =>
        {
            if (Native.TryGetMonitorInfo(h, out var mi))
            {
                var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
                int hz = EnumDisplaySettingsW(mi.szDevice, -1, ref dm) ? dm.dmDisplayFrequency : 0;
                list.Add(new DisplayInfo(h, mi.szDevice, mi.rcMonitor.Width, mi.rcMonitor.Height, hz, (mi.dwFlags & 1) != 0));
            }
            return true;
        }, IntPtr.Zero);
        return list.OrderByDescending(d => d.Primary).ThenBy(d => d.DeviceName).ToList();
    }
}
