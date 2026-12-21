// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.IO.Compression;
using System.Numerics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace XenoAtom.UnixTools.Erofs;

// Full and compact EROFS indexes map logical file offsets to compressed extents.
internal static class ErofsCompression
{
    private const int Plain = 0;
    private const int Head1 = 1;
    private const int NonHead = 2;
    private const int Head2 = 3;
    private const int BigHead1 = 2;
    private const int BigHead2 = 4;
    private const int Compact2Byte = 1;
    private const int Inline = 8;
    private const int Interlaced = 16;
    private const int BlockCountFlag = 1 << 11;
    private const int MaxEncodedSize = 1024 * 1024;
    private const int MaxDecodedSize = 12 * 1024 * 1024;

    internal static Stream Open(Stream image, long origin, long imageLength, int blockSize, long metadataEnd, long fileSize, int layout, uint incompat)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!image.CanRead || !image.CanSeek)
        {
            throw new ArgumentException("Reading compressed EROFS files requires a readable, seekable image.", nameof(image));
        }
        if (origin < 0 || imageLength < 0 || origin > image.Length - imageLength ||
            metadataEnd < 0 || metadataEnd > imageLength || fileSize < 0 ||
            blockSize is < 512 or > 65536 || !BitOperations.IsPow2(blockSize))
        {
            throw new InvalidDataException("Invalid EROFS image bounds, file size or block size.");
        }
        if (layout is not (1 or 3))
        {
            throw new NotSupportedException($"Unsupported compressed EROFS layout {layout}.");
        }
        return fileSize == 0 ? new MemoryStream([], writable: false) :
            new CompressedStream(image, origin, imageLength, blockSize, metadataEnd, fileSize, layout == 3, incompat);
    }

    private sealed class CompressedStream : Stream
    {
        private readonly Stream _image;
        private readonly long _origin;
        private readonly long _imageLength;
        private readonly int _blockSize;
        private readonly bool _compact;
        private readonly bool _zeroPadding;
        private readonly bool _interlaced;
        private readonly int _bigFlags;
        private readonly int _algorithms;
        private readonly int _offsetBits;
        private readonly long _indexStart;
        private readonly long _indexCount;
        private readonly long _initial4;
        private readonly long _count2;
        private readonly long _inlineStart;
        private readonly int _inlineSize;
        private readonly byte[] _pack = new byte[32];
        private long _packStart = -1;
        private byte[] _encoded = [];
        private byte[] _decoded = [];
        private long _decodedStart;
        private int _decodedLength;
        private long _position;
        private bool _disposed;

        internal CompressedStream(Stream image, long origin, long imageLength, int blockSize, long metadataEnd, long fileSize, bool compact, uint incompat)
        {
            _image = image;
            _origin = origin;
            _imageLength = imageLength;
            _blockSize = blockSize;
            _compact = compact;
            _zeroPadding = (incompat & 1) != 0;
            Length = fileSize;

            // Both layouts align the map header to 8 bytes. Full indexes have 8 more reserved bytes.
            var headerStart = (metadataEnd + 7) & ~7L;
            Span<byte> header = stackalloc byte[8];
            ReadAt(headerStart, header);
            var flags = ReadUInt16LittleEndian(header[4..]);
            if (header[7] != 0 || (flags & ~(Compact2Byte | BigHead1 | BigHead2 | Inline | Interlaced)) != 0 ||
                (!compact && (flags & Compact2Byte) != 0))
            {
                throw new NotSupportedException("Unsupported EROFS fragment, extent map, logical cluster size or compression flags.");
            }
            _algorithms = header[6];
            if ((_algorithms & 15) is not (0 or 2 or 3) || (_algorithms >> 4) is not (0 or 2 or 3))
            {
                throw new NotSupportedException($"Unsupported EROFS compression algorithms 0x{_algorithms:x2}.");
            }
            _bigFlags = flags & (BigHead1 | BigHead2);
            if (_bigFlags != 0 && ((incompat & 2) == 0 || (compact && _bigFlags != (BigHead1 | BigHead2))))
            {
                throw new InvalidDataException("Inconsistent EROFS big physical cluster flags.");
            }
            _interlaced = (flags & Interlaced) != 0;
            _indexStart = headerStart + (compact ? 8 : 16);
            _indexCount = (fileSize - 1) / blockSize + 1;
            _offsetBits = Math.Max(12, BitOperations.Log2((uint)blockSize));
            if (compact)
            {
                var packed2 = (flags & Compact2Byte) != 0;
                if (_offsetBits > (packed2 ? 12 : 14))
                {
                    throw new NotSupportedException("EROFS block size is too large for this compact index.");
                }
                // 4-byte pairs up to a 32-byte boundary, then groups of sixteen
                // 2-byte indexes, then 4-byte pairs (including a possible spare slot).
                if (packed2)
                {
                    _initial4 = Math.Min(_indexCount, (-_indexStart & 31) / 4);
                    _count2 = (_indexCount - _initial4) & ~15L;
                }
                _inlineStart = _indexStart + ((_indexCount + 1) & ~1L) * 4 - _count2 * 2;
            }
            else
            {
                _inlineStart = _indexStart + _indexCount * 8;
            }
            if ((flags & Inline) != 0)
            {
                _inlineSize = ReadUInt16LittleEndian(header[2..]);
                if (_inlineSize == 0 || _inlineSize > blockSize - _inlineStart % blockSize)
                {
                    throw new InvalidDataException("Invalid EROFS inline cluster size.");
                }
            }
            if (_indexStart < 0 || _inlineStart < _indexStart || _inlineStart > imageLength - _inlineSize)
            {
                throw new InvalidDataException("EROFS compression indexes exceed the image.");
            }
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length { get; }

        public override long Position
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _position;
            }
            set
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _position = value;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var start = origin switch
            {
                SeekOrigin.Begin => 0,
                SeekOrigin.Current => _position,
                SeekOrigin.End => Length,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (offset < -start || offset > long.MaxValue - start)
            {
                throw new IOException("Invalid EROFS file position.");
            }
            return _position = start + offset;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var read = 0;
            while (!buffer.IsEmpty && _position < Length)
            {
                if (_position < _decodedStart || _position - _decodedStart >= _decodedLength)
                {
                    LoadExtent();
                }
                var offset = (int)(_position - _decodedStart);
                var count = Math.Min(buffer.Length, _decodedLength - offset);
                _decoded.AsSpan(offset, count).CopyTo(buffer);
                buffer = buffer[count..];
                _position += count;
                read += count;
            }
            return read;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;
            if (_encoded.Length != 0) ArrayPool<byte>.Shared.Return(_encoded);
            if (_decoded.Length != 0) ArrayPool<byte>.Shared.Return(_decoded);
            _encoded = _decoded = [];
            base.Dispose(disposing);
        }

        private void ReadAt(long offset, Span<byte> buffer)
        {
            if (offset < 0 || offset > _imageLength - buffer.Length)
            {
                throw new InvalidDataException("EROFS compression data exceeds the image.");
            }
            lock (_image)
            {
                var saved = _image.Position;
                try
                {
                    _image.Position = _origin + offset;
                    _image.ReadExactly(buffer);
                }
                finally
                {
                    _image.Position = saved;
                }
            }
        }

        private readonly record struct Index(int Type, int Offset, long Block, int BlockCount = 0);

        private Index ReadIndex(long cluster)
        {
            int type, value;
            long block;
            if (!_compact)
            {
                Span<byte> entry = stackalloc byte[8];
                ReadAt(_indexStart + cluster * 8, entry);
                type = ReadUInt16LittleEndian(entry);
                if (type > Head2)
                {
                    throw new NotSupportedException("Unsupported EROFS full index flags (e.g. partial references).");
                }
                value = ReadUInt16LittleEndian(entry[(type == NonHead ? 4 : 2)..]);
                block = ReadUInt32LittleEndian(entry[4..]);
            }
            else
            {
                var relative = cluster - _initial4;
                var packed2 = relative >= 0 && relative < _count2;
                var start = packed2
                    ? _indexStart + _initial4 * 4 + (relative & ~15L) * 2
                    : _indexStart + (cluster & ~1L) * 4 - (relative < 0 ? 0 : _count2 * 2);
                var pack = _pack.AsSpan(0, packed2 ? 32 : 8);
                if (_packStart != start)
                {
                    _packStart = -1;
                    ReadAt(start, pack);
                    _packStart = start;
                }

                // A pack ends with one shared physical block base. Old packs
                // pre-increment it for each head. Big packs start at the first
                // head, and the next non-head can replace its implicit size of 1.
                block = ReadUInt32LittleEndian(pack[^4..]);
                if (_bigFlags == 0)
                {
                    block++;
                }
                var slot = packed2 ? (int)(relative & 15) : (int)(cluster & 1);
                for (var i = 0; ; i++)
                {
                    var bit = i * (packed2 ? 14 : 16);
                    var bits = ReadUInt32LittleEndian(pack[(bit / 8)..]) >> (bit % 8);
                    type = (int)(bits >> _offsetBits) & 3;
                    value = (int)bits & ((1 << _offsetBits) - 1);
                    if (i == slot)
                    {
                        break;
                    }
                    if (type != NonHead)
                    {
                        block++;
                    }
                    else if ((value & BlockCountFlag) != 0)
                    {
                        block += (value & ~BlockCountFlag) - (i == 0 ? 0 : 1);
                    }
                }
            }

            if (type == NonHead)
            {
                var count = (value & BlockCountFlag) != 0 ? value & ~BlockCountFlag : 0;
                if (value is 0 or BlockCountFlag || (count != 0 && (_bigFlags == 0 || count > MaxEncodedSize / _blockSize)))
                {
                    throw new InvalidDataException("Invalid EROFS non-head index.");
                }
                return new Index(type, 0, 0, count);
            }
            if (value >= _blockSize || value > Length - cluster * _blockSize || block > uint.MaxValue)
            {
                throw new InvalidDataException("Invalid EROFS cluster offset or address.");
            }
            return new Index(type, value, block);
        }

        private void LoadExtent()
        {
            // A head can start part-way through a logical block. Walk to the
            // bounding heads rather than depending on the direction of packed
            // deltas (the last slot of a pack stores a forward delta).
            var cluster = _position / _blockSize;
            var head = ReadIndex(cluster);
            while (head.Type == NonHead || cluster * _blockSize + head.Offset > _position)
            {
                if (cluster == 0 || _position - cluster * _blockSize >= MaxDecodedSize)
                {
                    throw new InvalidDataException("Missing EROFS extent head.");
                }
                head = ReadIndex(--cluster);
            }
            var start = cluster * _blockSize + head.Offset;
            var end = Length;
            var blocks = 1;
            for (var i = cluster + 1; i < _indexCount; i++)
            {
                if (i * _blockSize - start > MaxDecodedSize)
                {
                    throw new InvalidDataException("EROFS extent is too large.");
                }
                var next = ReadIndex(i);
                if (next.Type != NonHead)
                {
                    end = i * _blockSize + next.Offset;
                    break;
                }
                if (i == cluster + 1 && (_bigFlags & (head.Type == Head2 ? BigHead2 : BigHead1)) != 0)
                {
                    blocks = next.BlockCount;
                }
                else if (next.BlockCount != 0)
                {
                    throw new InvalidDataException("Misplaced EROFS physical block count.");
                }
            }

            if (blocks == 0 || end - start > MaxDecodedSize || end <= _position)
            {
                throw new InvalidDataException("Invalid EROFS extent size.");
            }
            var inline = end == Length && _inlineSize != 0;
            var size = inline ? _inlineSize : blocks * _blockSize;
            if (_encoded.Length < size)
            {
                Resize(ref _encoded, size);
            }
            ReadAt(inline ? _inlineStart : head.Block * _blockSize, _encoded.AsSpan(0, size));

            _decodedLength = 0;
            var length = (int)(end - start);
            if (_decoded.Length < length)
            {
                Resize(ref _decoded, length);
            }
            Decode(head, size, _decoded.AsSpan(0, length));
            _decodedStart = start;
            _decodedLength = length;
        }

        private static void Resize(ref byte[] buffer, int size)
        {
            var next = ArrayPool<byte>.Shared.Rent(size);
            if (buffer.Length != 0) ArrayPool<byte>.Shared.Return(buffer);
            buffer = next;
        }

        private void Decode(Index head, int size, Span<byte> output)
        {
            if (head.Type == Plain)
            {
                if (output.Length > size || (_interlaced && size != _blockSize))
                {
                    throw new InvalidDataException("Invalid plain EROFS cluster size.");
                }
                var offset = _interlaced ? head.Offset : 0;
                var first = Math.Min(output.Length, size - offset);
                _encoded.AsSpan(offset, first).CopyTo(output);
                _encoded.AsSpan(0, output.Length - first).CopyTo(output[first..]);
                return;
            }

            var algorithm = head.Type == Head1 ? _algorithms & 15 : _algorithms >> 4;
            var skip = _zeroPadding || algorithm != 0 ? _encoded.AsSpan(0, size).IndexOfAnyExcept((byte)0) : 0;
            if (skip < 0 || skip >= _blockSize)
            {
                throw new InvalidDataException("Invalid EROFS compression padding.");
            }
            if (algorithm == 0)
            {
                DecodeLz4(_encoded.AsSpan(skip, size - skip), output, _zeroPadding);
                return;
            }

            var input = _encoded.AsSpan(skip, size - skip);
            bool success = algorithm == 2
                ? DeflateDecoder.TryDecompress(input, output, out int written)
                : ZstandardDecoder.TryDecompress(input, output, out written);
            if (!success || written != output.Length)
            {
                throw new InvalidDataException("Incorrect EROFS compressed extent or output length.");
            }
        }
    }

    // Raw LZ4 block, not a frame. Without 0padding the last literal run is
    // followed by unused bytes, so the mapped output length determines EOF.
    private static void DecodeLz4(ReadOnlySpan<byte> input, Span<byte> output, bool zeroPadding)
    {
        var written = 0;
        while (!input.IsEmpty)
        {
            var token = input[0];
            input = input[1..];
            var literals = ReadLength(ref input, token >> 4);
            if (literals > input.Length || literals > output.Length - written)
            {
                throw new InvalidDataException("Invalid EROFS LZ4 literal length.");
            }
            input[..literals].CopyTo(output[written..]);
            written += literals;
            input = input[literals..];
            if (written == output.Length && (!zeroPadding || input.IsEmpty))
            {
                return;
            }
            if (input.Length < 2)
            {
                break;
            }
            var distance = ReadUInt16LittleEndian(input);
            input = input[2..];
            var match = 4 + ReadLength(ref input, token & 15);
            if (distance == 0 || distance > written || match > output.Length - written)
            {
                throw new InvalidDataException("Invalid EROFS LZ4 match.");
            }
            // Overlapping matches can refer to bytes produced by this match.
            var source = written - distance;
            while (match > 0)
            {
                var chunk = Math.Min(written - source, match);
                output.Slice(source, chunk).CopyTo(output[written..]);
                written += chunk;
                match -= chunk;
            }
        }
        throw new InvalidDataException("Truncated EROFS LZ4 block.");

        static int ReadLength(ref ReadOnlySpan<byte> input, int length)
        {
            if (length == 15)
            {
                byte extra;
                do
                {
                    if (input.IsEmpty)
                    {
                        throw new InvalidDataException("Truncated EROFS LZ4 length.");
                    }
                    extra = input[0];
                    input = input[1..];
                    length += extra;
                } while (extra == 255);
            }
            return length;
        }
    }
}