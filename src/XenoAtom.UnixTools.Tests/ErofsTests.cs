// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using static System.Buffers.Binary.BinaryPrimitives;
using XenoAtom.UnixTools.Erofs;

namespace XenoAtom.UnixTools.Tests;

[TestClass]
public class ErofsTests
{
    private static readonly DateTimeOffset Time = DateTimeOffset.UnixEpoch.AddTicks(12_345_678_901);
    private const int Block = ErofsImageBuilder.BlockSize;

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void MetadataAndSubtreeRoundTrip(bool inline)
    {
        var fs = new UnixInMemoryFileSystem();
        var dir = fs.CreateDirectory("/source");
        var file = dir.CreateFile("test", "regular");
        file.Uid = 123456;
        file.Gid = uint.MaxValue;
        file.Mode = (UnixFileMode)0xfff;
        file.LastModifiedTime = Time;
        file.Inode.ExtendedAttributes.Add("user.binary", [0, 255, 0]);
        file.Inode.ExtendedAttributes.Add("security.capability", new byte[Block + 1]);
        var sub = dir.CreateDirectory("子");
        sub.CreateHardLink("hard", file);
        fs.CreateHardLink("/outside", file);
        var symlink = dir.CreateSymbolicLink("link", "../test");
        symlink.Target = "./abc/../test";
        symlink.Mode = UnixFileMode.UserExecute;
        dir.CreateHardLink("linked-link", symlink);
        dir.CreateDevice("char", UnixFileKind.CharacterSpecialDevice, new DeviceId(0xfff, 0xfffff));
        dir.CreateDevice("block", UnixFileKind.BlockSpecialDevice, new DeviceId(8, 257));
        dir.CreateSpecialFile("pipe", UnixFileKind.NamedPipe);
        dir.CreateSpecialFile("socket", UnixFileKind.Socket);
        var uuid = Guid.NewGuid();
        using var buffer = new MemoryStream();
        buffer.Write(new byte[17]);
        using (var writer = new ErofsWriter(buffer, new() { InlineData = inline, VolumeName = "hello 🪐", VolumeId = uuid }, true))
        {
            var result = dir.WriteTo(writer);
            Assert.AreEqual(buffer.Length - 17, result.TotalBytes);
            Assert.AreEqual(8, result.InodeCount);
            Assert.AreEqual(1, result.FileCount);
            Assert.AreEqual(2, result.DirectoryCount);
            Assert.ThrowsExactly<InvalidOperationException>(() => dir.WriteTo(writer));
        }
        var imported = new UnixInMemoryFileSystem();
        var destination = imported.CreateDirectory("/dest");
        buffer.Position = 17;
        using (var reader = new ErofsReader(buffer))
        {
            Assert.AreEqual("hello 🪐", reader.VolumeName);
            Assert.AreEqual(uuid, reader.VolumeId);
            Assert.AreEqual(8ul, reader.InodeCount);
            Assert.IsTrue(reader.TryGetNextEntry(out var root));
            Assert.AreEqual(".", root.Name);
            Assert.AreEqual(3u, root.HardLinkCount);
            Assert.AreEqual(2u, reader.GetEntry("/子/hard").HardLinkCount);
            Assert.ThrowsExactly<FileNotFoundException>(() => reader.GetEntry("/outside"));
            destination.ReadFrom(reader);
            Assert.ThrowsExactly<InvalidOperationException>(() => destination.ReadFrom(reader));
            destination.ReadFrom(reader, overwrite: true);
        }
        Assert.IsFalse(buffer.CanRead);
        var copy = (UnixFile)destination["test"];
        Assert.AreEqual("regular", copy.ReadAllText());
        Assert.AreSame(copy.Inode, destination["子/hard"].Inode);
        Assert.AreEqual(file.Mode, copy.Mode);
        Assert.AreEqual(file.Uid, copy.Uid);
        Assert.AreEqual(file.Gid, copy.Gid);
        Assert.AreEqual(Time, copy.LastModifiedTime);
        foreach (var (key, value) in file.Inode.ExtendedAttributes) CollectionAssert.AreEqual(value, copy.Inode.ExtendedAttributes[key]);
        Assert.AreSame(destination["link"].Inode, destination["linked-link"].Inode);
        Assert.AreEqual(UnixFileMode.UserExecute, destination["link"].Mode);
        Assert.AreEqual(symlink.Target, ((UnixSymbolicLink)destination["link"]).Target);
        Assert.AreEqual(new DeviceId(0xfff, 0xfffff), ((UnixDeviceFile)destination["char"]).Device);
        Assert.AreEqual(new DeviceId(8, 257), ((UnixDeviceFile)destination["block"]).Device);
        Assert.AreEqual(UnixFileKind.NamedPipe, destination["pipe"].FileKind);
        Assert.AreEqual(UnixFileKind.Socket, destination["socket"].FileKind);
    }

    [TestMethod]
    [DataRow(ErofsCompressionKind.None)]
    [DataRow(ErofsCompressionKind.Deflate)]
    [DataRow(ErofsCompressionKind.Zstandard)]
    public void RandomAccessAtBoundaries(ErofsCompressionKind codec)
    {
        var fs = new UnixInMemoryFileSystem();
        var random = new Random(0);
        var files = new Dictionary<string, byte[]>();
        foreach (int length in new[] { 0, 1, 31, 32, 33, 4029, 4032, 4095, 4096, 4097, 8192, 8193, 65535, 65536, 65537, 200123 })
        {
            var bytes = new byte[length];
            if (length > 100000) random.NextBytes(bytes.AsSpan(65536, 65536));
            else if (length < 8192) random.NextBytes(bytes);
            else bytes.AsSpan().Fill(123);
            string name = "/" + length;
            files.Add(name, bytes);
            fs.CreateFile(name, bytes);
        }
        var image = Build(fs, new() { Compression = codec });
        if (codec != ErofsCompressionKind.None)
        {
            Assert.AreEqual(codec == ErofsCompressionKind.Zstandard ? 8 : 4, (int)image[1024 + 84]);
        }
        using var reader = new ErofsReader(new ShortReads(image));
        using var concurrent = reader.GetEntry("/200123").OpenRead();
        foreach (var (name, bytes) in files)
        {
            using var stream = reader.GetEntry(name).OpenRead();
            Assert.AreEqual(bytes.LongLength, stream.Length);
            Assert.IsFalse(stream.CanWrite);
            Assert.AreEqual(bytes.LongLength, stream.Seek(0, SeekOrigin.End));
            Assert.AreEqual(-1, stream.ReadByte());
            Assert.ThrowsExactly<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
            stream.Position = 0;
            var actual = new byte[bytes.Length];
            stream.ReadExactly(actual);
            CollectionAssert.AreEqual(bytes, actual, name);
            for (int i = 0; i < 10 && bytes.Length > 0; i++)
            {
                int position = random.Next(bytes.Length);
                stream.Position = position;
                Assert.AreEqual((int)bytes[position], stream.ReadByte());
                concurrent.Position = 65536 + i;
                Assert.AreEqual((int)files["/200123"][65536 + i], concurrent.ReadByte());
            }
        }
        var lazy = new UnixInMemoryFileSystem();
        lazy.ReadFrom(reader, copyData: false);
        CollectionAssert.AreEqual(files["/4097"], ((UnixFile)lazy.GetEntry("/4097")).ReadAllBytes());
        reader.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => ((UnixFile)lazy.GetEntry("/4097")).ReadAllBytes());
    }

    [TestMethod]
    public void DeterministicByteOrderedDirectoriesAndCursor()
    {
        var names = Enumerable.Range(0, 900).Select(i => $"{i:0000}-é").Concat(["!first", "..not-parent", "🪐", "\ue000", new string('a', 255)]).ToArray();
        byte[] Create(IEnumerable<string> order)
        {
            var fs = new UnixInMemoryFileSystem();
            foreach (string name in order) fs.CreateFile("/" + name, name).Uid = 1234;
            return Build(fs, new() { NormalizedTimestamp = Time, NormalizeOwnershipToRoot = true });
        }
        var image = Create(names);
        CollectionAssert.AreEqual(image, Create(names.Reverse()));
        using var reader = new ErofsReader(new MemoryStream(image));
        var entries = new List<string>();
        while (reader.TryGetNextEntry(out var entry))
        {
            Assert.AreEqual(Time, entry.ModificationTime);
            Assert.AreEqual(0u, entry.Uid);
            if (entry.Name != ".") entries.Add(entry.Name);
        }
        Assert.IsFalse(reader.TryGetNextEntry(out _));
        CollectionAssert.AreEquivalent(names, entries);
        Assert.AreEqual("!first", entries[0]);
        Assert.AreEqual("🪐", entries[^1]);
        foreach (var name in names) Assert.AreEqual(name, reader.GetEntry(name).Name);
        Assert.ThrowsExactly<FileNotFoundException>(() => reader.GetEntry("missing"));
    }

    [TestMethod]
    public void FactoriesAndForwardOnlyStreams()
    {
        var fs = new UnixInMemoryFileSystem();
        var bytes = new byte[Block * 2 + 11];
        new Random(1).NextBytes(bytes);
        using var borrowed = new MemoryStream(bytes) { Position = 3 };
        fs.CreateFile("/borrowed", borrowed);
        int calls = 0;
        var owned = new MemoryStream(bytes) { Position = 4 };
        var file = fs.CreateFile("/factory", new UnixFileContent(() => { calls++; return owned; }));
        fs.CreateHardLink("/alias", file);
        fs.CreateFile("/pipe", new ForwardOnly(bytes));
        fs.CreateFile("/string", new UnixFileContent(() => "☀"));
        fs.CreateFile("/array", new UnixFileContent(() => bytes));
        using var output = new ForwardOnly();
        ErofsImageBuilder.WriteTo(fs, output);
        Assert.AreEqual(1, calls);
        Assert.IsFalse(owned.CanRead);
        Assert.AreEqual(3L, borrowed.Position);
        using var reader = new ErofsReader(new MemoryStream(output.ToArray()));
        var copy = new UnixInMemoryFileSystem();
        copy.ReadFrom(reader);
        foreach (string name in new[] { "/borrowed", "/array", "/pipe" }) CollectionAssert.AreEqual(bytes, ((UnixFile)copy.GetEntry(name)).ReadAllBytes());
        CollectionAssert.AreEqual(bytes[4..], ((UnixFile)copy.GetEntry("/alias")).ReadAllBytes());
        Assert.AreEqual("☀", ((UnixFile)copy.GetEntry("/string")).ReadAllText());
    }

    [TestMethod]
    public void StreamingDoesNotAllocateInProportionToPayload()
    {
        var fs = new UnixInMemoryFileSystem();
        var file = fs.CreateFile("/large", new MemoryStream(new byte[8 * 1024 * 1024]));
        ErofsImageBuilder.WriteTo(fs, Stream.Null);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var result = ErofsImageBuilder.WriteTo(fs, Stream.Null);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsLessThan(512 * 1024L, allocated);
        Assert.IsGreaterThan(8 * 1024 * 1024L, result.TotalBytes);
        Assert.AreEqual(0L, ((Stream)file.Content.Data!).Position);
    }

    [TestMethod]
    [DataRow(4)]
    [DataRow(8)]
    public void SparseAndRepeatedChunks(int stride)
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/data", Enumerable.Repeat((byte)42, Block).ToArray());
        var bytes = Build(fs, new() { InlineData = false, Checksum = false });
        const int file = Block + 64, map = file + 64;
        bytes[1024 + 80] = 4;
        bytes[file] = 9; // extended, chunk map
        WriteInt64LittleEndian(bytes.AsSpan(file + 8), 3 * Block);
        WriteUInt32LittleEndian(bytes.AsSpan(file + 16), stride == 8 ? 32u : 0u);
        WriteUInt32LittleEndian(bytes.AsSpan(map + stride - 4), 3);
        WriteUInt32LittleEndian(bytes.AsSpan(map + stride * 2 - 4), uint.MaxValue);
        WriteUInt32LittleEndian(bytes.AsSpan(map + stride * 3 - 4), 3);
        using var reader = new ErofsReader(new MemoryStream(bytes));
        using var stream = reader.GetEntry("/data").OpenRead();
        stream.Position = Block - 1;
        var actual = new byte[Block + 2];
        stream.ReadExactly(actual);
        Assert.AreEqual((byte)42, actual[0]);
        Assert.AreEqual((byte)42, actual[^1]);
        Assert.IsFalse(actual.AsSpan(1, Block).ContainsAnyExcept((byte)0));

        WriteUInt32LittleEndian(bytes.AsSpan(map + stride - 4), 4);
        stream.Position = 0;
        Assert.ThrowsExactly<InvalidDataException>(() => stream.ReadByte());
        if (stride == 8)
        {
            bytes[map + 2] = 1;
            Assert.ThrowsExactly<NotSupportedException>(() => stream.ReadByte());
        }
    }

    [TestMethod]
    public void RejectsUnrepresentableMetadataAndDirectoryCycles()
    {
        var fs = new UnixInMemoryFileSystem();
        var file = fs.CreateFile("/file");
        file.Inode.ExtendedAttributes["user.binary"] = new byte[65536];
        Assert.ThrowsExactly<InvalidDataException>(() => Build(fs));
        file.Inode.ExtendedAttributes.Clear();
        var device = fs.CreateDevice("/device", UnixFileKind.BlockSpecialDevice, new DeviceId(0x1000, 0));
        Assert.ThrowsExactly<InvalidDataException>(() => Build(fs));
        device.Device = new DeviceId(8, 0);
        fs.CreateHardLink("/cycle", fs.RootDirectory);
        Assert.ThrowsExactly<InvalidDataException>(() => Build(fs));
    }

    [TestMethod]
    public void AtomicFileAndInvalidInputs()
    {
        var fs = new UnixInMemoryFileSystem();
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(temp.FullName, "disk.erofs");
            ErofsImageBuilder.WriteToFile(fs, path);
            var expected = File.ReadAllBytes(path);
            fs.CreateFile("/" + new string('é', 128));
            Assert.ThrowsExactly<InvalidDataException>(() => ErofsImageBuilder.WriteToFile(fs, path));
            CollectionAssert.AreEqual(expected, File.ReadAllBytes(path));
            Assert.AreEqual(1, temp.GetFiles().Length);
            Assert.ThrowsExactly<ArgumentException>(() => Build(fs, new() { VolumeName = "123456789012345é" }));
            Assert.ThrowsExactly<ArgumentException>(() => new ErofsReader(new ForwardOnly([])));
            Assert.ThrowsExactly<ArgumentException>(() => new ErofsWriter(new MemoryStream([], writable: false)));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void RejectsCorruptImagesBeforeReadingOutsideTheImage()
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/ab", "file");
        var image = Build(fs);
        image[1050] ^= 1;
        Assert.ThrowsExactly<InvalidDataException>(() => new ErofsReader(new MemoryStream(image)));
        var plain = Build(fs, new() { Checksum = false, InlineData = false });
        const int sb = 1024, dir = 2 * Block, file = Block + 64;
        void Corrupt(Action<byte[]> mutation)
        {
            var bad = (byte[])plain.Clone();
            mutation(bad);
            Assert.ThrowsExactly<InvalidDataException>(() =>
            {
                using var reader = new ErofsReader(new MemoryStream(bad));
                new UnixInMemoryFileSystem().ReadFrom(reader);
            });
        }
        Corrupt(b => b[sb] = 0);
        Corrupt(b => b[sb + 12] = 31);
        Corrupt(b => b[sb + 36] = 200);
        Corrupt(b => b[sb + 36] = 0);
        Corrupt(b => b[sb + 16] = 0);
        Corrupt(b => WriteUInt64LittleEndian(b.AsSpan(file + 8), ulong.MaxValue));
        Corrupt(b => WriteUInt32LittleEndian(b.AsSpan(file + 16), uint.MaxValue));
        Corrupt(b => WriteUInt16LittleEndian(b.AsSpan(dir + 8), 11));
        Corrupt(b => WriteUInt16LittleEndian(b.AsSpan(dir + 20), 0xffff));
        Corrupt(b => b[dir + 39] = (byte)'/');
        Corrupt(b => b[dir + 39] = 0xff);
        Corrupt(b => b[dir + 34] = 2);
        Corrupt(b => WriteUInt64LittleEndian(b.AsSpan(dir + 24), ulong.MaxValue));
        Corrupt(b => { b[dir + 24] = 0; b[dir + 34] = 2; });
        Corrupt(b => b[dir] = 2);
        Corrupt(b => WriteUInt32LittleEndian(b.AsSpan(file + 40), 1_000_000_000));
        plain[sb + 81] = 1;
        Assert.ThrowsExactly<NotSupportedException>(() => new ErofsReader(new MemoryStream(plain)));
        Assert.ThrowsExactly<InvalidDataException>(() => new ErofsReader(new MemoryStream(new byte[1100])));
    }

    private static byte[] Build(UnixInMemoryFileSystem fs, ErofsBuildOptions? options = null)
    {
        using var image = new MemoryStream();
        ErofsImageBuilder.WriteTo(fs, image, options);
        return image.ToArray();
    }

    private sealed class ShortReads(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(17, buffer.Length)]);
    }

    private sealed class ForwardOnly : MemoryStream
    {
        public ForwardOnly() : base(128 * 1024) { }
        public ForwardOnly(byte[] data) : base(data) { }
        public override bool CanSeek => false;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Length => throw new NotSupportedException();
    }
}
