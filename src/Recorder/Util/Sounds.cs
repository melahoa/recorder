using System.Media;

namespace Recorder.Util;

/// <summary>Short confirmation tones, generated in memory. Sound is the only feedback while a game
/// is in the foreground: no overlay is ever drawn on top of a game.</summary>
public static class Sounds
{
    private static readonly Lazy<byte[]> ClipWav = new(() => Tone(new[] { (880.0, 0.045), (1320.0, 0.06) }));
    private static readonly Lazy<byte[]> StartWav = new(() => Tone(new[] { (660.0, 0.05), (990.0, 0.07) }));
    private static readonly Lazy<byte[]> StopWav = new(() => Tone(new[] { (990.0, 0.05), (660.0, 0.07) }));

    public static void Clip() => Play(ClipWav.Value);
    public static void RecordStart() => Play(StartWav.Value);
    public static void RecordStop() => Play(StopWav.Value);

    private static void Play(byte[] wav)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { using var p = new SoundPlayer(new MemoryStream(wav)); p.PlaySync(); } catch { }
        });
    }

    private static byte[] Tone((double hz, double sec)[] parts)
    {
        const int rate = 44100;
        var samples = new List<short>();
        foreach (var (hz, sec) in parts)
        {
            int n = (int)(rate * sec);
            for (int i = 0; i < n; i++)
            {
                double env = Math.Min(1, Math.Min(i / (rate * 0.004), (n - i) / (rate * 0.012)));
                samples.Add((short)(Math.Sin(2 * Math.PI * hz * i / rate) * env * 0.22 * short.MaxValue));
            }
        }
        var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int dataBytes = samples.Count * 2;
        w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(dataBytes);
        foreach (var s in samples) w.Write(s);
        w.Flush();
        return ms.ToArray();
    }
}
