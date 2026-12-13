using System;
using System.Collections.Generic;

namespace DiD;

/// <summary>
/// Which kind of Apple device is connected, so DiD never calls an iPad an iPhone.
/// Taken from lockdown's DeviceClass ("iPhone", "iPad", "iPod"), else from the ProductType's prefix ("iPad13,4").
/// </summary>
internal static class DeviceKind
{
    /// <summary>What DiD calls the device while it does not know which kind it is.</summary>
    public const string Unknown = "iPhone or iPad";

    public static string From(string? deviceClass, string? productType = null)
    {
        foreach (string? source in new[] { deviceClass, productType })
        {
            if (string.IsNullOrEmpty(source)) continue;
            if (source.StartsWith("iPhone", StringComparison.Ordinal)) return "iPhone";
            if (source.StartsWith("iPad", StringComparison.Ordinal)) return "iPad";
            if (source.StartsWith("iPod", StringComparison.Ordinal)) return "iPod touch";
        }
        return Unknown;
    }

    /// <summary>The system's name for the log: iPadOS on an iPad, iOS on the others.</summary>
    public static string OsName(string kind) => kind == "iPad" ? "iPadOS" : "iOS";

    // Read without a lockdown session, so it also works for a device that has not trusted this PC yet.
    // Cached per serial: TryStart runs every 3 s while such a device waits. Only TrayApp's session lock calls it.
    private static readonly Dictionary<string, string> BySerial = new(StringComparer.Ordinal);

    /// <summary>
    /// The kind of the USB device with this serial, asked from lockdown before any session (DeviceClass and
    /// ProductType are readable then). <see cref="Unknown"/> if the device does not say; never throws.
    /// </summary>
    public static string Probe(MuxDevice device)
    {
        if (BySerial.TryGetValue(device.Serial, out string? known)) return known;
        string kind = Unknown;
        try
        {
            using var lockdown = new Lockdown(device.DeviceId);
            string? deviceClass = null, productType = null;
            try { deviceClass = lockdown.GetValue("DeviceClass"); } catch (LockdownException) { }
            try { productType = lockdown.GetValue("ProductType"); } catch (LockdownException) { }
            kind = From(deviceClass, productType);
            Log.Info($"USB device {device.DeviceId} says it is {(kind == Unknown ? "an unknown kind" : "an " + kind)} " +
                     $"(DeviceClass {deviceClass ?? "not given"}, ProductType {productType ?? "not given"})");
        }
        catch (Exception ex)
        {
            Log.Info($"Could not ask USB device {device.DeviceId} what kind of device it is: {ex.Message}");
        }
        // Asked once per serial, even when the answer is unknown; a lockdown session's answer replaces it (Remember).
        BySerial[device.Serial] = kind;
        return kind;
    }

    /// <summary>Records what a lockdown session said, which replaces an earlier unknown probe.</summary>
    public static void Remember(string serial, string kind)
    {
        if (kind != Unknown) BySerial[serial] = kind;
    }
}
