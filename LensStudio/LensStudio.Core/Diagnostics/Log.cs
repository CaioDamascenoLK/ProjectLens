using System.Collections.Concurrent;

namespace LensStudio.Core.Diagnostics;

public enum LogLevel { Debug, Info, Warn, Error }

public sealed record LogEntry(DateTime Time, LogLevel Level, string Source, string Message)
{
    public override string ToString() => $"{Time:HH:mm:ss.fff} [{Level,-5}] {Source}: {Message}";
}

/// <summary>Log thread-safe: arquivo rotativo diario + buffer em memoria para a tela de diagnostico.</summary>
public static class Log
{
    private static readonly ConcurrentQueue<LogEntry> Recent = new();
    private static readonly object FileLock = new();
    private static string? _dir;

    public static event Action<LogEntry>? EntryAdded;
    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;

    public static void Init(string directory)
    {
        Directory.CreateDirectory(directory);
        _dir = directory;
        // Mantem somente os 10 arquivos mais recentes.
        foreach (var old in Directory.GetFiles(directory, "lens-*.log").OrderByDescending(f => f).Skip(10))
        {
            try { File.Delete(old); } catch { /* ignorado */ }
        }
    }

    public static string? Directory_ => _dir;

    public static IReadOnlyList<LogEntry> Snapshot() => Recent.ToArray();

    public static void D(string src, string msg) => Write(LogLevel.Debug, src, msg);
    public static void I(string src, string msg) => Write(LogLevel.Info, src, msg);
    public static void W(string src, string msg) => Write(LogLevel.Warn, src, msg);
    public static void E(string src, string msg, Exception? e = null) =>
        Write(LogLevel.Error, src, e == null ? msg : $"{msg}: {e.GetType().Name}: {e.Message}");

    private static void Write(LogLevel level, string src, string msg)
    {
        if (level < MinimumLevel) return;
        var entry = new LogEntry(DateTime.Now, level, src, msg);
        Recent.Enqueue(entry);
        while (Recent.Count > 2000 && Recent.TryDequeue(out _)) { }
        if (_dir != null)
        {
            lock (FileLock)
            {
                try { File.AppendAllText(Path.Combine(_dir, $"lens-{DateTime.Now:yyyyMMdd}.log"), entry + Environment.NewLine); }
                catch { /* disco cheio ou sem permissao: segue apenas em memoria */ }
            }
        }
        EntryAdded?.Invoke(entry);
    }
}
