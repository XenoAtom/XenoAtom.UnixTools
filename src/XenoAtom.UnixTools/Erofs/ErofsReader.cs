// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using static System.Buffers.Binary.BinaryPrimitives;
using static XenoAtom.UnixTools.Erofs.ErofsFormat;
using static XenoAtom.UnixTools.Erofs.ErofsImageBuilder;

namespace XenoAtom.UnixTools.Erofs;

/// <summary>Reads an EROFS image at the current position of a seekable stream. Operations are not thread safe.</summary>
public sealed partial class ErofsReader : IDisposable
{
    private readonly Stream _image;
    private readonly bool _leaveOpen;
    private readonly long _origin;
    private readonly long _length;
    private readonly long _metadata;
    private readonly long _sharedAttributes;
    private readonly uint _incompat;
    private IEnumerator<ErofsEntry>? _cursor;
    private bool _disposed;

    /// <summary>Opens an image and validates its superblock and declared size.</summary>
    public ErofsReader(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek) throw new ArgumentException("Expected a readable seekable stream.", nameof(stream));
        _image = stream;
        _origin = stream.Position;
        _leaveOpen = leaveOpen;
        _length = stream.Length - _origin;

        Span<byte> sb = stackalloc byte[128];
        ReadAt(SuperblockOffset, sb);
        if (ReadUInt32LittleEndian(sb) != SuperblockMagic) throw new InvalidDataException("Invalid EROFS magic.");
        if (sb[12] is < 9 or > 16) throw new InvalidDataException("Invalid EROFS block size.");
        BlockSize = 1 << sb[12];
        int available = BlockSize > SuperblockOffset ? BlockSize - SuperblockOffset : BlockSize;
        if (128 + sb[13] * 16 > available) throw new InvalidDataException("Invalid EROFS superblock size.");
        if ((ReadUInt32LittleEndian(sb[8..]) & 1) != 0)
        {
            var rented = ArrayPool<byte>.Shared.Rent(available);
            try
            {
                var block = rented.AsSpan(0, available);
                ReadAt(SuperblockOffset, block);
                if (Checksum(block) != ReadUInt32LittleEndian(sb[4..])) throw new InvalidDataException("Invalid EROFS checksum.");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        _incompat = ReadUInt32LittleEndian(sb[80..]);
        if ((_incompat & ~0x1fu) != 0 || ((_incompat & 8) != 0 && ReadUInt16LittleEndian(sb[86..]) != 0) || sb[90] != 0)
        {
            throw new NotSupportedException($"Unsupported EROFS features (0x{_incompat:x}), extra devices or directory block size.");
        }
        TotalBlocks = ReadUInt32LittleEndian(sb[36..]);
        long bytes = (long)TotalBlocks * BlockSize;
        if (bytes > _length || bytes < SuperblockOffset + available) throw new InvalidDataException("Invalid EROFS image size.");
        _length = bytes;
        _metadata = (long)ReadUInt32LittleEndian(sb[40..]) * BlockSize;
        _sharedAttributes = (long)ReadUInt32LittleEndian(sb[44..]) * BlockSize;
        RootNodeId = ReadUInt16LittleEndian(sb[14..]);
        InodeCount = ReadUInt64LittleEndian(sb[16..]);
        if (_metadata >= bytes || InodeCount == 0 || InodeCount > (ulong)(bytes / SlotSize))
        {
            throw new InvalidDataException("Invalid EROFS inode table.");
        }
        BuildTime = Timestamp(ReadInt64LittleEndian(sb[24..]), ReadUInt32LittleEndian(sb[32..]));
        VolumeId = new Guid(sb[48..64], bigEndian: true);
        VolumeName = Decode(sb[64..80].TrimEnd((byte)0));
    }

    /// <summary>Filesystem block size in bytes.</summary>
    public int BlockSize { get; }
    /// <summary>Image size in filesystem blocks.</summary>
    public uint TotalBlocks { get; }
    /// <summary>Number of distinct inodes reported by the superblock.</summary>
    public ulong InodeCount { get; }
    /// <summary>Root directory node identifier.</summary>
    public ulong RootNodeId { get; }
    /// <summary>Filesystem creation timestamp.</summary>
    public DateTimeOffset BuildTime { get; }
    /// <summary>Filesystem label.</summary>
    public string VolumeName { get; }
    /// <summary>Filesystem UUID.</summary>
    public Guid VolumeId { get; }

    /// <summary>Advances the reader's cursor, starting with the root. File contents are read on demand.</summary>
    public bool TryGetNextEntry([NotNullWhen(true)] out ErofsEntry? entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _cursor ??= EnumerateEntries().GetEnumerator();
        entry = _cursor.MoveNext() ? _cursor.Current : null;
        return entry != null;
    }

    /// <summary>Enumerates the complete tree, parents before children, without following symbolic links.</summary>
    public IEnumerable<ErofsEntry> EnumerateEntries()
    {
        var root = ReadEntry(".", RootNodeId, 2);
        yield return root;
        var seen = new HashSet<ulong> { RootNodeId };
        var pending = new Queue<(ErofsEntry Entry, ulong Parent)>();
        pending.Enqueue((root, RootNodeId));
        while (pending.TryDequeue(out var directory))
        {
            foreach (var child in ReadDirectory(directory.Entry, directory.Parent))
            {
                if (child.FileKind == UnixFileKind.Directory)
                {
                    if (!seen.Add(child.NodeId) || (ulong)seen.Count > InodeCount) throw new InvalidDataException("Repeated EROFS directory inode.");
                    pending.Enqueue((child, directory.Entry.NodeId));
                }
                yield return child;
            }
        }
    }

    /// <summary>Looks up an absolute or relative image path without following symbolic links.</summary>
    public ErofsEntry GetEntry(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var entry = ReadEntry(".", RootNodeId, 2);
        foreach (var part in UnixPath.Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == ".." || entry.FileKind != UnixFileKind.Directory) throw new FileNotFoundException(path);
            entry = Lookup(entry, part) ?? throw new FileNotFoundException(path);
        }
        return entry;
    }

    private ErofsEntry? Lookup(ErofsEntry directory, string name)
    {
        if (Utf8.GetByteCount(name) > MaxNameLength) return null;
        Span<byte> key = stackalloc byte[MaxNameLength];
        key = key[..Utf8.GetBytes(name, key)];
        using var data = OpenData(directory);
        var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        try
        {
            // Compare UTF-8 bytes directly; an out-of-range key selects the next block to search.
            long first = 0, last = (data.Length - 1) / BlockSize;
            while (first <= last)
            {
                long middle = first + (last - first) / 2;
                data.Position = middle * BlockSize;
                var block = ReadDirectoryBlock(data, buffer, out int tableSize);
                int low = 0, high = tableSize / DirentSize - 1;
                while (low <= high)
                {
                    int i = low + (high - low) / 2;
                    var record = block[(i * DirentSize)..];
                    int order = key.SequenceCompareTo(DirectoryName(block, tableSize, i * DirentSize));
                    if (order < 0) high = i - 1;
                    else if (order > 0) low = i + 1;
                    else
                    {
                        string path = directory.Name == "." ? name : directory.Name + "/" + name;
                        return ReadEntry(path, ReadUInt64LittleEndian(record), record[10]);
                    }
                }
                if (low == 0) last = middle - 1;
                else if (low == tableSize / DirentSize) first = middle + 1;
                else break;
            }
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private ReadOnlySpan<byte> ReadDirectoryBlock(Stream data, byte[] buffer, out int tableSize)
    {
        int length = (int)Math.Min(BlockSize, data.Length - data.Position);
        if (length < DirentSize) throw new InvalidDataException("Truncated EROFS directory.");
        var block = buffer.AsSpan(0, length);
        data.ReadExactly(block);
        tableSize = ReadUInt16LittleEndian(block[8..]);
        if (tableSize < DirentSize || tableSize % DirentSize != 0 || tableSize >= length)
            throw new InvalidDataException("Invalid EROFS directory table.");
        return block;
    }

    private static ReadOnlySpan<byte> DirectoryName(ReadOnlySpan<byte> block, int tableSize, int index)
    {
        int start = ReadUInt16LittleEndian(block[(index + 8)..]);
        bool last = index + DirentSize == tableSize;
        int end = last ? block.Length : ReadUInt16LittleEndian(block[(index + DirentSize + 8)..]);
        if (start < tableSize || start >= end || end > block.Length) throw new InvalidDataException("Invalid EROFS directory offsets.");
        var bytes = block[start..end];
        if (last)
        {
            int zero = bytes.IndexOf((byte)0);
            if (zero >= 0)
            {
                if (bytes[zero..].ContainsAnyExcept((byte)0)) throw new InvalidDataException("Invalid directory padding.");
                bytes = bytes[..zero];
            }
        }
        if (bytes.Length is 0 or > MaxNameLength || bytes.ContainsAny((byte)0, (byte)'/'))
            throw new InvalidDataException("Invalid EROFS directory name.");
        return bytes;
    }

    private IEnumerable<ErofsEntry> ReadDirectory(ErofsEntry directory, ulong parent)
    {
        using var data = OpenData(directory);
        var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        var previous = ArrayPool<byte>.Shared.Rent(MaxNameLength);
        bool dot = false;
        bool dotDot = false;
        try
        {
            int previousLength = 0;
            while (data.Position < data.Length)
            {
                int length = ReadDirectoryBlock(data, buffer, out int tableSize).Length;
                for (int i = 0; i < tableSize; i += DirentSize)
                {
                    ulong nid = ReadUInt64LittleEndian(buffer.AsSpan(i));
                    byte type = buffer[i + 10];
                    var bytes = DirectoryName(buffer.AsSpan(0, length), tableSize, i);
                    if (previous.AsSpan(0, previousLength).SequenceCompareTo(bytes) >= 0)
                        throw new InvalidDataException("Unsorted EROFS directory name.");
                    bytes.CopyTo(previous);
                    previousLength = bytes.Length;
                    if (bytes.SequenceEqual("."u8))
                    {
                        if (dot || nid != directory.NodeId || type is not (0 or 2)) throw new InvalidDataException("Invalid EROFS '.' entry.");
                        dot = true;
                        continue;
                    }
                    if (bytes.SequenceEqual(".."u8))
                    {
                        if (dotDot || nid != parent || type is not (0 or 2)) throw new InvalidDataException("Invalid EROFS '..' entry.");
                        dotDot = true;
                        continue;
                    }
                    string name = Decode(bytes);
                    string path = directory.Name == "." ? name : directory.Name + "/" + name;
                    yield return ReadEntry(path, nid, type);
                }
            }
            if (!dot || !dotDot) throw new InvalidDataException("Missing EROFS directory links.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(previous);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private ErofsEntry ReadEntry(string path, ulong nid, byte type)
    {
        if (nid >= (ulong)((_length - _metadata) / SlotSize)) throw new InvalidDataException("Invalid EROFS node ID.");
        long offset = _metadata + (long)nid * SlotSize;
        Span<byte> inode = stackalloc byte[64];
        ReadAt(offset, inode[..32]);
        int format = ReadUInt16LittleEndian(inode);
        bool extended = (format & 1) != 0;
        int layout = (format >> 1) & 7;
        if (format > 15 || layout > 4) throw new NotSupportedException($"Unsupported EROFS inode format {format}.");
        if (extended) ReadAt(offset + 32, inode[32..]);
        ushort mode = ReadUInt16LittleEndian(inode[4..]);
        var kind = FileKind(mode);
        if (type != 0 && FileType(kind).Type != type) throw new InvalidDataException("EROFS directory and inode types disagree.");
        uint links = extended ? ReadUInt32LittleEndian(inode[44..]) : ReadUInt16LittleEndian(inode[6..]);
        long size = extended ? ReadInt64LittleEndian(inode[8..]) : ReadUInt32LittleEndian(inode[8..]);
        if (size < 0 || links == 0 || (kind == UnixFileKind.Directory && size == 0) ||
            (kind is not (UnixFileKind.RegularFile or UnixFileKind.Directory or UnixFileKind.SymbolicLink) && size != 0))
            throw new InvalidDataException("Invalid EROFS size or link count.");
        uint address = ReadUInt32LittleEndian(inode[16..]);
        long attributes = offset + (extended ? 64 : 32);
        int count = ReadUInt16LittleEndian(inode[2..]);
        int attributeSize = count == 0 ? 0 : 8 + count * 4;
        var entry = new ErofsEntry(this, path, nid)
        {
            FileKind = kind,
            Mode = (UnixFileMode)(mode & 0xfff),
            Length = size,
            Address = address,
            Layout = layout,
            MetadataEnd = attributes + attributeSize,
            Device = kind is UnixFileKind.CharacterSpecialDevice or UnixFileKind.BlockSpecialDevice ? DecodeDevice(address) : default,
            InodeNumber = ReadUInt32LittleEndian(inode[20..]),
            Uid = extended ? ReadUInt32LittleEndian(inode[24..]) : ReadUInt16LittleEndian(inode[24..]),
            Gid = extended ? ReadUInt32LittleEndian(inode[28..]) : ReadUInt16LittleEndian(inode[26..]),
            HardLinkCount = links,
            ModificationTime = extended ? Timestamp(ReadInt64LittleEndian(inode[32..]), ReadUInt32LittleEndian(inode[40..]))
                : BuildTime,
            ExtendedAttributes = ReadAttributes(attributes, attributeSize)
        };

        if (layout is 0 or 2)
        {
            int tail = layout == 2 ? (int)(size % BlockSize) : 0;
            if (layout == 2 && (tail == 0 || entry.MetadataEnd % BlockSize + tail > BlockSize || entry.MetadataEnd + tail > _length))
                throw new InvalidDataException("Invalid EROFS inline data.");
            if (size > tail && (long)address * BlockSize > _length - (size - tail))
                throw new InvalidDataException("Invalid EROFS data extent.");
        }
        if (kind == UnixFileKind.SymbolicLink)
        {
            if (size is <= 0 or > 65535) throw new InvalidDataException("Invalid EROFS symlink size.");
            using var stream = OpenData(entry);
            var bytes = new byte[size];
            stream.ReadExactly(bytes);
            if (bytes.AsSpan().Contains((byte)0)) throw new InvalidDataException("Invalid symbolic link target.");
            entry.LinkName = Decode(bytes);
        }
        return entry;
    }

    private IReadOnlyDictionary<string, byte[]> ReadAttributes(long offset, int size)
    {
        if (size == 0) return System.Collections.ObjectModel.ReadOnlyDictionary<string, byte[]>.Empty;
        var attributes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var rented = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var body = rented.AsSpan(0, size);
            ReadAt(offset, body);
            int start = 12 + body[4] * 4;
            if (start > size) throw new InvalidDataException("Invalid EROFS shared attribute table.");
            for (int i = start; i < size;)
            {
                i += ErofsAttributes.Decode(body[i..], attributes);
            }
            Span<byte> header = stackalloc byte[4];
            for (int i = 12; i < start; i += 4)
            {
                long address = _sharedAttributes + 4L * ReadUInt32LittleEndian(body[i..]);
                ReadAt(address, header);
                var attribute = new byte[4 + header[0] + ReadUInt16LittleEndian(header[2..])];
                ReadAt(address, attribute);
                ErofsAttributes.Decode(attribute, attributes);
            }
            return attributes;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal Stream OpenData(ErofsEntry entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (entry.Layout is 1 or 3)
        {
            return ErofsCompression.Open(_image, _origin, _length, BlockSize, entry.MetadataEnd, entry.Length, entry.Layout, _incompat);
        }
        if (entry.Layout == 4)
        {
            if ((_incompat & 4) == 0 || entry.Address > 63)
                throw new NotSupportedException("Unsupported EROFS chunk format.");
            long size = (long)BlockSize << ((int)entry.Address & 31);
            int stride = (entry.Address & 32) == 0 ? 4 : 8;
            long map = (entry.MetadataEnd + stride - 1) & -stride;
            if (entry.Length > 0 && (entry.Length - 1) / size + 1 > (_length - map) / stride)
                throw new InvalidDataException("Truncated EROFS chunk map.");
        }
        return new DataStream(this, entry);
    }

    private void ReadAt(long offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset < 0 || offset > _length - destination.Length) throw new InvalidDataException("Read outside the EROFS image.");
        if (_image.Position != _origin + offset) _image.Position = _origin + offset;
        _image.ReadExactly(destination);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _cursor?.Dispose();
        _disposed = true;
        if (!_leaveOpen) _image.Dispose();
    }
}
