using System.Text.Json;

namespace NxRecovery.Core;

public enum LogLevel { Info, Warning, Error }

public sealed record LogEntry(DateTimeOffset Utc, LogLevel Level, string Step, string Message, IReadOnlyDictionary<string, object?>? Data = null);

/// <summary>
/// Append-only operation log for one job (logs/operations.jsonl). Every operation is written
/// and flushed immediately, so the log survives a crash. Subscribers (UI, console) get each entry.
/// </summary>
public sealed class OperationLog : IDisposable
{
    readonly StreamWriter _writer;
    readonly object _gate = new();
    public string Path { get; }
    public event Action<LogEntry>? Written;

    public OperationLog(string path)
    {
        Path = path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
    }

    public void Info(string step, string message, IReadOnlyDictionary<string, object?>? data = null) => Write(LogLevel.Info, step, message, data);
    public void Warn(string step, string message, IReadOnlyDictionary<string, object?>? data = null) => Write(LogLevel.Warning, step, message, data);
    public void Error(string step, string message, IReadOnlyDictionary<string, object?>? data = null) => Write(LogLevel.Error, step, message, data);

    public void Write(LogLevel level, string step, string message, IReadOnlyDictionary<string, object?>? data = null)
    {
        var e = new LogEntry(DateTimeOffset.UtcNow, level, step, message, data);
        lock (_gate)
        {
            _writer.WriteLine(JsonSerializer.Serialize(new { utc = e.Utc, level = e.Level.ToString(), step, message, data }));
        }
        Written?.Invoke(e);
    }

    public void Dispose() { lock (_gate) _writer.Dispose(); }
}
