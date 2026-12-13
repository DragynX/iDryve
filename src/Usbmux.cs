using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using Claunia.PropertyList;

namespace DiD;

internal sealed record MuxDevice(int DeviceId, string Serial, string ConnectionType);

/// <summary>
/// Client for the usbmuxd plist protocol. On Windows, Apple Mobile Device Service
/// (installed with iTunes) serves it on 127.0.0.1:27015.
/// Protocol reference: pymobiledevice3 usbmux.py.
/// </summary>
internal static class Usbmux
{
    private const string Host = "127.0.0.1";
    private const int Port = 27015;
    private const uint VersionPlist = 1;
    private const uint MessagePlist = 8;
    private const int HeaderSize = 16;
    private const int ControlTimeoutMs = 10_000;
    private const int TunnelTimeoutMs = 30_000;

    public static List<MuxDevice> ListDevices()
    {
        using var stream = OpenMux(ControlTimeoutMs);
        var reply = Send(stream, Message("ListDevices"));
        var result = new List<MuxDevice>();
        if (reply.ObjectForKey("DeviceList") is not NSArray devices) return result;

        foreach (NSObject item in devices)
        {
            if (item is not NSDictionary device || device.ObjectForKey("Properties") is not NSDictionary props)
                continue;
            if (props.ObjectForKey("DeviceID") is not NSNumber id || props.ObjectForKey("SerialNumber") is not NSString serial)
                continue;
            string connection = (props.ObjectForKey("ConnectionType") as NSString)?.Content ?? "";
            result.Add(new MuxDevice(id.ToInt(), serial.Content, connection));
        }
        return result;
    }

    /// <summary>Returns the pairing record usbmuxd holds for the device, or null.</summary>
    public static NSDictionary? ReadPairRecord(string serial)
    {
        using var stream = OpenMux(ControlTimeoutMs);
        var request = Message("ReadPairRecord");
        request.Add("PairRecordID", new NSString(serial));
        var reply = Send(stream, request);
        return reply.ObjectForKey("PairRecordData") is NSData data
            ? PropertyListParser.Parse(data.Bytes) as NSDictionary
            : null;
    }

    public static string? ReadBuid()
    {
        using var stream = OpenMux(ControlTimeoutMs);
        var reply = Send(stream, Message("ReadBUID"));
        return (reply.ObjectForKey("BUID") as NSString)?.Content;
    }

    /// <summary>Opens a raw tunnel to a TCP port on the device.</summary>
    public static Stream Connect(int deviceId, int port)
    {
        var stream = OpenMux(TunnelTimeoutMs);
        try
        {
            var request = Message("Connect");
            request.Add("DeviceID", new NSNumber(deviceId));
            // usbmuxd expects the port in network byte order (pymobiledevice3: socket.htons(port)).
            request.Add("PortNumber", new NSNumber((int)BinaryPrimitives.ReverseEndianness((ushort)port)));
            var reply = Send(stream, request);
            long result = reply.ObjectForKey("Number") is NSNumber n ? n.ToLong() : -1;
            if (result != 0) throw new IOException($"usbmux Connect to device port {port} failed with result {result}");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static NSDictionary Message(string type)
    {
        var dict = new NSDictionary();
        dict.Add("MessageType", new NSString(type));
        dict.Add("ClientVersionString", new NSString("DiD"));
        dict.Add("ProgName", new NSString("DiD"));
        dict.Add("kLibUSBMuxVersion", new NSNumber(3));
        return dict;
    }

    private static Stream OpenMux(int timeoutMs)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveTimeout = timeoutMs,
            SendTimeout = timeoutMs,
        };
        try
        {
            socket.Connect(Host, Port);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        return new NetworkStream(socket, ownsSocket: true);
    }

    private static NSDictionary Send(Stream stream, NSDictionary message)
    {
        byte[] body = Encoding.UTF8.GetBytes(message.ToXmlPropertyList());
        byte[] packet = new byte[HeaderSize + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0), (uint)packet.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), VersionPlist);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), MessagePlist);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), 1); // tag
        body.CopyTo(packet, HeaderSize);
        stream.Write(packet);
        stream.Flush();

        byte[] header = new byte[HeaderSize];
        stream.ReadExactly(header);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length < HeaderSize || length > 16 * 1024 * 1024)
            throw new IOException($"usbmux reply has invalid length {length}");
        byte[] replyBody = new byte[length - HeaderSize];
        stream.ReadExactly(replyBody);
        return PropertyListParser.Parse(replyBody) as NSDictionary
            ?? throw new IOException("usbmux reply is not a dictionary");
    }
}
