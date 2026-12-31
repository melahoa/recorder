using System.Diagnostics;
using Microsoft.Win32;
using Recorder.Audio;
using Recorder.Games;
using Recorder.Media;
using Recorder.Output;
using Recorder.Platform;
using Recorder.Util;

namespace Recorder.Core;

public enum EngineState { Off, Starting, Replay, Recording, Error }

public sealed record EngineStatus(
    EngineState State,
    string Resolution,
    int Fps,
    string Encoder,
    double BufferedSeconds,
    long BufferedBytes,
    TimeSpan RecordingElapsed,
    string? Game,
    string? LastError);

/// <summary>Owns the pipeline, replay buffer, recordings and game detection. A watchdog restarts
/// the pipeline when the GPU is reset, the encoder fails or the video thread stalls.</summary>
public sealed class Engine : IDisposable
{
    private readonly object _gate = new();
    private Settings _settings;
    private readonly ReplayBuffer _replay;
    private readonly GameDetector _games;
    private readonly Timer _watchdog;
    private CapturePipeline? _pipeline;
    private CapturePipeline? _orphan;         // failed pipeline whose audio and timeline the next one continues
    private RecordingSession? _recording;
    private RecordingSession? _draining;      // stopped, still waiting for its last frames from the encoder
    private string? _recordingGame;
    private int _generation;
    private int _restartFailures;
    private long _nextStartAttempt;
    private long _pipelineStartedAt;
    private int _rapidFaults;
    private EngineStatus? _lastStatus;
    private bool _pendingRestart;
    private string? _lastError;
    private bool _disposed;

    public event Action<string, bool>? Notify;            // message, isError
    public event Action<string>? ClipSaved;
    public event Action? StateChanged;

    public Engine(Settings settings)
    {
        _settings = settings.Clone();
        _replay = new ReplayBuffer(_settings.ReplaySeconds);
        _games = new GameDetector(() => _settings);
        _games.CurrentChanged += OnGameChanged;
        _watchdog = new Timer(_ => Watchdog(), null, 1000, 1000);
        try
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        }
        catch { }
    }

    public Settings Settings { get { lock (_gate) return _settings.Clone(); } }
    public GameDetector Games => _games;
    public bool IsRecording { get { lock (_gate) return _recording != null; } }

    // ---------------------------------------------------------------- lifecycle

    public void Start()
    {
        lock (_gate)
        {
            if (_settings.ReplayEnabled) StartPipelineLocked();
        }
        Changed();
    }

    private bool WantPipelineLocked() => _settings.ReplayEnabled || _recording != null;

    private void StartPipelineLocked()
    {
        if (_pipeline != null || _disposed) return;
        try
        {
            IntPtr hMon = ResolveMonitor(_settings.Monitor);
            var game = _games.Current;
            var target = TargetFor(game, hMon);
            int gen = ++_generation;
            var p = new CapturePipeline(gen, _settings, hMon, target, game?.Pid ?? 0, OnPacket, _orphan);
            p.TargetLost += OnTargetLost;
            p.Start(_orphan);
            _orphan = null;
            _pipeline = p;
            _pipelineStartedAt = Environment.TickCount64;
            _restartFailures = 0;
            _lastError = null;
            Log.Info($"Pipeline {gen} started: {p.Width}x{p.Height} {p.Fps} fps, {p.EncoderName}, {p.Streams.Streams.Length - 1} audio track(s){(p.ContinuesPrevious ? ", replay buffer kept" : "")}");
        }
        catch (Exception ex)
        {
            _restartFailures++;
            _lastError = ex.Message;
            _nextStartAttempt = Environment.TickCount64 + Math.Min(1000L << Math.Min(_restartFailures, 4), 15000);
            Log.Error("Pipeline start failed", ex);
            if (_restartFailures == 1) Notify?.Invoke("Capture couldn't start: " + ex.Message, true);
            if (_restartFailures == 8) DropOrphanLocked();   // not coming back soon: stop buffering audio on its own
        }
    }

    /// <summary>Self-test hook: behave as if the encoder had just failed.</summary>
    internal void SimulateFault() { lock (_gate) if (_pipeline != null) _pipeline.Fault = new InvalidOperationException("simulated"); }

    private void DropOrphanLocked()
    {
        if (_orphan == null) return;
        _orphan.Dispose();
        _orphan = null;
        _replay.Clear();
    }

    /// <summary>Replace a failed pipeline, keeping the replay buffer, audio and any recording going.</summary>
    private void RecoverPipelineLocked(string reason)
    {
        var old = _pipeline!;
        Log.Warn($"Recovering pipeline: {reason} (last stage: {old.Stage})");
        _pipeline = null;
        old.TargetLost -= OnTargetLost;
        old.StopVideo();
        _orphan = old;

        // If replacements keep failing right away, back off instead of hammering a busy driver.
        long now = Environment.TickCount64;
        _rapidFaults = now - _pipelineStartedAt < 15_000 ? _rapidFaults + 1 : 0;
        if (_rapidFaults >= 2)
        {
            _nextStartAttempt = now + Math.Min(1000L << Math.Min(_rapidFaults - 1, 4), 10_000);
            if (_rapidFaults == 3) Notify?.Invoke("Capture keeps failing, retrying: " + reason, true);
            return;
        }
        StartPipelineLocked();
    }

    private void StopPipelineLocked()
    {
        DropOrphanLocked();
        var p = _pipeline;
        _pipeline = null;
        if (p == null) return;
        p.TargetLost -= OnTargetLost;
        p.Dispose();
        _replay.Clear();
        Log.Info($"Pipeline {p.Generation} stopped");
    }

    private void RestartPipelineLocked(string reason)
    {
        Log.Warn($"Restarting pipeline: {reason}");
        StopPipelineLocked();
        if (WantPipelineLocked())
        {
            StartPipelineLocked();
            _recording?.Let(_ => _pipeline?.RequestKeyframe());
        }
    }

    private void Watchdog()
    {
        bool changed = false;
        lock (_gate)
        {
            if (_disposed) return;
            var p = _pipeline;
            if (p != null)
            {
                string? problem = null;
                if (p.Fault != null) problem = "video error: " + p.Fault.Message;
                else if (Environment.TickCount64 - p.VideoHeartbeat > 8000) problem = "video stalled";
                else if (p.GpuRemoved) problem = "GPU device was reset";
                if (problem != null)
                {
                    _lastError = problem;
                    RecoverPipelineLocked(problem);
                    changed = true;
                }
            }
            else if (WantPipelineLocked() && Environment.TickCount64 >= _nextStartAttempt)
            {
                StartPipelineLocked();
                if (_recording != null) _pipeline?.RequestKeyframe();
                changed = true;
            }
        }
        if (changed) Changed();
    }

    // ---------------------------------------------------------------- packets

    private void OnPacket(Packet p)
    {
        try
        {
            if (_settings.ReplayEnabled) _replay.Add(p.AddRef());
            Volatile.Read(ref _recording)?.Enqueue(p);
            Volatile.Read(ref _draining)?.Enqueue(p);
        }
        finally { p.Release(); }
    }

    // ---------------------------------------------------------------- clips

    public void SaveClip()
    {
        long pressed = Stopwatch.GetTimestamp();   // before anything that can wait
        CapturePipeline? p;
        Settings s;
        lock (_gate) { p = _pipeline ?? _orphan; s = _settings; }
        if (p == null || !s.ReplayEnabled)
        {
            Notify?.Invoke(s.ReplayEnabled ? "Replay buffer isn't running" : "Replay buffer is off", true);
            return;
        }
        long endUs = ToSessionUs(p, pressed);
        string game = _games.NameForClip(s.ReplaySeconds);
        DateTime when = DateTime.Now;

        // "Reset buffer after clip": this clip starts where the previous one ended, and the next
        // one starts at this key press. Taken now so rapid presses never overlap.
        long floorUs = s.ResetBufferAfterClip ? _replay.Floor : long.MinValue;
        if (s.ResetBufferAfterClip) _replay.SetFloor(endUs);

        Task.Run(async () =>
        {
            // The encoder runs behind real time, more so when the GPU is busy: wait until the frames
            // up to the key press have arrived, then a moment more for the audio mixer.
            for (int i = 0; i < 60 && _replay.NewestVideoUs < endUs; i++) await Task.Delay(50);
            await Task.Delay(120);
            var packets = _replay.Snapshot(s.ReplaySeconds, endUs, floorUs, out long startUs);
            try
            {
                if (packets.Count == 0)
                {
                    Notify?.Invoke(floorUs != long.MinValue ? "Nothing new since the last clip" : "Nothing buffered yet", true);
                    return;
                }
                var set = packets[0].Set;
                string path = OutputPaths.NewFilePath(s.SaveFolder, game, when);
                string tmp = path + ".part";
                var sw = Stopwatch.StartNew();
                try
                {
                    Mp4Muxer.WriteFile(tmp, set, packets, faststart: true, startUs: startUs);
                    long lastFrame = packets.Where(x => x.IsVideo && x.TimeUs < endUs).Max(x => x.TimeUs);
                    Mp4EditList.SetVideoDuration(tmp, (lastFrame - startUs) / 1e6 + 1.0 / set.Fps);
                    File.Move(tmp, path);
                }
                catch
                {
                    try { File.Delete(tmp); } catch { }
                    throw;
                }
                double secs = (endUs - startUs) / 1e6;
                Log.Info($"Clip saved: {path} ({secs:F1}s [{startUs / 1e6:F3}-{endUs / 1e6:F3}], {new FileInfo(path).Length / 1048576.0:F1} MB, {sw.ElapsedMilliseconds} ms)");
                if (s.ClipSound) Sounds.Clip();
                ClipSaved?.Invoke(path);
            }
            catch (Exception ex)
            {
                Log.Error("Saving clip failed", ex);
                Notify?.Invoke("Saving clip failed: " + ex.Message, true);
            }
            finally { Packet.ReleaseAll(packets); }
        });
    }

    private static long ToSessionUs(CapturePipeline p, long ticks) => (long)((ticks - p.T0) * 1_000_000.0 / Stopwatch.Frequency);

    // ---------------------------------------------------------------- recording

    public void ToggleRecording()
    {
        if (IsRecording) StopRecording();
        else StartRecording();
    }

    public void StartRecording()
    {
        lock (_gate)
        {
            if (_recording != null) return;
            _recordingGame = _games.Current?.Name;
            var session = new RecordingSession(_settings.SaveFolder, () => _recordingGame ?? _games.Current?.Name ?? "Desktop");
            session.Finished += OnRecordingFinished;
            Volatile.Write(ref _recording, session);
            if (_pipeline == null) StartPipelineLocked();
            _pipeline?.RequestKeyframe();
            Log.Info("Recording started");
        }
        if (_settings.ClipSound) Sounds.RecordStart();
        Changed();
    }

    public void StopRecording()
    {
        long pressed = Stopwatch.GetTimestamp();
        RecordingSession? session;
        lock (_gate)
        {
            session = _recording;
            if (session == null) return;
            if (_pipeline != null)
            {
                session.StopAt(ToSessionUs(_pipeline, pressed));
                Volatile.Write(ref _draining, session);
            }
            else session.Stop();
            Volatile.Write(ref _recording, null);
        }
        Task.Run(async () =>
        {
            for (int i = 0; i < 60 && !session.StopRequested; i++) await Task.Delay(50);
            session.Stop();
            lock (_gate)
            {
                if (_draining == session) Volatile.Write(ref _draining, null);
                if (_recording != null || _disposed) return;
                if (!WantPipelineLocked()) StopPipelineLocked();
                if (_pendingRestart) { _pendingRestart = false; RestartPipelineLocked("settings changed"); }
            }
            Changed();
        });
        if (_settings.ClipSound) Sounds.RecordStop();
        Changed();
    }

    private void OnRecordingFinished(RecordingSession session, string? reason)
    {
        if (reason != null)
        {
            Notify?.Invoke(reason, true);
            lock (_gate)
            {
                if (_recording == session)
                {
                    Volatile.Write(ref _recording, null);
                    if (!WantPipelineLocked()) StopPipelineLocked();
                }
            }
            Changed();
        }
        foreach (var f in session.Files) ClipSaved?.Invoke(f);
    }

    // ---------------------------------------------------------------- targets and games

    private CaptureTarget TargetFor(GameInfo? game, IntPtr hMon)
    {
        if (_settings.Source == CaptureSource.GameWindow && game != null && Native.IsWindow(game.Hwnd))
            return CaptureTarget.Window(game.Hwnd);
        return CaptureTarget.Monitor(hMon);
    }

    private void OnGameChanged(GameInfo? game)
    {
        lock (_gate)
        {
            if (game != null && _recording != null && _recordingGame == null) _recordingGame = game.Name;
            var p = _pipeline;
            if (p == null) return;
            p.SetTarget(TargetFor(game, p.Monitor));

            if (_settings.SystemAudioEnabled && _settings.SystemAudio == SystemAudioMode.GameOnly)
            {
                var current = p.Mixer.SystemSource;
                uint pid = game?.Pid ?? 0;
                bool isSame = pid != 0 ? current is ProcessLoopbackSource pl && pl.ProcessId == pid : current is WasapiSource;
                if (!isSame) p.Mixer.ReplaceSystemSource(pid != 0 ? new ProcessLoopbackSource(pid) : new WasapiSource(true, ""));
            }
        }
        Changed();
    }

    private void OnTargetLost(CaptureTarget lost)
    {
        lock (_gate)
        {
            var p = _pipeline;
            if (p == null || p.Target != lost) return;
            p.SetTarget(CaptureTarget.Monitor(p.Monitor));
        }
    }

    public void SetSource(CaptureSource source)
    {
        var s = Settings;
        s.Source = source;
        ApplySettings(s);
    }

    // ---------------------------------------------------------------- settings

    public void ApplySettings(Settings next)
    {
        next.Normalize();
        lock (_gate)
        {
            var prev = _settings;
            _settings = next.Clone();
            SettingsStore.Save(_settings);
            _replay.SetWindow(_settings.ReplaySeconds);
            if (!_settings.ResetBufferAfterClip) _replay.ClearFloor();

            bool pipelineChanged = prev.PipelineKey() != _settings.PipelineKey();
            if (!_settings.ReplayEnabled && prev.ReplayEnabled) _replay.Clear();

            if (pipelineChanged) DropOrphanLocked();
            if (pipelineChanged && _pipeline != null)
            {
                if (_recording != null) _pendingRestart = true;
                else RestartPipelineLocked("settings changed");
            }
            else if (WantPipelineLocked() && _pipeline == null) StartPipelineLocked();
            else if (!WantPipelineLocked() && _pipeline != null) StopPipelineLocked();

            if (_pipeline != null) _pipeline.SetTarget(TargetFor(_games.Current, _pipeline.Monitor));
        }
        Changed();
    }

    public bool RestartPending { get { lock (_gate) return _pendingRestart; } }

    private static IntPtr ResolveMonitor(string deviceName)
    {
        if (!string.IsNullOrEmpty(deviceName))
            foreach (var m in Displays.List())
                if (string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)) return m.Handle;
        return Native.PrimaryMonitor();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        lock (_gate) { if (_pipeline != null) RestartPipelineLocked("resumed from sleep"); }
        Changed();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Native.ResetDeviceMap();
        lock (_gate)
        {
            var p = _pipeline;
            if (p == null) return;
            // The primary display may now be a different monitor (VR and remote desktop apps do this).
            IntPtr monitor = ResolveMonitor(_settings.Monitor);
            if (!Native.TryGetMonitorInfo(monitor, out var mi)) return;
            bool sizeChanged = _settings.OutputHeight == 0 && (mi.rcMonitor.Height & ~1) != p.Height;
            if (!sizeChanged)
            {
                if (monitor != p.Monitor)
                {
                    Log.Info($"Display changed, now capturing {mi.szDevice}");
                    p.MoveToMonitor(monitor);
                }
                return;
            }
            if (_recording != null) _pendingRestart = true;
            else RestartPipelineLocked("display changed");
        }
        Changed();
    }

    // ---------------------------------------------------------------- status

    public EngineStatus GetStatus()
    {
        // Called by the UI twice a second: never let it freeze while a restart holds the lock.
        var last = _lastStatus;
        if (last == null) Monitor.Enter(_gate);
        else if (!Monitor.TryEnter(_gate, 20)) return last;
        try
        {
            var p = _pipeline;
            EngineState state = _recording != null ? EngineState.Recording
                : p != null ? EngineState.Replay
                : _lastError != null && WantPipelineLocked() ? EngineState.Error
                : EngineState.Off;
            return _lastStatus = new EngineStatus(
                state,
                p != null ? $"{p.Width}×{p.Height}" : "",
                p?.Fps ?? _settings.Fps,
                p?.EncoderName ?? "",
                _replay.SecondsBuffered,
                _replay.Bytes,
                _recording != null ? DateTime.Now - _recording.Started : TimeSpan.Zero,
                _games.Current?.Name,
                _lastError);
        }
        finally { Monitor.Exit(_gate); }
    }

    private void Changed() => StateChanged?.Invoke();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        }
        catch { }
        _watchdog.Dispose();
        _games.Dispose();
        RecordingSession? rec;
        lock (_gate)
        {
            rec = _recording;
            Volatile.Write(ref _recording, null);
            rec?.Stop();
            _draining?.Stop();
            rec ??= _draining;
            StopPipelineLocked();
        }
        // Let the writer finish so the recording is finalized rather than left for recovery.
        if (rec != null)
            for (int i = 0; i < 600 && rec.IsRunning; i++) Thread.Sleep(100);
    }
}

internal static class ObjectExtensions
{
    public static void Let<T>(this T? value, Action<T> action) where T : class { if (value != null) action(value); }
}
