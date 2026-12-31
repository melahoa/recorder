using System.Runtime.InteropServices;
using System.Text;

namespace Recorder.Platform;

internal static partial class Native
{
    [DllImport("gdi32.dll")] private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priorityClass);
    private static bool _gpuPriorityRaised;

    /// <summary>Let our few small GPU jobs per frame go ahead of a game that has the GPU at 100%.
    /// "High" on purpose: "realtime" is known to freeze NVIDIA drivers when video memory runs out.</summary>
    public static void RaiseGpuPriority()
    {
        if (_gpuPriorityRaised) return;
        _gpuPriorityRaised = true;
        const int High = 4;
        int status = D3DKMTSetProcessSchedulingPriorityClass(new IntPtr(-1), High);   // -1 = this process
        if (status != 0) Util.Log.Info($"GPU scheduling priority not raised (0x{status:X8})");
    }

    // ---------------- user32 ----------------
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] public static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr hWnd, StringBuilder text, int max);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX info);
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] public static extern int GetWindowLongW(IntPtr hWnd, int index);

    public const uint MONITOR_DEFAULTTONULL = 0, MONITOR_DEFAULTTOPRIMARY = 1, MONITOR_DEFAULTTONEAREST = 2;
    public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;
    public const int WM_HOTKEY = 0x0312;
    public const int GWL_STYLE = -16;
    public const int WS_CAPTION = 0x00C00000;

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; public int Width => Right - Left; public int Height => Bottom - Top; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    public static IntPtr PrimaryMonitor() => MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);

    public static bool TryGetMonitorInfo(IntPtr hMon, out MONITORINFOEX info)
    {
        info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        return GetMonitorInfoW(hMon, ref info);
    }

    public static string WindowTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string WindowClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    // ---------------- kernel32 ----------------
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr CreateWaitableTimerExW(IntPtr attrs, IntPtr name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern uint QueryDosDeviceW(string? device, StringBuilder target, int max);
    [DllImport("kernel32.dll")] public static extern IntPtr CreateEventW(IntPtr attrs, bool manualReset, bool initialState, IntPtr name);
    [DllImport("kernel32.dll")] public static extern bool SetEvent(IntPtr handle);
    [DllImport("kernel32.dll")] public static extern bool AttachConsole(int pid);
    [DllImport("avrt.dll", CharSet = CharSet.Unicode)] public static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [DllImport("avrt.dll")] public static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

    public const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2;
    public const uint TIMER_ALL_ACCESS = 0x1F0003;

    // ---------------- ntdll: process image name without opening a handle ----------------
    // SystemProcessIdInformation (0x58) returns the image path for a PID without OpenProcess.
    // This matters for anti-cheat: we never open a handle to the game process.
    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_PROCESS_ID_INFORMATION { public IntPtr ProcessId; public UNICODE_STRING ImageName; }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, ref SYSTEM_PROCESS_ID_INFORMATION info, int length, out int returnLength);

    public static unsafe string? GetProcessImagePath(uint pid)
    {
        const int SystemProcessIdInformation = 0x58;
        const int bufBytes = 1024;
        IntPtr buf = Marshal.AllocHGlobal(bufBytes);
        try
        {
            var info = new SYSTEM_PROCESS_ID_INFORMATION
            {
                ProcessId = (IntPtr)pid,
                ImageName = new UNICODE_STRING { Length = 0, MaximumLength = bufBytes, Buffer = buf }
            };
            int status = NtQuerySystemInformation(SystemProcessIdInformation, ref info, Marshal.SizeOf<SYSTEM_PROCESS_ID_INFORMATION>(), out _);
            if (status != 0 || info.ImageName.Length == 0) return null;
            string ntPath = new string((char*)buf, 0, info.ImageName.Length / 2);
            return NtPathToDosPath(ntPath);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static Dictionary<string, string>? _deviceMap;
    private static string NtPathToDosPath(string ntPath)
    {
        if (_deviceMap == null)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var drive in Environment.GetLogicalDrives())
            {
                string letter = drive.TrimEnd('\\');
                var sb = new StringBuilder(512);
                if (QueryDosDeviceW(letter, sb, sb.Capacity) != 0) map[sb.ToString()] = letter;
            }
            _deviceMap = map;
        }
        foreach (var kv in _deviceMap)
            if (ntPath.StartsWith(kv.Key + "\\", StringComparison.OrdinalIgnoreCase))
                return kv.Value + ntPath.Substring(kv.Key.Length);
        return ntPath;
    }

    public static void ResetDeviceMap() => _deviceMap = null;

    // ---------------- dwm ----------------
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_CAPTION_COLOR = 35;
    public const int DWMWA_TEXT_COLOR = 36;
    public const int DWMWCP_DONOTROUND = 1;

    // ---------------- combase / WinRT ----------------
    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    public static extern int WindowsCreateString(string source, int length, out IntPtr hstring);
    [DllImport("combase.dll")] public static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll")] public static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

    [DllImport("d3d11.dll")] public static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    // ---------------- ole32 ----------------
    [DllImport("ole32.dll")] public static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    public const uint COINIT_MULTITHREADED = 0;

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} failed (0x{hr:X8})", hr);
    }
}
