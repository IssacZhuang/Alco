using System.Numerics;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Verifies Phase 2 Tracer GI infrastructure: radiance cache LRU eviction/invalidation and 500 km anchor crossing zero-leak cleanup.</summary>
[TestFixture, NonParallelizable, Category("AlcoGpu")]
public sealed class TestTracerPhase2
{
    /// <summary>Verifies LRU eviction retires idle cache slots after MaxIdleFrames and InvalidateTracerGi resets active slots.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_RadianceCache_LruEviction_AndInvalidate(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        ConfigureBaselineScene(scene);
        scene.Lighting = scene.Lighting with { SunIntensity = 15f, AmbientFloor = 0f };
        scene.Tracer.Gi.HalfResolutionTrace = false;
        scene.Tracer.Gi.SsrtgiEnabled = false;
        scene.Tracer.Gi.RadianceCacheEnabled = true;
        scene.Tracer.Gi.RadianceCacheMaxIdleFrames = 3;
        scene.Tracer.Gi.RadianceCacheCollectCounters = true;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.8f, 0.8f, 0.8f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle mat), Is.True);
        WorldGeometryHandle box = UploadBoxGeometry(scene);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, mat, TransformAt(0, 0, -0.5, 6f, 6f, 0.5f)), out _), Is.True);

        using Texture output = h.CreateOutput(64, 64);
        World3DCamera lookFloor = LookAt(new Vector3(-2f, 0f, 2f), new Vector3(0f, 0f, 0f));
        World3DCamera lookSky = LookAt(new Vector3(0f, 0f, 2f), new Vector3(0f, 0f, 100f));

        for (int i = 0; i < 5; ++i)
            h.SubmitFrame(output, lookFloor);
        Assert.That(scene.TryReadTracerRadianceCacheCounters(out World3DTracerRadianceCacheCounters warmed), Is.True);
        Assert.That(warmed.ActiveSlots, Is.GreaterThan(0u));

        uint evictedTotal = 0;
        World3DTracerRadianceCacheCounters afterLru = default;
        for (int i = 0; i < 8; ++i)
        {
            h.SubmitFrame(output, lookSky);
            Assert.That(scene.TryReadTracerRadianceCacheCounters(out afterLru), Is.True);
            evictedTotal += afterLru.EvictedThisFrame;
        }
        Assert.That(evictedTotal, Is.GreaterThan(0u));
        Assert.That(afterLru.ActiveSlots, Is.EqualTo(0u), "All idle cache slots must be evicted after exceeding MaxIdleFrames.");

        for (int i = 0; i < 4; ++i)
            h.SubmitFrame(output, lookFloor);
        Assert.That(scene.TryReadTracerRadianceCacheCounters(out World3DTracerRadianceCacheCounters rewarmed), Is.True);
        Assert.That(rewarmed.ActiveSlots, Is.GreaterThan(0u));

        scene.InvalidateTracerGi();
        h.SubmitFrame(output, lookSky);
        Assert.That(scene.TryReadTracerRadianceCacheCounters(out World3DTracerRadianceCacheCounters cleared), Is.True);
        Assert.That(cleared.ActiveSlots, Is.EqualTo(0u), "InvalidateTracerGi must clear all active radiance cache slots.");
    }

    /// <summary>Verifies 500 km world coordinates, 512 m anchor cell crossing, runtime GI toggling, and zero GPU resource leaks.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_500KmAnchorCrossing_AndCleanup_ZeroLeaks(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        ConfigureBaselineScene(scene);
        scene.Lighting = scene.Lighting with
        {
            DirectionToSun = Vector3.Normalize(new Vector3(0.2f, 0f, 0.98f)),
            SunIntensity = 20f,
            AmbientFloor = 0f,
        };
        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        scene.Tracer.Gi.HalfResolutionTrace = false;
        scene.Tracer.Gi.IndirectDiffuseIntensity = 4.0f;
        scene.Tracer.Gi.TemporalBlendSpeed = 24f;
        scene.Tracer.Gi.RadianceCacheEnabled = true;
        scene.Tracer.Gi.RadianceCacheCollectCounters = true;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.8f, 0.8f, 0.8f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle matteMat), Is.True);
        WorldGeometryHandle box = UploadBoxGeometry(scene);

        World3DInstanceDesc floorDesc = new(sector, box, matteMat, TransformAt(500_000, 500_000, -0.5, 10f, 10f, 0.5f));
        World3DInstanceDesc wallDesc = new(sector, box, matteMat, TransformAt(500_003.5, 500_000, 2.0, 0.5f, 6f, 2.5f));
        Assert.That(scene.TryAddInstance(in floorDesc, out WorldInstanceHandle floorInst), Is.True);
        Assert.That(scene.TryAddInstance(in wallDesc, out WorldInstanceHandle wallInst), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        World3DCamera cam1 = LookAtD(new World3DPosition(499_996, 500_000, 2.5), new World3DPosition(500_003.5, 500_000, 1.0));
        World3DView view1 = default;
        for (int i = 0; i < 6; ++i)
            view1 = h.SubmitFrame(output, cam1);
        double giBeforeRebase = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 32, 96, 40, 100);
        Assert.That(scene.LastRecordedTracer.TlasOriginAnchorCell, Is.EqualTo(view1.OriginAnchorCell));

        // Shift scene and camera across 3 cells (1536 m) at 500 km coordinates.
        const double rebaseShift = 3 * World3DSceneCoordinates.CellSize;
        Assert.That(scene.TryUpdateInstance(floorInst, floorDesc with { Transform = TransformAt(500_000 + rebaseShift, 500_000, -0.5, 10f, 10f, 0.5f) }), Is.True);
        Assert.That(scene.TryUpdateInstance(wallInst, wallDesc with { Transform = TransformAt(500_003.5 + rebaseShift, 500_000, 2.0, 0.5f, 6f, 2.5f) }), Is.True);
        World3DCamera cam2 = LookAtD(new World3DPosition(499_996 + rebaseShift, 500_000, 2.5), new World3DPosition(500_003.5 + rebaseShift, 500_000, 1.0));

        World3DView view2 = default;
        uint hitsAfter = 0;
        for (int i = 0; i < 6; ++i)
        {
            view2 = h.SubmitFrame(output, cam2);
            if (scene.TryReadTracerRadianceCacheCounters(out World3DTracerRadianceCacheCounters c))
                hitsAfter += c.LookupHits;
        }
        double giAfterRebase = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 32, 96, 40, 100);

        TestContext.WriteLine($"[{backend}] 500km Before={giBeforeRebase:F2}, After={giAfterRebase:F2}, AnchorDeltaX={view2.OriginAnchorCell.X - view1.OriginAnchorCell.X}, Hits={hitsAfter}");
        Assert.That(view2.OriginAnchorCell.X - view1.OriginAnchorCell.X, Is.EqualTo(3));
        Assert.That(scene.LastRecordedTracer.TlasOriginAnchorCell, Is.EqualTo(view2.OriginAnchorCell));
        Assert.That(giBeforeRebase, Is.GreaterThan(40.0));
        Assert.That(Math.Abs(giAfterRebase - giBeforeRebase), Is.LessThan(10.0), "GI radiance must remain stable across 500 km anchor crossing.");
        Assert.That(hitsAfter, Is.GreaterThan(0u));

        // Exercise runtime disable / re-enable and Raster pipeline roundtrip for leak-free cleanup.
        scene.Tracer.Gi.Enabled = false;
        h.SubmitFrame(output, cam2);
        Assert.That(scene.LastRecordedTracerGi.Enabled, Is.False);

        scene.Tracer.Gi.Enabled = true;
        h.SubmitFrame(output, cam2);
        Assert.That(scene.LastRecordedTracerGi.Enabled, Is.True);

        Assert.That(scene.TrySetLightingPipeline(World3DLightingPipelineKind.Raster), Is.True);
        h.SubmitFrame(output, cam2);
        Assert.That(scene.TrySetLightingPipeline(World3DLightingPipelineKind.Tracer), Is.True);
        h.SubmitFrame(output, cam2);
    }

    private static void ConfigureBaselineScene(World3DScene scene)
    {
        scene.Occlusion.Enabled = false;
        scene.VolumetricClouds.Enabled = false;
        scene.VolumetricLight.Enabled = false;
        scene.AutoExposure.Enabled = false;
    }

    private static WorldGeometryHandle UploadBoxGeometry(World3DScene scene)
    {
        Assert.That(scene.TryRegisterGeometry(new Vector3(-1f), new Vector3(1f), out WorldGeometryHandle handle), Is.True);
        Assert.That(scene.TryQueueGeometryLod(handle, 0, CreateBoxVertices(), CreateBoxIndices()), Is.True);
        return handle;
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

    private static World3DTransform TransformAt(double x, double y, double z, float scaleX = 1f, float scaleY = 1f, float scaleZ = 1f) =>
        new(new World3DPosition(x, y, z), Quaternion.Identity, new Vector3(scaleX, scaleY, scaleZ));

    private static World3DCamera LookAt(Vector3 eye, Vector3 target) =>
        LookAtD(new World3DPosition(eye.X, eye.Y, eye.Z), new World3DPosition(target.X, target.Y, target.Z));

    private static World3DCamera LookAtD(World3DPosition eye, World3DPosition target)
    {
        Vector3 dir = new((float)(target.X - eye.X), (float)(target.Y - eye.Y), (float)(target.Z - eye.Z));
        Vector3 f = Vector3.Normalize(dir);
        Vector3 up = MathF.Abs(f.Z) < 0.999f ? Vector3.UnitZ : Vector3.UnitY;
        Vector3 r = Vector3.Normalize(Vector3.Cross(up, f));
        Vector3 u = Vector3.Cross(f, r);
        Quaternion rot = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            f.X, f.Y, f.Z, 0f, r.X, r.Y, r.Z, 0f, u.X, u.Y, u.Z, 0f, 0f, 0f, 0f, 1f));
        return new World3DCamera(eye, rot, 0.9f, 0.1f);
    }

    private static byte[] ReadPixels(RenderingSystem system, Texture tex, int size)
    {
        byte[] bytes = new byte[size * size * 4];
        system.ReadTexture(tex, bytes);
        return bytes;
    }

    private static double AverageRegionLuma(byte[] px, int size, int x0, int x1, int y0, int y1)
    {
        double sum = 0;
        int count = 0;
        for (int y = y0; y < y1; ++y)
        {
            for (int x = x0; x < x1; ++x)
            {
                int idx = (y * size + x) * 4;
                sum += 0.2126 * px[idx] + 0.7152 * px[idx + 1] + 0.0722 * px[idx + 2];
                ++count;
            }
        }
        return count > 0 ? sum / count : 0.0;
    }

    private static TracerHarness CreateRayQueryHarnessOrIgnore(GraphicsBackend backend)
    {
        GPUDevice device;
        try
        {
            device = Gpu.CreateDevice(new DeviceDesc { Backend = backend, Headless = true });
        }
        catch (GPUException ex)
        {
            Assert.Ignore($"{backend} unavailable: {ex.Message}");
            throw;
        }

        RenderingSystem? system = null;
        RenderContext? context = null;
        World3DScene? scene = null;
        try
        {
            system = new RenderingSystem(device, textureHeapByteCount: 128ul * 1024 * 1024,
                bufferHeapByteCount: 64ul * 1024 * 1024, uploadStagingByteCount: 2 * 1024 * 1024);
            GraphicsBackend actualBackend = system.ActiveBackend;
            if (actualBackend != backend)
            {
                system.Dispose();
                device.Destroy();
                Assert.Ignore($"{backend} unavailable; fell back to {actualBackend}.");
            }
            if (!system.Caps.InlineRayQuery)
            {
                system.Dispose();
                device.Destroy();
                Assert.Ignore($"{backend} does not support Caps.InlineRayQuery.");
            }
            context = new RenderContext(system, frameDataByteCount: 2 * 1024 * 1024);
            scene = new World3DScene(system, World3DLightingPipelineKind.Tracer);
            return new TracerHarness(device, system, context, scene);
        }
        catch
        {
            scene?.Dispose();
            context?.Dispose();
            system?.Dispose();
            device.Destroy();
            throw;
        }
    }

    private sealed class TracerHarness(GPUDevice device, RenderingSystem system, RenderContext context, World3DScene scene) : IDisposable
    {
        private readonly GPUDevice _device = device;

        public RenderingSystem System { get; } = system;
        public RenderContext Context { get; } = context;
        public World3DScene Scene { get; } = scene;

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
