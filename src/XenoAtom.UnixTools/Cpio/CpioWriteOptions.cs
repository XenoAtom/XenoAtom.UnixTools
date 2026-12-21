// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.UnixTools.Cpio;

/// <summary>Controls metadata and traversal when exporting a filesystem to a newc archive.</summary>
public sealed class CpioWriteOptions
{
    /// <summary>Replaces all modification times with this timestamp, in unsigned 32-bit Unix seconds.</summary>
    public DateTimeOffset? NormalizedTimestamp { get; set; }

    /// <summary>Writes zero user and group IDs without changing the source inodes.</summary>
    public bool NormalizeOwnershipToRoot { get; set; }

    /// <summary>Visits each directory's children in ordinal name order. Defaults to true.</summary>
    public bool DeterministicOrder { get; set; } = true;

    /// <summary>Numbers distinct inodes from one in traversal order and writes a zero filesystem device ID. Defaults to true.</summary>
    public bool NormalizeInodeNumbers { get; set; } = true;
}
