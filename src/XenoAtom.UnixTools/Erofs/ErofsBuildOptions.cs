// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.UnixTools.Erofs;

/// <summary>Compression algorithm for regular file data.</summary>
public enum ErofsCompressionKind
{
    /// <summary>Store files directly for efficient random access.</summary>
    None,
    /// <summary>Raw DEFLATE.</summary>
    Deflate,
    /// <summary>Zstandard frames.</summary>
    Zstandard
}

/// <summary>Controls the creation of a Linux EROFS image. Ownership and modification times are preserved by default.</summary>
public sealed class ErofsBuildOptions
{
    /// <summary>Volume label, up to 16 UTF-8 bytes.</summary>
    public string VolumeName { get; set; } = "";

    /// <summary>Filesystem identifier. Defaults to a deterministic identifier derived from the image metadata.</summary>
    public Guid? VolumeId { get; set; }

    /// <summary>When specified, replaces all inode times and the build timestamp. Otherwise the root time is the build time.</summary>
    public DateTimeOffset? NormalizedTimestamp { get; set; }

    /// <summary>Set all user and group IDs to zero.</summary>
    public bool NormalizeOwnershipToRoot { get; set; }

    /// <summary>Pack file tails into otherwise unused inode blocks. Disable for a flat-plain image.</summary>
    public bool InlineData { get; set; } = true;

    /// <summary>Compress regular files when this saves blocks. Defaults to no compression.</summary>
    public ErofsCompressionKind Compression { get; set; }

    /// <summary>Emit the EROFS superblock CRC32C.</summary>
    public bool Checksum { get; set; } = true;
}

/// <summary>Size and counts of distinct inodes written, including the root directory.</summary>
public sealed record ErofsBuildResult(uint TotalBlocks, long TotalBytes, int InodeCount, int FileCount, int DirectoryCount, int SymlinkCount);
