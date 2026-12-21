// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Formats.Tar;
using System.Text;
using XenoAtom.UnixTools.Tar;

namespace XenoAtom.UnixTools.Tests;

[TestClass]
public class TarFileSystemTests
{
    private static readonly DateTimeOffset Time = DateTimeOffset.FromUnixTimeSeconds(1234567890);

    [TestMethod]
    [DataRow(TarEntryFormat.Pax)]
    [DataRow(TarEntryFormat.Ustar)]
    [DataRow(TarEntryFormat.Gnu)]
    [DataRow(TarEntryFormat.V7)]
    public void SubtreeRoundTripAndHardLinkHeaders(TarEntryFormat format)
    {
        var fs = new UnixInMemoryFileSystem();
        var root = fs.CreateDirectory("/export");
        root.Mode = UnixFileMode.StickyBit | UnixDirectory.DefaultMode;
        var file = root.CreateFile("z", new byte[] { 0, 1, 200, 0 });
        file.Uid = 123;
        file.Gid = 456;
        file.Mode = (UnixFileMode)0xfff;
        file.LastModifiedTime = Time;
        var sub = root.CreateDirectory("bin");
        sub.CreateHardLink("a", file);
        fs.CreateHardLink("/outside", file);
        root.CreateFile("empty");
        sub.CreateSymbolicLink("link", "../z").Target = ".././z";
        root.CreateFile("text", "Hello 🌍");
        root.CreateFile("tiny", new UnixFileContent(() => "x"));

        var archive = Write(root, new() { Format = format });
        using (var reader = new TarReader(new MemoryStream(archive)))
        {
            var entries = Entries(reader);
            CollectionAssert.AreEqual(new[] { ".", "bin", "bin/a", "bin/link", "empty", "text", "tiny", "z" },
                entries.Select(e => e.Name).ToArray());
            Assert.IsTrue(entries.All(e => e.Format == format));
            Assert.AreEqual(format == TarEntryFormat.V7 ? TarEntryType.V7RegularFile : TarEntryType.RegularFile, entries[2].EntryType);
            Assert.AreEqual(4L, entries[2].Length);
            Assert.AreEqual(TarEntryType.HardLink, entries[^1].EntryType);
            Assert.AreEqual("bin/a", entries[^1].LinkName);
            Assert.AreEqual(0L, entries[^1].Length);
        }

        var copy = new UnixInMemoryFileSystem();
        var dest = copy.CreateDirectory("/dest");
        using (var reader = new TarReader(new MemoryStream(archive)))
            dest.ReadFrom(reader, new() { MaxTotalBytes = 4 + Encoding.UTF8.GetByteCount("Hello 🌍x") });

        Assert.AreEqual(root.Mode, dest.Mode);
        var actual = (UnixFile)dest["bin/a"];
        Assert.AreSame(actual.Inode, dest["z"].Inode);
        Assert.AreEqual(2u, actual.HardLinkCount);
        Assert.AreEqual(file.Mode, actual.Mode);
        Assert.AreEqual(file.Uid, actual.Uid);
        Assert.AreEqual(file.Gid, actual.Gid);
        Assert.AreEqual(Time, actual.LastModifiedTime);
        CollectionAssert.AreEqual(file.ReadAllBytes(), actual.ReadAllBytes());
        Assert.AreEqual(".././z", ((UnixSymbolicLink)dest["bin/link"]).Target);
        Assert.AreEqual("Hello 🌍", ((UnixFile)dest["text"]).ReadAllText());
        Assert.AreEqual("x", ((UnixFile)dest["tiny"]).ReadAllText());
        Assert.AreEqual(0, ((UnixFile)dest["empty"]).ReadAllBytes().Length);
        Assert.IsFalse(copy.TryGetEntry("/outside", out _));
    }

    [TestMethod]
    [DataRow(TarEntryFormat.Pax)]
    [DataRow(TarEntryFormat.Ustar)]
    [DataRow(TarEntryFormat.Gnu)]
    public void DevicesAndFifo(TarEntryFormat format)
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateDevice("/dev/null", UnixFileKind.CharacterSpecialDevice, new DeviceId(1, 3));
        fs.CreateDevice("/dev/disk", UnixFileKind.BlockSpecialDevice, new DeviceId(259, 511));
        fs.CreateSpecialFile("/pipe", UnixFileKind.NamedPipe);
        foreach (var e in fs.RootDirectory.EnumerateFileSystemEntries(SearchOption.AllDirectories))
        {
            e.Uid = 37;
            e.Gid = 49;
            e.LastModifiedTime = Time;
            e.Mode = (UnixFileMode)0xfff;
        }
        var copy = Read(Write(fs.RootDirectory, new() { Format = format }));
        foreach (var e in fs.RootDirectory.EnumerateFileSystemEntries(SearchOption.AllDirectories))
        {
            var actual = copy.GetEntry(e.FullPath);
            Assert.AreEqual(e.FileKind, actual.FileKind);
            Assert.AreEqual(e.Mode, actual.Mode);
            Assert.AreEqual(e.Uid, actual.Uid);
            Assert.AreEqual(e.Gid, actual.Gid);
            Assert.AreEqual(Time, actual.LastModifiedTime);
            if (e is UnixDeviceFile device) Assert.AreEqual(device.Device, ((UnixDeviceFile)actual).Device);
        }
    }

    [TestMethod]
    [DataRow(TarEntryFormat.Pax)]
    [DataRow(TarEntryFormat.Gnu)]
    [DataRow(TarEntryFormat.Ustar)]
    [DataRow(TarEntryFormat.V7)]
    public void NormalizedExportIsDeterministicAndNonMutating(TarEntryFormat format)
    {
        static UnixInMemoryFileSystem Create(bool reverse)
        {
            var fs = new UnixInMemoryFileSystem();
            string[] names = ["a", "Z", "ä"];
            foreach (var name in reverse ? names.Reverse() : names)
            {
                var file = fs.CreateFile("/" + name, name);
                file.Uid = reverse ? 100u : 300u;
                file.Gid = 10;
                file.LastModifiedTime = Time.AddDays(file.Uid);
            }
            return fs;
        }
        var fs = Create(false);
        var options = new TarWriteOptions { Format = format, NormalizeOwnershipToRoot = true, NormalizedTimestamp = Time };
        var first = Write(fs.RootDirectory, options);
        var second = Write(Create(true).RootDirectory, options);
        CollectionAssert.AreEqual(first, second);
        using var reader = new TarReader(new MemoryStream(first));
        var entries = Entries(reader);
        CollectionAssert.AreEqual(new[] { ".", "Z", "a", "ä" }, entries.Select(e => e.Name).ToArray());
        foreach (var e in entries)
        {
            Assert.AreEqual(0, e.Uid);
            Assert.AreEqual(0, e.Gid);
            Assert.AreEqual(Time, e.ModificationTime);
            if (e is PaxTarEntry pax)
            {
                Assert.AreEqual("1234567890", pax.ExtendedAttributes["atime"]);
                Assert.AreEqual("1234567890", pax.ExtendedAttributes["ctime"]);
            }
            if (e is GnuTarEntry gnu)
            {
                Assert.AreEqual(Time, gnu.AccessTime);
                Assert.AreEqual(Time, gnu.ChangeTime);
            }
        }
        Assert.AreEqual(300u, fs.GetEntry("/a").Uid);
        Assert.AreEqual(10u, fs.GetEntry("/a").Gid);
        Assert.AreEqual(Time.AddDays(300), fs.GetEntry("/a").LastModifiedTime);
    }

    [TestMethod]
    public void FilterSeesDestinationPathsAndSkippedContentDoesNotCount()
    {
        var input = Archive(
            new PaxTarEntry(TarEntryType.Directory, "./"),
            FileEntry("./usr/./share/../doc/skip", new byte[100000]),
            FileEntry("/bin/keep", [1, 2, 3]),
            FileEntry("bin/empty", []));
        var fs = new UnixInMemoryFileSystem();
        var root = fs.CreateDirectory("/opt/sdk");
        var paths = new List<string>();
        var options = new TarReadOptions
        {
            MaxTotalBytes = 3,
            EntryFilter = path =>
            {
                paths.Add(path);
                return !path.Contains("/doc/", StringComparison.Ordinal);
            }
        };
        using (var reader = new TarReader(new ForwardOnly(input))) root.ReadFrom(reader, options);
        CollectionAssert.AreEqual(new[] { "/opt/sdk", "/opt/sdk/usr/doc/skip", "/opt/sdk/bin/keep", "/opt/sdk/bin/empty" }, paths);
        Assert.IsFalse(root.ContainsEntry("usr"));
        Assert.IsFalse(fs.TryGetEntry("/bin", out _));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, ((UnixFile)root["bin/keep"]).ReadAllBytes());
        Assert.IsTrue(root.ContainsEntry("bin/empty"));
    }

    [TestMethod]
    public void CumulativeLimitCountsOverwritesButNotHardLinks()
    {
        var bytes = new byte[65537];
        new Random(123).NextBytes(bytes);
        var input = Archive(FileEntry("file", bytes), Link(TarEntryType.HardLink, "hard", "./file"), FileEntry("/file", [9]));
        var options = new TarReadOptions { MaxTotalBytes = bytes.Length, Overwrite = true };
        var fs = new UnixInMemoryFileSystem();
        using var reader = new TarReader(new ForwardOnly(input));
        Assert.ThrowsExactly<InvalidDataException>(() => fs.ReadFrom(reader, options));
        Assert.AreSame(fs.GetEntry("/hard").Inode, fs.GetEntry("/file").Inode);
        CollectionAssert.AreEqual(bytes, ((UnixFile)fs.GetEntry("/file")).ReadAllBytes());
        options.MaxTotalBytes++;
        var copy = Read(input, options);
        CollectionAssert.AreEqual(bytes, ((UnixFile)copy.GetEntry("/hard")).ReadAllBytes());
        CollectionAssert.AreEqual(new byte[] { 9 }, ((UnixFile)copy.GetEntry("/file")).ReadAllBytes());
        options.MaxTotalBytes = long.MaxValue;
        Read(input, options);
        options.MaxTotalBytes = 0;
        Read(Archive(FileEntry("empty", [])), options);
        Assert.ThrowsExactly<InvalidDataException>(() => Read(input, options));
        options.MaxTotalBytes = -1;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Read(input, options));
        Assert.AreEqual(512L * 1024 * 1024, new TarReadOptions().MaxTotalBytes);
    }

    [TestMethod]
    [DataRow(65535)]
    [DataRow(65536)]
    [DataRow(65537)]
    [DataRow(131072)]
    public void ShortReadsAcrossBufferBoundaries(int length)
    {
        var bytes = new byte[length];
        new Random(21).NextBytes(bytes);
        var fs = new UnixInMemoryFileSystem();
        using var reader = new TarReader(new ForwardOnly(Archive(FileEntry("payload", bytes))));
        fs.ReadFrom(reader, new() { MaxTotalBytes = length });
        CollectionAssert.AreEqual(bytes, ((UnixFile)fs.GetEntry("/payload")).ReadAllBytes());
    }

    [TestMethod]
    public void TruncatedFileIsNotInserted()
    {
        var file = new UstarTarEntry(TarEntryType.RegularFile, "bad") { DataStream = new MemoryStream(new byte[1000]) };
        var input = Archive(file)[..600];
        var fs = new UnixInMemoryFileSystem();
        using var reader = new TarReader(new ForwardOnly(input));
        Assert.ThrowsExactly<InvalidDataException>(() => fs.ReadFrom(reader));
        Assert.IsFalse(fs.TryGetEntry("/bad", out _));
    }

    [TestMethod]
    [DataRow("..")]
    [DataRow("/../outside")]
    [DataRow("./a/../../outside")]
    [DataRow("a//b")]
    [DataRow("a\\b")]
    [DataRow("a\tb")]
    [DataRow("a\u0001b")]
    [DataRow("a\0b")]
    [DataRow("a/..")]
    [DataRow("a/")]
    public void UnsafePathsCannotBeHiddenByFilter(string name)
    {
        var input = Archive(FileEntry(name, [1]));
        var options = new TarReadOptions { EntryFilter = _ => throw new AssertFailedException("Invalid path reached filter.") };
        Assert.ThrowsExactly<InvalidDataException>(() => Read(input, options));
    }

    [TestMethod]
    [DataRow("//")]
    [DataRow("dir//")]
    [DataRow("dir//child/")]
    public void DirectoryMarkerDoesNotHideEmptyPathComponents(string name)
    {
        var input = Archive(new PaxTarEntry(TarEntryType.Directory, name));
        Assert.ThrowsExactly<InvalidDataException>(() => Read(input));
    }

    [TestMethod]
    [DataRow("dir/sym/child")]
    [DataRow("dir/sym/../child")]
    [DataRow("file/child")]
    [DataRow("file/../child")]
    public void RejectsTraversalThroughNonDirectoriesEvenWithOverwrite(string path)
    {
        var fs = new UnixInMemoryFileSystem();
        var root = fs.CreateDirectory("/root");
        root.CreateSymbolicLink("dir/sym", "../../outside", true);
        root.CreateFile("file");
        using var reader = new TarReader(new MemoryStream(Archive(FileEntry(path, [1]))));
        Assert.ThrowsExactly<InvalidDataException>(() => root.ReadFrom(reader, new() { Overwrite = true }));
        Assert.IsFalse(fs.TryGetEntry("/outside", out _));
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("../outside")]
    [DataRow("/../outside")]
    [DataRow("file/../file")]
    [DataRow("dir")]
    [DataRow("symlink")]
    [DataRow("symlink/file")]
    [DataRow("a//b")]
    [DataRow("a\\b")]
    public void InvalidHardLinkTargetsAreNeverFollowed(string name)
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/outside");
        var root = fs.CreateDirectory("/root");
        root.CreateFile("file");
        root.CreateDirectory("dir");
        root.CreateSymbolicLink("symlink", "file");
        using var reader = new TarReader(new MemoryStream(Archive(Link(TarEntryType.HardLink, "new/hard", name))));
        Assert.ThrowsExactly<InvalidDataException>(() => root.ReadFrom(reader));
        Assert.IsFalse(root.ContainsEntry("new"));
    }

    [TestMethod]
    public void HardLinkUsesExistingRegularInodeWithinImportRoot()
    {
        var fs = new UnixInMemoryFileSystem();
        var root = fs.CreateDirectory("/root");
        var file = root.CreateFile("file", "bytes");
        file.Uid = 57;
        using var reader = new TarReader(new MemoryStream(Archive(Link(TarEntryType.HardLink, "link", "/a/../file"))));
        root.ReadFrom(reader);
        Assert.AreSame(file.Inode, root["link"].Inode);
        Assert.AreEqual(57u, file.Uid);
    }

    [TestMethod]
    [DataRow("/etc/config", true)]
    [DataRow("../../escape", false)]
    [DataRow("nested/../../../escape", false)]
    public void SymlinkOptInsAreIndependent(string target, bool absolute)
    {
        var archive = Archive(Link(TarEntryType.SymbolicLink, "dir/link", target));
        var fs = new UnixInMemoryFileSystem();
        var root = fs.CreateDirectory("/nested/root");
        using (var reader = new TarReader(new MemoryStream(archive)))
            Assert.ThrowsExactly<InvalidDataException>(() => root.ReadFrom(reader));
        Assert.IsFalse(root.ContainsEntry("dir"));
        Assert.ThrowsExactly<InvalidDataException>(() => Read(archive, new() { AllowAbsoluteSymlinks = !absolute, AllowEscapingSymlinks = absolute }));
        var copy = Read(archive, new() { AllowAbsoluteSymlinks = absolute, AllowEscapingSymlinks = !absolute });
        Assert.AreEqual(target, ((UnixSymbolicLink)copy.GetEntry("/dir/link")).Target);
    }

    [TestMethod]
    public void DirectoryMergingDuplicatePolicyAndMissingModes()
    {
        var dir = new PaxTarEntry(TarEntryType.Directory, "dir/") { Mode = UnixFileMode.None, Uid = 56 };
        var file = FileEntry("dir/file", [5]);
        file.Mode = UnixFileMode.None;
        var copy = Read(Archive(new PaxTarEntry(TarEntryType.Directory, "dir"), file, dir));
        Assert.AreEqual(56u, copy.GetEntry("/dir").Uid);
        Assert.AreEqual(UnixDirectory.DefaultMode, copy.GetEntry("/dir").Mode);
        Assert.AreEqual(UnixFile.DefaultMode, copy.GetEntry("/dir/file").Mode);
        var duplicate = Archive(FileEntry("a", [1]), FileEntry("./a", [2]));
        Assert.ThrowsExactly<InvalidDataException>(() => Read(duplicate));
        var replaced = Read(duplicate, new() { Overwrite = true });
        CollectionAssert.AreEqual(new byte[] { 2 }, ((UnixFile)replaced.GetEntry("/a")).ReadAllBytes());
        var conflict = Archive(FileEntry("dir/child", [1]), FileEntry("dir", []));
        Assert.ThrowsExactly<InvalidDataException>(() => Read(conflict, new() { Overwrite = true }));
    }

    [TestMethod]
    public void StreamPositionsAndTimestampPrecisionArePreserved()
    {
        using var input = new MemoryStream("hello"u8.ToArray()) { Position = 2 };
        var fs = new UnixInMemoryFileSystem();
        var file = fs.CreateFile("/file", input);
        file.LastModifiedTime = Time.AddTicks(7);
        var copy = Read(Write(fs.RootDirectory, new()));
        Assert.AreEqual(2L, input.Position);
        Assert.IsTrue(input.CanRead);
        Assert.AreEqual("hello", ((UnixFile)copy.GetEntry("/file")).ReadAllText());
        Assert.AreEqual(file.LastModifiedTime, copy.GetEntry("/file").LastModifiedTime);
    }

    [TestMethod]
    public void OverwriteCannotRemoveDirectoriesOrBypassLinkChecks()
    {
        var fs = new UnixInMemoryFileSystem();
        var file = fs.CreateFile("/keep", "original");
        var options = new TarReadOptions { Overwrite = true };
        var unsafeLink = Link(TarEntryType.SymbolicLink, "keep", "../outside");
        using var reader = new TarReader(new MemoryStream(Archive(unsafeLink)));
        Assert.ThrowsExactly<InvalidDataException>(() => fs.ReadFrom(reader, options));
        Assert.AreSame(file, fs.GetEntry("/keep"));
        var archive = Archive(FileEntry("dir", []), new PaxTarEntry(TarEntryType.Directory, "dir/"));
        Assert.IsInstanceOfType<UnixDirectory>(Read(archive, options).GetEntry("/dir"));
    }

    [TestMethod]
    public void FormatLimitsAndUnsupportedEntriesAreExplicit()
    {
        var fs = new UnixInMemoryFileSystem();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Write(fs.RootDirectory, new() { Format = TarEntryFormat.Unknown }));
        fs.CreateSpecialFile("/pipe", UnixFileKind.NamedPipe);
        Assert.ThrowsExactly<NotSupportedException>(() => Write(fs.RootDirectory, new() { Format = TarEntryFormat.V7 }));
        fs.CreateSpecialFile("/socket", UnixFileKind.Socket);
        Assert.ThrowsExactly<NotSupportedException>(() => Write(fs.RootDirectory, new()));
    }

    [TestMethod]
    public void FileSystemOverloadsKeepCallerStreamsAndAvoidPayloadCopies()
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/large", new byte[4 * 1024 * 1024]);
        using var writer = new TarWriter(Stream.Null, leaveOpen: true);
        fs.WriteTo(writer);
        long before = GC.GetAllocatedBytesForCurrentThread();
        fs.WriteTo(writer);
        Assert.IsLessThan(256 * 1024L, GC.GetAllocatedBytesForCurrentThread() - before);
        writer.WriteEntry(FileEntry("after", []));
        using var reader = new TarReader(new MemoryStream(Archive(FileEntry("file", [1]))));
        var copy = new UnixInMemoryFileSystem();
        copy.ReadFrom(reader);
        Assert.IsNull(reader.GetNextEntry());
    }

    private static PaxTarEntry FileEntry(string name, byte[] bytes) =>
        new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(bytes, writable: false) };

    private static PaxTarEntry Link(TarEntryType type, string name, string target) => new(type, name) { LinkName = target };

    private static byte[] Archive(params TarEntry[] entries)
    {
        using var buffer = new MemoryStream();
        using (var writer = new TarWriter(buffer, true))
        {
            foreach (var entry in entries) writer.WriteEntry(entry);
        }
        return buffer.ToArray();
    }

    private static byte[] Write(UnixDirectory root, TarWriteOptions options)
    {
        using var buffer = new MemoryStream();
        using (var writer = new TarWriter(buffer, true)) root.WriteTo(writer, options);
        return buffer.ToArray();
    }

    private static UnixInMemoryFileSystem Read(byte[] input, TarReadOptions? options = null)
    {
        var fs = new UnixInMemoryFileSystem();
        using var reader = new TarReader(new MemoryStream(input));
        fs.ReadFrom(reader, options);
        return fs;
    }

    private static List<TarEntry> Entries(TarReader reader)
    {
        var entries = new List<TarEntry>();
        while (reader.GetNextEntry() is { } entry) entries.Add(entry);
        return entries;
    }

    private sealed class ForwardOnly(byte[] input) : MemoryStream(input)
    {
        public override bool CanSeek => false;
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 67));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 67)]);
    }
}
