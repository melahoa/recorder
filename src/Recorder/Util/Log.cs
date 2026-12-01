using System.Collections.Concurrent;
using System.Text;

namespace Recorder.Util;

/// <summary>Small file logger with a rolling file per day and an in-memory tail for the Log tab.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly LinkedList<string> Tail = new();
    private const int TailMax = 500;
    private static StreamWriter? _writer;
    private static string _dir = "";
    private static DateOnly _day;
    public static bool EchoToConsole { get; set; }

    public static string Directory => _dir;

    public static void Init(string dir)
    {
        _dir = dir;
        System.IO.Directory.CreateDirectory(dir);
        Prune();
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg) => Write("ERROR", msg);
    public static void Error(string msg, Exception ex) => Write("ERROR", $"{msg}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");

    public static string[] GetTail()
    {
        lock (Gate) return Tail.ToArray();
    }

    private static void Write(string level, string msg)
    {
        var now = DateTime.Now;
        string line = $"{now:HH:mm:ss.fff} {level,-5} [{Environment.CurrentManagedThreadId,2}] {msg}";
        lock (Gate)
        {
            Tail.AddLast(line);
            while (Tail.Count > TailMax) Tail.RemoveFirst();
            if (EchoToConsole) Console.WriteLine(line);
            if (_dir.Length == 0) return;
            try
            {
                var day = DateOnly.FromDateTime(now);
                if (_writer == null || day != _day)
                {
                    _writer?.Dispose();
                    _day = day;
                    var fs = new FileStream(Path.Combine(_dir, $"recorder-{now:yyyyMMdd}.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
                }
                _writer.WriteLine(line);
            }
            catch { /* logging must never throw */ }
        }
    }

    private static void Prune()
    {
        try
        {
            foreach (var f in new DirectoryInfo(_dir).GetFiles("recorder-*.log"))
                if (f.LastWriteTime < DateTime.Now.AddDays(-14)) f.Delete();
        }
        catch { }
    }

    public static void Flush()
    {
        lock (Gate) _writer?.Flush();
    }
}
