using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Claunia.PropertyList;

namespace DiD;

internal sealed class LockdownException : Exception
{
    public LockdownException(string request, string error)
        : base($"lockdown {request} failed: {error}") => Error = error;

    public string Error { get; }
}

/// <summary>The host side of the trust relationship that iTunes creates when the user taps Trust.</summary>
internal sealed record PairRecord(string HostId, string SystemBuid, byte[] HostCertificatePem, byte[] HostPrivateKeyPem)
{
    /// <summary>
    /// Looks in usbmuxd first, then in %ProgramData%\Apple\Lockdown. Windows usbmuxd can report the
    /// UDID without its dash, so both spellings are tried.
    /// </summary>
    public static PairRecord? Load(string serial)
    {
        var candidates = new System.Collections.Generic.List<string> { serial };
        if (serial.Length == 24 && !serial.Contains('-')) candidates.Add(serial[..8] + "-" + serial[8..]);
        if (serial.Contains('-')) candidates.Add(serial.Replace("-", ""));

        foreach (string id in candidates)
        {
            try
            {
                if (Usbmux.ReadPairRecord(id) is NSDictionary dict && FromDictionary(dict) is PairRecord record)
                    return record;
            }
            catch (Exception ex)
            {
                Log.Info($"usbmux ReadPairRecord({id}) failed: {ex.Message}");
            }
        }

        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Apple", "Lockdown");
        foreach (string id in candidates)
        {
            string file = Path.Combine(dir, id + ".plist");
            try
            {
                if (File.Exists(file) && PropertyListParser.Parse(File.ReadAllBytes(file)) is NSDictionary dict
                    && FromDictionary(dict) is PairRecord record)
                    return record;
            }
            catch (Exception ex)
            {
                Log.Info($"Reading pair record {file} failed: {ex.Message}");
            }
        }
        return null;
    }

    private static PairRecord? FromDictionary(NSDictionary dict)
    {
        if (dict.ObjectForKey("HostID") is not NSString hostId
            || dict.ObjectForKey("HostCertificate") is not NSData cert
            || dict.ObjectForKey("HostPrivateKey") is not NSData key)
            return null;
        string? buid = (dict.ObjectForKey("SystemBUID") as NSString)?.Content ?? Usbmux.ReadBuid();
        return buid == null ? null : new PairRecord(hostId.Content, buid, cert.Bytes, key.Bytes);
    }
}

internal static class Tls
{
    private static readonly object Gate = new();
    private static X509Certificate2? _certificate;
    private static string? _certificateFor;

    /// <summary>Wraps a device connection in TLS, authenticating with the pair record's host certificate.</summary>
    public static Stream Wrap(Stream inner, PairRecord pair)
    {
        X509Certificate2 cert = ClientCertificate(pair);

        // The device certificate is self-issued at pairing; pymobiledevice3 does not verify it either.
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false, (_, _, _, _) => true);
        try
        {
            ssl.AuthenticateAsClient(new SslClientAuthenticationOptions
            {
                TargetHost = "",
                ClientCertificates = new X509CertificateCollection { cert },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => cert,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            });
        }
        catch
        {
            ssl.Dispose(); // closes the connection under it too; the caller closing that again is harmless
            throw;
        }
        return ssl;
    }

    /// <summary>
    /// The pair record's certificate with a key SChannel can use, made once and kept for every connection.
    /// SChannel cannot use an in-memory key for client authentication, so the key goes through PKCS#12, which stores
    /// it in a file under the user's profile until the certificate is disposed. One per connection would leave a key
    /// file for each until the garbage collector finalised it, or for good if DiD was killed first.
    /// Not disposed with the connection that uses it: one certificate serves all of them, and Windows may keep
    /// using its key for later handshakes. <see cref="Release"/> disposes it when DiD exits.
    /// </summary>
    private static X509Certificate2 ClientCertificate(PairRecord pair)
    {
        string key = Convert.ToHexString(SHA256.HashData(pair.HostCertificatePem)) +
                     Convert.ToHexString(SHA256.HashData(pair.HostPrivateKeyPem));
        lock (Gate)
        {
            if (_certificate != null && _certificateFor == key) return _certificate;
            using var ephemeral = X509Certificate2.CreateFromPem(
                Encoding.ASCII.GetString(pair.HostCertificatePem),
                Encoding.ASCII.GetString(pair.HostPrivateKeyPem));
            // A certificate for another pair record (the device was trusted again) is left to its finalizer:
            // a connection made with it may still be open.
            _certificate = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), null);
            _certificateFor = key;
            return _certificate;
        }
    }

    /// <summary>Disposes the kept certificate, which deletes its key file. Call once every connection is closed.</summary>
    public static void Release()
    {
        lock (Gate)
        {
            _certificate?.Dispose();
            _certificate = null;
            _certificateFor = null;
        }
    }
}

/// <summary>
/// Minimal lockdownd client: start a session and start a service.
/// Framing: 4-byte big-endian length, then an XML plist. Reference: pymobiledevice3 lockdown.py.
/// </summary>
internal sealed class Lockdown : IDisposable
{
    private const int LockdownPort = 62078;
    private Stream _stream;

    public Lockdown(int deviceId) => _stream = Usbmux.Connect(deviceId, LockdownPort);

    public void StartSession(PairRecord pair)
    {
        string type = (Request("QueryType").ObjectForKey("Type") as NSString)?.Content ?? "";
        if (type != "com.apple.mobile.lockdown") throw new IOException($"Unexpected lockdown type '{type}'");

        var options = new NSDictionary();
        options.Add("HostID", new NSString(pair.HostId));
        options.Add("SystemBUID", new NSString(pair.SystemBuid));
        var reply = Request("StartSession", options);
        if (reply.ObjectForKey("EnableSessionSSL") is NSNumber ssl && ssl.ToBool())
            _stream = Tls.Wrap(_stream, pair);
    }

    public string? GetValue(string key)
    {
        var options = new NSDictionary();
        options.Add("Key", new NSString(key));
        return (Request("GetValue", options).ObjectForKey("Value") as NSString)?.Content;
    }

    public (int Port, bool Ssl) StartService(string service)
    {
        var options = new NSDictionary();
        options.Add("Service", new NSString(service));
        var reply = Request("StartService", options);
        if (reply.ObjectForKey("Port") is not NSNumber port)
            throw new IOException($"lockdown StartService {service} returned no port");
        bool ssl = reply.ObjectForKey("EnableServiceSSL") is NSNumber flag && flag.ToBool();
        return (port.ToInt(), ssl);
    }

    private NSDictionary Request(string request, NSDictionary? options = null)
    {
        var message = new NSDictionary();
        message.Add("Label", new NSString("DiD"));
        message.Add("Request", new NSString(request));
        if (options != null)
            foreach (var pair in options) message.Add(pair.Key, pair.Value);

        byte[] body = Encoding.UTF8.GetBytes(message.ToXmlPropertyList());
        byte[] packet = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(packet, (uint)body.Length);
        body.CopyTo(packet, 4);
        _stream.Write(packet);
        _stream.Flush();

        byte[] lengthBytes = new byte[4];
        _stream.ReadExactly(lengthBytes);
        uint length = BinaryPrimitives.ReadUInt32BigEndian(lengthBytes);
        if (length > 16 * 1024 * 1024) throw new IOException($"lockdown reply has invalid length {length}");
        byte[] replyBody = new byte[length];
        _stream.ReadExactly(replyBody);

        var reply = PropertyListParser.Parse(replyBody) as NSDictionary
            ?? throw new IOException("lockdown reply is not a dictionary");
        if (reply.ObjectForKey("Error") is NSString error) throw new LockdownException(request, error.Content);
        return reply;
    }

    public void Dispose() => _stream.Dispose();
}
