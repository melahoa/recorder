using System.Collections.Concurrent;
using System.Diagnostics;
using Recorder.Platform;
using Recorder.Util;

namespace Recorder.Games;

public sealed record GameInfo(string Name, string Exe, string ExePath, uint Pid, IntPtr Hwnd);

/// <summary>Finds the game being played by looking at the foreground window: fullscreen or
/// borderless windows count, as do exes listed in settings. Uses only window queries and a
/// handle-free process name lookup; never opens, reads or injects into the game process.</summary>
public sealed class GameDetector : IDisposable
{
    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "searchhost.exe", "searchapp.exe", "startmenuexperiencehost.exe", "shellexperiencehost.exe",
        "applicationframehost.exe", "textinputhost.exe", "lockapp.exe", "systemsettings.exe", "taskmgr.exe",
        "chrome.exe", "msedge.exe", "firefox.exe", "opera.exe", "brave.exe", "vivaldi.exe", "arc.exe", "zen.exe",
        "vlc.exe", "mpc-hc64.exe", "mpc-hc.exe", "mpc-be64.exe", "potplayermini64.exe", "potplayer64.exe", "wmplayer.exe",
        "video.ui.exe", "microsoft.media.player.exe", "mpv.exe", "photos.exe", "microsoft.photos.exe",
        "discord.exe", "spotify.exe", "steam.exe", "steamwebhelper.exe", "epicgameslauncher.exe", "riotclientservices.exe",
        "riotclientux.exe", "battle.net.exe", "obs64.exe", "devenv.exe", "code.exe", "windowsterminal.exe",
        "powerpnt.exe", "winword.exe", "excel.exe", "mstsc.exe", "parsecd.exe", "nvidia overlay.exe", "nvcontainer.exe",
        "medal.exe", "recorder.exe", "rider64.exe", "unity.exe", "unrealeditor.exe", "blender.exe", "robloxstudiobeta.exe",
        "screenclippinghost.exe", "snippingtool.exe", "pickerhost.exe", "sharex.exe", "lightshot.exe", "claude.exe",
    };

    private static readonly string[] GenericProductNames =
    {
        "unreal", "unity", "bootstrappackagedgame", "microsoft", "windows", "java", "launcher", "client", "game", "application", "shipping",
    };

    private readonly Func<Settings> _settings;
    private readonly Timer _timer;
    private readonly ConcurrentDictionary<string, string> _nameCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private const int ConfirmPolls = 3;          // a new game must stay in front this many seconds
    private static readonly string WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
    private GameInfo? _current;
    private GameInfo? _previous;                 // still-open game that the current one replaced
    private GameInfo? _candidate;
    private int _candidatePolls;
    private GameInfo? _last;
    private DateTime _lastSeen;
    private readonly uint _selfPid = (uint)Environment.ProcessId;

    public event Action<GameInfo?>? CurrentChanged;

    public GameDetector(Func<Settings> settings)
    {
        _settings = settings;
        _timer = new Timer(_ => Poll(), null, 0, 1000);
    }

    public GameInfo? Current { get { lock (_gate) return _current; } }

    /// <summary>Folder name for a clip: the current game, else a game seen within the clip window, else Desktop.</summary>
    public string NameForClip(int windowSeconds)
    {
        lock (_gate)
        {
            if (_current != null) return _current.Name;
            if (_last != null && DateTime.UtcNow - _lastSeen < TimeSpan.FromSeconds(windowSeconds)) return _last.Name;
            return "Desktop";
        }
    }

    /// <summary>The foreground app right now, for the "Add current" button in settings.</summary>
    public GameInfo? Foreground()
    {
        IntPtr hwnd = Native.GetForegroundWindow();
        return hwnd == IntPtr.Zero ? null : Describe(hwnd);
    }

    public void Forget(string exe) => _nameCache.Clear();

    private void Poll()
    {
        try
        {
            GameInfo? changed = null;
            bool fire = false;
            var fg = Native.GetForegroundWindow();
            GameInfo? candidate = fg != IntPtr.Zero ? Classify(fg) : null;
            bool listed = candidate != null && IsListed(candidate.Exe);
            lock (_gate)
            {
                // Something fullscreen has to stay in front for a few seconds before it counts, so
                // a screenshot overlay or a video popping up never takes over from the real game.
                if (candidate == null || candidate.Hwnd == _current?.Hwnd) { _candidate = null; _candidatePolls = 0; }
                else if (_candidate?.Hwnd == candidate.Hwnd) _candidatePolls++;
                else { _candidate = candidate; _candidatePolls = 1; }

                if (_candidate != null && (listed || _candidatePolls >= ConfirmPolls))
                {
                    if (_current != null && Native.IsWindow(_current.Hwnd)) _previous = _current;
                    _current = changed = _candidate;
                    _candidate = null;
                    _candidatePolls = 0;
                    fire = true;
                }
                else if (_current != null && !Native.IsWindow(_current.Hwnd))
                {
                    // Fall back to the game that was running before, if it's still open.
                    _current = changed = _previous != null && Native.IsWindow(_previous.Hwnd) ? _previous : null;
                    _previous = null;
                    fire = true;
                }
                if (_current != null) { _last = _current; _lastSeen = DateTime.UtcNow; }
            }
            if (fire)
            {
                Log.Info(changed != null ? $"Game detected: {changed.Name} ({changed.Exe})" : "Game closed");
                CurrentChanged?.Invoke(changed);
            }
        }
        catch (Exception ex) { Log.Warn($"Game detection: {ex.Message}"); }
    }

    private GameInfo? Classify(IntPtr hwnd)
    {
        if (hwnd == Native.GetShellWindow() || hwnd == Native.GetDesktopWindow()) return null;
        string cls = Native.WindowClass(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return null;

        var info = Describe(hwnd);
        if (info == null || info.Pid == _selfPid) return null;

        if (IsListed(info.Exe)) return info;
        if (NotGames.Contains(info.Exe)) return null;
        if (info.ExePath.StartsWith(WindowsDir, StringComparison.OrdinalIgnoreCase)) return null;   // part of Windows
        return IsFullscreen(hwnd) ? info : null;
    }

    private bool IsListed(string exe) =>
        _settings().Games.Any(g => string.Equals(g.Exe, exe, StringComparison.OrdinalIgnoreCase));

    private static bool IsFullscreen(IntPtr hwnd)
    {
        if (!Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return false;
        if (!Native.GetWindowRect(hwnd, out var r)) return false;
        IntPtr mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        if (!Native.TryGetMonitorInfo(mon, out var mi)) return false;
        var m = mi.rcMonitor;
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    private GameInfo? Describe(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return null;
        string? path = Native.GetProcessImagePath(pid);
        if (string.IsNullOrEmpty(path)) return null;
        string exe = Path.GetFileName(path);
        string name = ResolveName(path, exe, hwnd);
        return new GameInfo(name, exe, path, pid, hwnd);
    }

    private string ResolveName(string path, string exe, IntPtr hwnd)
    {
        var entry = _settings().Games.FirstOrDefault(g => string.Equals(g.Exe, exe, StringComparison.OrdinalIgnoreCase));
        if (entry != null && !string.IsNullOrWhiteSpace(entry.Name)) return entry.Name.Trim();
        return _nameCache.GetOrAdd(path, _ => GuessName(path, exe, hwnd));
    }

    private static string GuessName(string path, string exe, IntPtr hwnd)
    {
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(path);
            foreach (var candidate in new[] { vi.ProductName, vi.FileDescription })
            {
                string c = (candidate ?? "").Replace("®", "").Replace("™", "").Trim();
                if (c.Length is < 2 or > 60) continue;
                string lower = c.ToLowerInvariant();
                if (GenericProductNames.Any(g => lower == g || lower.StartsWith(g + " ") || lower.Contains("engine"))) continue;
                return c;
            }
        }
        catch { }

        string title = Native.WindowTitle(hwnd).Trim();
        if (title.Length is >= 2 and <= 60) return title;

        string stem = Path.GetFileNameWithoutExtension(exe);
        foreach (var suffix in new[] { "-Win64-Shipping", "-WinGDK-Shipping", "_Win64", "-Win64", "-Shipping", "_x64", "64" })
            if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { stem = stem[..^suffix.Length]; break; }
        return stem;
    }

    public void Dispose() => _timer.Dispose();
}
