using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DiD;

internal sealed class Entry
{
    public required string Name { get; init; }
    public required string AfcPath { get; init; }
    public required bool IsDirectory { get; init; }
    public ulong Size { get; init; }
    /// <summary>Windows FILETIME (UTC).</summary>
    public ulong CreationTime { get; init; }
    /// <summary>Windows FILETIME (UTC).</summary>
    public ulong WriteTime { get; init; }
    /// <summary>The PhoneFiles that listed this entry; null for folders DiD makes up (the apps drive's root and app folders).</summary>
    public PhoneFiles? Owner { get; init; }
    /// <summary>The file was found changed or gone on the device after this entry was listed (apps drive). Its folder
    /// has been dropped from the listings, so new lookups get a new entry; handles still holding this one read what is
    /// on the device now. Set under PhoneFiles._gate.</summary>
    public bool Stale { get; set; }
    /// <summary>Environment.TickCount64 when the device last gave this entry's size and time.</summary>
    public long VerifiedMs;
}

/// <summary>What the WinFsp layer (PhoneFileSystem) needs from a drive's contents.</summary>
internal interface IVolume
{
    Entry Root { get; }
    /// <summary>True once the phone connection is lost for good; the session must be rebuilt.</summary>
    bool Broken { get; }
    Entry? Resolve(string fsPath, out bool parentMissing);
    IReadOnlyList<Entry> List(Entry directory);
    OpenFile Open(Entry entry);
    void Close(OpenFile file);
    /// <summary>Reads into unmanaged memory: WinFsp's own buffer, so the bytes are copied once.</summary>
    int Read(OpenFile file, long offset, IntPtr buffer, int count);
    (ulong Total, ulong Free) GetSpace();
}

internal static class VolumeReads
{
    /// <summary>Reads into an array, for the harness and tools.</summary>
    public static int Read(this IVolume volume, OpenFile file, long offset, byte[] buffer, int count)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, buffer.Length);
        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try { return volume.Read(file, offset, pin.AddrOfPinnedObject(), count); }
        finally { pin.Free(); }
    }
}

/// <summary>
/// One file open on the phone. Every open handle of a file on the drive reads through the same one, because a program
/// can open one photo several times and each open on the phone costs a round trip and one of the limited places.
/// Everything here changes only under PhoneFiles._gate, except LastUsed.
/// </summary>
internal sealed class PhoneHandle
{
    public required Entry Entry { get; init; }
    public required ulong Handle { get; init; }
    /// <summary>Position of the AFC handle on the phone; -1 when not known.</summary>
    public long Position;
    /// <summary>When a program last read the file, for closing the least recently used one.</summary>
    public long LastUsed;
    /// <summary>Closed on the phone, or lost with its connection. An open handle still pointing here opens the file again.</summary>
    public bool Closed;
    /// <summary>The open handles that read through this one and may hold blocks of the file.</summary>
    public readonly List<OpenFile> Users = new();
}

/// <summary>One open handle on the drive.</summary>
internal sealed class OpenFile
{
    public required Entry Entry { get; init; }
    /// <summary>The file on the phone, once this handle has read from it; null again when that is closed.</summary>
    public volatile PhoneHandle? Phone;

    /// <summary>The last block fetched from the phone, starting at <see cref="AheadOffset"/>; later reads inside it need no round trip.</summary>
    public byte[]? Ahead { get; set; }
    public long AheadOffset { get; set; }
    /// <summary>Where the program's next read starts if it reads the file front to back.</summary>
    public long NextOffset { get; set; }
    /// <summary>Current read-ahead size. Doubles while the program reads front to back.</summary>
    public int Window { get; set; }

    // Phone changes only under PhoneFiles._gate (it belongs to the phone connection).
    // The read-ahead fields above and below are guarded by Sync, so reads served from memory never wait for the phone.
    // Lock order: PhoneFiles._gate before Sync, never the reverse.
    public object Sync { get; } = new();
    public bool Closed { get; set; }
    /// <summary>Whether the program's latest read continued where the previous one ended.</summary>
    public bool FrontToBack { get; set; }
    /// <summary>The block after <see cref="Ahead"/>, being fetched in the background (or already fetched).</summary>
    public Task<byte[]?>? Prefetch { get; set; }
    public long PrefetchOffset { get; set; }
    public int PrefetchLength { get; set; }
    /// <summary>Bumped when a background fetch is cancelled, so one still waiting for the phone does nothing.</summary>
    public int PrefetchId { get; set; }
    /// <summary>The file's last <see cref="PhoneFiles.TailSize"/> bytes, fetched on the second connection after its start was read.</summary>
    public Task<byte[]?>? Tail { get; set; }
    public long TailOffset { get; set; }
    public int TailLength { get; set; }
}

/// <summary>
/// The phone's folder tree as seen through AFC, with cached directory listings.
/// One AFC connection carries everything, so every device call runs under one lock.
/// When the connection drops, the call that hit it reconnects and retries while the others wait,
/// so a program copying from the drive sees a pause instead of an error.
/// </summary>
internal sealed class PhoneFiles : IDisposable, IVolume
{
    private const ulong UnixEpochAsFileTime = 116_444_736_000_000_000;

    /// <summary>How long to keep trying to reconnect. The phone can drop off USB for more than 10 s in the middle of a copy.</summary>
    private static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReconnectPause = TimeSpan.FromSeconds(1);
    /// <summary>Reads slower than this are logged: a stalling phone may be about to drop the connection.</summary>
    private static readonly TimeSpan SlowRead = TimeSpan.FromSeconds(5);
    /// <summary>Tries per call, so a phone that drops again straight after each reconnect is given up on.</summary>
    private const int MaxAttempts = 3;

    /// <summary>
    /// Read-ahead: the first phone read of a file fetches at least this much, and each further front-to-back
    /// read doubles it up to one full AFC request. Every phone request is a USB round trip, so programs
    /// reading in small pieces would otherwise pay one per piece.
    /// </summary>
    private const int MinReadAhead = 128 * 1024;
    private const int MaxReadAhead = AfcClient.MaxReadSize;

    /// <summary>
    /// Smallest first fetch from a file, or after a jump within it. A program that checks each photo's date reads about
    /// the first 64 KB, and fetching more costs time on every file.
    /// </summary>
    private const int FirstFetch = 64 * 1024;

    /// <summary>
    /// How much of a file's end is fetched alongside its start. A photo sorter reads the start of every photo, then about
    /// its last 64 KB (where MOV and MP4 keep their index), then the start again.
    /// </summary>
    internal const int TailSize = 64 * 1024;

    /// <summary>After the second connection fails, how long before DiD tries to open it again.</summary>
    private static readonly TimeSpan BackgroundRetryPause = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Background prefetch starts only once a program has read this far into a file front to back. A program that
    /// reads just the start of each file would otherwise make the phone send blocks nobody reads, with each unwanted
    /// fetch holding up the next file.
    /// </summary>
    private const long PrefetchAfter = 512 * 1024;

    /// <summary>
    /// Most files DiD keeps open on the phone. The phone refuses further opens (AFC error 3, no resources) after a few
    /// hundred. Beyond this the least recently used handle is closed; that file reopens on its next read.
    /// </summary>
    private const int MaxPhoneHandles = 32;
    /// <summary>
    /// Most open handles that keep blocks of one file. Each can hold a read-ahead block of up to 4 MB, and Windows
    /// keeps handles open long after programs close them; past this the one that came first gives its blocks up.
    /// </summary>
    private const int MaxUsersPerHandle = 2;
    /// <summary>Files open on the current connection, by the entry they were opened for.</summary>
    private readonly Dictionary<Entry, PhoneHandle> _phoneOpen = new();
    private long _useCounter;
    private int _phoneHandles;  // _phoneOpen.Count, readable without _gate for the log
    private int _windowsOpen;   // files Windows has open on the drive: Open calls not yet matched by Close

    private readonly object _gate = new();
    private readonly BlockCache _cache = new();
    private readonly Func<AfcClient> _reconnect;

    // Extra AFC connections for DiD's own speculative reads. AFC answers one request at a time per connection (as
    // ios_transfer on GitHub also found), so on connections of their own these never hold up a program's reads on
    // the main one. Two of them, because a file's end (64 KB, wanted within milliseconds) would otherwise wait behind
    // 4 MB prefetch blocks of the previous file. Each fetch opens and closes its own handle.
    private readonly Func<AfcClient> _connectBackground;
    private readonly Lane _prefetchLane = new();
    private readonly Lane _tailLane = new();

    private sealed class Lane
    {
        public readonly object Gate = new();
        public AfcClient? Afc;
        /// <summary>Environment.TickCount64 of the last failure, so a changed PC clock cannot stretch the pause.</summary>
        public long FailedAtMs = long.MinValue / 2;
        /// <summary>Background fetches waiting for Gate. A folder listing that has the lane lets them in between requests.</summary>
        public int Waiters;

        // The fetches asked of this connection, done by one thread in the order asked.
        public readonly object QueueGate = new();
        public readonly Queue<FetchJob> Queue = new();
        /// <summary>Under QueueGate.</summary>
        public bool WorkerRunning, Stopping;
    }

    /// <summary>One block to fetch on a background connection.</summary>
    private sealed class FetchJob
    {
        public required Entry Entry { get; init; }
        public required long Offset { get; init; }
        public required int Size { get; init; }
        /// <summary>"prefetch", "tail" or "ahead", for the read trace.</summary>
        public required string Kind { get; init; }
        /// <summary>The open handle it is for, or null for a file nobody has opened yet (ScanAhead).</summary>
        public OpenFile? File { get; init; }
        /// <summary>For a prefetch: <see cref="OpenFile.PrefetchId"/> when it was asked for. Not made if that has moved on.</summary>
        public int PrefetchId { get; init; }
        /// <summary>The block, or null when the fetch failed or was not made. Never faults.</summary>
        public readonly TaskCompletionSource<byte[]?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A background connection's thread ends after this long with nothing to fetch; the next fetch starts one.</summary>
    private const int LaneIdleMs = 30_000;

    // Experiments. Both are off unless switched on, and neither has been tested on a device. MountSession switches them
    // on from the environment variables DID_PIPELINE and DID_SCAN_AHEAD.

    /// <summary>
    /// When a file has to be closed on the phone to make room for the next one, sends that close and the open in
    /// one write and then reads both answers: one USB round trip in place of two for every file of a scan.
    /// This assumes the phone answers requests in the order sent even when the second arrives before the first is
    /// answered. No reference client does this.
    /// </summary>
    internal bool PipelineCloseOpen { get; init; }

    /// <summary>
    /// 0 is off. Otherwise: once a program has looked at the start (and at most the end) of three files in a row
    /// in a folder's order, the start and end of this many files after it are fetched on the background connections
    /// before the program asks.
    /// </summary>
    internal int ScanAhead { get; init; }

    private const int ScanRunMin = 3;
    private readonly object _scanGate = new();
    // Under _scanGate: the file a program last started reading, where it is in its folder, how many in a row.
    private Entry? _scanEntry;
    private string _scanFolder = "";
    private int _scanIndex, _scanRun, _scanQueuedTo;
    /// <summary>How far into the start of <see cref="_scanEntry"/> the program has read.</summary>
    private long _scanReach;
    private readonly List<FetchJob> _aheadJobs = new();

    /// <summary>Reads waiting for _gate. A folder listing that holds it lets them in between requests.</summary>
    private int _gateWaiters;
    /// <summary>Folders being read from the phone right now. A listing gives up _gate between requests, so without
    /// this a second thread could start reading the same folder. Under _gate.</summary>
    private readonly HashSet<string> _listingNow = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _closing = new();
    // Read without _gate, so a lookup in a folder already listed never waits behind a read or a reconnect on the phone.
    // Written under _gate, except Clear and TryRemove.
    private readonly ConcurrentDictionary<string, Listing> _listings = new(StringComparer.Ordinal);
    private AfcClient _afc;
    private volatile bool _broken;
    private volatile bool _reconnecting;
    /// <summary>The connections were closed by <see cref="Suspend"/>; the next device call reopens the main one. Written under _gate.</summary>
    private volatile bool _suspended;
    private sealed record Space(ulong Total, ulong Free);
    private volatile Space _space = new(0, 0);
    private const long SpaceMaxAgeMs = 30_000;
    private long _spaceAskedMs = long.MinValue / 2; // Environment.TickCount64 of the last answer or failure
    private volatile bool _spaceAsked;

    // Traffic on the current connection, logged when it drops.
    private readonly Stopwatch _connectedFor = Stopwatch.StartNew();
    private long _bytesRead;
    private int _filesOpened;

    // Reading from the drive, for the log: the whole burst, and the current status interval within it.
    // Its own lock, so the tray loop never waits behind a reconnect holding _gate.
    private readonly object _activityGate = new();
    private readonly Counters _burst = new();
    private readonly Counters _interval = new();
    // Stopwatch timestamps, not the wall clock: a clock correction must not end a burst early or stretch its time.
    private long _burstStart;
    /// <summary>GC.GetTotalPauseDuration() when the burst started.</summary>
    private TimeSpan _burstGcPause;
    private long _intervalStart;
    private long _lastActivity;
    // The burst's reading time, for its MB/s: from the start of the first read that returned bytes to the end of the
    // last one, so browsing folders before or after a copy does not count.
    private long _firstRead;
    private long _lastRead;
    /// <summary>Wall-clock time of the burst's last read, shown in Settings' list of rates.</summary>
    private DateTime _lastReadAt;

    // Read by the tray's UI thread without a lock: the icon animation and the "is the drive busy" check.
    private long _programBytes;
    private long _lastProgramReadMs = long.MinValue / 2;

    /// <summary>Bytes handed to programs since the drive was mounted. Never decreases.</summary>
    public long ProgramBytes => Interlocked.Read(ref _programBytes);

    /// <summary>Milliseconds since a program last read a file on the drive.</summary>
    public long MsSinceLastRead => Environment.TickCount64 - Interlocked.Read(ref _lastProgramReadMs);

    /// <summary>Files and folders Windows has open through this PhoneFiles (Open calls not yet matched by Close).</summary>
    public int WindowsOpen => Volatile.Read(ref _windowsOpen);

    /// <summary>Reading counted over a period. Caller holds _activityGate.</summary>
    private sealed class Counters
    {
        public long Bytes, Reads, PhoneReads, PhoneBytes, PhoneTicks, WaitTicks;
        public int Files, Folders;

        public bool Empty => Reads == 0 && Folders == 0;

        public void Add(int reads, long bytes, int files, int folders, int phoneReads, long phoneBytes, long phoneTicks,
            long waitTicks)
        {
            Reads += reads;
            Bytes += bytes;
            Files += files;
            Folders += folders;
            PhoneReads += phoneReads;
            PhoneBytes += phoneBytes;
            PhoneTicks += phoneTicks;
            WaitTicks += waitTicks;
        }

        public void Clear()
        {
            Reads = Bytes = PhoneReads = PhoneBytes = PhoneTicks = WaitTicks = 0;
            Files = Folders = 0;
        }

        /// <summary>
        /// Programs' read sizes and the phone's busy time tell a slow program, small reads and a slow USB link apart.
        /// </summary>
        /// <param name="readingTime">What the MB/s is over, if not <paramref name="span"/>: a burst's time from its first
        /// read to its last, so folder browsing around a copy does not lower it.</param>
        public string Describe(TimeSpan span, TimeSpan? readingTime = null)
        {
            double seconds = Math.Max((readingTime ?? span).TotalSeconds, 0.001);
            double phoneSeconds = (double)PhoneTicks / Stopwatch.Frequency;
            // "Opened" because a long file read across several status intervals opens only in the first.
            return $"opened {Files} files, read {Size(Bytes)} ({Bytes / 1048576.0 / seconds:F1} MB/s) " +
                   $"and listed {Folders} folders in {Duration(span)}. " +
                   $"Programs made {Reads:N0} reads averaging {Average(Bytes, Reads)}; " +
                   $"the phone was read {PhoneReads:N0} times averaging {Average(PhoneBytes, PhoneReads)}, " +
                   $"busy {Duration(TimeSpan.FromSeconds(phoneSeconds))} " +
                   $"({PhoneBytes / 1048576.0 / Math.Max(phoneSeconds, 0.001):F1} MB/s while busy), " +
                   // Busy time spent while programs worked on what they had is hidden by read-ahead; this is what was not.
                   $"programs waited {Duration(TimeSpan.FromSeconds((double)WaitTicks / Stopwatch.Frequency))} for it";
        }
    }

    private sealed class Listing
    {
        public required List<Entry> Sorted { get; init; }
        public required Dictionary<string, Entry> ByName { get; init; }
        /// <summary>The folder's st_mtime when it was listed, as the phone sent it. It changes when a file is added to,
        /// removed from or renamed in the folder, not when a file's contents change.</summary>
        public required string Stamp { get; init; }
        /// <summary>Environment.TickCount64 when <see cref="Stamp"/> was last compared with the phone.</summary>
        public long CheckedMs;
    }

    /// <param name="afc">The first connection. PhoneFiles owns it from here on.</param>
    /// <param name="reconnect">Opens a new connection to the same phone, or throws.</param>
    /// <param name="connectBackground">Opens the second connection to the same phone. Defaults to <paramref name="reconnect"/>.</param>
    public PhoneFiles(AfcClient afc, Func<AfcClient> reconnect, string rootPath, Func<AfcClient>? connectBackground = null)
    {
        _afc = afc;
        _reconnect = reconnect;
        _connectBackground = connectBackground ?? reconnect;
        try
        {
            var info = Guard($"stat {rootPath}", () => _afc.GetFileInfo(rootPath));
            Root = ToEntry("", rootPath, info) is { IsDirectory: true } root
                ? root
                : throw new IOException($"{rootPath} on the device is not a folder");
        }
        catch
        {
            _afc.Dispose();
            throw;
        }
    }

    public Entry Root { get; }

    /// <summary>Put before "reading ..." in the log's Activity started lines, e.g. "VLC: " on the apps drive.</summary>
    public string LogLabel { get; init; } = "";

    /// <summary>Where each finished burst's rate goes, for Settings' "Last observed data rates".</summary>
    public CopyRates Rates { get; init; } = CopyRates.Shared;

    /// <summary>
    /// True where files can be rewritten after they are listed: an app's shared Documents. Each file is then asked for
    /// its size and time before it is opened on the phone (one more round trip per open), and a folder that changed is
    /// read again in full. False for the camera roll, where a photo never changes once written, so a changed folder
    /// costs one round trip plus one per new photo.
    /// </summary>
    public bool FilesChange { get; init; }

    /// <summary>
    /// How long a folder's listing is used before the phone is asked whether the folder changed (one round trip).
    /// Without this, a photo taken while the phone is plugged in, or a file an app saves, would not appear until
    /// "Refresh file list".
    /// </summary>
    internal long ListingCheckMs { get; init; } = 10_000;

    /// <summary>Folder lists kept on disk between mounts (the camera roll only), or null.</summary>
    public ListingStore? Store { get; init; }

    /// <summary>Writes the folder lists to disk if they changed. The tray loop calls it every 3 s, and the unmount once.</summary>
    public void SaveListings() => Store?.Save();

    /// <summary>
    /// From this many files to ask about, a folder listing also uses the two background connections. Below it the
    /// time to open them is more than they save.
    /// </summary>
    internal int ParallelStatMin { get; init; } = 256;

    /// <summary>True once the connection is lost and could not be re-established; the session must be rebuilt.</summary>
    public bool Broken => _broken;

    /// <summary>True while a lost connection is being re-established. The drive stays mounted meanwhile.</summary>
    public bool Reconnecting => _reconnecting;

    /// <summary>True while the phone connections are closed by <see cref="Suspend"/>.</summary>
    public bool Suspended => _suspended;

    /// <summary>Bytes held in the shared block cache, for the harness.</summary>
    internal long CachedBytes => _cache.Bytes;

    /// <summary>Folders whose listing is held in memory, for the harness.</summary>
    internal int ListingCount => _listings.Count;

    /// <summary>Resolves a WinFsp path such as "\100APPLE\IMG_0001.HEIC", ignoring case.</summary>
    public Entry? Resolve(string fsPath, out bool parentMissing)
    {
        Entry? found = Walk(fsPath, out parentMissing);
        // Where files change, a file is confirmed with the device before a program opens it, at most every 10 s.
        // If it changed, its folder was dropped (Invalidate), so a second walk lists it again and finds the file as
        // it is now, with its new size, or not at all.
        if (found == null || !FilesChange || found.IsDirectory || StillAsListed(found)) return found;
        return Walk(fsPath, out parentMissing);
    }

    private Entry? Walk(string fsPath, out bool parentMissing)
    {
        parentMissing = false;
        string[] parts = fsPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        Entry current = Root;
        for (int i = 0; i < parts.Length; i++)
        {
            if (!current.IsDirectory || !GetListing(current).ByName.TryGetValue(parts[i], out var next))
            {
                parentMissing = i < parts.Length - 1 || !current.IsDirectory;
                return null;
            }
            current = next;
        }
        return current;
    }

    /// <summary>Children sorted case-insensitively, the order WinFsp directory markers rely on.</summary>
    public IReadOnlyList<Entry> List(Entry directory) => GetListing(directory).Sorted;

    /// <summary>
    /// Serves a program's read. In order: from the block already in memory; from the next block, fetched (or still
    /// being fetched) in the background; otherwise straight from the phone. A program reading front to back keeps
    /// one block in hand and the next on its way, so it rarely waits for the phone.
    /// </summary>
    public int Read(OpenFile file, long offset, IntPtr buffer, int count)
    {
        long use = Interlocked.Increment(ref _useCounter);
        if (file.Phone is PhoneHandle inUse) Volatile.Write(ref inUse.LastUsed, use);
        if (ScanAhead > 0) NoteScan(file.Entry, offset, count);

        bool frontToBack = false, first = true, aheadChecked = false;
        long waitTicks = 0;
        while (true)
        {
            Task<byte[]?>? pending = null;
            bool isTail = false, served;
            lock (file.Sync)
            {
                if (first)
                {
                    first = false;
                    frontToBack = offset == file.NextOffset;
                    file.FrontToBack = frontToBack;
                    file.NextOffset = offset + count;
                }
                served = TryServe(file, offset, buffer, count);
                if (served)
                {
                    // Copied out. Counted below, outside the lock.
                }
                else if (file.Prefetch is Task<byte[]?> next && offset >= file.PrefetchOffset &&
                    offset < file.PrefetchOffset + file.PrefetchLength)
                {
                    pending = next;
                }
                else if (file.Tail is Task<byte[]?> tail && offset >= file.TailOffset &&
                         offset + count <= file.TailOffset + file.TailLength)
                {
                    pending = tail;
                    isTail = true;
                }
            }

            if (served)
            {
                NoteActivity("reading", file.Entry.AfcPath, 1, count, 0, 0, waitTicks: waitTicks);
                ReadTrace.Write("read", file.Entry.AfcPath, offset, count, waitTicks > 0 ? "prefetched" : "memory",
                    waitTicks: waitTicks);
                return count;
            }
            if (isTail)
            {
                // The file's end is on its way over the second connection; it lands in the shared cache.
                long tailWait = Stopwatch.GetTimestamp();
                pending!.GetAwaiter().GetResult(); // BackgroundFetch returns null rather than throwing
                waitTicks += Stopwatch.GetTimestamp() - tailWait;
                lock (file.Sync)
                {
                    if (file.Tail == pending) file.Tail = null;
                }
                continue; // now a cache hit, or, if that fetch failed, a read from the phone
            }
            if (pending == null)
            {
                // Another handle, or this one before it jumped elsewhere in the file, may have fetched this already.
                // Copied straight out, not kept on the handle: a handle served only from the cache holds no phone
                // handle, so the 32-handle limit would never drop a block kept on it, and programs that keep
                // hundreds of files open would pin hundreds of blocks.
                if (!_cache.TryGet(file.Entry, offset, count, out long blockOffset, out byte[] cached))
                {
                    // ScanAhead: this part of the file may be on its way over a background connection.
                    if (ScanAhead > 0 && !aheadChecked)
                    {
                        aheadChecked = true;
                        if (AheadInFlight(file.Entry, offset, count) is Task<byte[]?> ahead)
                        {
                            long aheadWait = Stopwatch.GetTimestamp();
                            ahead.GetAwaiter().GetResult();
                            waitTicks += Stopwatch.GetTimestamp() - aheadWait;
                        }
                        continue; // look in the cache once more: a fetch may have landed between the two checks
                    }
                    break;
                }
                Marshal.Copy(cached, (int)(offset - blockOffset), buffer, count);
                Interlocked.Add(ref _bytesRead, count);
                NoteActivity("reading", file.Entry.AfcPath, 1, count, 0, 0, waitTicks: waitTicks);
                ReadTrace.Write("read", file.Entry.AfcPath, offset, count, "cache", waitTicks: waitTicks);
                return count;
            }

            // That block is on its way: wait for it rather than asking the phone a second time.
            long waitStart = Stopwatch.GetTimestamp();
            byte[]? block = pending.GetAwaiter().GetResult(); // null rather than an exception when the fetch failed
            waitTicks += Stopwatch.GetTimestamp() - waitStart;
            lock (file.Sync)
            {
                if (file.Prefetch == pending)
                {
                    file.Prefetch = null;
                    if (block is { Length: > 0 })
                    {
                        file.Ahead = block;
                        file.AheadOffset = file.PrefetchOffset;
                    }
                }
            }
            if (block is not { Length: > 0 }) break; // the background fetch failed or was cancelled: fetch it here
        }
        return ReadFromPhone(file, offset, buffer, count, frontToBack, waitTicks);
    }

    /// <summary>Copies the read out of the block in memory if it lies inside it. Caller holds file.Sync.</summary>
    private bool TryServe(OpenFile file, long offset, IntPtr buffer, int count)
    {
        if (file.Ahead is not byte[] ahead || offset < file.AheadOffset || offset + count > file.AheadOffset + ahead.Length)
            return false;
        Marshal.Copy(ahead, (int)(offset - file.AheadOffset), buffer, count);
        Interlocked.Add(ref _bytesRead, count);
        if (offset + count >= (long)file.Entry.Size) DropBlocks(file); // read to the end: nothing left worth keeping
        else StartPrefetch(file);
        return true;
    }

    /// <summary>The read is in no block DiD has: ask the phone now, while the program waits.</summary>
    private int ReadFromPhone(OpenFile file, long offset, IntPtr buffer, int count, bool frontToBack, long waitTicks)
    {
        long started = Stopwatch.GetTimestamp();
        int fetch;
        // A first read of the file, or a jump within it, fetches what was asked for (at least 64 KB). Only a program
        // that carries on reading where it left off gets more, doubling each time.
        bool continuing = frontToBack && offset > 0;
        lock (file.Sync)
        {
            int byRequest = (int)Math.Clamp((long)count, FirstFetch, MaxReadAhead);
            file.Window = continuing ? Math.Clamp(Math.Max(file.Window * 2, byRequest), MinReadAhead, MaxReadAhead) : byRequest;
            fetch = (int)Math.Max(count, Math.Min(file.Window, (long)file.Entry.Size - offset));
            // Started before this read goes to the phone, so both travel at once.
            if (offset == 0 && !continuing) StartTailFetch(file, fetch);
        }

        Fetched fetched;
        Interlocked.Increment(ref _gateWaiters); // a folder listing in progress lets this read in (LetReadersIn)
        lock (_gate)
        {
            Interlocked.Decrement(ref _gateWaiters);
            fetched = Guard($"read of {file.Entry.AfcPath} at {offset}", () => FetchBlock(file, offset, fetch));
        }

        byte[] data = fetched.Block;
        _cache.Add(file.Entry, offset, data);
        int read = Math.Min(count, data.Length);
        Marshal.Copy(data, 0, buffer, read);
        lock (file.Sync)
        {
            if (!file.Closed)
            {
                // A background fetch for somewhere other than straight after this block is no use now.
                if (file.Prefetch != null && file.PrefetchOffset != offset + data.Length) CancelPrefetch(file);
                file.Ahead = data;
                file.AheadOffset = offset;
                if (offset + read >= (long)file.Entry.Size) DropBlocks(file);
                else StartPrefetch(file);
            }
        }

        Interlocked.Add(ref _bytesRead, read);
        long elapsed = Stopwatch.GetTimestamp() - started;
        NoteActivity("reading", file.Entry.AfcPath, 1, read, fetched.Opened, 0,
            fetched.PhoneReads, data.Length, fetched.PhoneTicks, waitTicks + elapsed);
        ReadTrace.Write("read", file.Entry.AfcPath, offset, count, fetched.Opened > 0 ? "phone+open" : "phone",
            data.Length, fetched.PhoneTicks, waitTicks + elapsed);
        if (Stopwatch.GetElapsedTime(started) > SlowRead)
            Log.Info($"Slow read: {data.Length} bytes of {file.Entry.AfcPath} took {Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s");
        return read;
    }

    /// <summary>
    /// Starts fetching the block after the one in memory, in the background, for a program reading front to back.
    /// Each block is twice the last, up to 4 MB. Caller holds file.Sync.
    /// </summary>
    private void StartPrefetch(OpenFile file)
    {
        if (!file.FrontToBack || file.Closed || _broken || file.Prefetch != null || file.Ahead is not byte[] ahead) return;
        if (file.NextOffset < PrefetchAfter) return; // not yet clear the program wants more than the start of the file
        long next = file.AheadOffset + ahead.Length;
        long remaining = (long)file.Entry.Size - next;
        if (remaining <= 0) return;
        file.Window = Math.Clamp(file.Window * 2, MinReadAhead, MaxReadAhead);
        int size = (int)Math.Min(file.Window, remaining);
        int id = ++file.PrefetchId;
        file.PrefetchOffset = next;
        file.PrefetchLength = size;
        file.Prefetch = EnqueueFetch(_prefetchLane, new FetchJob
        {
            Entry = file.Entry, Offset = next, Size = size, Kind = "prefetch", File = file, PrefetchId = id,
        });
    }

    /// <summary>Hands a fetch to a background connection's thread, starting the thread if it has ended.</summary>
    private Task<byte[]?> EnqueueFetch(Lane lane, FetchJob job)
    {
        lock (lane.QueueGate)
        {
            lane.Queue.Enqueue(job);
            if (lane.WorkerRunning)
            {
                Monitor.Pulse(lane.QueueGate);
            }
            else
            {
                lane.WorkerRunning = true;
                new Thread(() => LaneWorker(lane)) { IsBackground = true, Name = "DiD background fetch" }.Start();
            }
        }
        return job.Done.Task;
    }

    /// <summary>Makes a background connection's fetches one after another. Every job taken is completed, whatever happens.</summary>
    private void LaneWorker(Lane lane)
    {
        while (true)
        {
            FetchJob job;
            bool behind;
            lock (lane.QueueGate)
            {
                while (lane.Queue.Count == 0)
                {
                    // Unmounted, or nothing asked for 30 s: the thread ends, and with it its hold on this PhoneFiles.
                    if (lane.Stopping || (!Monitor.Wait(lane.QueueGate, LaneIdleMs) && lane.Queue.Count == 0))
                    {
                        lane.WorkerRunning = false;
                        return;
                    }
                }
                job = lane.Queue.Dequeue();
                behind = lane.Queue.Count > 0;
            }

            byte[]? block = null;
            try
            {
                if (StillWanted(job, behind)) block = BackgroundFetch(lane, job.Entry, job.Offset, job.Size, job.Kind);
            }
            catch (Exception ex)
            {
                Log.Info($"A background fetch of {job.Entry.AfcPath} failed: {ex.GetType().Name}: {ex.Message}");
            }
            job.Done.TrySetResult(block);
        }
    }

    /// <summary>Whether a queued fetch is still worth a round trip to the phone.</summary>
    private static bool StillWanted(FetchJob job, bool behind)
    {
        if (job.File is not OpenFile file) return true;
        lock (file.Sync)
        {
            // A prefetch cancelled before it started: closed, read to the end, or its handle closed to make room.
            if (job.Kind == "prefetch") return !file.Closed && file.PrefetchId == job.PrefetchId;
            // The end of a file since closed: a program often opens a photo again for it, so it is still fetched,
            // unless newer requests are waiting behind it.
            return !(file.Closed && behind);
        }
    }

    /// <summary>
    /// ScanAhead: notes a program's read, and once it has looked at three files in a row in their folder's order,
    /// queues the start and end of the files after them.
    /// </summary>
    private void NoteScan(Entry entry, long offset, int count)
    {
        long end = offset + count;
        long size = (long)entry.Size;
        // Past the start and not near the end: the program is reading the file, not looking at it.
        bool beyond = end > PrefetchAfter && offset < size - 4 * TailSize;
        lock (_scanGate)
        {
            if (ReferenceEquals(entry, _scanEntry))
            {
                if (beyond) _scanRun = 0;
                // Only what joins on to the start counts as the start; a small file's end does not.
                else if (end <= PrefetchAfter && offset <= _scanReach) _scanReach = Math.Max(_scanReach, end);
                return;
            }
            if (offset != 0) return; // the end of a file looked at earlier

            int slash = entry.AfcPath.LastIndexOf('/');
            string folder = slash <= 0 ? "/" : entry.AfcPath[..slash];
            if (!_listings.TryGetValue(folder, out Listing? listing)) return;
            List<Entry> sorted = listing.Sorted;
            int index = PhoneFileSystem.After(sorted, entry.Name) - 1;
            if (index < 0 || !ReferenceEquals(sorted[index], entry)) return;

            bool next = _scanRun > 0 && folder == _scanFolder && index == _scanIndex + 1;
            long reach = _scanReach; // how much of its start the program used of the file before this one
            if (!next) _scanQueuedTo = index;
            _scanRun = beyond ? 0 : next ? _scanRun + 1 : 1;
            _scanEntry = entry;
            _scanFolder = folder;
            _scanIndex = index;
            _scanReach = beyond ? 0 : end;
            if (_scanRun < ScanRunMin) return;

            int head = (int)Math.Clamp((reach + FirstFetch - 1) / FirstFetch * FirstFetch, FirstFetch, PrefetchAfter);
            _aheadJobs.RemoveAll(job => job.Done.Task.IsCompleted);
            int last = Math.Min(index + ScanAhead, sorted.Count - 1);
            for (int i = Math.Max(index, _scanQueuedTo) + 1; i <= last; i++)
            {
                Entry ahead = sorted[i];
                long aheadSize = (long)ahead.Size;
                if (ahead.IsDirectory || aheadSize == 0) continue;
                int headSize = (int)Math.Min(head, aheadSize);
                if (!_cache.TryGet(ahead, 0, 1, out _, out _)) QueueAhead(_prefetchLane, ahead, 0, headSize);
                if (aheadSize - TailSize > headSize) QueueAhead(_tailLane, ahead, aheadSize - TailSize, TailSize);
            }
            _scanQueuedTo = Math.Max(_scanQueuedTo, last);
        }
    }

    /// <summary>Caller holds _scanGate.</summary>
    private void QueueAhead(Lane lane, Entry entry, long offset, int size)
    {
        var job = new FetchJob { Entry = entry, Offset = offset, Size = size, Kind = "ahead" };
        _aheadJobs.Add(job);
        EnqueueFetch(lane, job);
    }

    /// <summary>A ScanAhead fetch covering this read that has not finished yet, or null.</summary>
    private Task<byte[]?>? AheadInFlight(Entry entry, long offset, int count)
    {
        lock (_scanGate)
        {
            foreach (FetchJob job in _aheadJobs)
                if (ReferenceEquals(job.Entry, entry) && offset >= job.Offset && offset + count <= job.Offset + job.Size &&
                    !job.Done.Task.IsCompleted)
                    return job.Done.Task;
        }
        return null;
    }

    /// <summary>
    /// When a program first reads a file's start, fetches the file's end on its own connection at the same time, so
    /// it is usually ready when the program asks for it. Caller holds file.Sync.
    /// </summary>
    private void StartTailFetch(OpenFile file, long startCovered)
    {
        long size = (long)file.Entry.Size;
        long tailOffset = size - TailSize;
        if (file.Tail != null || file.Closed || _broken || tailOffset <= startCovered) return;
        if (_cache.TryGet(file.Entry, tailOffset, TailSize, out _, out _)) return;
        if (ScanAhead > 0 && AheadInFlight(file.Entry, tailOffset, TailSize) != null) return; // already on its way
        file.TailOffset = tailOffset;
        file.TailLength = TailSize;
        file.Tail = EnqueueFetch(_tailLane, new FetchJob
        {
            Entry = file.Entry, Offset = tailOffset, Size = TailSize, Kind = "tail", File = file,
        });
    }

    /// <summary>
    /// Reads a block on one of the extra connections, opening and closing its own handle, and puts it in the shared
    /// cache. Returns null instead of throwing: the program's own read then asks the phone on the main connection, and
    /// any error is reported there.
    /// </summary>
    private byte[]? BackgroundFetch(Lane lane, Entry entry, long offset, int size, string kind)
    {
        // Suspended: only a program's own read reopens the connections, so a fetch left over from before stays closed.
        if (_broken || _suspended || _closing.IsCancellationRequested) return null;
        Interlocked.Increment(ref lane.Waiters); // a folder listing using this lane lets the fetch in (StatOnLane)
        lock (lane.Gate)
        {
            Interlocked.Decrement(ref lane.Waiters);
            if (_broken || _suspended) return null; // disposed or suspended while this waited
            try
            {
                if (lane.Afc == null)
                {
                    if (Environment.TickCount64 - lane.FailedAtMs < (long)BackgroundRetryPause.TotalMilliseconds) return null;
                    lane.Afc = _connectBackground();
                }

                AfcClient afc = lane.Afc;
                long started = Stopwatch.GetTimestamp();
                ulong handle = afc.OpenRead(entry.AfcPath);
                int phoneReads = 0;
                byte[] block;
                try
                {
                    if (offset > 0) afc.Seek(handle, offset);
                    block = ReadFully(afc, handle, size, ref phoneReads);
                }
                finally
                {
                    afc.Close(handle);
                }
                long ticks = Stopwatch.GetTimestamp() - started;

                _cache.Add(entry, offset, block);
                NoteActivity(kind, entry.AfcPath, 0, 0, 0, 0, phoneReads, block.Length, ticks);
                ReadTrace.Write(kind, entry.AfcPath, offset, size, "phone", block.Length, ticks);
                return block;
            }
            catch (Exception ex)
            {
                if (lane.Afc == null || IsConnectionFailure(ex))
                {
                    // Not worth a reconnect loop: the main connection handles a lost phone. Try again later.
                    try { lane.Afc?.Dispose(); }
                    catch (Exception) { /* already dead */ }
                    lane.Afc = null;
                    lane.FailedAtMs = Environment.TickCount64;
                }
                return null;
            }
        }
    }

    /// <summary>Reads up to <paramref name="size"/> bytes; the phone may answer with less per request.</summary>
    private static byte[] ReadFully(AfcClient afc, ulong handle, int size, ref int phoneReads)
    {
        byte[] first = afc.Read(handle, size);
        phoneReads++;
        if (first.Length == 0 || first.Length >= size) return first;
        using var more = new MemoryStream(size);
        more.Write(first);
        while (more.Length < size)
        {
            byte[] chunk = afc.Read(handle, size - (int)more.Length);
            phoneReads++;
            if (chunk.Length == 0) break;
            more.Write(chunk);
        }
        return more.ToArray();
    }

    private readonly record struct Fetched(byte[] Block, int Opened, int PhoneReads, long PhoneTicks);

    /// <summary>Reads <paramref name="size"/> bytes at <paramref name="offset"/> from the phone. Caller holds _gate.</summary>
    private Fetched FetchBlock(OpenFile file, long offset, int size)
    {
        int opened = 0;
        PhoneHandle? phone = file.Phone;
        if (phone == null || phone.Closed)
        {
            // Another open handle of the same file may have it open on the phone already.
            if (!_phoneOpen.TryGetValue(file.Entry, out phone))
            {
                if (FilesChange) CheckStillAsListed(file.Entry);
                phone = OpenOnPhone(file.Entry);
                _filesOpened++;
                opened = 1;
            }
            if (!file.Closed)
            {
                if (phone.Users.Count >= MaxUsersPerHandle) Detach(phone.Users[0], phone);
                phone.Users.Add(file);
                file.Phone = phone;
            }
        }
        Volatile.Write(ref phone.LastUsed, Interlocked.Increment(ref _useCounter));

        long started = Stopwatch.GetTimestamp();
        int phoneReads = 0;
        try
        {
            if (phone.Position != offset)
            {
                _afc.Seek(phone.Handle, offset);
                phone.Position = offset;
            }

            byte[] block = ReadFully(_afc, phone.Handle, size, ref phoneReads);
            phone.Position += block.Length;
            return new Fetched(block, opened, phoneReads, Stopwatch.GetTimestamp() - started);
        }
        catch
        {
            phone.Position = -1; // unknown after a failure part-way: force a seek next time
            throw;
        }
    }

    /// <summary>An open handle stops reading through a phone handle and gives up its blocks. Caller holds _gate.</summary>
    private static void Detach(OpenFile file, PhoneHandle phone)
    {
        phone.Users.Remove(file);
        file.Phone = null;
        lock (file.Sync) DropBlocks(file);
    }

    /// <summary>
    /// Asks the device whether a file is still the one that was listed (apps drive), unless it said so within the
    /// last <see cref="ListingCheckMs"/>. If its size or time differ, or it is gone, its cached blocks are dropped and
    /// its folder is listed again on next use, so the next program to open it sees the new size and reads only new
    /// data. Otherwise blocks fetched before the change would stay in the cache, and a rewritten file could be read
    /// as a mix of old and new. Waits for the phone: a wrong answer here is worse than a late one.
    /// Not covered: a file rewritten within 10 s of the last check, or while a program is reading it.
    /// </summary>
    private bool StillAsListed(Entry entry)
    {
        if (Environment.TickCount64 - Volatile.Read(ref entry.VerifiedMs) < ListingCheckMs) return true;
        Interlocked.Increment(ref _gateWaiters);
        lock (_gate)
        {
            Interlocked.Decrement(ref _gateWaiters);
            if (_broken) return true; // nothing to ask; reads fail on their own
            try
            {
                return Guard($"stat {entry.AfcPath}", () => CheckStillAsListed(entry));
            }
            catch (AfcException)
            {
                return false; // gone: CheckStillAsListed dropped its folder
            }
            catch (Exception)
            {
                return true; // the connection is lost for good; the session is about to be rebuilt
            }
        }
    }

    /// <summary>The check itself, also made before a file is opened on the phone. Caller holds _gate, inside Guard.</summary>
    private bool CheckStillAsListed(Entry entry)
    {
        if (entry.Stale) return false; // already found and logged; a handle still on it reads what is there now
        if (Environment.TickCount64 - Volatile.Read(ref entry.VerifiedMs) < ListingCheckMs) return true;
        Dictionary<string, string> info;
        try
        {
            info = _afc.GetFileInfo(entry.AfcPath);
        }
        catch (AfcException)
        {
            Invalidate(entry, "is no longer on the device as listed");
            throw;
        }
        ulong size = ParseULong(info, "st_size");
        if (size == entry.Size && NanosecondsToFileTime(info.GetValueOrDefault("st_mtime")) == entry.WriteTime)
        {
            Volatile.Write(ref entry.VerifiedMs, Environment.TickCount64);
            return true;
        }
        Invalidate(entry, $"changed on the device since it was listed ({entry.Size:N0} bytes then, {size:N0} now)");
        return false;
    }

    /// <summary>Caller holds _gate.</summary>
    private void Invalidate(Entry entry, string what)
    {
        entry.Stale = true;
        _cache.Remove(entry);
        // A file replaced under the same name is a new file on the phone; a handle opened before would go on reading
        // the old one. Closed here, it is opened again by name on the next read.
        if (_phoneOpen.TryGetValue(entry, out PhoneHandle? phone))
        {
            try { ClosePhoneHandle(phone); }
            catch (AfcException) { /* gone with the file */ }
        }
        int slash = entry.AfcPath.LastIndexOf('/');
        _listings.TryRemove(slash <= 0 ? "/" : entry.AfcPath[..slash], out _);
        Log.Info($"{LogLabel}{entry.AfcPath} {what}; its folder is listed again on next use");
    }

    /// <summary>Forgets the blocks in memory and any background fetch. Caller holds file.Sync.</summary>
    private static void DropBlocks(OpenFile file)
    {
        file.Ahead = null;
        file.Tail = null; // a fetch still running lands in the shared cache and is not kept here
        CancelPrefetch(file);
    }

    private static void CancelPrefetch(OpenFile file)
    {
        file.Prefetch = null;
        file.PrefetchId++;
    }

    /// <summary>A new open handle on the drive (WinFsp Open). Nothing is opened on the phone until the first read.</summary>
    public OpenFile Open(Entry entry)
    {
        Interlocked.Increment(ref _windowsOpen);
        ReadTrace.Write("open", entry.AfcPath);
        return new OpenFile { Entry = entry };
    }

    public void Close(OpenFile file)
    {
        Interlocked.Decrement(ref _windowsOpen);
        ReadTrace.Write("close", file.Entry.AfcPath);
        lock (_gate)
        {
            lock (file.Sync)
            {
                file.Closed = true;
                DropBlocks(file);
            }
            if (file.Phone is not PhoneHandle phone) return;
            Detach(file, phone);
            // On the camera roll the file stays open on the phone for the next open handle of it (a program may open
            // one photo several times), until it is the least recently used of 32. Where files change it is closed
            // with its last open handle: a file replaced under the same name must be opened again by name.
            // A handle from a lost connection died with it.
            if (!FilesChange || phone.Users.Count > 0 || phone.Closed || _broken) return;
            try { ClosePhoneHandle(phone); }
            catch (Exception ex) { Log.Info($"AFC close of {file.Entry.AfcPath} failed: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Opens the file on the phone, first closing the least recently used handle if DiD already holds
    /// <see cref="MaxPhoneHandles"/>. Caller holds _gate.
    /// </summary>
    private PhoneHandle OpenOnPhone(Entry entry)
    {
        PhoneHandle? closeWithOpen = null;
        while (_phoneOpen.Count >= MaxPhoneHandles)
        {
            PhoneHandle? oldest = null;
            foreach (PhoneHandle p in _phoneOpen.Values)
                if (oldest == null || Volatile.Read(ref p.LastUsed) < Volatile.Read(ref oldest.LastUsed)) oldest = p;
            if (PipelineCloseOpen && _phoneOpen.Count == MaxPhoneHandles)
            {
                ForgetPhoneHandle(oldest!); // its close travels with the open below
                closeWithOpen = oldest;
                break;
            }
            try { ClosePhoneHandle(oldest!); }
            catch (AfcException ex) { Log.Info($"AFC close of {oldest!.Entry.AfcPath} failed: {ex.Message}"); }
        }

        ulong handle;
        try
        {
            if (closeWithOpen != null)
            {
                handle = _afc.CloseAndOpenRead(closeWithOpen.Handle, entry.AfcPath, out AfcException? closeError);
                if (closeError != null) Log.Info($"AFC close of {closeWithOpen.Entry.AfcPath} failed: {closeError.Message}");
            }
            else
            {
                handle = _afc.OpenRead(entry.AfcPath);
            }
        }
        catch (AfcException ex) when (ex.Code == AfcClient.ErrorNoResources)
        {
            Log.Info($"The phone refused to open {entry.AfcPath} (no resources) while iDryve held {_phoneOpen.Count} files " +
                     $"open on it and Windows had {Volatile.Read(ref _windowsOpen)} open on the drive. Closing iDryve's and retrying");
            foreach (PhoneHandle p in new List<PhoneHandle>(_phoneOpen.Values))
            {
                try { ClosePhoneHandle(p); }
                catch (AfcException closeError) { Log.Info($"AFC close of {p.Entry.AfcPath} failed: {closeError.Message}"); }
            }
            handle = _afc.OpenRead(entry.AfcPath);
        }
        var phone = new PhoneHandle { Entry = entry, Handle = handle };
        _phoneOpen[entry] = phone;
        _phoneHandles = _phoneOpen.Count;
        return phone;
    }

    /// <summary>
    /// Closes a file on the phone and drops the read-ahead blocks of the open handles that used it; both come back on
    /// the next read. Dropping the blocks matters: files Windows keeps open but no longer reads would otherwise each
    /// pin up to 4 MB.
    /// Caller holds _gate.
    /// </summary>
    private void ClosePhoneHandle(PhoneHandle phone)
    {
        ForgetPhoneHandle(phone); // first: if the close fails the handle is still gone from the table
        _afc.Close(phone.Handle);
    }

    /// <summary>Takes a phone handle out of use without closing it on the phone. Caller holds _gate.</summary>
    private void ForgetPhoneHandle(PhoneHandle phone)
    {
        // Only if the table still holds this one: after a reconnect the entry may have a newer handle.
        if (_phoneOpen.TryGetValue(phone.Entry, out PhoneHandle? current) && ReferenceEquals(current, phone))
            _phoneOpen.Remove(phone.Entry);
        _phoneHandles = _phoneOpen.Count;
        phone.Closed = true;
        foreach (OpenFile f in phone.Users)
        {
            f.Phone = null;
            lock (f.Sync) DropBlocks(f);
        }
        phone.Users.Clear();
    }

    /// <summary>For the log: whether files are being closed (Windows) and how many handles DiD holds (phone).</summary>
    private string OpenNow() =>
        $"; open now: {Volatile.Read(ref _windowsOpen)} in Windows, {Volatile.Read(ref _phoneHandles)} on the phone";

    /// <summary>
    /// The phone's storage, asked at most every 30 s. Once it has been asked, a call never waits for a busy phone: it
    /// returns the last figures. A reconnect can hold _gate for up to 30 s, and the tray loop asks every 3 s while
    /// holding its session lock, so waiting here would hide "reconnecting" and could make Exit hang that long.
    /// </summary>
    public (ulong Total, ulong Free) GetSpace()
    {
        if (!_broken && Environment.TickCount64 - Volatile.Read(ref _spaceAskedMs) > SpaceMaxAgeMs)
        {
            bool entered = false;
            try
            {
                if (_spaceAsked) Monitor.TryEnter(_gate, ref entered);
                else Monitor.Enter(_gate, ref entered); // the first call waits: the mount needs real figures
                if (entered && !_broken && Environment.TickCount64 - Volatile.Read(ref _spaceAskedMs) > SpaceMaxAgeMs)
                {
                    try
                    {
                        var info = Guard("device info", () => _afc.GetDeviceInfo());
                        _space = new Space(ParseULong(info, "FSTotalBytes"), ParseULong(info, "FSFreeBytes"));
                    }
                    catch (Exception ex)
                    {
                        Log.Info($"AFC device info failed: {ex.Message}");
                    }
                    // Also after a failure: asked again in 30 s, not on every call (the tray asks every 3 s).
                    Volatile.Write(ref _spaceAskedMs, Environment.TickCount64);
                    _spaceAsked = true;
                }
            }
            finally
            {
                if (entered) Monitor.Exit(_gate);
            }
        }
        Space space = _space;
        return (space.Total, space.Free);
    }

    public void ClearCache()
    {
        _listings.Clear();
        _cache.Clear();
        Store?.Clear(); // "Refresh file list" asks the device about every file again
    }

    /// <summary>
    /// A log line about reading from the drive, or null when there is nothing to say:
    /// "Activity:" with the burst's totals once the drive has been idle for <paramref name="idle"/>, otherwise
    /// "Activity (last N s):" for each <paramref name="every"/> in which something was read, with the burst total so far.
    /// </summary>
    public string? TakeActivitySummary(TimeSpan idle, TimeSpan every)
    {
        string? line;
        lock (_activityGate)
        {
            if (_burst.Empty) return null;
            long now = Stopwatch.GetTimestamp();

            if (Stopwatch.GetElapsedTime(_lastActivity, now) < idle)
            {
                TimeSpan span = Stopwatch.GetElapsedTime(_intervalStart, now);
                if (span < every) return null;
                string? status = _interval.Empty
                    ? null // nothing read in this interval; the burst ends once idle reaches the limit
                    : $"Activity (last {span.TotalSeconds:F0} s): {_interval.Describe(span)}. " +
                      $"So far: {_burst.Files} files, {Size(_burst.Bytes)} in " +
                      $"{Duration(Stopwatch.GetElapsedTime(_burstStart, now))}{OpenNow()}";
                _interval.Clear();
                _intervalStart = now;
                return status;
            }

            TimeSpan whole = Stopwatch.GetElapsedTime(_burstStart, _lastActivity);
            // Every block from the phone is a new array of up to 4 MB. This figure shows whether pooling the blocks
            // would be worth doing. It is for all of DiD, both drives.
            TimeSpan collecting = GC.GetTotalPauseDuration() - _burstGcPause;
            string gc = $"; garbage collection paused iDryve for {collecting.TotalMilliseconds:N0} ms" +
                        (whole.TotalMilliseconds >= 1 ? $" ({collecting.TotalMilliseconds * 100 / whole.TotalMilliseconds:F1}% of the time)" : "");
            line = $"Activity: {_burst.Describe(whole, ReadingTime())}{OpenNow()}{gc}";
            Rates.Note(_burst.Bytes, ReadingTime(), _lastReadAt.ToLocalTime());
            _burst.Clear();
            _interval.Clear();
        }
        FreeIdleMemory(); // outside _activityGate: it takes _gate, and _gate is held around NoteActivity
        return line;
    }

    /// <summary>
    /// When a burst of reading has ended: drops the shared block cache (up to 64 MB) and the read-ahead blocks of the
    /// files still open on the phone (up to 4 MB each, 32 files). Otherwise both would stay until the next copy pushed
    /// them out or the drive was unmounted. The open files' blocks are skipped while the phone is busy.
    /// </summary>
    private void FreeIdleMemory()
    {
        _cache.Clear();
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            foreach (PhoneHandle phone in _phoneOpen.Values)
                foreach (OpenFile f in phone.Users)
                    lock (f.Sync) DropBlocks(f);
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    /// <summary>The burst still going, for Settings' "Current copy" line, or null when the drive is idle. Any thread.</summary>
    public Burst? RunningBurst()
    {
        lock (_activityGate)
            return _burst.Empty ? null : new Burst(_burst.Bytes, ReadingTime());
    }

    /// <summary>Caller holds _activityGate. Zero until a read has returned bytes.</summary>
    private TimeSpan ReadingTime() =>
        _burst.Bytes == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_firstRead, _lastRead);

    /// <param name="verb">What touched the drive, with <paramref name="path"/>: "reading" /DCIM/100APPLE/IMG_0001.HEIC.
    /// Logged when it starts a burst; kept apart so that no new string is built on every read.</param>
    /// <param name="programReads">Read requests from programs (1 per call to <see cref="Read"/>); 0 for a background fetch.</param>
    /// <param name="waitTicks">Stopwatch ticks the program spent waiting for the phone during this read.</param>
    private void NoteActivity(string verb, string path, int programReads, long bytes, int files, int folders,
        int phoneReads = 0, long phoneBytes = 0, long phoneTicks = 0, long waitTicks = 0)
    {
        if (programReads > 0)
        {
            Interlocked.Add(ref _programBytes, bytes);
            Interlocked.Exchange(ref _lastProgramReadMs, Environment.TickCount64);
        }
        lock (_activityGate)
        {
            bool byProgram = programReads > 0 || folders > 0;
            // A background fetch counts toward the current burst, but never starts or extends one.
            if (!byProgram && (phoneReads == 0 || _burst.Empty)) return;
            long now = Stopwatch.GetTimestamp();
            if (_burst.Empty)
            {
                _burstStart = now;
                _intervalStart = now;
                _burstGcPause = GC.GetTotalPauseDuration();
                // Straight away, so the log shows a program is using the drive without waiting for the summary.
                Log.Info($"Activity started: {LogLabel}{verb} {path}");
            }
            if (programReads > 0 && bytes > 0)
            {
                // The first read's own wait counts: it started before it returned.
                if (_burst.Bytes == 0) _firstRead = now - waitTicks;
                _lastRead = now;
                _lastReadAt = DateTime.UtcNow;
            }
            _burst.Add(programReads, bytes, files, folders, phoneReads, phoneBytes, phoneTicks, waitTicks);
            _interval.Add(programReads, bytes, files, folders, phoneReads, phoneBytes, phoneTicks, waitTicks);
            if (byProgram) _lastActivity = now;
        }
    }

    internal static string Size(long bytes) =>
        bytes < 1L << 30 ? $"{bytes / 1048576.0:F0} MB" : $"{bytes / 1073741824.0:F2} GB";

    private static string Average(long bytes, long count) =>
        count == 0 ? "-" : bytes / count < 1048576 ? $"{bytes / count / 1024.0:F0} KB" : $"{bytes / count / 1048576.0:F1} MB";

    /// <summary>Stops a reconnect in progress, so an unmount does not wait out the whole window.</summary>
    public void CancelReconnect() => _closing.Cancel();

    /// <summary>
    /// Closes the phone connections and frees the cached blocks, but keeps the folder listings and every open file
    /// valid: the next device call reopens the connection (Guard), and each file reopens on its next read. For an app
    /// folder nobody has used for a while. Unlike Dispose it is safe while Windows still holds files open, which it
    /// does long after programs close them: WinFsp can deliver a Close long after a program closed the file, so
    /// "nothing open in Windows" may never become true and idle app connections would never be closed.
    /// </summary>
    /// <returns>False when nothing was closed: already suspended or broken, or the phone is busy right now (the folder
    /// is in use after all, and the tray loop, which calls this every 3 s, must not wait behind a read).</returns>
    public bool Suspend()
    {
        if (!Monitor.TryEnter(_gate)) return false;
        try
        {
            if (_broken || _suspended) return false;
            try { _afc.Dispose(); }
            catch (Exception) { /* closing it is all that is wanted */ }
            ForgetAllPhoneHandles(); // handles opened on the closed connection are never used or closed again
            _suspended = true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
        CloseLanes();
        _cache.Clear();
        return true;
    }

    /// <summary>Reopens the connection <see cref="Suspend"/> closed. Caller holds _gate. Guard treats a failure as a lost connection.</summary>
    private void Resume()
    {
        _afc = _reconnect();
        _suspended = false;
        _connectedFor.Restart();
        _bytesRead = 0;
        _filesOpened = 0;
    }

    /// <summary>
    /// Safe to call twice. Also drops everything the drive held in memory: the block cache, the folder listings and
    /// the open files' blocks. Windows can still hold files open when the drive is unmounted (see Suspend), and WinFsp
    /// then never closes them, so their OpenFile objects, and through them this PhoneFiles, stay reachable for the
    /// life of the process. Emptied here, what stays reachable is a few hundred bytes per file that was open.
    /// </summary>
    public void Dispose()
    {
        _closing.Cancel(); // never disposed: Cancel must stay safe after Dispose (CancelReconnect, a second Dispose)
        lock (_gate)
        {
            _broken = true;
            try { _afc.Dispose(); }
            catch (Exception) { /* already closed */ }
            ForgetAllPhoneHandles();
            _listings.Clear();
        }
        CloseLanes(); // waits for a background fetch in flight, so nothing is added to the cache after the clear
        foreach (Lane lane in new[] { _prefetchLane, _tailLane })
        {
            lock (lane.QueueGate)
            {
                lane.Stopping = true; // its thread ends once the queue is empty; what is queued completes with null
                Monitor.PulseAll(lane.QueueGate);
            }
        }
        _cache.Clear();
    }

    /// <summary>Caller holds _gate. The handles died with their connection; each file reopens on its next read.</summary>
    private void ForgetAllPhoneHandles()
    {
        foreach (PhoneHandle phone in new List<PhoneHandle>(_phoneOpen.Values)) ForgetPhoneHandle(phone);
        _phoneOpen.Clear();
        _phoneHandles = 0;
    }

    private void CloseLanes()
    {
        foreach (Lane lane in new[] { _prefetchLane, _tailLane })
        {
            lock (lane.Gate)
            {
                try { lane.Afc?.Dispose(); }
                catch (Exception) { /* already closed */ }
                lane.Afc = null;
            }
        }
    }

    private Listing GetListing(Entry directory)
    {
        if (_listings.TryGetValue(directory.AfcPath, out Listing? cached))
        {
            if (_broken || Environment.TickCount64 - Volatile.Read(ref cached.CheckedMs) < ListingCheckMs) return cached;
            // Due for a check, but never worth waiting for: behind a read or a reconnect the list in hand will do, and
            // the next lookup asks again.
            if (!Monitor.TryEnter(_gate)) return cached;
            try { return Recheck(directory, cached); }
            finally { Monitor.Exit(_gate); }
        }
        lock (_gate)
        {
            // Another thread is reading this folder (it gives up _gate between requests): its list will do.
            while (_listingNow.Contains(directory.AfcPath)) Monitor.Wait(_gate);
            return _listings.TryGetValue(directory.AfcPath, out cached) ? cached : ReadListing(directory, null);
        }
    }

    /// <summary>Asks the phone whether the folder changed since it was listed, and lists it again if so. Caller holds _gate.</summary>
    private Listing Recheck(Entry directory, Listing cached)
    {
        if (_broken || Environment.TickCount64 - Volatile.Read(ref cached.CheckedMs) < ListingCheckMs) return cached;
        string path = directory.AfcPath;
        if (_listingNow.Contains(path)) return cached; // being read again right now; the list in hand will do
        string stamp;
        try
        {
            stamp = Guard($"stat {path}", () => _afc.GetFileInfo(path)).GetValueOrDefault("st_mtime", "");
        }
        catch (AfcException ex)
        {
            // The folder itself is gone or unreadable: forget its list, and report it as a first listing would.
            _listings.TryRemove(path, out _);
            Log.Info($"{LogLabel}{path} can no longer be read: {ex.Message}");
            throw;
        }
        catch (Exception)
        {
            return cached; // the connection is lost for good; the session is about to be rebuilt
        }
        if (stamp == cached.Stamp)
        {
            Volatile.Write(ref cached.CheckedMs, Environment.TickCount64);
            return cached;
        }
        return ReadListing(directory, cached);
    }

    /// <summary>
    /// Reads a folder from the phone: one round trip for the names and one per file for its size and times.
    /// With <paramref name="previous"/> (the folder changed since that listing) an entry that is still there is kept
    /// as the same object, so open files and cached blocks stay valid. On the camera roll a kept name is not asked
    /// about again; where files change it is, and it is kept only if its size and time are the same.
    /// Without <paramref name="previous"/>, the list saved on disk at the last mount is used the same way.
    /// Caller holds _gate, and gets it back before this returns, but it is given up in between.
    /// </summary>
    private Listing ReadListing(Entry directory, Listing? previous)
    {
        string path = directory.AfcPath;
        _listingNow.Add(path); // _gate is given up between requests (StatOnMain); nobody else starts on this folder
        try
        {
            return ReadListingNow(directory, previous);
        }
        finally
        {
            _listingNow.Remove(path);
            Monitor.PulseAll(_gate); // threads in GetListing waiting for this folder
        }
    }

    private Listing ReadListingNow(Entry directory, Listing? previous)
    {
        string path = directory.AfcPath;
        long started = Stopwatch.GetTimestamp();
        // Asked before the names: a change between the two calls then shows at the next check instead of being missed.
        string stamp = Guard($"stat {path}", () => _afc.GetFileInfo(path)).GetValueOrDefault("st_mtime", "");

        // What is already known about the folder: the list this one replaces or, on its first listing since the
        // device was plugged in, the list saved on disk the last time (camera roll only).
        Dictionary<string, Entry>? known = previous?.ByName;
        string? knownStamp = previous?.Stamp;
        ulong askAgainFrom = ulong.MaxValue;
        SavedListing? saved = previous == null ? Store?.Get(path) : null;
        if (saved != null)
        {
            known = new Dictionary<string, Entry>(saved.Entries.Count, StringComparer.OrdinalIgnoreCase);
            foreach (SavedEntry s in saved.Entries)
                known.TryAdd(s.Name, new Entry
                {
                    Name = s.Name, AfcPath = Child(path, s.Name), IsDirectory = s.IsDirectory, Size = s.Size,
                    WriteTime = s.WriteTime, CreationTime = s.CreationTime, Owner = this,
                });
            knownStamp = saved.Stamp;
            // A file written in the hour before the list was saved may still have been growing then (a video being
            // recorded), and finishing it does not change the folder's time: its size is asked for again.
            askAgainFrom = saved.SavedUtc.Year > 1700 ? (ulong)saved.SavedUtc.AddHours(-1).ToFileTimeUtc() : 0;
        }

        // Same folder time: nothing was added, removed or renamed, so the names need not be read at all.
        bool sameFolder = known != null && stamp.Length > 0 && stamp == knownStamp;
        List<string> names;
        if (sameFolder)
        {
            names = new List<string>(known!.Count);
            foreach (Entry entry in known.Values) names.Add(entry.Name);
        }
        else
        {
            names = Guard($"listing of {path}", () => _afc.ReadDirectory(path));
        }

        var job = new StatJob(path, names);
        var kept = new Entry?[names.Count];
        for (int i = 0; i < names.Count; i++)
        {
            Entry? old = Known(known, names[i]);
            bool trusted = old != null && !FilesChange && (saved == null || old.IsDirectory || old.WriteTime < askAgainFrom);
            if (trusted) kept[i] = old;
            else job.Ask.Add(i);
        }
        int connections = StatAll(job);

        var byName = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Count; i++)
        {
            string name = names[i];
            Entry? entry = kept[i];
            if (entry == null)
            {
                string child = Child(path, name);
                if (job.Skipped[i] is string why)
                {
                    Log.Info($"Skipping {child}: {why}");
                    continue;
                }
                if (job.Infos[i] is not { } info || ToEntry(name, child, info) is not Entry fresh) continue;
                entry = fresh;
                if (Known(known, name) is Entry old)
                {
                    // Still the same file: the entry in use stays, so open files and cached blocks stay valid.
                    if (!old.Stale && old.IsDirectory == fresh.IsDirectory && old.Size == fresh.Size &&
                        old.WriteTime == fresh.WriteTime)
                    {
                        Volatile.Write(ref old.VerifiedMs, fresh.VerifiedMs);
                        entry = old;
                    }
                    else
                    {
                        old.Stale = true;
                        _cache.Remove(old);
                    }
                }
            }
            // Windows is case-insensitive: a second name differing only by case is dropped.
            if (!byName.TryAdd(name, entry)) Log.Info($"Skipping {Child(path, name)}: differs from another name only by case");
        }

        var sorted = new List<Entry>(byName.Values);
        sorted.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        var listing = new Listing { Sorted = sorted, ByName = byName, Stamp = stamp, CheckedMs = Environment.TickCount64 };
        _listings[path] = listing;
        if (!(saved != null && sameFolder && job.Ask.Count == 0)) Store?.Put(path, stamp, sorted);

        // Every listing, with its time: one request per file asked about is what a big folder costs.
        string rest = saved != null
            ? (sameFolder ? "; the folder is unchanged since the list saved " : "; the rest is from the list saved ") +
              saved.SavedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
            : previous != null ? $"; it changed on the device ({previous.Sorted.Count:N0} entries before), the rest is kept"
            : "";
        Log.Info($"{LogLabel}Listed {path}: {sorted.Count:N0} entries in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:N0} ms; " +
                 $"asked the device about {job.Ask.Count:N0} of them over {connections} connection{(connections == 1 ? "" : "s")}{rest}");
        NoteActivity("listing", path, 0, 0, 0, 1);
        return listing;
    }

    private static string Child(string folder, string name) => folder.TrimEnd('/') + "/" + name;

    private static Entry? Known(Dictionary<string, Entry>? known, string name) =>
        known != null && known.TryGetValue(name, out Entry? found) && found.Name == name ? found : null;

    /// <summary>The files of one folder to ask the device about, shared by the connections asking.</summary>
    private sealed class StatJob
    {
        public StatJob(string folder, List<string> names)
        {
            Folder = folder;
            Names = names;
            Infos = new Dictionary<string, string>?[names.Count];
            Skipped = new string?[names.Count];
        }

        public readonly string Folder;
        public readonly List<string> Names;
        /// <summary>Indexes into <see cref="Names"/> to ask about.</summary>
        public readonly List<int> Ask = new();
        public readonly Dictionary<string, string>?[] Infos;
        /// <summary>Why the device refused a name (it is then left out of the folder).</summary>
        public readonly string?[] Skipped;
        /// <summary>Position in <see cref="Ask"/> last taken; each connection takes the next with Interlocked.Increment.</summary>
        public int Next = -1;
        /// <summary>Taken by a background connection that then failed; the main connection asks again.</summary>
        public readonly ConcurrentQueue<int> Retry = new();
        public volatile bool Stop;
    }

    /// <summary>
    /// Asks the device for the size and times of every file in the job. AFC answers one request at a time per
    /// connection, so a big folder is asked over the main and both background connections at once. Waiting reads are
    /// let in between requests, so a listing does not hold up every read on the drive.
    /// Caller holds _gate. Returns how many connections answered.
    /// </summary>
    private int StatAll(StatJob job)
    {
        Task<int>[] helpers = job.Ask.Count >= ParallelStatMin
            ? new[] { Task.Run(() => StatOnLane(_prefetchLane, job)), Task.Run(() => StatOnLane(_tailLane, job)) }
            : Array.Empty<Task<int>>();
        try
        {
            while (true)
            {
                int slot = Interlocked.Increment(ref job.Next);
                if (slot >= job.Ask.Count) break;
                StatOnMain(job, job.Ask[slot]);
            }
        }
        finally
        {
            job.Stop = true; // after a failure here the others stop at their next request
            Task.WaitAll(helpers); // they never throw, and never take _gate
        }
        while (job.Retry.TryDequeue(out int index)) StatOnMain(job, index);

        int connections = 1;
        foreach (Task<int> helper in helpers)
            if (helper.Result > 0) connections++;
        return connections;
    }

    /// <summary>Caller holds _gate.</summary>
    private void StatOnMain(StatJob job, int index)
    {
        if (_closing.IsCancellationRequested) throw new IOException("the drive is being unmounted");
        string child = Child(job.Folder, job.Names[index]);
        try
        {
            job.Infos[index] = Guard($"stat {child}", () => _afc.GetFileInfo(child));
        }
        catch (AfcException ex)
        {
            job.Skipped[index] = ex.Message;
        }
        // A program's read waiting for the phone goes first: Wait gives up _gate, and this thread takes it back
        // after the read. The background connections carry on with the folder meanwhile.
        if (Volatile.Read(ref _gateWaiters) > 0) Monitor.Wait(_gate, 1);
    }

    /// <summary>One background connection's share of a folder listing. Never throws. Returns how many files it asked about.</summary>
    private int StatOnLane(Lane lane, StatJob job)
    {
        int answered = 0;
        lock (lane.Gate)
        {
            if (_broken || _suspended || job.Stop) return 0;
            AfcClient afc;
            try
            {
                if (lane.Afc == null)
                {
                    if (Environment.TickCount64 - lane.FailedAtMs < (long)BackgroundRetryPause.TotalMilliseconds) return 0;
                    lane.Afc = _connectBackground();
                }
                afc = lane.Afc;
            }
            catch (Exception)
            {
                lane.FailedAtMs = Environment.TickCount64;
                return 0; // the main connection asks about everything
            }

            while (!job.Stop && !_broken && !_suspended)
            {
                int slot = Interlocked.Increment(ref job.Next);
                if (slot >= job.Ask.Count) break;
                int index = job.Ask[slot];
                try
                {
                    job.Infos[index] = afc.GetFileInfo(Child(job.Folder, job.Names[index]));
                    answered++;
                }
                catch (AfcException ex)
                {
                    job.Skipped[index] = ex.Message;
                    answered++;
                }
                catch (Exception)
                {
                    // This connection is gone. The main one asks about this file, and reconnects if the phone is gone too.
                    job.Retry.Enqueue(index);
                    try { afc.Dispose(); }
                    catch (Exception) { /* already dead */ }
                    lane.Afc = null;
                    lane.FailedAtMs = Environment.TickCount64;
                    break;
                }
                // A fetch for a program's read goes first (BackgroundFetch counts itself in Waiters).
                if (Volatile.Read(ref lane.Waiters) > 0)
                {
                    Monitor.Wait(lane.Gate, 1);
                    if (lane.Afc != afc) break; // closed while the fetch had the lane
                }
            }
        }
        return answered;
    }

    /// <summary>
    /// Runs a device call. If the connection fails (as opposed to an AFC status error such as "not found"),
    /// reconnects and runs it again. Only when reconnecting fails is the session marked broken.
    /// </summary>
    private T Guard<T>(string operation, Func<T> call)
    {
        for (int attempt = 1; ; attempt++)
        {
            if (_broken) throw new IOException("the connection to the device is closed");
            try
            {
                if (_suspended) Resume();
                return call();
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                // Set first, so the tray's presence check never mistakes this for an unplug.
                _reconnecting = true;
                Log.Info($"AFC connection lost during {operation}: {ex.GetType().Name}: {ex.Message} " +
                         $"(connected {Duration(_connectedFor.Elapsed)}, " +
                         $"{_bytesRead / 1048576.0:F0} MB read from {_filesOpened} files, attempt {attempt})");
                bool back = attempt < MaxAttempts && Reconnect();
                if (!back) _broken = true;
                _reconnecting = false;
                if (!back) throw;
            }
        }
    }

    private static bool IsConnectionFailure(Exception ex) =>
        ex is not AfcException && ex is IOException or SocketException or ObjectDisposedException;

    /// <summary>
    /// Replaces the lost connection, retrying for up to <see cref="ReconnectWindow"/>.
    /// Runs with the lock held, so other drive operations wait instead of failing.
    /// </summary>
    private bool Reconnect()
    {
        try { _afc.Dispose(); }
        catch (Exception) { /* it is already dead */ }

        var watch = Stopwatch.StartNew();
        string? lastError = null;
        for (int attempt = 1; !_closing.IsCancellationRequested; attempt++)
        {
            try
            {
                _afc = _reconnect();
                _suspended = false;
                ForgetAllPhoneHandles();
                Log.Info($"Reconnected to the device after {watch.Elapsed.TotalSeconds:F1} s (attempt {attempt})");
                _connectedFor.Restart();
                _bytesRead = 0;
                _filesOpened = 0;
                return true;
            }
            catch (Exception ex)
            {
                // The same failure every second says nothing new.
                if (ex.Message != lastError)
                    Log.Info($"Reconnect attempt {attempt} failed at {watch.Elapsed.TotalSeconds:F1} s: " +
                             $"{ex.GetType().Name}: {ex.Message}");
                lastError = ex.Message;
            }

            if (watch.Elapsed >= ReconnectWindow)
            {
                Log.Info($"Gave up reconnecting after {watch.Elapsed.TotalSeconds:F0} s ({attempt} attempts)");
                return false;
            }
            _closing.Token.WaitHandle.WaitOne(ReconnectPause);
        }
        Log.Info("Stopped reconnecting: the drive is being unmounted");
        return false;
    }

    private static string Duration(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{t.TotalSeconds:F0} s"
        : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s"
        : $"{(int)t.TotalHours} h {t.Minutes} min";

    private Entry? ToEntry(string name, string path, Dictionary<string, string> info)
    {
        string type = info.GetValueOrDefault("st_ifmt", "");
        if (type != "S_IFDIR" && type != "S_IFREG") return null; // skip symlinks and others
        ulong write = NanosecondsToFileTime(info.GetValueOrDefault("st_mtime"));
        ulong birth = NanosecondsToFileTime(info.GetValueOrDefault("st_birthtime"));
        return new Entry
        {
            Name = name,
            AfcPath = path,
            IsDirectory = type == "S_IFDIR",
            Size = ParseULong(info, "st_size"),
            WriteTime = write,
            CreationTime = birth != 0 ? birth : write,
            Owner = this,
            VerifiedMs = Environment.TickCount64,
        };
    }

    private static ulong NanosecondsToFileTime(string? value) =>
        ulong.TryParse(value, out ulong ns) && ns > 0 ? ns / 100 + UnixEpochAsFileTime : 0;

    private static ulong ParseULong(Dictionary<string, string> info, string key) =>
        ulong.TryParse(info.GetValueOrDefault(key), out ulong v) ? v : 0;
}

/// <summary>
/// Blocks recently fetched from the phone, shared by every open handle of a file, several per file, up to
/// <see cref="MaxBytes"/> in all with the least recently used dropped first.
/// A photo sorter reads the start of a photo, then its end, then the start again, and may open each file several
/// times; with one block per handle, many of its phone reads would fetch the same data again. Photos do not change;
/// Refresh clears it.
/// </summary>
internal sealed class BlockCache
{
    private const long MaxBytes = 64L * 1024 * 1024;

    private sealed record Block(Entry Entry, long Offset, byte[] Data);

    private readonly object _gate = new();
    private readonly Dictionary<Entry, List<LinkedListNode<Block>>> _byEntry = new();
    private readonly LinkedList<Block> _recent = new(); // most recently used first
    private long _bytes;

    public long Bytes
    {
        get { lock (_gate) return _bytes; }
    }

    public void Add(Entry entry, long offset, byte[] data)
    {
        if (data.Length == 0) return;
        lock (_gate)
        {
            // A block lying inside the new one adds nothing.
            if (_byEntry.TryGetValue(entry, out var existing))
                foreach (var node in existing.ToArray())
                    if (node.Value.Offset >= offset && node.Value.Offset + node.Value.Data.Length <= offset + data.Length)
                        Drop(node);

            if (!_byEntry.TryGetValue(entry, out var nodes)) _byEntry[entry] = nodes = new List<LinkedListNode<Block>>();
            nodes.Add(_recent.AddFirst(new Block(entry, offset, data)));
            _bytes += data.Length;
            while (_bytes > MaxBytes && _recent.Last is LinkedListNode<Block> oldest) Drop(oldest);
        }
    }

    /// <summary>A cached block holding all of [offset, offset + count), if there is one.</summary>
    public bool TryGet(Entry entry, long offset, int count, out long blockOffset, out byte[] data)
    {
        lock (_gate)
        {
            if (_byEntry.TryGetValue(entry, out var nodes))
                foreach (var node in nodes)
                {
                    Block block = node.Value;
                    if (offset < block.Offset || offset + count > block.Offset + block.Data.Length) continue;
                    _recent.Remove(node);
                    _recent.AddFirst(node);
                    blockOffset = block.Offset;
                    data = block.Data;
                    return true;
                }
        }
        blockOffset = 0;
        data = Array.Empty<byte>();
        return false;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _byEntry.Clear();
            _recent.Clear();
            _bytes = 0;
        }
    }

    /// <summary>Drops every block of one file: it changed on the device.</summary>
    public void Remove(Entry entry)
    {
        lock (_gate)
        {
            if (!_byEntry.TryGetValue(entry, out var nodes)) return;
            foreach (var node in nodes.ToArray()) Drop(node);
        }
    }

    private void Drop(LinkedListNode<Block> node)
    {
        Block block = node.Value;
        var nodes = _byEntry[block.Entry];
        nodes.Remove(node);
        if (nodes.Count == 0) _byEntry.Remove(block.Entry);
        _recent.Remove(node);
        _bytes -= block.Data.Length;
    }
}
