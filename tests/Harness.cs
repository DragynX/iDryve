using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using Fsp;

namespace DiD;

/// <summary>Stands in for DiD's Program (Main is excluded from the harness build).</summary>
internal static class Program
{
    public const string DefaultDrive = "P:";
    // A stand-in number, not DiD's: the checks compare against Version(), so a version bump never touches the harness.
    internal static string Version() => "9.8.7";
}

/// <summary>An in-memory phone: files and folders by AFC path, plus storage figures.</summary>
internal sealed class FakePhone
{
    public readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal);
    public readonly HashSet<string> Dirs = new(StringComparer.Ordinal) { "/" };
    public ulong Total = 1_000_000_000_000;   // 4096 x 244,140,625: whole allocation units
    public ulong Free = 122_880_000_000;      // 4096 x 30,000,000

    public const long DefaultMtime = 1_700_000_000_000_000_000;
    /// <summary>st_mtime in nanoseconds for paths changed through <see cref="Change"/>; every other path has the default.</summary>
    public readonly Dictionary<string, long> Mtimes = new(StringComparer.Ordinal);
    private long _clock = DefaultMtime;
    /// <summary>File-info requests answered, over every connection.</summary>
    public int Stats;
    /// <summary>How long each file-info request takes, in microseconds (busy wait): a phone with a round-trip time.</summary>
    public volatile int StatDelayUs;
    /// <summary>All requests answered, file opens among them, and requests that arrived with another in the same write.</summary>
    public int Requests, Opens, Pipelined;
    /// <summary>While set, every file read waits for it: a slow phone the test controls.</summary>
    public volatile ManualResetEventSlim? HoldReads;
    public readonly ManualResetEventSlim ReadStarted = new(false);

    public long Mtime(string path) => Mtimes.GetValueOrDefault(path, DefaultMtime);

    /// <summary>
    /// Writes, rewrites or (with null) deletes a file the way the phone shows it: new contents change the file's
    /// time; a file appearing in or leaving a folder changes the folder's time.
    /// </summary>
    public void Change(string path, byte[]? data)
    {
        long now = _clock += 1_000_000_000;
        bool existed = Files.ContainsKey(path);
        if (data == null) Files.Remove(path);
        else
        {
            AddFile(path, data);
            Mtimes[path] = now;
        }
        if (existed != (data != null)) Mtimes[Parent(path)] = now;
    }

    public void AddFile(string path, byte[] data)
    {
        Files[path] = data;
        for (string dir = Parent(path); dir != "/"; dir = Parent(dir)) Dirs.Add(dir);
    }

    public static string Parent(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    public IEnumerable<string> Children(string dir)
    {
        string prefix = dir == "/" ? "/" : dir + "/";
        return Files.Keys.Concat(Dirs).Where(p => p != dir && p.StartsWith(prefix, StringComparison.Ordinal) &&
                                                  p.IndexOf('/', prefix.Length) < 0)
            .Select(p => p[prefix.Length..]).Distinct();
    }
}

/// <summary>One AFC connection to a FakePhone, speaking the wire format AfcClient uses.</summary>
internal sealed class FakeAfcStream : Stream
{
    private readonly FakePhone _phone;
    private readonly MemoryStream _in = new();
    private readonly Queue<byte> _out = new();
    private readonly Dictionary<ulong, (string Path, long Pos)> _handles = new();
    private ulong _nextHandle = 1;
    public static int Opened;
    /// <summary>Files opened over this connection.</summary>
    public int FileOpens;

    public FakeAfcStream(FakePhone phone)
    {
        _phone = phone;
        Interlocked.Increment(ref Opened);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _in.Write(buffer, offset, count);
        while (true) // one write may carry more than one request (AfcClient.CloseAndOpenRead)
        {
            byte[] all = _in.ToArray();
            if (all.Length < 40) return;
            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(all.AsSpan(8));
            if ((ulong)all.Length < length) return;
            ulong packet = BinaryPrimitives.ReadUInt64LittleEndian(all.AsSpan(24));
            ulong op = BinaryPrimitives.ReadUInt64LittleEndian(all.AsSpan(32));
            byte[] payload = all[40..(int)length];
            _in.SetLength(0);
            _in.Write(all, (int)length, all.Length - (int)length);
            Interlocked.Increment(ref _phone.Requests);
            if (op == 0x0D)
            {
                Interlocked.Increment(ref _phone.Opens);
                FileOpens++;
            }
            if (all.Length > (int)length) Interlocked.Increment(ref _phone.Pipelined);
            Handle(packet, op, payload);
        }
    }

    private void Handle(ulong packet, ulong op, byte[] payload)
    {
        switch (op)
        {
            case 0x03: // read directory
            {
                string path = CString(payload, 0);
                if (!_phone.Dirs.Contains(path)) { Status(packet, 8); return; }
                Data(packet, 0x02, Nul(new[] { ".", ".." }.Concat(_phone.Children(path))));
                return;
            }
            case 0x0A: // file info
            {
                string path = CString(payload, 0);
                const string ns = "1700000000000000000";
                string mtime = _phone.Mtime(path).ToString();
                Interlocked.Increment(ref _phone.Stats);
                if (_phone.StatDelayUs > 0)
                {
                    long until = System.Diagnostics.Stopwatch.GetTimestamp() +
                                 _phone.StatDelayUs * System.Diagnostics.Stopwatch.Frequency / 1_000_000;
                    while (System.Diagnostics.Stopwatch.GetTimestamp() < until) Thread.SpinWait(20);
                }
                if (_phone.Files.TryGetValue(path, out byte[]? data))
                    Data(packet, 0x02, Nul(new[] { "st_size", data.Length.ToString(), "st_ifmt", "S_IFREG", "st_mtime", mtime, "st_birthtime", ns }));
                else if (_phone.Dirs.Contains(path))
                    Data(packet, 0x02, Nul(new[] { "st_size", "0", "st_ifmt", "S_IFDIR", "st_mtime", mtime, "st_birthtime", ns }));
                else Status(packet, 8);
                return;
            }
            case 0x0B: // device info
                Data(packet, 0x02, Nul(new[] { "Model", "iPhone99,1", "FSTotalBytes", _phone.Total.ToString(), "FSFreeBytes", _phone.Free.ToString(), "FSBlockSize", "4096" }));
                return;
            case 0x0D: // open
            {
                string path = CString(payload, 8);
                if (!_phone.Files.ContainsKey(path)) { Status(packet, 8); return; }
                ulong handle = _nextHandle++;
                _handles[handle] = (path, 0);
                byte[] reply = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(reply, handle);
                Data(packet, 0x0E, reply);
                return;
            }
            case 0x0F: // read
            {
                ulong handle = BinaryPrimitives.ReadUInt64LittleEndian(payload);
                int size = (int)BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(8));
                var (path, pos) = _handles[handle];
                _phone.ReadStarted.Set();
                _phone.HoldReads?.Wait();
                byte[] file = _phone.Files[path];
                int n = (int)Math.Max(0, Math.Min(size, file.Length - pos));
                if (n == 0) { Status(packet, 0); return; }
                _handles[handle] = (path, pos + n);
                Data(packet, 0x02, file.AsSpan((int)pos, n).ToArray());
                return;
            }
            case 0x11: // seek
            {
                ulong handle = BinaryPrimitives.ReadUInt64LittleEndian(payload);
                long offset = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(16));
                _handles[handle] = (_handles[handle].Path, offset);
                Status(packet, 0);
                return;
            }
            case 0x14: // close
                _handles.Remove(BinaryPrimitives.ReadUInt64LittleEndian(payload));
                Status(packet, 0);
                return;
            default:
                Status(packet, 7);
                return;
        }
    }

    private void Status(ulong packet, ulong code)
    {
        byte[] data = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(data, code);
        Data(packet, 0x01, data);
    }

    private void Data(ulong packet, ulong op, byte[] data)
    {
        byte[] header = new byte[40];
        "CFA6LPAA"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8), (ulong)(40 + data.Length));
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16), 40);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(24), packet);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(32), op);
        foreach (byte b in header) _out.Enqueue(b);
        foreach (byte b in data) _out.Enqueue(b);
    }

    private static string CString(byte[] payload, int start)
    {
        int end = Array.IndexOf(payload, (byte)0, start);
        return Encoding.UTF8.GetString(payload, start, (end < 0 ? payload.Length : end) - start);
    }

    private static byte[] Nul(IEnumerable<string> parts) => Encoding.UTF8.GetBytes(string.Concat(parts.Select(p => p + "\0")));

    public override int Read(byte[] buffer, int offset, int count)
    {
        int n = 0;
        while (n < count && _out.Count > 0) buffer[offset + n++] = _out.Dequeue();
        if (n == 0) throw new IOException("fake AFC: read with nothing to answer");
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

internal static class HarnessMain
{
    private static int _failures;
    private static int _passes;

    private static void Check(bool ok, string what)
    {
        if (ok) _passes++; else _failures++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        string outDir = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "out");
        Directory.CreateDirectory(outDir);
        // Before anything can log: keep the harness out of DiD's real log folder.
        string logs = Path.Combine(outDir, "logs");
        Directory.CreateDirectory(logs);
        Check(Log.Configure(logs) == null, $"Log.Configure({logs})");
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();

        Run("settings json", SettingsJson);
        Run("log folder", () => LogFolder(outDir));
        Run("apps volume", AppsVolume);
        Run("dispose drops memory", DisposeDropsMemory);
        Run("busy phone", BusyPhone);
        Run("changes on the device", ChangesOnTheDevice);
        Run("connect back-off", ConnectBackoffSteps);
        Run("listing at scale", () => ListingAtScale(outDir));
        Run("read path", ReadPath);
        Run("defender exclusion", () => DefenderOption(outDir));
        Run("winfsp mounts", WinFspMounts);
        Run("icons", () => Icons(outDir));
        Run("settings window", () => SettingsWindow(outDir));
        Run("settings buttons", SettingsButtons);
        Run("tooltip", Tooltip);
        Run("guidance", GuidanceRepeat);
        Run("copy rates", CopyRateList);
        Run("device kind", DeviceKinds);

        Console.WriteLine($"RESULT: {_passes} passed, {_failures} failed. Output in {outDir}");
        return _failures == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        Console.WriteLine($"--- {name}");
        try { test(); }
        catch (Exception ex) { Check(false, $"{name} threw {ex}"); }
    }

    private static void SettingsJson()
    {
        Check(new Settings().AnimateIcon && new Settings().AppsDriveOn && new Settings().Drive == "P:" &&
              new Settings().AppsDrive == null && new Settings().LogDir == null, "defaults: P:, apps on (next free), animate on, default log folder");
        Check(typeof(Settings).GetProperty("TraceOn") == null && typeof(Settings).GetProperty("Trace") == null,
            "trace is not a saved setting (off at every start)");
        Check(!ReadTrace.On, "ReadTrace off at start");
        Check(Settings.NormalizeDrive("q") == "Q:" && Settings.NormalizeDrive("Q:\\") == "Q:" &&
              Settings.NormalizeDrive("QQ") == null && Settings.NormalizeDrive("1") == null, "NormalizeDrive");
        var s = new Settings { Drive = "R:", AppsDrive = "S:", AppsDriveOn = false, AnimateIcon = false, LogDir = @"D:\x" };
        var back = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(s))!;
        Check(back.Drive == "R:" && back.AppsDrive == "S:" && !back.AppsDriveOn && !back.AnimateIcon && back.LogDir == @"D:\x",
            "settings round-trip through JSON");
    }

    private static void LogFolder(string outDir)
    {
        string a = Path.Combine(outDir, "logA"), b = Path.Combine(outDir, "logB"), c = Path.Combine(outDir, "logC");
        foreach (string d in new[] { a, b, c }) { if (Directory.Exists(d)) Directory.Delete(d, true); Directory.CreateDirectory(d); }
        File.WriteAllText(Path.Combine(a, "did-2026-11-01.log"), "x");
        File.WriteAllText(Path.Combine(a, "trace-20261101-120000.csv"), "x");
        File.WriteAllText(Path.Combine(a, "other.txt"), "keep");
        Log.ChangeDir(a, false);
        Log.Info("line in A");
        Log.ChangeDir(b, moveExisting: true);
        Check(File.Exists(Path.Combine(b, "did-2026-11-01.log")) && File.Exists(Path.Combine(b, "trace-20261101-120000.csv")),
            "move: did-*.log and trace-*.csv moved to the new folder");
        Check(File.Exists(Path.Combine(a, "other.txt")) && !File.Exists(Path.Combine(b, "other.txt")), "move: other files left alone");
        Check(Log.Dir == Path.GetFullPath(b), "Log.Dir is the new folder");
        Log.ChangeDir(c, moveExisting: false);
        Check(Directory.GetFiles(b, "did-2026-11-01.log").Length == 1 && Directory.GetFiles(c, "did-2026-11-01.log").Length == 0,
            "no move: earlier files stay");
        Check(Directory.GetFiles(c, "did-*.log").Length == 1, "no move: the change itself is logged in the new folder");
        Check(!Log.CanWrite("relative\\path", out string e1), $"CanWrite refuses a relative path ({e1})");
        string missing = MountSession.FreeDrives("Z:").First() + "\\nowhere";
        Check(!Log.CanWrite(missing, out string e2), $"CanWrite refuses {missing} ({e2})");
        Check(Log.Configure(missing) != null && Log.Dir == Path.GetFullPath(c), "Configure falls back (keeps the working folder) when the saved one is unusable");
        Log.ChangeDir(Path.Combine(outDir, "logs"), false);
    }

    private static FakePhone AppPhone(string id)
    {
        var phone = new FakePhone();
        phone.Dirs.Add("/Documents");
        var rng = new Random(id.GetHashCode());
        byte[] movie = new byte[3 * 1024 * 1024 + 123];
        rng.NextBytes(movie);
        phone.AddFile("/Documents/movie.mp4", movie);
        phone.AddFile("/Documents/sub/a.txt", Encoding.UTF8.GetBytes("hello from " + id));
        return phone;
    }

    private static readonly Dictionary<string, FakePhone> Phones = new();

    private static AfcClient Vend(string id)
    {
        if (id == "com.novend") throw new IOException("house_arrest VendDocuments com.novend failed: InstallationLookupFailed");
        lock (Phones)
        {
            if (!Phones.TryGetValue(id, out FakePhone? phone)) Phones[id] = phone = AppPhone(id);
            return new AfcClient(new FakeAfcStream(phone));
        }
    }

    private static byte[] ReadAll(IVolume volume, Entry entry, int piece)
    {
        OpenFile file = volume.Open(entry);
        var result = new MemoryStream();
        byte[] buffer = new byte[piece];
        long offset = 0;
        int n;
        while ((n = volume.Read(file, offset, buffer, (int)Math.Min(piece, (long)entry.Size - offset))) > 0)
        {
            result.Write(buffer, 0, n);
            offset += n;
            if (offset >= (long)entry.Size) break;
        }
        volume.Close(file);
        return result.ToArray();
    }

    private static void AppsVolume()
    {
        var apps = new List<AppInfo>
        {
            new("org.videolan.vlc-ios", "VLC"), new("com.a", "Dup"), new("com.b", "Dup"),
            new("com.bad", "Bad:Name?"), new("com.novend", "NoVend"),
        };
        int browses = 0;
        var volume = new AppFolders(() => { browses++; return apps.ToList(); }, Vend, () => (1000, 500));

        var names = volume.List(volume.Root).Select(e => e.Name).ToList();
        Check(string.Join("|", names) == "Bad_Name_|Dup|Dup (com.b)|NoVend|VLC", $"root lists app folders, cleaned and unique: {string.Join("|", names)}");
        Check(volume.List(volume.Root).All(e => e.IsDirectory && e.Owner == null), "app folders are made-up folders");
        Check(browses == 1, "app list read once");

        Entry? vlc = volume.Resolve("\\vlc", out _);
        Check(vlc != null && vlc.Name == "VLC", "resolve ignores case");
        var inside = volume.List(vlc!).Select(e => e.Name).OrderBy(n => n).ToList();
        Check(string.Join("|", inside) == "movie.mp4|sub", $"VLC folder lists its Documents: {string.Join("|", inside)}");

        Entry? movie = volume.Resolve("\\VLC\\movie.mp4", out _);
        Check(movie != null && movie.Owner != null && movie.Size == (ulong)Phones["org.videolan.vlc-ios"].Files["/Documents/movie.mp4"].Length,
            "file resolves with an owner and its size");
        Check(ReadAll(volume, movie!, 4096).AsSpan().SequenceEqual(Phones["org.videolan.vlc-ios"].Files["/Documents/movie.mp4"]),
            "4 KB reads return the right bytes");
        Check(ReadAll(volume, movie!, 1 << 20).AsSpan().SequenceEqual(Phones["org.videolan.vlc-ios"].Files["/Documents/movie.mp4"]),
            "1 MB reads return the right bytes");
        Entry? text = volume.Resolve("\\VLC\\sub\\a.txt", out _);
        Check(text != null && Encoding.UTF8.GetString(ReadAll(volume, text, 4096)) == "hello from org.videolan.vlc-ios", "nested file reads");
        Check(volume.ProgramBytes >= (long)movie!.Size * 2 && volume.MsSinceLastRead < 5000, $"ProgramBytes {volume.ProgramBytes} and MsSinceLastRead {volume.MsSinceLastRead} follow reads");

        Entry? noVend = volume.Resolve("\\NoVend", out _);
        Check(noVend != null && volume.List(noVend).Count == 0, "an app the phone refuses shows an empty folder");
        Check(volume.Resolve("\\NoVend\\x", out bool pm1) == null && !pm1, "a file under it is not found");
        Check(volume.Resolve("\\Missing\\x", out bool pm2) == null && pm2, "an unknown app folder gives path-not-found");
        Check(volume.GetSpace() == (1000, 500), "space comes from the photos side");

        // Idle close: a used app's connection survives a 2-minute rule, closes at 0, and reopens on next use.
        int opened = FakeAfcStream.Opened;
        volume.CloseIdle(TimeSpan.FromMinutes(2));
        volume.List(vlc!);
        Check(FakeAfcStream.Opened == opened, "an app used just now keeps its connection");
        // The idle close keeps the file lists and open files (PhoneFiles.Suspend): only a read or a new
        // listing reopens the connection.
        Thread.Sleep(300); // background fetches from the reads above end before the connections are counted
        opened = FakeAfcStream.Opened;
        volume.CloseIdle(TimeSpan.Zero);
        var again = volume.List(vlc!).Select(e => e.Name).OrderBy(n => n).ToList();
        Check(FakeAfcStream.Opened == opened && string.Join("|", again) == "movie.mp4|sub",
            $"an idle app's connection is closed and its file list is kept ({FakeAfcStream.Opened - opened} new connections for the list)");
        Entry? reopenedMovie = volume.Resolve("\\VLC\\movie.mp4", out _);
        Check(reopenedMovie == movie, "the same entries stay valid across the idle close");
        Check(ReadAll(volume, reopenedMovie!, 1 << 20).AsSpan().SequenceEqual(Phones["org.videolan.vlc-ios"].Files["/Documents/movie.mp4"]) &&
              FakeAfcStream.Opened > opened,
            $"a read reopens the connection and returns the right bytes ({FakeAfcStream.Opened - opened} new connections)");
        OpenFile held = volume.Open(reopenedMovie!);
        byte[] piece = new byte[4096];
        Check(volume.Read(held, 0, piece, piece.Length) == 4096, "a file is open and read before the idle close");
        Thread.Sleep(300);
        volume.CloseIdle(TimeSpan.Zero);
        // The file's phone handle went with the connection; it must reopen and seek, not fail.
        int got = volume.Read(held, 8192, piece, piece.Length);
        Check(got == 4096 && piece.AsSpan().SequenceEqual(Phones["org.videolan.vlc-ios"].Files["/Documents/movie.mp4"].AsSpan(8192, 4096)),
            "a file left open across the idle close keeps reading, at the right offset");
        volume.Close(held);

        apps.RemoveAll(a => a.BundleId == "com.b");
        volume.ClearCache();
        var after = volume.List(volume.Root).Select(e => e.Name).ToList();
        Check(browses == 2 && !after.Contains("Dup (com.b)") && after.Contains("VLC"), "refresh re-reads the list and drops removed apps");
        Check(volume.Resolve("\\VLC", out _) == vlc, "a remaining app keeps its folder entry across refresh");
        volume.Dispose();

        int failing = 0;
        var flaky = new AppFolders(() => { failing++; throw new IOException("installation_proxy Browse failed: test"); }, Vend, () => (0, 0));
        Check(flaky.List(flaky.Root).Count == 0 && flaky.List(flaky.Root).Count == 0 && failing == 1,
            "a failed app list shows an empty drive and is not retried within 10 s");
        flaky.Dispose();
    }

    /// <summary>
    /// When the drive goes away while files are still open, PhoneFiles stays reachable through them (WinFsp
    /// never closes them), so Dispose must empty it, or every mount leaves its cached blocks in memory.
    /// </summary>
    private static void DisposeDropsMemory()
    {
        var phone = new FakePhone();
        var random = new Random(11);
        for (int i = 0; i < 4; i++)
        {
            byte[] data = new byte[2 * 1024 * 1024];
            random.NextBytes(data);
            phone.AddFile($"/DCIM/100APPLE/IMG_{i:D4}.MOV", data);
        }
        var files = new PhoneFiles(new AfcClient(new FakeAfcStream(phone)),
            () => new AfcClient(new FakeAfcStream(phone)), "/DCIM");
        var open = new List<OpenFile>();
        byte[] piece = new byte[64 * 1024];
        for (int i = 0; i < 4; i++)
        {
            OpenFile file = files.Open(files.Resolve($"\\100APPLE\\IMG_{i:D4}.MOV", out _)!);
            for (int n = 0; n < 12; n++) files.Read(file, n * (long)piece.Length, piece, piece.Length);
            open.Add(file);
        }
        Check(files.CachedBytes > 0 && files.ListingCount > 0 && open.Any(f => f.Ahead != null),
            $"before Dispose: {files.CachedBytes:N0} bytes cached, {files.ListingCount} listings, blocks held on open files");

        files.Dispose(); // the four files are never closed, as when Windows still holds them at unmount
        Check(files.CachedBytes == 0 && files.ListingCount == 0,
            $"Dispose empties the block cache and the listings ({files.CachedBytes:N0} bytes, {files.ListingCount} listings left)");
        Check(open.All(f => f.Ahead == null && f.Prefetch == null && f.Tail == null && f.Phone == null),
            "Dispose drops the blocks and phone handles of files still open");

        bool threw = false;
        try
        {
            files.Dispose();
            files.CancelReconnect();
            foreach (OpenFile file in open) files.Close(file);
        }
        catch (Exception)
        {
            threw = true;
        }
        Check(!threw && files.WindowsOpen == 0, "a second Dispose, CancelReconnect and late Closes do not throw");
    }

    private static PhoneFiles Volume(FakePhone phone, string root, long listingCheckMs = 10_000, bool filesChange = false) =>
        new(new AfcClient(new FakeAfcStream(phone)), () => new AfcClient(new FakeAfcStream(phone)), root)
        {
            ListingCheckMs = listingCheckMs, FilesChange = filesChange,
        };

    /// <summary>
    /// While the phone is answering one read (it holds PhoneFiles._gate), lookups in folders already listed,
    /// opens and the storage figures must not wait for it.
    /// </summary>
    private static void BusyPhone()
    {
        var phone = new FakePhone();
        // 100 KB: its first read fetches 64 KB, which reaches into the last 64 KB, so no separate fetch of the file's
        // end starts and the only read on the phone is the one made under _gate.
        byte[] a = new byte[100 * 1024];
        new Random(3).NextBytes(a);
        phone.AddFile("/DCIM/100APPLE/A.MOV", a);
        phone.AddFile("/DCIM/100APPLE/B.MOV", new byte[1000]);
        PhoneFiles files = Volume(phone, "/DCIM");
        OpenFile fileA = files.Open(files.Resolve("\\100APPLE\\A.MOV", out _)!);
        (ulong Total, ulong Free) space = files.GetSpace();

        var hold = new ManualResetEventSlim(false);
        phone.ReadStarted.Reset();
        phone.HoldReads = hold;
        byte[] buffer = new byte[4096];
        int got = 0;
        var reader = new Thread(() => got = files.Read(fileA, 0, buffer, buffer.Length));
        reader.Start();
        bool reading = phone.ReadStarted.Wait(5000);

        Entry? entryB = null;
        OpenFile? fileB = null;
        int listed = 0;
        (ulong Total, ulong Free) spaceMeanwhile = default;
        var other = new Thread(() =>
        {
            entryB = files.Resolve("\\100APPLE\\B.MOV", out _);
            fileB = files.Open(entryB!);
            listed = files.List(files.Resolve("\\100APPLE", out _)!).Count;
            spaceMeanwhile = files.GetSpace();
        });
        other.Start();
        bool free = other.Join(2000);
        Check(reading && reader.IsAlive, "a read of file A is held on the phone");
        Check(free && entryB != null && fileB != null && listed == 2,
            "meanwhile a lookup, an open of file B and a listing of the folder return without waiting");
        Check(free && spaceMeanwhile == space && space.Total > 0, "and so do the storage figures already in hand");

        hold.Set();
        phone.HoldReads = null;
        bool done = reader.Join(5000);
        Check(done && got == 4096 && buffer.AsSpan().SequenceEqual(a.AsSpan(0, 4096)), "the held read then returns the right bytes");

        // The blocks kept for a copy are dropped once the burst of reading has ended.
        long cached = files.CachedBytes;
        files.TakeActivitySummary(TimeSpan.Zero, TimeSpan.Zero);
        Check(cached > 0 && files.CachedBytes == 0 && fileA.Ahead == null,
            $"the end of a burst frees the cached blocks ({cached:N0} bytes before, {files.CachedBytes:N0} after)");
        Check(files.Read(fileA, 4096, buffer, buffer.Length) == 4096 && buffer.AsSpan().SequenceEqual(a.AsSpan(4096, 4096)),
            "and the next read fetches from the phone again");
        files.Dispose();
    }

    /// <summary>
    /// Changes on the device appear without "Refresh file list". A folder is asked for its time at most every
    /// 10 s (here every time), and on the apps drive each file is confirmed before a program opens it.
    /// </summary>
    private static void ChangesOnTheDevice()
    {
        var phone = new FakePhone();
        for (int i = 0; i < 5; i++) phone.AddFile($"/DCIM/100APPLE/IMG_{i:D4}.JPG", new byte[1000 + i]);

        PhoneFiles unhurried = Volume(phone, "/DCIM");
        unhurried.Resolve("\\100APPLE\\IMG_0000.JPG", out _);
        int stats = phone.Stats;
        unhurried.Resolve("\\100APPLE\\IMG_0001.JPG", out _);
        unhurried.List(unhurried.Resolve("\\100APPLE", out _)!);
        Check(phone.Stats == stats, $"within 10 s of listing, lookups ask the phone nothing ({phone.Stats - stats} requests)");
        unhurried.Dispose();

        PhoneFiles photos = Volume(phone, "/DCIM", listingCheckMs: 0);
        Entry first = photos.Resolve("\\100APPLE\\IMG_0000.JPG", out _)!;
        stats = phone.Stats;
        photos.Resolve("\\100APPLE\\IMG_0001.JPG", out _);
        Check(phone.Stats - stats == 2, $"a check of unchanged folders costs one request per folder on the path ({phone.Stats - stats} for 2)");

        phone.Change("/DCIM/100APPLE/IMG_0005.JPG", new byte[2000]);
        stats = phone.Stats;
        Entry? added = photos.Resolve("\\100APPLE\\IMG_0005.JPG", out _);
        int cost = phone.Stats - stats;
        Check(added != null && added.Size == 2000, "a photo taken after the folder was listed appears without Refresh");
        // /DCIM unchanged (1), 100APPLE changed (1), then the folder's time again and the one new photo (2).
        Check(cost == 4, $"and the 5 photos already listed are not asked about again ({cost} requests)");
        Check(photos.Resolve("\\100APPLE\\IMG_0000.JPG", out _) == first, "an entry already listed stays the same object");
        phone.Change("/DCIM/100APPLE/IMG_0002.JPG", null);
        Check(photos.Resolve("\\100APPLE\\IMG_0002.JPG", out _) == null &&
              photos.List(photos.Resolve("\\100APPLE", out _)!).Count == 5, "a deleted photo disappears");
        photos.Dispose();

        // An app's Documents: files are rewritten in place, which does not change the folder's time.
        var app = new FakePhone();
        byte[] v1 = new byte[300_000];
        byte[] v2 = new byte[200_000];
        new Random(1).NextBytes(v1);
        new Random(2).NextBytes(v2);
        app.AddFile("/Documents/notes.bin", v1);
        app.AddFile("/Documents/other.bin", new byte[10]);
        PhoneFiles docs = Volume(app, "/Documents", listingCheckMs: 0, filesChange: true);
        Entry notes = docs.Resolve("\\notes.bin", out _)!;
        Check(ReadAll(docs, notes, 65536).AsSpan().SequenceEqual(v1) && docs.CachedBytes > 0,
            "an app's file reads as listed, and its blocks are cached");
        Thread.Sleep(300); // a background fetch of the file's end is over before the fake phone's files change
        app.Change("/Documents/notes.bin", v2);
        Entry? renewed = docs.Resolve("\\notes.bin", out _);
        Check(renewed != null && renewed != notes && renewed.Size == 200_000 && notes.Stale,
            "a file rewritten in place resolves to a new entry with its new size");
        Check(renewed != null && ReadAll(docs, renewed, 65536).AsSpan().SequenceEqual(v2),
            "and reads only its new contents, none of the blocks cached before the change");
        Thread.Sleep(300);
        app.Change("/Documents/notes.bin", null);
        Check(docs.Resolve("\\notes.bin", out _) == null && docs.Resolve("\\other.bin", out _) != null,
            "a deleted file is no longer found; the rest of the folder is");

        // A handle opened before the change: its next fetch from the phone must not be mixed with old blocks.
        byte[] w1 = new byte[300_000];
        byte[] w2 = new byte[300_000];
        new Random(4).NextBytes(w1);
        new Random(5).NextBytes(w2);
        app.Change("/Documents/live.bin", w1);
        Entry live = docs.Resolve("\\live.bin", out _)!;
        ReadAll(docs, live, 65536);
        OpenFile held = docs.Open(live);
        Thread.Sleep(300);
        app.Change("/Documents/live.bin", w2);
        byte[] piece = new byte[4096];
        docs.TakeActivitySummary(TimeSpan.Zero, TimeSpan.Zero); // the burst ends: cached blocks go
        int n = docs.Read(held, 0, piece, piece.Length);
        Check(n == 4096 && piece.AsSpan().SequenceEqual(w2.AsSpan(0, 4096)) && live.Stale,
            "a handle opened before a rewrite reads the new contents once it fetches from the phone again");
        docs.Close(held);
        docs.Dispose();
    }

    /// <summary>
    /// A big folder is asked about over three connections; the camera roll's lists are kept on disk, so after
    /// a re-plug an unchanged folder costs one request; Windows' directory reads go on from a binary search.
    /// </summary>
    private static void ListingAtScale(string outDir)
    {
        var phone = new FakePhone();
        for (int i = 0; i < 600; i++) phone.AddFile($"/DCIM/100APPLE/IMG_{i:D4}.JPG", new byte[100 + i]);
        for (int i = 0; i < 20; i++) phone.AddFile($"/DCIM/101APPLE/IMG_{i:D4}.JPG", new byte[50]);
        // Written "just now": it may still be growing when the list is saved.
        const string recording = "/DCIM/101APPLE/REC.MOV";
        phone.AddFile(recording, new byte[1000]);
        phone.Mtimes[recording] = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;

        string storeFile = Path.Combine(outDir, "listings-harness.bin");
        File.Delete(storeFile);
        PhoneFiles Mount() => new(new AfcClient(new FakeAfcStream(phone)), () => new AfcClient(new FakeAfcStream(phone)), "/DCIM")
        {
            Store = new ListingStore(storeFile),
        };

        PhoneFiles first = Mount();
        phone.StatDelayUs = 300; // 600 files take the main connection about 180 ms alone: time for the others to join
        int opened = FakeAfcStream.Opened;
        IReadOnlyList<Entry> big = first.List(first.Resolve("\\100APPLE", out _)!);
        int forBig = FakeAfcStream.Opened - opened;
        phone.StatDelayUs = 0;
        bool right = big.Count == 600;
        for (int i = 0; right && i < 600; i++) right = big[i].Name == $"IMG_{i:D4}.JPG" && big[i].Size == (ulong)(100 + i);
        Check(right, $"a folder of 600 files lists every file once, in name order, with its own size ({big.Count} entries)");
        Check(forBig == 2, $"and is asked about over both background connections as well ({forBig} opened for it)");
        opened = FakeAfcStream.Opened;
        IReadOnlyList<Entry> small = first.List(first.Resolve("\\101APPLE", out _)!);
        Check(small.Count == 21 && FakeAfcStream.Opened == opened, "a folder of 21 files uses the main connection only");

        Check(PhoneFileSystem.After(big, "IMG_0299.JPG") == 300 && PhoneFileSystem.After(big, "img_0599.jpg") == 600 &&
              PhoneFileSystem.After(big, "A") == 0,
            "a directory read goes on after its marker: after IMG_0299 comes index 300, after the last name nothing");

        first.SaveListings();
        Check(File.Exists(storeFile) && Path.GetFileName(ListingStore.FileFor(outDir, "00008110-000A1234ABCD001E")).Length == 25 &&
              !ListingStore.FileFor(outDir, "00008110-000A1234ABCD001E").Contains("00008110"),
            $"the lists are saved ({new FileInfo(storeFile).Length:N0} bytes) under a name that does not show the serial");
        first.Dispose();

        // Plugged in again. The recording finished meanwhile, which does not change its folder's time.
        phone.Files[recording] = new byte[5000];
        PhoneFiles second = Mount();
        int stats = phone.Stats;
        IReadOnlyList<Entry> again = second.List(second.Resolve("\\100APPLE", out _)!);
        int cost = phone.Stats - stats;
        Check(again.Count == 600 && again[599].Size == 699 && cost == 2,
            $"after a re-plug an unchanged folder of 600 files costs one request per folder on the path ({cost} for 2)");
        Entry? grown = second.Resolve("\\101APPLE\\REC.MOV", out _);
        Check(grown != null && grown.Size == 5000,
            $"a file written within the hour before the list was saved is asked about again ({grown?.Size:N0} bytes)");
        second.Dispose();

        phone.Change("/DCIM/100APPLE/IMG_0600.JPG", new byte[2000]);
        PhoneFiles third = Mount();
        stats = phone.Stats;
        IReadOnlyList<Entry> grownFolder = third.List(third.Resolve("\\100APPLE", out _)!);
        cost = phone.Stats - stats;
        Check(grownFolder.Count == 601 && grownFolder[600].Size == 2000 && cost == 3,
            $"after a re-plug a folder with one new photo costs one more request, for that photo ({cost} in all)");
        third.ClearCache();
        stats = phone.Stats;
        third.List(third.Resolve("\\100APPLE", out _)!);
        Check(phone.Stats - stats > 601, $"\"Refresh file list\" asks about every file again ({phone.Stats - stats} requests)");
        third.Dispose();

        File.WriteAllBytes(storeFile, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 });
        bool threw = false;
        SavedListing? fromGarbage = null;
        try { fromGarbage = new ListingStore(storeFile).Get("/DCIM"); }
        catch (Exception) { threw = true; }
        Check(!threw && fromGarbage == null, "a damaged saved-lists file is ignored, not an error");
        File.Delete(storeFile);
    }

    /// <summary>
    /// Settings' Microsoft Defender option. The change itself goes through Windows' administrator prompt and
    /// is never made here; the two commands are written to the output folder so their syntax can be checked.
    /// </summary>
    private static void DefenderOption(string outDir)
    {
        Check(DefenderExclusion.For("p:") == "P:\\" && DefenderExclusion.For("P") == "P:\\" &&
              DefenderExclusion.For(null) == null && DefenderExclusion.For("(no free letter)") == null,
            "a drive letter becomes the form Defender lists a drive in (P:\\); anything else gives nothing");
        var (remove, add) = DefenderExclusion.Plan(new[] { "P:\\", "Q:\\" }, new[] { "P:\\", "R:\\" });
        Check(remove.SequenceEqual(new[] { "Q:\\" }) && add.SequenceEqual(new[] { "R:\\" }),
            "moving the apps drive from Q: to R: removes Q:\\, adds R:\\ and leaves P:\\ alone");
        string move = DefenderExclusion.Script(remove, add, new[] { "P:\\", "R:\\" });
        File.WriteAllText(Path.Combine(outDir, "defender-move.ps1.txt"), move);
        Check(move.Contains("Remove-MpPreference -ExclusionPath 'Q:\\'") && move.Contains("Add-MpPreference -ExclusionPath 'R:\\'") &&
              move.Contains("-Value 'P:\\;R:\\'") && !move.Contains('"'),
            "the command removes, adds, records P:\\;R:\\ and holds no double quote");
        string off = DefenderExclusion.Script(new[] { "P:\\", "R:\\" }, Array.Empty<string>(), Array.Empty<string>());
        File.WriteAllText(Path.Combine(outDir, "defender-off.ps1.txt"), off);
        Check(off.Contains("Remove-MpPreference -ExclusionPath 'P:\\','R:\\'") && off.Contains("Remove-ItemProperty") &&
              !off.Contains("Add-MpPreference") && !off.Contains('"'),
            "switching the option off removes both drives and the record");
        bool refused = false;
        try { DefenderExclusion.Script(Array.Empty<string>(), new[] { "C:\\Users" }, new[] { "C:\\Users" }); }
        catch (ArgumentException) { refused = true; }
        Check(refused, "anything but a drive root never reaches the command line");
        Check(DefenderExclusion.Parse("P:\\;Q:\\; ;C:\\Windows;p:\\;P:\\").SequenceEqual(new[] { "P:\\", "Q:\\" }),
            "the record is read back as drive roots only, each once");
        Check(DefenderExclusion.Explain(DefenderExclusion.Declined).Length > 0 && DefenderExclusion.Explain(0).Length == 0,
            "a declined administrator prompt is explained");

        var state = new SettingsState(new Settings(), Log.Dir, false, false, "P:", "Q:", DefenderExcluded: new[] { "P:\\", "Q:\\" });
        var form = Open(state, "test", _ => true);
        CheckBox box = AllControls(form).OfType<CheckBox>().First(c => c.Text.Contains("Microsoft Defender"));
        bool Says(string text) => AllControls(form).OfType<Label>().Any(l => l.Visible && l.Text == text);
        Check(box.Checked && Says("Defender does not scan P:\\ and Q:\\."),
            "Settings shows the option on and names the drives iDryve's record holds");
        box.Checked = false;
        Check(Says("Save asks for administrator rights, then Defender scans P:\\ and Q:\\ again."),
            "clearing the box says what Save will do");
        box.Checked = true; // as it was: nothing is pending when the window closes
        form.Close();

        var none = new SettingsState(new Settings(), Log.Dir, false, false, "P:", "Q:", DefenderExcluded: Array.Empty<string>());
        form = Open(none, "test", _ => true);
        box = AllControls(form).OfType<CheckBox>().First(c => c.Text.Contains("Microsoft Defender"));
        Check(!box.Checked, "the option is off when iDryve's record is empty");
        box.Checked = true;
        Check(Says("Save asks for administrator rights, then Defender stops scanning P:\\ and Q:\\."),
            "ticking the box names the letters the drives are on");
        box.Checked = false;
        form.Close();
    }

    /// <summary>
    /// One phone handle per file, background fetches in a queue per connection, the garbage-collection figure,
    /// and the two experiments (close and open in one write; reading ahead of a scan).
    /// </summary>
    private static void ReadPath()
    {
        static byte[] Pattern(int seed, int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++) bytes[i] = (byte)(i * 7 + i / 251 + seed);
            return bytes;
        }
        static bool Same(byte[] file, long offset, byte[] got, int count) =>
            file.AsSpan((int)offset, count).SequenceEqual(got.AsSpan(0, count));
        static PhoneFiles Mount(FakePhone on, FakeAfcStream? main = null) =>
            new(new AfcClient(main ?? new FakeAfcStream(on)), () => new AfcClient(new FakeAfcStream(on)), "/DCIM")
            {
                Rates = new CopyRates(), // not the list Settings shows
            };

        var phone = new FakePhone();
        byte[] big = Pattern(1, 2_000_000);
        phone.AddFile("/DCIM/100APPLE/BIG.MOV", big);
        var buffer = new byte[4096];

        PhoneFiles files = Mount(phone);
        Entry entry = files.Resolve("\\100APPLE\\BIG.MOV", out _)!;
        var handles = new List<OpenFile>();
        bool right = true;
        int opens = phone.Opens;
        for (int i = 0; i < 5; i++)
        {
            OpenFile handle = files.Open(entry);
            handles.Add(handle);
            long offset = 100_000 + i * 300_000; // never the start, so no fetch of the file's end is started
            right &= files.Read(handle, offset, buffer, 4096) == 4096 && Same(big, offset, buffer, 4096);
        }
        Check(right && phone.Opens - opens == 1,
            $"5 open handles of one file open it on the phone once ({phone.Opens - opens}), and each reads its own part");
        foreach (OpenFile handle in handles) files.Close(handle);
        OpenFile again = files.Open(entry);
        right = files.Read(again, 1_700_000, buffer, 4096) == 4096 && Same(big, 1_700_000, buffer, 4096);
        Check(right && phone.Opens - opens == 1,
            $"on the camera roll the file stays open on the phone after its handles are closed ({phone.Opens - opens} opens in all)");
        files.Close(again);
        string? summary = files.TakeActivitySummary(TimeSpan.Zero, TimeSpan.Zero);
        Check(summary != null && summary.Contains("garbage collection paused iDryve for"),
            "the burst's log line gives the time spent in garbage collection");
        files.Dispose();

        var changing = new PhoneFiles(new AfcClient(new FakeAfcStream(phone)), () => new AfcClient(new FakeAfcStream(phone)), "/DCIM")
        {
            FilesChange = true,
        };
        entry = changing.Resolve("\\100APPLE\\BIG.MOV", out _)!;
        opens = phone.Opens;
        for (int i = 0; i < 2; i++)
        {
            OpenFile handle = changing.Open(entry);
            changing.Read(handle, 100_000 + i * 300_000, buffer, 4096);
            changing.Close(handle);
        }
        Check(phone.Opens - opens == 2,
            $"where files change, a file is closed on the phone with its last open handle ({phone.Opens - opens} opens for 2 uses)");
        changing.Dispose();

        var many = new FakePhone();
        var contents = new List<byte[]>();
        for (int i = 0; i < 40; i++)
        {
            contents.Add(Pattern(i, 200_000));
            many.AddFile($"/DCIM/100APPLE/IMG_{i:D4}.JPG", contents[i]);
        }

        var piped = new PhoneFiles(new AfcClient(new FakeAfcStream(many)), () => new AfcClient(new FakeAfcStream(many)), "/DCIM")
        {
            PipelineCloseOpen = true,
        };
        right = true;
        for (int i = 0; i < 40; i++)
        {
            OpenFile handle = piped.Open(piped.Resolve($"\\100APPLE\\IMG_{i:D4}.JPG", out _)!);
            right &= piped.Read(handle, 100_000, buffer, 4096) == 4096 && Same(contents[i], 100_000, buffer, 4096);
        }
        Check(right && many.Pipelined == 8,
            $"experiment: past 32 files open, each close travels with the next open ({many.Pipelined} of 8), and every read is right");
        piped.Dispose();

        // The sorter's date check: the start of each file, then its end, in the folder's order.
        var mainStream = new FakeAfcStream(many);
        var scan = new PhoneFiles(new AfcClient(mainStream), () => new AfcClient(new FakeAfcStream(many)), "/DCIM")
        {
            ScanAhead = 4,
        };
        right = true;
        var block = new byte[65536];
        for (int i = 0; i < 40; i++)
        {
            OpenFile handle = scan.Open(scan.Resolve($"\\100APPLE\\IMG_{i:D4}.JPG", out _)!);
            right &= scan.Read(handle, 0, block, 65536) == 65536 && Same(contents[i], 0, block, 65536);
            right &= scan.Read(handle, 200_000 - 65536, block, 65536) == 65536 && Same(contents[i], 200_000 - 65536, block, 65536);
            scan.Close(handle);
        }
        Check(right && mainStream.FileOpens == 3,
            $"experiment: in a scan, from the 4th file on the start and end arrive over the background connections " +
            $"({mainStream.FileOpens} of 40 files opened on the main one), and every read is right");
        scan.Dispose();

        PhoneFiles plain = Mount(many);
        right = true;
        for (int i = 0; i < 40; i++)
        {
            OpenFile handle = plain.Open(plain.Resolve($"\\100APPLE\\IMG_{i:D4}.JPG", out _)!);
            right &= plain.Read(handle, 0, block, 65536) == 65536 && Same(contents[i], 0, block, 65536);
            right &= plain.Read(handle, 200_000 - 65536, block, 65536) == 65536 && Same(contents[i], 200_000 - 65536, block, 65536);
            plain.Close(handle);
        }
        Check(right, "the same scan with the experiments off reads every start and end right (ends fetched by the queue's thread)");
        plain.Dispose();
    }

    private static void ConnectBackoffSteps()
    {
        var backoff = new ConnectBackoff();
        var guide = new Guidance("Unlock", "Unlock the device");
        Check(!backoff.Waiting("a/1", 0, out _, out _), "no pause before any failure");
        backoff.Failed(0, userCanFix: false, "first", null);
        Check(!backoff.Waiting("a/1", 3000, out _, out _), "after one failure the next tick tries again");
        backoff.Failed(3000, userCanFix: false, "second", guide);
        Check(backoff.Waiting("a/1", 12_999, out string status, out Guidance? shown) && status == "second" && shown == guide &&
              !backoff.Waiting("a/1", 13_000, out _, out _),
            "after the second failure: 10 s, showing that failure's status and guidance meanwhile");
        backoff.Failed(13_000, userCanFix: false, "third", null);
        Check(backoff.Waiting("a/1", 42_999, out _, out _) && !backoff.Waiting("a/1", 43_000, out _, out _),
            "after the third: 30 s");
        backoff.Failed(43_000, userCanFix: true, "fourth", guide);
        Check(backoff.Waiting("a/1", 52_999, out _, out _) && !backoff.Waiting("a/1", 53_000, out _, out _),
            "a fault the user can clear on the device is tried every 10 s");
        backoff.Failed(53_000, userCanFix: false, "fifth", null);
        Check(backoff.Waiting("a/1", 54_000, out _, out _) && !backoff.Waiting("a/1,b/2", 54_000, out _, out _),
            "plugging in or removing a device ends the pause");
    }

    private static void WinFspMounts()
    {
        var photosPhone = new FakePhone();
        byte[] heic = new byte[2 * 1024 * 1024 + 7];
        new Random(5).NextBytes(heic);
        photosPhone.AddFile("/DCIM/100APPLE/IMG_0001.HEIC", heic);
        var photos = new PhoneFiles(new AfcClient(new FakeAfcStream(photosPhone)),
            () => new AfcClient(new FakeAfcStream(photosPhone)), "/DCIM");
        var apps = new AppFolders(() => new List<AppInfo> { new("org.videolan.vlc-ios", "VLC") }, Vend, photos.GetSpace);

        var free = MountSession.FreeDrives("W:");
        string photosDrive = free[0], appsDrive = free[1];
        var photosHost = new FileSystemHost(new PhoneFileSystem(photos, "Harness"));
        var appsHost = new FileSystemHost(new PhoneFileSystem(apps, "Harness apps"));
        int r1 = photosHost.Mount(photosDrive, null, false, 0);
        int r2 = appsHost.Mount(appsDrive, null, false, 0);
        Check(r1 == 0 && r2 == 0, $"mounted photos on {photosDrive} and apps on {appsDrive} (NTSTATUS 0x{r1:X8}, 0x{r2:X8})");
        try
        {
            var info = new DriveInfo(photosDrive);
            Check(info.TotalSize == (long)photosPhone.Total && info.AvailableFreeSpace == (long)photosPhone.Free,
                $"photos drive capacity is the phone's AFC figures: total {info.TotalSize:N0} (AFC {photosPhone.Total:N0}), free {info.AvailableFreeSpace:N0} (AFC {photosPhone.Free:N0})");
            var appsInfo = new DriveInfo(appsDrive);
            Check(appsInfo.TotalSize == (long)photosPhone.Total, $"apps drive capacity is the same phone's: {appsInfo.TotalSize:N0}");
            Check(info.DriveFormat == "iDryve" && info.VolumeLabel == "Harness" && appsInfo.VolumeLabel == "Harness apps",
                $"labels: '{info.VolumeLabel}', '{appsInfo.VolumeLabel}', format {info.DriveFormat}");

            Check(File.ReadAllBytes($"{photosDrive}\\100APPLE\\IMG_0001.HEIC").AsSpan().SequenceEqual(heic), "photo read through Windows");
            string[] appDirs = Directory.GetDirectories(appsDrive + "\\").Select(Path.GetFileName).ToArray()!;
            Check(appDirs.SequenceEqual(new[] { "VLC" }), $"apps drive root through Windows: {string.Join(",", appDirs)}");
            string[] vlcFiles = Directory.GetFileSystemEntries($"{appsDrive}\\VLC").Select(Path.GetFileName).OrderBy(n => n).ToArray()!;
            Check(vlcFiles.SequenceEqual(new[] { "movie.mp4", "sub" }), $"VLC folder through Windows: {string.Join(",", vlcFiles)}");
            Check(File.ReadAllBytes($"{appsDrive}\\VLC\\movie.mp4").AsSpan().SequenceEqual(Phones["org.videolan.vlc-ios"].Files["/Documents/movie.mp4"]),
                "app file read through Windows");
            bool refused = false;
            try { File.WriteAllText($"{appsDrive}\\VLC\\new.txt", "x"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused = true; }
            Check(refused, "writing to the apps drive is refused");
            refused = false;
            try { File.Delete($"{appsDrive}\\VLC\\movie.mp4"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused = true; }
            Check(refused && File.Exists($"{appsDrive}\\VLC\\movie.mp4"), "deleting on the apps drive is refused");
        }
        finally
        {
            appsHost.Unmount(); appsHost.Dispose();
            photosHost.Unmount(); photosHost.Dispose();
            apps.Dispose();
            photos.Dispose();
        }
        Check(!Directory.Exists(photosDrive + "\\") && !Directory.Exists(appsDrive + "\\"), "both letters gone after unmount");
    }

    private static void Icons(string outDir)
    {
        int[] sizes = { 16, 24, 32 };
        int[] frames = { 0, 8, 16, 24, 32, 40, 48, 56 };
        const int cell = 136, zoom = 128;
        using var sheet = new Bitmap(cell * (frames.Length + 1), cell * sizes.Length + 120, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.FromArgb(128, 128, 128));
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            for (int row = 0; row < sizes.Length; row++)
            {
                for (int col = 0; col <= frames.Length; col++)
                {
                    using Icon icon = col == 0 ? DriveIcon.Create("P:", sizes[row]) : DriveIcon.CreateBusy("P:", sizes[row], frames[col - 1]);
                    using Bitmap bmp = icon.ToBitmap();
                    Check(bmp.Width == sizes[row], $"icon {sizes[row]} px frame {(col == 0 ? "static" : frames[col - 1].ToString())}");
                    g.DrawImage(bmp, new Rectangle(col * cell + 4, row * cell + 4, zoom, zoom));
                    // True size on a dark and a light taskbar-like strip.
                    g.FillRectangle(Brushes.Black, col * cell + 4, sizes.Length * cell + 4 + row * 36, 60, 34);
                    g.FillRectangle(Brushes.White, col * cell + 68, sizes.Length * cell + 4 + row * 36, 60, 34);
                    g.DrawImageUnscaled(bmp, col * cell + 8, sizes.Length * cell + 6 + row * 36);
                    g.DrawImageUnscaled(bmp, col * cell + 72, sizes.Length * cell + 6 + row * 36);
                }
            }
        }
        string path = Path.Combine(outDir, "icons.png");
        sheet.Save(path, ImageFormat.Png);
        Console.WriteLine($"wrote {path}");

        // Standing out: how far every busy frame is from the idle icon, and how much changes per tick at the slowest speed
        // (3 frames). Mean RGB distance per opaque pixel, 0 to 441.
        foreach (int size in sizes)
        {
            using Icon idleIcon = DriveIcon.Create("P:", size);
            using Bitmap idle = idleIcon.ToBitmap();
            var busyFrames = Enumerable.Range(0, DriveIcon.BusyFrames).Select(f =>
            {
                using Icon busy = DriveIcon.CreateBusy("P:", size, f);
                return busy.ToBitmap();
            }).ToList();
            double leastChange = busyFrames.Min(f => MeanDistance(idle, f));
            double leastMotion = Enumerable.Range(0, busyFrames.Count)
                .Min(i => MeanDistance(busyFrames[i], busyFrames[(i + 3) % busyFrames.Count]));
            Check(leastChange > 150, $"{size} px: every busy frame differs from idle by {leastChange:F0} or more (mean RGB distance)");
            Check(leastMotion > 25, $"{size} px: slowest tick changes the icon by {leastMotion:F0} or more (mean RGB distance)");
            busyFrames.ForEach(f => f.Dispose());
        }

        // The stripes one full period on (phase 1) must look exactly like phase 0, or the loop jumps once per cycle.
        var render = typeof(DriveIcon).GetMethod("Render", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        foreach (int size in sizes)
        {
            using var p0 = (Bitmap)render.Invoke(null, new object?[] { "Q:\\", size, 0f })!;
            using var p1 = (Bitmap)render.Invoke(null, new object?[] { "Q:\\", size, 1f })!;
            int differ = 0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    Color c0 = p0.GetPixel(x, y), c1 = p1.GetPixel(x, y);
                    // Float rounding of the stripe positions may move an anti-aliased edge by a level or two.
                    if (Math.Abs(c0.R - c1.R) > 3 || Math.Abs(c0.G - c1.G) > 3 || Math.Abs(c0.B - c1.B) > 3 || Math.Abs(c0.A - c1.A) > 3)
                        differ++;
                }
            Check(differ == 0, $"{size} px: phase 1 equals phase 0 ({differ} pixels differ by more than 3 levels), so the loop is seamless");
        }
    }

    /// <summary>Mean RGB distance between two same-size images over the pixels opaque in both.</summary>
    private static double MeanDistance(Bitmap a, Bitmap b)
    {
        double sum = 0;
        int n = 0;
        for (int y = 0; y < a.Height; y++)
            for (int x = 0; x < a.Width; x++)
            {
                Color p = a.GetPixel(x, y), q = b.GetPixel(x, y);
                if (p.A < 128 || q.A < 128) continue;
                sum += Math.Sqrt(Math.Pow(p.R - q.R, 2) + Math.Pow(p.G - q.G, 2) + Math.Pow(p.B - q.B, 2));
                n++;
            }
        return n == 0 ? 0 : sum / n;
    }

    private static void SettingsWindow(string outDir)
    {
        Shot(outDir, "settings.png", new Settings(), "P:", "Q:",
            "My iPhone on P:, apps on Q:. iPhone storage: 64.0 GB free of 128.0 GB.");
        // C: is always taken: shows the conflict notes.
        Shot(outDir, "settings-conflict.png", new Settings { Drive = "C:", AppsDrive = "C:" }, null, null,
            "waiting for iPhone (C:)");
        Shot(outDir, "settings-apps-off.png", new Settings { AppsDriveOn = false, AnimateIcon = false }, null, null,
            "the iPhone does not trust this PC yet. Unlock it, open iTunes or Apple Devices, tap Trust.");
        Shot(outDir, "settings-defender.png", new Settings(), "P:", "Q:",
            "My iPhone on P:, apps on Q:. iPhone storage: 64.0 GB free of 128.0 GB.", new[] { "P:\\", "Q:\\" });
    }

    /// <param name="excluded">What DiD's record of its Defender exclusions says. Never read from this PC's registry
    /// here: a window opened from the real record could ask for administrator rights when a test presses Save.</param>
    private static void Shot(string outDir, string name, Settings settings, string? photos, string? apps, string now,
        IReadOnlyList<string>? excluded = null)
    {
        var state = new SettingsState(settings, @"C:\Users\someone\AppData\Local\iDryve", true, false, photos, apps,
            DefenderExcluded: excluded ?? Array.Empty<string>());
        using var form = Open(state, now, _ => true);
        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        string path = Path.Combine(outDir, name);
        bmp.Save(path, ImageFormat.Png);
        Console.WriteLine($"wrote {path} ({form.Width}x{form.Height})");
        Check(form.Width < 900 && form.Height < 900, $"{name}: window size {form.Width}x{form.Height} is reasonable");
        form.Close();
    }

    /// <summary>Opened modeless, as TrayApp does (Show, not ShowDialog), off screen.</summary>
    private static SettingsForm Open(SettingsState state, string now, Func<SettingsChange, bool> apply,
        Func<IReadOnlyList<string>>? rates = null)
    {
        var form = new SettingsForm(state, (change, _) => apply(change), () => now, rates ?? (() => new List<string>()));
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-4000, -4000);
        form.Show();
        Application.DoEvents();
        return form;
    }

    private static IEnumerable<Control> AllControls(Control root) =>
        root.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(AllControls(c)));

    private static Button FindButton(Control root, string text) =>
        root.Controls.Cast<Control>().Select(c => c is Button b && b.Text == text ? b : FindButton(c, text)).FirstOrDefault(b => b != null)!;

    private static void GuidanceRepeat()
    {
        var gate = new GuidanceGate();
        var trust = new Guidance("Trust this PC on the iPhone", "Unlock the iPhone ...");
        var unlock = new Guidance("Unlock the iPhone", "iDryve can read ...");
        long t = 1_000_000;
        Check(gate.ShouldShow(trust, t), "first time: shown");
        // The device comes and goes every 20 s ("waiting" gives no guidance in between).
        int shown = 0;
        for (int i = 1; i <= 40; i++)
        {
            if (gate.ShouldShow(null, t + i * 20_000 - 10_000)) shown++;
            if (gate.ShouldShow(trust, t + i * 20_000)) shown++;
        }
        Check(shown == 0, $"a device flickering every 20 s for 13 min is not re-announced ({shown} repeats)");
        Check(GuidanceGate.Repeat == TimeSpan.FromHours(4), $"repeat time is {GuidanceGate.Repeat}");
        Check(gate.ShouldShow(trust, t + (long)GuidanceGate.Repeat.TotalMilliseconds + 1),
            $"shown again after {GuidanceGate.Repeat.TotalHours:F0} h");
        // Overnight, 8 hours of the same flicker: at most 2 more notifications.
        var night = new GuidanceGate();
        int overnight = 0;
        for (long ms = 0; ms < 8L * 3600_000; ms += 20_000) if (night.ShouldShow(trust, ms)) overnight++;
        Check(overnight <= 2, $"8 hours of a device flickering every 20 s: {overnight} notifications");

        // Device choice: a trusted phone beside an untrusted device is the one mounted, whatever the order.
        // Made-up serials in the two real formats: 40 hex characters (older devices) and 8-16 hex (newer ones).
        var oldPhone = new MuxDevice(27, "0123456789abcdef0123456789abcdef01234567", "USB");
        var phone = new MuxDevice(22, "00008130-0000000000000001", "USB");
        var record = new PairRecord("host", "buid", Array.Empty<byte>(), Array.Empty<byte>());
        PairRecord? Load(string serial) => serial == phone.Serial ? record : null;
        Check(MountSession.ChooseDevice(new[] { oldPhone, phone }, Load, out PairRecord? p1) == phone && p1 == record,
            "untrusted device listed first: the trusted phone is chosen");
        Check(MountSession.ChooseDevice(new[] { phone, oldPhone }, Load, out PairRecord? p2) == phone && p2 == record,
            "trusted phone listed first: chosen");
        Check(MountSession.ChooseDevice(new[] { oldPhone }, Load, out PairRecord? p3) == oldPhone && p3 == null,
            "only the untrusted device: it is reported, with no pair record");
        Check(gate.ShouldShow(unlock, t + (long)GuidanceGate.Repeat.TotalMilliseconds + 2), "a different situation is shown at once");
        gate.Reset();
        Check(gate.ShouldShow(unlock, t + (long)GuidanceGate.Repeat.TotalMilliseconds + 3), "after a mount (Reset) the same situation is shown at once");
        Check(!gate.ShouldShow(null, t), "nothing to tell: nothing shown");
    }

    private static void Tooltip()
    {
        string mounted = TrayApp.TooltipText("iDryve: My iPhone on P:, apps on Q:", "200.0 GB free of 256.0 GB");
        Check(mounted == $"iDryve {Program.Version()}\nMy iPhone on P:, apps on Q:\nStorage: 200.0 GB free of 256.0 GB",
            $"mounted: {mounted.Replace("\n", " | ")}");
        string waiting = TrayApp.TooltipText("iDryve: waiting for iPhone (P:)", null);
        Check(waiting == $"iDryve {Program.Version()}\nwaiting for iPhone (P:)", $"not mounted, no storage line: {waiting.Replace("\n", " | ")}");
        string longest = TrayApp.TooltipText(
            "iDryve: the iPhone does not trust this PC yet. Unlock it, open iTunes or Apple Devices, tap Trust.", null);
        Check(longest.Length <= 127 && longest.EndsWith("tap Trust.", StringComparison.Ordinal),
            $"the longest status fits whole in 127 characters ({longest.Length})");
        string huge = TrayApp.TooltipText("iDryve: " + new string('x', 300), "1 GB free of 2 GB");
        Check(huge.Length == 127, $"anything longer is cut to 127 characters ({huge.Length})");
        // Using an icon like this one throws when its text is over 127 characters.
        using var icon = new NotifyIcon();
        icon.Text = huge;
        Check(icon.Text == huge, "NotifyIcon accepts the capped text");
    }

    /// <summary>An iPad must never be called an iPhone.</summary>
    private static void DeviceKinds()
    {
        Check(DeviceKind.From("iPad", "iPad13,4") == "iPad", "DeviceClass iPad: iPad");
        Check(DeviceKind.From(null, "iPad8,1") == "iPad" && DeviceKind.From("", "iPad8,1") == "iPad",
            "no DeviceClass: the ProductType prefix decides (iPad8,1 is an iPad)");
        Check(DeviceKind.From("iPhone", "iPhone16,1") == "iPhone", "DeviceClass iPhone: iPhone");
        Check(DeviceKind.From("iPod", "iPod9,1") == "iPod touch", "DeviceClass iPod: iPod touch");
        Check(DeviceKind.From(null, null) == "iPhone or iPad" && DeviceKind.From("Watch", "Watch6,1") == "iPhone or iPad",
            "nothing known, or another kind: \"iPhone or iPad\"");
        Check(DeviceKind.OsName("iPad") == "iPadOS" && DeviceKind.OsName("iPhone") == "iOS", "iPadOS on an iPad, iOS on an iPhone");

        string[] errors = { "PasswordProtected", "PairingDialogResponsePending", "UserDeniedPairing", "InvalidHostID", "Other" };
        var refusals = errors.Select(e => MountSession.Refused(e, "iPad")).ToList();
        string allText = string.Join(" | ", refusals.Select(r => r.Status + " " + r.Guide?.Title + " " + r.Guide?.Text));
        Check(!allText.Contains("iPhone", StringComparison.Ordinal) && refusals.All(r => r.Status.Contains("iPad", StringComparison.Ordinal)),
            "every trust or unlock message for an iPad says iPad, never iPhone");
        Check(refusals[0].Status == "iDryve: unlock the iPad" && refusals[0].Guide?.Title == "Unlock the iPad",
            $"PasswordProtected on an iPad: \"{refusals[0].Status}\"");

        var state = new SettingsState(new Settings { Drive = "C:" }, Log.Dir, false, false, "P:", "Q:", "iPad",
            Array.Empty<string>());
        var form = Open(state, "test", _ => true);
        List<string> items = AllControls(form).OfType<ComboBox>().SelectMany(c => c.Items.Cast<object>())
            .Select(o => o.ToString() ?? "").ToList();
        Check(items.Contains("P:   iPad now") && items.Contains("Q:   iPad apps now"),
            "Settings marks the mounted letters \"iPad now\" and \"iPad apps now\"");
        Check(!items.Any(i => i.Contains("iPhone", StringComparison.Ordinal)), "no letter in Settings mentions an iPhone");
        string note = AllControls(form).OfType<Label>().Select(l => l.Text).FirstOrDefault(t => t.Contains(" is taken by ")) ?? "";
        Check(note.Contains("The iPad will go on", StringComparison.Ordinal), $"the taken-letter note names the iPad: {note}");
        form.Close();
    }

    private static void CopyRateList()
    {
        var rates = new CopyRates();
        Check(rates.Lines().Count == 0, "a new list is blank (iDryve starts with no rates)");
        var at = new DateTime(2026, 11, 18, 9, 31, 0, DateTimeKind.Local);
        rates.Note(CopyRates.MinBytes - 1, TimeSpan.FromSeconds(1), at);
        Check(rates.Lines().Count == 0, "a burst under 10 MB is left out (thumbnails)");
        rates.Note(100L * 1048576, TimeSpan.FromSeconds(2), at);
        Check(rates.Lines().SequenceEqual(new[] { "50.0 MB/s  (100 MB, 09:31)" }), $"100 MB in 2 s: {string.Join(" | ", rates.Lines())}");
        rates.Note(CopyRates.MinBytes, TimeSpan.FromSeconds(1), at.AddMinutes(1));
        rates.Note(2L << 30, TimeSpan.FromSeconds(40), at.AddMinutes(2));
        rates.Note(30L * 1048576, TimeSpan.FromSeconds(3), at.AddMinutes(3));
        Check(rates.Lines().SequenceEqual(new[] { "10.0 MB/s  (30 MB, 09:34)", "51.2 MB/s  (2.00 GB, 09:33)", "10.0 MB/s  (10 MB, 09:32)" }),
            $"exactly 10 MB counts; the newest 3 are kept, newest first: {string.Join(" | ", rates.Lines())}");
        var running = new[] { new Burst(5L * 1048576, TimeSpan.FromSeconds(1)), new Burst(379L * 1048576, TimeSpan.FromSeconds(46)) };
        List<string> withLive = rates.Lines(running);
        Check(withLive.SequenceEqual(new[] { "Current copy: 8.2 MB/s  (379 MB so far)", "10.0 MB/s  (30 MB, 09:34)", "51.2 MB/s  (2.00 GB, 09:33)" }),
            $"a running copy comes first as its average so far, a running burst under 10 MB is left out, 3 lines in all: {string.Join(" | ", withLive)}");

        // From a real burst: PhoneFiles notes it when the burst ends, with the log's Activity figures.
        var phone = new FakePhone();
        byte[] video = new byte[12 * 1048576];
        new Random(9).NextBytes(video);
        phone.AddFile("/DCIM/100APPLE/IMG_0002.MOV", video);
        var mine = new CopyRates();
        var files = new PhoneFiles(new AfcClient(new FakeAfcStream(phone)), () => new AfcClient(new FakeAfcStream(phone)), "/DCIM")
        {
            Rates = mine,
        };
        // Browsing first: a folder listing starts the burst, then 1.5 s pass before the copy.
        Entry? folder = files.Resolve("\\100APPLE", out _);
        files.List(folder!);
        Check(files.RunningBurst() is Burst browsing && browsing.Bytes == 0, "browsing alone is a burst with no bytes read yet");
        Thread.Sleep(1500);
        Entry? entry = files.Resolve("\\100APPLE\\IMG_0002.MOV", out _);
        Check(entry != null && ReadAll(files, entry, 1 << 20).AsSpan().SequenceEqual(video), "a 12 MB video reads whole");
        Check(mine.Lines().Count == 0, "nothing is listed as finished while the burst is still going");
        Burst? live = files.RunningBurst();
        Check(live is Burst b && b.Bytes == video.Length && b.Span < TimeSpan.FromSeconds(1),
            $"the running burst counts from the first read, not the listing 1.5 s earlier ({live?.Span.TotalSeconds:F3} s)");
        Check(mine.Lines(new[] { live!.Value }).FirstOrDefault()?.StartsWith("Current copy: ", StringComparison.Ordinal) == true,
            "and shows as the Current copy line");
        string? activity = files.TakeActivitySummary(TimeSpan.Zero, TimeSpan.Zero);
        var length = System.Text.RegularExpressions.Regex.Match(activity ?? "", @"folders in (\d+) s\.");
        Check(length.Success && int.Parse(length.Groups[1].Value) >= 2,
            $"the log still gives the whole burst's length, browsing included: {(activity ?? "(none)")[..Math.Min((activity ?? "(none)").Length, 120)]}");
        Check(files.RunningBurst() == null, "after the burst ends, nothing is running");
        Check(activity != null && activity.StartsWith("Activity: ", StringComparison.Ordinal) && mine.Lines().Count == 1 &&
              mine.Lines()[0].Contains("(12 MB, ", StringComparison.Ordinal),
            $"the finished burst is listed: {(mine.Lines().Count > 0 ? mine.Lines()[0] : "(none)")}");
        string logRate = System.Text.RegularExpressions.Regex.Match(activity ?? "", @"\(([0-9.]+) MB/s\)").Groups[1].Value;
        Check(logRate.Length > 0 && mine.Lines()[0].StartsWith(logRate + " MB/s", StringComparison.Ordinal),
            $"the listed rate equals the log's Activity rate ({logRate} MB/s)");
        files.Dispose();
    }

    private static void SettingsButtons()
    {
        var state = new SettingsState(new Settings(), Log.Dir, false, false, null, null, DefenderExcluded: Array.Empty<string>());
        int applied = 0;

        string expected = $"iDryve {Program.Version()} {DateTime.Now:dd}:{DateTime.Now:MM}:{DateTime.Now:yyyy}";
        var about = Open(state, "test", _ => true);
        bool found = AllControls(about).OfType<Label>().Any(l => l.Text == expected);
        Check(found, $"About heading reads \"{expected}\" (version and build date DD:MM:YYYY)");
        var labels = AllControls(about).OfType<Label>().Where(l => l.Visible && l.Text.Trim().Length > 0)
            .OrderBy(l => l.PointToScreen(System.Drawing.Point.Empty).Y).ToList();
        Check(labels.Count > 0 && labels[0].Text == "iDryve (Dragyn iPhone Dryve)" && labels[0].Font.Bold,
            $"the topmost text is the bold heading \"iDryve (Dragyn iPhone Dryve)\" (found \"{(labels.Count > 0 ? labels[0].Text : "")}\")");
        string[] texts = labels.Select(l => l.Text).ToArray();
        int logHint = Array.IndexOf(texts, "Browse to change location for logs.");
        Check(logHint > Array.IndexOf(texts, "Log folder") && Array.IndexOf(texts, "Log folder") >= 0,
            "\"Browse to change location for logs.\" sits under the log folder");
        Check(texts.Any(t => System.Text.RegularExpressions.Regex.IsMatch(t, @"^App folders mapped to [A-Z]:\.$")),
            $"apps note reads \"App folders mapped to X:.\" (found \"{texts.FirstOrDefault(t => t.Contains("pp folders")) ?? ""}\")");
        int ratesTitle = Array.IndexOf(texts, "Last observed data rates:");
        int nowLine = Array.FindIndex(texts, t => t.StartsWith("Now: ", StringComparison.Ordinal));
        Check(nowLine >= 0 && ratesTitle == nowLine + 1, "\"Last observed data rates:\" comes right under the Now line");
        Label rateLines = AllControls(about).OfType<Label>().Single(l => l.Text.Contains('\n') && l.Text.Trim().Length == 0);
        Check(rateLines.Text.Split('\n').Length == CopyRates.Kept, "with no copies yet, the rates are three blank lines");
        int blankHeight = about.Height;
        about.Close();

        var shown = new List<string> { "57.3 MB/s  (2.41 GB, 09:31)" };
        about = Open(state, "test", _ => true, () => shown);
        rateLines = AllControls(about).OfType<Label>().Single(l => l.Text.StartsWith("57.3 MB/s", StringComparison.Ordinal));
        Check(rateLines.Text == "57.3 MB/s  (2.41 GB, 09:31)\n \n ", $"one copy: its line, then two blank ones ({rateLines.Text.Replace("\n", " | ")})");
        Check(about.Height == blankHeight, $"the window keeps its height as rates appear ({blankHeight} then {about.Height})");
        shown.Insert(0, "60.0 MB/s  (300 MB, 09:40)");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!rateLines.Text.StartsWith("60.0", StringComparison.Ordinal) && watch.Elapsed < TimeSpan.FromSeconds(8))
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
        Check(rateLines.Text.StartsWith("60.0 MB/s", StringComparison.Ordinal) && watch.Elapsed > TimeSpan.FromSeconds(3.5) &&
              watch.Elapsed < TimeSpan.FromSeconds(6.5),
            $"an open window shows a new copy at its next 5 s refresh ({watch.Elapsed.TotalSeconds:F1} s)");
        about.Close();

        var form = Open(state, "test", _ => { applied++; return true; });
        FindButton(form, "Cancel").PerformClick();
        Application.DoEvents();
        Check(form.IsDisposed && applied == 0, "Cancel closes the modeless window without applying anything");

        form = Open(state, "test", _ => { applied++; return true; });
        ((Button)form.CancelButton!).PerformClick();  // what Esc does
        Application.DoEvents();
        Check(form.IsDisposed && applied == 0, "Esc (the CancelButton) closes it too");

        form = Open(state, "test", _ => { applied++; return true; });
        FindButton(form, "Save").PerformClick();
        Application.DoEvents();
        Check(form.IsDisposed && applied == 1, "Save applies once and closes");

        form = Open(state, "test", _ => { applied++; return false; });
        FindButton(form, "Save").PerformClick();
        Application.DoEvents();
        Check(!form.IsDisposed && applied == 2, "Save stays open when applying is cancelled");
        form.Close();
    }
}
