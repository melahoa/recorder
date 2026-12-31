using FFmpeg.AutoGen;
using Recorder.Util;

namespace Recorder.Media;

/// <summary>Crop rectangle in displayed-video pixels. Values are snapped to even numbers (4:2:0).</summary>
public sealed record CropRect(int X, int Y, int W, int H)
{
    public CropRect Even(int maxW, int maxH)
    {
        int x = Math.Clamp(X & ~1, 0, maxW - 2), y = Math.Clamp(Y & ~1, 0, maxH - 2);
        int w = Math.Clamp(W & ~1, 2, maxW - x), h = Math.Clamp(H & ~1, 2, maxH - y);
        return new CropRect(x, y, w & ~1, h & ~1);
    }
    public bool IsFull(int w, int h) => X == 0 && Y == 0 && W == w && H == h;
}

public sealed record ExportOptions(string Input, string Output, double Start, double End, CropRect? Crop, bool Reencode);

public sealed record MediaInfo(double Duration, int Width, int Height, double Fps, string VideoCodec, int AudioTracks, long Bytes);

/// <summary>Trims and crops clips. The lossless path copies packets untouched: the cut starts at the
/// keyframe before the in point and an MP4 edit list hides the frames before it, so playback starts
/// on the exact frame; cropping rewrites only the crop window in the H.264/HEVC header. The
/// re-encode path decodes the range and encodes it again with the GPU encoder.</summary>
public static unsafe class ClipExporter
{
    public static MediaInfo Probe(string path)
    {
        AVFormatContext* ic = null;
        try
        {
            FF.Check(ffmpeg.avformat_open_input(&ic, path, null, null), "open");
            FF.Check(ffmpeg.avformat_find_stream_info(ic, null), "find_stream_info");
            int v = ffmpeg.av_find_best_stream(ic, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (v < 0) throw new InvalidOperationException("No video stream");
            var st = ic->streams[v];
            int audio = 0;
            for (int i = 0; i < ic->nb_streams; i++)
                if (ic->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO) audio++;
            double fps = st->avg_frame_rate.den > 0 ? ffmpeg.av_q2d(st->avg_frame_rate) : 60;
            double dur = ic->duration > 0 ? ic->duration / (double)ffmpeg.AV_TIME_BASE : 0;
            return new MediaInfo(dur, st->codecpar->width, st->codecpar->height, fps,
                ffmpeg.avcodec_get_name(st->codecpar->codec_id), audio, new FileInfo(path).Length);
        }
        finally { if (ic != null) ffmpeg.avformat_close_input(&ic); }
    }

    public static void Export(ExportOptions o, Action<double>? progress, CancellationToken ct)
    {
        if (o.End <= o.Start) throw new ArgumentException("The end must be after the start");
        string tmp = o.Output + ".part";
        try
        {
            if (o.Reencode) ExportReencode(o, tmp, progress, ct);
            else ExportLossless(o, tmp, progress, ct);
            if (File.Exists(o.Output)) File.Delete(o.Output);
            File.Move(tmp, o.Output);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    // ------------------------------------------------------------------------------------------ lossless

    private static void ExportLossless(ExportOptions o, string output, Action<double>? progress, CancellationToken ct)
    {
        AVFormatContext* ic = null;
        AVFormatContext* oc = null;
        AVBSFContext* bsf = null;
        AVPacket* pkt = ffmpeg.av_packet_alloc();
        try
        {
            FF.Check(ffmpeg.avformat_open_input(&ic, o.Input, null, null), "open input");
            FF.Check(ffmpeg.avformat_find_stream_info(ic, null), "find_stream_info");
            int v = ffmpeg.av_find_best_stream(ic, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (v < 0) throw new InvalidOperationException("No video stream");
            var vst = ic->streams[v];
            var vpar = vst->codecpar;

            // Crop: compute absolute crop offsets on the coded picture and prepare the header rewrite.
            int outW = vpar->width, outH = vpar->height;
            if (o.Crop != null && !o.Crop.IsFull(vpar->width, vpar->height))
            {
                var c = o.Crop.Even(vpar->width, vpar->height);
                var coding = ProbeCoding(ic, v);
                int left = coding.left + c.X, top = coding.top + c.Y;
                int right = coding.codedW - (coding.left + c.X + c.W);
                int bottom = coding.codedH - (coding.top + c.Y + c.H);
                string filter = vpar->codec_id switch
                {
                    AVCodecID.AV_CODEC_ID_H264 => "h264_metadata",
                    AVCodecID.AV_CODEC_ID_HEVC => "hevc_metadata",
                    _ => throw new NotSupportedException("Lossless crop needs H.264 or HEVC; use re-encode"),
                };
                var f = ffmpeg.av_bsf_get_by_name(filter);
                if (f == null) throw new InvalidOperationException($"{filter} is not in this FFmpeg build");
                FF.Check(ffmpeg.av_bsf_alloc(f, &bsf), "av_bsf_alloc");
                FF.Check(ffmpeg.avcodec_parameters_copy(bsf->par_in, vpar), "bsf par");
                bsf->time_base_in = vst->time_base;
                FF.Check(ffmpeg.av_opt_set_int(bsf->priv_data, "crop_left", left, 0), "crop_left");
                FF.Check(ffmpeg.av_opt_set_int(bsf->priv_data, "crop_right", right, 0), "crop_right");
                FF.Check(ffmpeg.av_opt_set_int(bsf->priv_data, "crop_top", top, 0), "crop_top");
                FF.Check(ffmpeg.av_opt_set_int(bsf->priv_data, "crop_bottom", bottom, 0), "crop_bottom");
                FF.Check(ffmpeg.av_bsf_init(bsf), "av_bsf_init");
                outW = c.W;
                outH = c.H;
                Log.Info($"Lossless crop {c.W}x{c.H}+{c.X}+{c.Y} (coded {coding.codedW}x{coding.codedH}, header crop l{left} t{top} r{right} b{bottom})");
            }

            FF.Check(ffmpeg.avformat_alloc_output_context2(&oc, null, "mp4", output), "alloc output");
            var map = new int[ic->nb_streams];
            Array.Fill(map, -1);
            int next = 0;
            for (int i = 0; i < ic->nb_streams; i++)
            {
                var ist = ic->streams[i];
                var type = ist->codecpar->codec_type;
                if (type != AVMediaType.AVMEDIA_TYPE_VIDEO && type != AVMediaType.AVMEDIA_TYPE_AUDIO) continue;
                if (type == AVMediaType.AVMEDIA_TYPE_VIDEO && i != v) continue;
                var ost = ffmpeg.avformat_new_stream(oc, null);
                FF.Check(ffmpeg.avcodec_parameters_copy(ost->codecpar, i == v && bsf != null ? bsf->par_out : ist->codecpar), "par copy");
                if (i == v) { ost->codecpar->width = outW; ost->codecpar->height = outH; ost->avg_frame_rate = ist->avg_frame_rate; }
                ost->codecpar->codec_tag = FF.Mp4Tag(ost->codecpar->codec_id);
                ost->time_base = ist->time_base;
                ost->disposition = ist->disposition;
                ffmpeg.av_dict_copy(&ost->metadata, ist->metadata, 0);
                map[i] = next++;
            }
            FF.Check(ffmpeg.avio_open(&oc->pb, output, ffmpeg.AVIO_FLAG_WRITE), "open output");
            AVDictionary* opts = null;
            ffmpeg.av_dict_set(&opts, "movflags", "+faststart", 0);
            int hr = ffmpeg.avformat_write_header(oc, &opts);
            ffmpeg.av_dict_free(&opts);
            FF.Check(hr, "write header");

            var startTs = new long[ic->nb_streams];
            var endTs = new long[ic->nb_streams];
            for (int i = 0; i < ic->nb_streams; i++)
            {
                startTs[i] = SecondsToTs(o.Start, ic->streams[i]) ;
                endTs[i] = SecondsToTs(o.End, ic->streams[i]);
            }

            // Land on the keyframe at or before the in point.
            ffmpeg.av_seek_frame(ic, v, startTs[v], ffmpeg.AVSEEK_FLAG_BACKWARD);

            bool videoStarted = false, videoDone = false;
            long videoEnd = 0;     // end of the last frame to show, on the input's clock
            var audioDone = new bool[ic->nb_streams];
            var lastDts = new long[ic->nb_streams];
            Array.Fill(lastDts, long.MinValue);

            while (!ct.IsCancellationRequested)
            {
                int r = ffmpeg.av_read_frame(ic, pkt);
                if (r < 0) break;
                int s = pkt->stream_index;
                try
                {
                    if (map[s] < 0) continue;
                    long pts = pkt->pts != ffmpeg.AV_NOPTS_VALUE ? pkt->pts : pkt->dts;
                    var ist = ic->streams[s];
                    if (s == v)
                    {
                        if (videoDone) continue;
                        if (!videoStarted)
                        {
                            if ((pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) == 0) continue;
                            videoStarted = true;
                        }
                        // In decode order: with B-frames, a frame past the end can still be needed by
                        // earlier ones, so only stop once nothing before the end can follow.
                        if ((pkt->dts != ffmpeg.AV_NOPTS_VALUE ? pkt->dts : pts) >= endTs[s]) { videoDone = true; continue; }
                        if (pts < endTs[s]) videoEnd = Math.Max(videoEnd, pts + pkt->duration);
                        progress?.Invoke(Math.Clamp((ffmpeg.av_q2d(ist->time_base) * pts - o.Start) / (o.End - o.Start), 0, 1));
                    }
                    else
                    {
                        if (audioDone[s] || pts < startTs[s]) continue;
                        if (pts >= endTs[s]) { audioDone[s] = true; continue; }
                    }

                    // Frames before the in point get negative timestamps; the MP4 muxer turns that into an edit list.
                    pkt->pts = pkt->pts == ffmpeg.AV_NOPTS_VALUE ? pkt->pts : pkt->pts - startTs[s];
                    pkt->dts = pkt->dts == ffmpeg.AV_NOPTS_VALUE ? pkt->dts : pkt->dts - startTs[s];
                    if (pkt->dts != ffmpeg.AV_NOPTS_VALUE)
                    {
                        if (pkt->dts <= lastDts[s]) continue;
                        lastDts[s] = pkt->dts;
                    }

                    if (s == v && bsf != null)
                    {
                        FF.Check(ffmpeg.av_bsf_send_packet(bsf, pkt), "bsf send");
                        while (ffmpeg.av_bsf_receive_packet(bsf, pkt) >= 0)
                            WriteMapped(oc, pkt, ist->time_base, map[s]);
                    }
                    else WriteMapped(oc, pkt, ist->time_base, map[s]);

                    if (videoDone && AllAudioDone(ic, audioDone, v)) break;
                }
                finally { ffmpeg.av_packet_unref(pkt); }
            }
            ct.ThrowIfCancellationRequested();
            if (!videoStarted) throw new InvalidOperationException("No video in the selected range");
            FF.Check(ffmpeg.av_write_trailer(oc), "write trailer");
            double shown = (videoEnd - startTs[v]) * ffmpeg.av_q2d(vst->time_base);
            CloseOutput(oc);
            oc = null;
            Output.Mp4EditList.SetVideoDuration(output, shown);
            progress?.Invoke(1);
        }
        finally
        {
            ffmpeg.av_packet_free(&pkt);
            if (bsf != null) ffmpeg.av_bsf_free(&bsf);
            CloseOutput(oc);
            if (ic != null) ffmpeg.avformat_close_input(&ic);
        }
    }

    private static bool AllAudioDone(AVFormatContext* ic, bool[] done, int v)
    {
        for (int i = 0; i < ic->nb_streams; i++)
            if (i != v && ic->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && !done[i]) return false;
        return true;
    }

    private static long SecondsToTs(double seconds, AVStream* st)
    {
        long ts = (long)Math.Round(seconds / ffmpeg.av_q2d(st->time_base));
        if (st->start_time != ffmpeg.AV_NOPTS_VALUE) ts += st->start_time;
        return ts;
    }

    private static void WriteMapped(AVFormatContext* oc, AVPacket* pkt, AVRational inTb, int outIndex)
    {
        pkt->stream_index = outIndex;
        ffmpeg.av_packet_rescale_ts(pkt, inTb, oc->streams[outIndex]->time_base);
        pkt->pos = -1;
        int r = ffmpeg.av_interleaved_write_frame(oc, pkt);
        if (r < 0) Log.Warn($"Export: packet dropped ({FF.Err(r)})");
    }

    private static void CloseOutput(AVFormatContext* oc)
    {
        if (oc == null) return;
        if (oc->pb != null) ffmpeg.avio_closep(&oc->pb);
        ffmpeg.avformat_free_context(oc);
    }

    /// <summary>Decode the first frame without applying cropping to learn the coded picture size
    /// and any crop the encoder already put in the header (1080p is coded as 1088 lines).</summary>
    private static (int codedW, int codedH, int left, int top) ProbeCoding(AVFormatContext* ic, int v)
    {
        var par = ic->streams[v]->codecpar;
        var dec = ffmpeg.avcodec_find_decoder(par->codec_id);
        AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(dec);
        AVPacket* pkt = ffmpeg.av_packet_alloc();
        AVFrame* frame = ffmpeg.av_frame_alloc();
        try
        {
            FF.Check(ffmpeg.avcodec_parameters_to_context(ctx, par), "params to context");
            ctx->apply_cropping = 0;
            ctx->thread_count = 1;
            FF.Check(ffmpeg.avcodec_open2(ctx, dec, null), "open decoder");
            ffmpeg.av_seek_frame(ic, v, 0, ffmpeg.AVSEEK_FLAG_BACKWARD);
            for (int n = 0; n < 500; n++)
            {
                int r = ffmpeg.av_read_frame(ic, pkt);
                if (r < 0) break;
                if (pkt->stream_index == v) ffmpeg.avcodec_send_packet(ctx, pkt);
                ffmpeg.av_packet_unref(pkt);
                if (ffmpeg.avcodec_receive_frame(ctx, frame) >= 0)
                {
                    int codedW = frame->width, codedH = frame->height;
                    return (codedW, codedH, (int)frame->crop_left, (int)frame->crop_top);
                }
            }
            ffmpeg.avcodec_send_packet(ctx, null);
            if (ffmpeg.avcodec_receive_frame(ctx, frame) >= 0)
                return (frame->width, frame->height, (int)frame->crop_left, (int)frame->crop_top);
            throw new InvalidOperationException("Couldn't decode the video to read its coded size");
        }
        finally
        {
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&pkt);
            ffmpeg.avcodec_free_context(&ctx);
        }
    }

    // ------------------------------------------------------------------------------------------ re-encode

    private static void ExportReencode(ExportOptions o, string output, Action<double>? progress, CancellationToken ct)
    {
        AVFormatContext* ic = null;
        AVFormatContext* oc = null;
        AVCodecContext* dec = null;
        AVCodecContext* enc = null;
        SwsContext* sws = null;
        AVPacket* pkt = ffmpeg.av_packet_alloc();
        AVPacket* outPkt = ffmpeg.av_packet_alloc();
        AVFrame* frame = ffmpeg.av_frame_alloc();
        AVFrame* encFrame = ffmpeg.av_frame_alloc();
        try
        {
            FF.Check(ffmpeg.avformat_open_input(&ic, o.Input, null, null), "open input");
            FF.Check(ffmpeg.avformat_find_stream_info(ic, null), "find_stream_info");
            int v = ffmpeg.av_find_best_stream(ic, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (v < 0) throw new InvalidOperationException("No video stream");
            var vst = ic->streams[v];
            var vpar = vst->codecpar;

            var decoder = ffmpeg.avcodec_find_decoder(vpar->codec_id);
            dec = ffmpeg.avcodec_alloc_context3(decoder);
            FF.Check(ffmpeg.avcodec_parameters_to_context(dec, vpar), "params to context");
            dec->thread_count = 0;
            FF.Check(ffmpeg.avcodec_open2(dec, decoder, null), "open decoder");

            var crop = (o.Crop ?? new CropRect(0, 0, vpar->width, vpar->height)).Even(vpar->width, vpar->height);
            AVRational fr = vst->avg_frame_rate.num > 0 ? vst->avg_frame_rate : new AVRational { num = 60, den = 1 };
            AVRational encTb = ffmpeg.av_inv_q(fr);

            // Size the bitrate to the cropped area so a smaller crop gives a smaller file.
            double area = (double)crop.W * crop.H / (vpar->width * vpar->height);
            long srcRate = vpar->bit_rate > 0 ? vpar->bit_rate : (long)(new FileInfo(o.Input).Length * 8 / Math.Max(1, ic->duration / (double)ffmpeg.AV_TIME_BASE));
            long target = Math.Clamp((long)(srcRate * area * 1.15), 6_000_000, 100_000_000);
            bool hevc = vpar->codec_id == AVCodecID.AV_CODEC_ID_HEVC;
            enc = OpenSoftwareInputEncoder(hevc, crop.W, crop.H, encTb, fr, target, out var encFmt, out string encName);
            Log.Info($"Re-encoding {crop.W}x{crop.H} with {encName}, up to {target * 5 / 4 / 1_000_000} Mbps");

            AVFormatContext* ocNew = null;
            FF.Check(ffmpeg.avformat_alloc_output_context2(&ocNew, null, "mp4", output), "alloc output");
            oc = ocNew;
            var map = new int[ic->nb_streams];
            Array.Fill(map, -1);
            int next = 0;
            for (int i = 0; i < ic->nb_streams; i++)
            {
                var ist = ic->streams[i];
                var type = ist->codecpar->codec_type;
                if (type == AVMediaType.AVMEDIA_TYPE_VIDEO && i != v) continue;
                if (type != AVMediaType.AVMEDIA_TYPE_VIDEO && type != AVMediaType.AVMEDIA_TYPE_AUDIO) continue;
                var ost = ffmpeg.avformat_new_stream(oc, null);
                if (i == v)
                {
                    FF.Check(ffmpeg.avcodec_parameters_from_context(ost->codecpar, enc), "par from enc");
                    ost->time_base = encTb;
                    ost->avg_frame_rate = fr;
                }
                else
                {
                    FF.Check(ffmpeg.avcodec_parameters_copy(ost->codecpar, ist->codecpar), "par copy");
                    ost->time_base = ist->time_base;
                }
                ost->codecpar->codec_tag = FF.Mp4Tag(ost->codecpar->codec_id);
                ost->disposition = ist->disposition;
                ffmpeg.av_dict_copy(&ost->metadata, ist->metadata, 0);
                map[i] = next++;
            }
            FF.Check(ffmpeg.avio_open(&oc->pb, output, ffmpeg.AVIO_FLAG_WRITE), "open output");
            AVDictionary* opts = null;
            ffmpeg.av_dict_set(&opts, "movflags", "+faststart", 0);
            int hr = ffmpeg.avformat_write_header(oc, &opts);
            ffmpeg.av_dict_free(&opts);
            FF.Check(hr, "write header");

            var startTs = new long[ic->nb_streams];
            var endTs = new long[ic->nb_streams];
            for (int i = 0; i < ic->nb_streams; i++)
            {
                startTs[i] = SecondsToTs(o.Start, ic->streams[i]);
                endTs[i] = SecondsToTs(o.End, ic->streams[i]);
            }
            ffmpeg.av_seek_frame(ic, v, startTs[v], ffmpeg.AVSEEK_FLAG_BACKWARD);

            encFrame->format = (int)encFmt;
            encFrame->width = crop.W;
            encFrame->height = crop.H;
            FF.Check(ffmpeg.av_frame_get_buffer(encFrame, 0), "frame buffer");

            long framesOut = 0;
            bool videoDone = false;
            var audioDone = new bool[ic->nb_streams];
            var lastDts = new long[ic->nb_streams];
            Array.Fill(lastDts, long.MinValue);

            void DrainEncoder()
            {
                while (ffmpeg.avcodec_receive_packet(enc, outPkt) >= 0)
                {
                    WriteMapped(oc, outPkt, encTb, map[v]);
                    ffmpeg.av_packet_unref(outPkt);
                }
            }

            void HandleFrame()
            {
                long pts = frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE ? frame->best_effort_timestamp : frame->pts;
                if (pts < startTs[v] || pts >= endTs[v]) { if (pts >= endTs[v]) videoDone = true; return; }
                frame->crop_left = (ulong)crop.X;
                frame->crop_top = (ulong)crop.Y;
                frame->crop_right = (ulong)(frame->width - crop.X - crop.W);
                frame->crop_bottom = (ulong)(frame->height - crop.Y - crop.H);
                FF.Check(ffmpeg.av_frame_apply_cropping(frame, (int)AV_FRAME_CROP_UNALIGNED), "crop");
                if (sws == null)
                    sws = ffmpeg.sws_getContext(frame->width, frame->height, (AVPixelFormat)frame->format, crop.W, crop.H, encFmt, 2 /* bilinear */, null, null, null);
                FF.Check(ffmpeg.av_frame_make_writable(encFrame), "make writable");
                ffmpeg.sws_scale(sws, frame->data.ToArray(), frame->linesize.ToArray(), 0, frame->height, encFrame->data.ToArray(), encFrame->linesize.ToArray());
                encFrame->pts = ffmpeg.av_rescale_q(pts - startTs[v], vst->time_base, encTb);
                if (encFrame->pts < framesOut) encFrame->pts = framesOut;
                framesOut = encFrame->pts + 1;
                FF.Check(ffmpeg.avcodec_send_frame(enc, encFrame), "encode");
                DrainEncoder();
                progress?.Invoke(Math.Clamp((pts - startTs[v]) / (double)(endTs[v] - startTs[v]), 0, 1));
            }

            while (!ct.IsCancellationRequested && !(videoDone && AllAudioDone(ic, audioDone, v)))
            {
                int r = ffmpeg.av_read_frame(ic, pkt);
                if (r < 0) break;
                int s = pkt->stream_index;
                try
                {
                    if (map[s] < 0) continue;
                    if (s == v)
                    {
                        if (videoDone) continue;
                        FF.Check(ffmpeg.avcodec_send_packet(dec, pkt), "decode");
                        while (ffmpeg.avcodec_receive_frame(dec, frame) >= 0)
                        {
                            HandleFrame();
                            ffmpeg.av_frame_unref(frame);
                        }
                    }
                    else
                    {
                        long pts = pkt->pts != ffmpeg.AV_NOPTS_VALUE ? pkt->pts : pkt->dts;
                        if (audioDone[s] || pts < startTs[s]) continue;
                        if (pts >= endTs[s]) { audioDone[s] = true; continue; }
                        pkt->pts -= startTs[s];
                        pkt->dts -= startTs[s];
                        if (pkt->dts <= lastDts[s]) continue;
                        lastDts[s] = pkt->dts;
                        WriteMapped(oc, pkt, ic->streams[s]->time_base, map[s]);
                    }
                }
                finally { ffmpeg.av_packet_unref(pkt); }
            }
            ct.ThrowIfCancellationRequested();

            if (!videoDone)
            {
                ffmpeg.avcodec_send_packet(dec, null);
                while (ffmpeg.avcodec_receive_frame(dec, frame) >= 0) { HandleFrame(); ffmpeg.av_frame_unref(frame); }
            }
            ffmpeg.avcodec_send_frame(enc, null);
            DrainEncoder();
            if (framesOut == 0) throw new InvalidOperationException("No video in the selected range");
            FF.Check(ffmpeg.av_write_trailer(oc), "write trailer");
            progress?.Invoke(1);
        }
        finally
        {
            if (sws != null) ffmpeg.sws_freeContext(sws);
            var f1 = frame; ffmpeg.av_frame_free(&f1);
            var f2 = encFrame; ffmpeg.av_frame_free(&f2);
            ffmpeg.av_packet_free(&pkt);
            var p2 = outPkt; ffmpeg.av_packet_free(&p2);
            if (dec != null) ffmpeg.avcodec_free_context(&dec);
            var e2 = enc; if (e2 != null) ffmpeg.avcodec_free_context(&e2);
            CloseOutput(oc);
            if (ic != null) ffmpeg.avformat_close_input(&ic);
        }
    }

    private const uint AV_FRAME_CROP_UNALIGNED = 1;

    private static AVCodecContext* OpenSoftwareInputEncoder(bool hevc, int w, int h, AVRational tb, AVRational fr, long bitrate, out AVPixelFormat fmt, out string name)
    {
        var names = hevc
            ? new[] { "hevc_nvenc", "hevc_amf", "hevc_qsv", "h264_nvenc", "h264_amf", "h264_qsv", "libopenh264" }
            : new[] { "h264_nvenc", "h264_amf", "h264_qsv", "libopenh264" };
        // B-frames first; older cards don't support them.
        foreach (var (n, bf) in names.SelectMany(x => x.EndsWith("_nvenc") ? new[] { (x, 3), (x, 0) } : new[] { (x, 0) }))
        {
            var codec = ffmpeg.avcodec_find_encoder_by_name(n);
            if (codec == null) continue;
            AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
            fmt = n == "libopenh264" ? AVPixelFormat.AV_PIX_FMT_YUV420P : AVPixelFormat.AV_PIX_FMT_NV12;
            ctx->width = w;
            ctx->height = h;
            ctx->pix_fmt = fmt;
            ctx->time_base = tb;
            ctx->framerate = fr;
            ctx->gop_size = (int)Math.Round(ffmpeg.av_q2d(fr) * 2);
            ctx->max_b_frames = bf;
            ctx->bit_rate = n.EndsWith("_nvenc") ? 0 : bitrate;
            ctx->rc_max_rate = bitrate * 5 / 4;
            ctx->rc_buffer_size = (int)Math.Min(int.MaxValue, bitrate * 5 / 4);
            ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            ctx->color_range = AVColorRange.AVCOL_RANGE_MPEG;
            ctx->colorspace = AVColorSpace.AVCOL_SPC_BT709;
            ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
            ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
            if (n.EndsWith("_nvenc"))
            {
                ffmpeg.av_opt_set(ctx->priv_data, "preset", "p6", 0);
                ffmpeg.av_opt_set(ctx->priv_data, "tune", "hq", 0);
                ffmpeg.av_opt_set(ctx->priv_data, "rc", "vbr", 0);
                ffmpeg.av_opt_set(ctx->priv_data, "cq", "25", 0);
                if (bf > 0) ffmpeg.av_opt_set(ctx->priv_data, "b_ref_mode", "middle", 0);
                ffmpeg.av_opt_set(ctx->priv_data, "spatial-aq", "1", 0);
                ffmpeg.av_opt_set(ctx->priv_data, "multipass", "qres", 0);
            }
            int r = ffmpeg.avcodec_open2(ctx, codec, null);
            if (r >= 0) { name = n; return ctx; }
            Log.Warn($"Export encoder {n} unavailable: {FF.Err(r)}");
            ffmpeg.avcodec_free_context(&ctx);
        }
        throw new InvalidOperationException("No usable encoder for re-encoding");
    }
}
