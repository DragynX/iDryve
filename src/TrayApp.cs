using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DiD;

/// <summary>
/// Tray icon plus a background loop that mounts the iPhone or iPad when it appears
/// and unmounts it when it goes away.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "DiD";
    /// <summary>Starts every status line (MountSession), and is left out where the name is already shown.</summary>
    private const string StatusPrefix = "iDryve: ";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    /// <summary>A program read the drive this recently: moving the drive now would interrupt it, so Settings asks first.</summary>
    private const long BusyWithinMs = 30_000;

    private readonly NotifyIcon _icon;
    private readonly IconAnimation _animation;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _reconnectItem;
    private readonly SynchronizationContext _ui;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sessionLock = new();
    private readonly Task _loop;
    private MountSession? _session;

    /// <summary>UI thread only. What was saved, plus this run's --drive if one was given.</summary>
    private Settings _settings;
    /// <summary>Read by the watch loop; replaced whole by the UI thread when Settings are saved.</summary>
    private volatile MountOptions _options;
    /// <summary>The mounted session, for the UI thread's lock-free reads (icon animation, Settings, About).
    /// The session lock can be held for many seconds while the phone reconnects.</summary>
    private volatile MountSession? _live;
    // Written by the watch loop, read on the UI thread.
    private volatile string _status = "";
    private volatile string? _space;
    /// <summary>Under _sessionLock. Decides when a guidance notification is shown.</summary>
    private readonly GuidanceGate _guidance = new();
    private SettingsForm? _settingsForm;

    public TrayApp(Settings settings, string? driveOverride)
    {
        _settings = settings;
        if (driveOverride != null) _settings.Drive = driveOverride;
        _options = OptionsFrom(_settings);

        var menu = new ContextMenuStrip();
        // The apps drive has no menu item of its own; Explorer shows it.
        _openItem = new ToolStripMenuItem($"Open {_settings.Drive}\\", null, (_, _) => OpenDrive());
        menu.Items.Add(_openItem);
        menu.Items.Add("Refresh file list", null, (_, _) => Task.Run(Refresh));
        // Names the connected device's kind once one is mounted (ShowDrive), never "iPhone" for an iPad.
        _reconnectItem = new ToolStripMenuItem($"Reconnect {DeviceKind.Unknown}", null, (_, _) => Reconnect());
        menu.Items.Add(_reconnectItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open log", null, (_, _) => OpenLog());
        menu.Items.Add("Open log folder", null, (_, _) => OpenLogFolder());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Settings...", null, (_, _) => ShowSettings());
        menu.Items.Add($"About iDryve {Program.Version()}", null, (_, _) => ShowSettings());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());

        // Creating the menu installs the WinForms synchronization context on this thread.
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _icon = new NotifyIcon
        {
            Text = TooltipText("starting", null),
            ContextMenuStrip = menu,
        };
        _animation = new IconAnimation(_icon, _settings.Drive, _settings.AnimateIcon, () => _live?.ProgramBytes);
        // Shown once it has its picture, so the tray never shows a blank slot.
        _icon.Visible = true;
        _icon.DoubleClick += (_, _) => OpenDrive();

        MigrateStartup();

        // Sleep and resume drop the phone's connection; logging them explains those drops.
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // Device work runs on thread-pool (MTA) threads, never on this STA UI thread.
        _loop = Task.Run(() => WatchLoop(_stop.Token));
    }

    private static MountOptions OptionsFrom(Settings s) => new(s.Drive, s.AppsDriveOn, s.AppsDrive);

    private async Task WatchLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                Log.Error("watch loop", ex);
                SetStatus("iDryve: error, see log");
            }

            try { await Task.Delay(PollInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Tick()
    {
        ReadTrace.Flush();
        lock (_sessionLock)
        {
            if (_stop.IsCancellationRequested) return;

            if (_session != null)
            {
                if (_session.IsAlive(out string reason))
                {
                    foreach (string activity in _session.TakeActivitySummaries()) Log.Info(activity);
                    _session.CloseIdleApps();
                    _session.SaveListings();
                    _space = _session.SpaceText();
                    SetStatus(_session.Reconnecting ? $"iDryve: reconnecting to the {_session.Kind} ({_session.Drive})" : _session.Status);
                    return;
                }
                EndSession(reason);
            }
            StartSession();
        }
    }

    /// <summary>Caller holds _sessionLock.</summary>
    private void StartSession()
    {
        _session = MountSession.TryStart(_options, out string status, out Guidance? guidance);
        SetStatus(status);
        ShowGuidance(guidance);
        if (_session == null) return;
        _guidance.Reset();
        _live = _session;
        _space = _session.SpaceText();
        ShowDrive(_session, justMounted: true);
    }

    /// <summary>Caller holds _sessionLock.</summary>
    private void EndSession(string reason)
    {
        if (_session == null) return;
        Log.Info($"Unmounting {_session.Drive}: {reason}");
        // Cleared first: if Dispose throws, the next tick starts a new session instead of disposing this one again.
        MountSession ending = _session;
        _session = null;
        _live = null;
        _space = null;
        try { ending.Dispose(); }
        catch (Exception ex) { Log.Error($"Unmounting {ending.Drive} failed", ex); }
        ShowDrive(null, justMounted: false);
    }

    /// <summary>Unmounts and mounts again with the current options, off the UI thread.</summary>
    private void Remount(string reason) => Task.Run(() =>
    {
        try
        {
            lock (_sessionLock)
            {
                if (_stop.IsCancellationRequested) return;
                EndSession(reason);
                _guidance.Reset();
                MountSession.RetryNow();
                StartSession();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Remount", ex);
        }
    });

    private void Reconnect()
    {
        Log.Info("Reconnect chosen from the tray menu");
        Remount("Reconnect chosen from the tray menu");
    }

    /// <summary>A notification for a situation the user can fix (trust, unlock, missing software); see GuidanceGate.</summary>
    private void ShowGuidance(Guidance? guidance)
    {
        if (!_guidance.ShouldShow(guidance, Environment.TickCount64) || guidance == null) return;
        Log.Info($"Told the user: {guidance.Title}. {guidance.Text}");
        _ui.Post(_ => _icon.ShowBalloonTip(15000, guidance.Title, guidance.Text, ToolTipIcon.Info), null);
    }

    /// <summary>Shows the mounted letters in the icon and menu, and says so when one is not the preferred one.</summary>
    private void ShowDrive(MountSession? session, bool justMounted)
    {
        MountOptions options = _options;
        string drive = session?.Drive ?? options.Drive;
        string? apps = session?.AppsDrive;
        string kind = session?.Kind ?? DeviceKind.Unknown;
        _ui.Post(_ =>
        {
            _animation.SetDrive(drive);
            _openItem.Text = $"Open {drive}\\";
            _reconnectItem.Text = $"Reconnect {kind}";
            if (!justMounted) return;

            string notice = "";
            if (drive != options.Drive) notice = $"{options.Drive} is in use, so the {kind} is on {drive}\\. ";
            if (apps != null && options.AppsDrive != null && apps != options.AppsDrive)
                notice += $"{options.AppsDrive} is in use, so the apps drive is on {apps}\\.";
            if (notice.Length > 0) _icon.ShowBalloonTip(5000, "iDryve", notice.Trim(), ToolTipIcon.Info);
        }, null);
    }

    private void Refresh()
    {
        lock (_sessionLock)
        {
            _session?.ClearCache();
        }
        Log.Info("File list cache cleared");
    }

    private void SetStatus(string status)
    {
        if (status != _status)
        {
            _status = status;
            Log.Info("Status: " + status);
        }
        UpdateTooltip();
    }

    private volatile string _tooltip = "";

    /// <summary>Shows the current version, status and phone storage when the pointer rests on the tray icon.</summary>
    private void UpdateTooltip()
    {
        string text = TooltipText(_status, _space);
        if (text == _tooltip) return;
        _tooltip = text;
        _ui.Post(_ => _icon.Text = text, null);
    }

    /// <summary>
    /// The tray icon's hover text: the version, the status, and the device's storage (total and free, from AFC)
    /// while it is mounted. NotifyIcon.Text takes at most 127 characters.
    /// </summary>
    internal static string TooltipText(string status, string? space)
    {
        if (status.StartsWith(StatusPrefix, StringComparison.Ordinal)) status = status[StatusPrefix.Length..];
        string text = $"iDryve {Program.Version()}\n{status}" + (space != null ? $"\nStorage: {space}" : "");
        return text.Length > 127 ? text[..127] : text;
    }

    private void OpenDrive()
    {
        string? drive = _live?.Drive;
        if (drive == null)
        {
            _icon.ShowBalloonTip(3000, "iDryve", _status, ToolTipIcon.Info);
            return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", drive + "\\") { UseShellExecute = true });
    }

    /// <summary>The About part's "Now:" line.</summary>
    private string NowText()
    {
        string status = _status.StartsWith(StatusPrefix, StringComparison.Ordinal) ? _status[StatusPrefix.Length..] : _status;
        return _space is string space ? $"{status}. {_live?.Kind ?? DeviceKind.Unknown} storage: {space}." : status;
    }

    private void ShowSettings()
    {
        if (_settingsForm is { IsDisposed: false })
        {
            _settingsForm.Activate();
            return;
        }
        MountSession? live = _live;
        var state = new SettingsState(_settings.Clone(), Log.Dir, IsStartupEnabled(), ReadTrace.On,
            live?.Drive, live?.AppsDrive, live?.Kind);
        _settingsForm = new SettingsForm(state, ApplySettings, NowText, () => CopyRates.Shared.Lines(_live?.RunningCopies()));
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show();
        _settingsForm.Activate();
    }

    /// <summary>UI thread. Applies what Settings saved; false keeps the window open.</summary>
    private bool ApplySettings(SettingsChange change, IWin32Window owner)
    {
        Settings next = change.Settings;
        MountSession? live = _live;
        bool drivesChanged = next.Drive != _settings.Drive || next.AppsDriveOn != _settings.AppsDriveOn ||
                             next.AppsDrive != _settings.AppsDrive;
        // Already where the new settings want it (say the phone sits on its fallback letter and that is now chosen).
        bool needsMove = live != null && drivesChanged &&
                         (live.Drive != next.Drive || next.AppsDriveOn != (live.AppsDrive != null) ||
                          next.AppsDrive != _settings.AppsDrive);
        bool moveNow = needsMove;
        if (needsMove && live!.MsSinceLastRead < BusyWithinMs)
        {
            DialogResult answer = MessageBox.Show(owner,
                $"A program read the {live.Kind}'s drive in the last 30 seconds. Moving the drive now interrupts it.\n\n" +
                $"Move it now? Choose No to move it the next time the {live.Kind} is plugged in.",
                "iDryve", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
            if (answer == DialogResult.Cancel) return false;
            moveNow = answer == DialogResult.Yes;
        }

        string newLogDir = next.LogDir ?? Log.DefaultDir;
        if (!string.Equals(Path.GetFullPath(newLogDir).TrimEnd('\\'), Log.Dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            // A trace being written cannot be moved, so it is closed and a new one started in the new folder.
            bool restartTrace = change.MoveLogs && ReadTrace.On;
            if (restartTrace) ReadTrace.Stop("moving the log folder");
            Log.ChangeDir(newLogDir, change.MoveLogs);
            if (restartTrace) ReadTrace.Start();
        }

        _settings = next;
        _options = OptionsFrom(next);
        if (next.Save() is string error)
            MessageBox.Show(owner, $"iDryve could not save the settings to {Settings.FilePath}:\n{error}\n\n" +
                                   "They apply until iDryve exits.", "iDryve", MessageBoxButtons.OK, MessageBoxIcon.Warning);

        if (change.StartWithWindows != IsStartupEnabled()) SetStartup(change.StartWithWindows);
        if (change.TraceOn != ReadTrace.On) SetTrace(change.TraceOn);
        _animation.Enabled = next.AnimateIcon;

        Log.Info($"Settings saved: drive letter {next.Drive}, apps drive " +
                 (next.AppsDriveOn ? next.AppsDrive ?? "next free after photos" : "off") +
                 $", animate icon {next.AnimateIcon}, log folder {Log.Dir}");
        if (moveNow) Remount("the drive letters were changed in Settings");
        else if (needsMove) Log.Info($"The drives move to the new letters the next time the {live!.Kind} is plugged in");
        else if (live == null) ShowDrive(null, justMounted: false);
        return true;
    }

    private static void OpenLog()
    {
        // Today's file may not exist yet when DiD has been running since an earlier day.
        if (Log.LatestFile() is string file)
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
        else
            OpenLogFolder();
    }

    private static void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(Log.Dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Log.Dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("Opening the log folder failed", ex);
        }
    }

    /// <summary>No arguments: the drive letters come from Settings, so a letter changed there survives a restart.</summary>
    private static string StartupCommand() => $"\"{Environment.ProcessPath}\"";

    /// <summary>The program a Run value starts: the quoted first part, or everything up to the first space.</summary>
    private static string RunTarget(string value)
    {
        value = value.Trim();
        if (value.StartsWith('"'))
        {
            int end = value.IndexOf('"', 1);
            return end > 0 ? value[1..end] : value[1..];
        }
        int space = value.IndexOf(' ');
        return space > 0 ? value[..space] : value;
    }

    private static string? RunValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) as string;
    }

    private static bool IsStartupEnabled() =>
        // Case-insensitive: Setup writes this value too, and path casing can differ from ProcessPath.
        RunValue() is string value &&
        string.Equals(RunTarget(value), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Earlier versions wrote the Run value with a --drive argument, which overrides the letter chosen in Settings at
    /// every sign-in. Rewritten once to the plain command.
    /// </summary>
    private static void MigrateStartup()
    {
        try
        {
            if (!IsStartupEnabled() || RunValue() == StartupCommand()) return;
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            Log.Info($"Start with Windows: rewriting \"{RunValue()}\" as {StartupCommand()}");
            key.SetValue(RunValueName, StartupCommand());
        }
        catch (Exception ex)
        {
            Log.Error("Updating the Start with Windows entry failed", ex);
        }
    }

    private static void SetStartup(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (on)
            key.SetValue(RunValueName, StartupCommand());
        else
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
        Log.Info("Start with Windows: " + IsStartupEnabled());
    }

    private static void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e) =>
        Log.Info($"Windows power event: {e.Mode}");

    private void SetTrace(bool on)
    {
        if (!on)
        {
            ReadTrace.Stop("turned off in Settings");
            return;
        }
        ReadTrace.Start();
        _icon.ShowBalloonTip(5000, "iDryve", $"Tracing reads to {ReadTrace.FilePath}. Turn it off in Settings.",
            ToolTipIcon.Info);
    }

    private void Shutdown()
    {
        Log.Info("Exit chosen from the tray menu");
        _settingsForm?.Close();
        ReadTrace.Stop("iDryve exiting");
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _stop.Cancel();
        // First, without the session lock: a drive operation waiting on a reconnect (up to 30 s) can be what the
        // loop, a remount or Windows is waiting behind, and Exit would freeze for as long.
        _live?.CancelReconnect();
        _loop.Wait(TimeSpan.FromSeconds(5));
        lock (_sessionLock)
        {
            _live = null;
            try { _session?.Dispose(); }
            catch (Exception ex) { Log.Error("Unmounting at exit failed", ex); }
            _session = null;
        }
        Tls.Release(); // every connection is closed now
        _icon.Visible = false;
        _animation.Dispose();
        _icon.Dispose();
        ExitThread();
    }
}
