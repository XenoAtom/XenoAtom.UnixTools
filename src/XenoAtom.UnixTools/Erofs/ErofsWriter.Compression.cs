// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.IO.Compression;
using static System.Buffers.Binary.BinaryPrimitives;
using static XenoAtom.UnixTools.Erofs.ErofsImageBuilder;

namespace XenoAtom.UnixTools.Erofs;

public sealed partial class ErofsWriter
{
    // Each extent occupies exactly one physical block. Retain only compressed bytes;
    // uncompressible ranges are streamed directly from the original content.
    private readonly record struct Extent(int Blocks, byte[]? Encoded);
    private byte Algorithm => _options.Compression == ErofsCompressionKind.Deflate ? (byte)2 : (byte)3;
    private static long AlignMap(long offset) => (offset + 7) & ~7L;

    private static List<Extent>? Compress(Node node, ErofsCompressionKind kind)
    {
        const int window = 16 * BlockSize;
        var rented = ArrayPool<byte>.Shared.Rent(window);
        Span<byte> encoded = stackalloc byte[BlockSize];
        try
        {
            var extents = new List<Extent>();
            bool saved = false;
            for (long offset = 0; offset < node.Size; offset += window)
            {
                var input = rented.AsSpan(0, (int)Math.Min(window, node.Size - offset));
                node.ReadAt(offset, input);
                int blocks = (input.Length + BlockSize - 1) / BlockSize;
                if (blocks > 1)
                {
                    bool ok = kind == ErofsCompressionKind.Deflate
                        ? DeflateEncoder.TryCompress(input, encoded, out int size)
                        : ZstandardEncoder.TryCompress(input, encoded, out size);
                    if (ok && encoded[0] != 0)
                    {
                        extents.Add(new(blocks, encoded[..size].ToArray()));
                        saved = true;
                        continue;
                    }
                }
                for (int i = 0; i < blocks; i++) extents.Add(new(1, null));
            }
            return saved ? extents : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private long WriteMap(Node node)
    {
        Span<byte> header = stackalloc byte[16];
        header.Clear();
        header[4] = 2; // The first non-head carries a physical block count.
        header[6] = Algorithm;
        _output.Write(header);
        Span<byte> index = stackalloc byte[8];
        uint address = node.Address;
        long length = header.Length;
        foreach (var extent in node.Compressed!)
        {
            index.Clear();
            index[0] = extent.Encoded == null ? (byte)0 : (byte)1;
            WriteUInt32LittleEndian(index[4..], address++);
            _output.Write(index);
            for (int i = 1; i < extent.Blocks; i++)
            {
                index[0] = 2;
                WriteUInt16LittleEndian(index[4..], (ushort)(i == 1 ? 0x801 : i));
                WriteUInt16LittleEndian(index[6..], (ushort)(extent.Blocks - i));
                _output.Write(index);
            }
            length += extent.Blocks * 8;
        }
        return length;
    }

    private void WriteCompressedData(Node node, ReadOnlySpan<byte> zeros)
    {
        long offset = 0;
        Span<byte> plain = stackalloc byte[BlockSize];
        foreach (var extent in node.Compressed!)
        {
            if (extent.Encoded is { } encoded)
            {
                _output.Write(zeros[..(BlockSize - encoded.Length)]);
                _output.Write(encoded);
            }
            else
            {
                int count = (int)Math.Min(node.Size - offset, BlockSize);
                node.ReadAt(offset, plain[..count]);
                plain[count..].Clear();
                _output.Write(plain);
            }
            offset += extent.Blocks * BlockSize;
        }
    }
}
