// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Formats.Tar;
using System.Globalization;

namespace XenoAtom.UnixTools.Tar;

/// <summary>Imports and exports Unix filesystem trees using <see cref="TarReader"/> and <see cref="TarWriter"/>.</summary>
public static partial class TarFileSystemExtensions
{
    /// <summary>Writes the entire filesystem, leaving the writer open for the caller to finish.</summary>
    /// <exception cref="ArgumentNullException">The filesystem or writer is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The selected tar format or timestamp is invalid.</exception>
    /// <exception cref="InvalidDataException">The tree contains an invalid path or directory hard link.</exception>
    /// <exception cref="OverflowException">An owner, group or device ID exceeds the signed integer range.</exception>
    /// <exception cref="NotSupportedException">An entry cannot be represented in the requested format.</exception>
    public static void WriteTo(this UnixInMemoryFileSystem fs, TarWriter writer, TarWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fs);
        fs.RootDirectory.WriteTo(writer, options);
    }

    /// <summary>Writes this subtree with a relative root of <c>.</c>. The caller owns and disposes the writer.</summary>
    /// <remarks>Regular files are written once. Further names for the same inode point to its first archive path.</remarks>
    /// <exception cref="ArgumentNullException">The directory or writer is null.</exception>
    /// <exception cref="InvalidOperationException">The directory is not attached to a filesystem.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The selected tar format or timestamp is invalid.</exception>
    /// <exception cref="OverflowException">An owner, group or device ID exceeds the signed integer range.</exception>
    /// <exception cref="InvalidDataException">The tree contains an invalid path or directory hard link.</exception>
    /// <exception cref="NotSupportedException">An entry cannot be represented in the requested format.</exception>
    public static void WriteTo(this UnixDirectory rootDirectory, TarWriter writer, TarWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(writer);
        rootDirectory.VerifyAttached();
        options ??= new TarWriteOptions();
        var links = new Dictionary<UnixInode, string>();
        using var scratch = new MemoryStream();
        foreach (var (source, path) in ArchiveExport.Enumerate(rootDirectory, options.DeterministicOrder))
        {
            ValidateCharacters(path);
            var type = source.FileKind switch
            {
                UnixFileKind.Directory => TarEntryType.Directory,
                UnixFileKind.RegularFile => TarEntryType.RegularFile,
                UnixFileKind.SymbolicLink => TarEntryType.SymbolicLink,
                UnixFileKind.CharacterSpecialDevice => TarEntryType.CharacterDevice,
                UnixFileKind.BlockSpecialDevice => TarEntryType.BlockDevice,
                UnixFileKind.NamedPipe => TarEntryType.Fifo,
                _ => throw new NotSupportedException($"Tar cannot represent {source.FileKind} at '{path}'.")
            };

            string? linkName = null;
            if (source is UnixFile && source.HardLinkCount > 1)
            {
                if (links.TryGetValue(source.Inode, out linkName)) type = TarEntryType.HardLink;
                else links.Add(source.Inode, path);
            }
            else if (source is UnixSymbolicLink symlink)
            {
                ValidateCharacters(symlink.Target);
                linkName = symlink.Target;
            }

            var time = options.NormalizedTimestamp ?? source.LastModifiedTime;
            var entry = CreateEntry(options.Format, type, path, time);
            entry.ModificationTime = time;
            entry.Mode = source.Mode;
            entry.Uid = options.NormalizeOwnershipToRoot ? 0 : checked((int)source.Uid);
            entry.Gid = options.NormalizeOwnershipToRoot ? 0 : checked((int)source.Gid);
            if (linkName is not null) entry.LinkName = linkName;
            if (source is UnixDeviceFile device && entry is PosixTarEntry posix)
            {
                posix.DeviceMajor = checked((int)device.Device.Major);
                posix.DeviceMinor = checked((int)device.Device.Minor);
            }

            using var payload = new ArchiveExport.Payload(type == TarEntryType.RegularFile ? (UnixFile)source : null, scratch);
            if (payload.Stream is not null) entry.DataStream = payload.Stream;
            writer.WriteEntry(entry);
        }
    }

    private static TarEntry CreateEntry(TarEntryFormat format, TarEntryType type, string name, DateTimeOffset time)
    {
        switch (format)
        {
            case TarEntryFormat.Pax:
                // The BCL otherwise initializes access and change times from the wall clock.
                string seconds = ((time.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / (decimal)TimeSpan.TicksPerSecond)
                    .ToString(CultureInfo.InvariantCulture);
                return new PaxTarEntry(type, name, [new("atime", seconds), new("ctime", seconds)]);
            case TarEntryFormat.Gnu:
                return new GnuTarEntry(type, name) { AccessTime = time, ChangeTime = time };
            case TarEntryFormat.Ustar:
                return new UstarTarEntry(type, name);
            case TarEntryFormat.V7:
                if (type is TarEntryType.Fifo or TarEntryType.CharacterDevice or TarEntryType.BlockDevice)
                    throw new NotSupportedException($"V7 tar cannot represent {type}.");
                return new V7TarEntry(type == TarEntryType.RegularFile ? TarEntryType.V7RegularFile : type, name);
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported tar entry format.");
        }
    }
}
