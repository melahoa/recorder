using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FFmpeg.AutoGen;
using Recorder.Util;

namespace Recorder.Media;

/// <summary>Small preview images for the clip library, decoded with FFmpeg and cached on disk.</summary>
public static class Thumbnails
{
    public const int Width = 256, Height = 144;
    private static readonly string CacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Recorder", "thumbs");
    private static readonly SemaphoreSlim Gate = new(2);

    public static async Task<(BitmapSource? image, double duration)> GetAsync(string path, Func<bool>? stillWanted = null)
    {
        var fi = new FileInfo(path);
        string key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}")))[..24];
        string jpg = Path.Combine(CacheDir, key + ".jpg");
        string meta = Path.Combine(CacheDir, key + ".txt");
        await Gate.WaitAsync();
        try
        {
            if (stillWanted != null && !stillWanted()) return (null, 0);
            return await Task.Run(() =>
            {
                if (File.Exists(jpg) && File.Exists(meta) && double.TryParse(File.ReadAllText(meta), System.Globalization.CultureInfo.InvariantCulture, out double cachedDur))
                {
                    var img = new BitmapImage();
                    img.BeginInit();
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.UriSource = new Uri(jpg);
                    img.EndInit();
                    img.Freeze();
                    return ((BitmapSource?)img, cachedDur);
                }
                var (bmp, dur) = Decode(path);
                if (bmp != null)
                {
                    try
                    {
                        Directory.CreateDirectory(CacheDir);
                        var enc = new JpegBitmapEncoder { QualityLevel = 85 };
                        enc.Frames.Add(BitmapFrame.Create(bmp));
                        using (var fs = File.Create(jpg)) enc.Save(fs);
                        File.WriteAllText(meta, dur.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    catch { }
                }
                return (bmp, dur);
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"Thumbnail for {Path.GetFileName(path)} failed: {ex.Message}");
            return (null, 0);
        }
        finally { Gate.Release(); }
    }

    private static unsafe (BitmapSource?, double) Decode(string path)
    {
        AVFormatContext* ic = null;
        AVCodecContext* dec = null;
        AVPacket* pkt = ffmpeg.av_packet_alloc();
        AVFrame* frame = ffmpeg.av_frame_alloc();
        SwsContext* sws = null;
        try
        {
            if (ffmpeg.avformat_open_input(&ic, path, null, null) < 0) return (null, 0);
            if (ffmpeg.avformat_find_stream_info(ic, null) < 0) return (null, 0);
            double dur = ic->duration > 0 ? ic->duration / (double)ffmpeg.AV_TIME_BASE : 0;
            int v = ffmpeg.av_find_best_stream(ic, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (v < 0) return (null, dur);
            var st = ic->streams[v];
            var codec = ffmpeg.avcodec_find_decoder(st->codecpar->codec_id);
            dec = ffmpeg.avcodec_alloc_context3(codec);
            ffmpeg.avcodec_parameters_to_context(dec, st->codecpar);
            dec->thread_count = 2;
            if (ffmpeg.avcodec_open2(dec, codec, null) < 0) return (null, dur);

            // A frame one second in is more representative than the very first one.
            if (dur > 2)
            {
                long ts = (long)(1.0 / ffmpeg.av_q2d(st->time_base)) + (st->start_time != ffmpeg.AV_NOPTS_VALUE ? st->start_time : 0);
                ffmpeg.av_seek_frame(ic, v, ts, ffmpeg.AVSEEK_FLAG_BACKWARD);
            }

            for (int n = 0; n < 600; n++)
            {
                int r = ffmpeg.av_read_frame(ic, pkt);
                if (r < 0) { ffmpeg.avcodec_send_packet(dec, null); }
                else if (pkt->stream_index == v) ffmpeg.avcodec_send_packet(dec, pkt);
                ffmpeg.av_packet_unref(pkt);
                if (ffmpeg.avcodec_receive_frame(dec, frame) >= 0)
                {
                    // Fit inside 256x144, keeping aspect.
                    double scale = Math.Min((double)Width / frame->width, (double)Height / frame->height);
                    int w = Math.Max(2, (int)(frame->width * scale)) & ~1, h = Math.Max(2, (int)(frame->height * scale)) & ~1;
                    sws = ffmpeg.sws_getContext(frame->width, frame->height, (AVPixelFormat)frame->format, w, h, AVPixelFormat.AV_PIX_FMT_BGRA, 4 /* bicubic */, null, null, null);
                    int stride = w * 4;
                    var buffer = new byte[stride * h];
                    fixed (byte* dst = buffer)
                    {
                        ffmpeg.sws_scale(sws, frame->data.ToArray(), frame->linesize.ToArray(), 0, frame->height, new[] { dst }, new[] { stride });
                    }
                    var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buffer, stride);
                    bmp.Freeze();
                    return (bmp, dur);
                }
                if (r < 0) break;
            }
            return (null, dur);
        }
        finally
        {
            if (sws != null) ffmpeg.sws_freeContext(sws);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&pkt);
            if (dec != null) ffmpeg.avcodec_free_context(&dec);
            if (ic != null) ffmpeg.avformat_close_input(&ic);
        }
    }
}
