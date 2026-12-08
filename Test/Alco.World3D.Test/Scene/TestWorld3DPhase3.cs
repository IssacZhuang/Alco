using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Exercises Phase 3 RasterGI infrastructure: clipmap math, freelist/fast-fly stress, custom voxelizer surface, and SSRTGI counter layout.</summary>
[TestFixture]
public sealed partial class TestWorld3DPhase3
{
    private const string CustomSurfaceModule = "TestPhase3CustomSurface";
    private const string CustomSurfaceSource = """
        #language slang 2025
        module TestPhase3CustomSurface;
        import World3DSurface;

        public struct TestPhase3CustomSurface : ISurface
        {
            public override float4 getBaseColor(SurfaceInput input)
            {
                return float4(0.15, 0.85, 0.95, 1.0);
            }

            public override float3 getEmissive(SurfaceInput input)
            {
                return float3(0.2, 4.5, 4.5);
            }

            public override float4 getVoxelBaseColor(VoxelSurfaceInput input)
            {
                return float4(0.15, 0.85, 0.95, 1.0);
            }

            public override float3 getVoxelEmissive(VoxelSurfaceInput input)
            {
                return float3(0.2, 4.5, 4.5);
            }
        };
        """;

    private static readonly Vector3 s_boxMin = new(-1f, -1f, -1f);
    private static readonly Vector3 s_boxMax = new(1f, 1f, 1f);
    private static readonly VertexPBR[] s_boxVertices = CreateBoxVertices();
    private static readonly uint[] s_boxIndices = CreateBoxIndices();

    /// <summary>Checks the named readback fields against the twenty consecutive GPU counter slots.</summary>
    [Test, Category("NoGPU")]
    public void NoGpuSsrtgiWork_MatchesCounterBufferLayout()
    {
        uint[] slots = Enumerable.Range(1, 20).Select(i => (uint)i).ToArray();
        Assert.That(Unsafe.SizeOf<World3DSsrtgiWork>(), Is.EqualTo(slots.Length * sizeof(uint)));
        var work = MemoryMarshal.Read<World3DSsrtgiWork>(MemoryMarshal.AsBytes(slots.AsSpan()));
        uint[] decoded =
        [
            work.Receivers, work.ScreenReceivers, work.HemisphereRejected, work.MarchedRays, work.FullSurfaceHits,
            work.PartialSurfaceHits, work.IneligibleSurfaceHits, work.FrustumExits, work.BudgetExits, work.SkyProofs,
            work.SkyHits, work.HiZLoads, work.DepthLoads, work.PlaneTests, work.ScreenFallbackCones, work.DirectVoxelCones,
            work.ClearRays, work.InvalidRays, work.OccludedRays, work.CellAdvances,
        ];
        Assert.That(decoded, Is.EqualTo(slots));
    }

    /// <summary>Verifies O(1) 64-bit clipmap scrolling, exact disjoint eviction counts, hysteresis, rollback, and 500 km anchor precision.</summary>
    [Test]
    public void NoGpuClipmap_ScrollsInO1ProducesDisjointEvictBoxesAndMaintains500KmPrecision()
    {
        World3DVoxelClipmap clipmap = new();
        clipmap.Plan(new World3DPosition(0, 0, 0), new World3DCell(0, 0, 0), 128, 0.25f, forceReset: false, out var resetPlan);
        Assert.That(resetPlan.BricksPerAxis, Is.EqualTo(16));
        Assert.That(resetPlan.ResetCascadeMask, Is.EqualTo(0b1111));
        Assert.That(resetPlan.EvictBoxCount, Is.EqualTo(4));
        Assert.That(resetPlan.EvictedBrickCount, Is.EqualTo(4 * 4096));
        clipmap.Commit();

        // Sub-brick hysteresis move: 0.4m is < 1 brick (2.0m for C0) -> zero eviction or scroll.
        clipmap.Plan(new World3DPosition(0.4, -0.3, 0.2), new World3DCell(0, 0, 0), 128, 0.25f, forceReset: false, out var wigglePlan);
        Assert.That(wigglePlan.ResetCascadeMask, Is.EqualTo(0));
        Assert.That(wigglePlan.ShiftedCascadeMask, Is.EqualTo(0));
        Assert.That(wigglePlan.EvictedBrickCount, Is.EqualTo(0));
        clipmap.Rollback();

        // Scroll by (+2.1m, -4.1m, +2.1m): C0 (2m brick) shifts (1, -2, 1), C1 (4m brick) shifts (0, -1, 0).
        clipmap.Plan(new World3DPosition(2.1, -4.1, 2.1), new World3DCell(0, 0, 0), 128, 0.25f, forceReset: false, out var scrollPlan);
        Assert.That(scrollPlan.ResetCascadeMask, Is.EqualTo(0));
        Assert.That(scrollPlan.ShiftedCascadeMask, Is.EqualTo(0b0011));
        const int b = 16;
        int expectedC0 = b * b * b - (b - 1) * (b - 2) * (b - 1);
        int expectedC1 = b * b * b - b * (b - 1) * b;
        Assert.That(scrollPlan.EvictedBrickCount, Is.EqualTo(expectedC0 + expectedC1));

        // Rollback drops pending shifts without altering committed origin.
        clipmap.Rollback();
        clipmap.Plan(new World3DPosition(0, 0, 0), new World3DCell(0, 0, 0), 128, 0.25f, forceReset: false, out var postRollbackPlan);
        Assert.That(postRollbackPlan.EvictedBrickCount, Is.EqualTo(0));
        clipmap.Commit();

        // 500 km teleport resets cleanly and emits anchor-relative origins bounded within 1 cell.
        World3DPosition farPos = new(500_000.0, -320_000.0, 120.0);
        Assert.That(World3DSceneCoordinates.TrySplitPosition(farPos, out World3DCell farCell, out _), Is.True);
        clipmap.Plan(farPos, farCell, 128, 0.25f, forceReset: false, out var farPlan);
        Assert.That(farPlan.ResetCascadeMask, Is.EqualTo(0b1111));
        for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
        {
            Vector3 rel = new(farPlan.Cascades[c].OriginVoxelSize.X, farPlan.Cascades[c].OriginVoxelSize.Y, farPlan.Cascades[c].OriginVoxelSize.Z);
            Assert.That(float.IsFinite(rel.X) && float.IsFinite(rel.Y) && float.IsFinite(rel.Z), Is.True);
            Assert.That(rel.Length(), Is.LessThan(1200f));
        }
        clipmap.Commit();

        // Small step at 500 km scrolls smoothly without resetting.
        clipmap.Plan(new World3DPosition(farPos.X + 2.1, farPos.Y, farPos.Z), farCell, 128, 0.25f, forceReset: false, out var farScrollPlan);
        Assert.That(farScrollPlan.ResetCascadeMask, Is.EqualTo(0));
        Assert.That(farScrollPlan.ShiftedCascadeMask, Is.EqualTo(1));
    }

    /// <summary>Verifies GPU freelist allocation, empty-air reclamation, rollback safety, and zero pool overflow across scrolling frames.</summary>
    [Test]
    public void VulkanGpuFreelist_ReclaimsEmptyAirAndRespectsBudgetAcrossScrolling()
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(192, 192);
        World3DScene scene = harness.Scene;
        scene.Shadows.Enabled = false;
        scene.RasterGi.Resolution = 64;
        scene.RasterGi.BaseVoxelSize = 0.5f;
        scene.RasterGi.StaticBrickPoolCapacity = 1024;
        scene.RasterGi.DynamicBrickPoolCapacity = 256;
        scene.RasterGi.StaticBrickBudgets = [256, 128, 64, 64];
        scene.RasterGi.BootstrapFullVolumeOnReset = false;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterGeometry(s_boxMin, s_boxMax, out WorldGeometryHandle boxGeom), Is.True);
        Assert.That(scene.TryQueueGeometryLod(boxGeom, 0, s_boxVertices, s_boxIndices), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = new Vector4(0.8f, 0.8f, 0.8f, 1f) }, out WorldMaterialHandle mat), Is.True);
        for (int i = 0; i < 16; ++i)
        {
            Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, boxGeom, mat,
                TransformAt(i * 4.0, 0.0, 0.0, 1.0f)), out _), Is.True);
        }

        // Warm upload and settle.
        for (int f = 0; f < 6; ++f)
            harness.SubmitFrame(output, LookAt(new Vector3(-6f + f * 3.5f, 0f, 3f), new Vector3(f * 3.5f + 4f, 0f, 0f)));

        Assert.That(scene.TryReadRasterGiCounters(out World3DRasterGiGpuCounters initialCounters), Is.True);
        Assert.That(initialCounters.StaticUsedBricks, Is.GreaterThan(0u));
        Assert.That(initialCounters.StaticUsedBricks, Is.LessThan(512u), "Empty sky bricks must be reclaimed to freelist.");
        Assert.That(initialCounters.StaticFallbackBricks, Is.EqualTo(0u));

        // Record & discard one scrolled frame, then resume scrolling and confirm zero leaks.
        World3DCamera discardCam = LookAt(new Vector3(50f, 0f, 3f), new Vector3(55f, 0f, 0f));
        harness.RecordFrame(output, discardCam);
        harness.Context.DiscardFrame();

        uint totalReclaimed = 0;
        for (int f = 0; f < 16; ++f)
        {
            harness.SubmitFrame(output, LookAt(new Vector3(f * 3.0f, 0f, 3f), new Vector3(f * 3.0f + 8f, 0f, 0f)));
            Assert.That(scene.TryReadRasterGiCounters(out World3DRasterGiGpuCounters c), Is.True);
            totalReclaimed += c.StaticReclaimedThisFrame;
            Assert.That(c.StaticFallbackBricks, Is.EqualTo(0u));
            Assert.That(c.StaticUsedBricks, Is.LessThan(512u));
        }
        Assert.That(totalReclaimed, Is.GreaterThan(0u));
    }

    /// <summary>Verifies custom IVoxelFeedSurface voxelization and dynamic instance GI movement with zero residual ghosts.</summary>
    [Test]
    public void VulkanGpuCustomSurfaceAndDynamicInstances_FeedAndTrackMovesCleanly()
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        const int size = 160;
        using Texture outLeft = harness.CreateOutput(size, size);
        using Texture outRight = harness.CreateOutput(size, size);

        World3DScene scene = harness.Scene;
        scene.Shadows.Enabled = false;
        scene.Lighting = scene.Lighting with { SunIntensity = 0f, SkyExposure = 0f, AmbientFloor = 0f };
        scene.RasterGi.Resolution = 64;
        scene.RasterGi.BaseVoxelSize = 0.25f;
        scene.RasterGi.StaticBrickPoolCapacity = 2048;
        scene.RasterGi.DynamicBrickPoolCapacity = 512;
        scene.RasterGi.BootstrapFullVolumeOnReset = true;
        scene.RasterGi.IndirectDiffuseIntensity = 2.0f;
        scene.RasterGi.TemporalBlendSpeed = 20f;

        harness.System.Shaders.Compiler.RegisterVirtualModule(CustomSurfaceModule, CustomSurfaceModule + ".slang", CustomSurfaceSource);

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterGeometry(s_boxMin, s_boxMax, out WorldGeometryHandle boxGeom), Is.True);
        Assert.That(scene.TryQueueGeometryLod(boxGeom, 0, s_boxVertices, s_boxIndices), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = Vector4.One, Roughness = 0.8f }, out WorldMaterialHandle whiteMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { SurfaceModule = CustomSurfaceModule }, out WorldMaterialHandle customMat), Is.True);

        // White receiving floor.
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, boxGeom, whiteMat,
            new World3DTransform(new World3DPosition(0, 0, -0.5), Quaternion.Identity, new Vector3(5f, 5f, 0.5f))), out _), Is.True);

        // Dynamic custom-surface cyan emissive crate initially on left (-Y).
        World3DInstanceDesc dynLeft = new(sector, boxGeom, customMat,
            new World3DTransform(new World3DPosition(0, -2.5, 0.9), Quaternion.Identity, new Vector3(0.75f, 0.75f, 0.75f)),
            Dynamic: true);
        Assert.That(scene.TryAddInstance(in dynLeft, out WorldInstanceHandle dynHandle), Is.True);

        World3DCamera cam = LookAt(new Vector3(-7f, 0f, 3.5f), new Vector3(0f, 0f, 0.2f));
        for (int i = 0; i < 4; ++i)
            harness.SubmitFrame(outLeft, cam);

        Assert.That(scene.TryReadRasterGiCounters(out World3DRasterGiGpuCounters dynCounters), Is.True);
        Assert.That(dynCounters.DynamicUsedBricks, Is.GreaterThan(0u));
        byte[] pxLeft = ReadPixels(harness.System, outLeft, size);

        // Move dynamic crate to right (+Y) and render enough frames for temporal settle.
        World3DInstanceDesc dynRight = dynLeft with
        {
            Transform = new World3DTransform(new World3DPosition(0, 2.5, 0.9), Quaternion.Identity, new Vector3(0.75f, 0.75f, 0.75f)),
        };
        Assert.That(scene.TryUpdateInstance(dynHandle, in dynRight), Is.True);
        for (int i = 0; i < 6; ++i)
            harness.SubmitFrame(outRight, cam);

        byte[] pxRight = ReadPixels(harness.System, outRight, size);
        double lFloorLeftFrame = AverageRegionLuma(pxLeft, size, (int)(size * 0.22), (int)(size * 0.36), (int)(size * 0.58), (int)(size * 0.72));
        double rFloorLeftFrame = AverageRegionLuma(pxLeft, size, (int)(size * 0.64), (int)(size * 0.78), (int)(size * 0.58), (int)(size * 0.72));
        double lFloorRightFrame = AverageRegionLuma(pxRight, size, (int)(size * 0.22), (int)(size * 0.36), (int)(size * 0.58), (int)(size * 0.72));
        double rFloorRightFrame = AverageRegionLuma(pxRight, size, (int)(size * 0.64), (int)(size * 0.78), (int)(size * 0.58), (int)(size * 0.72));

        Assert.That(lFloorLeftFrame, Is.GreaterThan(rFloorLeftFrame + 10.0), "Left floor receives cyan GI when dynamic emitter is on the left.");
        Assert.That(rFloorRightFrame, Is.GreaterThan(lFloorRightFrame + 10.0), "Right floor receives cyan GI after dynamic emitter moves right with no ghost on the left.");
    }

    /// <summary>Stresses rapid camera flight through many static instances ensuring O(1) CPU prepare times and zero pool exhaustion.</summary>
    [Test]
    public void VulkanGpuFastCameraFly_HasFlatCpuRecordTimeWithoutPoolExhaustion()
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact, textureHeapMb: 96);
        using Texture output = harness.CreateOutput(256, 256);
        World3DScene scene = harness.Scene;
        scene.Shadows.Enabled = false;
        scene.RasterGi.Resolution = 64;
        scene.RasterGi.BaseVoxelSize = 0.5f;
        scene.RasterGi.StaticBrickPoolCapacity = 2048;
        scene.RasterGi.DynamicBrickPoolCapacity = 256;
        scene.RasterGi.StaticBrickBudgets = [512, 256, 128, 128];
        scene.RasterGi.BootstrapFullVolumeOnReset = false;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterGeometry(s_boxMin, s_boxMax, out WorldGeometryHandle geom), Is.True);
        Assert.That(scene.TryQueueGeometryLod(geom, 0, s_boxVertices, s_boxIndices), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = new Vector4(0.75f, 0.72f, 0.68f, 1f) }, out WorldMaterialHandle mat), Is.True);

        for (int i = 0; i < 300; ++i)
        {
            double x = (i % 50) * 4.0;
            double y = ((i / 50) - 2.5) * 6.0;
            Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, mat, TransformAt(x, y, 1.0, 1.0f)), out _), Is.True);
        }

        // Frame 0 uploads geometry.
        harness.SubmitFrame(output, LookAt(new Vector3(-5f, 0f, 3f), new Vector3(10f, 0f, 1f)));

        List<double> msSamples = [];
        for (int f = 0; f < 30; ++f)
        {
            World3DCamera cam = LookAt(new Vector3(f * 3.5f, 0f, 4f), new Vector3(f * 3.5f + 12f, 0f, 1f));
            long t0 = Stopwatch.GetTimestamp();
            harness.SubmitFrame(output, cam);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (f >= 2)
                msSamples.Add(elapsedMs);
        }

        Assert.That(scene.TryReadRasterGiCounters(out World3DRasterGiGpuCounters counters), Is.True);
        Assert.That(counters.StaticFallbackBricks, Is.EqualTo(0u));

        msSamples.Sort();
        double median = msSamples[msSamples.Count / 2];
        double max = msSamples[^1];
        Assert.That(max, Is.LessThan(Math.Max(median * 4.0, median + 15.0)),
            $"Fast camera fly exhibited spike: median={median:F2}ms, max={max:F2}ms.");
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

    private static double AverageRegionLuma(byte[] px, int size, int x0, int x1, int y0, int y1)
    {
        (double r, double g, double b) = AverageRegionRgb(px, size, x0, x1, y0, y1);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static VertexPBR[] CreateBoxVertices() =>
    [
        // -Z face
        new(new Vector3(-1, -1, -1), -Vector3.UnitZ, Vector2.Zero),
        new(new Vector3(-1, 1, -1), -Vector3.UnitZ, Vector2.UnitY),
        new(new Vector3(1, 1, -1), -Vector3.UnitZ, Vector2.One),
        new(new Vector3(1, -1, -1), -Vector3.UnitZ, Vector2.UnitX),
        // +Z face
        new(new Vector3(-1, -1, 1), Vector3.UnitZ, Vector2.Zero),
        new(new Vector3(1, -1, 1), Vector3.UnitZ, Vector2.UnitX),
        new(new Vector3(1, 1, 1), Vector3.UnitZ, Vector2.One),
        new(new Vector3(-1, 1, 1), Vector3.UnitZ, Vector2.UnitY),
        // +X face
        new(new Vector3(1, -1, -1), Vector3.UnitX, Vector2.Zero),
        new(new Vector3(1, 1, -1), Vector3.UnitX, Vector2.UnitX),
        new(new Vector3(1, 1, 1), Vector3.UnitX, Vector2.One),
        new(new Vector3(1, -1, 1), Vector3.UnitX, Vector2.UnitY),
        // -X face
        new(new Vector3(-1, -1, -1), -Vector3.UnitX, Vector2.Zero),
        new(new Vector3(-1, -1, 1), -Vector3.UnitX, Vector2.UnitY),
        new(new Vector3(-1, 1, 1), -Vector3.UnitX, Vector2.One),
        new(new Vector3(-1, 1, -1), -Vector3.UnitX, Vector2.UnitX),
        // +Y face
        new(new Vector3(1, 1, -1), Vector3.UnitY, Vector2.Zero),
        new(new Vector3(-1, 1, -1), Vector3.UnitY, Vector2.UnitX),
        new(new Vector3(-1, 1, 1), Vector3.UnitY, Vector2.One),
        new(new Vector3(1, 1, 1), Vector3.UnitY, Vector2.UnitY),
        // -Y face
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
                Scene.RasterGi.SsrtgiEnabled = false;
                Scene.Forward.Enabled = false;
                Scene.VolumetricClouds.Enabled = false;
                Scene.VolumetricLight.Enabled = false;
                Scene.Ssr.Enabled = false;
                Scene.AutoExposure.Enabled = false;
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

        public World3DView RecordFrame(Texture output, World3DCamera camera)
        {
            Context.BeginFrame();
            RenderGraphTarget target = RenderGraphTarget.FromTexture(output);
            Assert.That(Scene.TryRecordFrame(Context, camera, new Extent2D(output.Extent.X, output.Extent.Y),
                out World3DView view, target, RGUsage.TransferRead, renderWorld: true, deltaTime: 1f / 30f), Is.True);
            return view;
        }

        public World3DView SubmitFrame(Texture output, World3DCamera camera)
        {
            World3DView view = RecordFrame(output, camera);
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
