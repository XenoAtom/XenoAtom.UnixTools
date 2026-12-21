// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
using static XenoAtom.UnixTools.Erofs.ErofsFormat;
using static XenoAtom.UnixTools.Erofs.ErofsImageBuilder;

namespace XenoAtom.UnixTools.Erofs;

/// <summary>Writes one EROFS image sequentially, including to a non-seekable destination.</summary>
public sealed partial class ErofsWriter : IDisposable
{
    private readonly Stream _output;
    private readonly ErofsBuildOptions _options;
    private readonly bool _leaveOpen;
    private bool _written;
    private bool _disposed;

    /// <summary>Creates a writer at the current stream position.</summary>
    public ErofsWriter(Stream stream, bool leaveOpen = false) : this(stream, null, leaveOpen) { }

    /// <summary>Creates a writer with the specified image options.</summary>
    public ErofsWriter(Stream stream, ErofsBuildOptions? options, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite) throw new ArgumentException("Expected a writable stream.", nameof(stream));
        _output = stream;
        _options = options ?? new();
        _leaveOpen = leaveOpen;
    }

    /// <summary>Builds a complete image rooted at the specified directory. The writer cannot be reused.</summary>
    public ErofsBuildResult Write(UnixDirectory root)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(root);
        root.VerifyAttached();
        if (_written) throw new InvalidOperationException("An EROFS writer can only write one image.");
        _written = true;
        if (_options.VolumeName is null || _options.VolumeName.Contains('\0') || Utf8.GetByteCount(_options.VolumeName) > 16)
        {
            throw new ArgumentException("The EROFS volume name must fit in 16 UTF-8 bytes.", nameof(ErofsBuildOptions.VolumeName));
        }

        if (!Enum.IsDefined(_options.Compression)) throw new ArgumentOutOfRangeException(nameof(ErofsBuildOptions.Compression));
        var nodes = CollectNodes(root);
        try
        {
            // Reserve metadata in 32-byte slots. A packed tail must not cross a block boundary.
            long offset = 0;
            foreach (var node in nodes)
            {
                node.Prepare();
                node.Nid = (ulong)(offset / SlotSize);
                offset += 64 + node.Attributes.Length;
                if (_options.Compression != ErofsCompressionKind.None && node.Entry is UnixFile && node.Size > BlockSize)
                {
                    node.Compressed = Compress(node, _options.Compression);
                }
                if (node.Compressed != null)
                {
                    offset = AlignMap(offset) + 16 + 8 * ((node.Size - 1) / BlockSize + 1);
                }
                int tail = node.Compressed == null ? (int)(node.Size % BlockSize) : 0;
                if (_options.InlineData && tail != 0 && (offset % BlockSize) + tail <= BlockSize)
                {
                    node.Tail = tail;
                    offset += tail;
                }
                offset = (offset + SlotSize - 1) & -SlotSize;
            }

            uint nextBlock = checked(1 + (uint)((offset + BlockSize - 1) / BlockSize));
            foreach (var node in nodes)
            {
                if (node.Entry is UnixDeviceFile device)
                {
                    node.Address = EncodeDevice(device.Device);
                }
                else if (node.Compressed != null)
                {
                    node.Address = nextBlock;
                    nextBlock = checked(nextBlock + (uint)node.Compressed.Count);
                }
                else if (node.Size > node.Tail)
                {
                    node.Address = nextBlock;
                    nextBlock = checked(nextBlock + (uint)((node.Size - node.Tail + BlockSize - 1) / BlockSize));
                }
                else
                {
                    node.Address = uint.MaxValue;
                }
            }

            WriteSuperblock(nodes.Count, nextBlock, _options.NormalizedTimestamp ?? root.LastModifiedTime, nodes.Exists(n => n.Compressed != null));
            WriteNodes(nodes);
            return new(nextBlock, (long)nextBlock * BlockSize, nodes.Count,
                nodes.Count(n => n.Entry is UnixFile), nodes.Count(n => n.Entry is UnixDirectory),
                nodes.Count(n => n.Entry is UnixSymbolicLink));
        }
        finally
        {
            foreach (var node in nodes) node.OwnedStream?.Dispose();
        }
    }

    private static List<Node> CollectNodes(UnixDirectory root)
    {
        var first = new Node(root);
        var nodes = new List<Node> { first };
        var seen = new Dictionary<UnixInode, Node> { [root.Inode] = first };
        var queue = new Queue<(UnixDirectory Directory, Node Self, Node Parent)>();
        queue.Enqueue((root, first, first));
        while (queue.TryDequeue(out var item))
        {
            var entries = new List<Dirent>(item.Directory.Entries.Count + 2)
            {
                new(Dot, item.Self),
                new(DotDot, item.Parent)
            };
            foreach (var child in item.Directory.Entries)
            {
                var name = Utf8.GetBytes(child.Name);
                if (name.Length is 0 or > MaxNameLength || child.Name is "." or ".." || child.Name.AsSpan().ContainsAny('/', '\0'))
                {
                    throw new InvalidDataException($"Invalid EROFS directory name '{child.Name}'.");
                }

                if (!seen.TryGetValue(child.Inode, out var node))
                {
                    node = new Node(child);
                    seen.Add(child.Inode, node);
                    nodes.Add(node);
                    if (child is UnixDirectory directory)
                    {
                        queue.Enqueue((directory, node, item.Self));
                        item.Self.Links++;
                    }
                }
                else
                {
                    if (child is UnixDirectory) throw new InvalidDataException("EROFS does not allow directory hard links.");
                    node.Links++;
                }
                entries.Add(new(name, node));
            }
            // Linux uses bytewise binary search, including for names sorting before ".".
            entries.Sort(static (a, b) => a.Name.AsSpan().SequenceCompareTo(b.Name));
            item.Self.Directory = entries;
        }
        return nodes;
    }

    private void WriteSuperblock(int count, uint blocks, DateTimeOffset timestamp, bool compressed)
    {
        Span<byte> block = stackalloc byte[BlockSize];
        block.Clear();
        var sb = block[SuperblockOffset..];
        WriteUInt32LittleEndian(sb, SuperblockMagic);
        WriteUInt32LittleEndian(sb[8..], _options.Checksum ? 3u : 2u); // mtime + optional CRC
        sb[12] = BlockSizeBits;
        WriteUInt64LittleEndian(sb[16..], (ulong)count);
        WriteTimestamp(sb[24..], timestamp);
        WriteUInt32LittleEndian(sb[36..], blocks);
        WriteUInt32LittleEndian(sb[40..], 1); // inode table starts at block 1, root NID 0
        Utf8.GetBytes(_options.VolumeName, sb[64..80]);
        if (_options.VolumeId is { } uuid)
        {
            uuid.TryWriteBytes(sb[48..64], bigEndian: true, out _);
        }
        else
        {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(sb[..80], digest);
            digest[..16].CopyTo(sb[48..64]);
        }
        if (compressed)
        {
            WriteUInt32LittleEndian(sb[80..], 3); // zero padding and compression config records
            WriteUInt16LittleEndian(sb[84..], (ushort)(1 << Algorithm));
            WriteUInt16LittleEndian(sb[128..], 6);
            if (_options.Compression == ErofsCompressionKind.Zstandard) sb[131] = 6; // 64 KiB window log minus 10
            else sb[130] = 15; // 32 KiB DEFLATE window
        }
        if (_options.Checksum) WriteUInt32LittleEndian(sb[4..], Checksum(sb));
        _output.Write(block);
    }

    private void WriteNodes(List<Node> nodes)
    {
        Span<byte> inode = stackalloc byte[64];
        Span<byte> padding = stackalloc byte[BlockSize];
        padding.Clear();
        long offset = 0;
        uint number = 0;
        foreach (var node in nodes)
        {
            var entry = node.Entry;
            inode.Clear();
            // Extended inode with full compression indexes, inline tail or flat plain data.
            WriteUInt16LittleEndian(inode, (ushort)(node.Compressed != null ? 3 : node.Tail > 0 ? 5 : 1));
            if (node.Attributes.Length > 0) WriteUInt16LittleEndian(inode[2..], (ushort)((node.Attributes.Length - 8) / 4));
            WriteUInt16LittleEndian(inode[4..], (ushort)(FileType(entry.FileKind).Mode | ((int)entry.Mode & 0xfff)));
            WriteInt64LittleEndian(inode[8..], node.Size);
            WriteUInt32LittleEndian(inode[16..], node.Compressed != null ? (uint)node.Compressed.Count : node.Address);
            WriteUInt32LittleEndian(inode[20..], ++number);
            if (!_options.NormalizeOwnershipToRoot)
            {
                WriteUInt32LittleEndian(inode[24..], entry.Uid);
                WriteUInt32LittleEndian(inode[28..], entry.Gid);
            }
            WriteTimestamp(inode[32..], _options.NormalizedTimestamp ?? entry.LastModifiedTime);
            WriteUInt32LittleEndian(inode[44..], node.Links);
            _output.Write(inode);
            _output.Write(node.Attributes);
            if (node.Tail > 0) node.CopyTo(_output, node.Size - node.Tail, node.Tail);
            offset += inode.Length + node.Attributes.Length + node.Tail;
            if (node.Compressed != null)
            {
                _output.Write(padding[..(int)(AlignMap(offset) - offset)]);
                offset = AlignMap(offset) + WriteMap(node);
            }
            int pad = (int)(-offset & (SlotSize - 1));
            _output.Write(padding[..pad]);
            offset += pad;
        }
        _output.Write(padding[..(int)(-offset & (BlockSize - 1))]);

        foreach (var node in nodes)
        {
            if (node.Compressed != null)
            {
                WriteCompressedData(node, padding);
                continue;
            }
            long length = node.Size - node.Tail;
            if (length == 0) continue;
            node.CopyTo(_output, 0, length);
            _output.Write(padding[..(int)(-length & (BlockSize - 1))]);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_leaveOpen) _output.Dispose();
    }

    private static readonly byte[] Dot = "."u8.ToArray();
    private static readonly byte[] DotDot = ".."u8.ToArray();

    private readonly record struct Dirent(byte[] Name, Node Node);

    private sealed class Node(UnixFileSystemEntry entry)
    {
        public readonly UnixFileSystemEntry Entry = entry;
        public uint Links = entry is UnixDirectory ? 2u : 1u;
        public ulong Nid;
        public long Size;
        public uint Address;
        public int Tail;
        public byte[] Attributes = [];
        public List<Dirent>? Directory;
        public List<Extent>? Compressed;
        public Stream? OwnedStream;
        private byte[]? _bytes;
        private Stream? _stream;
        private long _start;

        public void Prepare()
        {
            Attributes = ErofsAttributes.Encode(Entry.Inode);
            if (Directory != null)
            {
                Size = PackDirectory(null, 0, 0);
                return;
            }

            if (Entry is UnixSymbolicLink link)
            {
                _bytes = Utf8.GetBytes(link.Target);
                if (_bytes.Length is 0 or >= BlockSize || link.Target.Contains('\0')) throw new InvalidDataException("Invalid EROFS symlink target.");
            }
            else if (Entry is UnixFile file)
            {
                // Evaluate factories once, even though layout precedes the payload pass.
                switch (file.Content.Data)
                {
                    case byte[] bytes: _bytes = bytes; break;
                    case string text: _bytes = Utf8.GetBytes(text); break;
                    case Func<byte[]> bytes: _bytes = bytes(); break;
                    case Func<string> text: _bytes = Utf8.GetBytes(text()); break;
                    case Stream stream: _stream = stream; break;
                    case Func<Stream> open:
                        _stream = OwnedStream = open();
                        if (_stream.CanSeek) _start = _stream.Position;
                        break;
                }
                if (_stream is { CanSeek: false })
                {
                    var copy = new MemoryStream();
                    _stream.CopyTo(copy);
                    OwnedStream?.Dispose();
                    _stream = OwnedStream = copy;
                }
            }
            Size = _bytes?.LongLength ?? _stream?.Length - _start ?? 0;
            if (Size < 0) throw new InvalidDataException("Stream starts past its end.");
        }

        public void ReadAt(long offset, Span<byte> bytes)
        {
            if (_bytes != null)
            {
                _bytes.AsSpan((int)offset, bytes.Length).CopyTo(bytes);
                return;
            }
            var stream = _stream!;
            long position = stream.Position;
            try
            {
                stream.Position = _start + offset;
                stream.ReadExactly(bytes);
            }
            finally
            {
                stream.Position = position;
            }
        }

        public void CopyTo(Stream output, long start, long length)
        {
            if (Directory != null)
            {
                PackDirectory(output, start, length);
                return;
            }
            if (_bytes != null)
            {
                output.Write(_bytes.AsSpan((int)start, (int)length));
                return;
            }

            var stream = _stream!;
            long position = stream.Position;
            try
            {
                stream.Position = _start + start;
                using var slice = new SeekableSubReadStream(stream, stream.Position, length);
                slice.CopyTo(output);
                if (slice.Position != length) throw new EndOfStreamException("File shortened while writing EROFS data.");
            }
            finally
            {
                stream.Position = position;
            }
        }

        // First pass measures; the second fills in NIDs once metadata offsets are known.
        private int PackDirectory(Stream? output, long from, long length)
        {
            Span<byte> destination = stackalloc byte[BlockSize];
            var entries = Directory!;
            int cursor = 0;
            int end = 0;
            while (cursor < entries.Count)
            {
                int start = cursor;
                int used = 0;
                while (cursor < entries.Count && used + DirentSize + entries[cursor].Name.Length <= BlockSize)
                {
                    used += DirentSize + entries[cursor++].Name.Length;
                }

                int block = checked((end + BlockSize - 1) & -BlockSize);
                end = checked(block + used);
                if (output == null || block < from || block >= from + length) continue;
                destination.Clear();
                int offset = (cursor - start) * DirentSize;
                for (int i = start; i < cursor; i++)
                {
                    var item = entries[i];
                    var header = destination[((i - start) * DirentSize)..];
                    WriteUInt64LittleEndian(header, item.Node.Nid);
                    WriteUInt16LittleEndian(header[8..], (ushort)offset);
                    header[10] = FileType(item.Node.Entry.FileKind).Type;
                    item.Name.CopyTo(destination[offset..]);
                    offset += item.Name.Length;
                }
                output.Write(destination[..(int)Math.Min(BlockSize, from + length - block)]);
            }
            return end;
        }
    }
}
