using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DiD;

internal sealed class AfcException : IOException
{
    public AfcException(ulong code, ulong operation)
        : base($"AFC operation 0x{operation:X2} failed with error {code}{Describe(code)}") => Code = code;

    public ulong Code { get; }

    /// <summary>Names from libimobiledevice's afc_error_t, for the log.</summary>
    private static string Describe(ulong code) => code switch
    {
        1 => " (unknown error)",
        3 => " (no resources)",
        4 => " (read error)",
        7 => " (invalid argument)",
        8 => " (not found)",
        9 => " (is a folder)",
        10 => " (permission denied)",
        11 => " (service not connected)",
        12 => " (timed out)",
        17 => " (busy)",
        20 => " (I/O error)",
        _ => "",
    };
}

/// <summary>
/// Read-only client for Apple File Conduit (service com.apple.afc). Not thread-safe:
/// callers serialize access. Reference: pymobiledevice3 services/afc.py.
/// </summary>
internal sealed class AfcClient : IDisposable
{
    public const string ServiceName = "com.apple.afc";
    public const int MaxReadSize = 4 * 1024 * 1024;
    /// <summary>Largest reply accepted to anything but a file read. Beyond it the stream is taken to be out of step.</summary>
    private const ulong MaxListingReply = 256UL * 1024 * 1024;
    public const ulong ErrorObjectNotFound = 8;
    public const ulong ErrorNoResources = 3;

    private const int HeaderSize = 40;
    private static readonly byte[] Magic = "CFA6LPAA"u8.ToArray();

    private const ulong OpStatus = 0x01;
    private const ulong OpReadDir = 0x03;
    private const ulong OpGetFileInfo = 0x0A;
    private const ulong OpGetDevInfo = 0x0B;
    private const ulong OpFileOpen = 0x0D;
    private const ulong OpRead = 0x0F;
    private const ulong OpFileSeek = 0x11;
    private const ulong OpFileClose = 0x14;

    private const ulong ModeReadOnly = 1;
    private const ulong SeekSet = 0;

    private readonly Stream _stream;
    private readonly byte[] _replyHeader = new byte[HeaderSize];
    private ulong _packetNumber;

    public AfcClient(Stream stream) => _stream = stream;

    public List<string> ReadDirectory(string path)
    {
        var names = new List<string>();
        foreach (string name in SplitNul(Call(OpReadDir, CString(path)).Data))
            if (name.Length > 0 && name != "." && name != "..") names.Add(name);
        return names;
    }

    public Dictionary<string, string> GetFileInfo(string path) => KeyValues(Call(OpGetFileInfo, CString(path)).Data);

    public Dictionary<string, string> GetDeviceInfo() => KeyValues(Call(OpGetDevInfo, ReadOnlySpan<byte>.Empty).Data);

    public ulong OpenRead(string path) => OpenedHandle(Call(OpFileOpen, OpenPayload(path)).Data);

    /// <summary>
    /// Experimental: closes one file and opens another in one write, then reads both answers, so the pair costs one
    /// USB round trip. It assumes the device answers in the order sent. Not known to work on a real device;
    /// PhoneFiles uses it only when PipelineCloseOpen is switched on.
    /// </summary>
    /// <param name="closeError">The device's refusal of the close, if any. The open was still attempted.</param>
    public ulong CloseAndOpenRead(ulong close, string path, out AfcException? closeError)
    {
        Span<byte> handle = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(handle, close);
        byte[] first = Packet(OpFileClose, handle);
        byte[] second = Packet(OpFileOpen, OpenPayload(path));
        byte[] both = new byte[first.Length + second.Length];
        first.CopyTo(both, 0);
        second.CopyTo(both, first.Length);
        _stream.Write(both);
        _stream.Flush();

        closeError = null;
        try { ReadReply(OpFileClose); }
        catch (AfcException ex) { closeError = ex; } // the answer to the open still follows and must be read
        return OpenedHandle(ReadReply(OpFileOpen).Data);
    }

    private static byte[] OpenPayload(string path)
    {
        byte[] name = CString(path);
        byte[] payload = new byte[8 + name.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, ModeReadOnly);
        name.CopyTo(payload, 8);
        return payload;
    }

    private static ulong OpenedHandle(byte[] reply)
    {
        if (reply.Length < 8) throw new IOException("AFC file open returned no handle");
        return BinaryPrimitives.ReadUInt64LittleEndian(reply);
    }

    /// <summary>Reads up to <paramref name="count"/> bytes. Returns an empty array at end of file.</summary>
    public byte[] Read(ulong handle, int count)
    {
        Span<byte> payload = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, handle);
        BinaryPrimitives.WriteUInt64LittleEndian(payload[8..], (ulong)Math.Min(count, MaxReadSize));
        var (op, data) = Call(OpRead, payload);
        return op == OpStatus ? Array.Empty<byte>() : data;
    }

    public void Seek(ulong handle, long offset)
    {
        Span<byte> payload = stackalloc byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, handle);
        BinaryPrimitives.WriteUInt64LittleEndian(payload[8..], SeekSet);
        BinaryPrimitives.WriteInt64LittleEndian(payload[16..], offset);
        Call(OpFileSeek, payload);
    }

    public void Close(ulong handle)
    {
        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, handle);
        Call(OpFileClose, payload);
    }

    public void Dispose() => _stream.Dispose();

    private (ulong Op, byte[] Data) Call(ulong operation, ReadOnlySpan<byte> payload)
    {
        _stream.Write(Packet(operation, payload));
        _stream.Flush();
        return ReadReply(operation);
    }

    private byte[] Packet(ulong operation, ReadOnlySpan<byte> payload)
    {
        // Request: this_length == entire_length == header + payload.
        byte[] packet = new byte[HeaderSize + payload.Length];
        Magic.CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(8), (ulong)packet.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(16), (ulong)packet.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(24), _packetNumber++);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(32), operation);
        payload.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    /// <param name="operation">The request this answers.</param>
    private (ulong Op, byte[] Data) ReadReply(ulong operation)
    {
        // Reply: everything after the header (entire_length - 40) is the payload.
        _stream.ReadExactly(_replyHeader);
        if (!_replyHeader.AsSpan(0, 8).SequenceEqual(Magic)) throw new IOException("AFC reply has bad magic");
        ulong entire = BinaryPrimitives.ReadUInt64LittleEndian(_replyHeader.AsSpan(8));
        ulong replyOp = BinaryPrimitives.ReadUInt64LittleEndian(_replyHeader.AsSpan(32));
        // A file read never answers with more than was asked for. A folder's names come in one reply of any size
        // (about 14 bytes per photo), so a large folder's reply can be well over the 4 MB read limit.
        ulong limit = operation == OpRead ? MaxReadSize + 4096UL : MaxListingReply;
        if (entire < HeaderSize || entire - HeaderSize > limit)
            throw new IOException($"AFC reply has invalid length {entire}");
        byte[] data = new byte[entire - HeaderSize];
        _stream.ReadExactly(data);

        if (replyOp == OpStatus)
        {
            ulong code = data.Length >= 8 ? BinaryPrimitives.ReadUInt64LittleEndian(data) : 0;
            if (code != 0) throw new AfcException(code, operation);
        }
        return (replyOp, data);
    }

    private static byte[] CString(string value)
    {
        byte[] bytes = new byte[Encoding.UTF8.GetByteCount(value) + 1];
        Encoding.UTF8.GetBytes(value, 0, value.Length, bytes, 0);
        return bytes;
    }

    /// <summary>Every NUL-terminated segment, empty ones included (pymobiledevice3: split("\x00")[:-1]).</summary>
    private static IEnumerable<string> SplitNul(byte[] data)
    {
        int start = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != 0) continue;
            yield return Encoding.UTF8.GetString(data, start, i - start);
            start = i + 1;
        }
    }

    private static Dictionary<string, string> KeyValues(byte[] data)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string? key = null;
        foreach (string part in SplitNul(data))
        {
            if (key == null) { key = part; continue; }
            result[key] = part;
            key = null;
        }
        return result;
    }
}
