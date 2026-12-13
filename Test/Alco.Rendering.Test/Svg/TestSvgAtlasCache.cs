using System.Numerics;
using System.Text;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.IO;
using NUnit.Framework;

namespace Alco.Rendering.Test;

/// <summary>Tests dynamic shelf-packed <see cref="SvgAtlasCache"/> allocation, reuse, fallback, and batched GPU rasterization.</summary>
[TestFixture]
public unsafe class TestSvgAtlasCache
{
    private static readonly SvgIcon GreenRectIcon = new(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32">
          <rect x="2" y="2" width="28" height="28" fill="#00ff00"/>
        </svg>
        """);

    private static readonly SvgIcon RedCircleIcon = new(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32">
          <circle cx="16" cy="16" r="12" fill="#ff0000"/>
        </svg>
        """);

    private static readonly SvgIcon BlueSquareIcon = new(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32">
          <rect x="4" y="4" width="24" height="24" fill="#0080ff"/>
        </svg>
        """);

    private static readonly SvgIcon InvalidIcon = new("<svg><broken");

    /// <summary>Verifies <see cref="SvgAtlasCacheOptions"/> default values and constructors.</summary>
    [Test]
    public void Options_DefaultsMatchExpectedValues()
    {
        SvgAtlasCacheOptions defaultStatic = SvgAtlasCacheOptions.Default;
        SvgAtlasCacheOptions defaultCtor = new();
        SvgAtlasCacheOptions initCtor = new() { PageSize = 256 };
        SvgAtlasCacheOptions posCtor = new(512, 4, 2);

        Assert.Multiple(() =>
        {
            Assert.That(defaultStatic.PageSize, Is.EqualTo(1024));
            Assert.That(defaultStatic.MaxPages, Is.EqualTo(8));
            Assert.That(defaultStatic.Gutter, Is.EqualTo(1));
            Assert.That(defaultCtor, Is.EqualTo(defaultStatic));
            Assert.That(initCtor.PageSize, Is.EqualTo(256));
            Assert.That(initCtor.MaxPages, Is.EqualTo(8));
            Assert.That(initCtor.Gutter, Is.EqualTo(1));
            Assert.That(posCtor.PageSize, Is.EqualTo(512));
            Assert.That(posCtor.MaxPages, Is.EqualTo(4));
            Assert.That(posCtor.Gutter, Is.EqualTo(2));
        });
    }

    /// <summary>Verifies quantized pixel bucket rounding and intrinsic SVG size queries.</summary>
    [Test]
    public void QuantizeSize_AndTryGetNativeSize_BehaveAsExpected()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SvgAtlasCache.QuantizeSize(0f), Is.EqualTo(0u));
            Assert.That(SvgAtlasCache.QuantizeSize(1f), Is.EqualTo(32u));
            Assert.That(SvgAtlasCache.QuantizeSize(32f), Is.EqualTo(32u));
            Assert.That(SvgAtlasCache.QuantizeSize(32.1f), Is.EqualTo(64u));
            Assert.That(SvgAtlasCache.QuantizeSize(99999f), Is.EqualTo(SvgRenderer.MaxTextureSize));
        });

        using RenderingTestHost host = Utility.CreateRenderingSystem(GraphicsBackend.NoGPU);
        using SvgAtlasCache cache = new(host.RenderingSystem);

        Assert.That(cache.TryGetNativeSize(GreenRectIcon, out Vector2 size), Is.True);
        Assert.That(size, Is.EqualTo(new Vector2(32f, 32f)));
        Assert.That(cache.TryGetNativeSize(null, out _), Is.False);
        Assert.That(cache.TryGetNativeSize(InvalidIcon, out _), Is.False);
    }

    /// <summary>Verifies cache hits return identical entries and page overflow falls back to standalone textures.</summary>
    [Test]
    public void TryGetOrEnqueue_ReusesCachedEntries_AndFallsBackWhenPagesFull()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem(GraphicsBackend.NoGPU);
        using SvgAtlasCache cache = new(
            host.RenderingSystem,
            options: new SvgAtlasCacheOptions(pageSize: 64, maxPages: 1, gutter: 1));
        RenderContext context = new(host.RenderingSystem);
        try
        {
            // Cell size = 30 + 2 = 32 -> 2x2 tiles fit on one 64x64 page (slots 1..4).
            Assert.That(cache.TryGetOrEnqueue(GreenRectIcon, 30, 30, out SvgAtlasEntry first), Is.True);
            Assert.That(cache.PageCount, Is.EqualTo(1));
            Assert.That(cache.HasPending, Is.True);

            // Cache hit for identical (icon, width, height) returns exact same entry without re-enqueueing.
            Assert.That(cache.TryGetOrEnqueue(GreenRectIcon, 30, 30, out SvgAtlasEntry hit), Is.True);
            Assert.That(hit, Is.EqualTo(first));
            Assert.That(cache.CachedEntryCount, Is.EqualTo(1));

            // Invalid SVG fails cleanly.
            Assert.That(cache.TryGetOrEnqueue(InvalidIcon, 30, 30, out _), Is.False);

            // Fill remaining 3 slots on page 0.
            Assert.That(cache.TryGetOrEnqueue(RedCircleIcon, 30, 30, out SvgAtlasEntry second), Is.True);
            Assert.That(second.Texture, Is.SameAs(first.Texture));
            Assert.That(second.UvRect, Is.Not.EqualTo(first.UvRect));
            Assert.That(cache.TryGetOrEnqueue(BlueSquareIcon, 30, 30, out _), Is.True);
            Assert.That(cache.TryGetOrEnqueue(GreenRectIcon, 28, 28, out _), Is.True);
            Assert.That(cache.PageCount, Is.EqualTo(1));

            // 5th distinct 30x30 icon overflows MaxPages=1 and receives a standalone texture.
            Assert.That(cache.TryGetOrEnqueue(RedCircleIcon, 28, 28, out SvgAtlasEntry overflow), Is.True);
            Assert.That(overflow.Texture, Is.Not.SameAs(first.Texture));
            Assert.That(overflow.UvRect, Is.EqualTo(Rect.One));
            Assert.That(cache.PageCount, Is.EqualTo(1));

            context.BeginFrame();
            cache.FlushPending(context);
            context.Submit();
            host.RenderingSystem.WaitIdle();
            Assert.That(cache.HasPending, Is.False);
        }
        finally
        {
            context.Dispose();
        }
    }

    /// <summary>Verifies batched multi-icon compute rasterization and transparent gutter isolation across GPU backends.</summary>
    [TestCase(GraphicsBackend.VulkanCompact)]
    [TestCase(GraphicsBackend.Dx12)]
    public void FlushPending_RasterizesPackedTilesWithZeroAlphaGutters(GraphicsBackend backend)
    {
        const int PageSize = 128;
        const int Gutter = 2;

        using RenderingTestHost host = Utility.CreateRenderingSystem(backend);
        using SvgAtlasCache cache = new(
            host.RenderingSystem,
            options: new SvgAtlasCacheOptions(pageSize: PageSize, maxPages: 2, gutter: Gutter));
        RenderContext context = new(host.RenderingSystem);
        try
        {
            Assert.That(cache.TryGetOrEnqueue(GreenRectIcon, 32, 32, out SvgAtlasEntry greenEntry), Is.True);
            Assert.That(cache.TryGetOrEnqueue(RedCircleIcon, 32, 32, out SvgAtlasEntry redEntry), Is.True);
            Assert.That(greenEntry.Texture, Is.SameAs(redEntry.Texture));
            Assert.That(cache.PageCount, Is.EqualTo(1));

            context.BeginFrame();
            cache.FlushPending(context);
            context.Submit();
            host.RenderingSystem.WaitIdle();

            byte[] pixels = ReadbackRgba8(host.Device, context, greenEntry.Texture, PageSize, PageSize);

            // Tile 0 sits at inner offset (Gutter, Gutter) = (2, 2), size 32x32 -> center (18, 18) is opaque green.
            int greenCenter = (18 * PageSize + 18) * 4;
            Assert.That(pixels[greenCenter + 0], Is.EqualTo((byte)0));
            Assert.That(pixels[greenCenter + 1], Is.EqualTo((byte)255));
            Assert.That(pixels[greenCenter + 3], Is.EqualTo((byte)255));

            // Tile 1 sits beside Tile 0: cell width = 32 + 2*2 = 36, so inner offset = (38, 2) -> center (54, 18) is opaque red.
            int redCenter = (18 * PageSize + 54) * 4;
            Assert.That(pixels[redCenter + 0], Is.EqualTo((byte)255));
            Assert.That(pixels[redCenter + 1], Is.EqualTo((byte)0));
            Assert.That(pixels[redCenter + 3], Is.EqualTo((byte)255));

            // Gutter seam between Tile 0 (ends at x=34) and Tile 1 (starts at x=38) must remain transparent zero.
            for (int gx = 34; gx < 38; ++gx)
            {
                int seamPx = (18 * PageSize + gx) * 4;
                Assert.That(pixels[seamPx + 3], Is.EqualTo((byte)0), $"Expected zero-alpha gutter at x={gx}.");
            }
        }
        finally
        {
            context.Dispose();
        }
    }

    /// <summary>Verifies <see cref="AssetLoaderSvg"/> extension registration, type handling, extensionless lookup, and UTF-8 BOM stripping.</summary>
    [Test]
    public void AssetLoaderSvg_LoadsExtensionlessSvgAndStripsUtf8Bom()
    {
        AssetLoaderSvg loader = new();
        Assert.Multiple(() =>
        {
            Assert.That(loader.FileExtensions, Does.Contain(FileExt.ImageSVG));
            Assert.That(loader.CanHandleType(typeof(SvgIcon)), Is.True);
            Assert.That(loader.CanHandleType(typeof(Image)), Is.False);
        });

        string tempDir = Path.Combine(Path.GetTempPath(), $"alco-svg-loader-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            const string PlainXml = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><rect width="16" height="16" fill="#ffffff"/></svg>""";
            File.WriteAllBytes(Path.Combine(tempDir, "Plain.svg"), Encoding.UTF8.GetBytes(PlainXml));

            byte[] utf8 = Encoding.UTF8.GetBytes(PlainXml);
            byte[] withBom = new byte[3 + utf8.Length];
            withBom[0] = 0xEF;
            withBom[1] = 0xBB;
            withBom[2] = 0xBF;
            utf8.CopyTo(withBom, 3);
            File.WriteAllBytes(Path.Combine(tempDir, "WithBom.svg"), withBom);

            using TestAssetHost host = new();
            AssetSystem assets = new(host);
            assets.RegisterAssetLoader(loader);
            DirectoryFileSource source = new(tempDir);
            assets.AddFileSource(source);
            assets.TryRefreshEntries();

            Assert.That(assets.IsFileExist("Plain"), Is.True);
            Assert.That(assets.CanHandleType("Plain", typeof(SvgIcon)), Is.True);
            Assert.That(assets.TryLoad("Plain", out SvgIcon? plainIcon, out string? error1), Is.True, error1);
            Assert.That(plainIcon!.Svg, Is.EqualTo(PlainXml));

            Assert.That(assets.TryLoad("WithBom", out SvgIcon? bomIcon, out string? error2), Is.True, error2);
            Assert.That(bomIcon, Is.EqualTo(plainIcon));
            Assert.That(bomIcon!.Svg.StartsWith("<svg", StringComparison.Ordinal), Is.True);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class TestAssetHost : IAssetSystemHost, IDisposable
    {
        public event Action? OnDispose;
        public void Dispose() => OnDispose?.Invoke();
        public void LogError(ReadOnlySpan<char> message) { }
        public void LogInfo(ReadOnlySpan<char> message) { }
        public void LogSuccess(ReadOnlySpan<char> message) { }
        public void LogWarning(ReadOnlySpan<char> message) { }
        public void PostToMainThread(Action action) { }
    }

    private static byte[] ReadbackRgba8(GPUDevice device, RenderContext context, Texture texture, uint width, uint height)
    {
        ulong byteCount = (ulong)width * height * 4;
        GPUHeap readback = device.AllocateGPUHeap(byteCount, MemoryType.Readback);
        try
        {
            context.BeginFrame();
            context.CopyTextureToMemory(texture.GetNativeTexture(), readback.Range.GPURange);
            context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
            context.Submit();
            device.WaitIdle();

            byte[] result = new byte[byteCount];
            new ReadOnlySpan<byte>(readback.Range.Cpu, (int)byteCount).CopyTo(result);
            return result;
        }
        finally
        {
            readback.Destroy();
        }
    }
}
