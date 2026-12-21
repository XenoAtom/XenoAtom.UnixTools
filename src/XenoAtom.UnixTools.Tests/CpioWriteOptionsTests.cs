// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.UnixTools.Cpio;

namespace XenoAtom.UnixTools.Tests;

[TestClass]
public class CpioWriteOptionsTests
{
    private static readonly DateTimeOffset Timestamp = DateTimeOffset.FromUnixTimeSeconds(123456789);

    [TestMethod]
    public void NormalizationIgnoresHistoryAndPreservesSourceMetadata()
    {
        static UnixInMemoryFileSystem Create(bool reverse)
        {
            var fs = new UnixInMemoryFileSystem();
            if (reverse)
            {
                fs.CreateFile("/deleted").Delete();
                fs.CreateDirectory("/bin");
                fs.CreateFile("/bin/z", "hello");
            }
            fs.CreateFile("/A", new byte[] { 1, 2, 3 });
            if (!reverse) fs.CreateFile("/bin/z", "hello");
            fs.CreateHardLink("/first", fs.GetEntry("/bin/z"));
            fs.CreateDevice("/tty", UnixFileKind.CharacterSpecialDevice, new DeviceId(5, 1));
            foreach (var entry in fs.RootDirectory.EnumerateFileSystemEntries(SearchOption.AllDirectories).Prepend(fs.RootDirectory))
            {
                entry.Uid = reverse ? 100u : 200u;
                entry.Gid = 501;
                entry.Dev = new DeviceId(8, entry.Uid);
                entry.LastModifiedTime = DateTimeOffset.UnixEpoch.AddDays(entry.Uid);
                entry.Mode = (UnixFileMode)0xfff;
            }
            return fs;
        }

        var source = Create(true);
        var options = new CpioWriteOptions { NormalizedTimestamp = Timestamp, NormalizeOwnershipToRoot = true };
        var image = Write(source, options);
        CollectionAssert.AreEqual(image, Write(Create(false), options));
        using var reader = new CpioReader(new MemoryStream(image));
        var entries = ReadEntries(reader);
        CollectionAssert.AreEqual(new[] { ".", "A", "bin", "bin/z", "first", "tty" }, entries.Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(new uint[] { 1, 2, 3, 4, 4, 5 }, entries.Select(e => e.InodeNumber).ToArray());
        Assert.AreEqual(new DeviceId(5, 1), entries[^1].Device);
        foreach (var entry in entries)
        {
            Assert.AreEqual(0u, entry.Uid);
            Assert.AreEqual(0u, entry.Gid);
            Assert.AreEqual(default(DeviceId), entry.Dev);
            Assert.AreEqual(Timestamp, entry.ModificationTime);
            Assert.AreEqual((UnixFileMode)0xfff, entry.Mode);
            var original = entry.Name == "." ? source.RootDirectory : source.GetEntry("/" + entry.Name);
            Assert.AreEqual(100u, original.Uid);
            Assert.AreEqual(501u, original.Gid);
            Assert.AreEqual(new DeviceId(8, 100), original.Dev);
            Assert.AreEqual(DateTimeOffset.UnixEpoch.AddDays(100), original.LastModifiedTime);
        }
    }

    [TestMethod]
    public void LocalLinksWriteDataOnlyOnLastOccurrenceAndReuseScratch()
    {
        var fs = new UnixInMemoryFileSystem();
        var root = fs.CreateDirectory("/sub");
        int calls = 0;
        var file = root.CreateFile("a", new UnixFileContent(() => { calls++; return "content"; }));
        root.CreateHardLink("d/b", file, true);
        fs.CreateHardLink("/outside", file);
        root.CreateFile("c", "a longer string");
        root.CreateFile("e", new byte[] { 42 });
        root.CreateFile("f", "x");
        root.CreateFile("g");
        using var image = new MemoryStream();
        using (var writer = new CpioWriter(image, true)) root.WriteTo(writer, new CpioWriteOptions());
        Assert.AreEqual(1, calls);
        image.Position = 0;
        using var reader = new CpioReader(image);
        var entries = ReadEntries(reader);
        var first = entries.Single(e => e.Name == "a");
        var last = entries.Single(e => e.Name == "d/b");
        Assert.AreEqual(2u, first.InodeNumber);
        Assert.AreEqual(first.InodeNumber, last.InodeNumber);
        Assert.AreEqual(2u, first.HardLinkCount);
        Assert.AreEqual(2u, last.HardLinkCount);
        Assert.AreEqual(0u, first.Length);
        Assert.AreEqual(7u, last.Length);
        Assert.AreEqual("content", new StreamReader(last.DataStream!).ReadToEnd());
        Assert.AreEqual(42, entries.Single(e => e.Name == "e").DataStream!.ReadByte());
        Assert.AreEqual("x", new StreamReader(entries.Single(e => e.Name == "f").DataStream!).ReadToEnd());
        Assert.AreEqual(0u, entries.Single(e => e.Name == "g").Length);
    }

    [TestMethod]
    public void CopiedDirectoryUsesOrdinalNameOrder()
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/src/a");
        fs.CreateFile("/src/Z");
        fs.CopyEntry("/src", "/copy", UnixCopyMode.Recursive);
        using var buffer = new MemoryStream();
        using (var writer = new CpioWriter(buffer, true)) ((UnixDirectory)fs.GetEntry("/copy")).WriteTo(writer, new());
        buffer.Position = 0;
        using var reader = new CpioReader(buffer);
        CollectionAssert.AreEqual(new[] { ".", "Z", "a" }, ReadEntries(reader).Select(e => e.Name).ToArray());
    }

    [TestMethod]
    public void OptOutPreservesOriginalInodeAndDevice()
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/gone").Delete();
        var file = fs.CreateFile("/file", "abc");
        file.Dev = new DeviceId(3, 9);
        var image = Write(fs, new() { NormalizeInodeNumbers = false, DeterministicOrder = false });
        CollectionAssert.AreEqual(Write(fs, null), image);
        using var reader = new CpioReader(new MemoryStream(image));
        var entry = ReadEntries(reader)[1];
        Assert.AreEqual((uint)file.Inode.Index, entry.InodeNumber);
        Assert.AreEqual(file.Dev, entry.Dev);
    }

    [TestMethod]
    [DataRow(-1L)]
    [DataRow(4294967296L)]
    public void InvalidTimestampDoesNotStartArchive(long seconds)
    {
        using var buffer = new MemoryStream();
        using var writer = new CpioWriter(buffer, true);
        var fs = new UnixInMemoryFileSystem();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => fs.WriteTo(writer,
            new() { NormalizedTimestamp = DateTimeOffset.FromUnixTimeSeconds(seconds) }));
        Assert.AreEqual(0L, buffer.Length);
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(4294967295L)]
    public void TimestampLimitsAreInclusive(long seconds)
    {
        var timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds);
        var image = Write(new(), new() { NormalizedTimestamp = timestamp });
        using var reader = new CpioReader(new MemoryStream(image));
        Assert.IsTrue(reader.TryGetNextEntry(out var entry));
        Assert.AreEqual(timestamp, entry.ModificationTime);
    }

    [TestMethod]
    public void ByteArrayExportDoesNotAllocateAnotherPayload()
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/large", new byte[4 * 1024 * 1024]);
        using var writer = new CpioWriter(Stream.Null, true);
        var options = new CpioWriteOptions();
        fs.WriteTo(writer, options);
        long before = GC.GetAllocatedBytesForCurrentThread();
        fs.WriteTo(writer, options);
        Assert.IsLessThan(256 * 1024L, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static byte[] Write(UnixInMemoryFileSystem fs, CpioWriteOptions? options)
    {
        using var buffer = new MemoryStream();
        using (var writer = new CpioWriter(buffer, true)) fs.WriteTo(writer, options);
        return buffer.ToArray();
    }

    private static List<CpioEntry> ReadEntries(CpioReader reader)
    {
        var entries = new List<CpioEntry>();
        while (reader.TryGetNextEntry(out var entry)) entries.Add(entry);
        return entries;
    }
}
