using System.Diagnostics;
using FFmpeg.AutoGen;
using Recorder.Audio;
using Recorder.Media;
using Recorder.Platform;
using Recorder.Util;
using Recorder.Video;

namespace Recorder.Core;

public sealed record CaptureTarget(bool IsWindow, IntPtr Handle)
{
    public static CaptureTarget Monitor(IntPtr h) => new(false, h);
    public static CaptureTarget Window(IntPtr h) => new(true, h);
}

/// <summary>One generation of capture → encode. Video runs on its own paced thread at a constant
/// frame rate (repeating the last frame when nothing changed), audio on the mixer thread. Any
/// fatal error is stored in <see cref="Fault"/> and the engine rebuilds the whole pipeline.</summary>
public sealed unsafe class CapturePipeline : IDisposable
{
    public int Generation { get; }
    public StreamSet Streams { get; }
    public long T0 { get; }
    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public string EncoderName => _venc.Name;
    public IntPtr Monitor { get; private set; }
    /// <summary>Same timeline and stream headers as the pipeline it replaced, so buffered footage and
    /// a running recording carry straight on.</summary>
    public bool ContinuesPrevious { get; }
    /// <summary>What the video thread is doing, for stall reports.</summary>
    public volatile string Stage = "starting";

    public volatile Exception? Fault;
    public long VideoHeartbeat = Environment.TickCount64;
    public long FramesEncoded, FramesDropped, FramesCaptured;
    public event Action<CaptureTarget>? TargetLost;

    private readonly GpuDevice _gpu;
    private readonly FrameProcessor _proc;
    private readonly VideoEncoder _venc;
    private readonly AudioMixer _mixer;
    private readonly Action<Packet> _sink;
    private readonly bool _cursor;
    private Thread? _videoThread;
    private volatile bool _stop;
    private volatile CaptureTarget _target;
    private int _keyRequest;
    private bool _mixerHandedOver;
    private bool _videoStopped;

    public AudioMixer Mixer => _mixer;
    public bool GpuRemoved => _gpu.IsRemoved;

    public CapturePipeline(int generation, Settings s, IntPtr hMonitor, CaptureTarget target, uint gamePid, Action<Packet> sink, CapturePipeline? previous = null)
    {
        Generation = generation;
        Monitor = hMonitor;
        _target = target;
        _sink = sink;
        _cursor = s.CaptureCursor;
        Fps = s.Fps;

        if (!Native.TryGetMonitorInfo(hMonitor, out var mi)) throw new InvalidOperationException("Monitor not found");
        int mw = mi.rcMonitor.Width, mh = mi.rcMonitor.Height;
        int h = s.OutputHeight > 0 ? Math.Min(s.OutputHeight, mh) : mh;
        int w = (int)Math.Round(mw * (double)h / mh);
        Width = w & ~1;
        Height = h & ~1;

        try
        {
            _gpu = GpuDevice.Create(hMonitor);
            _proc = new FrameProcessor(_gpu, Width, Height);
            _venc = VideoEncoder.Create(_gpu, Width, Height, s);
        }
        catch
        {
            _venc?.Dispose();
            _proc?.Dispose();
            _gpu?.Dispose();
            throw;
        }

        var video = new StreamInfo(_venc.Context, "Video", true);
        if (previous != null)
        {
            // Recovering from a failure: keep the clock and the audio (which never stopped), so only
            // the frames lost during the failure are missing.
            T0 = previous.T0;
            _mixer = previous._mixer;
            ContinuesPrevious = previous.Streams.Streams[0].Matches(video);
            if (ContinuesPrevious)
            {
                Streams = previous.Streams;
                Generation = previous.Generation;
            }
            else Streams = new StreamSet(generation, previous.Streams.Streams.Skip(1).Prepend(video).ToArray(), Width, Height, Fps, _venc.Name);
            return;
        }

        T0 = Stopwatch.GetTimestamp();

        AudioSource? system = null, mic = null;
        if (s.SystemAudioEnabled)
            system = s.SystemAudio == SystemAudioMode.GameOnly && gamePid != 0 ? new ProcessLoopbackSource(gamePid) : new WasapiSource(true, "");
        if (s.MicEnabled) mic = new WasapiSource(false, s.MicDevice);

        _mixer = new AudioMixer(system, mic, s.MicVolume / 100f, s.SeparateAudioTracks, s.AudioBitrateKbps, T0, OnAudioPacket);

        var streams = new List<StreamInfo> { video };
        for (int i = 0; i < _mixer.Tracks.Count; i++)
        {
            string title = _mixer.Tracks[i] switch
            {
                AudioMixer.Track.Mix => "Game and mic",
                AudioMixer.Track.System => s.SystemAudio == SystemAudioMode.GameOnly ? "Game" : "System",
                _ => "Mic",
            };
            streams.Add(new StreamInfo(_mixer.Encoders[i].Context, title, false));
        }
        Streams = new StreamSet(generation, streams.ToArray(), Width, Height, Fps, _venc.Name);
    }

    public void Start(CapturePipeline? previous = null)
    {
        if (previous == null) _mixer.Start();
        else
        {
            previous._mixerHandedOver = true;
            _mixer.OnPacket = OnAudioPacket;
        }
        _videoThread = new Thread(VideoLoop) { IsBackground = true, Name = "video", Priority = ThreadPriority.Highest };
        _videoThread.Start();
    }

    public void SetTarget(CaptureTarget target) => _target = target;
    public CaptureTarget Target => _target;

    /// <summary>Follow the primary display when it moves to another monitor of the same size.</summary>
    public void MoveToMonitor(IntPtr hMonitor)
    {
        Monitor = hMonitor;
        if (!_target.IsWindow) _target = CaptureTarget.Monitor(hMonitor);
    }
    public void RequestKeyframe() => Interlocked.Exchange(ref _keyRequest, 1);

    private void OnVideoPacket(IntPtr pkt)
    {
        if (_stop) return;   // a replacement may already be writing to the same timeline
        var p = Packet.From(Streams, 0, (AVPacket*)pkt, _venc.TimeBase);
        _sink(p);
    }

    private void OnAudioPacket(int track, IntPtr pkt)
    {
        var p = Packet.From(Streams, 1 + track, (AVPacket*)pkt, Streams.Streams[1 + track].TimeBase);
        _sink(p);
    }

    private void VideoLoop()
    {
        IntPtr timer = Native.CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, Native.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, Native.TIMER_ALL_ACCESS);
        uint taskIndex = 0;
        IntPtr mmcss = Native.AvSetMmThreadCharacteristicsW("Capture", ref taskIndex);
        WgcCapture? cap = null;
        CaptureTarget? capTarget = null;
        long lastAttempt = 0;
        double period = Stopwatch.Frequency / (double)Fps;
        long index = 0;
        try
        {
            WgcCapture.RequestBorderlessAccess();
            index = (long)((Stopwatch.GetTimestamp() - T0) / period);
            while (!_stop)
            {
                // Pace to the frame clock.
                long due = T0 + (long)(index * period);
                long now = Stopwatch.GetTimestamp();
                if (due > now)
                {
                    long waitHns = -(long)((due - now) * 10_000_000.0 / Stopwatch.Frequency);
                    if (timer != IntPtr.Zero && Native.SetWaitableTimer(timer, ref waitHns, 0, IntPtr.Zero, IntPtr.Zero, false))
                        Native.WaitForSingleObject(timer, 100);
                    else Thread.Sleep(1);
                    continue;
                }
                long current = (long)((now - T0) / period);
                if (current > index + 1)
                {
                    FramesDropped += current - index;
                    ReportStall(current - index, now);
                    index = current;
                }
                long tLoop = Stopwatch.GetTimestamp();
                Stage = "capture";

                // Keep the capture session pointed at the requested target, recreating it if it died.
                var want = _target;
                if (cap == null || cap.IsClosed || want != capTarget)
                {
                    if (cap != null && cap.IsClosed && capTarget == want)
                    {
                        Log.Warn($"Capture of {cap.Description} ended");
                        if (want.IsWindow) TargetLost?.Invoke(want);
                    }
                    if (cap != null && (cap.IsClosed || want != capTarget)) { cap.Dispose(); cap = null; }
                    long t = Environment.TickCount64;
                    if (cap == null && t - lastAttempt > 1000)
                    {
                        lastAttempt = t;
                        try
                        {
                            cap = want.IsWindow
                                ? WgcCapture.ForWindow(_gpu, want.Handle, _cursor, Fps)
                                : WgcCapture.ForMonitor(_gpu, want.Handle, _cursor, Fps);
                            capTarget = want;
                            Log.Info($"Capturing {cap.Description}");
                        }
                        catch (Exception ex)
                        {
                            Log.Warn($"Starting capture failed: {ex.Message}");
                            capTarget = want;
                            if (want.IsWindow) TargetLost?.Invoke(want);
                        }
                    }
                }

                if (cap != null)
                {
                    using var frame = cap.TryGetLatest();
                    if (frame != null)
                    {
                        var size = frame.ContentSize;
                        using var tex = WgcCapture.GetTexture(frame);
                        _proc.UpdateCanvas(tex, Math.Max(2, size.Width), Math.Max(2, size.Height));
                        FramesCaptured++;
                    }
                }
                long tCaptured = Stopwatch.GetTimestamp();
                Stage = "convert";

                using (var nv12 = _venc.AcquireTexture())
                    _proc.ConvertToNv12(nv12);
                long tConverted = Stopwatch.GetTimestamp();
                Stage = "encode";
                bool key = Interlocked.Exchange(ref _keyRequest, 0) == 1;
                _venc.Encode(index, key, OnVideoPacket);
                long tEncoded = Stopwatch.GetTimestamp();
                _lastCaptureMs = Ms(tCaptured - tLoop);
                _lastConvertMs = Ms(tConverted - tCaptured);
                _lastEncodeMs = Ms(tEncoded - tConverted);
                _lastLoopEnd = tEncoded;
                FramesEncoded++;
                index++;
                VideoHeartbeat = Environment.TickCount64;
                Stage = "wait";
            }
        }
        catch (Exception ex)
        {
            Fault = ex;
            Log.Error("Video pipeline failed", ex);
        }
        finally
        {
            cap?.Dispose();
            if (mmcss != IntPtr.Zero) Native.AvRevertMmThreadCharacteristics(mmcss);
            if (timer != IntPtr.Zero) Native.CloseHandle(timer);
        }
    }

    // ---- stall diagnostics: when frames are skipped, log where the time went ----
    private double _lastCaptureMs, _lastConvertMs, _lastEncodeMs;
    private long _lastLoopEnd;
    private long _lastStallLog;
    private TimeSpan _gcPauseAtLastCheck = GC.GetTotalPauseDuration();
    private int _gc2AtLastCheck = GC.CollectionCount(2);
    private int _stallsSinceLog;

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private void ReportStall(long frames, long now)
    {
        if (_lastLoopEnd == 0) return;   // still starting up: there was no previous frame to be late after
        _stallsSinceLog++;
        var gcPause = GC.GetTotalPauseDuration();
        int gc2 = GC.CollectionCount(2);
        long t = Environment.TickCount64;
        if (t - _lastStallLog < 10_000) return;   // at most one line per 10 s
        double gap = _lastLoopEnd != 0 ? Ms(now - _lastLoopEnd) : 0;
        Log.Warn($"Video skipped {frames} frame(s): {gap:F0} ms since last frame " +
                 $"(previous frame: capture {_lastCaptureMs:F1} ms, convert {_lastConvertMs:F1} ms, encode {_lastEncodeMs:F1} ms; " +
                 $"GC pause +{(gcPause - _gcPauseAtLastCheck).TotalMilliseconds:F0} ms, gen2 +{gc2 - _gc2AtLastCheck}; " +
                 $"{_stallsSinceLog} stall(s) since last report)");
        _lastStallLog = t;
        _stallsSinceLog = 0;
        _gcPauseAtLastCheck = gcPause;
        _gc2AtLastCheck = gc2;
    }

    /// <summary>Stop capture and encoding but leave the audio running for a replacement pipeline.</summary>
    public void StopVideo()
    {
        if (_videoStopped) return;
        _videoStopped = true;
        _stop = true;
        if (_videoThread != null && !_videoThread.Join(3000))
        {
            // A thread stuck inside the driver still owns these objects; leaking them is safer than freeing them under it.
            Log.Warn($"Video thread did not stop in time (stuck in {Stage}); abandoning its GPU resources");
            return;
        }
        _venc.Dispose();
        _proc.Dispose();
        _gpu.Dispose();
    }

    public void Dispose()
    {
        _stop = true;
        if (!_mixerHandedOver) _mixer.Dispose();
        StopVideo();
    }
}
