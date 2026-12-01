using System.Runtime.InteropServices;
using Recorder.Platform;
using Recorder.Util;
using Vortice.Direct3D11;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace Recorder.Video;

/// <summary>Windows.Graphics.Capture of a monitor or a window. Read-only OS capture: nothing is
/// injected into or hooked inside the captured process.</summary>
public sealed class WgcCapture : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private SizeInt32 _poolSize;
    private volatile bool _closed;

    public bool IsClosed => _closed;
    public bool IsWindow { get; }
    public IntPtr Handle { get; }
    public string Description { get; }

    private WgcCapture(GpuDevice gpu, GraphicsCaptureItem item, bool isWindow, IntPtr handle, bool cursor, int fps)
    {
        _gpu = gpu;
        _item = item;
        IsWindow = isWindow;
        Handle = handle;
        Description = isWindow ? $"window \"{item.DisplayName}\"" : $"display {item.DisplayName}";
        _poolSize = item.Size;
        _item.Closed += (_, _) => _closed = true;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(gpu.WinRtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = cursor;
        try { _session.IsBorderRequired = false; } catch { }
        // Let the capture run up to twice the output rate: enough to never miss a frame,
        // without copying 240 frames a second from a high refresh display.
        try { _session.MinUpdateInterval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / (fps * 2)); } catch { }
        _session.StartCapture();
    }

    private static bool _accessRequested;
    public static void RequestBorderlessAccess()
    {
        if (_accessRequested) return;
        _accessRequested = true;
        try
        {
            var op = GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless);
            var task = op.AsTask();
            task.Wait(2000);
        }
        catch (Exception ex) { Log.Warn($"Borderless capture access not granted: {ex.Message}"); }
    }

    public static WgcCapture ForMonitor(GpuDevice gpu, IntPtr hMonitor, bool cursor, int fps) =>
        new(gpu, CreateItem(hMonitor, monitor: true), false, hMonitor, cursor, fps);

    public static WgcCapture ForWindow(GpuDevice gpu, IntPtr hwnd, bool cursor, int fps) =>
        new(gpu, CreateItem(hwnd, monitor: false), true, hwnd, cursor, fps);

    private static unsafe GraphicsCaptureItem CreateItem(IntPtr handle, bool monitor)
    {
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Native.Check(Native.WindowsCreateString(cls, cls.Length, out IntPtr hs), "WindowsCreateString");
        try
        {
            var iidInterop = new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
            Native.Check(Native.RoGetActivationFactory(hs, ref iidInterop, out IntPtr interop), "RoGetActivationFactory");
            try
            {
                var iidItem = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
                IntPtr* vtbl = *(IntPtr**)interop;
                // IGraphicsCaptureItemInterop: 3 = CreateForWindow, 4 = CreateForMonitor
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtbl[monitor ? 4 : 3];
                IntPtr itemPtr;
                Native.Check(fn(interop, handle, &iidItem, &itemPtr), monitor ? "CreateForMonitor" : "CreateForWindow");
                var item = GraphicsCaptureItem.FromAbi(itemPtr);
                Marshal.Release(itemPtr);
                return item;
            }
            finally { Marshal.Release(interop); }
        }
        finally { Native.WindowsDeleteString(hs); }
    }

    /// <summary>Returns the newest frame since the last call, or null if nothing changed.</summary>
    public Direct3D11CaptureFrame? TryGetLatest()
    {
        Direct3D11CaptureFrame? latest = null;
        while (true)
        {
            var f = _pool.TryGetNextFrame();
            if (f == null) break;
            latest?.Dispose();
            latest = f;
        }
        if (latest != null)
        {
            var cs = latest.ContentSize;
            if (cs.Width > 0 && cs.Height > 0 && (cs.Width != _poolSize.Width || cs.Height != _poolSize.Height))
            {
                _poolSize = cs;
                _pool.Recreate(_gpu.WinRtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, cs);
            }
        }
        return latest;
    }

    public static unsafe ID3D11Texture2D GetTexture(Direct3D11CaptureFrame frame)
    {
        IntPtr unk = WinRT.MarshalInterface<IDirect3DSurface>.FromManaged(frame.Surface);
        try
        {
            var iidAccess = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
            Native.Check(Marshal.QueryInterface(unk, ref iidAccess, out IntPtr access), "IDirect3DDxgiInterfaceAccess");
            try
            {
                var iidTex = typeof(ID3D11Texture2D).GUID;
                IntPtr* vtbl = *(IntPtr**)access;
                var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[3];
                IntPtr tex;
                Native.Check(getInterface(access, &iidTex, &tex), "GetInterface(ID3D11Texture2D)");
                return new ID3D11Texture2D(tex);
            }
            finally { Marshal.Release(access); }
        }
        finally { Marshal.Release(unk); }
    }

    public void Dispose()
    {
        try { _session.Dispose(); } catch { }
        try { _pool.Dispose(); } catch { }
    }
}
