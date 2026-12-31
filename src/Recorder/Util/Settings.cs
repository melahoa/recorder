using System.Text.Json;
using System.Text.Json.Serialization;

namespace Recorder.Util;

public enum CaptureSource { Display, GameWindow }
public enum VideoCodec { H264, Hevc }
public enum EncoderChoice { Auto, Nvenc, Amf, Qsv, Software }
/// <summary>How much detail to keep. Bits follow the content: quiet scenes stay small.</summary>
public enum VideoQuality { High, Balanced, Small }
public enum SystemAudioMode { AllApps, GameOnly }

public sealed class GameEntry
{
    public string Exe { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class Settings
{
    // Capture
    public CaptureSource Source { get; set; } = CaptureSource.Display;
    public string Monitor { get; set; } = "";          // empty = primary monitor, else device name (\\.\DISPLAY2)
    public bool CaptureCursor { get; set; } = true;

    // Replay
    public bool ReplayEnabled { get; set; } = true;
    public int ReplaySeconds { get; set; } = 120;
    public bool ResetBufferAfterClip { get; set; } = false;

    // Output
    public string SaveFolder { get; set; } = DefaultSaveFolder;

    /// <summary>The user's Videos folder (wherever Windows has it, OneDrive included) \ Recorder.</summary>
    public static string DefaultSaveFolder
    {
        get
        {
            string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrEmpty(videos)) videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
            return Path.Combine(videos, "Recorder");
        }
    }
    public bool StartWithWindows { get; set; } = true;
    public bool ClipSound { get; set; } = true;

    // Video
    public int OutputHeight { get; set; } = 0;          // 0 = native height of the captured monitor
    public int Fps { get; set; } = 60;
    public VideoCodec Codec { get; set; } = VideoCodec.H264;
    public EncoderChoice Encoder { get; set; } = EncoderChoice.Auto;
    public VideoQuality Quality { get; set; } = VideoQuality.Balanced;
    public int MaxBitrateMbps { get; set; } = 40;

    // Audio
    public SystemAudioMode SystemAudio { get; set; } = SystemAudioMode.AllApps;
    public bool SystemAudioEnabled { get; set; } = true;
    public bool MicEnabled { get; set; } = false;
    public string MicDevice { get; set; } = "";         // empty = default capture device
    public int MicVolume { get; set; } = 100;
    public bool SeparateAudioTracks { get; set; } = true;
    public int AudioBitrateKbps { get; set; } = 192;

    // Hotkeys
    public string HotkeyRecord { get; set; } = "Alt+F9";
    public string HotkeyClip { get; set; } = "Alt+F10";
    public string HotkeySwitchSource { get; set; } = "";

    // Games: exe file name -> folder name. Entries also force detection of windowed games.
    public List<GameEntry> Games { get; set; } = new();

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, SettingsStore.Options), SettingsStore.Options)!;

    public void Normalize()
    {
        ReplaySeconds = Math.Clamp((int)Math.Round(ReplaySeconds / 5.0) * 5, 5, 600);
        Fps = Fps is 30 or 60 or 90 or 120 or 144 ? Fps : 60;
        MaxBitrateMbps = Math.Clamp(MaxBitrateMbps, 5, 250);
        MicVolume = Math.Clamp(MicVolume, 0, 200);
        AudioBitrateKbps = Math.Clamp(AudioBitrateKbps, 96, 320);
        if (OutputHeight != 0 && OutputHeight is not (720 or 1080 or 1440 or 2160)) OutputHeight = 0;
        if (string.IsNullOrWhiteSpace(SaveFolder)) SaveFolder = DefaultSaveFolder;
        Games ??= new();
    }

    /// <summary>Settings that require the capture/encode pipeline to be rebuilt.</summary>
    public string PipelineKey() =>
        $"{Monitor}|{CaptureCursor}|{OutputHeight}|{Fps}|{Codec}|{Encoder}|{Quality}|{MaxBitrateMbps}|{SystemAudio}|{SystemAudioEnabled}|{MicEnabled}|{MicDevice}|{SeparateAudioTracks}|{AudioBitrateKbps}";
}

public static class SettingsStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,
    };

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Recorder");
    public static string FilePath => Path.Combine(Dir, "settings.json");
    public static bool FirstRun { get; private set; }

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Options) ?? new Settings();
                s.Normalize();
                return s;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Settings file unreadable, using defaults", ex);
            try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
        }
        FirstRun = true;
        var d = new Settings();
        d.Normalize();
        Save(d);
        return d;
    }

    public static void Save(Settings s)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, Options));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception ex) { Log.Error("Saving settings failed", ex); }
    }
}
