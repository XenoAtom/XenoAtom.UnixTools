// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Formats.Tar;

namespace XenoAtom.UnixTools.Tar;

public static partial class TarFileSystemExtensions
{
    /// <summary>Reads the remaining archive into the filesystem. File contents are independent of the caller-owned reader.</summary>
    /// <exception cref="ArgumentNullException">The filesystem or reader is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The byte limit is negative.</exception>
    /// <exception cref="NotSupportedException">The archive contains an unsupported entry type.</exception>
    /// <exception cref="InvalidDataException">An entry is unsafe, malformed, conflicting or exceeds the extraction limit.</exception>
    public static void ReadFrom(this UnixInMemoryFileSystem fs, TarReader reader, TarReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fs);
        fs.RootDirectory.ReadFrom(reader, options);
    }

    /// <summary>Extracts the remaining entries below this directory, without following symbolic links or closing the reader.</summary>
    /// <remarks>Each accepted file is copied before insertion. An error does not roll back earlier entries.</remarks>
    /// <exception cref="ArgumentNullException">The directory or reader is null.</exception>
    /// <exception cref="InvalidOperationException">The directory is not attached to a filesystem.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The byte limit is negative.</exception>
    /// <exception cref="InvalidDataException">An entry is unsafe, malformed, conflicting or exceeds the extraction limit.</exception>
    /// <exception cref="NotSupportedException">The archive contains an unsupported entry type.</exception>
    public static void ReadFrom(this UnixDirectory rootDirectory, TarReader reader, TarReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(reader);
        rootDirectory.VerifyAttached();
        options ??= new TarReadOptions();
        long remaining = options.MaxTotalBytes;
        ArgumentOutOfRangeException.ThrowIfNegative(remaining, nameof(TarReadOptions.MaxTotalBytes));

        var filter = options.EntryFilter;
        string prefix = filter is null ? string.Empty : rootDirectory.FullPath;
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (reader.GetNextEntry(copyData: false) is { } entry)
            {
                if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes) continue;

                bool directory = entry.EntryType == TarEntryType.Directory;
                var parts = NormalizePath(rootDirectory, entry.Name, directory);
                if (filter is not null)
                {
                    string path = parts.IsEmpty ? prefix : UnixPath.Combine(prefix, string.Join('/', parts));
                    // GetNextEntry skips the previous payload even on forward-only inputs.
                    if (!filter(path)) continue;
                }

                Import(rootDirectory, entry, parts, options, buffer, ref remaining);
            }
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated tar archive.", ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void Import(UnixDirectory root, TarEntry entry, ReadOnlySpan<string> parts, TarReadOptions options,
        byte[] buffer, ref long remaining)
    {
        if (entry.Uid < 0 || entry.Gid < 0) throw new InvalidDataException("Negative tar owner or group ID.");
        if (parts.IsEmpty)
        {
            ApplyMetadata(root, entry);
            return;
        }

        string name = parts[^1];
        var parent = FindParent(root, parts, create: false);
        UnixFileSystemEntry? existing = null;
        parent?.TryGetEntry(name, out existing);
        if (existing is UnixDirectory directory && entry.EntryType == TarEntryType.Directory)
        {
            ApplyMetadata(directory, entry);
            return;
        }
        if (existing is UnixDirectory || (existing is not null && !options.Overwrite))
            throw new InvalidDataException($"Conflicting tar entry '{entry.Name}'.");

        // Resolve links and read bytes before replacing an existing entry.
        UnixFile? target = null;
        byte[]? data = null;
        DeviceId device = default;
        switch (entry.EntryType)
        {
            case TarEntryType.RegularFile:
            case TarEntryType.V7RegularFile:
                data = ReadPayload(entry, buffer, ref remaining);
                break;
            case TarEntryType.SymbolicLink:
                ValidateSymlink(entry.LinkName, parts.Length - 1, options);
                break;
            case TarEntryType.HardLink:
                var link = NormalizePath(root, entry.LinkName, directory: false);
                var targetParent = FindParent(root, link, create: false);
                if (targetParent is null || !targetParent.TryGetEntry(link[^1], out var destination) ||
                    destination is not UnixFile regular || destination == existing)
                    throw new InvalidDataException($"Invalid tar hard link '{entry.Name}' to '{entry.LinkName}'.");
                target = regular;
                break;
            case TarEntryType.BlockDevice:
            case TarEntryType.CharacterDevice:
                if (entry is not PosixTarEntry posix || posix.DeviceMajor < 0 || posix.DeviceMinor < 0)
                    throw new InvalidDataException($"Invalid tar device '{entry.Name}'.");
                device = new DeviceId((uint)posix.DeviceMajor, (uint)posix.DeviceMinor);
                break;
            case TarEntryType.Directory:
            case TarEntryType.Fifo:
                break;
            default:
                throw new NotSupportedException($"Unsupported tar entry type {entry.EntryType}.");
        }

        parent ??= FindParent(root, parts, create: true)!;
        existing?.Delete();
        if (target is not null)
        {
            // Metadata belongs to the target inode, not the hard-link header.
            parent.CreateHardLink(name, target);
            return;
        }

        UnixFileSystemEntry created = entry.EntryType switch
        {
            TarEntryType.Directory => parent.CreateDirectory(name),
            TarEntryType.SymbolicLink => parent.CreateSymbolicLink(name, entry.LinkName),
            TarEntryType.BlockDevice => parent.CreateDevice(name, UnixFileKind.BlockSpecialDevice, device),
            TarEntryType.CharacterDevice => parent.CreateDevice(name, UnixFileKind.CharacterSpecialDevice, device),
            TarEntryType.Fifo => parent.CreateSpecialFile(name, UnixFileKind.NamedPipe),
            TarEntryType.RegularFile or TarEntryType.V7RegularFile => parent.CreateFile(name, data!),
            _ => throw new InvalidOperationException("Unexpected tar entry type.")
        };
        // Creation normally simplifies link targets. Preserve the exact text stored in the archive.
        if (created is UnixSymbolicLink symlink) symlink.Target = entry.LinkName;
        ApplyMetadata(created, entry);
    }

    private static void ApplyMetadata(UnixFileSystemEntry target, TarEntry entry)
    {
        target.Uid = (uint)entry.Uid;
        target.Gid = (uint)entry.Gid;
        target.LastModifiedTime = entry.ModificationTime;
        target.Mode = entry.Mode == UnixFileMode.None
            ? target is UnixDirectory ? UnixDirectory.DefaultMode : UnixFile.DefaultMode
            : entry.Mode & (UnixFileMode)0xfff;
    }

    private static byte[] ReadPayload(TarEntry entry, byte[] buffer, ref long remaining)
    {
        long expected = entry.Length;
        if (expected < 0 || expected > remaining || expected > Array.MaxLength)
            throw new InvalidDataException($"Tar payload '{entry.Name}' exceeds the extraction limit.");
        if (entry.DataStream is not { } input)
        {
            if (expected != 0) throw new InvalidDataException($"Missing data for '{entry.Name}'.");
            return [];
        }

        // Most entries fit in the rented buffer. Only grow a staging stream when
        // actual bytes arrive, never in proportion to an untrusted header alone.
        int read = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (read < buffer.Length)
        {
            if (read != expected) throw new InvalidDataException($"Incorrect tar payload size for '{entry.Name}'.");
            remaining -= read;
            return buffer.AsSpan(0, read).ToArray();
        }

        using var output = new MemoryStream();
        do
        {
            if (read > remaining || read > expected - output.Length)
                throw new InvalidDataException($"Excess tar payload for '{entry.Name}'.");
            remaining -= read;
            output.Write(buffer, 0, read);
            read = input.Read(buffer, 0, buffer.Length);
        } while (read != 0);

        if (output.Length != expected) throw new InvalidDataException($"Truncated tar payload for '{entry.Name}'.");
        return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
    }

    private static void ValidateCharacters(string path)
    {
        if (string.IsNullOrEmpty(path)) throw new InvalidDataException("Empty tar path.");
        foreach (char c in path)
        {
            if (c == '\\' || char.IsControl(c))
                throw new InvalidDataException("Tar paths cannot contain backslashes or control characters.");
        }
    }

    private static ReadOnlySpan<string> NormalizePath(UnixDirectory root, string path, bool directory)
    {
        ValidateCharacters(path);
        var parts = path.Split('/');
        // Ignore exactly one directory marker, without hiding empty components.
        int end = directory && path.EndsWith('/') ? parts.Length - 1 : parts.Length;
        int count = 0;
        int knownDepth = 0;
        var current = root;
        // Treat a leading slash as archive-relative. Resolve '..' before joining to
        // the destination: absolute path normalization would hide an escape attempt.
        for (int i = path[0] == '/' ? 1 : 0; i < end; i++)
        {
            string part = parts[i];
            bool last = i == end - 1;
            if (part.Length == 0 || (last && !directory && part is "." or ".."))
                throw new InvalidDataException($"Invalid tar path '{path}'.");
            if (part == ".") continue;
            if (part == "..")
            {
                if (count == 0) throw new InvalidDataException($"Tar path '{path}' escapes the import root.");
                if (--count < knownDepth)
                {
                    current = current.Parent!;
                    knownDepth--;
                }
                continue;
            }

            // Even a component cancelled by a subsequent '..' must not be a symlink.
            if (!last && count == knownDepth && current.TryGetEntry(part, out var child))
            {
                current = child as UnixDirectory ?? throw new InvalidDataException($"Tar path '{path}' crosses a non-directory.");
                knownDepth++;
            }
            parts[count++] = part;
        }
        if (!directory && count == 0) throw new InvalidDataException("Only a directory can represent the tar root.");
        return parts.AsSpan(0, count);
    }

    private static UnixDirectory? FindParent(UnixDirectory root, ReadOnlySpan<string> parts, bool create)
    {
        var current = root;
        foreach (var name in parts[..^1])
        {
            if (current.TryGetEntry(name, out var child))
                current = child as UnixDirectory ?? throw new InvalidDataException($"Tar path crosses non-directory '{name}'.");
            else if (create) current = current.CreateDirectory(name);
            else return null;
        }
        return current;
    }

    private static void ValidateSymlink(string target, int depth, TarReadOptions options)
    {
        ValidateCharacters(target);
        bool absolute = target.StartsWith('/');
        if (absolute)
        {
            if (!options.AllowAbsoluteSymlinks) throw new InvalidDataException($"Absolute tar symlink target '{target}'.");
            depth = 0;
        }
        else if (options.AllowEscapingSymlinks) return;

        foreach (var range in target.AsSpan().Split('/'))
        {
            var part = target.AsSpan(range);
            if (part is "" or ".") continue;
            if (part is "..")
            {
                if (--depth < 0) throw new InvalidDataException($"Tar symlink target '{target}' escapes the import root.");
            }
            else depth++;
        }
    }
}
