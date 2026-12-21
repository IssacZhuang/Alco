using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;

namespace Alco.Rendering.Test;

/// <summary>
/// Tests header-driven <see cref="Image"/> creation, in-place upload, and streaming visibility on GPU backends.
/// </summary>
[TestFixture]
public class TestImageStreaming
{
    private const uint FourCcDxt1 = 0x31545844; // "DXT1"

    private static byte[] LoadTestFile(string subfolder, string filename)
        => File.ReadAllBytes(Path.Combine("Files", "Image", subfolder, filename));

    private static byte[] CreateDdsBytes(int width, int height, int mipLevels, int payloadBytes)
    {
        byte[] data = new byte[128 + payloadBytes];
        Span<byte> span = data;
        BinaryPrimitives.WriteUInt32LittleEndian(span, 0x20534444);   // "DDS " magic
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], 124);     // header size
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], height);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], width);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], mipLevels);
        BinaryPrimitives.WriteUInt32LittleEndian(span[80..], 0x4);    // DDPF_FOURCC
        BinaryPrimitives.WriteUInt32LittleEndian(span[84..], FourCcDxt1);
        return data;
    }

    /// <summary>Tests that a PNG header creates an empty image at the file specification.</summary>
    [Test]
    public void CreateFromHeader_Png_CreatesEmptyAtFileSpec()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;

        byte[] data = LoadTestFile("Png", "basn6a08.png");
        ImageFileInfo info = ImageDecodeUtility.GetImageFileInfo(data);
        var option = ImageLoadOption.Default with { Format = Format.Rgba8Srgb };

        using Image image = ImageUtility.CreateFromHeader(rendering, info, option);

        Assert.That(image.Width, Is.EqualTo(32));
        Assert.That(image.Height, Is.EqualTo(32));
        Assert.That(image.MipLevels, Is.EqualTo(1));
        Assert.That(image.Format, Is.EqualTo(Format.Rgba8Srgb));
    }

    /// <summary>Tests that DDS without BC support falls back to a single-level RGBA8 texture.</summary>
    [Test]
    public void CreateFromHeader_Dds_WithoutBcSupport_FallsBackToRgba()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;

        byte[] data = CreateDdsBytes(8, 8, 3, payloadBytes: 40);
        ImageFileInfo info = ImageDecodeUtility.GetImageFileInfo(data);
        Assert.That(info.MipLevels, Is.EqualTo(2));

        using Image image = ImageUtility.CreateFromHeader(rendering, info, option: null, sprites: null, bcSupported: false);

        Assert.That(image.Width, Is.EqualTo(8));
        Assert.That(image.Height, Is.EqualTo(8));
        Assert.That(image.MipLevels, Is.EqualTo(1));
        Assert.That(image.Format, Is.EqualTo(Format.Rgba8Unorm));
    }

    /// <summary>Tests that DDS with BC support uses the file's BC1 specification and mip count.</summary>
    [Test]
    public void CreateFromHeader_Dds_WithBcSupport_UsesFileSpec()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;

        byte[] data = CreateDdsBytes(8, 8, 3, payloadBytes: 40);
        ImageFileInfo info = ImageDecodeUtility.GetImageFileInfo(data);

        using Image image = ImageUtility.CreateFromHeader(rendering, info, option: null, sprites: null, bcSupported: true);

        Assert.That(image.Width, Is.EqualTo(8));
        Assert.That(image.Height, Is.EqualTo(8));
        Assert.That(image.MipLevels, Is.EqualTo(2));
        Assert.That(image.Format, Is.EqualTo(Format.Bc1Unorm));
    }

    /// <summary>Tests that uploading PNG content preserves texture identity.</summary>
    [Test]
    public void UploadContent_Png_KeepsIdentity()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;

        byte[] data = LoadTestFile("Png", "basn6a08.png");
        ImageFileInfo info = ImageDecodeUtility.GetImageFileInfo(data);
        using Image image = ImageUtility.CreateFromHeader(rendering, info);
        Texture gpuTexture = image.Texture;

        Assert.DoesNotThrow(() => ImageUtility.UploadContent(rendering, image, data));

        Assert.That(image.Texture, Is.SameAs(gpuTexture));
    }

    /// <summary>Tests that DDS upload without BC support decodes level 0 and marks content loaded.</summary>
    [Test]
    public void UploadContent_Dds_WithoutBcSupport_DecodesLevel0AndMarksLoaded()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;

        byte[] data = CreateDdsBytes(8, 8, 3, payloadBytes: 40);
        ImageFileInfo info = ImageDecodeUtility.GetImageFileInfo(data);
        using Image image = ImageUtility.CreateFromHeader(rendering, info, option: null, sprites: null, bcSupported: false);
        Assert.That(image.Format, Is.EqualTo(Format.Rgba8Unorm));
        Assert.That(image.IsContentLoaded, Is.False);
        Texture gpuTexture = image.Texture;

        Assert.DoesNotThrow(() => ImageUtility.UploadContent(rendering, image, data));

        Assert.That(image.IsContentLoaded, Is.True);
        Assert.That(image.Texture, Is.SameAs(gpuTexture));
    }

    /// <summary>Tests that DDS upload with BC support keeps identity and marks content loaded.</summary>
    [Test]
    public void UploadContent_Dds_WithBcSupport_UploadsMipChainKeepsIdentity()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;

        byte[] data = CreateDdsBytes(8, 8, 3, payloadBytes: 40);
        ImageFileInfo info = ImageDecodeUtility.GetImageFileInfo(data);
        using Image image = ImageUtility.CreateFromHeader(rendering, info, option: null, sprites: null, bcSupported: true);
        Assert.That(image.Format, Is.EqualTo(Format.Bc1Unorm));
        Texture gpuTexture = image.Texture;

        Assert.DoesNotThrow(() => ImageUtility.UploadContent(rendering, image, data));

        Assert.That(image.IsContentLoaded, Is.True);
        Assert.That(image.Texture, Is.SameAs(gpuTexture));
    }

    /// <summary>Tests that a truncated DDS payload throws.</summary>
    [Test]
    public void UploadContent_Dds_TruncatedPayload_Throws()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;

        byte[] data = CreateDdsBytes(8, 8, 3, payloadBytes: 0);
        ImageFileInfo info = ImageDecodeUtility.GetImageFileInfo(data);
        using Image image = ImageUtility.CreateFromHeader(rendering, info);

        Assert.Throws<ImageDecodeException>(() => ImageUtility.UploadContent(rendering, image, data));
    }

    /// <summary>Tests that uploading content that does not match the image specification throws and preserves identity.</summary>
    [Test]
    public void UploadContent_SpecMismatch_Throws()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;

        byte[] data = LoadTestFile("Png", "basn6a08.png"); // 32x32
        Texture raw = TextureUtility.CreateTexture(rendering, 16, 16);
        using Image image = ImageUtility.CreateFromTexture(raw, ownsResource: true);
        Texture gpuTexture = image.Texture;

        Assert.Throws<ImageDecodeException>(() => ImageUtility.UploadContent(rendering, image, data));

        Assert.That(image.Texture, Is.SameAs(gpuTexture));
    }

    private sealed class TrackingStream : MemoryStream
    {
        public TrackingStream(byte[] buffer) : base(buffer) { }
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>Tests that streaming pre-creates the image, uploads in place after pumping, and disposes the stream.</summary>
    [Test]
    public void CreateStreaming_Png_PreCreatesThenUploadsInPlace()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;
        using ImageUploadQueue uploadQueue = new(rendering);

        byte[] data = LoadTestFile("Png", "basn6a08.png");
        var stream = new TrackingStream(data);
        using Image image = ImageUtility.CreateStreaming(uploadQueue, stream);

        Assert.That(image.Width, Is.EqualTo(32));
        Assert.That(image.Height, Is.EqualTo(32));
        Assert.That(image.MipLevels, Is.EqualTo(1));
        Texture gpuTexture = image.Texture;

        Assert.That(SpinWait.SpinUntil(() => stream.Disposed, TimeSpan.FromSeconds(10)), Is.True);
        PumpUntilArrived(uploadQueue, image);
        Assert.That(image.Texture, Is.SameAs(gpuTexture));
        Assert.That(image.IsContentLoaded, Is.True);
    }

    /// <summary>Tests that a corrupt streaming header throws and leaves the stream to the caller.</summary>
    [Test]
    public void CreateStreaming_CorruptHeader_ThrowsAndCallerKeepsStream()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;
        using ImageUploadQueue uploadQueue = new(rendering);

        var stream = new TrackingStream(new byte[256]);
        Assert.Throws<ImageDecodeException>(() => ImageUtility.CreateStreaming(uploadQueue, stream));

        Assert.That(stream.Disposed, Is.False);
        Assert.DoesNotThrow(() => stream.Dispose());
    }

    /// <summary>Tests that a header-created image reports content loaded only after upload.</summary>
    [Test]
    public void CreateFromHeader_Png_ContentNotLoadedUntilUpload()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;

        byte[] data = LoadTestFile("Png", "basn6a08.png");
        ImageFileInfo info = ImageDecodeUtility.GetImageFileInfo(data);
        using Image image = ImageUtility.CreateFromHeader(rendering, info);

        Assert.That(image.IsContentLoaded, Is.False);
        Assert.That(image.ContentArrival.IsCompleted, Is.True);

        ImageUtility.UploadContent(rendering, image, data);
        Assert.That(image.IsContentLoaded, Is.True);
    }

    /// <summary>Tests that an image created over a ready texture reports content loaded immediately.</summary>
    [Test]
    public void CreateFromTexture_ReportsContentLoadedByDefault()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;

        Texture raw = TextureUtility.CreateTexture(rendering, 4, 4, Color32.White);
        using Image image = ImageUtility.CreateFromTexture(raw, ownsResource: true);

        Assert.That(image.IsContentLoaded, Is.True);
        Assert.That(image.ContentArrival.IsCompleted, Is.True);
    }

    /// <summary>Tests that streaming content arrival completes and marks content loaded when pumped.</summary>
    [Test]
    public void CreateStreaming_Png_ContentArrivalCompletesAndMarksContentLoaded()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        RenderingSystem rendering = host.RenderingSystem;
        using ImageUploadQueue uploadQueue = new(rendering);

        byte[] data = LoadTestFile("Png", "basn6a08.png");
        using Image image = ImageUtility.CreateStreaming(uploadQueue, new MemoryStream(data));

        PumpUntilArrived(uploadQueue, image);
        Assert.That(image.ContentArrival.IsCompletedSuccessfully, Is.True);
        Assert.That(image.IsContentLoaded, Is.True);
    }

    /// <summary>Tests that background CPU decoding finishes into the pending queue without uploading until pumped.</summary>
    [Test]
    public void CreateStreaming_DecodeCompletesBeforePump_StaysUnloadedUntilPumped()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        using ImageUploadQueue uploadQueue = new(host.RenderingSystem);

        byte[] data = LoadTestFile("Png", "basn6a08.png");
        using Image image = ImageUtility.CreateStreaming(uploadQueue, new MemoryStream(data));

        Assert.That(SpinWait.SpinUntil(() => uploadQueue.PendingUploadCount == 1, TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(image.IsContentLoaded, Is.False);
        Assert.That(image.ContentArrival.IsCompleted, Is.False);

        ulong uploaded = uploadQueue.Pump();
        Assert.That(uploaded, Is.EqualTo(32ul * 32ul * 4ul));
        Assert.That(image.ContentArrival.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(image.ContentArrival.IsCompletedSuccessfully, Is.True);
        Assert.That(image.IsContentLoaded, Is.True);
        Assert.That(uploadQueue.HasPendingWork, Is.False);
    }

    /// <summary>Tests that an RGBA8 image streams in row slices across multiple Pump calls under a small byte budget.</summary>
    [Test]
    public void CreateStreaming_SmallByteBudget_UploadsRgbaAcrossMultiplePumps()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        using ImageUploadQueue uploadQueue = new(host.RenderingSystem);

        byte[] data = LoadTestFile("Png", "basn6a08.png"); // 32x32 RGBA8 = 4096 bytes
        using Image image = ImageUtility.CreateStreaming(uploadQueue, new MemoryStream(data));
        Assert.That(SpinWait.SpinUntil(() => uploadQueue.PendingUploadCount == 1, TimeSpan.FromSeconds(10)), Is.True);

        for (int step = 0; step < 3; step++)
        {
            ulong stepBytes = uploadQueue.Pump(byteBudget: 1024);
            Assert.That(stepBytes, Is.EqualTo(1024ul));
            Assert.That(image.IsContentLoaded, Is.False);
            Assert.That(image.ContentArrival.IsCompleted, Is.False);
        }

        ulong finalBytes = uploadQueue.Pump(byteBudget: 1024);
        Assert.That(finalBytes, Is.EqualTo(1024ul));
        Assert.That(image.ContentArrival.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(image.ContentArrival.IsCompletedSuccessfully, Is.True);
        Assert.That(image.IsContentLoaded, Is.True);
        Assert.That(uploadQueue.PendingUploadCount, Is.Zero);
    }

    /// <summary>Tests that a BC DDS mip chain uploads across block-row and mip boundaries under a small byte budget.</summary>
    [Test]
    public void CreateStreaming_SmallByteBudget_UploadsDdsMipChainAcrossMultiplePumps()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        using ImageUploadQueue uploadQueue = new(host.RenderingSystem);

        byte[] data = CreateDdsBytes(8, 8, 3, payloadBytes: 40); // Mip 0: 32 B (2x16 B rows), Mip 1: 8 B
        using Image image = ImageUtility.CreateStreaming(uploadQueue, new MemoryStream(data));
        Assert.That(SpinWait.SpinUntil(() => uploadQueue.PendingUploadCount == 1, TimeSpan.FromSeconds(10)), Is.True);

        Assert.That(uploadQueue.Pump(byteBudget: 16), Is.EqualTo(16ul));
        Assert.That(image.IsContentLoaded, Is.False);
        Assert.That(uploadQueue.Pump(byteBudget: 16), Is.EqualTo(16ul));
        Assert.That(image.IsContentLoaded, Is.False);
        Assert.That(uploadQueue.Pump(byteBudget: 16), Is.EqualTo(8ul));

        Assert.That(image.ContentArrival.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(image.ContentArrival.IsCompletedSuccessfully, Is.True);
        Assert.That(image.IsContentLoaded, Is.True);
        Assert.That(uploadQueue.PendingUploadCount, Is.Zero);
    }

    /// <summary>Tests that a byte budget smaller than one row still makes forward progress by uploading one row.</summary>
    [Test]
    public void CreateStreaming_BudgetSmallerThanOneRow_StillMakesProgress()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        using ImageUploadQueue uploadQueue = new(host.RenderingSystem);

        byte[] data = LoadTestFile("Png", "basn6a08.png"); // 32x32 RGBA8 -> 128 B per row
        using Image image = ImageUtility.CreateStreaming(uploadQueue, new MemoryStream(data));
        Assert.That(SpinWait.SpinUntil(() => uploadQueue.PendingUploadCount == 1, TimeSpan.FromSeconds(10)), Is.True);

        ulong firstBytes = uploadQueue.Pump(byteBudget: 1);
        Assert.That(firstBytes, Is.EqualTo(128ul));

        int pumps = 1;
        while (!image.ContentArrival.IsCompleted && pumps < 64)
        {
            uploadQueue.Pump(byteBudget: 1);
            pumps++;
        }

        Assert.That(pumps, Is.EqualTo(32));
        Assert.That(image.ContentArrival.IsCompletedSuccessfully, Is.True);
        Assert.That(image.IsContentLoaded, Is.True);
    }

    /// <summary>Tests that disposing a streamed image before Pump skips the GPU upload and completes arrival.</summary>
    [Test]
    public void CreateStreaming_ImageDisposedBeforePump_SkipsUploadAndCompletesArrival()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        using ImageUploadQueue uploadQueue = new(host.RenderingSystem);

        byte[] data = LoadTestFile("Png", "basn6a08.png");
        Image image = ImageUtility.CreateStreaming(uploadQueue, new MemoryStream(data));
        Assert.That(SpinWait.SpinUntil(() => uploadQueue.PendingUploadCount == 1, TimeSpan.FromSeconds(10)), Is.True);

        image.Dispose();
        ulong uploaded = uploadQueue.Pump();

        Assert.That(uploaded, Is.Zero);
        Assert.That(image.ContentArrival.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(image.IsContentLoaded, Is.False);
        Assert.That(uploadQueue.HasPendingWork, Is.False);
    }

    /// <summary>Tests that disposing the upload queue completes pending arrivals cleanly without leaking buffers.</summary>
    [Test]
    public void CreateStreaming_QueueDisposedWithPendingUploads_CompletesArrivalCleanly()
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem();
        using ImageUploadQueue uploadQueue = new(host.RenderingSystem);

        byte[] data = LoadTestFile("Png", "basn6a08.png");
        using Image image = ImageUtility.CreateStreaming(uploadQueue, new MemoryStream(data));
        Assert.That(SpinWait.SpinUntil(() => uploadQueue.PendingUploadCount == 1, TimeSpan.FromSeconds(10)), Is.True);

        uploadQueue.Dispose();

        Assert.That(image.ContentArrival.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(image.IsContentLoaded, Is.False);
    }

    private readonly record struct SampleRoot(GPUBufferView Output, GPUTextureId Image, uint Frame);

    /// <summary>Checks that a cached slot stays transparent across queued frames until the last strip or mip arrives.</summary>
    /// <param name="backend">The backend used for sampling.</param>
    /// <param name="dds">Test a BC1 mip chain instead of a row-sliced PNG.</param>
    [Test]
    [Category("AlcoGpu")]
    [NonParallelizable]
    public void CreateStreaming_PublishesOnlyCompleteImageAtOriginalSlot(
        [Values(GraphicsBackend.Vulkan, GraphicsBackend.VulkanCompact, GraphicsBackend.Dx12, GraphicsBackend.Metal)] GraphicsBackend backend,
        [Values] bool dds)
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem(backend);
        RenderingSystem rendering = host.RenderingSystem;
        if (rendering.ActiveBackend != backend)
            Assert.Ignore($"{backend} is unavailable; device creation fell back to {rendering.ActiveBackend}.");
        if (dds && !rendering.Caps.TextureCompressionBc)
            Assert.Ignore("Requires native BC1 sampling.");
        Shader shader = GetSampleShader(rendering);
        using RenderContext context = new(rendering);
        using Alco.Graphics.Buffer output = rendering.CreateBuffer(6 * 16);
        using ImageUploadQueue queue = new(rendering);
        byte[] data = CreateStreamingData(dds);

        // Seed the pool with nontransparent pixels before reusing the same allocation and slot.
        GPUTextureId slot;
        using (Image previous = queue.CreateStreaming(new MemoryStream(data)))
        {
            PumpUntilArrived(queue, previous);
            slot = previous.Texture.SampledId;
            rendering.FlushUploads();
            rendering.WaitIdle();
        }
        using Image image = queue.CreateStreaming(new MemoryStream(data));
        Assert.That(SpinWait.SpinUntil(() => queue.PendingUploadCount == 1, TimeSpan.FromSeconds(10)), Is.True);

        for (uint frame = 0; frame < 3; frame++)
        {
            if (frame == 1)
                queue.Pump(dds ? 32ul : (ulong)image.Width * image.Height * 2);
            else if (frame == 2)
                queue.Pump();
            Assert.That(image.IsContentLoaded, Is.EqualTo(frame == 2));
            Assert.That(image.Texture.SampledId, Is.EqualTo(slot));
            context.BeginFrame();
            using (RenderContext.ComputeScope compute = context.BeginCompute())
            {
                SampleRoot root = new(output.View, slot, frame);
                compute.Dispatch(shader, in root, new Extent3D(1, 1, 1));
            }
            context.Submit();
        }

        Span<Vector4> samples = stackalloc Vector4[6];
        rendering.ReadBuffer(output, MemoryMarshal.AsBytes(samples));
        Assert.That(samples.ToArray(), Is.EqualTo(new[]
        {
            Vector4.Zero, Vector4.Zero,
            Vector4.Zero, Vector4.Zero,
            new Vector4(1, 0, 0, 1), new Vector4(0, 1, 0, 1),
        }));
    }

    private static Shader GetSampleShader(RenderingSystem rendering)
    {
        const string source = """
            module StreamingSample;
            import Core;
            [GPURoot]
            public struct SampleRoot
            {
                public GPUBufferView Output;
                public GPUTextureId Image;
                public uint Frame;
            };
            [shader("compute")]
            [numthreads(1, 1, 1)]
            void mainCS()
            {
                let root = gpu_load_root<SampleRoot>();
                let image = gpu_texture<Texture2D<float4>>(root.Image.index);
                let sampler = gpu_sampler<SamplerState>(0);
                gpu_store<float4>(root.Output, root.Frame * 2, image.SampleLevel(sampler, float2(0.5, 0.25), 0));
                gpu_store<float4>(root.Output, root.Frame * 2 + 1, image.SampleLevel(sampler, float2(0.5, 0.75), 0));
            }
            """;
        return rendering.Shaders.GetShader(ShaderModule.FromSource("StreamingSample", source), ShaderKind.Compute, "StreamingSample");
    }

    private static byte[] CreateStreamingData(bool dds)
    {
        if (dds)
        {
            byte[] data = CreateDdsBytes(8, 8, 3, payloadBytes: 40);
            for (int block = 0; block < 4; block++)
            {
                ushort rgb565 = block < 2 ? (ushort)0xf800 : (ushort)0x07e0;
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(128 + block * 8), rgb565);
            }
            return data;
        }
        uint[] pixels = new uint[256 * 256];
        pixels.AsSpan(0, pixels.Length / 2).Fill(0xff0000ff);
        pixels.AsSpan(pixels.Length / 2).Fill(0xff00ff00);
        return ImageEncodeUtility.EncodePng(MemoryMarshal.AsBytes(pixels.AsSpan()), 256, 256);
    }

    /// <summary>Checks that publishing during a CPU heap binding preserves that pass and exposes the image at the next bind.</summary>
    /// <param name="backend">A backend with host-updated descriptors.</param>
    [TestCase(GraphicsBackend.VulkanCompact)]
    [TestCase(GraphicsBackend.Dx12)]
    [Category("AlcoGpu")]
    [NonParallelizable]
    public void CreateStreaming_OverlappingPassKeepsPlaceholderAndCanBindNewTextures(GraphicsBackend backend)
    {
        using RenderingTestHost host = Utility.CreateRenderingSystem(backend);
        RenderingSystem rendering = host.RenderingSystem;
        if (rendering.ActiveBackend != backend)
            Assert.Ignore($"{backend} is unavailable; device creation fell back to {rendering.ActiveBackend}.");
        Shader shader = GetSampleShader(rendering);
        using RenderContext context = new(rendering);
        using Alco.Graphics.Buffer output = rendering.CreateBuffer(6 * 16);
        using Texture image = rendering.CreateTexture(new TextureDesc { Usage = ImageLoadOption.DefaultUsage }, deferSampling: true);
        GPUTextureId slot = image.SampledId;
        context.BeginFrame();
        using (RenderContext.ComputeScope compute = context.BeginCompute())
        {
            rendering.UploadTexture(image, [255, 0, 0, 255]);
            using Texture late = TextureUtility.CreateTexture(rendering, [0, 255, 0, 255], 1, 1);
            SampleRoot before = new(output.View, slot, 0);
            SampleRoot added = new(output.View, late.SampledId, 1);
            compute.Dispatch(shader, in before, new Extent3D(1, 1, 1));
            compute.Dispatch(shader, in added, new Extent3D(1, 1, 1));
        }
        using (RenderContext.ComputeScope compute = context.BeginCompute())
        {
            SampleRoot after = new(output.View, slot, 2);
            compute.Dispatch(shader, in after, new Extent3D(1, 1, 1));
        }
        context.Submit();
        Span<Vector4> samples = stackalloc Vector4[6];
        rendering.ReadBuffer(output, MemoryMarshal.AsBytes(samples));
        Assert.That(samples.ToArray(), Is.EqualTo(new[]
        {
            Vector4.Zero, Vector4.Zero,
            new Vector4(0, 1, 0, 1), new Vector4(0, 1, 0, 1),
            new Vector4(1, 0, 0, 1), new Vector4(1, 0, 0, 1),
        }));
    }

    /// <summary>Tests GPU readback after streaming an RGBA8 image in budgeted row strips across four pumps.</summary>
    [Test]
    [Category("AlcoGpu")]
    [NonParallelizable]
    public unsafe void CreateStreaming_GpuRoundTrip_BudgetedRowStripsPreserveAllPixels()
    {
        const int width = 64;
        const int height = 64;
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 4;
                pixels[idx + 0] = (byte)(x * 4);
                pixels[idx + 1] = (byte)(y * 4);
                pixels[idx + 2] = (byte)((x + y) * 2);
                pixels[idx + 3] = (byte)(255 - y * 2);
            }
        }

        byte[] encodedPng = ImageEncodeUtility.EncodePng(pixels, width, height);
        using RenderingTestHost host = Utility.CreateRenderingSystem(GraphicsBackend.Auto);
        using ImageUploadQueue uploadQueue = new(host.RenderingSystem);
        using Image image = ImageUtility.CreateStreaming(uploadQueue, new MemoryStream(encodedPng));

        Assert.That(SpinWait.SpinUntil(() => uploadQueue.PendingUploadCount == 1, TimeSpan.FromSeconds(10)), Is.True);

        int pumpCount = 0;
        while (!image.ContentArrival.IsCompleted && pumpCount < 16)
        {
            ulong uploaded = uploadQueue.Pump(byteBudget: 4096);
            Assert.That(uploaded, Is.EqualTo(4096ul));
            pumpCount++;
        }

        Assert.That(pumpCount, Is.EqualTo(4));
        Assert.That(image.ContentArrival.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(image.IsContentLoaded, Is.True);

        using MemoryStream readbackPng = new();
        TextureUtility.EncodeTextureToPNG(host.RenderingSystem, image.Texture, readbackPng);

        byte* decoded = ImageDecodeUtility.DecodePng(readbackPng.ToArray(), out int decodedWidth, out int decodedHeight);
        try
        {
            Assert.That(decodedWidth, Is.EqualTo(width));
            Assert.That(decodedHeight, Is.EqualTo(height));
            Assert.That(new ReadOnlySpan<byte>(decoded, pixels.Length).SequenceEqual(pixels), Is.True);
        }
        finally
        {
            NativeMemory.Free(decoded);
        }
    }

    private static void PumpUntilArrived(ImageUploadQueue uploadQueue, Image image)
    {
        bool completed = SpinWait.SpinUntil(() =>
        {
            uploadQueue.Pump();
            return image.ContentArrival.IsCompleted;
        }, TimeSpan.FromSeconds(10));
        Assert.That(completed, Is.True, "Timed out waiting for image streaming upload.");
    }
}
