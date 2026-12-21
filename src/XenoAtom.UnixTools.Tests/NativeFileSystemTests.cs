// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using XenoAtom.UnixTools.Cpio;
using XenoAtom.UnixTools.Erofs;
using XenoAtom.UnixTools.Tar;

namespace XenoAtom.UnixTools.Tests;

[TestClass]
public class NativeFileSystemTests
{
    [TestMethod]
    [TestCategory("Native")]
    public async Task ExchangeImagesWithLinuxTools()
    {
        string? mode = Environment.GetEnvironmentVariable("UNIXTOOLS_NATIVE");
        if (string.IsNullOrEmpty(mode))
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
                Assert.Inconclusive("Set UNIXTOOLS_NATIVE=docker or local for Linux interop tests.");
            mode = "docker";
        }

        var temp = Directory.CreateTempSubdirectory("unixtools-");
        try
        {
            string PathTo(string name) => Path.Combine(temp.FullName, name);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "native-checks.sh"), PathTo("checks.sh"));
            var data = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("abcdefghi\n", 822)))[..8213];
            var fs = new UnixInMemoryFileSystem();
            var file = fs.CreateFile("/dir/file", "hello");
            fs.CreateHardLink("/link", file);
            fs.CreateSymbolicLink("/symlink", "dir/file");
            fs.CreateSpecialFile("/pipe", UnixFileKind.NamedPipe);
            fs.CreateFile("/data", data);
            using (var cpio = new CpioWriter(File.Create(PathTo("managed.cpio"))))
                fs.WriteTo(cpio, new CpioWriteOptions { NormalizedTimestamp = DateTimeOffset.UnixEpoch, NormalizeOwnershipToRoot = true });

            using (var tar = new TarWriter(File.Create(PathTo("managed.tar"))))
                fs.WriteTo(tar, new TarWriteOptions { NormalizedTimestamp = DateTimeOffset.UnixEpoch, NormalizeOwnershipToRoot = true });

            var mixed = new byte[200_123];
            new Random(42).NextBytes(mixed.AsSpan(65536, 65536));
            File.WriteAllBytes(PathTo("mixed"), mixed);
            fs.CreateFile("/mixed", mixed);
            file.Inode.ExtendedAttributes.Add("user.note", "example"u8.ToArray());
            for (int i = 0; i < 300; i++) fs.CreateFile($"/many/{i}", i.ToString());
            foreach (bool inline in new[] { false, true })
            {
                ErofsImageBuilder.WriteToFile(fs, PathTo($"managed-{inline}.erofs"), new() { InlineData = inline });
            }

            foreach (var codec in new[] { ErofsCompressionKind.Deflate, ErofsCompressionKind.Zstandard })
            {
                var result = ErofsImageBuilder.WriteToFile(fs, PathTo($"managed-{codec}.erofs"), new() { Compression = codec });
                Assert.IsLessThan(new FileInfo(PathTo("managed-True.erofs")).Length, result.TotalBytes);
            }

            var info = new ProcessStartInfo { WorkingDirectory = temp.FullName, RedirectStandardOutput = true, RedirectStandardError = true };
            switch (mode)
            {
                case "docker":
                    info.FileName = "docker";
                    foreach (var arg in new[] { "run", "--rm", "-v", temp.FullName + ":/images", "-w", "/images",
                        "debian:trixie-slim", "sh", "-ec", "apt-get update -qq; DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends erofs-utils cpio attr >/dev/null; sh checks.sh" })
                        info.ArgumentList.Add(arg);
                    break;
                case "local":
                    info.FileName = "sh";
                    info.ArgumentList.Add("checks.sh");
                    break;
                default:
                    Assert.Fail("Expected UNIXTOOLS_NATIVE=docker or local.");
                    break;
            }

            using var process = Process.Start(info)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }
            Assert.AreEqual(0, process.ExitCode, (await stdout) + (await stderr));

            using (var cpio = new CpioReader(File.OpenRead(PathTo("native.cpio"))))
            {
                var imported = new UnixInMemoryFileSystem();
                imported.ReadFrom(cpio);
                Verify(imported, data);
            }
            using (var tar = new TarReader(File.OpenRead(PathTo("native.tar"))))
            {
                var imported = new UnixInMemoryFileSystem();
                imported.ReadFrom(tar);
                Verify(imported, data);
                Assert.AreEqual("./dir/file", ((UnixSymbolicLink)imported.GetEntry("/symlink")).Target);
            }
            foreach (var name in new[] { "plain", "chunked", "lz4", "big", "full", "deflate", "zstd" })
            {
                if (name == "zstd" && mode == "local" && !File.Exists(PathTo("zstd.erofs"))) continue;
                Console.WriteLine($"Reading native {name} image");
                using var reader = new ErofsReader(File.OpenRead(PathTo(name + ".erofs")));
                Assert.AreEqual("sample", reader.VolumeName);
                Assert.AreEqual(Guid.Parse("11111111-2222-3333-4444-555555555555"), reader.VolumeId);
                Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1234567890), reader.BuildTime);
                var imported = new UnixInMemoryFileSystem();
                imported.ReadFrom(reader);
                Verify(imported, data);
                CollectionAssert.AreEqual(mixed, ((UnixFile)imported.GetEntry("/mixed")).ReadAllBytes(), name);
                Assert.AreEqual("./dir/file", ((UnixSymbolicLink)imported.GetEntry("/symlink")).Target);
                if (mode == "docker")
                    CollectionAssert.AreEqual("example"u8.ToArray(), imported.GetEntry("/dir/file").Inode.ExtendedAttributes["user.note"]);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void Verify(UnixInMemoryFileSystem fs, byte[] data)
    {
        Assert.AreSame(fs.GetEntry("/dir/file").Inode, fs.GetEntry("/link").Inode);
        Assert.AreEqual(UnixFileKind.NamedPipe, fs.GetEntry("/pipe").FileKind);
        using var buffer = new MemoryStream();
        ((UnixFile)fs.GetEntry("/data")).Content.CopyTo(buffer);
        CollectionAssert.AreEqual(data, buffer.ToArray());
        buffer.SetLength(0);
        ((UnixFile)fs.GetEntry("/link")).Content.CopyTo(buffer);
        CollectionAssert.AreEqual("hello"u8.ToArray(), buffer.ToArray());
    }
}
