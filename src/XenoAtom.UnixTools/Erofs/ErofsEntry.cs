// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.UnixTools.Erofs;

/// <summary>One directory entry in an EROFS image. Hard links have the same <see cref="NodeId"/>.</summary>
public sealed class ErofsEntry
{
    internal ErofsEntry(ErofsReader reader, string name, ulong nid)
    {
        Reader = reader;
        Name = name;
        NodeId = nid;
    }

    internal ErofsReader Reader { get; }
    internal long MetadataEnd;
    internal uint Address;
    internal int Layout;

    /// <summary>Path relative to the image root, or "." for the root.</summary>
    public string Name { get; }
    /// <summary>On-disk inode slot identifier.</summary>
    public ulong NodeId { get; }
    /// <summary>Inode serial number.</summary>
    public uint InodeNumber { get; internal init; }
    /// <summary>Unix entry kind.</summary>
    public UnixFileKind FileKind { get; internal init; }
    /// <summary>Permission and special mode bits.</summary>
    public UnixFileMode Mode { get; internal init; }
    /// <summary>User ID.</summary>
    public uint Uid { get; internal init; }
    /// <summary>Group ID.</summary>
    public uint Gid { get; internal init; }
    /// <summary>Number of links in this image.</summary>
    public uint HardLinkCount { get; internal init; }
    /// <summary>Modification timestamp, truncated to 100 ns precision.</summary>
    public DateTimeOffset ModificationTime { get; internal init; }
    /// <summary>Logical size in bytes.</summary>
    public long Length { get; internal init; }
    /// <summary>Symbolic link target without normalization.</summary>
    public string? LinkName { get; internal set; }
    /// <summary>Device number for a block or character device.</summary>
    public DeviceId Device { get; internal init; }
    /// <summary>Inline and shared extended attributes.</summary>
    public IReadOnlyDictionary<string, byte[]> ExtendedAttributes { get; internal init; } = System.Collections.ObjectModel.ReadOnlyDictionary<string, byte[]>.Empty;

    /// <summary>Opens an independent seekable stream for a regular file. Keep the reader open while using it.</summary>
    public Stream OpenRead()
    {
        if (FileKind != UnixFileKind.RegularFile) throw new InvalidOperationException("Not a regular file.");
        return Reader.OpenData(this);
    }
}
