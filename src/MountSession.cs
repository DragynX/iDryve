using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using Fsp;
using Microsoft.Win32;

namespace DiD;

/// <summary>What to mount: the photos drive's preferred letter, and whether and where the apps drive goes.</summary>
/// <param name="AppsDrive">Preferred letter for the apps drive, or null for the next free letter after the photos drive.</param>
internal sealed record MountOptions(string Drive, bool Apps, string? AppsDrive);

/// <summary>A notification telling the user what to do on the device or PC, shown once when the situation starts.</summary>
internal sealed record Guidance(string Title, string Text);

/// <summary>
/// Spaces out connection attempts that keep failing. The tray loop ticks every 3 s, and each try costs a lockdown
/// session and a TLS handshake, which a device that refuses (locked since it was switched on, say) and is left plugged
/// in would otherwise get all day. The second try follows on the next tick, the third after 10 s, and
/// later ones after 30 s, or 10 s where the user can clear the fault on the device (unlock it, tap Trust), so the
/// mount still follows soon after they do. Starts again when a device is plugged in or removed.
/// Not thread-safe: MountSession.TryStart only runs under TrayApp's session lock.
/// </summary>
internal sealed class ConnectBackoff
{
    private string _plugged = "";
    private int _failures;
    private long _retryAtMs;
    private string _status = "";
    private Guidance? _guidance;

    /// <summary>True while the last failure's pause is running; then the status and guidance are that failure's.</summary>
    /// <param name="plugged">The USB devices present, by serial and usbmux device id.</param>
    public bool Waiting(string plugged, long nowMs, out string status, out Guidance? guidance)
    {
        if (plugged != _plugged)
        {
            Reset();
            _plugged = plugged;
        }
        status = _status;
        guidance = _guidance;
        return _failures > 0 && nowMs < _retryAtMs;
    }

    public void Failed(long nowMs, bool userCanFix, string status, Guidance? guidance)
    {
        _failures++;
        long pause = _failures < 2 ? 0 : _failures == 2 || userCanFix ? 10_000 : 30_000;
        _retryAtMs = nowMs + pause;
        _status = status;
        _guidance = guidance;
    }

    public void Reset()
    {
        _failures = 0;
        _retryAtMs = 0;
    }
}

/// <summary>
/// One mounted iPhone or iPad: the AFC connection plus the WinFsp photos drive on top of it, and optionally the apps
/// drive (apps' shared Documents, read through house_arrest). Messages name the device by its kind (DeviceKind).
/// </summary>
internal sealed class MountSession : IDisposable
{
    private const string RootPath = "/DCIM";

    private readonly string _serial;
    private readonly PhoneFiles _files;
    private readonly FileSystemHost _host;
    private readonly AppFolders? _apps;
    private readonly FileSystemHost? _appsHost;

    private MountSession(string serial, string kind, string drive, string? appsDrive, string status, PhoneFiles files,
        FileSystemHost host, AppFolders? apps, FileSystemHost? appsHost)
    {
        _serial = serial;
        Kind = kind;
        Drive = drive;
        AppsDrive = appsDrive;
        Status = status;
        _files = files;
        _host = host;
        _apps = apps;
        _appsHost = appsHost;
    }

    /// <summary>"iPhone", "iPad" or "iPod touch" (<see cref="DeviceKind"/>), for the tray's and Settings' wording.</summary>
    public string Kind { get; }

    /// <summary>The letter actually mounted, e.g. "Q:" when the preferred "P:" was taken.</summary>
    public string Drive { get; }

    /// <summary>The apps drive's letter, or null when it is off or could not be mounted.</summary>
    public string? AppsDrive { get; }

    /// <summary>The tray status line while mounted.</summary>
    public string Status { get; }

    /// <summary>True while a lost connection is being re-established. The drive stays mounted meanwhile.</summary>
    public bool Reconnecting => _files.Reconnecting || _apps is { Reconnecting: true };

    /// <summary>Bytes handed to programs from both drives since mounting. Read by the tray's UI thread without a lock.</summary>
    public long ProgramBytes => _files.ProgramBytes + (_apps?.ProgramBytes ?? 0);

    /// <summary>Milliseconds since a program last read a file on either drive. Lock-free, like <see cref="ProgramBytes"/>.</summary>
    public long MsSinceLastRead => Math.Min(_files.MsSinceLastRead, _apps?.MsSinceLastRead ?? long.MaxValue);

    /// <summary>USB serials already logged as having no pair record. TryStart only runs under TrayApp's session lock.</summary>
    private static readonly HashSet<string> UntrustedLogged = new(StringComparer.Ordinal);

    /// <summary>Under TrayApp's session lock, like TryStart.</summary>
    private static readonly ConnectBackoff Backoff = new();

    /// <summary>The next TryStart connects at once: the user asked for it (Reconnect, or new drive letters).</summary>
    public static void RetryNow() => Backoff.Reset();

    /// <summary>Stops a reconnect in progress on either drive, so whatever waits for it (an unmount, Exit) can go on.</summary>
    public void CancelReconnect()
    {
        _files.CancelReconnect();
        _apps?.CancelReconnect();
    }

    /// <summary>
    /// The USB device to mount: the first one this PC has a pair record for, so an untrusted device plugged in beside the
    /// user's phone never stands in its way. With none trusted, the first device, with <paramref name="pair"/> null.
    /// Each untrusted serial is logged once, so the log says which device it was.
    /// </summary>
    internal static MuxDevice ChooseDevice(IReadOnlyList<MuxDevice> usb, Func<string, PairRecord?> loadPair,
        out PairRecord? pair)
    {
        foreach (MuxDevice candidate in usb)
        {
            pair = loadPair(candidate.Serial);
            if (pair != null) return candidate;
            if (UntrustedLogged.Add(candidate.Serial))
                Log.Info($"USB device {candidate.Serial} (usbmux device {candidate.DeviceId}) has no pair record, in usbmuxd or " +
                         @"C:\ProgramData\Apple\Lockdown: it has not trusted this PC");
        }
        pair = null;
        return usb[0];
    }

    /// <summary>A live AFC connection plus what lockdown said about the phone.</summary>
    private sealed record PhoneConnection(AfcClient Afc, int DeviceId, string Label, string Model, string OsVersion,
        string Kind);

    /// <summary>
    /// Connects to the USB iPhone or iPad (see <see cref="ChooseDevice"/>) and mounts it on the preferred letter, or on
    /// the next free letter if that one is in use. Returns null with a status line on failure, and with
    /// <paramref name="guidance"/> when the user can fix it.
    /// </summary>
    public static MountSession? TryStart(MountOptions options, out string status, out Guidance? guidance)
    {
        string drive = options.Drive;
        guidance = null;
        List<MuxDevice> usb;
        try
        {
            usb = Usbmux.ListDevices().Where(d => d.ConnectionType == "USB").ToList();
        }
        catch (SocketException)
        {
            status = "iDryve: Apple Mobile Device Service is not running. Install iTunes or Apple Devices.";
            guidance = new Guidance("Apple Mobile Device Service is not running",
                $"iDryve reads the {DeviceKind.Unknown} through it. It comes with iTunes, or with Apple's Apple Devices app " +
                "from the Microsoft Store. Install one of them, or start the service in Windows' Services.");
            return null;
        }
        if (usb.Count == 0)
        {
            Backoff.Reset();
            status = $"iDryve: waiting for {DeviceKind.Unknown} ({drive})";
            return null;
        }
        if (Backoff.Waiting(string.Join(",", usb.Select(d => $"{d.Serial}/{d.DeviceId}")), Environment.TickCount64,
                out status, out guidance))
            return null;
        guidance = null;

        MuxDevice device = ChooseDevice(usb, PairRecord.Load, out PairRecord? pair);
        // Asked once per serial, before any session, so even an untrusted iPad is not called an iPhone.
        string kind = DeviceKind.Probe(device);
        if (pair == null)
        {
            status = $"iDryve: the {kind} does not trust this PC yet. Unlock it, open iTunes or Apple Devices, tap Trust.";
            guidance = new Guidance($"Trust this PC on the {kind}",
                $"Unlock the {kind} and open iTunes or Apple Devices on this PC. When the {kind} asks whether to trust " +
                "this computer, tap Trust and enter the passcode. iDryve mounts it a few seconds later.");
            return null;
        }

        string serial = device.Serial;
        PairRecord record = pair;
        PhoneConnection first;
        PhoneFiles files;
        try
        {
            first = Connect(serial, record);
            kind = first.Kind != DeviceKind.Unknown ? first.Kind : kind;
            DeviceKind.Remember(serial, kind);
            int deviceId = first.DeviceId;
            string reconnectKind = kind;

            // The new device id tells the log whether the device left USB (new id) or only AFC dropped (same id).
            AfcClient Reconnect()
            {
                PhoneConnection again = Connect(serial, record);
                Log.Info($"Found the {reconnectKind} as USB device {again.DeviceId} (was {deviceId})");
                deviceId = again.DeviceId;
                return again.Afc;
            }

            // The second connection, for DiD's background fetches, is a plain connect: it is not a reconnect.
            // The camera roll's folder lists are kept on disk between mounts, in DiD's own folder whatever the log
            // folder is set to: a folder that has not changed then costs one request, not one per photo.
            ListingStore.DeleteOld(Log.DefaultDir);
            files = new PhoneFiles(first.Afc, Reconnect, RootPath, () => Connect(serial, record).Afc)
            {
                Store = new ListingStore(ListingStore.FileFor(Log.DefaultDir, serial)),
                // Experiments, off unless these environment variables are set when DiD starts.
                PipelineCloseOpen = Environment.GetEnvironmentVariable("DID_PIPELINE") == "1",
                ScanAhead = int.TryParse(Environment.GetEnvironmentVariable("DID_SCAN_AHEAD"), out int ahead)
                    ? Math.Clamp(ahead, 0, 16)
                    : 0,
            };
            if (files.PipelineCloseOpen || files.ScanAhead > 0)
                Log.Info($"Experiments on for the photos drive: close and open in one write {(files.PipelineCloseOpen ? "on" : "off")} " +
                         $"(DID_PIPELINE), reading {files.ScanAhead} files ahead in a scan (DID_SCAN_AHEAD)");
        }
        catch (LockdownException ex)
        {
            Log.ErrorOnce("Lockdown refused", ex);
            (status, guidance) = Refused(ex.Error, kind);
            Backoff.Failed(Environment.TickCount64, userCanFix: guidance != null, status, guidance);
            return null;
        }
        catch (AfcException ex) when (ex.Code == AfcClient.ErrorObjectNotFound)
        {
            status = $"iDryve: the {kind} has no DCIM folder (no photos on it?)";
            guidance = new Guidance($"No photos on the {kind}",
                $"The {kind} has no camera roll folder (DCIM) yet. Take a photo and iDryve mounts it.");
            Backoff.Failed(Environment.TickCount64, userCanFix: true, status, guidance);
            return null;
        }
        catch (Exception ex)
        {
            Log.ErrorOnce($"Connecting to the {kind} failed", ex);
            status = $"iDryve: could not connect to the {kind}, see log";
            Backoff.Failed(Environment.TickCount64, userCanFix: false, status, guidance);
            return null;
        }

        FileSystemHost? host;
        string? mounted;
        int result;
        try
        {
            (host, mounted, result) = MountOn(FreeDrives(drive), () => new PhoneFileSystem(files, first.Label));
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException)
        {
            // Retried every 3 s and a failed type initializer never recovers, so log it once.
            Log.ErrorOnce("WinFsp not available", ex);
            files.Dispose();
            bool installed = WinFspInstalled();
            status = installed
                ? "iDryve: WinFsp is installed but could not be loaded, see log"
                : "iDryve: WinFsp is not installed. Run: winget install -e --id WinFsp.WinFsp";
            guidance = installed ? null : new Guidance("WinFsp is not installed",
                "iDryve needs it to make the drive. Run iDryve's Setup again, or in a command prompt run: winget install -e --id WinFsp.WinFsp");
            // Each try connects to the device first, only to close it again.
            Backoff.Failed(Environment.TickCount64, userCanFix: false, status, guidance);
            return null;
        }
        catch (Exception ex)
        {
            Log.ErrorOnce("Mount failed", ex);
            files.Dispose();
            status = $"iDryve: could not mount the {kind}, see log";
            Backoff.Failed(Environment.TickCount64, userCanFix: false, status, guidance);
            return null;
        }

        if (mounted == null || host == null)
        {
            files.Dispose();
            status = result == int.MinValue
                ? $"iDryve: no free drive letter for the {kind}"
                : $"iDryve: could not mount the {kind} on any free letter (NTSTATUS 0x{result:X8})";
            Backoff.Failed(Environment.TickCount64, userCanFix: result == int.MinValue, status, guidance);
            return null;
        }
        Backoff.Reset();

        var (total, free) = files.GetSpace();
        Log.Info($"Mounted {first.Label} ({device.Serial}, {kind} {first.Model}, {DeviceKind.OsName(kind)} {first.OsVersion}, " +
                 $"USB device {first.DeviceId}) {RootPath} on {mounted}; " +
                 $"{kind} storage {Gb(total)}, {Gb(free)} free (from AFC)");
        // A program set to read the preferred letter reads this other drive instead of the device.
        if (mounted != drive) Log.Info($"{drive} is held by {DescribeDrive(drive)}; the {kind} is on {mounted}\\");

        var (apps, appsHost, appsMounted) = options.Apps
            ? MountApps(serial, record, first.Label, files, mounted, options.AppsDrive)
            : (null, null, null);

        status = $"iDryve: {first.Label} on {mounted}" +
                 (mounted != drive ? $" ({drive} is in use)" : "") +
                 (appsMounted != null ? $", apps on {appsMounted}" : "");
        return new MountSession(device.Serial, kind, mounted, appsMounted, status, files, host, apps, appsHost);
    }

    /// <summary>
    /// Mounts the apps drive on the preferred letter, or the next free letter after the photos drive. A failure here
    /// is logged and leaves the photos drive as it is.
    /// </summary>
    private static (AppFolders?, FileSystemHost?, string?) MountApps(string serial, PairRecord record, string label,
        PhoneFiles photos, string photosDrive, string? preferred)
    {
        var apps = new AppFolders(
            () =>
            {
                using Stream stream = OpenService(serial, record, PhoneApps.InstallationProxyService).Stream;
                return PhoneApps.BrowseFileSharingApps(stream);
            },
            bundleId =>
            {
                Stream stream = OpenService(serial, record, PhoneApps.HouseArrestService).Stream;
                try
                {
                    PhoneApps.VendDocuments(stream, bundleId);
                    return new AfcClient(stream);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            },
            photos.GetSpace);

        string first = preferred ?? NextLetter(photosDrive);
        try
        {
            List<string> candidates = FreeDrives(first).Where(d => d != photosDrive).ToList();
            var (host, mounted, result) = MountOn(candidates, () => new PhoneFileSystem(apps, label + " apps"));
            if (host != null && mounted != null)
            {
                Log.Info($"Mounted the apps drive (apps' shared files) on {mounted}");
                if (preferred != null && mounted != preferred)
                    Log.Info($"{preferred} is held by {DescribeDrive(preferred)}; the apps drive is on {mounted}\\");
                return (apps, host, mounted);
            }
            Log.Info(result == int.MinValue
                ? "No free drive letter for the apps drive"
                : $"Could not mount the apps drive on any free letter (NTSTATUS 0x{result:X8})");
        }
        catch (Exception ex)
        {
            Log.Error("Mounting the apps drive failed", ex);
        }
        apps.Dispose();
        return (null, null, null);
    }

    /// <summary>
    /// Mounts on the first candidate that works. Like WinFsp's own "*:" mode, a letter that still fails to mount is
    /// skipped for the next one. Result int.MinValue means there were no candidates.
    /// </summary>
    private static (FileSystemHost? Host, string? Drive, int Result) MountOn(List<string> candidates,
        Func<PhoneFileSystem> makeFileSystem)
    {
        int result = int.MinValue;
        foreach (string candidate in candidates)
        {
            var host = new FileSystemHost(makeFileSystem());
            try
            {
                result = host.Mount(candidate, null, false, 0);
            }
            catch
            {
                host.Dispose();
                throw;
            }
            if (result == 0) return (host, candidate, 0);
            Log.Info($"Mount on {candidate} failed with NTSTATUS 0x{result:X8}, trying the next letter");
            host.Dispose();
        }
        return (null, null, result);
    }

    /// <summary>What the user can do about a lockdown refusal. Error names as lockdownd sends them (pymobiledevice3 exceptions.py).</summary>
    internal static (string Status, Guidance? Guide) Refused(string error, string kind) => error switch
    {
        "PasswordProtected" => ($"iDryve: unlock the {kind}",
            new Guidance($"Unlock the {kind}", $"iDryve can read the {kind} once it has been unlocked.")),
        "PairingDialogResponsePending" => ($"iDryve: tap Trust on the {kind}",
            new Guidance($"Tap Trust on the {kind}", $"The {kind} is asking whether to trust this PC. Tap Trust and enter the passcode.")),
        "UserDeniedPairing" => ($"iDryve: the {kind} was told not to trust this PC",
            new Guidance($"The {kind} said Don't Trust",
                $"Unplug the {kind} and plug it back in, then tap Trust when it asks. Open iTunes or Apple Devices if it does not ask.")),
        "InvalidHostID" => ($"iDryve: the {kind} no longer trusts this PC. Open iTunes or Apple Devices and tap Trust.",
            new Guidance($"The {kind} no longer trusts this PC",
                $"Its list of trusted computers was reset. Unlock it, open iTunes or Apple Devices on this PC, and tap Trust when the {kind} asks.")),
        _ => ($"iDryve: the {kind} refused ({error}). Unlock it; if needed tap Trust again in iTunes or Apple Devices.", null),
    };

    /// <summary>
    /// Opens AFC on the phone with this serial number. The phone is looked up by serial each time
    /// because its usbmux device id changes when it drops off USB and comes back.
    /// </summary>
    private static PhoneConnection Connect(string serial, PairRecord pair)
    {
        string label = DeviceKind.Unknown, model = "unknown model", os = "unknown", kind = DeviceKind.Unknown;
        var (stream, deviceId) = OpenService(serial, pair, AfcClient.ServiceName, lockdown =>
        {
            // Kind, model and system version only shape wording and the log; never let them stop a mount.
            string Value(string key, string fallback)
            {
                try { return lockdown.GetValue(key) ?? fallback; }
                catch (LockdownException) { return fallback; }
            }

            model = Value("ProductType", "unknown model");
            kind = DeviceKind.From(Value("DeviceClass", ""), model);
            label = lockdown.GetValue("DeviceName") ?? kind;
            os = Value("ProductVersion", "unknown");
        });
        return new PhoneConnection(new AfcClient(stream), deviceId, label, model, os, kind);
    }

    /// <summary>
    /// Starts a lockdown service on the USB phone with this serial and returns a connection to it, TLS-wrapped when the
    /// phone asks. <paramref name="beforeStart"/> can query lockdown first, inside the same session.
    /// </summary>
    private static (Stream Stream, int DeviceId) OpenService(string serial, PairRecord pair, string service,
        Action<Lockdown>? beforeStart = null)
    {
        MuxDevice device = Usbmux.ListDevices().FirstOrDefault(d => d.Serial == serial && d.ConnectionType == "USB")
                           ?? throw new IOException("the device is not on USB");
        using var lockdown = new Lockdown(device.DeviceId);
        lockdown.StartSession(pair);
        beforeStart?.Invoke(lockdown);
        var (port, ssl) = lockdown.StartService(service);
        Stream stream = Usbmux.Connect(device.DeviceId, port);
        try
        {
            if (ssl) stream = Tls.Wrap(stream, pair);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        return (stream, device.DeviceId);
    }

    private static string Gb(ulong bytes) => $"{bytes / 1e9:F1} GB";

    /// <summary>The phone's storage as Explorer will show it, e.g. "64.0 GB free of 128.0 GB", or null before the first answer.</summary>
    public string? SpaceText()
    {
        var (total, free) = _files.GetSpace();
        return total == 0 ? null : $"{Gb(free)} free of {Gb(total)}";
    }

    /// <summary>The letter after this one, wrapping from Z: to D:.</summary>
    private static string NextLetter(string drive) => drive[0] >= 'Z' ? "D:" : (char)(drive[0] + 1) + ":";

    /// <summary>What holds a drive letter, for the log and Settings, e.g. "a Fixed drive labelled 'Photos' (NTFS)".</summary>
    internal static string DescribeDrive(string drive)
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Network\" + drive[0]))
            {
                if (key?.GetValue("RemotePath") is string remote) return $"a mapped network drive ({remote})";
            }
            var info = new DriveInfo(drive);
            return info.IsReady
                ? $"a {info.DriveType} drive labelled '{info.VolumeLabel}' ({info.DriveFormat})"
                : $"a {info.DriveType} drive that is not ready";
        }
        catch (Exception ex)
        {
            return $"an unknown drive ({ex.Message})";
        }
    }

    /// <summary>WinFsp registers its install folder in the 32-bit registry view (HKLM\SOFTWARE\WOW6432Node\WinFsp).</summary>
    private static bool WinFspInstalled()
    {
        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using RegistryKey? key = root.OpenSubKey(@"SOFTWARE\WinFsp");
            return key?.GetValue("InstallDir") is string dir && File.Exists(Path.Combine(dir, "bin", "winfsp-x64.dll"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Letters in use now: drives Windows lists, plus remembered network drives that are not connected.</summary>
    internal static HashSet<char> UsedLetters()
    {
        var used = new HashSet<char>();
        foreach (string root in Environment.GetLogicalDrives())
            used.Add(char.ToUpperInvariant(root[0]));

        // Remembered network drives that are not connected right now are missing from GetLogicalDrives.
        using (var network = Registry.CurrentUser.OpenSubKey("Network"))
        {
            if (network != null)
                foreach (string name in network.GetSubKeyNames())
                    if (name.Length == 1) used.Add(char.ToUpperInvariant(name[0]));
        }
        return used;
    }

    /// <summary>
    /// Free letters to try, in order: the preferred one, the letters after it up to Z, then D onwards.
    /// WinFsp does not check an explicit letter itself (it calls DefineDosDevice directly), so DiD must.
    /// <paramref name="alsoFree"/> are letters to count as free, such as DiD's own drives in a Settings preview.
    /// </summary>
    internal static List<string> FreeDrives(string preferred, IEnumerable<string>? alsoFree = null)
    {
        HashSet<char> used = UsedLetters();
        if (alsoFree != null)
            foreach (string drive in alsoFree)
                used.Remove(char.ToUpperInvariant(drive[0]));

        var free = new List<string>();
        int first = preferred[0] - 'A';
        for (int i = 0; i < 26; i++)
        {
            char letter = (char)('A' + (first + i) % 26);
            // A: to C: only when asked for explicitly, never as a fallback.
            if (used.Contains(letter) || (i > 0 && letter < 'D')) continue;
            free.Add(letter + ":");
        }
        return free;
    }

    /// <summary>False when the drive should be unmounted, with the reason for the log.</summary>
    public bool IsAlive(out string reason)
    {
        reason = "";
        if (_files.Broken)
        {
            reason = $"the connection to the {Kind} was lost and could not be re-established";
            return false;
        }
        // The phone can be off USB for several seconds while a reconnect waits for it.
        if (_files.Reconnecting) return true;
        try
        {
            if (Usbmux.ListDevices().Any(d => d.Serial == _serial && d.ConnectionType == "USB")) return true;
            reason = $"the {Kind} is no longer on USB";
        }
        catch (Exception ex)
        {
            reason = $"usbmux ListDevices failed: {ex.Message}";
        }
        return false;
    }

    public void ClearCache()
    {
        _files.ClearCache();
        _apps?.ClearCache();
    }

    /// <summary>How long an app folder's phone connection may sit unused before it is closed (it reopens on use).</summary>
    private static readonly TimeSpan AppIdleClose = TimeSpan.FromMinutes(2);

    /// <summary>Closes the phone connections of app folders nobody has used for a while. The tray loop calls it every 3 s.</summary>
    public void CloseIdleApps() => _apps?.CloseIdle(AppIdleClose);

    /// <summary>Writes the camera roll's folder lists to disk if they changed. The tray loop calls it every 3 s.</summary>
    public void SaveListings() => _files.SaveListings();

    /// <summary>
    /// Log lines about reading from the drives: a status line for every 20 s in which something was read,
    /// and the totals once a drive has been idle for 30 s. The tray loop asks every 3 s.
    /// </summary>
    public IEnumerable<string> TakeActivitySummaries() => Summaries(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20));

    /// <summary>Bursts of reads still going on either drive, for Settings' "Current copy" line. Any thread.</summary>
    public List<Burst> RunningCopies()
    {
        var bursts = new List<Burst>();
        if (_files.RunningBurst() is Burst photos) bursts.Add(photos);
        if (_apps != null) bursts.AddRange(_apps.RunningBursts());
        return bursts;
    }

    private IEnumerable<string> Summaries(TimeSpan idle, TimeSpan every)
    {
        if (_files.TakeActivitySummary(idle, every) is string photos) yield return photos;
        if (_apps != null)
            foreach (string line in _apps.TakeActivitySummaries(idle, every))
                yield return "Apps drive, " + line;
    }

    private bool _disposed;

    /// <summary>Safe to call twice, and one step failing never skips the ones after it: a drive left half unmounted
    /// would be tried again by the tray loop every 3 s.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Step("writing the last activity lines", () =>
        {
            foreach (string activity in Summaries(TimeSpan.Zero, TimeSpan.Zero)) Log.Info(activity);
        });
        // A drive operation waiting on a reconnect would otherwise hold up the unmount for the whole window.
        Step("cancelling a reconnect", CancelReconnect);
        Step("saving the folder lists", SaveListings);
        if (_appsHost != null) Unmount(_appsHost, AppsDrive);
        Unmount(_host, Drive);
        Step("closing the apps drive's connections", () => _apps?.Dispose());
        Step("closing the device connection", _files.Dispose);
        Log.Info(AppsDrive != null ? $"Unmounted {Drive} and {AppsDrive}" : $"Unmounted {Drive}");
    }

    private static void Step(string what, Action step)
    {
        try { step(); }
        catch (Exception ex) { Log.Error($"Unmount: {what} failed", ex); }
    }

    private static void Unmount(FileSystemHost host, string? drive)
    {
        try
        {
            host.Unmount();
            host.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error($"Unmount of {drive} failed", ex);
        }
    }
}
