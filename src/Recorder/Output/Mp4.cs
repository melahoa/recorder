using FFmpeg.AutoGen;
using Recorder.Media;
using Recorder.Util;

namespace Recorder.Output;

/// <summary>Writes packets of one <see cref="StreamSet"/> to an MP4 file, rebasing timestamps so
/// the file starts at zero. Fragmented mode keeps the file playable at every point while it is
/// being written, so a crash or power loss never leaves an unreadable file.</summary>
public sealed unsafe class Mp4Muxer : IDisposable
{
    private AVFormatContext* _oc;
    private AVPacket* _pkt;
    private readonly StreamSet _set;
    private readonly long[] _offsets;
    private readonly long[] _lastDts;
    private bool _based;
    private bool _closed;
    private readonly long? _startUs;
    public string Path { get; }
    public long BytesWritten => _oc != null && _oc->pb != null ? ffmpeg.avio_tell(_oc->pb) : 0;

    /// <param name="startUs">Session time that becomes 0 in the file. Video before it (back to the
    /// keyframe) gets negative timestamps, which the MP4 muxer hides with an edit list.
    /// Null = start at the first keyframe.</param>
    public Mp4Muxer(string path, StreamSet set, bool fragmented, bool faststart, long? startUs = null)
    {
        Path = path;
        _set = set;
        _startUs = startUs;
        _offsets = new long[set.Streams.Length];
        _lastDts = Enumerable.Repeat(long.MinValue, set.Streams.Length).ToArray();

        AVFormatContext* oc = null;
        FF.Check(ffmpeg.avformat_alloc_output_context2(&oc, null, "mp4", path), "avformat_alloc_output_context2");
        _oc = oc;
        for (int i = 0; i < set.Streams.Length; i++)
        {
            var info = set.Streams[i];
            var st = ffmpeg.avformat_new_stream(_oc, null);
            FF.Check(ffmpeg.avcodec_parameters_copy(st->codecpar, info.Par), "avcodec_parameters_copy");
            st->codecpar->codec_tag = FF.Mp4Tag(st->codecpar->codec_id);
            st->time_base = info.TimeBase;
            if (info.IsVideo) st->avg_frame_rate = new AVRational { num = set.Fps, den = 1 };
            ffmpeg.av_dict_set(&st->metadata, "handler_name", info.Title, 0);
            if (!info.IsVideo) st->disposition = i == 1 ? ffmpeg.AV_DISPOSITION_DEFAULT : 0;
        }

        FF.Check(ffmpeg.avio_open(&_oc->pb, path, ffmpeg.AVIO_FLAG_WRITE), $"open {path}");
        AVDictionary* opts = null;
        if (fragmented) ffmpeg.av_dict_set(&opts, "movflags", "frag_keyframe+delay_moov+default_base_moof", 0);
        else if (faststart) ffmpeg.av_dict_set(&opts, "movflags", "+faststart", 0);
        int r = ffmpeg.avformat_write_header(_oc, &opts);
        ffmpeg.av_dict_free(&opts);
        FF.Check(r, "avformat_write_header");
        _pkt = ffmpeg.av_packet_alloc();
    }

    /// <summary>The first packet written must be a video keyframe.</summary>
    public bool Write(Packet p)
    {
        if (p.Set != _set) throw new InvalidOperationException("packet from another stream set");
        if (!_based)
        {
            if (!(p.IsVideo && p.Key)) return false;
            long baseUs = _startUs ?? p.TimeUs;
            for (int i = 0; i < _offsets.Length; i++)
                _offsets[i] = FF.Rescale(baseUs, FF.MicroTb, _set.Streams[i].TimeBase);
            _based = true;
        }
        long pts = p.Pts - _offsets[p.Stream];
        long dts = p.Dts - _offsets[p.Stream];
        // Negative video timestamps are the hidden lead-in to an exact start; audio before 0 is dropped.
        if (!p.IsVideo && (dts < 0 || pts < 0)) return false;
        // (With B-frames the first decode times are negative too; only display times count here.)
        if (p.IsVideo && _startUs == null && pts < 0) return false;
        if (dts <= _lastDts[p.Stream]) return false;
        _lastDts[p.Stream] = dts;

        _pkt->data = p.Data;
        _pkt->size = p.Size;
        _pkt->pts = pts;
        _pkt->dts = dts;
        _pkt->duration = p.Duration;
        _pkt->flags = p.Key ? ffmpeg.AV_PKT_FLAG_KEY : 0;
        _pkt->stream_index = p.Stream;
        ffmpeg.av_packet_rescale_ts(_pkt, _set.Streams[p.Stream].TimeBase, _oc->streams[p.Stream]->time_base);
        // av_write_frame does not take ownership or buffer; the data only has to outlive this call.
        int r = ffmpeg.av_write_frame(_oc, _pkt);
        _pkt->data = null;
        _pkt->size = 0;
        FF.Check(r, "av_write_frame");
        return true;
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        FF.Check(ffmpeg.av_write_trailer(_oc), "av_write_trailer");
    }

    public void Dispose()
    {
        if (_pkt != null) { var p = _pkt; ffmpeg.av_packet_free(&p); _pkt = null; }
        if (_oc != null)
        {
            if (_oc->pb != null) ffmpeg.avio_closep(&_oc->pb);
            ffmpeg.avformat_free_context(_oc);
            _oc = null;
        }
    }

    /// <summary>Write a list of packets (already in decode order per stream) as one interleaved file.</summary>
    public static void WriteFile(string path, StreamSet set, List<Packet> packets, bool faststart, long? startUs = null)
    {
        var ordered = packets
            .Select((p, i) => (p, i))
            .OrderBy(x => FF.ToMicros(x.p.Dts, set.Streams[x.p.Stream].TimeBase))
            .ThenBy(x => x.i)
            .Select(x => x.p);
        using var mux = new Mp4Muxer(path, set, fragmented: false, faststart: faststart, startUs: startUs);
        foreach (var p in ordered) mux.Write(p);
        mux.Close();
    }

    /// <summary>Copy all streams of <paramref name="input"/> into a standard MP4. Tolerates a
    /// truncated input (crash recovery): whatever is readable is kept.</summary>
    public static void Remux(string input, string output, bool faststart)
    {
        AVFormatContext* ic = null;
        AVFormatContext* oc = null;
        AVPacket* pkt = ffmpeg.av_packet_alloc();
        try
        {
            FF.Check(ffmpeg.avformat_open_input(&ic, input, null, null), $"open {input}");
            FF.Check(ffmpeg.avformat_find_stream_info(ic, null), "avformat_find_stream_info");
            FF.Check(ffmpeg.avformat_alloc_output_context2(&oc, null, "mp4", output), "avformat_alloc_output_context2");
            for (int i = 0; i < ic->nb_streams; i++)
            {
                var ist = ic->streams[i];
                var ost = ffmpeg.avformat_new_stream(oc, null);
                FF.Check(ffmpeg.avcodec_parameters_copy(ost->codecpar, ist->codecpar), "avcodec_parameters_copy");
                ost->codecpar->codec_tag = FF.Mp4Tag(ost->codecpar->codec_id);
                ost->time_base = ist->time_base;
                ost->avg_frame_rate = ist->avg_frame_rate;
                ost->disposition = ist->disposition;
                ffmpeg.av_dict_copy(&ost->metadata, ist->metadata, 0);
            }
            FF.Check(ffmpeg.avio_open(&oc->pb, output, ffmpeg.AVIO_FLAG_WRITE), $"open {output}");
            AVDictionary* opts = null;
            if (faststart) ffmpeg.av_dict_set(&opts, "movflags", "+faststart", 0);
            int hr = ffmpeg.avformat_write_header(oc, &opts);
            ffmpeg.av_dict_free(&opts);
            FF.Check(hr, "avformat_write_header");

            var lastDts = new long[ic->nb_streams];
            Array.Fill(lastDts, long.MinValue);
            while (true)
            {
                int r = ffmpeg.av_read_frame(ic, pkt);
                if (r < 0) break; // EOF or truncated tail
                int s = pkt->stream_index;
                if (pkt->dts != ffmpeg.AV_NOPTS_VALUE && pkt->dts <= lastDts[s]) { ffmpeg.av_packet_unref(pkt); continue; }
                if (pkt->dts != ffmpeg.AV_NOPTS_VALUE) lastDts[s] = pkt->dts;
                ffmpeg.av_packet_rescale_ts(pkt, ic->streams[s]->time_base, oc->streams[s]->time_base);
                pkt->pos = -1;
                r = ffmpeg.av_interleaved_write_frame(oc, pkt);
                ffmpeg.av_packet_unref(pkt);
                if (r < 0) Log.Warn($"Remux: dropped packet ({FF.Err(r)})");
            }
            FF.Check(ffmpeg.av_write_trailer(oc), "av_write_trailer");
        }
        finally
        {
            ffmpeg.av_packet_free(&pkt);
            if (oc != null)
            {
                if (oc->pb != null) ffmpeg.avio_closep(&oc->pb);
                ffmpeg.avformat_free_context(oc);
            }
            if (ic != null) ffmpeg.avformat_close_input(&ic);
        }
    }
}
