// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Formats.Tar;

namespace XenoAtom.UnixTools.Tar;

/// <summary>Controls tar entry format, traversal and metadata without modifying the source filesystem.</summary>
public sealed class TarWriteOptions
{
    /// <summary>Format of the entries passed to the writer. Defaults to <see cref="TarEntryFormat.Pax"/>.</summary>
    public TarEntryFormat Format { get; set; } = TarEntryFormat.Pax;

    /// <summary>Replaces all entry timestamps when set. Otherwise modification times come from the source inodes.</summary>
    public DateTimeOffset? NormalizedTimestamp { get; set; }

    /// <summary>Writes zero user and group IDs rather than the original ownership.</summary>
    public bool NormalizeOwnershipToRoot { get; set; }

    /// <summary>Visits each directory's children in ordinal name order. Defaults to true.</summary>
    public bool DeterministicOrder { get; set; } = true;
}
