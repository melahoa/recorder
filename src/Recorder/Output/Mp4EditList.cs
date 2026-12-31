using System.Buffers.Binary;

namespace Recorder.Output;

/// <summary>Sets where the video track stops playing in a finished MP4. With B-frames the last frames
/// before a cut can depend on a frame after it; that frame has to be in the file but must not be
/// shown. FFmpeg writes the edit list that hides the start, but always plays through to the end.</summary>
public static class Mp4EditList
{
    public static void SetVideoDuration(string path, double seconds)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        if (Find(fs, 0, fs.Length, "moov") is not { } moovBox) return;
        fs.Position = moovBox.start;
        var moov = new byte[moovBox.end - moovBox.start];
        fs.ReadExactly(moov);

        if (Find(moov, 0, moov.Length, "mvhd") is not { } mvhd) return;
        uint timescale = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(mvhd.start + (moov[mvhd.start] == 1 ? 20 : 12)));
        // Rounded down: rounding up by even a millisecond would let the next frame through.
        ulong duration = (ulong)Math.Floor(seconds * timescale + 1e-3), longest = 0;
        bool changed = false;

        int pos = 0;
        while (Find(moov, pos, moov.Length, "trak") is { } trak)
        {
            pos = trak.end;
            if (Find(moov, trak.start, trak.end, "tkhd") is not { } tkhd) continue;
            int tkhdDuration = tkhd.start + (moov[tkhd.start] == 1 ? 28 : 20);
            bool tkhd64 = moov[tkhd.start] == 1;
            if (IsVideo(moov, trak) && Find(moov, trak.start, trak.end, "edts") is { } edts && Find(moov, edts.start, edts.end, "elst") is { } elst)
            {
                bool v1 = moov[elst.start] == 1;
                int count = (int)BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(elst.start + 4));
                int entry = elst.start + 8 + (count - 1) * (v1 ? 20 : 12);
                // Only ever shorten: an edit must not claim more than the track holds.
                if (count > 0 && Read(moov, entry, v1) > duration)
                {
                    Write(moov, entry, v1, duration);
                    Write(moov, tkhdDuration, tkhd64, duration);
                    changed = true;
                }
            }
            longest = Math.Max(longest, Read(moov, tkhdDuration, tkhd64));
        }
        if (!changed) return;
        bool mvhd64 = moov[mvhd.start] == 1;
        Write(moov, mvhd.start + (mvhd64 ? 24 : 16), mvhd64, longest);
        fs.Position = moovBox.start;
        fs.Write(moov);
    }

    private static bool IsVideo(byte[] b, (int start, int end) trak) =>
        Find(b, trak.start, trak.end, "mdia") is { } mdia && Find(b, mdia.start, mdia.end, "hdlr") is { } hdlr
        && b.AsSpan(hdlr.start + 8, 4).SequenceEqual("vide"u8);

    private static ulong Read(byte[] b, int at, bool is64) =>
        is64 ? BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));

    private static void Write(byte[] b, int at, bool is64, ulong v)
    {
        if (is64) BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(at), v);
        else BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at), (uint)v);
    }

    // Both return the span of the box's contents, after its header.
    private static (int start, int end)? Find(byte[] b, int from, int to, string type)
    {
        for (int p = from; p + 8 <= to;)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p));
            if (size < 8 || p + size > to) return null;
            if (IsType(b.AsSpan(p + 4, 4), type)) return (p + 8, (int)(p + size));
            p += (int)size;
        }
        return null;
    }

    private static (long start, long end)? Find(Stream s, long from, long to, string type)
    {
        Span<byte> h = stackalloc byte[16];
        for (long p = from; p + 8 <= to;)
        {
            s.Position = p;
            s.ReadExactly(h[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(h), header = 8;
            if (size == 1) { s.ReadExactly(h[8..]); size = (long)BinaryPrimitives.ReadUInt64BigEndian(h[8..]); header = 16; }
            if (size < header) return null;
            if (IsType(h.Slice(4, 4), type)) return (p + header, p + size);
            p += size;
        }
        return null;
    }

    private static bool IsType(ReadOnlySpan<byte> b, string t) => b[0] == t[0] && b[1] == t[1] && b[2] == t[2] && b[3] == t[3];
}
