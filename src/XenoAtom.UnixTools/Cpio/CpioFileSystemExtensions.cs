// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;

namespace XenoAtom.UnixTools.Cpio;

/// <summary>
/// Extensions for <see cref="UnixInMemoryFileSystem"/>.
/// </summary>
public static class CpioFileSystemExtensions
{
    /// <summary>
    /// Reads the content of a CPIO archive into this file system.
    /// </summary>
    /// <param name="fs">The filesystem to read the archive.</param>
    /// <param name="reader">The CPIO reader.</param>
    public static void ReadFrom(this UnixInMemoryFileSystem fs, CpioReader reader) => fs.RootDirectory.ReadFrom(reader);

    /// <summary>
    /// Reads the content of a CPIO archive into this directory.
    /// </summary>
    /// <param name="rootDirectory">The root directory to read the archive.</param>
    /// <param name="reader">The CPIO reader.</param>
    /// <param name="overwrite">A boolean indicating whether existing entries should be overwritten.</param>
    public static void ReadFrom(this UnixDirectory rootDirectory, CpioReader reader, bool overwrite = false)
    {
        rootDirectory.VerifyAttached();
        var fs = rootDirectory.FileSystem!;
            
        var inodes = new Dictionary<uint, UnixFileSystemEntry>();
        while (reader.TryGetNextEntry(out var entry))
        {
            var path = UnixPath.Normalize(UnixPath.Combine(rootDirectory.FullPath, entry.Name));
            UnixFileSystemEntry fsEntry;

            if (inodes.TryGetValue(entry.InodeNumber, out var existingNode))
            {
                fsEntry = fs.CreateHardLink(path, existingNode);
                if (entry.DataStream != null && fsEntry is UnixFile file)
                {
                    file.Content = entry.DataStream;
                }
                else if (entry.LinkName != null && fsEntry is UnixSymbolicLink link)
                {
                    link.Target = entry.LinkName;
                }
            }
            else
            {
                if (path == rootDirectory.FullPath)
                {
                    fsEntry = rootDirectory;
                }
                else
                {
                    if (fs.TryGetEntry(path, out var previousEntry))
                    {
                        if (!overwrite)
                        {
                            throw new InvalidOperationException($"Entry already exists at path {path}");
                        }

                        // If the previous entry is not a directory, we can delete it
                        if (previousEntry is not UnixDirectory)
                        {
                            previousEntry.Delete();
                        }
                    }
                    
                    switch (entry.FileType)
                    {
                        case CpioFileType.Directory:
                            fsEntry = fs.CreateDirectory(path);
                            break;
                        case CpioFileType.RegularFile:
                            fsEntry = fs.CreateFile(path, new UnixFileContent(entry.DataStream!));
                            break;
                        case CpioFileType.SymbolicLink:
                            fsEntry = fs.CreateSymbolicLink(path, entry.LinkName!);
                            break;
                        case CpioFileType.NamedPipe:
                        case CpioFileType.Socket:
                            fsEntry = fs.CreateSpecialFile(path, entry.FileType == CpioFileType.NamedPipe ? UnixFileKind.NamedPipe : UnixFileKind.Socket);
                            break;
                        case CpioFileType.CharacterSpecialDevice:
                            fsEntry = fs.CreateDevice(path, UnixFileKind.CharacterSpecialDevice, entry.Device);
                            break;
                        case CpioFileType.BlockSpecialDevice:
                            fsEntry = fs.CreateDevice(path, UnixFileKind.BlockSpecialDevice, entry.Device);
                            break;
                        default:
                            throw new InvalidDataException($"Unsupported CPIO entry type {entry.FileType}");
                    }
                }

                fsEntry.Dev = entry.Dev;
                fsEntry.Uid = entry.Uid;
                fsEntry.Gid = entry.Gid;
                fsEntry.Mode = entry.Mode;
                fsEntry.LastModifiedTime = entry.ModificationTime;

                // Record nodes
                inodes.Add(entry.InodeNumber, fsEntry);
            }
        }
    }

    /// <summary>Writes the filesystem with its original metadata and leaves the writer open.</summary>
    public static void WriteTo(this UnixInMemoryFileSystem fs, CpioWriter writer) => fs.WriteTo(writer, null);

    /// <summary>Writes the filesystem to a caller-owned writer. Null options preserve original inode and device numbers.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The normalized timestamp is outside the newc range.</exception>
    public static void WriteTo(this UnixInMemoryFileSystem fs, CpioWriter writer, CpioWriteOptions? options)
    {
        ArgumentNullException.ThrowIfNull(fs);
        fs.RootDirectory.WriteTo(writer, options);
    }

    /// <summary>Writes this subtree with its original metadata and leaves the writer open.</summary>
    public static void WriteTo(this UnixDirectory rootDirectory, CpioWriter writer) => rootDirectory.WriteTo(writer, null);

    /// <summary>Writes this directory as the archive root. The caller owns the writer and must dispose it to write the trailer.</summary>
    /// <remarks>Null options retain the original inode numbers and filesystem device IDs. Only links within this subtree count.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The normalized timestamp is outside the newc range.</exception>
    /// <exception cref="InvalidDataException">The tree contains an unsupported entry or a directory hard link.</exception>
    public static void WriteTo(this UnixDirectory rootDirectory, CpioWriter writer, CpioWriteOptions? options)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(writer);
        rootDirectory.VerifyAttached();
        var timestamp = options?.NormalizedTimestamp;
        if (timestamp?.ToUnixTimeSeconds() is < 0 or > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(CpioWriteOptions.NormalizedTimestamp), timestamp,
                "The newc timestamp must fit in unsigned 32-bit Unix seconds.");

        bool rootOwner = options?.NormalizeOwnershipToRoot == true;
        var numbers = options?.NormalizeInodeNumbers == true ? new Dictionary<UnixInode, uint>() : null;
        var localLinks = new Dictionary<UnixInode, uint>();
        if (!rootDirectory.IsRoot)
        {
            foreach (var (child, _) in ArchiveExport.Enumerate(rootDirectory, deterministic: false))
            {
                if (child is UnixFile && child.HardLinkCount > 1)
                    CollectionsMarshal.GetValueRefOrAddDefault(localLinks, child.Inode, out _)++;
            }
        }

        var remaining = new Dictionary<UnixInode, uint>();
        using var scratch = new MemoryStream();
        foreach (var (entry, path) in ArchiveExport.Enumerate(rootDirectory, options?.DeterministicOrder == true))
        {
            uint number = (uint)entry.Inode.Index;
            if (numbers is not null && !numbers.TryGetValue(entry.Inode, out number))
            {
                number = (uint)numbers.Count + 1;
                numbers.Add(entry.Inode, number);
            }

            uint links = localLinks.GetValueOrDefault(entry.Inode, entry.HardLinkCount);
            var file = entry as UnixFile;
            if (file is not null && links > 1)
            {
                // In newc only the last name for a regular inode carries its bytes.
                ref uint count = ref CollectionsMarshal.GetValueRefOrAddDefault(remaining, entry.Inode, out bool exists);
                if (!exists) count = links;
                if (--count != 0) file = null;
            }

            using var payload = new ArchiveExport.Payload(file, scratch);
            writer.AddEntry(new CpioEntry
            {
                Name = path,
                InodeNumber = number,
                FileType = entry.FileKind switch
                {
                    UnixFileKind.Directory => CpioFileType.Directory,
                    UnixFileKind.RegularFile => CpioFileType.RegularFile,
                    UnixFileKind.NamedPipe => CpioFileType.NamedPipe,
                    UnixFileKind.Socket => CpioFileType.Socket,
                    UnixFileKind.SymbolicLink => CpioFileType.SymbolicLink,
                    UnixFileKind.CharacterSpecialDevice => CpioFileType.CharacterSpecialDevice,
                    UnixFileKind.BlockSpecialDevice => CpioFileType.BlockSpecialDevice,
                    _ => throw new InvalidDataException($"Unsupported CPIO entry type {entry.FileKind}.")
                },
                Mode = entry.Mode,
                Uid = rootOwner ? 0 : entry.Uid,
                Gid = rootOwner ? 0 : entry.Gid,
                Length = checked((uint)(payload.Stream?.Length ?? 0)),
                Dev = numbers is null ? entry.Dev : default,
                HardLinkCount = links,
                Device = entry is UnixDeviceFile device ? device.Device : default,
                ModificationTime = timestamp ?? entry.LastModifiedTime,
                DataStream = payload.Stream,
                LinkName = entry is UnixSymbolicLink link ? link.Target : null
            });
        }
    }
}
