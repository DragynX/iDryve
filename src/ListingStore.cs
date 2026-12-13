using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DiD;

internal sealed record SavedEntry(string Name, bool IsDirectory, ulong Size, ulong WriteTime, ulong CreationTime);

/// <param name="Stamp">The folder's st_mtime when it was listed, as the device sent it.</param>
/// <param name="SavedUtc">When the list was read from the device (PC clock).</param>
internal sealed record SavedListing(string Stamp, DateTime SavedUtc, List<SavedEntry> Entries);

/// <summary>
/// One device's camera-roll folder lists, kept on disk between mounts. Listing a folder costs one request to the
/// device per file every time it is plugged in, which is slow for a large camera roll. With the saved list, a folder whose time has not changed costs one request, and a changed one costs one per new
/// photo (PhoneFiles.ReadListing). Photos only: an app's files can change without its folder's time changing.
/// The file holds names, sizes and dates, nothing from inside a photo. It is rewritten at most every few seconds,
/// and deleted once the device has not been mounted for 30 days. Thread-safe.
/// </summary>
internal sealed class ListingStore
{
    private const uint Magic = 0x4C446944; // "DiDL"
    private const int Version = 1;
    private const int MaxFolders = 100_000;
    private const int MaxEntries = 5_000_000;
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    private readonly string _file;
    private readonly object _gate = new();
    private Dictionary<string, SavedListing>? _folders; // null until first use
    private bool _dirty;

    public ListingStore(string file) => _file = file;

    /// <summary>The file for one device. Named by a hash, so the folder does not show the device's serial number.</summary>
    public static string FileFor(string dir, string serial) =>
        Path.Combine(dir, $"listings-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serial)))[..12].ToLowerInvariant()}.bin");

    /// <summary>Deletes the saved lists of devices not mounted for 30 days. Never throws.</summary>
    public static void DeleteOld(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (string file in Directory.EnumerateFiles(dir, "listings-*.bin"))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > MaxAge) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Info($"Could not remove old folder lists from {dir}: {ex.Message}");
        }
    }

    public SavedListing? Get(string path)
    {
        lock (_gate)
        {
            Load();
            return _folders!.GetValueOrDefault(path);
        }
    }

    public void Put(string path, string stamp, IReadOnlyList<Entry> entries)
    {
        var saved = new List<SavedEntry>(entries.Count);
        var subfolders = new HashSet<string>(StringComparer.Ordinal);
        foreach (Entry entry in entries)
        {
            saved.Add(new SavedEntry(entry.Name, entry.IsDirectory, entry.Size, entry.WriteTime, entry.CreationTime));
            if (entry.IsDirectory) subfolders.Add(entry.AfcPath);
        }
        lock (_gate)
        {
            Load();
            _folders![path] = new SavedListing(stamp, DateTime.UtcNow, saved);
            // A subfolder no longer on the device takes its saved lists, and those below it, with it.
            string prefix = path.TrimEnd('/') + "/";
            foreach (string other in new List<string>(_folders.Keys))
            {
                if (!other.StartsWith(prefix, StringComparison.Ordinal)) continue;
                int next = other.IndexOf('/', prefix.Length);
                if (!subfolders.Contains(next < 0 ? other : other[..next])) _folders.Remove(other);
            }
            _dirty = true;
        }
    }

    /// <summary>Forgets every saved list ("Refresh file list"): the next listing asks the device about every file.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _folders = new Dictionary<string, SavedListing>(StringComparer.Ordinal);
            _dirty = true;
        }
    }

    /// <summary>Writes the lists if they changed since the last save. Never throws: the lists are only a shortcut.</summary>
    public void Save()
    {
        lock (_gate)
        {
            if (!_dirty || _folders == null) return;
            _dirty = false; // also after a failure: tried again at the next change, not every 3 s
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                string temp = _file + ".tmp";
                using (var writer = new BinaryWriter(
                           new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16), Encoding.UTF8))
                {
                    writer.Write(Magic);
                    writer.Write(Version);
                    writer.Write(_folders.Count);
                    foreach (var (path, listing) in _folders)
                    {
                        writer.Write(path);
                        writer.Write(listing.Stamp);
                        writer.Write(listing.SavedUtc.Ticks);
                        writer.Write(listing.Entries.Count);
                        foreach (SavedEntry entry in listing.Entries)
                        {
                            writer.Write(entry.Name);
                            writer.Write(entry.IsDirectory);
                            writer.Write(entry.Size);
                            writer.Write(entry.WriteTime);
                            writer.Write(entry.CreationTime);
                        }
                    }
                }
                File.Move(temp, _file, overwrite: true); // whole or not at all: a half-written file is never read
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Info($"Could not save the folder lists to {_file}: {ex.Message}");
            }
        }
    }

    /// <summary>Caller holds _gate. A missing, old, damaged or foreign file is the same as no saved lists.</summary>
    private void Load()
    {
        if (_folders != null) return;
        var folders = new Dictionary<string, SavedListing>(StringComparer.Ordinal);
        _folders = folders;
        try
        {
            if (!File.Exists(_file)) return;
            TimeSpan age = DateTime.UtcNow - File.GetLastWriteTimeUtc(_file);
            if (age > MaxAge) return;
            // Rewritten once a day even when nothing changed, so a device in regular use never reaches the 30 days.
            if (age > TimeSpan.FromDays(1)) _dirty = true;

            using var reader = new BinaryReader(
                new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), Encoding.UTF8);
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != Version) return;
            int folderCount = reader.ReadInt32();
            if (folderCount is < 0 or > MaxFolders) throw new InvalidDataException($"{folderCount} folders");
            for (int f = 0; f < folderCount; f++)
            {
                string path = reader.ReadString();
                string stamp = reader.ReadString();
                var savedUtc = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
                int count = reader.ReadInt32();
                if (count is < 0 or > MaxEntries) throw new InvalidDataException($"{count} entries in {path}");
                var entries = new List<SavedEntry>(Math.Min(count, 65_536));
                for (int i = 0; i < count; i++)
                    entries.Add(new SavedEntry(reader.ReadString(), reader.ReadBoolean(), reader.ReadUInt64(),
                        reader.ReadUInt64(), reader.ReadUInt64()));
                folders[path] = new SavedListing(stamp, savedUtc, entries);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or ArgumentException or FormatException)
        {
            // EndOfStreamException is an IOException; a bad tick count or string length lands here too.
            folders.Clear();
            _dirty = true; // replace the bad file at the next save
            Log.Info($"The saved folder lists in {_file} could not be read and are ignored: {ex.Message}");
        }
    }
}
