using System.Diagnostics;
using FFmpeg.AutoGen;
using Recorder.Media;
using Recorder.Util;

namespace Recorder.Audio;

public sealed unsafe class AacEncoder : IDisposable
{
    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _pkt;

    public AVCodecContext* Context => _ctx;
    public AVRational TimeBase => _ctx->time_base;

    public AacEncoder(int bitrateKbps)
    {
        var codec = ffmpeg.avcodec_find_encoder_by_name("aac");
        if (codec == null) throw new InvalidOperationException("AAC encoder missing");
        _ctx = ffmpeg.avcodec_alloc_context3(codec);
        _ctx->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _ctx->sample_rate = 48000;
        ffmpeg.av_channel_layout_default(&_ctx->ch_layout, 2);
        _ctx->bit_rate = bitrateKbps * 1000L;
        _ctx->time_base = new AVRational { num = 1, den = 48000 };
        _ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        FF.Check(ffmpeg.avcodec_open2(_ctx, codec, null), "avcodec_open2(aac)");

        _frame = ffmpeg.av_frame_alloc();
        _frame->nb_samples = _ctx->frame_size > 0 ? _ctx->frame_size : AudioMixer.BlockFrames;
        _frame->format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _frame->sample_rate = 48000;
        FF.Check(ffmpeg.av_channel_layout_copy(&_frame->ch_layout, &_ctx->ch_layout), "av_channel_layout_copy");
        FF.Check(ffmpeg.av_frame_get_buffer(_frame, 0), "av_frame_get_buffer");
        _pkt = ffmpeg.av_packet_alloc();
    }

    public void Encode(ReadOnlySpan<float> interleaved, long pts, Action<IntPtr> onPacket)
    {
        FF.Check(ffmpeg.av_frame_make_writable(_frame), "av_frame_make_writable");
        int n = _frame->nb_samples;
        float* l = (float*)_frame->data[0];
        float* r = (float*)_frame->data[1];
        for (int i = 0; i < n; i++) { l[i] = interleaved[2 * i]; r[i] = interleaved[2 * i + 1]; }
        _frame->pts = pts;
        FF.Check(ffmpeg.avcodec_send_frame(_ctx, _frame), "avcodec_send_frame(aac)");
        while (true)
        {
            int ret = ffmpeg.avcodec_receive_packet(_ctx, _pkt);
            if (ret == FF.EAGAIN || ret == FF.EOF) break;
            FF.Check(ret, "avcodec_receive_packet(aac)");
            try { onPacket((IntPtr)_pkt); }
            finally { ffmpeg.av_packet_unref(_pkt); }
        }
    }

    public void Dispose()
    {
        if (_pkt != null) { var p = _pkt; ffmpeg.av_packet_free(&p); _pkt = null; }
        if (_frame != null) { var f = _frame; ffmpeg.av_frame_free(&f); _frame = null; }
        if (_ctx != null) { var c = _ctx; ffmpeg.avcodec_free_context(&c); _ctx = null; }
    }
}

/// <summary>Pulls fixed 1024-sample blocks from each source on the session clock and encodes the
/// tracks. A source with no data (silence, device unplugged, restarting) contributes zeros, so the
/// audio timeline is always continuous and in sync with video.</summary>
public sealed class AudioMixer : IDisposable
{
    public const int BlockFrames = 1024;
    private const int TargetFill = 1536;           // ~32 ms of buffered input per source
    private const double MixLatencySec = 0.060;

    public enum Track { Mix, System, Mic }

    private AudioSource? _system;
    private readonly AudioSource? _mic;
    private readonly float _micGain;
    private readonly Track[] _tracks;
    private readonly AacEncoder[] _encoders;
    private readonly long _t0;
    private Thread? _thread;
    private volatile bool _stop;
    private readonly object _sourceGate = new();
    private bool _sysPrimed, _micPrimed;

    public IReadOnlyList<Track> Tracks => _tracks;
    public IReadOnlyList<AacEncoder> Encoders => _encoders;
    public long HeartbeatTicks;

    /// <summary>Receives encoded packets. Replaced when a rebuilt pipeline takes over the mixer.</summary>
    public volatile Action<int, IntPtr> OnPacket;

    public AudioMixer(AudioSource? system, AudioSource? mic, float micGain, bool separateTracks, int bitrateKbps, long t0, Action<int, IntPtr> onPacket)
    {
        _system = system;
        _mic = mic;
        _micGain = micGain;
        _t0 = t0;
        OnPacket = onPacket;

        var tracks = new List<Track>();
        if (system != null && mic != null)
        {
            tracks.Add(Track.Mix);
            if (separateTracks) { tracks.Add(Track.System); tracks.Add(Track.Mic); }
        }
        else if (system != null) tracks.Add(Track.System);
        else if (mic != null) tracks.Add(Track.Mic);
        _tracks = tracks.ToArray();
        _encoders = _tracks.Select(_ => new AacEncoder(bitrateKbps)).ToArray();
    }

    public void Start()
    {
        _system?.Start();
        _mic?.Start();
        if (_tracks.Length == 0) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "audio-mixer", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Swap the system/game source without interrupting the audio track.</summary>
    public void ReplaceSystemSource(AudioSource newSource)
    {
        AudioSource? old;
        newSource.Start();
        lock (_sourceGate)
        {
            old = _system;
            _system = newSource;
            _sysPrimed = false;
        }
        old?.Dispose();
    }

    public AudioSource? SystemSource { get { lock (_sourceGate) return _system; } }

    private void Run()
    {
        var sys = new float[BlockFrames * 2];
        var mic = new float[BlockFrames * 2];
        var mix = new float[BlockFrames * 2];
        double freq = Stopwatch.Frequency;
        long block = 0;
        while (!_stop)
        {
            long now = Stopwatch.GetTimestamp();
            double elapsed = (now - _t0) / freq;
            double due = (block + 1) * (double)BlockFrames / 48000 + MixLatencySec;
            if (elapsed < due)
            {
                int ms = (int)Math.Clamp((due - elapsed) * 1000, 1, 10);
                Thread.Sleep(ms);
                continue;
            }
            // Recover from long stalls (sleep/resume) without encoding a burst of silence.
            double behind = elapsed - due;
            if (behind > 2.0)
            {
                long skipTo = (long)((elapsed - MixLatencySec) * 48000 / BlockFrames) - 1;
                Log.Warn($"Audio mixer stalled {behind:F1}s, skipping ahead");
                block = Math.Max(block, skipTo);
                _system?.Fifo.Clear();
                _mic?.Fifo.Clear();
                continue;
            }

            AudioSource? system;
            lock (_sourceGate) system = _system;
            bool hasSys = system != null && Pull(system.Fifo, sys, ref _sysPrimed);
            bool hasMic = _mic != null && Pull(_mic.Fifo, mic, ref _micPrimed);
            if (!hasSys) Array.Clear(sys);
            if (!hasMic) Array.Clear(mic);
            if (_micGain != 1f) for (int i = 0; i < mic.Length; i++) mic[i] *= _micGain;

            long pts = block * BlockFrames;
            for (int t = 0; t < _tracks.Length; t++)
            {
                float[] src;
                switch (_tracks[t])
                {
                    case Track.Mix:
                        for (int i = 0; i < mix.Length; i++) mix[i] = Math.Clamp(sys[i] + mic[i], -1f, 1f);
                        src = mix;
                        break;
                    case Track.System: src = sys; break;
                    default: src = mic; break;
                }
                int trackIndex = t;
                try { _encoders[t].Encode(src, pts, p => OnPacket(trackIndex, p)); }
                catch (Exception ex) { Log.Error($"AAC encode failed on track {t}", ex); }
            }
            block++;
            HeartbeatTicks = Environment.TickCount64;
        }
    }

    /// <summary>Read one block, nudging by a single sample when the device clock drifts from ours.</summary>
    private static bool Pull(AudioFifo fifo, float[] dst, ref bool primed)
    {
        int avail = fifo.Count;
        if (!primed)
        {
            if (avail < TargetFill) return false;
            primed = true;
        }
        if (avail == 0) { primed = false; return false; }
        if (avail > TargetFill + 4800) fifo.Discard(avail - TargetFill);   // >100 ms backlog: hard resync

        avail = fifo.Count;
        Span<float> tmp = stackalloc float[(BlockFrames + 1) * 2];
        if (avail > TargetFill + 512)
        {
            // Too much buffered: consume one extra frame.
            int n = fifo.Read(tmp, BlockFrames + 1);
            int mid = n / 2;
            tmp.Slice(0, mid * 2).CopyTo(dst);
            tmp.Slice((mid + 1) * 2, (n - mid - 1) * 2).CopyTo(dst.AsSpan(mid * 2));
            if (n - 1 < BlockFrames) dst.AsSpan((n - 1) * 2).Clear();
        }
        else if (avail < TargetFill - 512 && avail >= BlockFrames)
        {
            // Running dry: consume one frame less and repeat a sample.
            int n = fifo.Read(tmp, BlockFrames - 1);
            int mid = n / 2;
            tmp.Slice(0, (mid + 1) * 2).CopyTo(dst);
            tmp.Slice(mid * 2, (n - mid) * 2).CopyTo(dst.AsSpan((mid + 1) * 2));
        }
        else
        {
            int n = fifo.Read(dst, BlockFrames);
            if (n < BlockFrames) { dst.AsSpan(n * 2).Clear(); primed = false; }
        }
        return true;
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(2000);
        lock (_sourceGate) { _system?.Dispose(); _system = null; }
        _mic?.Dispose();
        foreach (var e in _encoders) e.Dispose();
    }
}
