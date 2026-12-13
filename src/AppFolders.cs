using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DiD;

/// <summary>
/// The apps drive: one folder per app that shares files (VLC, LocalSend, ...), each showing that app's Documents.
/// The app list is read from the phone the first time the drive is opened, and again after Refresh. Each app's files
/// come through their own AFC connection (house_arrest), opened the first time its folder is used.
/// Read-only, like the photos drive.
/// </summary>
internal sealed class AppFolders : IVolume, IDisposable
{
    /// <summary>After the phone refuses the app list or an app's folder, how long before DiD asks again.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);

    private readonly Func<List<AppInfo>> _browse;
    private readonly Func<string, AfcClient> _vend;
    private readonly Func<(ulong Total, ulong Free)> _space;
    private readonly object _gate = new();
    private readonly Dictionary<string, AppFolder> _byBundle = new(StringComparer.Ordinal);
    private Dictionary<string, AppFolder>? _byName;
    private List<Entry> _sorted = new();
    // Environment.TickCount64, not the wall clock: a clock set back must not stretch the pause. Under _gate.
    private long _browseFailedAtMs = long.MinValue / 2;
    private volatile bool _disposed;
    /// <summary>_byBundle's folders, replaced whole after each change, so the tray's UI thread reads them without
    /// waiting on _gate (held while the phone answers a Browse).</summary>
    private volatile AppFolder[] _snapshot = Array.Empty<AppFolder>();

    // Lock order: AppFolder.Gate is never taken while holding _gate.
    private sealed class AppFolder
    {
        public required AppInfo App { get; init; }
        public required Entry Entry { get; init; }
        public readonly object Gate = new();
        public volatile PhoneFiles? Files;
        /// <summary>Environment.TickCount64 when the phone last refused this folder. Under Gate.</summary>
        public long FailedAtMs = long.MinValue / 2;
        /// <summary>Environment.TickCount64 of the last listing or lookup inside this app's folder.</summary>
        public long LastUsedMs;
    }

    /// <param name="browse">Lists the apps that share files, over a new installation_proxy connection.</param>
    /// <param name="vend">Opens a new AFC connection to one app's Documents (house_arrest).</param>
    /// <param name="space">The phone's storage, the same figure the photos drive shows.</param>
    public AppFolders(Func<List<AppInfo>> browse, Func<string, AfcClient> vend, Func<(ulong Total, ulong Free)> space)
    {
        _browse = browse;
        _vend = vend;
        _space = space;
        ulong now = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        Root = new Entry { Name = "", AfcPath = "[apps]", IsDirectory = true, CreationTime = now, WriteTime = now };
    }

    public Entry Root { get; }

    /// <summary>Never: one app's folder failing does not take the drive down. An unplugged phone is noticed by the photos drive.</summary>
    public bool Broken => false;

    public bool Reconnecting => Folders().Any(f => f.Files is { Reconnecting: true });

    /// <summary>Bytes handed to programs from all app folders opened since the drive was mounted.</summary>
    public long ProgramBytes => Folders().Sum(f => f.Files?.ProgramBytes ?? 0);

    public long MsSinceLastRead => Folders().Select(f => f.Files?.MsSinceLastRead ?? long.MaxValue).DefaultIfEmpty(long.MaxValue).Min();

    public Entry? Resolve(string fsPath, out bool parentMissing)
    {
        parentMissing = false;
        string[] parts = fsPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return Root;

        Apps();
        AppFolder? folder;
        lock (_gate) folder = _byName != null && _byName.TryGetValue(parts[0], out var found) ? found : null;
        if (folder == null)
        {
            parentMissing = parts.Length > 1;
            return null;
        }
        if (parts.Length == 1) return folder.Entry;

        PhoneFiles? files = FilesOf(folder);
        if (files == null)
        {
            parentMissing = parts.Length > 2;
            return null;
        }
        return files.Resolve(string.Join('\\', parts, 1, parts.Length - 1), out parentMissing);
    }

    public IReadOnlyList<Entry> List(Entry directory)
    {
        if (directory == Root) return Apps();
        if (directory.Owner is PhoneFiles owner) return owner.List(directory);
        AppFolder? folder = Folders().FirstOrDefault(f => f.Entry == directory);
        if (folder == null || FilesOf(folder) is not PhoneFiles files) return Array.Empty<Entry>();
        return files.List(files.Root);
    }

    public OpenFile Open(Entry entry) => entry.Owner?.Open(entry) ?? new OpenFile { Entry = entry };

    public void Close(OpenFile file) => file.Entry.Owner?.Close(file);

    /// <summary>Only files reach here (PhoneFileSystem refuses reads of folders), and every file has an owner.</summary>
    public int Read(OpenFile file, long offset, IntPtr buffer, int count) =>
        file.Entry.Owner!.Read(file, offset, buffer, count);

    public (ulong Total, ulong Free) GetSpace() => _space();

    /// <summary>Reads the app list again on next use, and clears each open app's file lists.</summary>
    public void ClearCache()
    {
        lock (_gate)
        {
            _byName = null;
            _browseFailedAtMs = long.MinValue / 2;
        }
        foreach (AppFolder folder in Folders()) folder.Files?.ClearCache();
    }

    /// <summary>Activity lines for the log, one per app read since the last call, e.g. "VLC: Activity: opened 2 files ...".</summary>
    public IEnumerable<string> TakeActivitySummaries(TimeSpan idle, TimeSpan every)
    {
        foreach (AppFolder folder in Folders())
            if (folder.Files?.TakeActivitySummary(idle, every) is string line)
                yield return $"{folder.Entry.Name}: {line}";
    }

    /// <summary>Each app's burst still going. Lock-free over the snapshot, so the UI thread can ask.</summary>
    public IEnumerable<Burst> RunningBursts()
    {
        foreach (AppFolder folder in Folders())
            if (folder.Files?.RunningBurst() is Burst burst)
                yield return burst;
    }

    public void CancelReconnect()
    {
        foreach (AppFolder folder in Folders()) folder.Files?.CancelReconnect();
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (AppFolder folder in Folders()) DisposeFiles(folder);
    }

    private AppFolder[] Folders() => _snapshot;

    private static void DisposeFiles(AppFolder folder)
    {
        lock (folder.Gate)
        {
            folder.Files?.Dispose();
            folder.Files = null;
        }
    }

    /// <summary>The app folders, sorted by name, reading the list from the phone when needed.</summary>
    private List<Entry> Apps()
    {
        var gone = new List<AppFolder>();
        List<Entry> result;
        lock (_gate)
        {
            result = Rebrowse(gone);
        }
        // Outside _gate, keeping the lock order.
        foreach (AppFolder folder in gone) DisposeFiles(folder);
        return result;
    }

    /// <summary>Caller holds _gate. Apps no longer on the phone are added to <paramref name="gone"/>.</summary>
    private List<Entry> Rebrowse(List<AppFolder> gone)
    {
        if (_byName != null || _disposed) return _sorted;
        if (Environment.TickCount64 - _browseFailedAtMs < (long)RetryAfter.TotalMilliseconds) return _sorted;

        List<AppInfo> apps;
        try
        {
            apps = _browse();
        }
        catch (Exception ex)
        {
            _browseFailedAtMs = Environment.TickCount64;
            Log.Info($"Could not read the list of apps that share files: {ex.GetType().Name}: {ex.Message}");
            return _sorted;
        }

        // Keep the folders of apps still there, so their open connections and Windows' handles stay valid.
        var byName = new Dictionary<string, AppFolder>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (AppInfo app in apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!seen.Add(app.BundleId)) continue;
            if (!_byBundle.TryGetValue(app.BundleId, out AppFolder? folder))
            {
                string name = FolderName(app.Name, app.BundleId);
                if (byName.ContainsKey(name)) name = FolderName($"{app.Name} ({app.BundleId})", app.BundleId);
                ulong now = (ulong)DateTime.UtcNow.ToFileTimeUtc();
                folder = new AppFolder
                {
                    App = app,
                    Entry = new Entry
                    {
                        Name = name, AfcPath = $"[{app.BundleId}]", IsDirectory = true, CreationTime = now, WriteTime = now,
                    },
                };
                _byBundle[app.BundleId] = folder;
            }
            byName.TryAdd(folder.Entry.Name, folder);
        }

        foreach (string id in _byBundle.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            gone.Add(_byBundle[id]);
            _byBundle.Remove(id);
        }

        _snapshot = _byBundle.Values.ToArray();
        _byName = byName;
        _sorted = byName.Values.Select(f => f.Entry)
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        Log.Info(apps.Count == 0
            ? "No apps on the device share files"
            : $"Apps sharing files ({_sorted.Count}): " +
              string.Join(", ", byName.Values.Select(f => $"{f.Entry.Name} ({f.App.BundleId})")));
        return _sorted;
    }

    /// <summary>
    /// Closes the phone connection of each app folder nothing has listed or read for <paramref name="idle"/>. The
    /// folder, its file lists and any file a program still has open stay valid (PhoneFiles.Suspend): the connection
    /// reopens on the next read or new listing, so a program that left a file open and comes back to it sees a pause,
    /// not an error. Without this, Explorer building folder thumbnails could leave a connection open for every app
    /// until the phone is unplugged.
    /// It does not wait for Windows to hold nothing open in the folder: Windows does not report closes in time (see
    /// PhoneFiles.Suspend), so such a wait would never end once a file had been opened.
    /// </summary>
    public void CloseIdle(TimeSpan idle)
    {
        long limit = (long)idle.TotalMilliseconds;
        foreach (AppFolder folder in Folders())
        {
            PhoneFiles? files = folder.Files;
            if (files == null || files.Suspended || files.Broken || files.Reconnecting) continue;
            long sinceUse = Environment.TickCount64 - Interlocked.Read(ref folder.LastUsedMs);
            if (sinceUse < limit || files.MsSinceLastRead < limit) continue;
            if (!files.Suspend()) continue; // busy this instant; asked again in 3 s
            Log.Info($"Closed the connection to the shared files of {folder.Entry.Name} after " +
                     $"{TimeSpan.FromMilliseconds(sinceUse).TotalMinutes:F0} min unused; it reopens when the folder is next used");
        }
    }

    /// <summary>The app's files, opening its connection on first use. Null while the phone refuses it.</summary>
    private PhoneFiles? FilesOf(AppFolder folder)
    {
        Interlocked.Exchange(ref folder.LastUsedMs, Environment.TickCount64);
        lock (folder.Gate)
        {
            if (folder.Files is { Broken: false } files) return files;
            if (folder.Files != null)
            {
                folder.Files.Dispose();
                folder.Files = null;
            }
            if (_disposed) return null;
            if (Environment.TickCount64 - folder.FailedAtMs < (long)RetryAfter.TotalMilliseconds) return null;

            string id = folder.App.BundleId;
            try
            {
                folder.Files = new PhoneFiles(_vend(id), () => _vend(id), "/Documents")
                {
                    LogLabel = folder.Entry.Name + ": ",
                    FilesChange = true, // an app can rewrite a file at any time; a photo is written once
                };
                Log.Info($"Opened the shared files of {folder.Entry.Name} ({id})");
                return folder.Files;
            }
            catch (Exception ex)
            {
                folder.FailedAtMs = Environment.TickCount64;
                Log.Info($"Could not open the shared files of {folder.Entry.Name} ({id}): {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>An app's name as a Windows folder name: no \ / : * ? " &lt; &gt; |, no trailing dots or spaces.</summary>
    private static string FolderName(string name, string fallback)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string clean = new string(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (clean.Length > 120) clean = clean[..120];
        return clean.Length > 0 ? clean : fallback;
    }
}
