using NUnit.Framework;
using System.Buffers.Binary;
using System.Text;
using System.Threading.Tasks;
using Alco.IO;

namespace Alco.IO.Test;

/// <summary>
/// Unit tests for package building and reading using in-memory byte arrays.
/// </summary>
public sealed class TestPackage
{
    /// <summary>
    /// Builds a package with a single file and reads it back.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void BuildAndRead_SingleFile(bool useStream)
    {
        var builder = new PackageBuilder<PackageMeta>();
        byte[] content = Encoding.UTF8.GetBytes("hello");
        builder.AddOrUpdateFile("a.txt", content);

        byte[] package = builder.Build();
        using var stream = useStream ? new MemoryStream(package, writable: false) : null;
        using var reader = stream == null
            ? PackageReader<PackageMeta>.OpenMemory(package)
            : PackageReader<PackageMeta>.OpenStream(stream);
        Assert.That(reader.TryGetEntry("a.txt", out var entry), Is.True);
        Assert.That(entry!.Size, Is.EqualTo(content.Length));

        byte[] buffer = new byte[content.Length];
        reader.ReadByEntry(entry, buffer);
        Assert.That(buffer, Is.EqualTo(content));
    }

    /// <summary>
    /// Multiple threads reading the same file concurrently should return identical data.
    /// </summary>
    [Test]
    public void ConcurrentRead_SameFile()
    {
        var builder = new PackageBuilder<PackageMeta>();
        byte[] data = new byte[256 * 1024];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i & 0xFF);
        builder.AddOrUpdateFile("same.bin", data);

        byte[] package = builder.Build();
        using var reader = PackageReader<PackageMeta>.OpenMemory(package);
        Assert.That(reader.TryGetEntry("same.bin", out var entry), Is.True);

        Parallel.For(0, 64, _ =>
        {
            var buf = new byte[data.Length];
            reader.ReadByEntry(entry!, buf);
            Assert.That(buf.AsSpan().SequenceEqual(data), Is.True);
        });
    }

    /// <summary>
    /// Multiple threads reading different files concurrently should each get the correct content.
    /// </summary>
    [Test]
    public void ConcurrentRead_DifferentFiles()
    {
        var builder = new PackageBuilder<PackageMeta>();
        var names = new List<string>();
        var original = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (int i = 0; i < 16; i++)
        {
            string name = $"file_{i}.dat";
            var bytes = new byte[4096 + i * 10];
            for (int j = 0; j < bytes.Length; j++) bytes[j] = (byte)((i + j) & 0xFF);
            builder.AddOrUpdateFile(name, bytes);
            names.Add(name);
            original[name] = bytes;
        }

        byte[] package = builder.Build();
        using var reader = PackageReader<PackageMeta>.OpenMemory(package);

        // Pre-resolve entries to avoid lookup cost inside the parallel loop
        var entries = new List<PackageEntry>();
        foreach (var n in names)
        {
            Assert.That(reader.TryGetEntry(n, out var e), Is.True);
            entries.Add(e!);
        }

        Parallel.ForEach(entries, e =>
        {
            var buf = new byte[e.Size];
            reader.ReadByEntry(e, buf);
            Assert.That(buf, Is.EqualTo(original[e.Name]));
        });
    }

    /// <summary>
    /// Builds a package with multiple files and verifies contents and independence.
    /// </summary>
    [Test]
    public void BuildAndRead_MultipleFiles()
    {
        var builder = new PackageBuilder<PackageMeta>();
        byte[] a = Encoding.ASCII.GetBytes("AAA");
        byte[] b = Encoding.ASCII.GetBytes("BBBB");
        byte[] c = Encoding.ASCII.GetBytes("CC");

        builder.AddOrUpdateFile("a.bin", a);
        builder.AddOrUpdateFile("b.bin", b);
        builder.AddOrUpdateFile("c.bin", c);

        byte[] package = builder.Build();

        using var reader = PackageReader<PackageMeta>.OpenMemory(package);

        Assert.That(reader.TryGetEntry("a.bin", out var ea), Is.True);
        Assert.That(reader.TryGetEntry("b.bin", out var eb), Is.True);
        Assert.That(reader.TryGetEntry("c.bin", out var ec), Is.True);

        var ba = new byte[a.Length];
        var bb = new byte[b.Length];
        var bc = new byte[c.Length];
        reader.ReadByEntry(ea!, ba);
        reader.ReadByEntry(eb!, bb);
        reader.ReadByEntry(ec!, bc);

        Assert.That(ba, Is.EqualTo(a));
        Assert.That(bb, Is.EqualTo(b));
        Assert.That(bc, Is.EqualTo(c));
    }

    /// <summary>
    /// Updating an existing file should replace content and size.
    /// </summary>
    [Test]
    public void UpdateFile_OverridesContentAndSize()
    {
        var builder = new PackageBuilder<PackageMeta>();
        builder.AddOrUpdateFile("x.dat", new byte[] { 1, 2, 3 });
        builder.AddOrUpdateFile("x.dat", new byte[] { 9, 9 });

        byte[] package = builder.Build();
        using var reader = PackageReader<PackageMeta>.OpenMemory(package);
        Assert.That(reader.TryGetEntry("x.dat", out var e), Is.True);
        Assert.That(e!.Size, Is.EqualTo(2));

        var buf = new byte[2];
        reader.ReadByEntry(e, buf);
        Assert.That(buf, Is.EqualTo(new byte[] { 9, 9 }));
    }

    /// <summary>
    /// Remove and Clear should affect the built package accordingly.
    /// </summary>
    [Test]
    public void RemoveAndClear_Behavior()
    {
        var builder = new PackageBuilder<PackageMeta>();
        builder.AddOrUpdateFile("a", new byte[] { 1 });
        builder.AddOrUpdateFile("b", new byte[] { 2 });
        builder.RemoveFile("a");

        byte[] package = builder.Build();
        using var reader = PackageReader<PackageMeta>.OpenMemory(package);
        Assert.That(reader.TryGetEntry("a", out _), Is.False);
        Assert.That(reader.TryGetEntry("b", out var eb), Is.True);
        var bb = new byte[1];
        reader.ReadByEntry(eb!, bb);
        Assert.That(bb[0], Is.EqualTo(2));

        builder.Clear();
        byte[] emptyPackage = builder.Build();
        using var reader2 = PackageReader<PackageMeta>.OpenMemory(emptyPackage);
        Assert.That(reader2.TryGetEntry("b", out _), Is.False);
    }

    /// <summary>
    /// Reader should validate buffer size when reading by entry.
    /// </summary>
    [Test]
    public void ReadByEntry_BufferSizeMustMatch()
    {
        var builder = new PackageBuilder<PackageMeta>();
        builder.AddOrUpdateFile("f", new byte[] { 1, 2, 3, 4 });
        byte[] package = builder.Build();

        using var reader = PackageReader<PackageMeta>.OpenMemory(package);
        Assert.That(reader.TryGetEntry("f", out var e), Is.True);

        // smaller buffer than entry size
        Assert.Throws<ArgumentException>(() => reader.ReadByEntry(e!, new byte[3]));
    }

    /// <summary>
    /// PackageFileSource.TryGetStream should return a working stream that supports seeking and reading.
    /// </summary>
    [Test]
    public void PackageFileSource_TryGetStream()
    {
        var builder = new PackageBuilder<PackageMeta>();
        byte[] originalData = Encoding.UTF8.GetBytes("Hello, World! This is a test file.");
        builder.AddOrUpdateFile("test.txt", originalData);

        byte[] package = builder.Build();

        using var source = new PackageFileSource<PackageMeta>(new MemoryStream(package), "test_package");

        // Test successful stream creation
        Assert.That(source.TryGetStream("test.txt", out var stream, out var failureReason), Is.True);
        Assert.That(stream, Is.Not.Null);
        Assert.That(failureReason, Is.Null);

        // Test stream properties
        Assert.That(stream!.CanRead, Is.True);
        Assert.That(stream.CanSeek, Is.True);
        Assert.That(stream.CanWrite, Is.False);
        Assert.That(stream.Length, Is.EqualTo(originalData.Length));

        // Test reading from beginning
        stream.Position = 0;
        byte[] buffer = new byte[originalData.Length];
        int bytesRead = stream.Read(buffer, 0, buffer.Length);
        Assert.That(bytesRead, Is.EqualTo(originalData.Length));
        Assert.That(buffer, Is.EqualTo(originalData));

        // Test seeking and partial reading
        stream.Seek(7, SeekOrigin.Begin); // Skip "Hello, "
        byte[] partialBuffer = new byte[5];
        bytesRead = stream.Read(partialBuffer, 0, 5);
        Assert.That(bytesRead, Is.EqualTo(5));
        Assert.That(Encoding.UTF8.GetString(partialBuffer), Is.EqualTo("World"));

        // Test seeking from end
        stream.Seek(-6, SeekOrigin.End); // Last 6 characters: " file."
        byte[] endBuffer = new byte[6];
        bytesRead = stream.Read(endBuffer, 0, 6);
        Assert.That(bytesRead, Is.EqualTo(6));
        Assert.That(Encoding.UTF8.GetString(endBuffer), Is.EqualTo(" file."));

        // Test reading beyond end
        stream.Seek(0, SeekOrigin.End);
        bytesRead = stream.Read(buffer, 0, 10);
        Assert.That(bytesRead, Is.EqualTo(0));

        stream.Dispose();

        // Test failed stream creation
        Assert.That(source.TryGetStream("nonexistent.txt", out stream, out failureReason), Is.False);
        Assert.That(stream, Is.Null);
        Assert.That(failureReason, Is.Not.Null.And.Not.Empty);
    }

    /// <summary>
    /// PackageFileSource streams should be thread-safe and independent.
    /// </summary>
    [Test]
    public void PackageFileSource_StreamConcurrency()
    {
        var builder = new PackageBuilder<PackageMeta>();
        byte[] data = new byte[1024];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)i;
        builder.AddOrUpdateFile("data.bin", data);

        byte[] package = builder.Build();

        using var source = new PackageFileSource<PackageMeta>(new MemoryStream(package), "test_package");

        // Test multiple concurrent streams
        Parallel.For(0, 8, i =>
        {
            Assert.That(source.TryGetStream("data.bin", out var stream, out var failureReason), Is.True);
            Assert.That(stream, Is.Not.Null);

            using (stream!)
            {
                // Each stream should read independently
                byte[] buffer = new byte[data.Length];
                int bytesRead = stream.Read(buffer, 0, buffer.Length);
                Assert.That(bytesRead, Is.EqualTo(data.Length));
                Assert.That(buffer, Is.EqualTo(data));

                // Test seeking to different positions
                stream.Seek(i * 100, SeekOrigin.Begin);
                if (stream.Position < data.Length)
                {
                    int singleByte = stream.ReadByte();
                    Assert.That(singleByte, Is.EqualTo((byte)(i * 100)));
                }
            }
        });
    }

    /// <summary>
    /// Reader should reject packages with invalid magic number.
    /// </summary>
    [Test]
    public void InvalidMagic_Rejected()
    {
        var builder = new PackageBuilder<PackageMeta>();
        builder.AddOrUpdateFile("test.txt", Encoding.UTF8.GetBytes("test"));

        byte[] package = builder.Build();

        // Corrupt the magic number
        package[0] = (byte)'x';
        package[1] = (byte)'x';
        package[2] = (byte)'x';
        package[3] = (byte)'x';

        Assert.Throws<InvalidDataException>(() => PackageReader<PackageMeta>.OpenMemory(package));
    }

    /// <summary>Rejects legacy or non-APKB metadata even when the plaintext package header is valid.</summary>
    [TestCase("00000000", TestName = "RejectsLegacyMetadata")]
    [TestCase("4E4F504501000000110000000000000000", TestName = "RejectsNonApkbMetadata")]
    public void RejectsNonPackedMetadata(string metadataHex)
    {
        byte[] meta = Convert.FromHexString(metadataHex);
        byte[] package = new byte[12 + meta.Length];
        "alco"u8.CopyTo(package);
        BinaryPrimitives.WriteInt64LittleEndian(package.AsSpan(4), meta.Length);
        meta.CopyTo(package, 12);

        Assert.Throws<InvalidDataException>(() => PackageReader<PackageMeta>.OpenMemory(package));
        using var stream = new MemoryStream(package, writable: false);
        Assert.Throws<InvalidDataException>(() => PackageReader<PackageMeta>.OpenStream(stream));
    }

    /// <summary>Rejects plaintext and encrypted section lengths that overflow offset addition.</summary>
    [TestCase(long.MaxValue)]
    [TestCase(-1L)]
    public void RejectsOversizedMetaSection(long headerField)
    {
        byte[] package = new byte[12];
        "alco"u8.CopyTo(package);
        BinaryPrimitives.WriteInt64LittleEndian(package.AsSpan(4), headerField);

        InvalidDataException? error = Assert.Throws<InvalidDataException>(
            () => PackageReader<PackageMeta>.OpenMemory(package, new byte[32]));
        Assert.That(error!.Message, Does.Contain("Meta section exceeds package length"));
    }
}

