using System.Collections.Concurrent;

namespace Exvs2LmStandin.Logging;

public enum LogLevel { Error = 0, Warn = 1, Info = 2, Debug = 3 }

public static class LogLevels
{
    public static readonly string[] Names = { "error", "warn", "info", "debug" };

    public static bool TryParse(string? s, out LogLevel level)
    {
        switch (s?.Trim().ToLowerInvariant())
        {
            case "error": level = LogLevel.Error; return true;
            case "warn": case "warning": level = LogLevel.Warn; return true;
            case "info": level = LogLevel.Info; return true;
            case "debug": level = LogLevel.Debug; return true;
            default: level = LogLevel.Info; return false;
        }
    }
}

/// <summary>
/// File log with a level filter, a raw-packet switch and size-based rotation, plus a console
/// sink for concise event lines (info and above; never raw packets or debug detail).
/// </summary>
public sealed class StandinLog : IDisposable
{
    private readonly BlockingCollection<string> _queue = new();
    private readonly Thread _writer;
    private readonly string _dir;
    private readonly string _stem;
    private readonly string _ext;
    private readonly string _familyPrefix;
    private StreamWriter? _file;
    private long _bytes;
    private int _part;
    private volatile int _level;
    private volatile bool _raw;
    private long _maxBytes;
    private volatile int _maxFiles;

    /// <summary>Console output: (level, "HH:mm:ss text"). Never receives raw or debug lines.</summary>
    public Action<LogLevel, string>? ConsoleSink { get; set; }
    public string CurrentPath { get; private set; }
    public LogLevel Level { get => (LogLevel)_level; set => _level = (int)value; }
    public bool RawPackets { get => _raw; set => _raw = value; }
    public long MaxBytes { get => Interlocked.Read(ref _maxBytes); set => Interlocked.Exchange(ref _maxBytes, Math.Max(1024, value)); }
    public int MaxFiles { get => _maxFiles; set => _maxFiles = Math.Max(1, value); }

    /// <param name="path">First log file. Rotated parts are <c>stem.1.ext</c>, <c>stem.2.ext</c>, ...</param>
    /// <param name="familyPrefix">File-name prefix shared by all runs (for "keep N files" cleanup).</param>
    public StandinLog(string path, string familyPrefix, LogLevel level, bool raw, long maxBytes, int maxFiles)
    {
        _dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(_dir);
        _stem = Path.GetFileNameWithoutExtension(path);
        _ext = Path.GetExtension(path) is { Length: > 0 } e ? e : ".log";
        _familyPrefix = familyPrefix;
        CurrentPath = Path.GetFullPath(path);
        Level = level; RawPackets = raw; MaxBytes = maxBytes; MaxFiles = maxFiles;
        Open(CurrentPath);
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "standin-log" };
        _writer.Start();
    }

    private void Open(string path)
    {
        _file?.Dispose();
        _file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        _bytes = new FileInfo(path).Length;
        CurrentPath = path;
        Cleanup();
    }

    private void WriteLoop()
    {
        foreach (var line in _queue.GetConsumingEnumerable())
        {
            try
            {
                if (_bytes >= MaxBytes)
                {
                    _part++;
                    Open(Path.Combine(_dir, $"{_stem}.{_part}{_ext}"));
                }

                _file!.WriteLine(line);
                _bytes += line.Length + 2;
            }
            catch { /* disk full / locked: drop the line rather than crash */ }
        }
    }

    /// <summary>Deletes the oldest files of this family beyond <see cref="MaxFiles"/> (never the current one).</summary>
    private void Cleanup()
    {
        try
        {
            var files = new DirectoryInfo(_dir).GetFiles(_familyPrefix + "*" + _ext)
                .Where(f => !string.Equals(f.FullName, CurrentPath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            foreach (var old in files.Skip(Math.Max(0, MaxFiles - 1))) { try { old.Delete(); } catch { } }
        }
        catch { }
    }

    /// <summary>Console form: local time HH:mm:ss, a level tag for warnings/errors, then the text.</summary>
    public static string ConsoleLine(LogLevel level, string text, DateTime local) =>
        $"{local:HH:mm:ss} {(level == LogLevel.Error ? "ERROR " : level == LogLevel.Warn ? "WARN  " : "")}{text}";

    private static string Stamp(string line) => $"{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fffzzz} {line}";

    private void Write(LogLevel level, string line, bool toConsole)
    {
        if (level > Level) return;
        var stamped = Stamp(line);
        if (!_queue.IsAddingCompleted) { try { _queue.Add(stamped); } catch (InvalidOperationException) { } }
        if (toConsole && level <= LogLevel.Info) ConsoleSink?.Invoke(level, ConsoleLine(level, line, DateTime.Now));
    }

    /// <summary>Raw datagram/record lines: file only, only when <see cref="RawPackets"/> is on.</summary>
    public void Raw(string line) { if (_raw) Always(line); }
    public void Debug(string line) => Write(LogLevel.Debug, line, false);
    /// <summary>Concise event line: file and console.</summary>
    public void Event(string line) => Write(LogLevel.Info, line, true);
    public void Warn(string line) => Write(LogLevel.Warn, line, true);
    public void Error(string line) => Write(LogLevel.Error, line, true);
    /// <summary>Always written to the file (startup banner, config), regardless of level.</summary>
    public void Always(string line) { var s = Stamp(line); try { _queue.Add(s); } catch (InvalidOperationException) { } }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _writer.Join(2000);
        _file?.Dispose();
    }
}
