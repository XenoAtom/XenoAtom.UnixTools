// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.UnixTools.Tar;

/// <summary>Controls extraction from a <see cref="System.Formats.Tar.TarReader"/> into an in-memory Unix filesystem.</summary>
public sealed class TarReadOptions
{
    /// <summary>Allow replacement of non-directory entries. Directories always merge and cannot be replaced by files.</summary>
    public bool Overwrite { get; set; }

    /// <summary>Allow symbolic link targets starting with a slash. Disabled by default.</summary>
    public bool AllowAbsoluteSymlinks { get; set; }

    /// <summary>Allow relative symbolic link targets to traverse above the import root. Disabled by default.</summary>
    public bool AllowEscapingSymlinks { get; set; }

    /// <summary>Maximum cumulative extracted regular-file bytes. Defaults to 512 MiB. Use <see cref="long.MaxValue"/> for no practical limit.</summary>
    public long MaxTotalBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>Optional predicate on validated absolute destination paths. False skips this entry, not its descendants.</summary>
    public Func<string, bool>? EntryFilter { get; set; }
}
