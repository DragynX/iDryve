using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DiD;

/// <summary>
/// Append-only log, one file per day: did-yyyy-MM-dd.log in <see cref="Dir"/> (default %LOCALAPPDATA%\DiD, can be
/// changed in Settings). Log files not written for <see cref="RetentionDays"/> days are deleted. Never throws.
/// </summary>
internal static class Log
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private const int RetentionDays = 14;
    /// <summary>Most disk space the logs in one folder may take; see TrimLogs.</summary>
    private const long MaxTotalBytes = 50L * 1024 * 1024;
    private static readonly object Gate = new();

    /// <summary>Where logs go unless Settings says otherwise. settings.json always lives here.</summary>
    public static readonly string DefaultDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiD");

    private static volatile string _dir = DefaultDir;

    /// <summary>The folder logs and read traces are written to.</summary>
    public static string Dir => _dir;

    /// <summary>Day of the file being written. Expired logs are deleted when it changes (first write, midnight).</summary>
    private static DateTime _day;

    public static void Info(string message) => Write("INFO ", message);

    public static void Error(string message, Exception ex) => Write("ERROR", $"{message}: {ex}");

    private static string? _lastOnce;

    /// <summary>Like Error, but an identical message and exception text in a row is written only once.</summary>
    public static void ErrorOnce(string message, Exception ex)
    {
        string key = message + "|" + ex.GetType().FullName + "|" + ex.Message;
        lock (Gate)
        {
            if (key == _lastOnce) return;
            _lastOnce = key;
        }
        Error(message, ex);
    }

    /// <summary>
    /// At start, before the first line: uses the folder from Settings, or the default one if that folder cannot be
    /// written (a removed USB drive, say). Returns why it fell back, for the caller to log, or null.
    /// </summary>
    public static string? Configure(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        if (!CanWrite(dir, out string error))
            return $"The log folder {dir} from Settings cannot be used ({error}); logging to {DefaultDir} instead";
        _dir = Path.GetFullPath(dir);
        return null;
    }

    /// <summary>True when DiD can create files in <paramref name="dir"/>, creating the folder if needed.</summary>
    public static bool CanWrite(string dir, out string error)
    {
        error = "";
        try
        {
            if (!Path.IsPathFullyQualified(dir))
            {
                error = "not a full path, such as D:\\Logs\\iDryve";
                return false;
            }
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, $"did-write-test-{Environment.ProcessId}.tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Switches logging to <paramref name="dir"/>, which the caller checked with <see cref="CanWrite"/>, and when asked
    /// moves the existing logs and traces there. A file that cannot be moved (open, or already in the new folder)
    /// stays and is named in the log.
    /// </summary>
    public static void ChangeDir(string dir, bool moveExisting)
    {
        dir = Path.GetFullPath(dir);
        string old;
        var notMoved = new List<string>();
        int moved = 0;
        lock (Gate)
        {
            old = _dir;
            if (string.Equals(old, dir, StringComparison.OrdinalIgnoreCase)) return;
            _dir = dir;
            if (moveExisting)
            {
                foreach (string file in OwnFiles(old))
                {
                    try
                    {
                        File.Move(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: false);
                        moved++;
                    }
                    catch (Exception ex)
                    {
                        notMoved.Add($"{Path.GetFileName(file)} ({ex.Message})");
                    }
                }
            }
        }
        Info($"Log folder changed from {old} to {dir}" +
             (moveExisting ? $"; moved {moved} files" : "; earlier files left where they were"));
        if (notMoved.Count > 0) Info("Not moved: " + string.Join("; ", notMoved));
    }

    /// <summary>DiD's logs and read traces in a folder, and nothing else that may live there.</summary>
    private static IEnumerable<string> OwnFiles(string dir)
    {
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return Directory.EnumerateFiles(dir, "did*.log*")
            .Concat(Directory.EnumerateFiles(dir, "trace-*.csv"))
            .ToList();
    }

    /// <summary>The most recently written log file, or null if there is none yet.</summary>
    public static string? LatestFile()
    {
        try
        {
            return new DirectoryInfo(Dir).EnumerateFiles("did-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault()?.FullName;
        }
        catch
        {
            return null;
        }
    }

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                DateTime now = DateTime.Now;
                string dir = _dir;
                Directory.CreateDirectory(dir);
                if (now.Date != _day)
                {
                    _day = now.Date;
                    DeleteExpired(dir);
                }

                string path = Path.Combine(dir, $"did-{Stamp(now, "yyyy-MM-dd")}.log");
                var info = new System.IO.FileInfo(path);
                // A runaway day is split rather than truncated; retention removes the parts with the rest.
                if (info.Exists && info.Length > MaxBytes)
                {
                    File.Move(path, Path.Combine(dir, $"did-{Stamp(now, "yyyy-MM-dd-HHmmss")}.log"), overwrite: true);
                    TrimLogs(dir);
                }
                File.AppendAllText(path,
                    $"{now:dd/MM/yyyy HH:mm:ss.fff} {level} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the drive down.
        }
    }

    /// <summary>
    /// Deletes every DiD log last written more than <see cref="RetentionDays"/> days ago,
    /// including did.log and did.log.old, which earlier versions wrote.
    /// </summary>
    private static void DeleteExpired(string dir)
    {
        DateTime cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
        // Read traces too: one is up to 40 MB.
        foreach (string file in OwnFiles(dir))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
            }
            catch
            {
                // Locked or already gone: the next check (tomorrow or next start) tries again.
            }
        }
        TrimLogs(dir);
    }

    /// <summary>
    /// Keeps the logs in a folder under <see cref="MaxTotalBytes"/> by deleting the oldest first, so an error repeated
    /// for days cannot fill the disk (each day's file is split at 5 MB, not stopped). Runs when the day changes and
    /// when a file is split. Read traces are not counted: they are asked for, capped per file, and removed by age.
    /// </summary>
    private static void TrimLogs(string dir)
    {
        try
        {
            var oldestFirst = new DirectoryInfo(dir).EnumerateFiles("did*.log*").OrderBy(f => f.LastWriteTimeUtc).ToList();
            long total = oldestFirst.Sum(f => f.Length);
            // The newest file is the one being written and always stays.
            for (int i = 0; i < oldestFirst.Count - 1 && total > MaxTotalBytes; i++)
            {
                long length = oldestFirst[i].Length;
                try
                {
                    oldestFirst[i].Delete();
                    total -= length;
                }
                catch
                {
                    // Locked: left for the next check.
                }
            }
        }
        catch
        {
            // Logging must never take the drive down.
        }
    }

    private static string Stamp(DateTime time, string format) => time.ToString(format, CultureInfo.InvariantCulture);
}
