// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.UnixTools;

/// <summary>Shared preorder traversal and payload preparation for sequential archive writers.</summary>
internal static class ArchiveExport
{
    public static IEnumerable<(UnixFileSystemEntry Entry, string Path)> Enumerate(UnixDirectory root, bool deterministic)
    {
        var directories = new HashSet<UnixInode>();
        var pending = new Stack<(UnixFileSystemEntry Entry, string Path)>();
        var children = new List<UnixFileSystemEntry>();
        pending.Push((root, "."));
        while (pending.TryPop(out var item))
        {
            if (item.Entry is UnixDirectory directory)
            {
                if (!directories.Add(directory.Inode))
                    throw new InvalidDataException("Directory hard links cannot be exported to an archive.");

                children.Clear();
                children.AddRange(directory.Entries);
                // Most directories already use ordinal keys. Copies can have a different comparer.
                if (deterministic && directory.InternalEntries.Comparer != StringComparer.Ordinal)
                    children.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));

                for (int i = children.Count - 1; i >= 0; i--)
                {
                    var child = children[i];
                    if (child.Name is "" or "." or ".." || child.Name.Contains('/'))
                        throw new InvalidDataException($"Invalid archive path component '{child.Name}'.");
                    pending.Push((child, directory == root ? child.Name : item.Path + "/" + child.Name));
                }
            }
            yield return item;
        }
    }

    // Only the byte-array wrapper belongs to this entry. The caller reuses the scratch
    // stream for the whole archive, and retains ownership of source streams.
    internal readonly struct Payload : IDisposable
    {
        private readonly MemoryStream? _wrapper;

        public Payload(UnixFile? file, MemoryStream scratch)
        {
            if (file is null) return;
            var content = file.Content;
            if (content.Data is byte[] bytes)
            {
                Stream = _wrapper = new MemoryStream(bytes, writable: false);
                return;
            }

            scratch.SetLength(0);
            if (content.Data is Stream source && source.CanSeek)
            {
                long position = source.Position;
                try
                {
                    source.Position = 0;
                    source.CopyTo(scratch);
                }
                finally
                {
                    source.Position = position;
                }
            }
            else if (content.Data is Stream forwardOnly)
            {
                forwardOnly.CopyTo(scratch);
            }
            else
            {
                content.CopyTo(scratch);
            }
            scratch.Position = 0;
            Stream = scratch;
        }

        public MemoryStream? Stream { get; }

        public void Dispose() => _wrapper?.Dispose();
    }
}
