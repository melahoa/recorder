using FFmpeg.AutoGen;
using Recorder.Media;
using Recorder.Util;
using Vortice.Direct3D11;
using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

namespace Recorder.Video;

/// <summary>Hardware H.264/HEVC encoder fed with NV12 D3D11 textures. Rate control is constant
/// quality with a hard peak and a one second VBV buffer, so file size is bounded by max bitrate × duration.</summary>
public sealed unsafe class VideoEncoder : IDisposable
{
    private AVCodecContext* _ctx;
    private AVBufferRef* _deviceRef;
    private AVBufferRef* _framesRef;
    private AVFrame* _hwFrame;
    private AVFrame* _swFrame;      // system memory path (QSV, software)
    private AVFrame* _swFrame2;     // I420 for openh264
    private AVPacket* _pkt;
    private readonly bool _hwInput;
    private readonly bool _needsI420;

    public string Name { get; }
    public AVRational TimeBase => _ctx->time_base;
    public AVCodecContext* Context => _ctx;

    private VideoEncoder(string name, bool hwInput, bool needsI420)
    {
        Name = name;
        _hwInput = hwInput;
        _needsI420 = needsI420;
    }

    public static VideoEncoder Create(GpuDevice gpu, int width, int height, Settings s)
    {
        var candidates = new List<string>();
        void Add(EncoderChoice kind)
        {
            bool hevc = s.Codec == VideoCodec.Hevc;
            switch (kind)
            {
                case EncoderChoice.Nvenc: candidates.Add(hevc ? "hevc_nvenc" : "h264_nvenc"); break;
                case EncoderChoice.Amf: candidates.Add(hevc ? "hevc_amf" : "h264_amf"); break;
                case EncoderChoice.Qsv: candidates.Add(hevc ? "hevc_qsv" : "h264_qsv"); break;
                case EncoderChoice.Software: candidates.Add("libopenh264"); break;
            }
        }

        if (s.Encoder != EncoderChoice.Auto) Add(s.Encoder);
        switch (gpu.Vendor)
        {
            case GpuVendor.Nvidia: Add(EncoderChoice.Nvenc); break;
            case GpuVendor.Amd: Add(EncoderChoice.Amf); break;
            case GpuVendor.Intel: Add(EncoderChoice.Qsv); break;
        }
        if (s.Codec == VideoCodec.Hevc)
        {
            // Fall back to H.264 on the same GPU before going to software.
            var h264 = s.Clone();
            h264.Codec = VideoCodec.H264;
            if (gpu.Vendor == GpuVendor.Nvidia) candidates.Add("h264_nvenc");
            if (gpu.Vendor == GpuVendor.Amd) candidates.Add("h264_amf");
            if (gpu.Vendor == GpuVendor.Intel) candidates.Add("h264_qsv");
        }
        Add(EncoderChoice.Software);

        var errors = new List<string>();
        foreach (var name in candidates.Distinct())
        {
            VideoEncoder? enc = null;
            try
            {
                enc = new VideoEncoder(name, name.EndsWith("_nvenc") || name.EndsWith("_amf"), name == "libopenh264");
                enc.Open(gpu, width, height, s);
                Log.Info($"Encoder: {name} {width}x{height} {s.Fps} fps, {s.Quality.ToString().ToLowerInvariant()} quality, max {s.MaxBitrateMbps} Mbps, {enc._ctx->max_b_frames} B-frames");
                return enc;
            }
            catch (Exception ex)
            {
                errors.Add($"{name}: {ex.Message}");
                Log.Warn($"Encoder {name} unavailable: {ex.Message}");
                enc?.Dispose();
            }
        }
        throw new InvalidOperationException("No usable video encoder. " + string.Join("; ", errors));
    }

    /// <summary>B-frames save about a third (HEVC) or a tenth (H.264) at the same quality, but older
    /// NVIDIA cards can't encode them, so fall back to none.</summary>
    private void Open(GpuDevice gpu, int width, int height, Settings s)
    {
        if (!Name.EndsWith("_nvenc")) { Open(gpu, width, height, s, 0); return; }
        try { Open(gpu, width, height, s, 3); }
        catch (Exception ex)
        {
            Log.Info($"{Name} without B-frames ({ex.Message})");
            Dispose();
            Open(gpu, width, height, s, 0);
        }
    }

    /// <summary>NVENC constant-quality level; lower is better. Measured with VMAF on real gameplay:
    /// 28 scores ~97-98 at 1080p, where the difference from the original can't be seen in motion.</summary>
    public static int QualityLevel(VideoQuality q) => q switch { VideoQuality.High => 25, VideoQuality.Small => 31, _ => 28 };

    private void Open(GpuDevice gpu, int width, int height, Settings s, int bFrames)
    {
        var codec = ffmpeg.avcodec_find_encoder_by_name(Name);
        if (codec == null) throw new InvalidOperationException("not in this FFmpeg build");

        // Hardware device + frame pool wrapping our own D3D11 device.
        _deviceRef = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
        var devCtx = (AVHWDeviceContext*)_deviceRef->data;
        var d3d = (AVD3D11VADeviceContext*)devCtx->hwctx;
        gpu.Device.AddRef();
        d3d->device = (FFmpeg.AutoGen.ID3D11Device*)gpu.Device.NativePointer;
        FF.Check(ffmpeg.av_hwdevice_ctx_init(_deviceRef), "av_hwdevice_ctx_init");

        _framesRef = ffmpeg.av_hwframe_ctx_alloc(_deviceRef);
        var frames = (AVHWFramesContext*)_framesRef->data;
        frames->format = AVPixelFormat.AV_PIX_FMT_D3D11;
        frames->sw_format = AVPixelFormat.AV_PIX_FMT_NV12;
        frames->width = width;
        frames->height = height;
        frames->initial_pool_size = 0;
        var fhw = (AVD3D11VAFramesContext*)frames->hwctx;
        fhw->BindFlags = (uint)(BindFlags.RenderTarget | BindFlags.ShaderResource);
        FF.Check(ffmpeg.av_hwframe_ctx_init(_framesRef), "av_hwframe_ctx_init");

        _ctx = ffmpeg.avcodec_alloc_context3(codec);
        _ctx->width = width;
        _ctx->height = height;
        _ctx->time_base = new AVRational { num = 1, den = s.Fps };
        _ctx->framerate = new AVRational { num = s.Fps, den = 1 };
        _ctx->gop_size = s.Fps;                 // keyframe every second: clips start within 1 s of the target
        _ctx->max_b_frames = bFrames;
        // NVENC works from the quality level below. The others get an average to aim for.
        _ctx->bit_rate = Name.EndsWith("_nvenc") ? 0
            : s.MaxBitrateMbps * (s.Quality switch { VideoQuality.High => 900_000L, VideoQuality.Small => 450_000L, _ => 650_000L });
        _ctx->rc_max_rate = s.MaxBitrateMbps * 1_000_000L;
        _ctx->rc_buffer_size = (int)Math.Min(int.MaxValue, s.MaxBitrateMbps * 1_000_000L);
        _ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        _ctx->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        _ctx->colorspace = AVColorSpace.AVCOL_SPC_BT709;
        _ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
        _ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
        _ctx->sample_aspect_ratio = new AVRational { num = 1, den = 1 };

        if (_hwInput)
        {
            _ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_D3D11;
            _ctx->hw_frames_ctx = ffmpeg.av_buffer_ref(_framesRef);
        }
        else
        {
            _ctx->pix_fmt = _needsI420 ? AVPixelFormat.AV_PIX_FMT_YUV420P : AVPixelFormat.AV_PIX_FMT_NV12;
        }

        void Opt(string key, string value)
        {
            int r = ffmpeg.av_opt_set(_ctx->priv_data, key, value, 0);
            if (r < 0) Log.Warn($"{Name}: option {key}={value} rejected ({FF.Err(r)})");
        }

        bool hevc = Name.StartsWith("hevc");
        if (Name.EndsWith("_nvenc"))
        {
            Opt("preset", "p4");
            Opt("tune", "hq");
            // Constant quality under a hard cap. A plain average target overspends: after hours of
            // menus and desktop it has "saved up" bits and runs at the cap whenever something moves.
            Opt("rc", "vbr");
            Opt("cq", QualityLevel(s.Quality).ToString());
            if (bFrames > 0) Opt("b_ref_mode", "middle");
            Opt("multipass", "disabled");
            Opt("rc-lookahead", "0");
            Opt("spatial-aq", "1");
            Opt("no-scenecut", "1");
            Opt("forced-idr", "1");
            // Frames that may be in flight before a slow GPU makes us wait. The default (4) only
            // rides out 50 ms; a game saturating the GPU regularly takes 100-300 ms.
            Opt("surfaces", Math.Clamp(s.Fps * 2 / 5, 16, 32).ToString());
            Opt("profile", hevc ? "main" : "high");
        }
        else if (Name.EndsWith("_amf"))
        {
            Opt("usage", "transcoding");
            Opt("quality", "balanced");
            Opt("rc", "vbr_peak");
            Opt("enforce_hrd", "1");
            Opt("profile", hevc ? "main" : "high");
        }
        else if (Name.EndsWith("_qsv"))
        {
            Opt("preset", "medium");
            Opt("look_ahead", "0");
            Opt("forced_idr", "1");
            Opt("profile", hevc ? "main" : "high");
        }
        else if (Name == "libopenh264")
        {
            Opt("rc_mode", "bitrate");
            Opt("allow_skip_frames", "0");
            Opt("profile", "high");
        }

        FF.Check(ffmpeg.avcodec_open2(_ctx, codec, null), $"avcodec_open2({Name})");

        _hwFrame = ffmpeg.av_frame_alloc();
        _pkt = ffmpeg.av_packet_alloc();
        if (!_hwInput)
        {
            _swFrame = ffmpeg.av_frame_alloc();
            _swFrame->format = (int)AVPixelFormat.AV_PIX_FMT_NV12;
            _swFrame->width = width;
            _swFrame->height = height;
            FF.Check(ffmpeg.av_frame_get_buffer(_swFrame, 0), "av_frame_get_buffer");
            if (_needsI420)
            {
                _swFrame2 = ffmpeg.av_frame_alloc();
                _swFrame2->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
                _swFrame2->width = width;
                _swFrame2->height = height;
                FF.Check(ffmpeg.av_frame_get_buffer(_swFrame2, 0), "av_frame_get_buffer");
            }
        }
    }

    /// <summary>Get a pooled NV12 texture to render the next frame into.</summary>
    public ID3D11Texture2D AcquireTexture()
    {
        ffmpeg.av_frame_unref(_hwFrame);
        FF.Check(ffmpeg.av_hwframe_get_buffer(_framesRef, _hwFrame, 0), "av_hwframe_get_buffer");
        var tex = new ID3D11Texture2D((IntPtr)_hwFrame->data[0]);
        tex.AddRef(); // the wrapper releases on dispose; the frame keeps its own reference
        return tex;
    }

    /// <summary>Encode the texture last returned by <see cref="AcquireTexture"/>.</summary>
    public void Encode(long pts, bool forceKey, Action<IntPtr> onPacket)
    {
        AVFrame* send;
        if (_hwInput)
        {
            send = _hwFrame;
        }
        else
        {
            FF.Check(ffmpeg.av_frame_make_writable(_swFrame), "av_frame_make_writable");
            FF.Check(ffmpeg.av_hwframe_transfer_data(_swFrame, _hwFrame, 0), "av_hwframe_transfer_data");
            send = _swFrame;
            if (_needsI420)
            {
                FF.Check(ffmpeg.av_frame_make_writable(_swFrame2), "av_frame_make_writable");
                Nv12ToI420(_swFrame, _swFrame2);
                send = _swFrame2;
            }
        }

        send->pts = pts;
        send->pict_type = forceKey ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
        int r = ffmpeg.avcodec_send_frame(_ctx, send);
        ffmpeg.av_frame_unref(_hwFrame);
        if (r < 0 && r != FF.EAGAIN) FF.Check(r, "avcodec_send_frame");
        Drain(onPacket);
    }

    public void Flush(Action<IntPtr> onPacket)
    {
        if (_ctx == null) return;
        ffmpeg.avcodec_send_frame(_ctx, null);
        Drain(onPacket);
    }

    private void Drain(Action<IntPtr> onPacket)
    {
        while (true)
        {
            int r = ffmpeg.avcodec_receive_packet(_ctx, _pkt);
            if (r == FF.EAGAIN || r == FF.EOF) return;
            FF.Check(r, "avcodec_receive_packet");
            try { onPacket((IntPtr)_pkt); }
            finally { ffmpeg.av_packet_unref(_pkt); }
        }
    }

    private static void Nv12ToI420(AVFrame* src, AVFrame* dst)
    {
        int w = src->width, h = src->height;
        for (int y = 0; y < h; y++)
            Buffer.MemoryCopy(src->data[0] + y * src->linesize[0], dst->data[0] + y * dst->linesize[0], w, w);
        for (int y = 0; y < h / 2; y++)
        {
            byte* s = src->data[1] + y * src->linesize[1];
            byte* u = dst->data[1] + y * dst->linesize[1];
            byte* v = dst->data[2] + y * dst->linesize[2];
            for (int x = 0; x < w / 2; x++) { u[x] = s[2 * x]; v[x] = s[2 * x + 1]; }
        }
    }

    public void Dispose()
    {
        if (_pkt != null) { var p = _pkt; ffmpeg.av_packet_free(&p); _pkt = null; }
        if (_hwFrame != null) { var f = _hwFrame; ffmpeg.av_frame_free(&f); _hwFrame = null; }
        if (_swFrame != null) { var f = _swFrame; ffmpeg.av_frame_free(&f); _swFrame = null; }
        if (_swFrame2 != null) { var f = _swFrame2; ffmpeg.av_frame_free(&f); _swFrame2 = null; }
        if (_ctx != null) { var c = _ctx; ffmpeg.avcodec_free_context(&c); _ctx = null; }
        if (_framesRef != null) { var b = _framesRef; ffmpeg.av_buffer_unref(&b); _framesRef = null; }
        if (_deviceRef != null) { var b = _deviceRef; ffmpeg.av_buffer_unref(&b); _deviceRef = null; }
    }
}
