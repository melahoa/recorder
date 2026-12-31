using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Recorder.Media;

/// <summary>Codec parameters for one output track. Owned copy; freed by the finalizer so a clip
/// being written on a background thread can outlive the pipeline that produced it.</summary>
public sealed unsafe class StreamInfo
{
    public AVCodecParameters* Par { get; private set; }
    public AVRational TimeBase { get; }
    public string Title { get; }
    public bool IsVideo { get; }

    public StreamInfo(AVCodecContext* ctx, string title, bool isVideo)
    {
        Par = ffmpeg.avcodec_parameters_alloc();
        FF.Check(ffmpeg.avcodec_parameters_from_context(Par, ctx), "avcodec_parameters_from_context");
        TimeBase = ctx->time_base;
        Title = title;
        IsVideo = isVideo;
    }

    /// <summary>Same codec, size and headers: packets from both can share one file.</summary>
    public bool Matches(StreamInfo o)
    {
        AVCodecParameters* a = Par, b = o.Par;
        return a->codec_id == b->codec_id && a->width == b->width && a->height == b->height
            && TimeBase.num == o.TimeBase.num && TimeBase.den == o.TimeBase.den
            && new ReadOnlySpan<byte>(a->extradata, a->extradata_size).SequenceEqual(new ReadOnlySpan<byte>(b->extradata, b->extradata_size));
    }

    ~StreamInfo()
    {
        var p = Par;
        if (p != null) { ffmpeg.avcodec_parameters_free(&p); Par = null; }
    }
}

/// <summary>The set of tracks produced by one pipeline generation. Packets from different
/// generations are never mixed in one file.</summary>
public sealed class StreamSet
{
    public int Generation { get; }
    public StreamInfo[] Streams { get; }
    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public string EncoderName { get; }

    public StreamSet(int generation, StreamInfo[] streams, int width, int height, int fps, string encoderName)
    {
        Generation = generation; Streams = streams; Width = width; Height = height; Fps = fps; EncoderName = encoderName;
    }
}

/// <summary>An encoded packet in a pooled buffer, shared by reference count between the replay
/// buffer, the recording writer and clip writers.</summary>
/// <remarks>Packet bytes live in native memory, not on the .NET heap. The replay buffer holds
/// hundreds of MB that turn over continuously; keeping that out of the garbage collector's reach
/// avoids GC pauses stalling the video thread (which showed up as skipped frames).</remarks>
public sealed unsafe class Packet
{
    public StreamSet Set = null!;
    public int Stream;
    public long Pts, Dts, Duration;      // in the stream's time base
    public long TimeUs;                  // pts on the session clock, microseconds
    public long DtsUs;                   // decode time; with B-frames, frames arrive in this order
    public bool Key;
    public byte* Data;
    public int Size;
    private int _refs;

    public bool IsVideo => Stream == 0;

    public static Packet From(StreamSet set, int stream, AVPacket* pkt, AVRational tb)
    {
        var p = new Packet
        {
            Set = set,
            Stream = stream,
            Pts = pkt->pts,
            Dts = pkt->dts == ffmpeg.AV_NOPTS_VALUE ? pkt->pts : pkt->dts,
            Duration = pkt->duration,
            Key = (pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0,
            Size = pkt->size,
            Data = (byte*)NativeMemory.Alloc((nuint)Math.Max(pkt->size, 1)),
            _refs = 1,
        };
        p.TimeUs = FF.ToMicros(p.Pts, tb);
        p.DtsUs = FF.ToMicros(p.Dts, tb);
        Buffer.MemoryCopy(pkt->data, p.Data, pkt->size, pkt->size);
        return p;
    }

    public Packet AddRef() { Interlocked.Increment(ref _refs); return this; }

    public void Release()
    {
        int r = Interlocked.Decrement(ref _refs);
        if (r == 0)
        {
            var d = Data;
            Data = null;
            if (d != null) NativeMemory.Free(d);
        }
    }

    public static void ReleaseAll(IEnumerable<Packet> packets)
    {
        foreach (var p in packets) p.Release();
    }
}
