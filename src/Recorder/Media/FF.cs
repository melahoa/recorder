using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Recorder.Media;

internal static unsafe class FF
{
    public const int EAGAIN = -11;
    public static readonly int EOF = -('E' | ('O' << 8) | ('F' << 16) | (' ' << 24));
    public static readonly AVRational MicroTb = new() { num = 1, den = 1_000_000 };

    /// <summary>MP4 sample entry to ask for: hvc1 for HEVC (Apple players and Windows previews reject
    /// FFmpeg's default hev1), otherwise let the muxer choose.</summary>
    public static uint Mp4Tag(AVCodecID id) => id == AVCodecID.AV_CODEC_ID_HEVC ? 'h' | ((uint)'v' << 8) | ((uint)'c' << 16) | ((uint)'1' << 24) : 0;

    private static bool _initialized;

    public static void Init()
    {
        if (_initialized) return;
        string dir = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        ffmpeg.RootPath = dir;
        DynamicallyLoadedBindings.Initialize();
        ffmpeg.av_log_set_level(ffmpeg.AV_LOG_WARNING);
        InstallLogCallback();
        _initialized = true;
        Util.Log.Info($"FFmpeg {ffmpeg.av_version_info()} loaded from {dir}");
    }

    public static string Err(int code)
    {
        const int size = 256;
        byte* buf = stackalloc byte[size];
        ffmpeg.av_strerror(code, buf, size);
        return Marshal.PtrToStringAnsi((IntPtr)buf) ?? code.ToString();
    }

    public static int Check(int code, string what)
    {
        if (code < 0) throw new InvalidOperationException($"{what}: {Err(code)} ({code})");
        return code;
    }

    public static long Rescale(long v, AVRational from, AVRational to) => ffmpeg.av_rescale_q(v, from, to);
    public static long ToMicros(long v, AVRational tb) => ffmpeg.av_rescale_q(v, tb, MicroTb);

    // Route FFmpeg's own warnings into our log, rate limited so a broken stream can't flood the disk.
    private static av_log_set_callback_callback? _logCb;
    private static long _logWindowStart;
    private static int _logCount;

    private static void InstallLogCallback()
    {
        _logCb = (p0, level, format, vl) =>
        {
            if (level > ffmpeg.AV_LOG_WARNING) return;
            long now = Environment.TickCount64;
            if (now - _logWindowStart > 10_000) { _logWindowStart = now; _logCount = 0; }
            if (++_logCount > 30) return;
            const int size = 1024;
            byte* buf = stackalloc byte[size];
            int prefix = 1;
            ffmpeg.av_log_format_line(p0, level, format, vl, buf, size, &prefix);
            string line = (Marshal.PtrToStringAnsi((IntPtr)buf) ?? "").TrimEnd();
            // Harmless: vendor metadata in files from other recorders (e.g. NVIDIA's DVR clips).
            if (line.Contains("UDTA parsing failed")) return;
            // Harmless: the AAC encoder's last partial frames when a pipeline is torn down.
            if (line.Contains("frames left in the queue on closing")) return;
            if (line.Length > 0) Util.Log.Warn("ffmpeg: " + line);
        };
        ffmpeg.av_log_set_callback(_logCb);
    }
}
