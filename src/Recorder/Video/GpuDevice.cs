using System.Runtime.InteropServices;
using Recorder.Platform;
using Recorder.Util;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.DirectX.Direct3D11;

namespace Recorder.Video;

public enum GpuVendor { Unknown, Nvidia, Amd, Intel }

/// <summary>D3D11 device shared by capture, colour conversion and the hardware encoder.</summary>
public sealed class GpuDevice : IDisposable
{
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public IDirect3DDevice WinRtDevice { get; }
    public GpuVendor Vendor { get; }
    public string AdapterName { get; }

    private GpuDevice(ID3D11Device device, ID3D11DeviceContext context, IDirect3DDevice winrt, GpuVendor vendor, string name)
    {
        Device = device; Context = context; WinRtDevice = winrt; Vendor = vendor; AdapterName = name;
    }

    public static GpuVendor VendorFromId(uint id) => id switch
    {
        0x10DE => GpuVendor.Nvidia,
        0x1002 or 0x1022 => GpuVendor.Amd,
        0x8086 => GpuVendor.Intel,
        _ => GpuVendor.Unknown,
    };

    /// <summary>Create a device on the GPU that drives <paramref name="hMonitor"/>, or the strongest
    /// hardware GPU when that monitor belongs to a virtual display adapter.</summary>
    public static unsafe GpuDevice Create(IntPtr hMonitor)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? chosen = null;
        IDXGIAdapter1? best = null;
        ulong bestMem = 0;
        var all = new List<IDXGIAdapter1>();

        for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
        {
            all.Add(adapter);
            var desc = adapter.Description1;
            if ((desc.Flags & AdapterFlags.Software) != 0) continue;
            var vendor = VendorFromId(desc.VendorId);
            if (vendor != GpuVendor.Unknown && (ulong)desc.DedicatedVideoMemory > bestMem)
            {
                best = adapter;
                bestMem = (ulong)desc.DedicatedVideoMemory;
            }
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                using (output)
                {
                    if (output.Description.Monitor == hMonitor && vendor != GpuVendor.Unknown) chosen ??= adapter;
                }
            }
        }

        var pick = chosen ?? best ?? (all.Count > 0 ? all[0] : throw new InvalidOperationException("No graphics adapter found"));
        var pickDesc = pick.Description1;

        var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
        D3D11.D3D11CreateDevice(pick, DriverType.Unknown, flags, levels, out ID3D11Device? device, out ID3D11DeviceContext? context).CheckError();
        foreach (var a in all) a.Dispose();

        // WGC and FFmpeg both touch the device from their own threads.
        using (var mt = device!.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);

        // Keep our small amount of GPU work from being starved when a game saturates the GPU.
        // Fails without privileges on some systems, which is fine.
        using (var dxgiDevice = device.QueryInterface<IDXGIDevice>())
        {
            Native.RaiseGpuPriority();
            var pr = dxgiDevice.SetGPUThreadPriority(7);
            if (pr.Failure) Log.Info($"GPU thread priority not raised ({pr})");

            Native.Check(Native.CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out IntPtr inspectable), "CreateDirect3D11DeviceFromDXGIDevice");
            var winrt = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            Marshal.Release(inspectable);

            var vendorKind = VendorFromId(pickDesc.VendorId);
            Log.Info($"GPU: {pickDesc.Description.Trim()} ({vendorKind})");
            return new GpuDevice(device, context!, winrt, vendorKind, pickDesc.Description.Trim());
        }
    }

    public bool IsRemoved
    {
        get
        {
            try { return Device.DeviceRemovedReason.Failure; } catch { return true; }
        }
    }

    public void Dispose()
    {
        try { (WinRtDevice as IDisposable)?.Dispose(); } catch { }
        Context.ClearState();
        Context.Flush();
        Context.Dispose();
        Device.Dispose();
    }
}
