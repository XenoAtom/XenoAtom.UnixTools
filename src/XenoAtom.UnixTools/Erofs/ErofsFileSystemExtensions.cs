// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.UnixTools.Erofs;

/// <summary>Import and export EROFS images using the in-memory filesystem.</summary>
public static class ErofsFileSystemExtensions
{
    /// <summary>Writes an image containing all entries in the filesystem.</summary>
    public static ErofsBuildResult WriteTo(this UnixInMemoryFileSystem fs, ErofsWriter writer)
    {
        ArgumentNullException.ThrowIfNull(fs);
        return fs.RootDirectory.WriteTo(writer);
    }

    /// <summary>Writes an image of this subtree, counting only links within the subtree.</summary>
    public static ErofsBuildResult WriteTo(this UnixDirectory directory, ErofsWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.Write(directory);
    }

    /// <summary>Imports the complete image. When <paramref name="copyData"/> is false keep the reader open for deferred reads.</summary>
    public static void ReadFrom(this UnixInMemoryFileSystem fs, ErofsReader reader, bool overwrite = false, bool copyData = true)
    {
        ArgumentNullException.ThrowIfNull(fs);
        fs.RootDirectory.ReadFrom(reader, overwrite, copyData);
    }

    /// <summary>Imports the image below this directory, optionally merging directories and replacing files.</summary>
    /// <remarks>File data is copied by default. For large images set <paramref name="copyData"/> to false and keep the reader open.</remarks>
    public static void ReadFrom(this UnixDirectory directory, ErofsReader reader, bool overwrite = false, bool copyData = true)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(reader);
        directory.VerifyAttached();
        var links = new Dictionary<ulong, UnixFileSystemEntry>();
        var directories = new Dictionary<string, UnixDirectory>(StringComparer.Ordinal) { [""] = directory };
        foreach (var entry in reader.EnumerateEntries())
        {
            UnixFileSystemEntry target;
            if (entry.Name == ".")
            {
                target = directory;
            }
            else
            {
                int slash = entry.Name.LastIndexOf('/');
                var parent = directories[slash < 0 ? "" : entry.Name[..slash]];
                string name = entry.Name[(slash + 1)..];
                if (parent.TryGetEntry(name, out var previous))
                {
                    if (!overwrite || (previous is UnixDirectory && entry.FileKind != UnixFileKind.Directory))
                        throw new InvalidOperationException($"Entry already exists at '{entry.Name}'.");
                    if (previous is not UnixDirectory) previous.Delete();
                }
                if (links.TryGetValue(entry.NodeId, out var existing))
                {
                    parent.CreateHardLink(name, existing);
                    continue;
                }

                target = entry.FileKind switch
                {
                    UnixFileKind.Directory => previous as UnixDirectory ?? parent.CreateDirectory(name),
                    UnixFileKind.RegularFile => parent.CreateFile(name, GetContent(entry, copyData)),
                    UnixFileKind.SymbolicLink => parent.CreateSymbolicLink(name, entry.LinkName!),
                    UnixFileKind.BlockSpecialDevice or UnixFileKind.CharacterSpecialDevice => parent.CreateDevice(name, entry.FileKind, entry.Device),
                    UnixFileKind.NamedPipe or UnixFileKind.Socket => parent.CreateSpecialFile(name, entry.FileKind),
                    _ => throw new InvalidDataException("Invalid EROFS entry type.")
                };
                if (target is UnixDirectory child) directories.Add(entry.Name, child);
                else if (entry.HardLinkCount > 1) links.Add(entry.NodeId, target);
                if (target is UnixSymbolicLink link) link.Target = entry.LinkName!;
            }

            target.Mode = entry.Mode;
            target.Uid = entry.Uid;
            target.Gid = entry.Gid;
            target.LastModifiedTime = entry.ModificationTime;
            if (target.Inode.HasExtendedAttributes) target.Inode.ExtendedAttributes.Clear();
            foreach (var attribute in entry.ExtendedAttributes) target.Inode.ExtendedAttributes.Add(attribute);
        }
    }

    private static UnixFileContent GetContent(ErofsEntry entry, bool copy)
    {
        if (!copy) return new UnixFileContent(entry.OpenRead);
        if (entry.Length > Array.MaxLength) throw new NotSupportedException("File too large to materialize. Use copyData: false.");
        using var stream = entry.OpenRead();
        var bytes = GC.AllocateUninitializedArray<byte>((int)entry.Length);
        stream.ReadExactly(bytes);
        return bytes;
    }
}
