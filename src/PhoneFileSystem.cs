using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace DiD;

/// <summary>Read-only WinFsp file system over the phone's AFC tree: the photos drive, or the apps drive.</summary>
internal sealed class PhoneFileSystem : FileSystemBase
{
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeNormal = 0x80;
    private const ulong AllocationUnit = 4096;

    // Owner and group Administrators; Everyone may read and execute. Writes are refused below as well.
    private static readonly byte[] Security = BuildSecurity("O:BAG:BAD:P(A;;FRFX;;;WD)");

    private readonly IVolume _files;
    private readonly string _label;
    private readonly uint _fileInfoTimeout;

    /// <param name="fileInfoTimeout">WinFsp FileInfoTimeout in ms. uint.MaxValue (never expires) is what turns on
    /// Windows' file cache for the drive; see Init for why the default leaves it off.</param>
    public PhoneFileSystem(IVolume files, string label, uint fileInfoTimeout = 10_000)
    {
        _files = files;
        _label = label.Length > 32 ? label[..32] : label;
        _fileInfoTimeout = fileInfoTimeout;
    }

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        ulong now = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        host.SectorSize = 4096;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        // Windows' file cache stays off. With it on (FileInfoTimeout = uint.MaxValue) a second read of a file is instant,
        // but the first read is slower: WinFsp then hands DiD 8 KB page reads, never larger, from two threads and slightly
        // out of order, which defeats PhoneFiles' front-to-back read-ahead. A read-ahead that accepts such reads does not
        // win the time back, because the loss is in Windows' paging path itself. The WinFsp thread count (MountEx) makes
        // no difference either.
        host.FileInfoTimeout = _fileInfoTimeout;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PostCleanupWhenModifiedOnly = true;
        host.VolumeCreationTime = now;
        host.VolumeSerialNumber = (uint)(now / (10_000 * 1000));
        host.FileSystemName = "iDryve";
        return STATUS_SUCCESS;
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        var (total, free) = _files.GetSpace();
        volumeInfo.TotalSize = total;
        volumeInfo.FreeSize = free;
        volumeInfo.SetVolumeLabel(_label);
        return STATUS_SUCCESS;
    }

    public override int GetSecurityByName(string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
    {
        var entry = _files.Resolve(fileName, out bool parentMissing);
        if (entry == null)
        {
            fileAttributes = 0;
            return parentMissing ? STATUS_OBJECT_PATH_NOT_FOUND : STATUS_OBJECT_NAME_NOT_FOUND;
        }
        fileAttributes = Attributes(entry);
        if (securityDescriptor != null) securityDescriptor = Security;
        return STATUS_SUCCESS;
    }

    public override int Open(string fileName, uint createOptions, uint grantedAccess,
        out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        fileNode = null!;
        fileDesc = null!;
        fileInfo = default;
        normalizedName = null!;

        var entry = _files.Resolve(fileName, out bool parentMissing);
        if (entry == null) return parentMissing ? STATUS_OBJECT_PATH_NOT_FOUND : STATUS_OBJECT_NAME_NOT_FOUND;
        if ((createOptions & FILE_DIRECTORY_FILE) != 0 && !entry.IsDirectory) return STATUS_NOT_A_DIRECTORY;
        if ((createOptions & FILE_NON_DIRECTORY_FILE) != 0 && entry.IsDirectory) return STATUS_FILE_IS_A_DIRECTORY;

        fileNode = entry;
        fileDesc = _files.Open(entry);
        fileInfo = ToFileInfo(entry);
        return STATUS_SUCCESS;
    }

    public override void Close(object fileNode, object fileDesc)
    {
        if (fileDesc is OpenFile file) _files.Close(file);
    }

    public override int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length,
        out uint bytesTransferred)
    {
        bytesTransferred = 0;
        var file = (OpenFile)fileDesc;
        if (file.Entry.IsDirectory) return STATUS_INVALID_DEVICE_REQUEST;
        if (offset >= file.Entry.Size) return STATUS_END_OF_FILE;

        int count = (int)Math.Min(length, file.Entry.Size - offset);
        // Straight into WinFsp's buffer, with no copy in between.
        int got = _files.Read(file, (long)offset, buffer, count);
        if (got == 0) return STATUS_END_OF_FILE;
        bytesTransferred = (uint)got;
        return STATUS_SUCCESS;
    }

    public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        fileInfo = ToFileInfo((Entry)fileNode);
        return STATUS_SUCCESS;
    }

    public override int GetSecurity(object fileNode, object fileDesc, ref byte[] securityDescriptor)
    {
        securityDescriptor = Security;
        return STATUS_SUCCESS;
    }

    public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern, string marker,
        ref object context, out string fileName, out FileInfo fileInfo)
    {
        var directory = (Entry)fileNode;
        if (context is not DirectoryCursor cursor)
        {
            // Windows reads a big folder in many calls, each starting after the last name of the one before
            // (marker). The list is sorted, so the place to go on from is found by binary search, not by copying the
            // rest of the folder on every call.
            IReadOnlyList<Entry> children = _files.List(directory);
            bool dots = directory != _files.Root;
            cursor = new DirectoryCursor
            {
                Children = children,
                Dots = !dots || marker == ".." ? 2 : marker == null ? 0 : marker == "." ? 1 : 2,
                Next = marker is null or "." or ".." ? 0 : After(children, marker),
            };
            context = cursor;
        }

        if (cursor.Dots < 2)
        {
            fileName = cursor.Dots++ == 0 ? "." : "..";
            fileInfo = ToFileInfo(directory);
            return true;
        }
        if (cursor.Next < cursor.Children.Count)
        {
            Entry child = cursor.Children[cursor.Next++];
            fileName = child.Name;
            fileInfo = ToFileInfo(child);
            return true;
        }
        fileName = null!;
        fileInfo = default;
        return false;
    }

    /// <summary>Where one directory read has got to: "." (0), ".." (1), then the children from <see cref="Next"/>.</summary>
    private sealed class DirectoryCursor
    {
        public required IReadOnlyList<Entry> Children { get; init; }
        public int Dots;
        public int Next;
    }

    /// <summary>The index of the first child whose name sorts after <paramref name="marker"/> (IVolume.List's order).</summary>
    internal static int After(IReadOnlyList<Entry> children, string marker)
    {
        int low = 0, high = children.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (StringComparer.OrdinalIgnoreCase.Compare(children[middle].Name, marker) > 0) high = middle;
            else low = middle + 1;
        }
        return low;
    }

    public override int ExceptionHandler(Exception ex)
    {
        // Once: a dead connection fails every queued read the same way, hundreds of lines a second.
        Log.ErrorOnce("File system operation failed", ex);
        if (ex is AfcException { Code: AfcClient.ErrorObjectNotFound }) return STATUS_OBJECT_NAME_NOT_FOUND;
        return _files.Broken ? STATUS_DEVICE_NOT_CONNECTED : STATUS_UNEXPECTED_IO_ERROR;
    }

    // ---- Everything that would change the phone is refused. ----

    public override int Create(string fileName, uint createOptions, uint grantedAccess, uint fileAttributes,
        byte[] securityDescriptor, ulong allocationSize, out object fileNode, out object fileDesc,
        out FileInfo fileInfo, out string normalizedName)
    {
        fileNode = null!;
        fileDesc = null!;
        fileInfo = default;
        normalizedName = null!;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    public override int Overwrite(object fileNode, object fileDesc, uint fileAttributes,
        bool replaceFileAttributes, ulong allocationSize, out FileInfo fileInfo)
    {
        fileInfo = default;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    public override int Write(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length,
        bool writeToEndOfFile, bool constrainedIo, out uint bytesTransferred, out FileInfo fileInfo)
    {
        bytesTransferred = 0;
        fileInfo = default;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    public override int SetBasicInfo(object fileNode, object fileDesc, uint fileAttributes, ulong creationTime,
        ulong lastAccessTime, ulong lastWriteTime, ulong changeTime, out FileInfo fileInfo)
    {
        fileInfo = default;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    public override int SetFileSize(object fileNode, object fileDesc, ulong newSize, bool setAllocationSize,
        out FileInfo fileInfo)
    {
        fileInfo = default;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    public override int CanDelete(object fileNode, object fileDesc, string fileName) => STATUS_MEDIA_WRITE_PROTECTED;

    public override int SetDelete(object fileNode, object fileDesc, string fileName, bool deleteFile) =>
        STATUS_MEDIA_WRITE_PROTECTED;

    public override int Rename(object fileNode, object fileDesc, string fileName, string newFileName,
        bool replaceIfExists) => STATUS_MEDIA_WRITE_PROTECTED;

    public override int SetSecurity(object fileNode, object fileDesc, AccessControlSections sections,
        byte[] securityDescriptor) => STATUS_MEDIA_WRITE_PROTECTED;

    public override int SetVolumeLabel(string volumeLabel, out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    private static uint Attributes(Entry entry) => entry.IsDirectory ? FileAttributeDirectory : FileAttributeNormal;

    private static FileInfo ToFileInfo(Entry entry)
    {
        var info = default(FileInfo);
        info.FileAttributes = Attributes(entry);
        info.FileSize = entry.IsDirectory ? 0 : entry.Size;
        info.AllocationSize = (info.FileSize + AllocationUnit - 1) / AllocationUnit * AllocationUnit;
        info.CreationTime = entry.CreationTime;
        info.LastAccessTime = entry.WriteTime;
        info.LastWriteTime = entry.WriteTime;
        info.ChangeTime = entry.WriteTime;
        return info;
    }

    private static byte[] BuildSecurity(string sddl)
    {
        var descriptor = new RawSecurityDescriptor(sddl);
        byte[] bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }
}
