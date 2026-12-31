using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Recorder.Core;
using Recorder.Media;
using Recorder.Output;
using Recorder.UI;
using Recorder.Util;

namespace Recorder;

public interface IAppController
{
    Engine Engine { get; }
    void Apply(Settings settings);
    IReadOnlyDictionary<string, string?> HotkeyErrors { get; }
    void SuspendHotkeys(bool suspend);
    void Notify(string message, bool isError);
}

public static class App
{
    public static int Run(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\Recorder.SingleInstance" + RecorderApp.InstanceSuffix, out bool created);
        if (!created)
        {
            // Already running: ask that instance to show its window.
            try { using var evt = EventWaitHandle.OpenExisting(RecorderApp.ShowEventName); evt.Set(); } catch { }
            return 0;
        }
        try
        {
            var app = new RecorderApp(args.Contains("--tray"));
            return app.Run();
        }
        catch (Exception ex)
        {
            Log.Error("Fatal startup error", ex);
            Log.Flush();
            throw;
        }
    }
}

public sealed class RecorderApp : Application, IAppController
{
    /// <summary>A development build may run next to the installed copy.</summary>
    public static readonly string InstanceSuffix = StartupRegistration.IsDevBuild ? ".Dev" : "";
    public static readonly string ShowEventName = @"Local\Recorder.Show" + InstanceSuffix;
    private readonly bool _startedFromLogin;
    private Engine _engine = null!;
    private TrayIcon? _tray;
    private HotkeyManager? _hotkeys;
    private MainWindow? _window;
    private EventWaitHandle? _showEvent;
    private Dictionary<string, string?> _hotkeyErrors = new();

    public Engine Engine => _engine;
    public IReadOnlyDictionary<string, string?> HotkeyErrors => _hotkeyErrors;

    public RecorderApp(bool startedFromLogin)
    {
        _startedFromLogin = startedFromLogin;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Recorder;component/UI/Theme.xaml") });
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) => { Log.Error("UI error", ex.Exception); ex.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => { if (ex.ExceptionObject is Exception x) Log.Error("Fatal error", x); Log.Flush(); };
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Error("Background task error", ex.Exception); ex.SetObserved(); };

        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
        Log.Info($"Recorder starting ({Environment.ProcessPath})");

        try { FF.Init(); }
        catch (Exception ex)
        {
            Log.Error("FFmpeg failed to load", ex);
            MessageBox.Show("FFmpeg libraries are missing next to Recorder.exe.", "Recorder", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        var settings = SettingsStore.Load();
        Task.Run(RecordingJournal.RecoverAll);
        StartupRegistration.Apply(settings.StartWithWindows);
        Task.Run(StartMenuShortcut.Ensure);

        _engine = new Engine(settings);
        _engine.Notify += (msg, err) => Dispatcher.BeginInvoke(() => Notify(msg, err));
        _engine.StateChanged += () => Dispatcher.BeginInvoke(() => _tray?.Update());
        _engine.ClipSaved += path => Dispatcher.BeginInvoke(() => _window?.ClipsPage.OnClipSaved(path));
        _engine.Start();

        _hotkeys = new HotkeyManager();
        RegisterHotkeys(settings);

        _tray = new TrayIcon(this);
        _tray.Update();

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var watcher = new Thread(() =>
        {
            while (_showEvent.WaitOne())
                Dispatcher.BeginInvoke(() => ShowWindow("Clips"));
        }) { IsBackground = true, Name = "show-event" };
        watcher.Start();

        if (!_startedFromLogin) ShowWindow(SettingsStore.FirstRun ? "General" : "Clips");
    }

    public void ShowWindow(string page)
    {
        if (_window == null)
        {
            _window = new MainWindow(this);
            _window.Closed += (_, _) => { _window = null; GC.Collect(); };
            _window.Show();
        }
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.ShowPage(page);
        _window.Activate();
    }

    public void Apply(Settings settings)
    {
        var prev = _engine.Settings;
        _engine.ApplySettings(settings);
        if (prev.StartWithWindows != settings.StartWithWindows) StartupRegistration.Apply(settings.StartWithWindows);
        if (prev.HotkeyRecord != settings.HotkeyRecord || prev.HotkeyClip != settings.HotkeyClip || prev.HotkeySwitchSource != settings.HotkeySwitchSource)
            RegisterHotkeys(settings);
        _tray?.Update();
    }

    /// <summary>Settings changed from outside the window (tray menu).</summary>
    public void ApplyFromTray(Settings settings)
    {
        Apply(settings);
        _window?.ReloadSettings();
    }

    private void RegisterHotkeys(Settings s)
    {
        if (_hotkeys == null) return;
        _hotkeyErrors = _hotkeys.Register(new Dictionary<string, (string, Action)>
        {
            ["Record"] = (s.HotkeyRecord, () => _engine.ToggleRecording()),
            ["Clip"] = (s.HotkeyClip, () => _engine.SaveClip()),
            ["Switch"] = (s.HotkeySwitchSource, () =>
            {
                var cur = _engine.Settings;
                cur.Source = cur.Source == CaptureSource.Display ? CaptureSource.GameWindow : CaptureSource.Display;
                ApplyFromTray(cur);
            }),
        });
        foreach (var kv in _hotkeyErrors.Where(k => k.Value != null)) Log.Warn($"Hotkey {kv.Key}: {kv.Value}");
    }

    public void SuspendHotkeys(bool suspend) => _hotkeys?.Suspend(suspend);

    public void Notify(string message, bool isError)
    {
        Log.Info($"Notice: {message}");
        if (isError) _tray?.Balloon(message, true);
    }

    public void ExitApp()
    {
        _tray?.Dispose();
        _tray = null;
        _window?.Close();
        _hotkeys?.Dispose();
        _engine.Dispose();
        Log.Info("Recorder exited");
        Log.Flush();
        Shutdown(0);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Logging off or shutting down: finish any recording so it isn't left for recovery.
        Log.Info("Windows session ending");
        _engine.Dispose();
        Log.Flush();
        base.OnSessionEnding(e);
    }
}

/// <summary>Start menu entry, which is what makes the app show up in Windows search.</summary>
public static class StartMenuShortcut
{
    public static void Ensure()
    {
        if (StartupRegistration.IsDevBuild) return;
        try
        {
            string target = Environment.ProcessPath!;
            string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Recorder.lnk");
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic sc = shell.CreateShortcut(lnk);
            if (File.Exists(lnk) && string.Equals((string)sc.TargetPath, target, StringComparison.OrdinalIgnoreCase)) return;
            sc.TargetPath = target;
            sc.WorkingDirectory = Path.GetDirectoryName(target);
            sc.IconLocation = target + ",0";
            sc.Description = "Instant replay, recording and clip editing";
            sc.Save();
            Log.Info($"Start menu shortcut created: {lnk}");
        }
        catch (Exception ex) { Log.Warn($"Start menu shortcut not created: {ex.Message}"); }
    }
}

public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Recorder";

    /// <summary>Running from the build output: don't point Windows at a throwaway build.</summary>
    public static bool IsDevBuild =>
        Environment.ProcessPath?.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase) == true ||
        Environment.ProcessPath?.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase) == true;

    public static void Apply(bool enable)
    {
        if (IsDevBuild) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (enable)
            {
                string cmd = $"\"{Environment.ProcessPath}\" --tray";
                if (key.GetValue(ValueName) as string != cmd) key.SetValue(ValueName, cmd);
            }
            else if (key.GetValue(ValueName) != null) key.DeleteValue(ValueName, false);
        }
        catch (Exception ex) { Log.Warn($"Start with Windows not updated: {ex.Message}"); }
    }
}

public static class Shell
{
    public static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn($"Opening folder failed: {ex.Message}"); }
    }

    public static void RevealFile(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn($"Opening folder failed: {ex.Message}"); }
    }

    public static void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn($"Opening file failed: {ex.Message}"); }
    }

    /// <summary>Send a file to the Recycle Bin rather than deleting it outright.</summary>
    public static void Recycle(string path) =>
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
}
