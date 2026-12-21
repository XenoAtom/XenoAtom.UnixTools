// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.UnixTools;

/// <summary>A named pipe or Unix domain socket in the in-memory filesystem.</summary>
public sealed class UnixSpecialFile : UnixFileSystemEntry
{
    internal UnixSpecialFile(string name, UnixInode node) : base(name, node)
    {
    }
}
