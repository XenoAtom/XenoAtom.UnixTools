// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.UnixTools.Erofs;

/// <summary>Builds Linux EROFS images without native tools.</summary>
public static class ErofsImageBuilder
{
    /// <summary>Linux EROFS filesystem magic.</summary>
    public const uint SuperblockMagic = 0xE0F5E1E2;

    /// <summary>Offset of the superblock relative to the beginning of the image.</summary>
    public const int SuperblockOffset = 1024;

    /// <summary>Log base two of the emitted block size.</summary>
    public const byte BlockSizeBits = 12;

    /// <summary>Number of bytes per emitted block.</summary>
    public const int BlockSize = 1 << BlockSizeBits;

    /// <summary>Writes an image at the current stream position and leaves the stream open.</summary>
    public static ErofsBuildResult WriteTo(UnixInMemoryFileSystem fileSystem, Stream output, ErofsBuildOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        using var writer = new ErofsWriter(output, options, leaveOpen: true);
        return writer.Write(fileSystem.RootDirectory);
    }

    /// <summary>Writes a temporary image next to the destination and atomically replaces it on success.</summary>
    public static ErofsBuildResult WriteToFile(UnixInMemoryFileSystem fileSystem, string outputPath, ErofsBuildOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var path = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + $".tmp.{Guid.NewGuid():N}";
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            ErofsBuildResult result;
            using (output)
            {
                result = WriteTo(fileSystem, output, options);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            return result;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
