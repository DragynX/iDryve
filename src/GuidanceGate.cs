using System;

namespace DiD;

/// <summary>
/// Decides when a guidance notification (trust this PC, unlock, missing software) is shown. Each situation is announced
/// once, and again only after <see cref="Repeat"/> or after the iPhone mounted in between. The tray tooltip shows the
/// situation all along.
/// Not "once until the phone goes away", because a USB device can come and go again and again, and every return would
/// announce "Trust this PC" again. Hours and not minutes, because an untrusted device can stay on USB overnight, and a
/// short repeat would pile up a notification for every interval.
/// </summary>
internal sealed class GuidanceGate
{
    public static readonly TimeSpan Repeat = TimeSpan.FromHours(4);

    private Guidance? _last;
    private long _lastAtMs;

    /// <summary>True when <paramref name="guidance"/> should be shown now. Null (nothing to tell) changes nothing.</summary>
    public bool ShouldShow(Guidance? guidance, long nowMs)
    {
        if (guidance == null) return false;
        if (guidance == _last && nowMs - _lastAtMs < (long)Repeat.TotalMilliseconds) return false;
        _last = guidance;
        _lastAtMs = nowMs;
        return true;
    }

    /// <summary>After a mount or a Reconnect from the menu: the next problem is announced straight away.</summary>
    public void Reset() => _last = null;
}
