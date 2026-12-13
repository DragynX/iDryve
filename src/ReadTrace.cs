using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace DiD;

/// <summary>
/// Optional CSV of every open, read and close on the drive, for working out how a program reads it.
/// Off at every start. Turned on in Settings ("Trace every read") or with DiD.exe --trace; written to the log folder as
/// trace-yyyyMMdd-HHmmss.csv. Stops by itself after <see cref="MaxLines"/> lines (about 40 MB).
/// </summary>
internal static class ReadTrace
{
    private const int MaxLines = 500_000;
    private static readonly object Gate = new();
    private static StreamWriter? _writer;
    private static volatile bool _on;
    private static int _lines;
    private static long _started;

    public static bool On => _on;

    public static string? FilePath { get; private set; }

    public static void Start()
    {
        string path;
        lock (Gate)
        {
            if (_writer != null) return;
            Directory.CreateDirectory(Log.Dir);
            path = Path.Combine(Log.Dir, $"trace-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.csv");
            _writer = new StreamWriter(path, append: false, new UTF8Encoding(false), 1 << 16);
            // served: memory (block already fetched), prefetched (waited for a background fetch), phone, phone+open.
            _writer.WriteLine("ms,event,file,offset,size,served,phone_bytes,phone_ms,wait_ms");
            _lines = 0;
            _started = Stopwatch.GetTimestamp();
            FilePath = path;
            _on = true;
        }
        Log.Info($"Read trace started: {path}");
    }

    public static void Stop(string why)
    {
        int lines;
        lock (Gate)
        {
            if (_writer == null) return;
            _on = false;
            // Closing flushes, which fails when the trace cannot be written (full disk, log folder gone).
            try { _writer.Dispose(); }
            catch (Exception) { /* the trace ends here either way */ }
            _writer = null;
            lines = _lines;
        }
        Log.Info($"Read trace stopped ({why}) after {lines:N0} lines: {FilePath}");
    }

    /// <summary>
    /// Called every few seconds by the tray loop, so the file can be read while tracing continues. Never throws: it is
    /// the first thing the tray loop does, and an error here would stop the loop from watching the device.
    /// </summary>
    public static void Flush()
    {
        if (!_on) return;
        string? failed = null;
        lock (Gate)
        {
            try { _writer?.Flush(); }
            catch (Exception ex) { failed = ex.Message; }
        }
        if (failed != null) Stop($"it could not be written: {failed}");
    }

    public static void Write(string kind, string file, long offset = -1, int size = -1, string served = "",
        long phoneBytes = 0, long phoneTicks = 0, long waitTicks = 0)
    {
        if (!_on) return;
        bool full = false;
        string? failed = null;
        lock (Gate)
        {
            if (_writer == null) return;
            double ms = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            // Never throws: this runs inside every read on the drive, and a trace that cannot be written (full disk,
            // log folder on a drive that was removed) must not fail the program's read.
            try
            {
                _writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{ms:F3},{kind},\"{file}\",{offset},{size},{served},{phoneBytes},{Ms(phoneTicks):F3},{Ms(waitTicks):F3}"));
                full = ++_lines >= MaxLines;
            }
            catch (Exception ex)
            {
                failed = ex.Message;
            }
        }
        if (failed != null) Stop($"it could not be written: {failed}");
        else if (full) Stop("line limit reached");
    }

    private static double Ms(long stopwatchTicks) => stopwatchTicks * 1000.0 / Stopwatch.Frequency;
}
