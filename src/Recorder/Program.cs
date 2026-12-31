using System.Diagnostics;
using System.Media;
using Recorder.Core;
using Recorder.Media;
using Recorder.Output;
using Recorder.Platform;
using Recorder.Util;

namespace Recorder;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Log.Init(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Recorder", "logs"));
        // Avoid blocking full garbage collections; the capture threads must never be paused for long.
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;

        if (args.Length > 0 && args[0] == "--selftest")
            return SelfTest(args);
        if (args.Length > 0 && args[0] == "--export")
            return ExportTest(args);
        if (args.Length > 0 && args[0] == "--smoke-ui")
            return SmokeUi();

        return App.Run(args);
    }

    /// <summary>Headless check of the whole capture path: --selftest &lt;outdir&gt; [replaySeconds] [recordSeconds]</summary>
    private static int SelfTest(string[] args)
    {
        Native.AttachConsole(-1);
        Log.EchoToConsole = true;
        string outDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "recorder-selftest");
        int replaySec = args.Length > 2 ? int.Parse(args[2]) : 8;
        int recordSec = args.Length > 3 ? int.Parse(args[3]) : 6;
        try
        {
            FF.Init();
            RecordingJournal.RecoverAll();
            var s = SettingsStore.Load().Clone();
            s.SaveFolder = outDir;
            s.ReplayEnabled = true;
            s.ReplaySeconds = replaySec;
            s.ClipSound = false;
            s.MicEnabled = false;
            s.ResetBufferAfterClip = args.Length > 4 && args[4] == "reset";
            using var engine = new Engine(s);
            var saved = new List<string>();
            engine.ClipSaved += p => { lock (saved) saved.Add(p); };
            engine.Notify += (m, e) => Log.Info($"notify: {m}");
            engine.Start();

            if (args.Length > 4 && args[4] == "recover")
            {
                // Record across a simulated encoder failure: one recording, one clip, audio unbroken.
                Thread.Sleep(replaySec * 1000);
                engine.StartRecording();
                Thread.Sleep(3000);
                engine.SimulateFault();
                Thread.Sleep(5000);
                engine.SaveClip();
                Thread.Sleep(500);
                engine.StopRecording();
                for (int i = 0; i < 100; i++) { lock (saved) if (saved.Count >= 2) break; Thread.Sleep(100); }
                lock (saved) foreach (var f in saved) Log.Info($"output: {f}");
                return saved.Count == 2 ? 0 : 1;
            }

            if (s.ResetBufferAfterClip)
            {
                // Clip, then two more clips 4.5 s and 3 s later: they should be exactly that long.
                Thread.Sleep((replaySec + 2) * 1000);
                engine.SaveClip();
                Thread.Sleep(4500);
                engine.SaveClip();
                Thread.Sleep(3000);
                engine.SaveClip();
                Thread.Sleep(300);
                engine.SaveClip();   // immediately again: nothing new
                for (int i = 0; i < 50; i++) { lock (saved) if (saved.Count >= 3) break; Thread.Sleep(100); }
                lock (saved) foreach (var f in saved) Log.Info($"output: {f}");
                return saved.Count == 3 ? 0 : 1;
            }

            var tone = StartTone(replaySec + recordSec + 6);
            Thread.Sleep((replaySec + 2) * 1000);
            Log.Info($"status: {engine.GetStatus()}");
            engine.SaveClip();
            Thread.Sleep(2000);
            engine.StartRecording();
            Thread.Sleep(recordSec * 1000);
            engine.StopRecording();
            for (int i = 0; i < 100; i++)
            {
                lock (saved) if (saved.Count >= 2) break;
                Thread.Sleep(100);
            }
            Log.Info($"status: {engine.GetStatus()}");
            lock (saved) foreach (var f in saved) Log.Info($"output: {f}");
            tone?.Stop();
            return saved.Count >= 2 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Log.Error("Self-test failed", ex);
            return 2;
        }
        finally { Log.Flush(); }
    }

    /// <summary>Checks that WPF, the theme and a themed window load in this deployment, off screen,
    /// without touching a running instance.</summary>
    private static int SmokeUi()
    {
        try
        {
            var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/Recorder;component/UI/Theme.xaml") });
            var w = new UI.SmokeWindow();
            w.Show();
            w.Close();
            Log.Info("UI smoke test passed");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("UI smoke test failed", ex);
            return 3;
        }
        finally { Log.Flush(); }
    }

    /// <summary>--export &lt;in&gt; &lt;out&gt; &lt;start&gt; &lt;end&gt; [x,y,w,h|-] [reencode]</summary>
    private static int ExportTest(string[] args)
    {
        Native.AttachConsole(-1);
        Log.EchoToConsole = true;
        try
        {
            FF.Init();
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            CropRect? crop = null;
            if (args.Length > 5 && args[5] != "-")
            {
                var p = args[5].Split(',').Select(int.Parse).ToArray();
                crop = new CropRect(p[0], p[1], p[2], p[3]);
            }
            bool reencode = args.Length > 6 && args[6] == "reencode";
            var sw = Stopwatch.StartNew();
            ClipExporter.Export(new ExportOptions(args[1], args[2], double.Parse(args[3], inv), double.Parse(args[4], inv), crop, reencode), null, CancellationToken.None);
            Log.Info($"export done in {sw.ElapsedMilliseconds} ms: {args[2]}");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("Export test failed", ex);
            return 2;
        }
        finally { Log.Flush(); }
    }

    // A quiet tone so the test can verify that system audio actually lands in the file.
    private static SoundPlayer? StartTone(int seconds)
    {
        try
        {
            const int rate = 48000;
            int n = rate * seconds;
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(n * 2);
            for (int i = 0; i < n; i++) w.Write((short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 0.05 * short.MaxValue));
            ms.Position = 0;
            var p = new SoundPlayer(ms);
            p.Play();
            return p;
        }
        catch { return null; }
    }
}
