# XenoAtom.UnixTools [![ci](https://github.com/XenoAtom/XenoAtom.UnixTools/actions/workflows/ci.yml/badge.svg)](https://github.com/XenoAtom/XenoAtom.UnixTools/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/v/XenoAtom.UnixTools.svg)](https://www.nuget.org/packages/XenoAtom.UnixTools/)

<img align="right" width="160px" height="160px" src="https://raw.githubusercontent.com/XenoAtom/XenoAtom.UnixTools/main/img/XenoAtom.UnixTools.png">

Unix tooling for .NET 11 at build time and runtime. The library is NativeAOT-compatible and does not require external filesystem tools.

> **Note**: This project is still in early development and the API is subject to change.

## ✨ Features

- **EROFS**: Read, build and write read-only filesystem images, including Zstandard and DEFLATE compression.
- **CPIO**: Read and write newc archives, with optional reproducible metadata.
- **Tar**: Import and export in-memory trees with .NET's `System.Formats.Tar`. No additional packages are needed.
- **UnixInMemoryFileSystem**: Work with files, directories, symbolic and hard links, devices, named pipes and sockets on any host.
- **UnixPath**: Manipulate Unix paths independently of the host OS.

## 📖 Usage

**Breaking change:** CPIO types and filesystem extensions moved to
`XenoAtom.UnixTools.Cpio`. Add the corresponding import to existing code.
Static calls to `UnixMemoryFileSystemExtensions` now use `CpioFileSystemExtensions`.
Shared Unix types remain in the root namespace.

```csharp
using System.Formats.Tar;
using XenoAtom.UnixTools;
using XenoAtom.UnixTools.Cpio;
using XenoAtom.UnixTools.Erofs;
using XenoAtom.UnixTools.Tar;
```

### EROFS

Build an image, preserving ownership and modification times by default:

```csharp
var fs = new UnixInMemoryFileSystem();
var file = fs.CreateFile("/etc/message", "Hello from EROFS");
fs.CreateHardLink("/message", file);
fs.CreateSymbolicLink("/current", "etc/message");

var options = new ErofsBuildOptions
{
    VolumeName = "rootfs",
    Compression = ErofsCompressionKind.Zstandard,
    NormalizedTimestamp = DateTimeOffset.UnixEpoch, // optional, for reproducible builds
    NormalizeOwnershipToRoot = true
};
var result = ErofsImageBuilder.WriteToFile(fs, "rootfs.erofs", options);
Console.WriteLine($"{result.InodeCount} inodes, {result.TotalBytes} bytes");
```

`WriteToFile` replaces the destination only after a successful write. Use
`ErofsImageBuilder.WriteTo(fs, output, options)` to leave a destination stream open.
For a subtree, use `using var writer = new ErofsWriter(output, options, leaveOpen: true);`
then `directory.WriteTo(writer);`. Each writer produces one complete image. Output can be
non-seekable. Layout is planned before writing: seekable file data is read directly,
non-seekable inputs are buffered, and content factories are evaluated once per inode.

Read an image, look up a file without following symlinks, or import the tree:

```csharp
using var reader = new ErofsReader(File.OpenRead("rootfs.erofs"));
foreach (var entry in reader.EnumerateEntries())
    Console.WriteLine($"{entry.Name}: {entry.FileKind} ({entry.Length} bytes)");

using var message = reader.GetEntry("/etc/message").OpenRead();
message.CopyTo(Console.OpenStandardOutput());

var copy = new UnixInMemoryFileSystem();
copy.ReadFrom(reader);
```

- The reader starts at the current position of a seekable input. `TryGetNextEntry` has its
  own cursor. `OpenRead()` provides independent, seekable file streams; keep the reader alive
  and do not use it concurrently. Import copies file bytes by default. For large images use
  `copy.ReadFrom(reader, copyData: false)` while keeping the reader open. Directories also
  support `ReadFrom`; `overwrite: true` merges directories and replaces existing files.
- The writer uses 4 KiB blocks, extended inodes, UTF-8 byte-sorted directories, a superblock
  checksum and inline tails. For flat, uncompressed data use `InlineData = false` and the
  default `Compression = ErofsCompressionKind.None`. Compression is optional and falls back
  to plain blocks for incompressible data. Choose a codec supported by the target OS.
- The reader handles compact and extended inodes, plain and inline data, single-device
  chunk maps, and full/compact LZ4, DEFLATE and Zstandard indexes. Both directions support
  UTF-8 names, links, special files, device numbers and extended attributes
  (`file.Inode.ExtendedAttributes`). Times have .NET tick precision.
- This is not a writable mount. Unsupported variants include external devices, 48-bit
  addressing, metaboxes, fragments/deduplication, long attribute prefixes, LZMA and
  nonstandard compressed cluster layouts. Image import is not transactional; use a fresh
  filesystem when malformed input must not affect an existing tree.

### CPIO

Reading a CPIO archive:

```csharp
using var cpioReader = new CpioReader(File.OpenRead("archive.cpio"));
while (cpioReader.TryGetNextEntry(out var entry))
{
    Console.WriteLine($"Entry: {entry.Name} {entry.FileType} ({entry.Mode})");
}
```

Writing a CPIO archive with a `UnixInMemoryFileSystem`:

```csharp
var fs = new UnixInMemoryFileSystem();
fs.CreateDirectory("/dir1");
fs.CreateDirectory("/dir1/dir2");
fs.CreateFile("/dir1/file1.txt", "Hello World");
{
    using var writer = new CpioWriter(File.Create("archive.cpio"));
    fs.WriteTo(writer);
}
```

For reproducible newc output, pass options to `fs.WriteTo` or `directory.WriteTo`:

```csharp
using var writer = new CpioWriter(File.Create("initramfs.cpio"));
fs.WriteTo(writer, new CpioWriteOptions
{
    NormalizedTimestamp = DateTimeOffset.UnixEpoch,
    NormalizeOwnershipToRoot = true
});
```

By default, `CpioWriteOptions` visits children in ordinal name order and numbers distinct
inodes from one, writing a zero filesystem device ID. Set `DeterministicOrder` or
`NormalizeInodeNumbers` to `false` to opt out. Omitting options or passing `null` keeps
the original traversal, inode numbers and device IDs. Normalization never edits source
metadata. Timestamps must fit in unsigned 32-bit Unix seconds. Regular hard links share
an inode and only the last name in the exported subtree carries the data. Byte arrays
are read directly without copying them into another payload buffer.

### Tar

Use `XenoAtom.UnixTools.Tar` with a BCL `TarReader` or `TarWriter`. Both a filesystem
and an attached directory support `ReadFrom` and `WriteTo`. The caller owns the reader
and writer. File data is copied on import and remains available after the reader closes.

```csharp
var fs = new UnixInMemoryFileSystem();
var destination = fs.CreateDirectory("/usr/dotnet");
using (var reader = new TarReader(File.OpenRead("sdk.tar")))
{
    destination.ReadFrom(reader, new TarReadOptions
    {
        EntryFilter = path => path != "/usr/dotnet/sdk" &&
                              !path.StartsWith("/usr/dotnet/sdk/", StringComparison.Ordinal),
        MaxTotalBytes = 256L * 1024 * 1024
    });
}

using var writer = new TarWriter(File.Create("runtime.tar"));
destination.WriteTo(writer, new TarWriteOptions
{
    Format = TarEntryFormat.Pax,
    NormalizedTimestamp = DateTimeOffset.UnixEpoch,
    NormalizeOwnershipToRoot = true
});
```

- Paths starting with `/` or `./` are relative to the import root. The filter receives
  validated, normalized absolute destination paths, one entry at a time. Rejecting a
  directory alone does not filter its children. The default 512 MiB limit counts accepted
  regular file bytes, including overwrites, not hard links or skipped entries.
  Set `MaxTotalBytes = long.MaxValue` to remove the practical cumulative limit.
  Each file must still fit in a .NET byte array.
- Import rejects escaping paths, malformed names and non-directory parents. It never follows
  symlinks. Absolute targets and relative targets that lexically escape the import root
  require separate opt-ins: `AllowAbsoluteSymlinks` and `AllowEscapingSymlinks`.
  Hard links must name an existing regular file under that root. Directories merge;
  replacing a non-directory requires `Overwrite = true`. Errors do not undo earlier entries.
- Export writes `.` and visits children in ordinal name order by default
  (`DeterministicOrder`). Only the first name for each regular inode carries data.
  Entries preserve Unix permissions, numeric ownership and modification times within
  the chosen format's limits. Supported formats are Pax (default), Ustar, GNU and V7.
  Devices and FIFOs require a POSIX format; sockets are not supported.
- For byte-identical tar output across processes, choose Ustar when its path and
  metadata limits fit and normalize ownership and timestamps. The .NET Pax writer
  includes the process ID in generated extended-header names.

## Testing

From `src/`, run `dotnet test -c Release`. To include the native interoperability test,
start Docker with Linux containers and run one of the following:

```sh
# Linux or macOS
UNIXTOOLS_NATIVE=docker dotnet test -c Release
```

```powershell
# PowerShell
$env:UNIXTOOLS_NATIVE = "docker"
dotnet test -c Release
```

The test uses a disposable Debian container with GNU `tar`, GNU `cpio`, `erofs-utils`
and `attr` to exchange archives and images in both directions. It needs network access but no
privileged container or filesystem mount. Use `--filter TestCategory=Native` to run
only that test. On Linux, `UNIXTOOLS_NATIVE=local` uses installed tools instead
(`mkfs.erofs` and `fsck.erofs` with LZ4 and DEFLATE, GNU `cpio` and GNU `tar`; Zstandard is tested
when available). On GitHub Actions the test defaults to Docker, including Zstandard,
unless `UNIXTOOLS_NATIVE` explicitly selects another mode.

## 🪪 License

This software is released under the [BSD-2-Clause license](https://opensource.org/licenses/BSD-2-Clause). 

## 🤗 Author

Alexandre Mutel aka [xoofx](https://xoofx.github.io).
