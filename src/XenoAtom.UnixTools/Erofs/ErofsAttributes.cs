// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using static System.Buffers.Binary.BinaryPrimitives;
using static XenoAtom.UnixTools.Erofs.ErofsFormat;

namespace XenoAtom.UnixTools.Erofs;

internal static class ErofsAttributes
{
    private static readonly string[] Prefixes = ["", "user.", "system.posix_acl_access", "system.posix_acl_default", "trusted.", "lustre.", "security."];

    internal static byte[] Encode(UnixInode inode)
    {
        if (!inode.HasExtendedAttributes) return [];

        using var buffer = new MemoryStream();
        buffer.SetLength(12); // No negative name filter or shared IDs.
        buffer.Position = 12;
        Span<byte> header = stackalloc byte[4];
        foreach (var (key, value) in inode.ExtendedAttributes.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            int index = Array.FindIndex(Prefixes, 1, prefix => key.StartsWith(prefix, StringComparison.Ordinal));
            if (index < 0 || key.Contains('\0') || Utf8.GetByteCount(key) > MaxNameLength ||
                (index is 2 or 3) != (key.Length == Prefixes[index].Length) || value is null || value.Length > ushort.MaxValue)
            {
                throw new InvalidDataException($"Invalid or unsupported EROFS attribute '{key}'.");
            }

            var name = Utf8.GetBytes(key[Prefixes[index].Length..]);
            header[0] = (byte)name.Length;
            header[1] = (byte)index;
            WriteUInt16LittleEndian(header[2..], (ushort)value.Length);
            buffer.Write(header);
            buffer.Write(name);
            buffer.Write(value);
            while ((buffer.Position & 3) != 0) buffer.WriteByte(0);
            if (buffer.Length > 8 + ushort.MaxValue * 4) throw new InvalidDataException("Too many EROFS extended attributes.");
        }
        return buffer.ToArray();
    }

    internal static int Decode(ReadOnlySpan<byte> bytes, IDictionary<string, byte[]> attributes)
    {
        if (bytes.Length < 4) throw new InvalidDataException("Truncated EROFS extended attribute.");
        int index = bytes[1];
        int length = 4 + bytes[0] + ReadUInt16LittleEndian(bytes[2..]);
        if (index < 1 || index >= Prefixes.Length) throw new NotSupportedException($"Unsupported EROFS attribute namespace {index}.");
        if (length > bytes.Length || (index is 2 or 3) != (bytes[0] == 0))
        {
            throw new InvalidDataException("Invalid EROFS extended attribute.");
        }
        var key = Prefixes[index] + ErofsFormat.Decode(bytes.Slice(4, bytes[0]));
        if (key.Contains('\0') || !attributes.TryAdd(key, bytes[(4 + bytes[0])..length].ToArray()))
        {
            throw new InvalidDataException("Invalid or duplicate EROFS attribute name.");
        }
        return (length + 3) & ~3;
    }
}
