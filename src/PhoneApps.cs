using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Claunia.PropertyList;

namespace DiD;

/// <summary>An app whose Documents folder is shared with computers (Info.plist UIFileSharingEnabled).</summary>
internal sealed record AppInfo(string BundleId, string Name);

/// <summary>
/// The plist framing lockdown services use: a 4-byte big-endian length, then a plist (DiD sends XML, the phone may
/// answer in binary). Reference: pymobiledevice3 service_connection.py.
/// </summary>
internal static class PlistChannel
{
    public static void Send(Stream stream, NSDictionary message)
    {
        byte[] body = Encoding.UTF8.GetBytes(message.ToXmlPropertyList());
        byte[] packet = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(packet, (uint)body.Length);
        body.CopyTo(packet, 4);
        stream.Write(packet);
        stream.Flush();
    }

    public static NSDictionary Receive(Stream stream)
    {
        byte[] lengthBytes = new byte[4];
        stream.ReadExactly(lengthBytes);
        uint length = BinaryPrimitives.ReadUInt32BigEndian(lengthBytes);
        if (length > 64 * 1024 * 1024) throw new IOException($"plist reply has invalid length {length}");
        byte[] body = new byte[length];
        stream.ReadExactly(body);
        return PropertyListParser.Parse(body) as NSDictionary ?? throw new IOException("plist reply is not a dictionary");
    }
}

/// <summary>
/// The two services behind the apps drive. Reference: pymobiledevice3 services/installation_proxy.py and
/// services/house_arrest.py.
/// </summary>
internal static class PhoneApps
{
    public const string InstallationProxyService = "com.apple.mobile.installation_proxy";
    public const string HouseArrestService = "com.apple.mobile.house_arrest";

    /// <summary>
    /// Lists the user-installed apps that share their Documents folder, from a fresh installation_proxy connection.
    /// The phone answers Browse in batches ("BrowsingApplications") and ends with Status "Complete".
    /// </summary>
    public static List<AppInfo> BrowseFileSharingApps(Stream stream)
    {
        var attributes = new NSArray(
            new NSString("CFBundleIdentifier"), new NSString("CFBundleDisplayName"), new NSString("CFBundleName"),
            new NSString("UIFileSharingEnabled"));
        var options = new NSDictionary();
        options.Add("ApplicationType", new NSString("User"));
        options.Add("ReturnAttributes", attributes);
        var command = new NSDictionary();
        command.Add("Command", new NSString("Browse"));
        command.Add("ClientOptions", options);
        PlistChannel.Send(stream, command);

        var apps = new List<AppInfo>();
        while (true)
        {
            NSDictionary reply = PlistChannel.Receive(stream);
            if (reply.ObjectForKey("Error") is NSString error)
                throw new IOException($"installation_proxy Browse failed: {error.Content}");
            if (reply.ObjectForKey("CurrentList") is NSArray list)
            {
                foreach (NSObject item in list)
                {
                    if (item is not NSDictionary app || !SharesFiles(app.ObjectForKey("UIFileSharingEnabled"))) continue;
                    if (app.ObjectForKey("CFBundleIdentifier") is not NSString id) continue;
                    string name = Text(app, "CFBundleDisplayName") ?? Text(app, "CFBundleName") ?? id.Content;
                    apps.Add(new AppInfo(id.Content, name));
                }
            }
            if ((reply.ObjectForKey("Status") as NSString)?.Content == "Complete") return apps;
        }
    }

    /// <summary>
    /// Turns a fresh house_arrest connection into an AFC connection whose root holds the app's /Documents folder.
    /// Apple allows this (VendDocuments) only for apps that share files; the whole container (VendContainer) is refused
    /// for App Store apps since iOS 8.3.
    /// </summary>
    public static void VendDocuments(Stream stream, string bundleId)
    {
        var command = new NSDictionary();
        command.Add("Command", new NSString("VendDocuments"));
        command.Add("Identifier", new NSString(bundleId));
        PlistChannel.Send(stream, command);
        NSDictionary reply = PlistChannel.Receive(stream);
        if (reply.ObjectForKey("Error") is NSString error)
            throw new IOException($"house_arrest VendDocuments {bundleId} failed: {error.Content}");
    }

    private static bool SharesFiles(NSObject? value) => value switch
    {
        NSNumber number => number.ToBool(),
        NSString text => text.Content is "YES" or "true" or "1",
        _ => false,
    };

    private static string? Text(NSDictionary dict, string key) =>
        dict.ObjectForKey(key) is NSString { Content.Length: > 0 } value ? value.Content : null;
}
