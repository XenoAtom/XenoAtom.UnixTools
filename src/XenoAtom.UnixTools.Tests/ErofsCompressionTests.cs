// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using static System.Buffers.Binary.BinaryPrimitives;
using XenoAtom.UnixTools.Erofs;

namespace XenoAtom.UnixTools.Tests;

[TestClass]
public class ErofsCompressionTests
{
    private const int Block = 4096;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FullIndexWithUnalignedPlainExtent(bool zeroPadding)
    {
        const int origin = 13;
        const int compressedLength = 2 * Block + 11;
        var bytes = new byte[origin + 3 * Block];
        var data = bytes.AsSpan(origin);
        // Metadata ends at 35, header at 40, first full index at 56.
        Convert.FromHexString("0100000001000000" + "0200000001000100" +
                              "00000B0002000000" + "00000B0000000000").CopyTo(data[56..]);
        var compressed = RepeatedLz4(compressedLength, 1);
        compressed.CopyTo(data[(zeroPadding ? 2 * Block - compressed.Length : Block)..]);
        data[(2 * Block)..].Fill(42);
        if (zeroPadding)
        {
            data[44] = 16; // Interlaced plain data wraps around at the block boundary.
            data[2 * Block] = 99;
        }
        using var image = new MemoryStream(bytes) { Position = 7 };
        using (var file = ErofsCompression.Open(image, origin, data.Length, Block, 35, compressedLength + Block, 1, zeroPadding ? 1u : 0u))
        {
            Assert.IsTrue(file.CanSeek);
            Assert.IsFalse(file.CanWrite);
            file.Position = compressedLength - 1;
            var buffer = new byte[4];
            file.ReadExactly(buffer);
            CollectionAssert.AreEqual(new byte[] { 65, 42, 42, 42 }, buffer);
            file.Seek(-11, SeekOrigin.End);
            Assert.AreEqual(zeroPadding ? 99 : 42, file.ReadByte());
            file.Seek(-1, SeekOrigin.End);
            Assert.AreEqual(42, file.ReadByte());
            Assert.AreEqual(-1, file.ReadByte());
            file.Seek(-file.Length, SeekOrigin.Current);
            Assert.AreEqual(65, file.ReadByte());
        }
        Assert.AreEqual(7L, image.Position);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CompactIndexWithMixedPacksAndCrossPackExtent(bool big)
    {
        // Six 4-byte indexes, sixteen 2-byte indexes, one final 4-byte index.
        // Logical blocks 5-7 and 13-15 each share a physical cluster. The
        // first count is in slot zero, the next is in the middle of a pack.
        var bytes = new byte[22 * Block];
        bytes[36] = big ? (byte)7 : (byte)1;
        bytes[59] = 0x10;
        for (var pair = 0; pair < 3; pair++)
        {
            bytes[44 + pair * 8] = (byte)(2 * pair + (big ? 1 : 0));
        }
        Convert.FromHexString(big ? "02a800080000000000000000004002a8000800000000000000000000" :
                                    "01a000080000000000000000004001a0000800000000000000000000").CopyTo(bytes, 64);
        bytes[92] = 6;
        bytes[100] = big ? (byte)21 : (byte)18;
        var compressed = RepeatedLz4(3 * Block, big ? Block : 1);
        var physical = 1;
        var expected = new byte[23 * Block];
        for (var logical = 0; logical < 23;)
        {
            if (logical is 5 or 13)
            {
                physical += big ? 2 : 1;
                compressed.CopyTo(bytes, physical * Block - compressed.Length);
                expected.AsSpan(logical * Block, 3 * Block).Fill(65);
                logical += 3;
            }
            else
            {
                bytes.AsSpan(physical * Block, Block).Fill((byte)logical);
                expected.AsSpan(logical * Block, Block).Fill((byte)logical);
                physical++;
                logical++;
            }
        }
        using var image = new MemoryStream(bytes);
        using var file = ErofsCompression.Open(image, 0, bytes.Length, Block, 32, expected.Length, 3, big ? 3u : 1u);
        file.Position = 7 * Block;
        Assert.AreEqual(65, file.ReadByte());
        file.Position = 0;
        var actual = new byte[expected.Length];
        file.ReadExactly(actual);
        CollectionAssert.AreEqual(expected, actual);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DeflateWithInlineOrPaddedData(bool inline)
    {
        var bytes = new byte[2 * Block];
        var compressed = Convert.FromHexString("EDD8210D00000800C12CF4A10692B1D15FD0017DE6039CFC9CAD8E5402040810204080000102040810204080000102040810204060FECFFC00");
        if (inline)
        {
            bytes[36] = 8;
            bytes[38] = 2;
            WriteUInt16LittleEndian(bytes.AsSpan(34), (ushort)compressed.Length);
            Convert.FromHexString("01000000010000000000700700000000").CopyTo(bytes, 48);
        }
        else
        {
            bytes[36] = 6;
            bytes[38] = 0x20; // Compact HEAD2 selects the high algorithm nibble.
            Convert.FromHexString("0030700701000000").CopyTo(bytes, 40);
        }
        compressed.CopyTo(bytes, inline ? 64 : bytes.Length - compressed.Length);
        using var image = new MemoryStream(bytes);
        using var file = ErofsCompression.Open(image, 0, bytes.Length, Block, 32, 6000, inline ? 1 : 3, 3);
        var actual = new byte[6000];
        file.ReadExactly(actual);
        Assert.AreEqual(string.Concat(Enumerable.Repeat("Lorem!", 1000)), System.Text.Encoding.ASCII.GetString(actual));
    }

    [TestMethod]
    public void RejectsUnsupportedAndMalformedImages()
    {
        var bytes = new byte[3 * Block];
        using var image = new MemoryStream(bytes);
        Stream Open() => ErofsCompression.Open(image, 0, 2 * Block, Block, 32, Block, 1, 1);
        bytes[38] = 1;
        Assert.ThrowsExactly<NotSupportedException>(() => Open());
        bytes[38] = 0;
        bytes[36] = 32;
        Assert.ThrowsExactly<NotSupportedException>(() => Open());
        bytes[36] = 0;
        bytes[52] = 2; // The stream contains this block, but the image does not.
        Assert.ThrowsExactly<InvalidDataException>(() => Open().ReadByte());
        bytes[52] = 1;
        bytes[48] = 2; // Orphan non-head.
        Assert.ThrowsExactly<InvalidDataException>(() => Open().ReadByte());
        bytes[48] = 1;
        Assert.ThrowsExactly<InvalidDataException>(() => Open().ReadByte());
        bytes[2 * Block - 4] = 0x1f; // One literal followed by a match with zero distance.
        bytes[2 * Block - 3] = 65;
        Assert.ThrowsExactly<InvalidDataException>(() => Open().ReadByte());
        Assert.ThrowsExactly<InvalidDataException>(() => ErofsCompression.Open(image, 0, 55, Block, 32, Block, 1, 1));
        bytes[36] = 2;
        bytes[56] = 2;
        WriteUInt16LittleEndian(bytes.AsSpan(60), 0xffff);
        Assert.ThrowsExactly<InvalidDataException>(() => ErofsCompression.Open(image, 0, bytes.Length, Block, 32, 2 * Block, 1, 3).ReadByte());
    }

    // One literal run, an overlapping match of distance one, then five final literals.
    private static byte[] RepeatedLz4(int length, int literals)
    {
        var result = new List<byte> { literals == 1 ? (byte)0x1f : (byte)0xff };
        if (literals > 1)
        {
            Extend(literals - 15);
        }
        result.AddRange(Enumerable.Repeat((byte)65, literals));
        result.AddRange([1, 0]);
        Extend(length - literals - 5 - 19);
        result.AddRange([0x50, 65, 65, 65, 65, 65]);
        return result.ToArray();

        void Extend(int count)
        {
            result.AddRange(Enumerable.Repeat((byte)255, count / 255));
            result.Add((byte)(count % 255));
        }
    }
}