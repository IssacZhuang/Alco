using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Verifies RasterGI and SSRTGI optimization passes on VulkanCompact.</summary>
[TestFixture]
public sealed class TestSsrtgiOptimizations
{
    private const int Size = 128;
    private static readonly World3DCamera s_cam = new(new(0, 0, 0.95), Quaternion.Identity, MathF.PI / 2, 0.1f);
    private static readonly Vector3 s_boxMin = new(-1f, -1f, -1f);
    private static readonly Vector3 s_boxMax = new(1f, 1f, 1f);
    private static readonly VertexPBR[] s_boxVertices = CreateBoxVertices();
    private static readonly uint[] s_boxIndices = CreateBoxIndices();

    /// <summary>Checks P0-1: split Trace -> 8-octant BinRays -> VoxelFallback -> Resolve energy and exact ray/cone accounting.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_SplitHybridPipelineMatchesEnergyAndFallbackWork()
    {
        using Harness h = new();
        using Texture output = h.CreateOutput(Size, Size);
        ConfigureBase(h.Scene, half: false);
        World3DScene scene = h.Scene;
        scene.RasterGi.SsrtgiOnly = false;
        scene.RasterGi.SsrtgiReference = false;
        scene.RasterGi.SsrtgiRaysPerReceiver = 4;
        scene.RasterGi.SsrtgiAdaptiveRayBudget = false;
        scene.RasterGi.SsrtgiWorkDiagnostics = true;

        World3DInstanceDesc floor = AddFloor(scene, new World3DMaterialDesc());
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Emissive = new(1.2f, 0.1f, 0.05f) }, out var redMat), Is.True);
        Assert.That(scene.TryAddInstance(floor with { Material = redMat, Dynamic = true, AffectsGlobalIllumination = true, Transform = new(new(2.125, 0, 2), Quaternion.Identity, new(0.125f, 5, 2.125f)) }, out _), Is.True);

        // First frame warms up brick page tables; second frame records full diagnostics.
        h.SubmitFrame(output, s_cam);
        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        h.SubmitFrame(output, s_cam);
        Assert.That(scene.TryReadSsrtgiWork(out World3DSsrtgiWork work), Is.True);
        byte[] pixels = ReadPixels(h.System, output, Size);
        (double r, double g, double b) = AverageRegionRgb(pixels, Size, 40, 88, 99, 107);

        Assert.That(work.Receivers, Is.EqualTo((uint)(Size * Size)));
        Assert.That(work.ScreenReceivers, Is.EqualTo(work.Receivers));
        Assert.That(work.HemisphereRejected + work.MarchedRays + work.InvalidRays, Is.EqualTo(4u * work.ScreenReceivers));
        uint resolvedScreenOnly = work.FullSurfaceHits + work.HemisphereRejected + work.SkyHits;
        Assert.That(work.ScreenFallbackCones, Is.EqualTo(4u * work.ScreenReceivers - resolvedScreenOnly));
        Assert.That(work.DirectVoxelCones, Is.Zero);
        Assert.That(r, Is.GreaterThan(35.0));
        Assert.That(r, Is.GreaterThan(g * 2.0));
        Assert.That(b, Is.LessThan(r));
    }

    /// <summary>Checks P0-2: SVGF moments + À-Trous filter reduces spatial noise without bleeding across a depth edge.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_SvgfAtrousReducesVarianceWithoutEdgeBleed()
    {
        using Harness h = new();
        using Texture output = h.CreateOutput(Size, Size);
        ConfigureBase(h.Scene, half: false);
        World3DScene scene = h.Scene;
        scene.RasterGi.SsrtgiOnly = true;
        scene.RasterGi.SsrtgiReference = false;
        scene.RasterGi.SsrtgiRaysPerReceiver = 2;
        scene.RasterGi.SsrtgiAdaptiveRayBudget = false;

        World3DInstanceDesc floor = AddFloor(scene, new World3DMaterialDesc());
        Assert.That(scene.TryRegisterGeometry(s_boxMin, s_boxMax, out var boxGeo), Is.True);
        Assert.That(scene.TryQueueGeometryLod(boxGeo, 0, s_boxVertices, s_boxIndices), Is.True);

        // Checkerboard high-frequency floor + back white wall -> 2-ray Monte Carlo induces high spatial variance before SVGF.
        byte[] checker = new byte[8 * 8 * 4];
        for (int y = 0; y < 8; ++y)
            for (int x = 0; x < 8; ++x)
            {
                int i = (y * 8 + x) * 4;
                bool lit = ((x ^ y) & 1) == 0;
                checker[i] = lit ? (byte)255 : (byte)20;
                checker[i + 1] = lit ? (byte)120 : (byte)10;
                checker[i + 2] = lit ? (byte)40 : (byte)10;
                checker[i + 3] = 255;
            }
        Assert.That(scene.TryCreateTexture(new TextureDesc { Extent = new(8, 8, 1), Format = Format.Rgba8Unorm }, checker, out var emitTex), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Emissive = new(3.5f, 2.0f, 1.0f), EmissiveTexture = emitTex, Sampler = World3DMaterialSampler.NearestRepeat }, out var checkerMat), Is.True);
        Assert.That(scene.TryAddInstance(floor with { Material = checkerMat, Dynamic = true, AffectsGlobalIllumination = true, Transform = new(new(1.8, 0, -0.10), Quaternion.Identity, new(1.2f, 2.5f, 0.1f)) }, out _), Is.True);

        // Lit back white receiver wall.
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = new(1, 1, 1, 1) }, out var whiteMat), Is.True);
        Assert.That(scene.TryAddInstance(floor with { Material = whiteMat, Dynamic = true, AffectsGlobalIllumination = false, Transform = new(new(2.8, 0, 1.5), Quaternion.Identity, new(0.15f, 3.0f, 1.5f)) }, out _), Is.True);

        // Unlit black foreground pillar at X = 0.85 separating foreground from the bright wall behind it.
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = Vector4.Zero }, out var blackMat), Is.True);
        Assert.That(scene.TryAddInstance(floor with { Material = blackMat, Dynamic = true, AffectsGlobalIllumination = false, Transform = new(new(0.85, 0, 1.2), Quaternion.Identity, new(0.12f, 0.12f, 1.2f)) }, out _), Is.True);

        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        scene.RasterGi.SsrtgiSvgfEnabled = false;
        scene.RasterGi.SsrtgiAtrousIterations = 0;
        byte[] rawPx = Capture(h, output, 4);
        double varRaw = RegionLumaVariance(rawPx, Size, 20, 46, 40, 72);

        scene.InvalidateRasterGi();
        scene.RasterGi.SsrtgiSvgfEnabled = true;
        scene.RasterGi.SsrtgiAtrousIterations = 3;
        byte[] svgfPx = Capture(h, output, 4);
        double varSvgf = RegionLumaVariance(svgfPx, Size, 20, 46, 40, 72);
        (double pillarR, double pillarG, double pillarB) = AverageRegionRgb(svgfPx, Size, 61, 67, 50, 72);

        Assert.That(varRaw, Is.GreaterThan(1.0), "Raw 2-ray SSRTGI on a checkerboard source should show measurable noise.");
        Assert.That(varSvgf, Is.LessThan(varRaw * 0.75), $"SVGF + À-Trous should significantly reduce variance (raw={varRaw:F2}, svgf={varSvgf:F2}).");
        Assert.That(Math.Max(pillarR, Math.Max(pillarG, pillarB)), Is.LessThanOrEqualTo(3.0),
            $"Strict depth/normal/plane gates must block foreground edge bleed (rgb=({pillarR:F2},{pillarG:F2},{pillarB:F2})).");
    }

    /// <summary>Checks P1-3: flat temporally converged cells reduce 4 rays/receiver toward 2 rays/receiver after 12+ static frames.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_AdaptiveRayBudgetReducesMarchedRaysAfterConvergence()
    {
        using Harness h = new();
        using Texture output = h.CreateOutput(Size, Size);
        ConfigureBase(h.Scene, half: false);
        World3DScene scene = h.Scene;
        scene.RasterGi.SsrtgiOnly = true;
        scene.RasterGi.SsrtgiReference = false;
        scene.RasterGi.SsrtgiRaysPerReceiver = 4;
        scene.RasterGi.SsrtgiAdaptiveRayBudget = true;
        scene.RasterGi.SsrtgiSvgfEnabled = true;
        scene.RasterGi.SsrtgiWorkDiagnostics = true;

        World3DInstanceDesc floor = AddFloor(scene, new World3DMaterialDesc());
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Emissive = new(0.8f, 0.8f, 0.8f) }, out var wallMat), Is.True);
        Assert.That(scene.TryAddInstance(floor with { Material = wallMat, Dynamic = true, AffectsGlobalIllumination = true, Transform = new(new(2.125, 0, 2), Quaternion.Identity, new(0.125f, 5, 2.125f)) }, out _), Is.True);

        h.SubmitFrame(output, s_cam);
        Assert.That(scene.TryReadSsrtgiWork(out World3DSsrtgiWork first), Is.True);
        uint raysFirst = first.HemisphereRejected + first.MarchedRays + first.InvalidRays;
        Assert.That(raysFirst, Is.EqualTo(4u * first.ScreenReceivers), "Unconverged frame 1 must trace full 4 rays per receiver.");

        for (int i = 0; i < 16; ++i)
            h.SubmitFrame(output, s_cam);

        Assert.That(scene.TryReadSsrtgiWork(out World3DSsrtgiWork converged), Is.True);
        uint raysConverged = converged.HemisphereRejected + converged.MarchedRays + converged.InvalidRays;
        Assert.That(raysConverged, Is.LessThan(4u * converged.ScreenReceivers), "Converged flat cells must adaptively drop to 2 rays.");
        Assert.That(raysConverged, Is.GreaterThanOrEqualTo(2u * converged.ScreenReceivers));
    }

    /// <summary>Checks P1-4: BounceSource mip chain lowers variance on medium/far continuous bounce without turning ineligible sources valid.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_BounceMipChainPrefiltersFarBounceWithoutThinLeak()
    {
        byte[] checker = new byte[64 * 64 * 4];
        for (int y = 0; y < 64; ++y)
            for (int x = 0; x < 64; ++x)
            {
                int i = (y * 64 + x) * 4;
                bool lit = ((x ^ y) & 1) == 0;
                checker[i] = lit ? (byte)255 : (byte)0;
                checker[i + 1] = lit ? (byte)180 : (byte)0;
                checker[i + 2] = 0;
                checker[i + 3] = 255;
            }

        static double RunCheckerWall(byte[] checkerTex, bool mipEnabled)
        {
            using Harness h = new();
            using Texture output = h.CreateOutput(Size, Size);
            ConfigureBase(h.Scene, half: false);
            World3DScene scene = h.Scene;
            scene.RasterGi.SsrtgiOnly = true;
            scene.RasterGi.SsrtgiReference = false;
            scene.RasterGi.SsrtgiRaysPerReceiver = 4;
            scene.RasterGi.SsrtgiAdaptiveRayBudget = false;
            scene.RasterGi.SsrtgiSvgfEnabled = false;
            scene.RasterGi.SsrtgiAtrousIterations = 0;
            scene.RasterGi.SsrtgiBounceMipEnabled = mipEnabled;

            World3DInstanceDesc floor = AddFloor(scene, new World3DMaterialDesc(), source: false);
            Assert.That(scene.TryCreateTexture(new TextureDesc { Extent = new(64, 64, 1), Format = Format.Rgba8Unorm }, checkerTex, out var emitTex), Is.True);
            Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Emissive = new(4.0f, 3.0f, 0.5f), EmissiveTexture = emitTex, Sampler = World3DMaterialSampler.NearestRepeat }, out var wallMat), Is.True);
            // Facing wall at X = 2.6 has near-zero HiZ depth gradient across 8x8 tiles so BounceSource mips engage cleanly.
            Assert.That(scene.TryAddInstance(floor with { Material = wallMat, Dynamic = true, AffectsGlobalIllumination = true, Transform = new(new(2.7, 0, 1.5), Quaternion.Identity, new(0.1f, 3.0f, 1.5f)) }, out _), Is.True);

            scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
            byte[] px = Capture(h, output, 2);
            return RegionLumaVariance(px, Size, 36, 92, 99, 114);
        }

        double varOff = RunCheckerWall(checker, mipEnabled: false);
        double varOn = RunCheckerWall(checker, mipEnabled: true);
        Assert.That(varOff, Is.GreaterThan(0.25));
        Assert.That(varOn, Is.LessThan(varOff), $"BounceSource mip prefiltering should reduce far high-frequency bounce variance (off={varOff:F2}, on={varOn:F2}).");

        // Ensure an ineligible source stays rejected even when BounceSource mips exist.
        using Harness h2 = new();
        using Texture out2 = h2.CreateOutput(Size, Size);
        ConfigureBase(h2.Scene, half: false);
        h2.Scene.RasterGi.SsrtgiOnly = true;
        h2.Scene.RasterGi.SsrtgiBounceMipEnabled = true;
        World3DInstanceDesc f2 = AddFloor(h2.Scene, new World3DMaterialDesc(), source: false);
        Assert.That(h2.Scene.TryAddInstance(f2 with { Dynamic = true, AffectsGlobalIllumination = false, Transform = new(new(2.125, 0, 2), Quaternion.Identity, new(0.125f, 5, 2.125f)) }, out _), Is.True);
        h2.Scene.LightingDebugView = World3DLightingDebugView.SsrtgiCoverage;
        h2.SubmitFrame(out2, s_cam);
        Assert.That(h2.Scene.TryReadSsrtgiCoverage(out float cov), Is.True);
        Assert.That(cov, Is.Zero, "Opted-out surfaces must remain completely ineligible.");
    }

    /// <summary>Checks P1-5: Bent Cones detect corner crevices and attenuate specular occlusion without touching diffuse GI.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_BentConesAttenuateCreviceSpecularWithoutDarkeningDiffuse()
    {
        static (byte[] DiffBytes, byte[] SpecPixels, double CreviceAo, double OpenAo) RunBentScene(bool bentEnabled, float specOccScale)
        {
            using Harness h = new();
            using Texture output = h.CreateOutput(Size, Size);
            ConfigureBase(h.Scene, half: false);
            World3DScene scene = h.Scene;
            scene.Lighting = scene.Lighting with { SkyExposure = 1f, AmbientFloor = 0.25f, AmbientSaturation = 0f };
            scene.RasterGi.SsrtgiOnly = false;
            scene.RasterGi.IndirectDiffuseIntensity = 1f;
            scene.RasterGi.IndirectSpecularIntensity = 1.5f;
            scene.RasterGi.BentConesEnabled = bentEnabled;
            scene.RasterGi.BentConeRadiusMeters = 1.2f;
            scene.RasterGi.BentConeSpecularOcclusion = specOccScale;

            World3DInstanceDesc floor = AddFloor(scene, new World3DMaterialDesc { BaseColor = Vector4.One, Metallic = 0.85f, Roughness = 0.1f });
            Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = new(0.15f, 0.15f, 0.15f, 1f) }, out var darkWall), Is.True);
            Assert.That(scene.TryAddInstance(floor with { Material = darkWall, Dynamic = false, AffectsGlobalIllumination = true, Transform = new(new(2.125, 0, 2), Quaternion.Identity, new(0.125f, 5, 2.125f)) }, out _), Is.True);

            scene.LightingDebugView = World3DLightingDebugView.BentCones;
            byte[] bcPx = Capture(h, output, 3);
            double cAo = AverageLuma(bcPx, Size, 40, 88, 95, 98);
            double oAo = AverageLuma(bcPx, Size, 40, 88, 114, 124);

            scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
            byte[] diffPx = Capture(h, output, 1);

            scene.LightingDebugView = World3DLightingDebugView.None;
            byte[] specPx = Capture(h, output, 1);
            return (diffPx, specPx, cAo, oAo);
        }

        var withBent = RunBentScene(bentEnabled: true, specOccScale: 1.0f);
        var noBent = RunBentScene(bentEnabled: false, specOccScale: 0.0f);
        var zeroSpecOcc = RunBentScene(bentEnabled: true, specOccScale: 0.0f);

        Assert.That(withBent.CreviceAo, Is.LessThan(withBent.OpenAo), $"Crevice near wall seam must have stronger occlusion than open floor (crevice={withBent.CreviceAo:F2}, open={withBent.OpenAo:F2}).");
        Assert.That(withBent.DiffBytes, Is.EqualTo(noBent.DiffBytes), "SSRTGI diffuse output must never be attenuated by Bent Cones AO.");

        double lumUnoccluded = AverageLuma(zeroSpecOcc.SpecPixels, Size, 40, 88, 95, 98);
        double lumOccluded = AverageLuma(withBent.SpecPixels, Size, 40, 88, 95, 98);
        Assert.That(lumOccluded, Is.LessThan(lumUnoccluded), $"Physical specular occlusion must darken corner reflections (unocc={lumUnoccluded:F2}, occ={lumOccluded:F2}).");
    }

    /// <summary>Checks P1-6: sliced steady-state static voxel lighting preserves energy and rebuilds on lighting or Only->Hybrid change.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_StaticVoxelTimeSlicingPreservesSteadyEnergyAndReactsToChange()
    {
        using Harness h = new();
        using Texture output = h.CreateOutput(Size, Size);
        ConfigureBase(h.Scene, half: false);
        World3DScene scene = h.Scene;
        scene.RasterGi.SsrtgiEnabled = true;
        scene.RasterGi.SsrtgiOnly = false;
        scene.RasterGi.SsrtgiMaxDistanceMeters = 0.05f; // Exercises voxel diffuse volume directly cleanly.
        scene.RasterGi.PropagationDecay = 0.75f;
        scene.RasterGi.StaticVoxelLightingSliceCount = 8;
        scene.RasterGi.SsrtgiSvgfEnabled = false;
        scene.RasterGi.SsrtgiAtrousIterations = 0;

        World3DInstanceDesc floor = AddFloor(scene, new World3DMaterialDesc());
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Emissive = new(2.0f, 0.2f, 0.1f) }, out var wallMat), Is.True);
        Assert.That(scene.TryAddInstance(floor with { Material = wallMat, Dynamic = false, AffectsGlobalIllumination = true, Transform = new(new(2.125, 0, 2), Quaternion.Identity, new(0.125f, 5, 2.125f)) }, out _), Is.True);

        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        byte[] px6 = Capture(h, output, 6);
        (double r6, double g6, double b6) = AverageRegionRgb(px6, Size, 40, 88, 99, 107);
        Assert.That(r6, Is.GreaterThan(15.0));

        // Run 24 steady frames (3 full 8-frame slice cycles without ClearVol).
        byte[] px30 = Capture(h, output, 24);
        (double r30, double g30, double b30) = AverageRegionRgb(px30, Size, 40, 88, 99, 107);
        Assert.That(Math.Abs(r30 - r6), Is.LessThan(2.5), $"Steady static slicing must not drift (r6={r6:F2}, r30={r30:F2}).");
        Assert.That(Math.Abs(g30 - g6), Is.LessThan(2.5));
        Assert.That(Math.Abs(b30 - b6), Is.LessThan(2.5));

        // Enter SsrtgiOnly, update emitter to bright blue while Only skips volume build, then switch back to Hybrid and verify frame 1 updates.
        scene.RasterGi.SsrtgiOnly = true;
        Assert.That(scene.TryUpdateMaterial(wallMat, new World3DMaterialDesc { Emissive = new(0.05f, 0.2f, 4.0f) }), Is.True);
        Capture(h, output, 2);

        scene.RasterGi.SsrtgiOnly = false;
        byte[] pxUpdated = Capture(h, output, 1);
        (double rNew, _, double bNew) = AverageRegionRgb(pxUpdated, Size, 40, 88, 99, 107);
        Assert.That(bNew, Is.GreaterThan(b30 + 15.0), $"Only->Hybrid transition must refresh static voxel lighting on frame 1 (bOld={b30:F2}, bNew={bNew:F2}, rNew={rNew:F2}).");
    }

    /// <summary>Verifies RasterGI retains real voxel cone-traced specular reflections when SSRTGI and SVGF are both enabled.</summary>
    [TestCase(true), TestCase(false)]
    [NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_RasterGiPreservesVoxelSpecularReflectionsWithSvgf(bool halfRes)
    {
        using Harness h = new();
        using Texture output = h.CreateOutput(Size, Size);
        ConfigureBase(h.Scene, half: halfRes);
        World3DScene scene = h.Scene;
        scene.RasterGi.SsrtgiEnabled = true;
        scene.RasterGi.SsrtgiOnly = false;
        scene.RasterGi.SsrtgiSvgfEnabled = true;
        scene.RasterGi.SsrtgiAtrousIterations = 3;
        scene.RasterGi.IndirectDiffuseIntensity = 1.0f;
        scene.RasterGi.IndirectSpecularIntensity = 1.0f;

        World3DInstanceDesc floor = AddFloor(scene, new World3DMaterialDesc { BaseColor = Vector4.One, Metallic = 1.0f, Roughness = 0.06f }, source: false);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = new(0.05f, 0.05f, 0.05f, 1f), Emissive = new(0.0f, 0.05f, 0.9f) }, out var blueWallMat), Is.True);
        Assert.That(scene.TryAddInstance(floor with { Material = blueWallMat, Dynamic = false, AffectsGlobalIllumination = true, Transform = new(new(2.525, 0, 0.65), Quaternion.Identity, new(0.125f, 2.0f, 0.65f)) }, out _), Is.True);

        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = new(0.05f, 0.05f, 0.05f, 1f), Emissive = new(1.6f, 0.02f, 0.0f) }, out var redCeilingMat), Is.True);
        Assert.That(scene.TryAddInstance(floor with { Material = redCeilingMat, Dynamic = false, AffectsGlobalIllumination = true, Transform = new(new(1.35, 0, 1.65), Quaternion.Identity, new(1.0f, 3.5f, 0.1f)) }, out _), Is.True);

        scene.LightingDebugView = World3DLightingDebugView.GiSpecular;
        byte[] specPx = Capture(h, output, 8);
        (double specR, _, double specB) = AverageRegionRgb(specPx, Size, 40, 88, 99, 107);

        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        byte[] diffPx = Capture(h, output, 1);
        (double diffR, _, double diffB) = AverageRegionRgb(diffPx, Size, 40, 88, 99, 107);

        scene.LightingDebugView = World3DLightingDebugView.None;
        byte[] litPx = Capture(h, output, 1);
        (double litR, _, double litB) = AverageRegionRgb(litPx, Size, 40, 88, 99, 107);

        Assert.That(specB, Is.GreaterThan(25.0), $"RasterGI GiSpecular should reflect the bright blue wall (halfRes={halfRes}, specR={specR:F2}, specB={specB:F2}).");
        Assert.That(specB, Is.GreaterThan(specR * 1.5), $"GiSpecular must reflect blue wall rather than red diffuse ceiling (halfRes={halfRes}, specR={specR:F2}, specB={specB:F2}).");
        Assert.That(diffR, Is.GreaterThan(diffB), $"GiDiffuse on the same floor should be red-dominant from the ceiling (halfRes={halfRes}, diffR={diffR:F2}, diffB={diffB:F2}).");
        Assert.That(litB, Is.GreaterThan(litR), $"Final lit metallic floor must show the blue voxel reflection (halfRes={halfRes}, litR={litR:F2}, litB={litB:F2}).");
    }

    private static void ConfigureBase(World3DScene scene, bool half)
    {
        scene.Occlusion.Enabled = scene.Shadows.Enabled = scene.Shadows.Rsm.Enabled = false;
        scene.Lighting = new World3DLighting
        {
            SunIntensity = 0, SkyExposure = 0, AmbientFloor = 0, NightFloor = 0, StarIntensity = 0, SunDiscBrightness = 0,
        };
        var gi = scene.RasterGi;
        gi.Enabled = gi.SsrtgiEnabled = true;
        gi.HalfResolutionTrace = half;
        gi.Resolution = 32;
        gi.StaticBrickPoolCapacity = 256;
        gi.DynamicLevelCount = 0;
        gi.BootstrapFullVolumeOnReset = true;
        gi.PropagationDecay = 0f;
        gi.IndirectSpecularIntensity = 0f;
    }

    private static World3DInstanceDesc AddFloor(World3DScene scene, World3DMaterialDesc mat, bool source = false)
    {
        Assert.That(scene.TryAttachSector(out var sector), Is.True);
        Assert.That(scene.TryRegisterGeometry(s_boxMin, s_boxMax, out var geo), Is.True);
        Assert.That(scene.TryQueueGeometryLod(geo, 0, s_boxVertices, s_boxIndices), Is.True);
        Assert.That(scene.TryRegisterMaterial(mat, out var matHandle), Is.True);
        World3DInstanceDesc desc = new(sector, geo, matHandle,
            new World3DTransform(new(0, 0, -0.125), Quaternion.Identity, new(8, 8, 0.125f)), Dynamic: source, AffectsGlobalIllumination: source);
        Assert.That(scene.TryAddInstance(desc, out _), Is.True);
        return desc;
    }

    private static byte[] Capture(Harness h, Texture output, int frames)
    {
        for (int i = 0; i < frames; ++i)
            h.SubmitFrame(output, s_cam);
        return ReadPixels(h.System, output, Size);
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
            for (int x = x0; x < x1; ++x)
            {
                int idx = (y * size + x) * 4;
                r += px[idx]; g += px[idx + 1]; b += px[idx + 2];
                ++n;
            }
        double inv = n > 0 ? 1.0 / n : 0.0;
        return (r * inv, g * inv, b * inv);
    }

    private static double AverageLuma(byte[] px, int size, int x0, int x1, int y0, int y1)
    {
        (double r, double g, double b) = AverageRegionRgb(px, size, x0, x1, y0, y1);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static double RegionLumaVariance(byte[] px, int size, int x0, int x1, int y0, int y1)
    {
        double mean = 0, sq = 0;
        int n = 0;
        for (int y = y0; y < y1; ++y)
            for (int x = x0; x < x1; ++x)
            {
                int idx = (y * size + x) * 4;
                double lum = 0.2126 * px[idx] + 0.7152 * px[idx + 1] + 0.0722 * px[idx + 2];
                mean += lum;
                sq += lum * lum;
                ++n;
            }
        if (n == 0) return 0;
        mean /= n;
        return Math.Max(0.0, sq / n - mean * mean);
    }

    private static VertexPBR[] CreateBoxVertices() =>
    [
        new(new(-1, -1, -1), -Vector3.UnitZ, Vector2.Zero), new(new(-1, 1, -1), -Vector3.UnitZ, Vector2.UnitY), new(new(1, 1, -1), -Vector3.UnitZ, Vector2.One), new(new(1, -1, -1), -Vector3.UnitZ, Vector2.UnitX),
        new(new(-1, -1, 1), Vector3.UnitZ, Vector2.Zero), new(new(1, -1, 1), Vector3.UnitZ, Vector2.UnitX), new(new(1, 1, 1), Vector3.UnitZ, Vector2.One), new(new(-1, 1, 1), Vector3.UnitZ, Vector2.UnitY),
        new(new(1, -1, -1), Vector3.UnitX, Vector2.Zero), new(new(1, 1, -1), Vector3.UnitX, Vector2.UnitX), new(new(1, 1, 1), Vector3.UnitX, Vector2.One), new(new(1, -1, 1), Vector3.UnitX, Vector2.UnitY),
        new(new(-1, -1, -1), -Vector3.UnitX, Vector2.Zero), new(new(-1, -1, 1), -Vector3.UnitX, Vector2.UnitY), new(new(-1, 1, 1), -Vector3.UnitX, Vector2.One), new(new(-1, 1, -1), -Vector3.UnitX, Vector2.UnitX),
        new(new(1, 1, -1), Vector3.UnitY, Vector2.Zero), new(new(-1, 1, -1), Vector3.UnitY, Vector2.UnitX), new(new(-1, 1, 1), Vector3.UnitY, Vector2.One), new(new(1, 1, 1), Vector3.UnitY, Vector2.UnitY),
        new(new(-1, -1, -1), -Vector3.UnitY, Vector2.Zero), new(new(1, -1, -1), -Vector3.UnitY, Vector2.UnitX), new(new(1, -1, 1), -Vector3.UnitY, Vector2.One), new(new(-1, -1, 1), -Vector3.UnitY, Vector2.UnitY),
    ];

    private static uint[] CreateBoxIndices() =>
    [
        0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7, 8, 9, 10, 8, 10, 11,
        12, 13, 14, 12, 14, 15, 16, 17, 18, 16, 18, 19, 20, 21, 22, 20, 22, 23,
    ];

    private sealed class Harness : IDisposable
    {
        private readonly GPUDevice _device;

        public Harness()
        {
            _device = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.VulkanCompact, Headless = true });
            System = new RenderingSystem(_device, textureHeapByteCount: 128ul * 1024 * 1024,
                bufferHeapByteCount: 64ul * 1024 * 1024, uploadStagingByteCount: 512 * 1024);
            Context = new RenderContext(System, frameDataByteCount: 2 * 1024 * 1024);
            Scene = new World3DScene(System);
            Scene.Forward.Enabled = false;
            Scene.VolumetricClouds.Enabled = false;
            Scene.VolumetricLight.Enabled = false;
            Scene.Ssr.Enabled = false;
            Scene.AutoExposure.Enabled = false;
            Assert.That(System.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        }

        public RenderingSystem System { get; }
        public RenderContext Context { get; }
        public World3DScene Scene { get; }

        public Texture CreateOutput(int w, int h) => System.CreateTexture(new TextureDesc
        {
            Extent = new Extent3D((uint)w, (uint)h, 1), Format = Format.Rgba8Srgb,
            Usage = TextureUsage.ColorAttachment | TextureUsage.TransferSource,
        });

        public void SubmitFrame(Texture output, World3DCamera camera)
        {
            Context.BeginFrame();
            Assert.That(Scene.TryRecordFrame(Context, camera, new Extent2D(output.Extent.X, output.Extent.Y),
                out _, RenderGraphTarget.FromTexture(output), RGUsage.TransferRead, renderWorld: true, deltaTime: 1f / 30f), Is.True);
            Context.SubmitWithCompletion().Wait();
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
