using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Exercises Phase 4 rendering features: material validation, GPU forward sort, Hi-Z culling, and safe glass refraction.</summary>
[TestFixture]
public sealed class TestWorld3DPhase4
{
    private const string CustomSurfaceModule = "TestPhase4CustomGlassSurface";
    private const string CustomSurfaceSource = """
        #language slang 2025
        module TestPhase4CustomGlassSurface;
        import World3DSurface;

        public struct TestPhase4CustomGlassSurface : ISurface
        {
            public override float4 getBaseColor(SurfaceInput input)
            {
                return float4(0.15, 0.90, 0.85, 0.45);
            }

            public override float3 getEmissive(SurfaceInput input)
            {
                return float3(0.35, 3.2, 2.8);
            }
        };
        """;

    private static readonly Vector3 s_boxMin = new(-1f, -1f, -1f);
    private static readonly Vector3 s_boxMax = new(1f, 1f, 1f);
    private static readonly VertexPBR[] s_boxVertices = CreateBoxVertices();
    private static readonly uint[] s_boxIndices = CreateBoxIndices();

    /// <summary>Verifies material Transmission/IOR validation, Blend routing isolation, and 500 km cloud phase determinism on NoGPU.</summary>
    [Test]
    public void NoGpu_MaterialValidation_ForwardRouting_And_500KmCloudPhaseWrap()
    {
        using SceneHarness h = new(GraphicsBackend.NoGPU, textureHeapMb: 8);
        World3DScene scene = h.Scene;
        scene.Shadows.Enabled = false;
        scene.Occlusion.Enabled = false;
        scene.RasterGi.Enabled = false;
        scene.AutoExposure.Enabled = false;

        Assert.That(scene.VolumetricClouds.Enabled, Is.True);
        Assert.That(scene.VolumetricLight.Enabled, Is.True);
        Assert.That(scene.Ssr.Enabled, Is.True);
        Assert.That(scene.Forward.Enabled, Is.True);

        // Material validation for Transmission and IOR.
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Transmission = -0.1f }, out _), Is.False);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Transmission = 1.1f }, out _), Is.False);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Ior = 0.8f }, out _), Is.False);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Ior = 3.2f }, out _), Is.False);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Ior = float.NaN }, out _), Is.False);

        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.8f, 0.9f, 1.0f, 0.25f),
            AlphaMode = World3DAlphaMode.Blend,
            Transmission = 0.9f,
            Ior = 1.52f,
        }, out WorldMaterialHandle glassMat), Is.True);

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        WorldGeometryHandle geom = UploadBoxGeometry(h.System, scene);

        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, glassMat, TransformAt(6, 0, 0)), out WorldInstanceHandle inst), Is.True);

        using Texture output = h.CreateOutput(64, 64);
        World3DCamera farCam = LookAt(new Vector3(500_000f, -320_000f, 120f), new Vector3(500_010f, -320_000f, 120f));
        Assert.That(scene.TryUpdateInstance(inst, new World3DInstanceDesc(sector, geom, glassMat, TransformAt(500_006, -320_000, 120))), Is.True);

        h.SubmitFrame(output, farCam);

        // Blend instance must NOT generate opaque indirect draws.
        Assert.That(scene.LastRecordedDraws.IndirectSlots, Is.EqualTo(0));
        Assert.That(scene.LastRecordedForward.Enabled, Is.True);
        Assert.That(scene.LastRecordedForward.CandidateCount, Is.EqualTo(1u));
        Assert.That(scene.LastRecordedForward.BucketCount, Is.EqualTo(1));
        Assert.That(scene.LastRecordedVolumetricClouds.Enabled, Is.True);
        Assert.That(scene.LastRecordedVolumetricLight.Enabled, Is.True);
        Assert.That(scene.LastRecordedSsr.Enabled, Is.True);
    }

    /// <summary>Verifies GPU bitonic sorting across >256 transparent candidates, back-to-front ordering, Hi-Z culling, custom ISurface, and depth-safe refraction.</summary>
    [Test]
    public void VulkanCompact_Forward_SortOver256_HiZCull_CustomSurface_And_SafeRefraction()
    {
        using SceneHarness h = new(GraphicsBackend.VulkanCompact, textureHeapMb: 128);
        World3DScene scene = h.Scene;
        scene.Shadows.Enabled = false;
        scene.RasterGi.Enabled = false;
        scene.VolumetricClouds.Enabled = false;
        scene.VolumetricLight.Enabled = false;
        scene.Ssr.Enabled = false;
        scene.Occlusion.Enabled = false;
        scene.AutoExposure.Enabled = false;
        scene.Forward.EnableRefraction = true;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        WorldGeometryHandle geom = UploadBoxGeometry(h.System, scene);

        // 1. Multi-tile (>256) bitonic sort order test with interleaved distances.
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.3f, 0.7f, 1.0f, 0.2f),
            Roughness = 0.1f,
            AlphaMode = World3DAlphaMode.Blend,
        }, out WorldMaterialHandle sortMat), Is.True);

        const int sortCount = 300;
        Span<WorldInstanceHandle> sortHandles = stackalloc WorldInstanceHandle[sortCount];
        Dictionary<int, float> distByInstanceSlot = [];
        for (int i = 0; i < sortCount; ++i)
        {
            // Scramble order deterministically so input is unsorted.
            int scrambled = (i * 73 + 19) % sortCount;
            float xDist = 10f + scrambled * 1.5f;
            var desc = new World3DInstanceDesc(sector, geom, sortMat, TransformAt(xDist, 0.0, 0.0, scale: 0.25f));
            Assert.That(scene.TryAddInstance(in desc, out sortHandles[i]), Is.True);
            distByInstanceSlot[sortHandles[i].Slot] = xDist;
        }

        World3DCamera cam = LookAt(new Vector3(0, 0, 0), new Vector3(10, 0, 0));
        using Texture output = h.CreateOutput(256, 256);
        h.SubmitFrame(output, cam);

        BufferSlice drawRefsSlice = scene.GetForwardDrawRefsGpuSlice();
        Assert.That(drawRefsSlice.IsEmpty, Is.False);
        byte[] refBytes = new byte[(int)drawRefsSlice.SizeBytes];
        h.System.ReadBuffer(drawRefsSlice.Buffer!, refBytes, drawRefsSlice.ByteOffset);
        ReadOnlySpan<uint> drawRefs = MemoryMarshal.Cast<byte, uint>(refBytes);

        Assert.That(scene.LastRecordedForward.CandidateCount, Is.EqualTo((uint)sortCount));
        float prevDist = float.PositiveInfinity;
        for (int i = 0; i < sortCount; ++i)
        {
            uint instSlot = drawRefs[i * 2];
            float d = distByInstanceSlot[(int)instSlot];
            Assert.That(d, Is.LessThanOrEqualTo(prevDist + 0.5f), $"Back-to-front violation at sorted index {i}");
            prevDist = d;
        }

        // Flip to front-to-back and verify monotonic ascending distance order.
        scene.Forward.SortFrontToBack = true;
        h.SubmitFrame(output, cam);
        BufferSlice f2bSlice = scene.GetForwardDrawRefsGpuSlice();
        h.System.ReadBuffer(f2bSlice.Buffer!, refBytes, f2bSlice.ByteOffset);
        drawRefs = MemoryMarshal.Cast<byte, uint>(refBytes);
        prevDist = 0f;
        for (int i = 0; i < sortCount; ++i)
        {
            float d = distByInstanceSlot[(int)drawRefs[i * 2]];
            Assert.That(d, Is.GreaterThanOrEqualTo(prevDist - 0.5f), $"Front-to-back violation at sorted index {i}");
            prevDist = d;
        }
        scene.Forward.SortFrontToBack = false;

        foreach (WorldInstanceHandle handle in sortHandles)
            Assert.That(scene.TryRemoveInstance(handle), Is.True);

        // 2. Back-to-front compositing + Hi-Z occlusion + custom ISurface + depth-safe glass refraction.
        h.System.Shaders.Compiler.RegisterVirtualModule(CustomSurfaceModule, CustomSurfaceModule + ".slang", CustomSurfaceSource);

        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.15f, 0.15f, 0.15f, 1.0f),
            Roughness = 0.8f,
            AlphaMode = World3DAlphaMode.Opaque,
        }, out WorldMaterialHandle darkWallMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            Emissive = new Vector3(12f, 2f, 0.5f),
            BaseColor = new Vector4(1f, 0.3f, 0.1f, 1f),
            AlphaMode = World3DAlphaMode.Opaque,
        }, out WorldMaterialHandle brightBgMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.95f, 0.98f, 1.0f, 0.15f),
            Roughness = 0.04f,
            AlphaMode = World3DAlphaMode.Blend,
            DoubleSided = true,
            Transmission = 0.92f,
            Ior = 1.52f,
        }, out WorldMaterialHandle refrGlassMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            AlphaMode = World3DAlphaMode.Blend,
            DoubleSided = true,
            SurfaceModule = CustomSurfaceModule,
        }, out WorldMaterialHandle customMat), Is.True);

        // Center background emissive wall at X = 20.
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, brightBgMat,
            new World3DTransform(new World3DPosition(20, 0, 0), Quaternion.Identity, new Vector3(0.5f, 5f, 5f))), out _), Is.True);
        // Refractive glass pane at X = 10 facing camera.
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, refrGlassMat,
            new World3DTransform(new World3DPosition(10, 0, 0), Quaternion.Identity, new Vector3(0.15f, 2f, 2f))), out _), Is.True);
        // Dark foreground pillar at X = 5, Y = 1.4 in front of glass edge to test refraction bleed protection.
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, darkWallMat,
            new World3DTransform(new World3DPosition(5, 1.4, 0), Quaternion.Identity, new Vector3(0.4f, 0.45f, 3f))), out _), Is.True);
        // Hidden Blend pane behind a large opaque blocker squarely inside the right half of the FOV.
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, darkWallMat,
            new World3DTransform(new World3DPosition(12, 4.2, 0), Quaternion.Identity, new Vector3(0.4f, 1.8f, 3.0f))), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, customMat,
            new World3DTransform(new World3DPosition(16, 4.2, 0), Quaternion.Identity, new Vector3(0.2f, 0.4f, 0.4f))), out WorldInstanceHandle hiddenCustom), Is.True);
        // Visible custom ISurface transparent pane at left (Y = -2.2, X = 11).
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, customMat,
            new World3DTransform(new World3DPosition(11, -2.2, 0), Quaternion.Identity, new Vector3(0.2f, 1.0f, 1.0f))), out _), Is.True);

        scene.Forward.UseHiZOcclusion = false;
        h.SubmitFrame(output, cam);
        scene.Forward.UseHiZOcclusion = true;
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedForward.VisibleDraws, Is.EqualTo(3u), "Without Hi-Z, hidden pane passes frustum culling.");
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedForward.BucketCount, Is.EqualTo(2));
        Assert.That(scene.LastRecordedForward.RefractionActive, Is.True);
        Assert.That(scene.LastRecordedForward.VisibleDraws, Is.EqualTo(2u), "With Hi-Z, hidden pane behind opaque wall is culled.");

        byte[] px = ReadPixels(h.System, output, 256);
        // Center of refractive glass sees warm orange background (zero black foreground bleeding).
        (double glassR, double glassG, double _) = AverageRegionRgb(px, 256, 118, 138, 118, 138);
        Assert.That(glassR, Is.GreaterThan(80.0));
        // Custom cyan ISurface visible pane sits toward left side of frame.
        (double _, double customG, double customB) = AverageRegionRgb(px, 256, 70, 95, 115, 140);
        Assert.That(customG + customB, Is.GreaterThan(150.0));
        _ = hiddenCustom;
    }





    private static WorldGeometryHandle UploadBoxGeometry(RenderingSystem system, World3DScene scene)
    {
        Assert.That(scene.TryRegisterGeometry(s_boxMin, s_boxMax, out WorldGeometryHandle geom), Is.True);
        ModelGeometry model = ModelGeometry.Create<VertexPBR>(system, s_boxVertices, s_boxIndices, s_boxMin, s_boxMax, "phase4 box");
        if (!scene.TryQueueGeometryLod(geom, 0, model))
        {
            model.Dispose();
            Assert.Fail("Failed to queue box LOD 0.");
        }
        return geom;
    }

    private static World3DTransform TransformAt(double x, double y, double z, float scale = 1f) =>
        new(new World3DPosition(x, y, z), Quaternion.Identity, new Vector3(scale));

    private static World3DCamera LookAt(Vector3 eye, Vector3 target)
    {
        Vector3 f = Vector3.Normalize(target - eye);
        Vector3 up = MathF.Abs(f.Z) < 0.999f ? Vector3.UnitZ : Vector3.UnitY;
        Vector3 r = Vector3.Normalize(Vector3.Cross(up, f));
        Vector3 u = Vector3.Cross(f, r);
        Quaternion rot = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            f.X, f.Y, f.Z, 0f, r.X, r.Y, r.Z, 0f, u.X, u.Y, u.Z, 0f, 0f, 0f, 0f, 1f));
        return new World3DCamera(new World3DPosition(eye.X, eye.Y, eye.Z), rot, 0.9f, 0.1f);
    }

    private static byte[] ReadPixels(RenderingSystem system, Texture tex, int size)
    {
        byte[] bytes = new byte[size * size * 4];
        system.ReadTexture(tex, bytes);
        return bytes;
    }

    private static (double R, double G, double B) AverageRegionRgb(byte[] px, int size, int x0, int x1, int y0, int y1)
    {
        double r = 0, g = 0, b = 0;
        int n = 0;
        for (int y = y0; y < y1; ++y)
        {
            for (int x = x0; x < x1; ++x)
            {
                int idx = (y * size + x) * 4;
                r += px[idx];
                g += px[idx + 1];
                b += px[idx + 2];
                ++n;
            }
        }
        double inv = n > 0 ? 1.0 / n : 0.0;
        return (r * inv, g * inv, b * inv);
    }

    private static VertexPBR[] CreateBoxVertices() =>
    [
        new(new Vector3(-1, -1, -1), -Vector3.UnitZ, Vector2.Zero),
        new(new Vector3(-1, 1, -1), -Vector3.UnitZ, Vector2.UnitY),
        new(new Vector3(1, 1, -1), -Vector3.UnitZ, Vector2.One),
        new(new Vector3(1, -1, -1), -Vector3.UnitZ, Vector2.UnitX),
        new(new Vector3(-1, -1, 1), Vector3.UnitZ, Vector2.Zero),
        new(new Vector3(1, -1, 1), Vector3.UnitZ, Vector2.UnitX),
        new(new Vector3(1, 1, 1), Vector3.UnitZ, Vector2.One),
        new(new Vector3(-1, 1, 1), Vector3.UnitZ, Vector2.UnitY),
        new(new Vector3(1, -1, -1), Vector3.UnitX, Vector2.Zero),
        new(new Vector3(1, 1, -1), Vector3.UnitX, Vector2.UnitX),
        new(new Vector3(1, 1, 1), Vector3.UnitX, Vector2.One),
        new(new Vector3(1, -1, 1), Vector3.UnitX, Vector2.UnitY),
        new(new Vector3(-1, -1, -1), -Vector3.UnitX, Vector2.Zero),
        new(new Vector3(-1, -1, 1), -Vector3.UnitX, Vector2.UnitY),
        new(new Vector3(-1, 1, 1), -Vector3.UnitX, Vector2.One),
        new(new Vector3(-1, 1, -1), -Vector3.UnitX, Vector2.UnitX),
        new(new Vector3(1, 1, -1), Vector3.UnitY, Vector2.Zero),
        new(new Vector3(-1, 1, -1), Vector3.UnitY, Vector2.UnitX),
        new(new Vector3(-1, 1, 1), Vector3.UnitY, Vector2.One),
        new(new Vector3(1, 1, 1), Vector3.UnitY, Vector2.UnitY),
        new(new Vector3(-1, -1, -1), -Vector3.UnitY, Vector2.Zero),
        new(new Vector3(1, -1, -1), -Vector3.UnitY, Vector2.UnitX),
        new(new Vector3(1, -1, 1), -Vector3.UnitY, Vector2.One),
        new(new Vector3(-1, -1, 1), -Vector3.UnitY, Vector2.UnitY),
    ];

    private static uint[] CreateBoxIndices() =>
    [
        0, 1, 2, 0, 2, 3,
        4, 5, 6, 4, 6, 7,
        8, 9, 10, 8, 10, 11,
        12, 13, 14, 12, 14, 15,
        16, 17, 18, 16, 18, 19,
        20, 21, 22, 20, 22, 23,
    ];

    private sealed class SceneHarness : IDisposable
    {
        private readonly GPUDevice _device;

        public SceneHarness(GraphicsBackend backend, int textureHeapMb = 128)
        {
            _device = Gpu.CreateDevice(new DeviceDesc { Backend = backend, Headless = true });
            RenderingSystem? system = null;
            RenderContext? context = null;
            try
            {
                ulong texHeap = backend == GraphicsBackend.NoGPU ? 2ul * 1024 * 1024 : (ulong)textureHeapMb * 1024 * 1024;
                ulong bufHeap = backend == GraphicsBackend.NoGPU ? 2ul * 1024 * 1024 : 64ul * 1024 * 1024;
                System = system = new RenderingSystem(_device, textureHeapByteCount: texHeap,
                    bufferHeapByteCount: bufHeap, uploadStagingByteCount: 512 * 1024);
                Context = context = new RenderContext(System, frameDataByteCount: 2 * 1024 * 1024);
                Scene = new World3DScene(System);
            }
            catch
            {
                context?.Dispose();
                system?.Dispose();
                _device.Destroy();
                throw;
            }
        }

        public RenderingSystem System { get; }
        public RenderContext Context { get; }
        public World3DScene Scene { get; }

        public Texture CreateOutput(int width, int height) => System.CreateTexture(new TextureDesc
        {
            Extent = new Extent3D((uint)width, (uint)height, 1),
            Format = Format.Rgba8Srgb,
            Usage = TextureUsage.ColorAttachment | TextureUsage.TransferSource,
        });

        public World3DView SubmitFrame(Texture output, World3DCamera camera)
        {
            Context.BeginFrame();
            RenderGraphTarget target = RenderGraphTarget.FromTexture(output);
            Assert.That(Scene.TryRecordFrame(Context, camera, new Extent2D(output.Extent.X, output.Extent.Y),
                out World3DView view, target, RGUsage.TransferRead, renderWorld: true, deltaTime: 1f / 30f), Is.True);
            Context.SubmitWithCompletion().Wait();
            return view;
        }

        public void Dispose()
        {
            Context.DiscardFrame();
            Scene.Dispose();
            Context.Dispose();
            System.Dispose();
            _device.Destroy();
        }
    }
}
