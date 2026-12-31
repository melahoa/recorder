using System.Collections.Concurrent;
using System.Text.Json;
using Recorder.Media;
using Recorder.Util;

namespace Recorder.Output;

public static class OutputPaths
{
    private static readonly HashSet<char> Invalid = new(Path.GetInvalidFileNameChars());

    public static string Sanitize(string name)
    {
        var chars = name.Where(c => !Invalid.Contains(c) && c >= 32).ToArray();
        string s = new string(chars).Trim().TrimEnd('.');
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        if (s.Length > 80) s = s[..80].Trim();
        return s.Length == 0 ? "Desktop" : s;
    }

    public static string NewFilePath(string saveFolder, string game, DateTime when)
    {
        string folderName = Sanitize(game);
        string dir = Path.Combine(saveFolder, folderName);
        Directory.CreateDirectory(dir);
        string baseName = $"{folderName} {when:yyyy.MM.dd - HH.mm.ss}";
        string path = Path.Combine(dir, baseName + ".mp4");
        for (int i = 2; File.Exists(path) || File.Exists(path + ".part"); i++)
            path = Path.Combine(dir, $"{baseName} ({i}).mp4");
        return path;
    }

    public static string UniqueSibling(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string p = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(p)) return p;
        }
    }
}

/// <summary>Tracks in-progress recordings so an interrupted one is finalized on the next start.</summary>
public static class RecordingJournal
{
    private sealed record Entry(string Part, string Final);
    private static readonly object Gate = new();
    private static string FilePath => Path.Combine(SettingsStore.Dir, "recordings.journal.json");

    private static List<Entry> Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(FilePath)) ?? new() : new(); }
        catch { return new(); }
    }

    private static void Save(List<Entry> list)
    {
        try
        {
            Directory.CreateDirectory(SettingsStore.Dir);
            File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(list));
            File.Move(FilePath + ".tmp", FilePath, true);
        }
        catch (Exception ex) { Log.Warn($"Recording journal not saved: {ex.Message}"); }
    }

    public static void Add(string part, string final) { lock (Gate) { var l = Load(); l.Add(new Entry(part, final)); Save(l); } }
    public static void Remove(string part) { lock (Gate) { var l = Load(); l.RemoveAll(e => e.Part == part); Save(l); } }

    /// <summary>Finalize recordings left over from a crash or power loss.</summary>
    public static void RecoverAll()
    {
        List<Entry> entries;
        lock (Gate) entries = Load();
        foreach (var e in entries)
        {
            try
            {
                if (File.Exists(e.Part))
                {
                    Log.Info($"Recovering interrupted recording {e.Part}");
                    Finalize(e.Part, OutputPaths.UniqueSibling(e.Final));
                }
            }
            catch (Exception ex) { Log.Error($"Recovery of {e.Part} failed", ex); }
            Remove(e.Part);
        }
    }

    /// <summary>Turn a fragmented .part file into a standard MP4. If that fails the fragmented
    /// file is kept as the result, since it is a valid MP4 on its own.</summary>
    public static void Finalize(string part, string final)
    {
        string tmp = final + ".remux";
        try
        {
            long size = new FileInfo(part).Length;
            var drive = new DriveInfo(Path.GetPathRoot(final)!);
            if (drive.AvailableFreeSpace < size + 512L * 1024 * 1024)
            {
                Log.Warn("Not enough free space to convert the recording; keeping the fragmented file");
                File.Move(part, final);
                return;
            }
            Mp4Muxer.Remux(part, tmp, faststart: false);
            File.Move(tmp, final);
            File.Delete(part);
        }
        catch (Exception ex)
        {
            Log.Warn($"Converting {Path.GetFileName(part)} failed ({ex.Message}); keeping the fragmented file");
            try { File.Delete(tmp); } catch { }
            if (File.Exists(part)) File.Move(part, final);
        }
    }
}

/// <summary>A recording in progress. Packets are queued and written on a dedicated thread so a
/// slow disk never stalls capture or encoding.</summary>
public sealed class RecordingSession
{
    private readonly BlockingCollection<Packet> _queue = new();
    private readonly Thread _thread;
    private readonly string _saveFolder;
    private readonly Func<string> _gameName;
    private long _queuedBytes;
    private volatile bool _stopRequested;
    private long _endUs = long.MaxValue;
    private readonly List<Task> _finalizers = new();
    private string? _stopReason;

    public DateTime Started { get; } = DateTime.Now;
    public string? CurrentPath { get; private set; }
    public List<string> Files { get; } = new();
    public event Action<RecordingSession, string?>? Finished;   // reason (null = stopped by user)
    public bool IsRunning => _thread.IsAlive;
    public long BytesWritten { get; private set; }

    public RecordingSession(string saveFolder, Func<string> gameName)
    {
        _saveFolder = saveFolder;
        _gameName = gameName;
        _thread = new Thread(Run) { IsBackground = true, Name = "recording-writer", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public bool StopRequested => _stopRequested;

    /// <summary>End the recording at this session time. The encoder runs a few hundred ms behind, so
    /// the last frames are still on their way when the key is pressed.</summary>
    public void StopAt(long endUs) => Volatile.Write(ref _endUs, endUs);

    public void Enqueue(Packet p)
    {
        if (_stopRequested || _queue.IsAddingCompleted) return;
        long end = Volatile.Read(ref _endUs);
        if (p.IsVideo && p.DtsUs >= end) { Stop(); return; }   // all frames before the end are in
        if (!p.IsVideo && p.TimeUs >= end) return;
        long q = Interlocked.Add(ref _queuedBytes, p.Size);
        if (q > 768L * 1024 * 1024)
        {
            Stop("Disk can't keep up; recording stopped");
            return;
        }
        try { _queue.Add(p.AddRef()); }
        catch (InvalidOperationException) { Interlocked.Add(ref _queuedBytes, -p.Size); }
    }

    public void Stop(string? reason = null)
    {
        if (_stopRequested) return;
        _stopRequested = true;
        _stopReason = reason;
        _queue.CompleteAdding();
    }

    private void Run()
    {
        Mp4Muxer? mux = null;
        string? part = null;
        StreamSet? set = null;
        long lastSpaceCheck = 0;
        int segment = 1;
        var early = new Queue<Packet>();   // audio that arrived before the first video frame it belongs with
        try
        {
            foreach (var p in _queue.GetConsumingEnumerable())
            {
                try
                {
                    Interlocked.Add(ref _queuedBytes, -p.Size);
                    if (mux != null && p.Set != set)
                    {
                        // Encoder was rebuilt (device lost, driver reset): close this file, continue in a new one.
                        Log.Warn("Recording continues in a new file after a pipeline restart");
                        // Converting a long recording takes a while; don't hold up the new file for it.
                        CloseFile(mux);
                        string done = part!;
                        _finalizers.Add(Task.Run(() => FinalizeFile(done)));
                        mux = null;
                        segment++;
                    }
                    if (mux == null)
                    {
                        if (!p.IsVideo)
                        {
                            early.Enqueue(p.AddRef());
                            while (p.TimeUs - early.Peek().TimeUs > 5_000_000) early.Dequeue().Release();
                            continue;
                        }
                        if (!p.Key) continue;
                        set = p.Set;
                        string final = OutputPaths.NewFilePath(_saveFolder, _gameName(), segment == 1 ? Started : DateTime.Now);
                        part = final + ".part";
                        CurrentPath = final;
                        RecordingJournal.Add(part, final);
                        mux = new Mp4Muxer(part, set, fragmented: true, faststart: false);
                        Log.Info($"Recording to {final}");
                    }
                    mux.Write(p);
                    while (early.TryDequeue(out var a))
                    {
                        if (a.Set == set) mux.Write(a);   // the muxer drops what precedes the first frame
                        a.Release();
                    }
                    BytesWritten = mux.BytesWritten;

                    long now = Environment.TickCount64;
                    if (now - lastSpaceCheck > 5000)
                    {
                        lastSpaceCheck = now;
                        var drive = new DriveInfo(Path.GetPathRoot(part!)!);
                        if (drive.AvailableFreeSpace < 2L * 1024 * 1024 * 1024)
                            Stop("Drive is almost full; recording stopped");
                    }
                }
                finally { p.Release(); }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Recording writer failed", ex);
            _stopReason ??= "Recording failed: " + ex.Message;
            _queue.CompleteAdding();
            foreach (var p in _queue.GetConsumingEnumerable()) p.Release();
        }
        Packet.ReleaseAll(early);
        if (mux != null) { CloseFile(mux); FinalizeFile(part!); }
        try { Task.WaitAll(_finalizers.ToArray()); } catch (Exception ex) { Log.Error("Finalizing a recording failed", ex); }
        Finished?.Invoke(this, _stopReason);
    }

    private static void CloseFile(Mp4Muxer mux)
    {
        try { mux.Close(); }
        catch (Exception ex) { Log.Warn($"Closing recording failed: {ex.Message}"); }
        mux.Dispose();
    }

    private void FinalizeFile(string part)
    {
        string final = part[..^".part".Length];
        RecordingJournal.Finalize(part, final);
        RecordingJournal.Remove(part);
        lock (Files) Files.Add(final);
        Log.Info($"Recording saved: {final}");
    }
}
