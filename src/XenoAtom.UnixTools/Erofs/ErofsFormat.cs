// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace XenoAtom.UnixTools.Erofs;

// EROFS offsets are relative to the beginning of the image.
internal static class ErofsFormat
{
    internal const int SlotSize = 32;
    internal const int DirentSize = 12;
    internal const int MaxNameLength = 255;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    // EROFS directory file types are not the high four bits of st_mode.
    internal static (byte Type, ushort Mode) FileType(UnixFileKind kind) => kind switch
    {
        UnixFileKind.RegularFile => (1, 0x8000),
        UnixFileKind.Directory => (2, 0x4000),
        UnixFileKind.CharacterSpecialDevice => (3, 0x2000),
        UnixFileKind.BlockSpecialDevice => (4, 0x6000),
        UnixFileKind.NamedPipe => (5, 0x1000),
        UnixFileKind.Socket => (6, 0xC000),
        UnixFileKind.SymbolicLink => (7, 0xA000),
        _ => throw new InvalidDataException($"Unsupported file kind {kind}.")
    };

    internal static UnixFileKind FileKind(ushort mode) => (mode >> 12) switch
    {
        8 => UnixFileKind.RegularFile,
        4 => UnixFileKind.Directory,
        2 => UnixFileKind.CharacterSpecialDevice,
        6 => UnixFileKind.BlockSpecialDevice,
        1 => UnixFileKind.NamedPipe,
        12 => UnixFileKind.Socket,
        10 => UnixFileKind.SymbolicLink,
        _ => throw new InvalidDataException($"Invalid EROFS mode 0x{mode:x4}.")
    };

    internal static uint EncodeDevice(DeviceId device)
    {
        if (device.Major > 0xfff || device.Minor > 0xfffff)
        {
            throw new InvalidDataException("A Linux device number requires a 12-bit major and a 20-bit minor.");
        }
        return device.Major << 8 | (device.Minor & 255) | ((device.Minor & ~255u) << 12);
    }

    internal static DeviceId DecodeDevice(uint value) => new((value >> 8) & 0xfff, (value & 255) | ((value >> 12) & ~255u));

    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return Utf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Invalid UTF-8 in EROFS image.", ex);
        }
    }

    internal static uint Checksum(ReadOnlySpan<byte> superblock)
    {
        // CRC32C, seeded with ~0, checksum field zero, no final complement.
        uint crc = uint.MaxValue;
        for (int i = 0; i < superblock.Length; i++)
        {
            crc = System.Numerics.BitOperations.Crc32C(crc, i is >= 4 and < 8 ? (byte)0 : superblock[i]);
        }
        return crc;
    }

    internal static DateTimeOffset Timestamp(long seconds, uint nanoseconds)
    {
        if (nanoseconds >= 1_000_000_000 || seconds is < -62135596800 or > 253402300799)
        {
            throw new InvalidDataException("Invalid EROFS timestamp.");
        }
        return DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(nanoseconds / 100);
    }

    internal static void WriteTimestamp(Span<byte> bytes, DateTimeOffset time)
    {
        WriteInt64LittleEndian(bytes, time.ToUnixTimeSeconds());
        WriteUInt32LittleEndian(bytes[8..], (uint)(time.UtcTicks % TimeSpan.TicksPerSecond * 100));
    }
}
