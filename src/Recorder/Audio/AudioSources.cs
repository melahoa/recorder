using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Recorder.Media;
using Recorder.Platform;
using Recorder.Util;

namespace Recorder.Audio;

/// <summary>Thread-safe ring of 48 kHz stereo float frames.</summary>
public sealed class AudioFifo
{
    private readonly float[] _buf;
    private readonly int _capFrames;
    private int _read, _count; // in frames
    private readonly object _gate = new();
    public long LastWriteTicks;

    public AudioFifo(int capacityFrames)
    {
        _capFrames = capacityFrames;
        _buf = new float[capacityFrames * 2];
    }

    public int Count { get { lock (_gate) return _count; } }

    public void Write(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / 2;
        lock (_gate)
        {
            if (frames > _capFrames) { interleaved = interleaved.Slice((frames - _capFrames) * 2); frames = _capFrames; }
            int overflow = _count + frames - _capFrames;
            if (overflow > 0) { _read = (_read + overflow) % _capFrames; _count -= overflow; }
            int write = (_read + _count) % _capFrames;
            int first = Math.Min(frames, _capFrames - write);
            interleaved.Slice(0, first * 2).CopyTo(_buf.AsSpan(write * 2));
            if (first < frames) interleaved.Slice(first * 2).CopyTo(_buf.AsSpan(0));
            _count += frames;
            LastWriteTicks = Environment.TickCount64;
        }
    }

    public int Read(Span<float> dst, int frames)
    {
        lock (_gate)
        {
            frames = Math.Min(frames, _count);
            int first = Math.Min(frames, _capFrames - _read);
            _buf.AsSpan(_read * 2, first * 2).CopyTo(dst);
            if (first < frames) _buf.AsSpan(0, (frames - first) * 2).CopyTo(dst.Slice(first * 2));
            _read = (_read + frames) % _capFrames;
            _count -= frames;
            return frames;
        }
    }

    public void Discard(int frames)
    {
        lock (_gate)
        {
            frames = Math.Min(frames, _count);
            _read = (_read + frames) % _capFrames;
            _count -= frames;
        }
    }

    public void Clear() { lock (_gate) { _read = 0; _count = 0; } }
}

/// <summary>Converts whatever the device delivers to 48 kHz stereo float.</summary>
internal sealed unsafe class Resampler : IDisposable
{
    private SwrContext* _swr;
    private readonly WaveFormat _fmt;
    private readonly bool _passthrough;
    private float[] _out = new float[4096];
    private byte[] _zeros = Array.Empty<byte>();

    public Resampler(WaveFormat fmt)
    {
        _fmt = fmt;
        _passthrough = fmt.IsFloat && fmt.BitsPerSample == 32 && fmt.Channels == 2 && fmt.SampleRate == 48000;
        if (_passthrough) return;

        AVSampleFormat inFmt = fmt.IsFloat ? AVSampleFormat.AV_SAMPLE_FMT_FLT
            : fmt.BitsPerSample == 16 ? AVSampleFormat.AV_SAMPLE_FMT_S16
            : AVSampleFormat.AV_SAMPLE_FMT_S32;
        if (!fmt.IsFloat && fmt.BitsPerSample == 24 && fmt.BlockAlign == fmt.Channels * 3)
            throw new NotSupportedException("packed 24-bit audio");

        AVChannelLayout inLayout, outLayout;
        if (fmt.ChannelMask != 0 && ffmpeg.av_channel_layout_from_mask(&inLayout, fmt.ChannelMask) >= 0 && inLayout.nb_channels == fmt.Channels) { }
        else ffmpeg.av_channel_layout_default(&inLayout, fmt.Channels);
        ffmpeg.av_channel_layout_default(&outLayout, 2);

        SwrContext* swr = null;
        FF.Check(ffmpeg.swr_alloc_set_opts2(&swr, &outLayout, AVSampleFormat.AV_SAMPLE_FMT_FLT, 48000, &inLayout, inFmt, fmt.SampleRate, 0, null), "swr_alloc_set_opts2");
        ffmpeg.av_channel_layout_uninit(&inLayout);
        ffmpeg.av_channel_layout_uninit(&outLayout);
        FF.Check(ffmpeg.swr_init(swr), "swr_init");
        _swr = swr;
    }

    public void Push(IntPtr data, int frames, AudioFifo fifo)
    {
        if (frames <= 0) return;
        if (_passthrough)
        {
            fifo.Write(new ReadOnlySpan<float>((void*)data, frames * 2));
            return;
        }
        int outMax = ffmpeg.swr_get_out_samples(_swr, frames);
        if (_out.Length < outMax * 2) _out = new float[outMax * 2];
        fixed (float* o = _out)
        {
            byte* outp = (byte*)o;
            byte* inp = (byte*)data;
            int n = ffmpeg.swr_convert(_swr, &outp, outMax, &inp, frames);
            if (n > 0) fifo.Write(_out.AsSpan(0, n * 2));
        }
    }

    public void PushSilence(int frames, AudioFifo fifo)
    {
        int bytes = frames * _fmt.BlockAlign;
        if (_zeros.Length < bytes) _zeros = new byte[bytes];
        fixed (byte* z = _zeros) Push((IntPtr)z, frames, fifo);
    }

    public void Dispose()
    {
        if (_swr != null) { var s = _swr; ffmpeg.swr_free(&s); _swr = null; }
    }
}

/// <summary>Watches for default device changes (headphones plugged in, etc.).</summary>
internal static class DeviceWatcher
{
    private static int _renderGen, _captureGen;
    private static IMMDeviceEnumerator? _enumerator;
    private static Client? _client;
    private static readonly object Gate = new();

    public static int RenderGeneration => Volatile.Read(ref _renderGen);
    public static int CaptureGeneration => Volatile.Read(ref _captureGen);

    public static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_client != null) return;
            try
            {
                _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                _client = new Client();
                Native.Check(_enumerator.RegisterEndpointNotificationCallback(_client), "RegisterEndpointNotificationCallback");
            }
            catch (Exception ex) { Log.Warn($"Audio device notifications unavailable: {ex.Message}"); }
        }
    }

    [ComVisible(true)]
    private sealed class Client : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, uint newState) { Interlocked.Increment(ref _renderGen); Interlocked.Increment(ref _captureGen); }
        public void OnDeviceAdded(string deviceId) { }
        public void OnDeviceRemoved(string deviceId) { Interlocked.Increment(ref _renderGen); Interlocked.Increment(ref _captureGen); }
        public void OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? id)
        {
            if (role != ERole.eConsole) return;
            if (flow == EDataFlow.eRender) Interlocked.Increment(ref _renderGen);
            else if (flow == EDataFlow.eCapture) Interlocked.Increment(ref _captureGen);
            Log.Info($"Default {(flow == EDataFlow.eRender ? "output" : "input")} device changed");
        }
        public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }
    }
}

public static class AudioDevices
{
    public sealed record Device(string Id, string Name);

    public static List<Device> ListInputs()
    {
        var list = new List<Device>();
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (en.EnumAudioEndpoints(EDataFlow.eCapture, WasapiConst.DEVICE_STATE_ACTIVE, out var col) < 0) return list;
            col.GetCount(out uint n);
            for (uint i = 0; i < n; i++)
            {
                if (col.Item(i, out var dev) < 0) continue;
                dev.GetId(out string id);
                list.Add(new Device(id, FriendlyName(dev) ?? id));
                Marshal.ReleaseComObject(dev);
            }
            Marshal.ReleaseComObject(col);
            Marshal.ReleaseComObject(en);
        }
        catch (Exception ex) { Log.Warn($"Listing audio inputs failed: {ex.Message}"); }
        return list;
    }

    internal static string? FriendlyName(IMMDevice dev)
    {
        try
        {
            if (dev.OpenPropertyStore(0, out var store) < 0) return null;
            var key = WasapiConst.PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out var pv) < 0) return null;
            string? name = pv.vt == 31 ? Marshal.PtrToStringUni(pv.pointer) : null;
            WasapiConst.PropVariantClear(ref pv);
            Marshal.ReleaseComObject(store);
            return name;
        }
        catch { return null; }
    }
}

/// <summary>Base for capture threads that recover on their own: any failure tears the client
/// down and rebuilds it, while the mixer keeps producing silence so the track never has gaps.</summary>
public abstract class AudioSource : IDisposable
{
    public AudioFifo Fifo { get; } = new(48000 * 2);
    public string Name { get; }
    public volatile bool Active;
    private Thread? _thread;
    private volatile bool _stop;
    protected bool Stopping => _stop;

    protected AudioSource(string name) { Name = name; }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "audio:" + Name, Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private void Run()
    {
        uint taskIndex = 0;
        IntPtr mmcss = Native.AvSetMmThreadCharacteristicsW("Audio", ref taskIndex);
        int failures = 0;
        string? lastError = null;
        while (!_stop)
        {
            try
            {
                RunSession();
                failures = 0;
            }
            catch (Exception ex)
            {
                Active = false;
                if (ex.Message != lastError) Log.Warn($"Audio {Name}: {ex.Message}");
                lastError = ex.Message;
                failures++;
                int delay = Math.Min(250 * (1 << Math.Min(failures, 5)), 5000);
                for (int i = 0; i < delay / 50 && !_stop; i++) Thread.Sleep(50);
            }
        }
        Active = false;
        if (mmcss != IntPtr.Zero) Native.AvRevertMmThreadCharacteristics(mmcss);
    }

    protected abstract void RunSession();

    /// <summary>Drain all pending packets from a capture client into the FIFO.</summary>
    private protected void Drain(IAudioCaptureClient capture, Resampler resampler)
    {
        while (true)
        {
            int hr = capture.GetNextPacketSize(out uint next);
            Native.Check(hr, "GetNextPacketSize");
            if (next == 0) return;
            hr = capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _);
            if (hr == WasapiConst.AUDCLNT_S_BUFFER_EMPTY) return;
            Native.Check(hr, "GetBuffer");
            if ((flags & WasapiConst.AUDCLNT_BUFFERFLAGS_SILENT) != 0) resampler.PushSilence((int)frames, Fifo);
            else resampler.Push(data, (int)frames, Fifo);
            Native.Check(capture.ReleaseBuffer(frames), "ReleaseBuffer");
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(2000);
    }
}

/// <summary>Loopback of an output device (everything you hear) or capture of an input device.</summary>
public sealed class WasapiSource : AudioSource
{
    private readonly bool _loopback;
    private readonly string _deviceId;

    public WasapiSource(bool loopback, string deviceId) : base(loopback ? "system" : "mic")
    {
        _loopback = loopback;
        _deviceId = deviceId;
    }

    protected override void RunSession()
    {
        DeviceWatcher.EnsureStarted();
        var flow = _loopback ? EDataFlow.eRender : EDataFlow.eCapture;
        int gen = _loopback ? DeviceWatcher.RenderGeneration : DeviceWatcher.CaptureGeneration;

        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        IMMDevice? dev = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        Resampler? resampler = null;
        try
        {
            if (_deviceId.Length > 0 && en.GetDevice(_deviceId, out var d) >= 0) dev = d;
            if (dev == null) Native.Check(en.GetDefaultAudioEndpoint(flow, ERole.eConsole, out dev), "no default device");

            var iid = WasapiConst.IID_IAudioClient;
            Native.Check(dev.Activate(ref iid, WasapiConst.CLSCTX_ALL, IntPtr.Zero, out object c), "Activate");
            client = (IAudioClient)c;
            Native.Check(client.GetMixFormat(out IntPtr fmtPtr), "GetMixFormat");
            WaveFormat fmt;
            try
            {
                fmt = WaveFormat.Parse(fmtPtr);
                uint flags = _loopback ? WasapiConst.AUDCLNT_STREAMFLAGS_LOOPBACK : 0;
                Native.Check(client.Initialize(WasapiConst.AUDCLNT_SHAREMODE_SHARED, flags, 2_000_000, 0, fmtPtr, IntPtr.Zero), "Initialize");
            }
            finally { WasapiConst.CoTaskMemFree(fmtPtr); }

            var iidCap = WasapiConst.IID_IAudioCaptureClient;
            Native.Check(client.GetService(ref iidCap, out object cc), "GetService");
            capture = (IAudioCaptureClient)cc;
            resampler = new Resampler(fmt);
            Native.Check(client.Start(), "Start");
            Active = true;
            Log.Info($"Audio {Name}: {AudioDevices.FriendlyName(dev) ?? "device"} ({fmt})");

            while (!Stopping)
            {
                int now = _loopback ? DeviceWatcher.RenderGeneration : DeviceWatcher.CaptureGeneration;
                if (now != gen && _deviceId.Length == 0) { Log.Info($"Audio {Name}: switching to new default device"); break; }
                Thread.Sleep(10);
                Drain(capture, resampler);
            }
            client.Stop();
        }
        finally
        {
            Active = false;
            resampler?.Dispose();
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (dev != null) Marshal.ReleaseComObject(dev);
            Marshal.ReleaseComObject(en);
        }
    }
}

/// <summary>Audio of one process tree only (Windows 10 2004+). Uses the process id; it never opens
/// the game process.</summary>
public sealed class ProcessLoopbackSource : AudioSource
{
    private readonly uint _pid;
    public uint ProcessId => _pid;

    public ProcessLoopbackSource(uint pid) : base("game") { _pid = pid; }

    [ComVisible(true)]
    private sealed class Handler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new();
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation) => Done.Set();
    }

    protected override unsafe void RunSession()
    {
        IntPtr paramsPtr = Marshal.AllocHGlobal(12);
        IntPtr pvPtr = Marshal.AllocHGlobal(sizeof(PropVariant));
        IntPtr fmtPtr = WaveFormat.AllocFloat(48000, 2);
        IntPtr evt = Native.CreateEventW(IntPtr.Zero, false, false, IntPtr.Zero);
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        Resampler? resampler = null;
        try
        {
            *(int*)paramsPtr = 1;                     // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            *(uint*)(paramsPtr + 4) = _pid;
            *(int*)(paramsPtr + 8) = 0;               // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
            var pv = new PropVariant { vt = 65, blobSize = 12, blobData = paramsPtr };
            *(PropVariant*)pvPtr = pv;

            var handler = new Handler();
            var op = WasapiConst.ActivateAudioInterfaceAsync("VAD\\Process_Loopback", WasapiConst.IID_IAudioClient, pvPtr, handler);
            if (!handler.Done.Wait(5000)) throw new TimeoutException("process loopback activation timed out");
            Native.Check(op.GetActivateResult(out int hr, out object? obj), "GetActivateResult");
            Native.Check(hr, "process loopback activation");
            client = (IAudioClient)obj!;
            Marshal.ReleaseComObject(op);

            uint flags = WasapiConst.AUDCLNT_STREAMFLAGS_LOOPBACK | WasapiConst.AUDCLNT_STREAMFLAGS_EVENTCALLBACK | WasapiConst.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM;
            Native.Check(client.Initialize(WasapiConst.AUDCLNT_SHAREMODE_SHARED, flags, 2_000_000, 0, fmtPtr, IntPtr.Zero), "Initialize");
            Native.Check(client.SetEventHandle(evt), "SetEventHandle");
            var iidCap = WasapiConst.IID_IAudioCaptureClient;
            Native.Check(client.GetService(ref iidCap, out object cc), "GetService");
            capture = (IAudioCaptureClient)cc;
            resampler = new Resampler(WaveFormat.Parse(fmtPtr));
            Native.Check(client.Start(), "Start");
            Active = true;
            Log.Info($"Audio game: capturing process tree of pid {_pid}");

            while (!Stopping)
            {
                Native.WaitForSingleObject(evt, 20);
                Drain(capture, resampler);
            }
            client.Stop();
        }
        finally
        {
            Active = false;
            resampler?.Dispose();
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            Native.CloseHandle(evt);
            Marshal.FreeHGlobal(fmtPtr);
            Marshal.FreeHGlobal(pvPtr);
            Marshal.FreeHGlobal(paramsPtr);
        }
    }
}
