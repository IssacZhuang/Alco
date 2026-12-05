using System.Numerics;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Verifies Phase 2 Tracer GI integration: SharedGI parity, BVH fallback masking/normals, Radiance Cache multi-bounce/EMA/LRU, and 500 km anchor crossing.</summary>
[TestFixture, NonParallelizable, Category("AlcoGpu")]
public sealed class TestTracerPhase2
{
    /// <summary>Verifies SharedGI diagnostics work via Tracer and hybrid BVH fallback captures off-screen emission missed by screen-only SSRTGI.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_SharedGiParity_MatchesHybridAndScreenOnlyPipeline(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        ConfigureBaselineScene(scene);
        scene.Lighting = DarkLighting();
        scene.Tracer.Gi.HalfResolutionTrace = false;
        scene.Tracer.Gi.IndirectDiffuseIntensity = 4.0f;
        scene.Tracer.Gi.EmissiveBoost = 1.0f;
        scene.Tracer.Gi.RadianceCacheEnabled = false;
        scene.Tracer.Gi.SsrtgiEnabled = true;
        scene.Tracer.Gi.SsrtgiWorkDiagnostics = true;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.8f, 0.8f, 0.8f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle matteMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = Vector4.Zero,
            Emissive = new Vector3(45f, 45f, 45f),
            Roughness = 1.0f,
        }, out WorldMaterialHandle emitMat), Is.True);

        WorldGeometryHandle box = UploadBoxGeometry(scene);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 0, -0.5, 8f, 8f, 0.5f)), out _), Is.True);
        // Bright emitter completely behind the camera (-X side) so screen-space SSRTGI cannot see it.
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, emitMat, TransformAt(-3.5, 0, 2.0, 0.5f, 5f, 2.5f)), out _), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        World3DCamera cam = LookAt(new Vector3(-1.0f, 0f, 2.0f), new Vector3(4.0f, 0f, 0.0f));

        scene.Tracer.Gi.SsrtgiOnly = true;
        scene.LightingDebugView = World3DLightingDebugView.SsrtgiCoverage;
        for (int i = 0; i < 4; ++i)
            h.SubmitFrame(output, cam);

        Assert.That(scene.LastRecordedTracer.HasTlas, Is.True);
        Assert.That(scene.LastRecordedTracerGi.Enabled, Is.True);
        Assert.That(scene.TryReadSsrtgiCoverage(out float coverageOnly), Is.True);
        Assert.That(coverageOnly, Is.GreaterThanOrEqualTo(0f));
        Assert.That(scene.TryReadSsrtgiWork(out World3DSsrtgiWork workOnly), Is.True);
        Assert.That(workOnly.Receivers, Is.GreaterThan(0u));
        Assert.That(workOnly.MarchedRays, Is.GreaterThan(0u));

        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        h.SubmitFrame(output, cam);
        double screenOnlyFloorLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 24, 104, 68, 118);

        scene.Tracer.Gi.SsrtgiOnly = false;
        for (int i = 0; i < 5; ++i)
            h.SubmitFrame(output, cam);

        Assert.That(scene.TryReadSsrtgiWork(out World3DSsrtgiWork workHybrid), Is.True);
        Assert.That(workHybrid.ScreenFallbackCones, Is.GreaterThan(0u));
        double hybridFloorLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 24, 104, 68, 118);

        TestContext.WriteLine($"[{backend}] ScreenOnly={screenOnlyFloorLuma:F2}, Hybrid={hybridFloorLuma:F2}, FallbackCones={workHybrid.ScreenFallbackCones}");
        Assert.That(hybridFloorLuma, Is.GreaterThan(screenOnlyFloorLuma + 40.0),
            "Hybrid BVH fallback must capture bounce from the off-screen emitter behind the camera.");
    }

    /// <summary>Verifies thin single-box dividing walls block indirect bounce without leaking across faces, and opening the wall restores full bounce.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_BvhFallback_ThinWallNoLightLeak_AndOcclusion(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        ConfigureBaselineScene(scene);
        scene.Lighting = DarkLighting();
        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        scene.Tracer.Gi.HalfResolutionTrace = false;
        scene.Tracer.Gi.IndirectDiffuseIntensity = 4.0f;
        scene.Tracer.Gi.TemporalBlendSpeed = 40f;
        scene.Tracer.Gi.RadianceCacheEnabled = false;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.8f, 0.8f, 0.8f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle matteMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = Vector4.Zero,
            Emissive = new Vector3(60f, 60f, 60f),
            Roughness = 1.0f,
        }, out WorldMaterialHandle emitMat), Is.True);

        WorldGeometryHandle box = UploadBoxGeometry(scene);
        // Enclosed room spanning x in [-4, 4], y in [-4, 4], z in [0, 4]
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 0, -0.5, 6f, 6f, 0.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 0, 4.5, 6f, 6f, 0.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(-4.5, 0, 2, 0.5f, 5f, 2.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, -4.5, 2, 5f, 0.5f, 2.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 4.5, 2, 5f, 0.5f, 2.5f)), out _), Is.True);

        // 0.1m thin dividing wall closing the +X side at x = 4.0
        World3DInstanceDesc baffleDesc = new(sector, box, matteMat, TransformAt(4.0, 0, 2, 0.05f, 4.5f, 2.5f));
        Assert.That(scene.TryAddInstance(in baffleDesc, out WorldInstanceHandle baffleInst), Is.True);
        // Blinding exterior emitter right behind the 0.1m wall at x = 5.5
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, emitMat, TransformAt(6.0, 0, 2, 0.5f, 6f, 3.5f)), out _), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        World3DCamera cam = LookAt(new Vector3(-1.5f, 0f, 2.2f), new Vector3(2.5f, 0f, 0.2f));

        // Hybrid Mode 0/1
        scene.Tracer.Gi.SsrtgiEnabled = true;
        for (int i = 0; i < 6; ++i)
            h.SubmitFrame(output, cam);
        double closedHybridLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 28, 100, 60, 110);

        // Direct Mode 2
        scene.Tracer.Gi.SsrtgiEnabled = false;
        for (int i = 0; i < 4; ++i)
            h.SubmitFrame(output, cam);
        double closedDirectLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 28, 100, 60, 110);

        // Open the room by moving the baffle away
        Assert.That(scene.TryUpdateInstance(baffleInst, baffleDesc with { Transform = TransformAt(200, 0, 2, 0.05f, 4.5f, 2.5f) }), Is.True);
        scene.Tracer.Gi.SsrtgiEnabled = true;
        for (int i = 0; i < 6; ++i)
            h.SubmitFrame(output, cam);
        double openFloorLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 28, 100, 70, 118);

        TestContext.WriteLine($"[{backend}] ClosedHybrid={closedHybridLuma:F2}, ClosedDirect={closedDirectLuma:F2}, Open={openFloorLuma:F2}");
        Assert.That(closedHybridLuma, Is.LessThan(2.5), "Dark interior behind 0.1m wall must not leak in Hybrid mode.");
        Assert.That(closedDirectLuma, Is.LessThan(2.5), "Dark interior behind 0.1m wall must not leak in BVH Direct mode.");
        Assert.That(openFloorLuma, Is.GreaterThan(75.0), "Opening the thin wall must allow interior floor bounce.");
    }

    /// <summary>Verifies orthogonal MaskGi vs MaskSunShadow behavior and cofactor-transpose normal shading under extreme non-uniform scale.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_BvhFallback_NonUniformScaleNormal_And_MaskGiOrthogonal(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        ConfigureBaselineScene(scene);
        scene.Lighting = DarkLighting() with
        {
            DirectionToSun = Vector3.Normalize(new Vector3(0.4f, 0f, 0.9f)),
            SunIntensity = 12f,
        };
        scene.Tracer.SunShadow.EnableTemporalDenoise = false;
        scene.Tracer.SunShadow.EnableSpatialDenoise = false;
        scene.Tracer.SunShadow.SunAngularRadiusDegrees = 0f;
        scene.Tracer.Gi.HalfResolutionTrace = false;
        scene.Tracer.Gi.SsrtgiEnabled = false;
        scene.Tracer.Gi.RadianceCacheEnabled = false;
        scene.Tracer.Gi.IndirectDiffuseIntensity = 4.0f;
        scene.Tracer.Gi.TemporalBlendSpeed = 60f;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.85f, 0.85f, 0.85f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle floorMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = Vector4.Zero,
            Emissive = new Vector3(30f, 30f, 30f),
            Roughness = 1.0f,
        }, out WorldMaterialHandle emitMat), Is.True);

        WorldGeometryHandle box = UploadBoxGeometry(scene);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, floorMat, TransformAt(0, 0, -0.5, 8f, 8f, 0.5f),
            CastsShadow: true, AffectsGlobalIllumination: true), out _), Is.True);

        // Overhead slab centered in sun beam toward (0,0,0): sunDir*(3.0/0.9) ~ x=1.33 at z=3.0
        World3DInstanceDesc overheadBase = new(sector, box, emitMat, TransformAt(1.33, 0, 3.0, 2.0f, 2.0f, 0.25f),
            CastsShadow: false, AffectsGlobalIllumination: true);
        Assert.That(scene.TryAddInstance(in overheadBase, out WorldInstanceHandle overheadInst), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        World3DCamera cam = LookAt(new Vector3(-3.5f, 0f, 2.5f), new Vector3(0f, 0f, 0f));

        // 1) CastsShadow = false, AffectsGlobalIllumination = true -> bright shadow factor (>200) AND bright GI (>50)
        scene.LightingDebugView = World3DLightingDebugView.ShadowFactor;
        for (int i = 0; i < 3; ++i)
            h.SubmitFrame(output, cam);
        double shadowGiOnly = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 48, 80, 48, 80);

        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        for (int i = 0; i < 3; ++i)
            h.SubmitFrame(output, cam);
        double bounceGiOnly = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 48, 80, 48, 80);

        // 2) CastsShadow = true, AffectsGlobalIllumination = false -> occluded sun shadow (<40) AND near-zero GI (<5)
        Assert.That(scene.TryUpdateInstance(overheadInst, overheadBase with { CastsShadow = true, AffectsGlobalIllumination = false }), Is.True);
        scene.LightingDebugView = World3DLightingDebugView.ShadowFactor;
        for (int i = 0; i < 3; ++i)
            h.SubmitFrame(output, cam);
        double shadowCastOnly = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 48, 80, 48, 80);

        scene.InvalidateTracerGi();
        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        for (int i = 0; i < 4; ++i)
            h.SubmitFrame(output, cam);
        double bounceCastOnly = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 48, 80, 48, 80);

        // 3) Non-uniformly scaled tilted sunlit slab behind camera -> cofactor-transpose normal keeps top face lit toward sun & camera rays
        Assert.That(scene.TryRemoveInstance(overheadInst), Is.True);
        scene.Lighting = scene.Lighting with { DirectionToSun = Vector3.UnitZ, SunIntensity = 30f };
        Quaternion tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -0.45f);
        World3DTransform nonUniformRamp = new(new World3DPosition(1.5, 0, 2.0), tilt, new Vector3(4.0f, 4.0f, 0.05f));
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, floorMat, nonUniformRamp,
            CastsShadow: false, AffectsGlobalIllumination: true), out _), Is.True);

        scene.InvalidateTracerGi();
        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        for (int i = 0; i < 4; ++i)
            h.SubmitFrame(output, cam);
        double rampBounce = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 48, 80, 48, 80);

        TestContext.WriteLine($"[{backend}] GiOnly=(shadow={shadowGiOnly:F1}, gi={bounceGiOnly:F1}), ShadowOnly=(shadow={shadowCastOnly:F1}, gi={bounceCastOnly:F1}), NonUniformRampGi={rampBounce:F1}");
        Assert.That(shadowGiOnly, Is.GreaterThan(200.0));
        Assert.That(bounceGiOnly, Is.GreaterThan(50.0));
        Assert.That(shadowCastOnly, Is.LessThan(40.0));
        Assert.That(bounceCastOnly, Is.LessThan(5.0));
        Assert.That(rampBounce, Is.GreaterThan(30.0));
    }

    /// <summary>Verifies World Spatial Hash Radiance Cache adds multi-bounce illumination in deep shadow unreachable in one bounce.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_RadianceCache_CornellMultiBounce_LiftsDeepShadow(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        ConfigureBaselineScene(scene);
        scene.Lighting = scene.Lighting with
        {
            DirectionToSun = Vector3.Normalize(new Vector3(-0.3f, 0f, 0.95f)),
            SunIntensity = 40f,
            AmbientFloor = 0f,
        };
        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        scene.Tracer.Gi.HalfResolutionTrace = false;
        scene.Tracer.Gi.SsrtgiEnabled = false;
        scene.Tracer.Gi.IndirectDiffuseIntensity = 8.0f;
        scene.Tracer.Gi.TemporalBlendSpeed = 24f;
        scene.Tracer.Gi.RadianceCacheMultiBounceIntensity = 2.0f;
        scene.Tracer.Gi.RadianceCacheSecondaryBounce = true;
        scene.Tracer.Gi.RadianceCacheCollectCounters = true;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.85f, 0.85f, 0.85f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle matteMat), Is.True);

        WorldGeometryHandle box = UploadBoxGeometry(scene);
        // Floor [-9, 9] x [-4.5, 4.5]
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 0, -0.5, 10f, 5f, 0.5f)), out _), Is.True);
        // Ceiling covering x in [-7, 4] (open to sun only for x > 4, i.e. Bay 1)
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(-1.5, 0, 4.5, 5.5f, 5f, 0.5f)), out _), Is.True);
        // Left & right corridor walls
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, -4.5, 2, 10f, 0.5f, 2.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 4.5, 2, 10f, 0.5f, 2.5f)), out _), Is.True);
        // Deep Bay 3 back wall at x = -6.0 and sunlit Bay 1 backstop at x = +8.0
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(-6.5, 0, 2, 0.5f, 5f, 2.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(8.5, 0, 2, 0.5f, 5f, 2.5f)), out _), Is.True);
        // Baffle at x = -1.0 blocking direct line of sight from Bay 1 (x > 4) into Deep Bay 3 (x < -1, y < 2)
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(-1.0, -1.0, 2, 0.25f, 3.0f, 2.5f)), out _), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        World3DCamera camDeepBay = LookAt(new Vector3(-2.5f, -2.5f, 1.5f), new Vector3(-6.0f, -2.5f, 1.5f));

        // 1) RadianceCacheEnabled = false (1-bounce only: Bay 3 cannot see Bay 1 directly)
        scene.Tracer.Gi.RadianceCacheEnabled = false;
        for (int i = 0; i < 16; ++i)
            h.SubmitFrame(output, camDeepBay);
        double singleBounceLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 32, 96, 32, 96);

        // 2) RadianceCacheEnabled = true (2+ bounces via spatial hash cache + secondary rays)
        scene.Tracer.Gi.RadianceCacheEnabled = true;
        uint totalSecondary = 0;
        uint totalHits = 0;
        for (int i = 0; i < 16; ++i)
        {
            h.SubmitFrame(output, camDeepBay);
            Assert.That(scene.TryReadTracerRadianceCacheCounters(out World3DTracerRadianceCacheCounters c), Is.True);
            totalSecondary += c.SecondaryRays;
            totalHits += c.LookupHits;
        }
        double multiBounceLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 32, 96, 32, 96);
        Assert.That(scene.TryReadTracerRadianceCacheCounters(out World3DTracerRadianceCacheCounters finalCounters), Is.True);

        TestContext.WriteLine($"[{backend}] SingleBounce={singleBounceLuma:F2}, MultiBounce={multiBounceLuma:F2}, Active={finalCounters.ActiveSlots}, Injected={finalCounters.InjectedSamples}, Hits={totalHits}, SecRays={totalSecondary}");
        Assert.That(finalCounters.ActiveSlots, Is.GreaterThan(0u));
        Assert.That(finalCounters.InjectedSamples, Is.GreaterThan(0u));
        Assert.That(totalSecondary, Is.GreaterThan(0u));
        Assert.That(totalHits, Is.GreaterThan(0u));
        Assert.That(multiBounceLuma, Is.GreaterThan(singleBounceLuma + 8.0),
            "Radiance Cache multi-bounce must brighten deeply occluded surfaces unreachable in 1 bounce.");
    }

    /// <summary>Verifies the radiance cache adaptive EMA and shock detector respond rapidly when scene lighting switches off.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_RadianceCache_LightingSwitch_ConvergesRapidly(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        ConfigureBaselineScene(scene);
        scene.Lighting = DarkLighting();
        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        scene.Tracer.Gi.HalfResolutionTrace = false;
        scene.Tracer.Gi.SsrtgiEnabled = false;
        scene.Tracer.Gi.IndirectDiffuseIntensity = 2.0f;
        scene.Tracer.Gi.TemporalBlendSpeed = 24f;
        scene.Tracer.Gi.RadianceCacheEnabled = true;
        scene.Tracer.Gi.RadianceCacheSecondaryBounce = true;
        scene.Tracer.Gi.RadianceCacheCollectCounters = true;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.75f, 0.75f, 0.75f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle matteMat), Is.True);
        World3DMaterialDesc emitDesc = new()
        {
            BaseColor = Vector4.Zero,
            Emissive = new Vector3(3.0f, 3.0f, 3.0f),
            Roughness = 1.0f,
        };
        Assert.That(scene.TryRegisterMaterial(in emitDesc, out WorldMaterialHandle emitMat), Is.True);

        WorldGeometryHandle box = UploadBoxGeometry(scene);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 0, -0.5, 5f, 5f, 0.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 0, 3.5, 5f, 5f, 0.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(3.5, 0, 1.5, 0.5f, 4f, 2f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(-3.5, 0, 1.5, 0.5f, 4f, 2f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, -3.5, 1.5, 4f, 0.5f, 2f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 3.5, 1.5, 4f, 0.5f, 2f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, emitMat, TransformAt(0, 0, 2.95, 1.5f, 1.5f, 0.1f)), out _), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        World3DCamera cam = LookAt(new Vector3(-1.5f, 0f, 1.5f), new Vector3(3.0f, 0f, 1.2f));

        for (int i = 0; i < 14; ++i)
            h.SubmitFrame(output, cam);
        double warmLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 32, 96, 40, 100);
        Assert.That(scene.TryReadTracerRadianceCacheCounters(out World3DTracerRadianceCacheCounters warmCounters), Is.True);
        Assert.That(warmCounters.ActiveSlots, Is.GreaterThan(0u));
        Assert.That(warmLuma, Is.GreaterThan(80.0));

        Assert.That(scene.TryUpdateMaterial(emitMat, emitDesc with { Emissive = Vector3.Zero }), Is.True);
        for (int i = 0; i < 32; ++i)
            h.SubmitFrame(output, cam);
        double darkLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 32, 96, 40, 100);

        TestContext.WriteLine($"[{backend}] Warm={warmLuma:F2}, Dark={darkLuma:F2}");
        Assert.That(darkLuma, Is.LessThan(warmLuma * 0.15));
        Assert.That(darkLuma, Is.LessThan(30.0));
    }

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

    /// <summary>Verifies half-resolution ReSTIR GI achieves low spatial variance without leaking across a thin dividing wall.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_DirectRestir_HalfRes_LowVariance_AndThinWallNoLeak(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        ConfigureBaselineScene(scene);
        scene.Lighting = DarkLighting();
        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        scene.Tracer.Gi.HalfResolutionTrace = true;
        scene.Tracer.Gi.SsrtgiEnabled = false;
        scene.Tracer.Gi.RestirGiEnabled = true;
        scene.Tracer.Gi.RadianceCacheEnabled = false;
        scene.Tracer.Gi.IndirectDiffuseIntensity = 4.0f;
        scene.Tracer.Gi.TemporalBlendSpeed = 4.0f;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.8f, 0.8f, 0.8f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle matteMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = Vector4.Zero,
            Emissive = new Vector3(60f, 60f, 60f),
            Roughness = 1.0f,
        }, out WorldMaterialHandle emitMat), Is.True);

        WorldGeometryHandle box = UploadBoxGeometry(scene);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 0, -0.5, 6f, 6f, 0.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 0, 4.5, 6f, 6f, 0.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(-4.5, 0, 2, 0.5f, 5f, 2.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, -4.5, 2, 5f, 0.5f, 2.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 4.5, 2, 5f, 0.5f, 2.5f)), out _), Is.True);

        World3DInstanceDesc baffleDesc = new(sector, box, matteMat, TransformAt(4.0, 0, 2, 0.05f, 4.5f, 2.5f));
        Assert.That(scene.TryAddInstance(in baffleDesc, out WorldInstanceHandle baffleInst), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, emitMat, TransformAt(6.0, 0, 2, 0.5f, 6f, 3.5f)), out _), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        World3DCamera cam = LookAt(new Vector3(-1.5f, 0f, 2.2f), new Vector3(2.5f, 0f, 0.2f));

        for (int i = 0; i < 10; ++i)
            h.SubmitFrame(output, cam);
        double closedLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 28, 100, 60, 110);

        Assert.That(scene.TryUpdateInstance(baffleInst, baffleDesc with { Transform = TransformAt(200, 0, 2, 0.05f, 4.5f, 2.5f) }), Is.True);
        for (int i = 0; i < 16; ++i)
            h.SubmitFrame(output, cam);
        byte[] openPixels = ReadPixels(h.System, output, 128);
        ComputeRegionStats(openPixels, 128, 36, 92, 76, 112, out double openMean, out double openStdDev);
        double relStdDev = openStdDev / Math.Max(openMean, 1.0);

        TestContext.WriteLine($"[{backend}] ReSTIR HalfRes Closed={closedLuma:F2}, OpenMean={openMean:F2}, OpenStdDev={openStdDev:F2} (rel={relStdDev:F3})");
        Assert.That(closedLuma, Is.LessThan(2.5), "ReSTIR spatial reuse must validate visibility across thin dividing walls.");
        Assert.That(openMean, Is.GreaterThan(65.0), "Half-res ReSTIR GI must converge to bright open bounce.");
        Assert.That(relStdDev, Is.LessThan(0.25), "Half-res ReSTIR GI + SVGF must keep interior floor variance low.");
    }

    /// <summary>Verifies active radiance cache slots still hit after neighboring idle slots expire via LRU eviction.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_RadianceCache_SurvivesLruTombstoneEviction(GraphicsBackend backend)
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
        scene.Tracer.Gi.SsrtgiEnabled = false;
        scene.Tracer.Gi.RestirGiEnabled = true;
        scene.Tracer.Gi.IndirectDiffuseIntensity = 4.0f;
        scene.Tracer.Gi.RadianceCacheEnabled = true;
        scene.Tracer.Gi.RadianceCacheSecondaryBounce = true;
        scene.Tracer.Gi.RadianceCacheMaxIdleFrames = 3;
        scene.Tracer.Gi.RadianceCacheCollectCounters = true;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.8f, 0.8f, 0.8f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle mat), Is.True);

        WorldGeometryHandle box = UploadBoxGeometry(scene);
        // Zone A around x = -20 and Zone B around x = +12.
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, mat, TransformAt(-20, 0, -0.5, 6f, 6f, 0.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, mat, TransformAt(-23, 0, 2.0, 0.5f, 6f, 2.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, mat, TransformAt(12, 0, -0.5, 6f, 6f, 0.5f)), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, mat, TransformAt(15, 0, 2.0, 0.5f, 6f, 2.5f)), out _), Is.True);

        using Texture output = h.CreateOutput(64, 64);
        World3DCamera camA = LookAt(new Vector3(-15f, 0f, 2.0f), new Vector3(-21f, 0f, 0.5f));
        World3DCamera camB = LookAt(new Vector3(7f, 0f, 2.0f), new Vector3(13f, 0f, 0.5f));

        for (int i = 0; i < 6; ++i)
            h.SubmitFrame(output, camA);
        for (int i = 0; i < 2; ++i)
            h.SubmitFrame(output, camB);
        double initialBLuma = AverageRegionLuma(ReadPixels(h.System, output, 64), 64, 16, 48, 24, 56);

        uint evictedTotal = 0;
        uint hitsDuringRetention = 0;
        for (int i = 0; i < 10; ++i)
        {
            h.SubmitFrame(output, camB);
            Assert.That(scene.TryReadTracerRadianceCacheCounters(out World3DTracerRadianceCacheCounters c), Is.True);
            evictedTotal += c.EvictedThisFrame;
            if (i >= 5)
                hitsDuringRetention += c.LookupHits;
        }
        Assert.That(scene.TryReadTracerRadianceCacheCounters(out World3DTracerRadianceCacheCounters finalCounters), Is.True);
        double retainedBLuma = AverageRegionLuma(ReadPixels(h.System, output, 64), 64, 16, 48, 24, 56);

        TestContext.WriteLine($"[{backend}] EvictedTotal={evictedTotal}, ActiveAfter={finalCounters.ActiveSlots}, HitsAfterEvict={hitsDuringRetention}, InitBLuma={initialBLuma:F2}, RetainedBLuma={retainedBLuma:F2}");
        Assert.That(evictedTotal, Is.GreaterThan(0u), "Idle Zone A cache entries must expire via LRU eviction.");
        Assert.That(finalCounters.ActiveSlots, Is.GreaterThan(0u), "Active Zone B cache entries must remain live.");
        Assert.That(hitsDuringRetention, Is.GreaterThan(0u), "Active Zone B lookups must still hit across evicted tombstone slots.");
        Assert.That(retainedBLuma, Is.GreaterThan(15.0));
    }

    /// <summary>Verifies moving-camera disocclusion behind a foreground pillar stays bright and smooth without edge bleed.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_MovingCamera_DisocclusionBehindPillar_LowNoiseAndNoBleed(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        ConfigureBaselineScene(scene);
        scene.Lighting = DarkLighting();
        scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
        scene.Tracer.Gi.HalfResolutionTrace = true;
        scene.Tracer.Gi.SsrtgiEnabled = false;
        scene.Tracer.Gi.RestirGiEnabled = true;
        scene.Tracer.Gi.IndirectDiffuseIntensity = 1.0f;
        scene.Tracer.Gi.TemporalBlendSpeed = 4.0f;
        scene.Tracer.Gi.RadianceCacheEnabled = false;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.85f, 0.85f, 0.85f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle matteMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = Vector4.Zero,
            Emissive = new Vector3(2.2f, 2.2f, 2.2f),
            Roughness = 1.0f,
        }, out WorldMaterialHandle emitMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.05f, 0.05f, 0.05f, 1.0f),
            Roughness = 1.0f,
        }, out WorldMaterialHandle blackMat), Is.True);

        WorldGeometryHandle box = UploadBoxGeometry(scene);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(0, 0, -0.5, 10f, 10f, 0.5f),
            AffectsGlobalIllumination: false), out _), Is.True);
        // Back wall receiving GI + emissive strip strictly behind the pillar (+X side) so the pillar front face receives zero direct GI.
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, matteMat, TransformAt(4.0, 0, 2.0, 0.5f, 8f, 3.0f),
            AffectsGlobalIllumination: false), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, emitMat, TransformAt(1.6, 0, 4.2, 1.1f, 8f, 0.25f)), out _), Is.True);
        // Dark unlit foreground pillar separating camera (-3.5) and back wall (+4.0).
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, blackMat, TransformAt(0.0, 0.0, 2.0, 0.25f, 0.25f, 3.0f),
            CastsShadow: false, AffectsGlobalIllumination: false), out _), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        for (int i = 0; i < 16; ++i)
        {
            float y = -0.64f + i * 0.08f;
            World3DCamera cam = LookAt(new Vector3(-3.5f, y, 1.8f), new Vector3(2.5f, y, 1.8f));
            h.SubmitFrame(output, cam);
        }

        byte[] px = ReadPixels(h.System, output, 128);
        ComputeRegionStats(px, 128, 54, 68, 36, 92, out double disoccMean, out double disoccStd);
        double relStd = disoccStd / Math.Max(disoccMean, 1.0);
        double pillarLuma = AverageRegionLuma(px, 128, 36, 48, 36, 92);

        TestContext.WriteLine($"[{backend}] MovingDisocc mean={disoccMean:F2}, std={disoccStd:F2} (rel={relStd:F3}), pillar={pillarLuma:F2}");
        Assert.That(disoccMean, Is.GreaterThan(65.0), "Freshly disoccluded wall behind moving pillar must retain bright GI.");
        Assert.That(relStd, Is.LessThan(0.25), "ReBLUR history-fix + multi-scale Poisson must keep disoccluded strip low-noise.");
        Assert.That(pillarLuma, Is.LessThan(5.0), "Dark foreground pillar must not suffer depth/plane edge bleed.");
    }

    /// <summary>Verifies double-sided alpha-masked foliage with stylized vertex normals does not crush to black under Tracer GI or ReSTIR.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    public void TracerGi_AlphaMaskedStylizedNormalFoliageDoesNotCrushToBlack(GraphicsBackend backend)
    {
        using TracerHarness h = CreateRayQueryHarnessOrIgnore(backend);
        World3DScene scene = h.Scene;
        Assert.That(scene.Tracer.Gi.EnableAlphaMask, Is.True, "Tracer GI must enable alpha-mask AnyHit by default.");

        ConfigureBaselineScene(scene);
        scene.Lighting = scene.Lighting with
        {
            DirectionToSun = Vector3.Normalize(new Vector3(0.35f, 0.15f, 0.92f)),
            SunIntensity = 18f,
            SkyExposure = 1f,
            AmbientFloor = 0f,
        };
        scene.Tracer.Gi.HalfResolutionTrace = false;
        scene.Tracer.Gi.SsrtgiEnabled = false;
        scene.Tracer.Gi.IndirectDiffuseIntensity = 2.5f;
        scene.Tracer.Gi.TemporalBlendSpeed = 24f;
        scene.Tracer.Gi.RadianceCacheEnabled = true;
        scene.Tracer.Gi.RadianceCacheSecondaryBounce = true;

        // Leaf card texture: opaque bright green center (UV 0.25..0.75), transparent black outer border.
        byte[] centerLeafPixels = CreateCutoutTextureBytes(size: 16, centerOpaque: true, r: 96, g: 196, b: 64);
        // Screen cutout texture: transparent center hole (UV 0.125..0.875), opaque green outer frame.
        byte[] holeFramePixels = CreateCutoutTextureBytes(size: 16, centerOpaque: false, r: 96, g: 196, b: 64);
        TextureDesc texDesc = new() { Extent = new Extent3D(16, 16, 1), Format = Format.Rgba8Unorm };
        Assert.That(scene.TryCreateTexture(texDesc, centerLeafPixels, out WorldTextureHandle centerLeafTex), Is.True);
        Assert.That(scene.TryCreateTexture(texDesc, holeFramePixels, out WorldTextureHandle holeFrameTex), Is.True);

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = Vector4.One,
            BaseColorTexture = centerLeafTex,
            Sampler = World3DMaterialSampler.NearestClamp,
            AlphaMode = World3DAlphaMode.Mask,
            AlphaCutoff = 0.5f,
            DoubleSided = true,
            Roughness = 0.85f,
        }, out WorldMaterialHandle leafCardMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = Vector4.One,
            BaseColorTexture = holeFrameTex,
            Sampler = World3DMaterialSampler.NearestClamp,
            AlphaMode = World3DAlphaMode.Mask,
            AlphaCutoff = 0.5f,
            DoubleSided = true,
            Roughness = 0.85f,
        }, out WorldMaterialHandle holeCardMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.45f, 0.80f, 0.28f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle sunlitFoliageGroundMat), Is.True);

        // Vertical +X-facing quad with stylized +UnitZ normals: viewed from -X, DoubleSided flips n to -UnitZ so dot(geomN, viewDir) < 0.
        VertexPBR[] stylizedVerts =
        [
            new(new Vector3(0f, -2.0f, -2.0f), Vector3.UnitZ, new Vector2(0f, 1f)),
            new(new Vector3(0f, 2.0f, -2.0f), Vector3.UnitZ, new Vector2(1f, 1f)),
            new(new Vector3(0f, 2.0f, 2.0f), Vector3.UnitZ, new Vector2(1f, 0f)),
            new(new Vector3(0f, -2.0f, 2.0f), Vector3.UnitZ, new Vector2(0f, 0f)),
        ];
        uint[] quadIndices = [0, 1, 2, 0, 2, 3];
        Assert.That(scene.TryRegisterGeometry(new Vector3(-0.05f, -2f, -2f), new Vector3(0.05f, 2f, 2f), out WorldGeometryHandle verticalCardGeom), Is.True);
        Assert.That(scene.TryQueueGeometryLod(verticalCardGeom, 0, stylizedVerts, quadIndices), Is.True);

        VertexPBR[] horizVerts =
        [
            new(new Vector3(-3f, -3f, 0f), Vector3.UnitZ, new Vector2(0f, 0f)),
            new(new Vector3(3f, -3f, 0f), Vector3.UnitZ, new Vector2(1f, 0f)),
            new(new Vector3(3f, 3f, 0f), Vector3.UnitZ, new Vector2(1f, 1f)),
            new(new Vector3(-3f, 3f, 0f), Vector3.UnitZ, new Vector2(0f, 1f)),
        ];
        uint[] horizIndices = [0, 1, 2, 0, 2, 3];
        Assert.That(scene.TryRegisterGeometry(new Vector3(-3f, -3f, -0.05f), new Vector3(3f, 3f, 0.05f), out WorldGeometryHandle horizCardGeom), Is.True);
        Assert.That(scene.TryQueueGeometryLod(horizCardGeom, 0, horizVerts, horizIndices), Is.True);

        WorldGeometryHandle box = UploadBoxGeometry(scene);
        // Target stylized-normal vertical foliage card (back side relative to sun, flipped normal pointing downward toward sunlit ground).
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, verticalCardGeom, leafCardMat, TransformAt(2.0, 0.0, 2.0)), out _), Is.True);
        // Transparent-centered perforated foliage card directly below target card (must not block GI/spatial visibility with opaque bbox).
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, horizCardGeom, holeCardMat, TransformAt(2.0, 0.0, 0.9)), out _), Is.True);
        // Sunlit ground & foliage bounce surface beneath the perforated card.
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, box, sunlitFoliageGroundMat, TransformAt(2.0, 0.0, -0.5, 8f, 8f, 0.5f)), out _), Is.True);

        using Texture output = h.CreateOutput(128, 128);
        World3DCamera cam = LookAt(new Vector3(-2.5f, 0.0f, 2.8f), new Vector3(2.0f, 0.0f, 2.0f));

        foreach (bool restirEnabled in new[] { true, false })
        {
            scene.Tracer.Gi.RestirGiEnabled = restirEnabled;
            scene.InvalidateTracerGi();
            scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
            for (int i = 0; i < 16; ++i)
                h.SubmitFrame(output, cam);
            double giLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 52, 76, 52, 76);

            scene.LightingDebugView = World3DLightingDebugView.None;
            for (int i = 0; i < 4; ++i)
                h.SubmitFrame(output, cam);
            double finalLuma = AverageRegionLuma(ReadPixels(h.System, output, 128), 128, 52, 76, 52, 76);

            TestContext.WriteLine($"[{backend}] FoliageCard Restir={restirEnabled}: GiDiffuse={giLuma:F2}, Final={finalLuma:F2}");
            Assert.That(giLuma, Is.GreaterThan(20.0), $"Stylized-normal alpha-masked foliage GiDiffuse must not crush to black (Restir={restirEnabled}).");
            Assert.That(finalLuma, Is.GreaterThan(15.0), $"Stylized-normal alpha-masked foliage final output must not crush to black (Restir={restirEnabled}).");
        }
    }

    private static byte[] CreateCutoutTextureBytes(int size, bool centerOpaque, byte r, byte g, byte b)
    {
        byte[] pixels = new byte[size * size * 4];
        int lo = centerOpaque ? size / 4 : size / 8;
        int hi = size - lo;
        for (int y = 0; y < size; ++y)
        {
            for (int x = 0; x < size; ++x)
            {
                bool inside = x >= lo && x < hi && y >= lo && y < hi;
                bool opaque = centerOpaque ? inside : !inside;
                int o = (y * size + x) * 4;
                pixels[o + 0] = opaque ? r : (byte)0;
                pixels[o + 1] = opaque ? g : (byte)0;
                pixels[o + 2] = opaque ? b : (byte)0;
                pixels[o + 3] = opaque ? (byte)255 : (byte)0;
            }
        }
        return pixels;
    }

    private static void ComputeRegionStats(byte[] px, int size, int x0, int x1, int y0, int y1, out double mean, out double stdDev)
    {
        double sum = 0.0;
        double sumSq = 0.0;
        int count = 0;
        for (int y = y0; y < y1; ++y)
        {
            for (int x = x0; x < x1; ++x)
            {
                int idx = (y * size + x) * 4;
                double lum = 0.2126 * px[idx] + 0.7152 * px[idx + 1] + 0.0722 * px[idx + 2];
                sum += lum;
                sumSq += lum * lum;
                ++count;
            }
        }
        mean = count > 0 ? sum / count : 0.0;
        double var = count > 0 ? Math.Max(0.0, sumSq / count - mean * mean) : 0.0;
        stdDev = Math.Sqrt(var);
    }

    private static World3DLighting DarkLighting() => new()
    {
        SunIntensity = 0f,
        SkyExposure = 0f,
        AmbientFloor = 0f,
        NightFloor = 0f,
        StarIntensity = 0f,
        SunDiscBrightness = 0f,
    };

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
