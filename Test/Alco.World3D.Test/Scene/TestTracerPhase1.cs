using System.Numerics;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Exercises Tracer Phase 1: dual-pipeline selection, big-world BVH/LOD/compaction, dynamic refit, and runtime pipeline switching.</summary>
[TestFixture]
public sealed class TestTracerPhase1
{
    private static readonly Vector3 s_boxMin = new(-1f, -1f, -1f);
    private static readonly Vector3 s_boxMax = new(1f, 1f, 1f);
    private static readonly VertexPBR[] s_boxVertices = CreateBoxVertices();
    private static readonly uint[] s_boxIndices = CreateBoxIndices();

    /// <summary>Verifies default Raster selection, Auto fallback when InlineRayQuery is unsupported, and explicit Tracer Unsupported error.</summary>
    [Test]
    [Category("NoGPU")]
    public void PipelineSelection_NoGpu_DefaultsToRaster_AndRejectsExplicitTracer()
    {
        GPUDevice device = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.NoGPU, Headless = true });
        RenderingSystem? system = null;
        try
        {
            system = new RenderingSystem(device, textureHeapByteCount: 2 * 1024 * 1024,
                bufferHeapByteCount: 2 * 1024 * 1024, uploadStagingByteCount: 512 * 1024);

            using (World3DScene defaultScene = new(system))
            {
                Assert.That(defaultScene.ActiveLightingPipeline, Is.EqualTo(World3DLightingPipelineKind.Raster));
            }

            using (World3DScene autoScene = new(system, World3DLightingPipelineKind.Auto))
            {
                Assert.That(autoScene.ActiveLightingPipeline, Is.EqualTo(World3DLightingPipelineKind.Raster));
                Assert.That(autoScene.TrySetLightingPipeline(World3DLightingPipelineKind.Tracer), Is.False);
                Assert.That(autoScene.ActiveLightingPipeline, Is.EqualTo(World3DLightingPipelineKind.Raster));
            }

            GPUException? ex = Assert.Throws<GPUException>(() => _ = new World3DScene(system, World3DLightingPipelineKind.Tracer));
            Assert.That(ex!.Error, Is.EqualTo(Error.Unsupported));
        }
        finally
        {
            system?.Dispose();
            device.Destroy();
        }
    }

    /// <summary>Verifies VulkanCompact leaves InlineRayQuery disabled, falls Auto back to Raster, and throws Error.Unsupported on explicit Tracer.</summary>
    [Test]
    [NonParallelizable]
    [Category("AlcoGpu")]
    [Category("VulkanCompact")]
    public void PipelineSelection_VulkanCompact_FallsBackAndRejectsExplicitTracer()
    {
        GPUDevice device;
        try
        {
            device = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.VulkanCompact, Headless = true });
        }
        catch (GPUException ex)
        {
            Assert.Ignore($"VulkanCompact unavailable: {ex.Message}");
            return;
        }

        RenderingSystem? system = null;
        try
        {
            system = new RenderingSystem(device, textureHeapByteCount: 16 * 1024 * 1024,
                bufferHeapByteCount: 16 * 1024 * 1024, uploadStagingByteCount: 512 * 1024);
            if (system.ActiveBackend != GraphicsBackend.VulkanCompact)
                Assert.Ignore($"VulkanCompact fell back to {system.ActiveBackend}.");

            Assert.That(system.Caps.InlineRayQuery, Is.False);

            using (World3DScene autoScene = new(system, World3DLightingPipelineKind.Auto))
            {
                Assert.That(autoScene.ActiveLightingPipeline, Is.EqualTo(World3DLightingPipelineKind.Raster));
                Assert.That(autoScene.TrySetLightingPipeline(World3DLightingPipelineKind.Tracer), Is.False);
                Assert.That(autoScene.ActiveLightingPipeline, Is.EqualTo(World3DLightingPipelineKind.Raster));
            }

            GPUException? ex = Assert.Throws<GPUException>(() => _ = new World3DScene(system, World3DLightingPipelineKind.Tracer));
            Assert.That(ex!.Error, Is.EqualTo(Error.Unsupported));
        }
        finally
        {
            system?.Dispose();
            device.Destroy();
        }
    }

    /// <summary>Verifies Auto selects Tracer when hardware InlineRayQuery is supported.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [NonParallelizable]
    [Category("AlcoGpu")]
    public void PipelineSelection_AutoSelectsTracer_WhenInlineRayQuerySupported(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend, World3DLightingPipelineKind.Auto);
        Assert.That(h.Scene.ActiveLightingPipeline, Is.EqualTo(World3DLightingPipelineKind.Tracer));
    }

    /// <summary>Verifies BVH LOD distance selection and hysteresis prevent rapid oscillation across threshold boundaries.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [NonParallelizable]
    [Category("AlcoGpu")]
    public void TracerBvh_LodSwitching_AndHysteresis_FollowDistance(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        scene.Tracer.Bvh.EnableCompaction = false;
        scene.Tracer.Bvh.LodHysteresisFraction = 0.2f;
        scene.Tracer.Bvh.LodDistanceScale = 1.0f;
        scene.Tracer.Bvh.LodDistanceBiasMeters = 0f;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = Vector4.One }, out WorldMaterialHandle mat), Is.True);
        Assert.That(scene.TryRegisterGeometry(s_boxMin, s_boxMax, out WorldGeometryHandle geom), Is.True);
        Assert.That(scene.TryQueueGeometryLod(geom, 0, s_boxVertices, s_boxIndices, minimumDistance: 0f), Is.True);
        Assert.That(scene.TryQueueGeometryLod(geom, 1, s_boxVertices, s_boxIndices, minimumDistance: 20f), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, mat, TransformAt(10, 0, 0)), out _), Is.True);

        using Texture output = h.CreateOutput(64, 64);

        // At Eye.X = 0: effective distance ~= 10 - 0.866 = 9.13 (< 20) -> LOD 0.
        h.SubmitFrame(output, LookAt(new Vector3(0, 0, 0), new Vector3(10, 0, 0)));
        Assert.That(scene.LastRecordedTracer.Lod0InstanceCount, Is.EqualTo(1));
        Assert.That(scene.LastRecordedTracer.Lod1InstanceCount, Is.EqualTo(0));

        // At Eye.X = -12: effective distance ~= 21.13 (< 20 * 1.2 = 24) -> stays on LOD 0 due to hysteresis.
        h.SubmitFrame(output, LookAt(new Vector3(-12, 0, 0), new Vector3(10, 0, 0)));
        Assert.That(scene.LastRecordedTracer.Lod0InstanceCount, Is.EqualTo(1));
        Assert.That(scene.LastRecordedTracer.Lod1InstanceCount, Is.EqualTo(0));

        // At Eye.X = -25: effective distance ~= 34.13 (> 24) -> switches to LOD 1.
        h.SubmitFrame(output, LookAt(new Vector3(-25, 0, 0), new Vector3(10, 0, 0)));
        Assert.That(scene.LastRecordedTracer.Lod0InstanceCount, Is.EqualTo(0));
        Assert.That(scene.LastRecordedTracer.Lod1InstanceCount, Is.EqualTo(1));

        // At Eye.X = -9: effective distance ~= 18.13 (> 20 * 0.8 = 16) -> stays on LOD 1 due to hysteresis.
        h.SubmitFrame(output, LookAt(new Vector3(-9, 0, 0), new Vector3(10, 0, 0)));
        Assert.That(scene.LastRecordedTracer.Lod0InstanceCount, Is.EqualTo(0));
        Assert.That(scene.LastRecordedTracer.Lod1InstanceCount, Is.EqualTo(1));

        // At Eye.X = 0: effective distance ~= 9.13 (< 16) -> returns to LOD 0.
        h.SubmitFrame(output, LookAt(new Vector3(0, 0, 0), new Vector3(10, 0, 0)));
        Assert.That(scene.LastRecordedTracer.Lod0InstanceCount, Is.EqualTo(1));
        Assert.That(scene.LastRecordedTracer.Lod1InstanceCount, Is.EqualTo(0));
    }

    /// <summary>Verifies non-blocking async BLAS compaction completes across frames without altering rendered shadows.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [NonParallelizable]
    [Category("AlcoGpu")]
    public void TracerBvh_AsyncBlasCompaction_CompletesWithShadowParity(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        scene.Occlusion.Enabled = false;
        scene.VolumetricClouds.Enabled = false;
        scene.VolumetricLight.Enabled = false;
        scene.AutoExposure.Enabled = false;
        scene.Tracer.Gi.Enabled = false;
        scene.Tracer.Bvh.EnableCompaction = true;
        scene.Tracer.Bvh.CompactionMinTriangles = 64;
        scene.Tracer.SunShadow.EnableTemporalDenoise = false;
        scene.Tracer.SunShadow.EnableSpatialDenoise = false;
        scene.Tracer.SunShadow.SunAngularRadiusDegrees = 0f;
        scene.Lighting = scene.Lighting with
        {
            DirectionToSun = Vector3.Normalize(new Vector3(0.3f, 0.0f, 0.95f)),
            SunIntensity = 10f,
            AmbientFloor = 0f,
        };

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.8f, 0.8f, 0.8f, 1f),
            Roughness = 0.85f,
        }, out WorldMaterialHandle mat), Is.True);

        WorldGeometryHandle floorGeom = UploadBoxGeometry(scene);
        (VertexPBR[] gridVerts, uint[] gridIndices, Vector3 gridMin, Vector3 gridMax) = CreateDenseGridPanel(16, 16);
        Assert.That(scene.TryRegisterGeometry(gridMin, gridMax, out WorldGeometryHandle blockerGeom), Is.True);
        Assert.That(scene.TryQueueGeometryLod(blockerGeom, 0, gridVerts, gridIndices), Is.True);

        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, floorGeom, mat,
            new World3DTransform(new World3DPosition(0, 0, -0.5), Quaternion.Identity, new Vector3(20, 20, 0.5f))), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, blockerGeom, mat,
            new World3DTransform(new World3DPosition(10, -2.5, 4.0), Quaternion.Identity, new Vector3(2.5f, 2.5f, 1.0f))), out _), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        World3DCamera cam = LookAt(new Vector3(0, 0, 6), new Vector3(10, 0, 0));

        h.SubmitFrame(output, cam);
        World3DTracerStats initial = scene.LastRecordedTracer;
        Assert.That(initial.FrameBlasBuilds, Is.GreaterThanOrEqualTo(1));
        Assert.That(initial.ResidentBlasCount, Is.GreaterThanOrEqualTo(1));
        byte[] preCompact = ReadPixels(h.System, output, 128);

        for (int f = 0; f < 6 && scene.LastRecordedTracer.CompactedBlasCount == 0; ++f)
            h.SubmitFrame(output, cam);

        World3DTracerStats after = scene.LastRecordedTracer;
        TestContext.Out.WriteLine($"[{backend}] Compacted={after.CompactedBlasCount}, SavedBytes={after.TotalBlasSavedBytes}");
        if (h.System.Caps.AccelerationStructureCompaction)
        {
            Assert.That(after.CompactedBlasCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(after.TotalBlasSavedBytes, Is.GreaterThan(0ul));
        }

        byte[] postCompact = ReadPixels(h.System, output, 128);
        double litBefore = AverageRegionLuma(preCompact, 128, 82, 108, 60, 86);
        double shadowBefore = AverageRegionLuma(preCompact, 128, 22, 46, 60, 86);
        double litAfter = AverageRegionLuma(postCompact, 128, 82, 108, 60, 86);
        double shadowAfter = AverageRegionLuma(postCompact, 128, 22, 46, 60, 86);
        Assert.That(litAfter, Is.GreaterThan(shadowAfter + 25.0));
        Assert.That(Math.Abs(litAfter - litBefore), Is.LessThanOrEqualTo(3.0));
        Assert.That(Math.Abs(shadowAfter - shadowBefore), Is.LessThanOrEqualTo(3.0));
    }

    /// <summary>Verifies dynamic TLAS refit, DiscardFrame rollback recovery, instance/geometry removal, and zero GPU leaks.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [NonParallelizable]
    [Category("AlcoGpu")]
    public void TracerBvh_DynamicRefit_DiscardFrameRollback_AndCleanup_HaveZeroLeaks(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        scene.Occlusion.Enabled = false;
        scene.VolumetricClouds.Enabled = false;
        scene.VolumetricLight.Enabled = false;
        scene.AutoExposure.Enabled = false;
        scene.LightingDebugView = World3DLightingDebugView.ShadowFactor;
        scene.Tracer.Bvh.EnableTlasRefit = true;
        scene.Tracer.SunShadow.EnableTemporalDenoise = false;
        scene.Tracer.SunShadow.EnableSpatialDenoise = false;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = Vector4.One }, out WorldMaterialHandle mat), Is.True);
        WorldGeometryHandle box = UploadBoxGeometry(scene);

        World3DInstanceDesc dynDesc = new(sector, box, mat, TransformAt(10, 0, 0), Dynamic: true);
        Assert.That(scene.TryAddInstance(in dynDesc, out WorldInstanceHandle dynInst), Is.True);

        using Texture output = h.CreateOutput(64, 64);
        World3DCamera cam = LookAt(new Vector3(0, 0, 0), new Vector3(10, 0, 0));

        // Initial build frame
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedTracer.TlasRebuiltThisFrame, Is.True);
        Assert.That(scene.LastRecordedTracer.ActiveTlasInstanceCount, Is.EqualTo(1));

        // Static idle frame -> neither rebuild nor refit
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedTracer.TlasRebuiltThisFrame, Is.False);
        Assert.That(scene.LastRecordedTracer.TlasRefittedThisFrame, Is.False);

        // Dynamic transform update -> TLAS refit when supported
        Assert.That(scene.TryUpdateInstance(dynInst, dynDesc with { Transform = TransformAt(10, 0.5, 0) }), Is.True);
        h.SubmitFrame(output, cam);
        if (h.System.Caps.AccelerationStructureUpdate)
            Assert.That(scene.LastRecordedTracer.TlasRefittedThisFrame, Is.True);
        else
            Assert.That(scene.LastRecordedTracer.TlasRebuiltThisFrame, Is.True);

        // Record then DiscardFrame -> must roll back cleanly and recover on next real submission
        Assert.That(scene.TryUpdateInstance(dynInst, dynDesc with { Transform = TransformAt(10, 1.0, 0) }), Is.True);
        h.Context.BeginFrame();
        Assert.That(scene.TryRecordFrame(h.Context, cam, new Extent2D(64, 64), out _, RenderGraphTarget.FromTexture(output),
            RGUsage.TransferRead), Is.True);
        h.Context.DiscardFrame();

        Assert.That(scene.TryUpdateInstance(dynInst, dynDesc with { Transform = TransformAt(10, 1.5, 0) }), Is.True);
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedTracer.HasTlas, Is.True);
        Assert.That(scene.LastRecordedTracer.ActiveTlasInstanceCount, Is.EqualTo(1));

        // Remove instance & geometry -> TLAS/BLAS counts drop to 0 cleanly
        Assert.That(scene.TryRemoveInstance(dynInst), Is.True);
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedTracer.HasTlas, Is.False);
        Assert.That(scene.LastRecordedTracer.ActiveTlasInstanceCount, Is.EqualTo(0));

        Assert.That(scene.TryRemoveGeometry(box), Is.True);
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedTracer.ResidentBlasCount, Is.EqualTo(0));
    }

    /// <summary>Verifies runtime switching from default Raster to Tracer and back preserves scene instances, exercises Forward/VolLight/ShadowFactor, and leaks zero GPU resources.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [NonParallelizable]
    [Category("AlcoGpu")]
    public void RuntimePipelineSwitch_RasterToTracerAndBack_PreservesAssetsAndHasZeroLeaks(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend, World3DLightingPipelineKind.Raster);
        World3DScene scene = h.Scene;
        Assert.That(scene.ActiveLightingPipeline, Is.EqualTo(World3DLightingPipelineKind.Raster));

        scene.Occlusion.Enabled = false;
        scene.VolumetricClouds.Enabled = false;
        scene.VolumetricLight.Enabled = true;
        scene.Forward.Enabled = true;
        scene.AutoExposure.Enabled = false;
        scene.Tracer.SunShadow.EnableTemporalDenoise = false;
        scene.Tracer.SunShadow.EnableSpatialDenoise = false;
        scene.Tracer.SunShadow.SunAngularRadiusDegrees = 0f;
        scene.Lighting = scene.Lighting with { DirectionToSun = Vector3.Normalize(new Vector3(0.05f, 0f, 1f)) };

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = Vector4.One }, out WorldMaterialHandle opaqueMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.8f, 0.9f, 1.0f, 0.5f),
            AlphaMode = World3DAlphaMode.Blend,
        }, out WorldMaterialHandle glassMat), Is.True);
        WorldGeometryHandle box = UploadBoxGeometry(scene);

        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, opaqueMat,
            TransformAt(0, 0, -0.5, scaleX: 25f, scaleY: 25f, scaleZ: 0.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, opaqueMat,
            TransformAt(0, -5.0, 5.0, scaleX: 8f, scaleY: 4.5f, scaleZ: 0.4f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, glassMat,
            TransformAt(0, 3.0, 1.2, scaleX: 0.2f, scaleY: 1.0f, scaleZ: 1.0f)), out _), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        World3DCamera cam = LookAt(new Vector3(-12, 0, 3.5f), new Vector3(0, 0, 0f));

        // 1. Raster baseline frames
        h.SubmitFrame(output, cam);
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedShadows.ShadowDrawCalls, Is.GreaterThan(0));
        Assert.That(scene.LastRecordedVolumetricLight.Enabled, Is.True);
        Assert.That(scene.LastRecordedForward.Enabled, Is.True);

        // 2. Runtime switch Raster -> Tracer
        Assert.That(scene.TrySetLightingPipeline(World3DLightingPipelineKind.Tracer), Is.True);
        Assert.That(scene.ActiveLightingPipeline, Is.EqualTo(World3DLightingPipelineKind.Tracer));

        h.SubmitFrame(output, cam);
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedTracer.HasTlas, Is.True);
        Assert.That(scene.LastRecordedTracer.ActiveTlasInstanceCount, Is.EqualTo(2));
        Assert.That(scene.LastRecordedVolumetricLight.Enabled, Is.True);
        Assert.That(scene.LastRecordedForward.Enabled, Is.True);

        scene.LightingDebugView = World3DLightingDebugView.ShadowFactor;
        h.SubmitFrame(output, cam);
        byte[] tracerShadowPx = ReadPixels(h.System, output, 128);
        Assert.That(AverageRegionLuma(tracerShadowPx, 128, 86, 114, 70, 96), Is.GreaterThan(200.0));
        Assert.That(AverageRegionLuma(tracerShadowPx, 128, 14, 42, 70, 96), Is.LessThan(40.0));

        // 3. Runtime switch Tracer -> Raster
        scene.LightingDebugView = World3DLightingDebugView.None;
        Assert.That(scene.TrySetLightingPipeline(World3DLightingPipelineKind.Raster), Is.True);
        Assert.That(scene.ActiveLightingPipeline, Is.EqualTo(World3DLightingPipelineKind.Raster));

        h.SubmitFrame(output, cam);
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedShadows.ShadowDrawCalls, Is.GreaterThan(0));
        Assert.That(scene.LastRecordedVolumetricLight.Enabled, Is.True);
        Assert.That(scene.LastRecordedForward.Enabled, Is.True);

        scene.LightingDebugView = World3DLightingDebugView.ShadowFactor;
        h.SubmitFrame(output, cam);
        byte[] rasterShadowPx = ReadPixels(h.System, output, 128);
        Assert.That(AverageRegionLuma(rasterShadowPx, 128, 86, 114, 70, 96), Is.GreaterThan(200.0));
        Assert.That(AverageRegionLuma(rasterShadowPx, 128, 14, 42, 70, 96), Is.LessThan(40.0));

        // 4. Switch back to Tracer once more before disposal to verify zero leaks across multiple switches.
        scene.LightingDebugView = World3DLightingDebugView.None;
        Assert.That(scene.TrySetLightingPipeline(World3DLightingPipelineKind.Tracer), Is.True);
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedTracer.HasTlas, Is.True);
    }

    private static WorldGeometryHandle UploadBoxGeometry(World3DScene scene)
    {
        Assert.That(scene.TryRegisterGeometry(s_boxMin, s_boxMax, out WorldGeometryHandle geom), Is.True);
        Assert.That(scene.TryQueueGeometryLod(geom, 0, s_boxVertices, s_boxIndices), Is.True);
        return geom;
    }

    private static (VertexPBR[] Vertices, uint[] Indices, Vector3 Min, Vector3 Max) CreateDenseGridPanel(int cols, int rows)
    {
        int vxCount = cols + 1;
        int vyCount = rows + 1;
        VertexPBR[] verts = new VertexPBR[vxCount * vyCount];
        uint[] indices = new uint[cols * rows * 6];
        for (int y = 0; y < vyCount; ++y)
        {
            for (int x = 0; x < vxCount; ++x)
            {
                float fx = (float)x / cols * 2f - 1f;
                float fy = (float)y / rows * 2f - 1f;
                verts[y * vxCount + x] = new VertexPBR(
                    new Vector3(fx, fy, 0f),
                    Vector3.UnitZ,
                    new Vector2((float)x / cols, (float)y / rows));
            }
        }
        int dst = 0;
        for (int y = 0; y < rows; ++y)
        {
            for (int x = 0; x < cols; ++x)
            {
                uint i00 = (uint)(y * vxCount + x);
                uint i10 = i00 + 1u;
                uint i01 = i00 + (uint)vxCount;
                uint i11 = i01 + 1u;
                indices[dst++] = i00;
                indices[dst++] = i10;
                indices[dst++] = i11;
                indices[dst++] = i00;
                indices[dst++] = i11;
                indices[dst++] = i01;
            }
        }
        return (verts, indices, new Vector3(-1f, -1f, -0.05f), new Vector3(1f, 1f, 0.05f));
    }

    private static World3DTransform TransformAt(double x, double y, double z, float scaleX = 1f, float scaleY = 1f, float scaleZ = 1f) =>
        new(new World3DPosition(x, y, z), Quaternion.Identity, new Vector3(scaleX, scaleY, scaleZ));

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

    private static TracerHarness CreateRayQueryHarnessOrIgnore(
        GraphicsBackend backend,
        World3DLightingPipelineKind pipelineKind = World3DLightingPipelineKind.Tracer)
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
            scene = new World3DScene(system, pipelineKind);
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
