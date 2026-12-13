using System;
using System.Drawing;
using System.Windows.Forms;

namespace DiD;

/// <summary>
/// Owns the tray icon's picture: the drive letter, and the rainbow busy frames while programs read the drives.
/// The chevrons move down faster as more data flows: at 16 px, 1.5 px per frame (25 px a second) for 2 MB/s or less,
/// up to 3 px per frame (50 px a second) at 64 MB/s and above, so a copy that slows down can be seen. UI thread only.
/// </summary>
internal sealed class IconAnimation : IDisposable
{
    private const int IdleInterval = 400;     // ms between checks while nothing is read
    private const int FrameInterval = 60;     // ms per frame while animating, about 17 frames a second
    private const long StopAfterMs = 1500;    // no reads for this long ends the animation

    private readonly NotifyIcon _icon;
    private readonly Func<long?> _programBytes;
    private readonly Timer _timer = new();
    private readonly Icon?[] _frames = new Icon?[DriveIcon.BusyFrames];
    private readonly int _size = SystemInformation.SmallIconSize.Width;
    private Icon _static;
    private string _drive;
    private bool _enabled;
    private bool _animating;
    private bool _failed;
    private long _lastBytes;
    private long _lastTick = Environment.TickCount64;
    private long _lastFlowTick = long.MinValue / 2;
    private double _bytesPerSecond;
    private double _phase;

    /// <param name="programBytes">Bytes handed to programs by the mounted session so far, or null when nothing is mounted.
    /// Called every tick on the UI thread, so it must not wait on locks.</param>
    public IconAnimation(NotifyIcon icon, string drive, bool enabled, Func<long?> programBytes)
    {
        _icon = icon;
        _drive = drive;
        _enabled = enabled;
        _programBytes = programBytes;
        _static = MakeStatic(drive);
        _icon.Icon = _static;
        _timer.Interval = IdleInterval;
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value) Stop();
        }
    }

    /// <summary>Shows a new drive letter, e.g. after the phone landed on a fallback letter.</summary>
    public void SetDrive(string drive)
    {
        if (drive == _drive) return;
        _drive = drive;
        Icon old = _static;
        _static = MakeStatic(drive);
        // Shown before the old pictures are disposed: the tray re-sends the current icon with every tooltip change.
        // A running animation picks up the new letter on its next frame.
        _icon.Icon = _static;
        old.Dispose();
        DropFrames();
    }

    private void Tick()
    {
        long now = Environment.TickCount64;
        long? total = _programBytes();
        if (total is long bytes)
        {
            // A new session starts again from 0.
            long delta = Math.Max(0, bytes - _lastBytes);
            _lastBytes = bytes;
            double seconds = Math.Max(0.001, (now - _lastTick) / 1000.0);
            _bytesPerSecond = 0.7 * _bytesPerSecond + 0.3 * (delta / seconds);
            if (delta > 0) _lastFlowTick = now;
        }
        else
        {
            _lastBytes = 0;
            _bytesPerSecond = 0;
        }
        _lastTick = now;

        bool flowing = _enabled && !_failed && total != null && now - _lastFlowTick < StopAfterMs;
        if (!flowing)
        {
            Stop();
            return;
        }

        if (!_animating)
        {
            _animating = true;
            _timer.Interval = FrameInterval;
        }
        _phase = (_phase + FramesPerTick(_bytesPerSecond)) % DriveIcon.BusyFrames;
        if (Frame((int)_phase) is Icon frame) _icon.Icon = frame;
    }

    /// <summary>
    /// 3 frames per tick at 2 MB/s or less, rising on a log scale to 6 at 64 MB/s or more. One frame moves the chevrons
    /// 1/32 of the icon's height (0.5 px at 16 px), so 1.5 to 3 px per tick.
    /// </summary>
    private static double FramesPerTick(double bytesPerSecond)
    {
        double mbps = bytesPerSecond / 1048576.0;
        double t = Math.Clamp(Math.Log2(Math.Max(mbps, 1) / 2) / 5, 0, 1);
        return 3.0 + 3.0 * t;
    }

    private Icon? Frame(int index)
    {
        if (_frames[index] is Icon cached) return cached;
        try
        {
            return _frames[index] = DriveIcon.CreateBusy(_drive, _size, index);
        }
        catch (Exception ex)
        {
            // Never retried: a drawing failure would otherwise repeat about 17 times a second.
            Log.Error("Drawing the busy tray icon failed; the icon will not animate until iDryve restarts", ex);
            _failed = true;
            Stop();
            return null;
        }
    }

    private void Stop()
    {
        if (!_animating) return;
        _animating = false;
        _timer.Interval = IdleInterval;
        _icon.Icon = _static;
    }

    private static Icon MakeStatic(string drive)
    {
        try
        {
            return DriveIcon.Create(drive, SystemInformation.SmallIconSize.Width);
        }
        catch (Exception ex)
        {
            Log.Error("Drawing the tray icon failed", ex);
            return (Icon)SystemIcons.Application.Clone();
        }
    }

    private void DropFrames()
    {
        for (int i = 0; i < _frames.Length; i++)
        {
            _frames[i]?.Dispose();
            _frames[i] = null;
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        DropFrames();
        _static.Dispose();
    }
}
