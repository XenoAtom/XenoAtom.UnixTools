// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using static System.Buffers.Binary.BinaryPrimitives;

namespace XenoAtom.UnixTools.Erofs;

public sealed partial class ErofsReader
{
    // One logical stream can span a contiguous range and a packed tail, or a sparse chunk map.
    private sealed class DataStream(ErofsReader reader, ErofsEntry entry) : Stream
    {
        private long _position;
        private bool _disposed;

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => entry.Length;
        public override long Position
        {
            get => _position;
            set
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _position = value;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long start = origin switch
            {
                SeekOrigin.Begin => 0,
                SeekOrigin.Current => _position,
                SeekOrigin.End => Length,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (offset < -start || offset > long.MaxValue - start) throw new IOException("Invalid EROFS file position.");
            return Position = start + offset;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_position >= Length) return 0;
            int size = (int)Math.Min(buffer.Length, Length - _position);
            buffer = buffer[..size];
            while (!buffer.IsEmpty)
            {
                int count = buffer.Length;
                long address;
                if (entry.Layout == 4)
                {
                    address = MapChunk(ref count);
                }
                else
                {
                    long plain = entry.Layout == 2 ? Length - Length % reader.BlockSize : Length;
                    if (_position < plain)
                    {
                        address = (long)entry.Address * reader.BlockSize + _position;
                        count = (int)Math.Min(count, plain - _position);
                    }
                    else
                    {
                        address = entry.MetadataEnd + (_position - plain);
                    }
                }
                if (address < 0) buffer[..count].Clear();
                else reader.ReadAt(address, buffer[..count]);
                buffer = buffer[count..];
                _position += count;
            }
            return size;
        }

        private long MapChunk(ref int count)
        {
            long chunkSize = (long)reader.BlockSize << ((int)entry.Address & 31);
            int stride = (entry.Address & 32) == 0 ? 4 : 8;
            long map = (entry.MetadataEnd + stride - 1) & -stride;
            long chunk = _position / chunkSize;
            Span<byte> index = stackalloc byte[8];
            reader.ReadAt(map + chunk * stride, index[..stride]);
            if (stride == 8 && ReadUInt16LittleEndian(index[2..]) != 0)
                throw new NotSupportedException("External EROFS chunk device.");
            uint block = ReadUInt32LittleEndian(index[(stride - 4)..]);
            long intra = _position % chunkSize;
            count = (int)Math.Min(count, chunkSize - intra);
            return block == uint.MaxValue ? -1 : (long)block * reader.BlockSize + intra;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }
}
