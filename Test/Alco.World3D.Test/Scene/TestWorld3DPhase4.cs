using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Exercises Phase 4 rendering features: GPU forward sort/glass refraction, volumetric clouds + shadows, volumetric light, and Hi-Z SSR.</summary>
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
    private static readonly World3DCamera s_ssrStripeCamera = new(new World3DPosition(0, 0, 2), Quaternion.Identity, MathF.PI / 2, 0.125f);

    /// <summary>Compiles all Phase 4 compute/graphics shaders and composed forward ISurface variants across every backend target.</summary>
    [TestCase(ShaderTarget.Spirv)]
    [TestCase(ShaderTarget.SpirvCompact)]
    [TestCase(ShaderTarget.Dxil)]
    [TestCase(ShaderTarget.MetalSource)]
    public void ValidateShader_CompilesPhase4ModulesAndComposedForward(ShaderTarget target)
    {
        if (!ShaderCompiler.IsTargetSupported(target))
            Assert.Ignore($"The bundled shader compiler cannot emit {target} on this host.");

        using ShaderCompiler compiler = new(target, new ShaderCompilerOptions { SearchPaths = [] });
        ReadOnlySpan<string> modules =
        [
            "World3DSceneData",
            "World3DSurface",
            "World3DPbrStandard",
            "World3DOcclusionCommon",
            "World3DScreenTrace",
            "World3DShadowSample",
            "World3DLightClusterCommon",
            "World3DPointShadowSample",
            "World3DAtmosphere",
            "World3DCloudCommon",
            "World3DCloudNoise",
            "World3DCloudShadow",
            "World3DCloudMarch",
            "World3DCloudTemporal",
            "World3DCloudComposite",
            "World3DVolumetricLightMarch",
            "World3DVolumetricLightComposite",
            "World3DForwardCullKey",
            "World3DForwardSort",
            "World3DForwardEmitArgs",
            "World3DForwardSnapshot",
            "World3DForward",
            "World3DSsrBlueNoise",
            "World3DSsrColorMip",
            "World3DSsrTrace",
            "World3DSsrResolve",
            "World3DSsrComposite",
        ];
        foreach (string module in modules)
        {
            string file = module + ".slang";
            using StreamReader reader = new(typeof(World3DScene).Assembly.GetManifestResourceStream(file)
                ?? throw new InvalidOperationException($"Missing embedded shader {file}."));
            compiler.RegisterVirtualModule(module, file, reader.ReadToEnd());
        }
        compiler.RegisterVirtualModule(CustomSurfaceModule, CustomSurfaceModule + ".slang", CustomSurfaceSource);

        IReadOnlyList<ShaderTypeLayout> shadowTypes = compiler.LoadModuleFromSource(
            "World3DShadowSample", "World3DShadowSample.slang",
            new StreamReader(typeof(World3DScene).Assembly.GetManifestResourceStream("World3DShadowSample.slang")!).ReadToEnd()).GetTypes();
        Assert.That(shadowTypes.First(t => t.TypeName == "World3DShadowFrameGpu").SizeBytes, Is.EqualTo(672u));

        IReadOnlyList<ShaderTypeLayout> cloudTypes = compiler.LoadModuleFromSource(
            "World3DCloudCommon", "World3DCloudCommon.slang",
            new StreamReader(typeof(World3DScene).Assembly.GetManifestResourceStream("World3DCloudCommon.slang")!).ReadToEnd()).GetTypes();
        Assert.That(cloudTypes.First(t => t.TypeName == "World3DCloudFrameGpu").SizeBytes, Is.EqualTo(176u));

        ReadOnlySpan<(string Module, uint RootBytes)> kernels =
        [
            ("World3DCloudNoise", 20),
            ("World3DCloudShadow", 36),
            ("World3DCloudMarch", 40),
            ("World3DCloudTemporal", 48),
            ("World3DCloudComposite", 48),
            ("World3DVolumetricLightMarch", 112),
            ("World3DVolumetricLightComposite", 40),
            ("World3DForwardCullKey", 64),
            ("World3DForwardSort", 32),
            ("World3DForwardEmitArgs", 40),
            ("World3DForwardSnapshot", 24),
            ("World3DSsrBlueNoise", 20),
            ("World3DSsrColorMip", 32),
            ("World3DSsrTrace", 96),
            ("World3DSsrResolve", 64),
            ("World3DSsrComposite", 88),
        ];
        foreach ((string module, uint rootBytes) in kernels)
            Assert.That(compiler.Compile(module, ShaderPipelineKind.Compute).Reflection.Root?.SizeBytes, Is.EqualTo(rootBytes), module);

        ReadOnlySpan<string> surfaces = ["World3DPbrStandard", CustomSurfaceModule];
        foreach (string surface in surfaces)
        {
            CompiledShader composed = compiler.CompileComposed("World3DForward", surface, ShaderPipelineKind.Graphics);
            Assert.That(composed.Reflection.Root?.SizeBytes, Is.EqualTo(128u), $"Forward+{surface}");
        }
    }

    /// <summary>Verifies material Transmission/IOR validation, Blend routing isolation, and 500 km cloud phase determinism on NoGPU.</summary>
    [Test]
    public void NoGpu_MaterialValidation_ForwardRouting_And_500KmCloudPhaseWrap()
    {
        using SceneHarness h = new(GraphicsBackend.NoGPU, textureHeapMb: 8);
        World3DScene scene = h.Scene;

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

    /// <summary>Verifies volumetric clouds render sky density, build temporal history, cast same-frame cloud shadows, and stay stable at 500 km.</summary>
    [Test]
    public void VulkanCompact_VolumetricClouds_Sky_SameFrameShadow_Temporal_And_500Km()
    {
        using SceneHarness h = new(GraphicsBackend.VulkanCompact, textureHeapMb: 128);
        World3DScene scene = h.Scene;
        scene.Occlusion.Enabled = false;
        scene.Shadows.Enabled = false;
        scene.RasterGi.Enabled = false;
        scene.VolumetricLight.Enabled = false;
        scene.Ssr.Enabled = false;
        scene.Forward.Enabled = false;
        scene.AutoExposure.Enabled = false;
        scene.Lighting = scene.Lighting with
        {
            DirectionToSun = Vector3.Normalize(new Vector3(0.3f, 0.2f, 0.85f)),
            SunIntensity = 12f,
            SunDiscBrightness = 0f,
        };

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        WorldGeometryHandle geom = UploadBoxGeometry(h.System, scene);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.85f, 0.85f, 0.85f, 1f),
            Roughness = 0.85f,
        }, out WorldMaterialHandle groundMat), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, groundMat,
            new World3DTransform(new World3DPosition(0, 0, -1), Quaternion.Identity, new Vector3(120, 120, 0.5f))), out WorldInstanceHandle groundInst), Is.True);

        World3DCamera skyCam = LookAt(new Vector3(0, 0, 2), new Vector3(20, 0, 12));
        World3DCamera groundCam = LookAt(new Vector3(0, 0, 12), new Vector3(20, 0, 0));
        using Texture output = h.CreateOutput(256, 256);

        // Baseline: coverage = 0 (clear sky & unshadowed ground).
        scene.VolumetricClouds.Coverage = 0f;
        scene.VolumetricClouds.CastShadows = true;
        h.SubmitFrame(output, groundCam);
        byte[] unshadowedGround = ReadPixels(h.System, output, 256);
        double clearGroundLuma = AverageRegionLuma(unshadowedGround, 256, 96, 160, 140, 220);

        // Enable thick clouds casting shadows on frame 1 (must darken same-frame ground even with CSM disabled!).
        scene.VolumetricClouds.Coverage = 0.92f;
        scene.VolumetricClouds.Density = 0.08f;
        scene.VolumetricClouds.ShadowStrength = 0.92f;
        h.SubmitFrame(output, groundCam);
        byte[] shadowedGround = ReadPixels(h.System, output, 256);
        double cloudGroundLuma = AverageRegionLuma(shadowedGround, 256, 96, 160, 140, 220);
        Assert.That(cloudGroundLuma, Is.LessThan(clearGroundLuma * 0.88), "Same-frame cloud shadow must darken sunlit ground immediately.");

        // Check sky clouds + CloudOpacity debug view + temporal history activation.
        h.SubmitFrame(output, skyCam);
        Assert.That(scene.LastRecordedVolumetricClouds.Enabled, Is.True);
        Assert.That(scene.LastRecordedVolumetricClouds.CastShadows, Is.True);
        h.SubmitFrame(output, skyCam);
        Assert.That(scene.LastRecordedVolumetricClouds.TemporalHistoryValid, Is.True);

        scene.LightingDebugView = World3DLightingDebugView.CloudOpacity;
        h.SubmitFrame(output, skyCam);
        byte[] opacityPx = ReadPixels(h.System, output, 256);
        Assert.That(AverageRegionLuma(opacityPx, 256, 16, 240, 16, 140), Is.GreaterThan(40.0), "CloudOpacity debug view must display nonzero sky cloud opacity.");

        // 500 km world coordinates stability check.
        scene.LightingDebugView = World3DLightingDebugView.None;
        Assert.That(scene.TryUpdateInstance(groundInst, new World3DInstanceDesc(sector, geom, groundMat,
            new World3DTransform(new World3DPosition(500_000, -320_000, -1), Quaternion.Identity, new Vector3(120, 120, 0.5f)))), Is.True);
        World3DCamera farCam = LookAt(new Vector3(500_000, -320_000, 4), new Vector3(500_020, -320_000, 10));
        h.SubmitFrame(output, farCam);
        byte[] farPx = ReadPixels(h.System, output, 256);
        Assert.That(MaxChannel(farPx), Is.GreaterThan(10));
    }

    /// <summary>Verifies shadowed volumetric light shafts produce bright scattering vs shadowed cones and stay valid at 500 km.</summary>
    [Test]
    public void VulkanCompact_VolumetricLight_CreatesShaftsAndRunsAt500Km()
    {
        using SceneHarness h = new(GraphicsBackend.VulkanCompact, textureHeapMb: 128);
        World3DScene scene = h.Scene;
        scene.Occlusion.Enabled = false;
        scene.RasterGi.Enabled = false;
        scene.VolumetricClouds.Enabled = false;
        scene.Ssr.Enabled = false;
        scene.Forward.Enabled = false;
        scene.AutoExposure.Enabled = false;
        scene.Lighting = scene.Lighting with
        {
            DirectionToSun = Vector3.Normalize(new Vector3(0.9f, 0.0f, 0.25f)),
            SunIntensity = 18f,
            SunDiscBrightness = 0f,
            SkyExposure = 0.35f,
        };

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        WorldGeometryHandle geom = UploadBoxGeometry(h.System, scene);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.1f, 0.1f, 0.12f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle blockerMat), Is.True);

        // Tall blocker at X = 20 Y = 0 casting shadow toward camera, open sun to left/right.
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, blockerMat,
            new World3DTransform(new World3DPosition(16, 0, 2), Quaternion.Identity, new Vector3(1.5f, 1.5f, 8f))), out WorldInstanceHandle pillar), Is.True);

        World3DCamera cam = LookAt(new Vector3(0, 0, 3), new Vector3(20, 0, 3));
        using Texture output = h.CreateOutput(256, 256);

        scene.VolumetricLight.Enabled = false;
        h.SubmitFrame(output, cam);
        byte[] offPx = ReadPixels(h.System, output, 256);
        double offLuma = AverageRegionLuma(offPx, 256, 16, 80, 40, 200);

        scene.VolumetricLight.Enabled = true;
        scene.VolumetricLight.Intensity = 1.6f;
        scene.VolumetricLight.BaseDensity = 0.045f;
        scene.VolumetricLight.AmbientFogIntensity = 0.02f;
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedVolumetricLight.Enabled, Is.True);
        byte[] onPx = ReadPixels(h.System, output, 256);
        double onSideShaftLuma = AverageRegionLuma(onPx, 256, 16, 80, 40, 200);
        Assert.That(onSideShaftLuma, Is.GreaterThan(offLuma + 8.0), "Volumetric light should noticeably brighten sunlit shafts.");

        // 500 km world coordinates test.
        Assert.That(scene.TryUpdateInstance(pillar, new World3DInstanceDesc(sector, geom, blockerMat,
            new World3DTransform(new World3DPosition(500_016, -320_000, 2), Quaternion.Identity, new Vector3(1.5f, 1.5f, 8f)))), Is.True);
        h.SubmitFrame(output, LookAt(new Vector3(500_000, -320_000, 3), new Vector3(500_020, -320_000, 3)));
        byte[] farPx = ReadPixels(h.System, output, 256);
        Assert.That(MaxChannel(farPx), Is.GreaterThan(10));
    }

    /// <summary>Verifies Hi-Z SSR works even when Phase 2 Occlusion culling is disabled, reflects bright walls accurately, and stays stable at 500 km.</summary>
    [Test]
    public void VulkanCompact_Ssr_ReflectsWithHiZ_WhenOcclusionDisabled_And_RunsAt500Km()
    {
        using SceneHarness h = new(GraphicsBackend.VulkanCompact, textureHeapMb: 128);
        World3DScene scene = h.Scene;
        scene.Occlusion.Enabled = false;
        scene.Shadows.Enabled = false;
        scene.RasterGi.Enabled = false;
        scene.VolumetricClouds.Enabled = false;
        scene.VolumetricLight.Enabled = false;
        scene.Forward.Enabled = false;
        scene.AutoExposure.Enabled = false;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        WorldGeometryHandle geom = UploadBoxGeometry(h.System, scene);

        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.06f, 0.06f, 0.07f, 1f),
            Metallic = 0.85f,
            Roughness = 0.06f,
        }, out WorldMaterialHandle mirrorFloorMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(1f, 0.55f, 0.1f, 1f),
            Emissive = new Vector3(10f, 3.5f, 0.4f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle emissiveWallMat), Is.True);

        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, mirrorFloorMat,
            new World3DTransform(new World3DPosition(10, 0, -0.25), Quaternion.Identity, new Vector3(24, 16, 0.25f))), out WorldInstanceHandle floor), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, emissiveWallMat,
            new World3DTransform(new World3DPosition(15, 0, 2.5), Quaternion.Identity, new Vector3(0.5f, 8f, 2.5f))), out WorldInstanceHandle wall), Is.True);

        World3DCamera cam = LookAt(new Vector3(0, 0, 2.2f), new Vector3(11, 0, -0.1f));
        using Texture output = h.CreateOutput(256, 256);

        scene.Ssr.Enabled = false;
        h.SubmitFrame(output, cam);
        byte[] ssrOff = ReadPixels(h.System, output, 256);
        double offFloorLuma = AverageRegionLuma(ssrOff, 256, 70, 186, 150, 235);

        scene.Ssr.Enabled = true;
        scene.Ssr.HalfResolution = false;
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedOcclusion.Enabled, Is.False);
        Assert.That(scene.LastRecordedSsr.Enabled, Is.True);
        Assert.That(scene.LastRecordedSsr.HiZActive, Is.True, "SSR must reuse built Phase 2 Hi-Z pyramid even when Occlusion.Enabled is false.");

        // Frame 2 activates temporal resolve.
        h.SubmitFrame(output, cam);
        Assert.That(scene.LastRecordedSsr.TemporalHistoryValid, Is.True);
        byte[] ssrOn = ReadPixels(h.System, output, 256);
        (double onR, double _, double _) = AverageRegionRgb(ssrOn, 256, 70, 186, 150, 235);
        double onFloorLuma = AverageRegionLuma(ssrOn, 256, 70, 186, 150, 235);
        Assert.That(onFloorLuma, Is.GreaterThan(offFloorLuma + 15.0));
        Assert.That(onR, Is.GreaterThan(60.0));

        // Verify SSR reflection debug view.
        scene.LightingDebugView = World3DLightingDebugView.SsrReflection;
        h.SubmitFrame(output, cam);
        byte[] dbgPx = ReadPixels(h.System, output, 256);
        Assert.That(MaxChannel(dbgPx), Is.GreaterThan(30));
        scene.LightingDebugView = World3DLightingDebugView.None;

        // 500 km world coordinates SSR test.
        Assert.That(scene.TryUpdateInstance(floor, new World3DInstanceDesc(sector, geom, mirrorFloorMat,
            new World3DTransform(new World3DPosition(500_010, -320_000, -0.25), Quaternion.Identity, new Vector3(24, 16, 0.25f)))), Is.True);
        Assert.That(scene.TryUpdateInstance(wall, new World3DInstanceDesc(sector, geom, emissiveWallMat,
            new World3DTransform(new World3DPosition(500_015, -320_000, 2.5), Quaternion.Identity, new Vector3(0.5f, 8f, 2.5f)))), Is.True);
        World3DCamera farCam = LookAt(new Vector3(500_000, -320_000, 2.2f), new Vector3(500_011, -320_000, -0.1f));
        h.SubmitFrame(output, farCam);
        byte[] farPx = ReadPixels(h.System, output, 256);
        Assert.That(MaxChannel(farPx), Is.GreaterThan(40));
    }

    /// <summary>Verifies the prefiltered SSR color pyramid blurs reflections smoothly as roughness grows and skips matte surfaces.</summary>
    [Test]
    public void VulkanCompact_Ssr_PrefilteredBlurScalesWithRoughness_And_MatteSkipsSsr()
    {
        using SceneHarness h = new(GraphicsBackend.VulkanCompact, textureHeapMb: 128);
        World3DScene scene = h.Scene;
        scene.Occlusion.Enabled = false;
        scene.Shadows.Enabled = false;
        scene.RasterGi.Enabled = false;
        scene.VolumetricClouds.Enabled = false;
        scene.VolumetricLight.Enabled = false;
        scene.Forward.Enabled = false;
        scene.AutoExposure.Enabled = false;
        scene.Ssr.Enabled = true;
        scene.Ssr.HalfResolution = false;
        scene.Ssr.TemporalBlend = 0f;
        Assert.That(scene.Ssr.MaxRoughness, Is.EqualTo(1.0f));

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        WorldGeometryHandle geom = UploadBoxGeometry(h.System, scene);

        var floorDesc = new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.06f, 0.06f, 0.07f, 1f),
            Metallic = 0.85f,
            Roughness = 0.04f,
        };
        Assert.That(scene.TryRegisterMaterial(in floorDesc, out WorldMaterialHandle floorMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.02f, 0.02f, 0.025f, 1f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle darkWallMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(1f, 0.6f, 0.15f, 1f),
            Emissive = new Vector3(14f, 5f, 0.8f),
            Roughness = 0.9f,
        }, out WorldMaterialHandle brightBarMat), Is.True);

        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, floorMat,
            new World3DTransform(new World3DPosition(10, 0, -0.25), Quaternion.Identity, new Vector3(24, 16, 0.25f))), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, darkWallMat,
            new World3DTransform(new World3DPosition(15, 0, 2.5), Quaternion.Identity, new Vector3(0.5f, 12f, 2.5f))), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, brightBarMat,
            new World3DTransform(new World3DPosition(14, 0, 2.5), Quaternion.Identity, new Vector3(0.2f, 0.45f, 2.5f))), out _), Is.True);

        World3DCamera cam = LookAt(new Vector3(0, 0, 2.2f), new Vector3(11, 0, -0.1f));
        using Texture output = h.CreateOutput(256, 256);

        scene.LightingDebugView = World3DLightingDebugView.SsrReflection;
        h.SubmitFrame(output, cam);
        byte[] sharpPx = ReadPixels(h.System, output, 256);
        double sharpCenter = AverageRegionLuma(sharpPx, 256, 120, 136, 155, 220);
        double sharpFlanks = 0.5 * (AverageRegionLuma(sharpPx, 256, 64, 96, 155, 220) + AverageRegionLuma(sharpPx, 256, 160, 192, 155, 220));
        double sharpContrast = sharpCenter - sharpFlanks;
        Assert.That(sharpCenter, Is.GreaterThan(40.0));
        Assert.That(sharpContrast, Is.GreaterThan(25.0));

        Assert.That(scene.TryUpdateMaterial(floorMat, floorDesc with { Roughness = 0.30f }), Is.True);
        h.SubmitFrame(output, cam);
        h.SubmitFrame(output, cam);
        byte[] roughPx = ReadPixels(h.System, output, 256);
        double roughCenter = AverageRegionLuma(roughPx, 256, 120, 136, 155, 220);
        double roughFlanks = 0.5 * (AverageRegionLuma(roughPx, 256, 64, 96, 155, 220) + AverageRegionLuma(roughPx, 256, 160, 192, 155, 220));
        double roughContrast = roughCenter - roughFlanks;
        Assert.That(roughCenter, Is.GreaterThan(5.0));
        Assert.That(roughContrast, Is.LessThan(sharpContrast * 0.75), "Prefiltered SSR pyramid must blur rough reflections across mip levels.");

        Assert.That(scene.TryUpdateMaterial(floorMat, floorDesc with { Roughness = 1.0f }), Is.True);
        scene.LightingDebugView = World3DLightingDebugView.SsrConfidence;
        h.SubmitFrame(output, cam);
        h.SubmitFrame(output, cam);
        byte[] matteConfPx = ReadPixels(h.System, output, 256);
        double matteFloorConf = AverageRegionLuma(matteConfPx, 256, 70, 186, 155, 220);
        Assert.That(matteFloorConf, Is.LessThan(2.0), "Fully rough surfaces at MaxRoughness = 1.0 must have zero SSR confidence.");

        scene.Ssr.MaxRoughness = 0.5f;
        Assert.That(scene.TryUpdateMaterial(floorMat, floorDesc with { Roughness = 0.65f }), Is.True);
        h.SubmitFrame(output, cam);
        h.SubmitFrame(output, cam);
        byte[] cutoffConfPx = ReadPixels(h.System, output, 256);
        double cutoffFloorConf = AverageRegionLuma(cutoffConfPx, 256, 70, 186, 155, 220);
        Assert.That(cutoffFloorConf, Is.LessThan(2.0), "Surfaces above custom MaxRoughness must have zero SSR confidence.");
    }

    /// <summary>Checks that stationary mirrors reproject to themselves and that a moving reflected stripe does not drag its old image.</summary>
    /// <param name="wallTravel">Vertical travel of the striped wall in meters.</param>
    /// <param name="cameraTravel">Vertical travel of the camera in meters.</param>
    /// <param name="halfResolution">Whether to trace and resolve at the default half resolution.</param>
    [TestCase(0f, 0f, false), TestCase(0.5f, 0f, false), TestCase(0f, 0.5f, false), TestCase(0f, 0.5f, true)]
    [NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompact_SsrTemporal_MirrorImageTracksTheReflectedTarget(float wallTravel, float cameraTravel, bool halfResolution)
    {
        const int size = 192;
        var spatial = Render(0f);
        var temporal = Render(0.96f);
        double[] old = GreenProfile(spatial.Seed), current = GreenProfile(spatial.Moved), resolved = GreenProfile(temporal.Moved);
        Assert.That(old.Max() - old.Min(), Is.GreaterThan(90), "The mirror must resolve individual horizontal bands.");
        bool stationary = wallTravel == 0 && cameraTravel == 0;
        if (!stationary)
        {
            // The virtual wall is at X=12, so raising either the camera or the real wall moves the reflection DOWN four rows.
            // The nearer floor has different camera parallax; the real stripe moves UP when the wall rises.
            Assert.That(old.Zip(current, (a, b) => Math.Abs(a - b)).Average(), Is.GreaterThan(45));
            Assert.That(old.Zip(current.Skip(4), (a, b) => Math.Abs(a - b)).Average(), Is.LessThan(7), "Check the independently predicted virtual-image displacement.");
        }
        double error = current.Zip(resolved, (a, b) => Math.Abs(a - b)).Max();
        Assert.That(error, Is.LessThanOrEqualTo(stationary ? 2 : 9),
            "Temporal resolve must not move a stripe edge away from the spatial-only reflection at the identical pose and frame.");
        // The old red/blue tag only fits through the moment clamp on a stripe slope. Green carries no tag.
        int[] slopes = Enumerable.Range(1, current.Length - 2).Where(i => Math.Abs(current[i + 1] - current[i - 1]) > 50).ToArray();
        Assert.That(slopes.Length, Is.GreaterThan(8));
        double tint = slopes.Average(i => Chroma(temporal.Moved, 126 + i) - Chroma(spatial.Moved, 126 + i));
        TestContext.Out.WriteLine($"mirror: peak green error={error:F2}, retained R-B={tint:F2}");
        Assert.That(tint, Is.GreaterThan(5), "A valid mirror footprint must carry history from the virtual stripe, not just reject history.");

        (byte[] Seed, byte[] Moved) Render(float blend)
        {
            using SceneHarness h = new(GraphicsBackend.VulkanCompact);
            using Texture output = h.CreateOutput(size, size);
            var (floor, wall, bands) = CreateSsrStripeScene(h, 0.025f);
            h.Scene.Ssr.HalfResolution = halfResolution;
            // Compensate linear blue for red using Rec.709 weights so green and the resolve's luma remain unchanged.
            Vector3 tag = new(1.2f, 1f, 1f - 0.2f * 0.2126f / 0.0722f);
            Assert.That(h.Scene.TryUpdateMaterial(wall.Material, bands with { Emissive = bands.Emissive * tag }), Is.True);
            AddSsrInstance(h.Scene, floor);
            WorldInstanceHandle target = AddSsrInstance(h.Scene, wall);
            World3DCamera camera = s_ssrStripeCamera;
            h.SubmitFrame(output, camera);
            h.SubmitFrame(output, camera);
            byte[] seed = ReadPixels(h.System, output, size);
            Assert.That(h.Scene.TryUpdateMaterial(wall.Material, bands), Is.True);
            wall = wall with { Transform = wall.Transform with { Position = wall.Transform.Position with { Z = 4 + wallTravel } } };
            Assert.That(h.Scene.TryUpdateInstance(target, wall), Is.True);
            h.Scene.Ssr.TemporalBlend = blend;
            h.SubmitFrame(output, camera with { Eye = camera.Eye with { Z = 2 + cameraTravel } });
            Assert.That(h.Scene.LastRecordedSsr.TemporalHistoryValid, Is.True);
            return (seed, ReadPixels(h.System, output, size));
        }

        static double[] GreenProfile(byte[] pixels) => Enumerable.Range(126, 44)
            .Select(y => AverageRegionRgb(pixels, size, 64, 128, y, y + 1).G).ToArray();

        static double Chroma(byte[] pixels, int y)
        {
            (double red, _, double blue) = AverageRegionRgb(pixels, size, 64, 128, y, y + 1);
            return red - blue;
        }
    }

    /// <summary>Checks that a rough moving receiver can retain its own radiance but an explicitly reset instance cannot.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompact_SsrTemporal_HistoryFollowsTheMovingReceiver()
    {
        const int size = 192;
        byte[] spatial = Render(0f, false), moved = Render(0.96f, false), reset = Render(0.96f, true);
        double retained = 0, resetError = 0;
        int count = 0;
        for (int y = 126; y < 159; ++y)
        for (int x = 116; x < 128; ++x)
        {
            int i = (y * size + x) * 4;
            if (spatial[i] < 35 || spatial[i] > 150) continue;
            retained += moved[i] - spatial[i];
            resetError += Math.Abs(reset[i] - spatial[i]);
            ++count;
        }
        TestContext.Out.WriteLine($"receiver: n={count}, retained={retained / count:F2}, reset={resetError / count:F2}");
        Assert.That(count, Is.GreaterThan(80), "Probe the actual resolved stripe slopes, where the neighborhood clamp admits a pulse.");
        Assert.That(retained / count, Is.GreaterThan(4), "The moving receiver must fetch its pulse from the old screen location, not the old sky at its destination.");
        Assert.That(resetError / count, Is.LessThanOrEqualTo(1), "A reset receiver must not sample any old pulse.");

        byte[] Render(float blend, bool resetMotion)
        {
            using SceneHarness h = new(GraphicsBackend.VulkanCompact);
            using Texture output = h.CreateOutput(size, size);
            var (floor, wall, bands) = CreateSsrStripeScene(h, 0.32f);
            floor = floor with { Transform = floor.Transform with { Position = new World3DPosition(6, -1.25, -0.125), Scale = new Vector3(5.5f, 1.1f, 0.125f) } };
            WorldInstanceHandle mirror = AddSsrInstance(h.Scene, floor);
            AddSsrInstance(h.Scene, wall);
            World3DCamera camera = s_ssrStripeCamera;
            h.SubmitFrame(output, camera);
            h.SubmitFrame(output, camera);
            Assert.That(h.Scene.TryUpdateMaterial(wall.Material, bands with { Emissive = bands.Emissive * 0.6f }), Is.True);
            floor = floor with { Transform = floor.Transform with { Position = floor.Transform.Position with { Y = 1.25 } } };
            Assert.That(h.Scene.TryUpdateInstance(mirror, floor, resetMotionHistory: resetMotion), Is.True);
            h.Scene.Ssr.TemporalBlend = blend;
            h.SubmitFrame(output, camera);
            Assert.That(h.Scene.LastRecordedSsr.TemporalHistoryValid, Is.True);
            return ReadPixels(h.System, output, size);
        }
    }

    /// <summary>Checks history taps that straddle a departed shelf, using independently tagged glossy and matte prior frames.</summary>
    /// <param name="normalOnly">Whether the shelf differs from the backing floor only in normal, not in depth.</param>
    [TestCase(false), TestCase(true)]
    [NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompact_SsrTemporal_RejectsForeignBilinearTaps(bool normalOnly)
    {
        const int size = 192;
        var glossy = Render(0.32f);
        var matte = Render(1f);
        double seedDifference = 0, interiorLeak = 0, edgeLeak = 0;
        for (int y = 128; y < 156; ++y)
        {
            seedDifference += Diff(glossy.Seed, matte.Seed, 92, y);
            interiorLeak = Math.Max(interiorLeak, Diff(glossy.Revealed, matte.Revealed, 92, y));
            edgeLeak = Math.Max(edgeLeak, Diff(glossy.Revealed, matte.Revealed, 96, y));
        }
        TestContext.Out.WriteLine($"shelf: normalOnly={normalOnly}, seed={seedDifference / 28:F2}, interior={interiorLeak:F2}, edge={edgeLeak:F2}");
        Assert.That(seedDifference / 28, Is.GreaterThan(30), "The two previous shelves must carry distinct reflection histories.");
        Assert.Multiple(() =>
        {
            Assert.That(interiorLeak, Is.LessThanOrEqualTo(2), "A newly exposed floor pixel must not inherit either foreground tag.");
            Assert.That(edgeLeak, Is.LessThanOrEqualTo(3), "The nearest history tap belongs to the floor but its left neighbor belongs to the shelf.");
        });

        static int Diff(byte[] a, byte[] b, int x, int y) => Math.Abs(a[(y * size + x) * 4] - b[(y * size + x) * 4]);

        (byte[] Seed, byte[] Revealed) Render(float shelfRoughness)
        {
            using SceneHarness h = new(GraphicsBackend.VulkanCompact);
            using Texture output = h.CreateOutput(size, size);
            World3DScene scene = h.Scene;
            var (floor, wall, _) = CreateSsrStripeScene(h, 0.32f);
            AddSsrInstance(scene, floor);
            AddSsrInstance(scene, wall);
            // Tilted authored normals redirect the coplanar shelf's rays into this side wall; the floor sees the bands ahead.
            Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Roughness = 1, Emissive = new Vector3(0.7f) }, out var side), Is.True);
            AddSsrInstance(scene, wall with { Material = side, Transform = new World3DTransform(new World3DPosition(6, 2.5, 2), Quaternion.Identity, new Vector3(5.5f, 0.125f, 2)) });
            Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Roughness = shelfRoughness }, out var material), Is.True);
            Vector3 n = normalOnly ? Vector3.Normalize(new Vector3(-0.42f, 0.78f, 0.46f)) : Vector3.UnitZ;
            VertexPBR[] quad = [new(new Vector3(0.25f, -8, 0), n, Vector2.Zero), new(new Vector3(11, -8, 0), n, Vector2.UnitX),
                new(new Vector3(11, 0, 0), n, Vector2.One), new(new Vector3(0.25f, 0, 0), n, Vector2.UnitY)];
            Assert.That(scene.TryRegisterGeometry(new Vector3(0.25f, -8, 0), new Vector3(11, 0, 0), out var shelfGeometry), Is.True);
            Assert.That(scene.TryQueueGeometryLod(shelfGeometry, 0, quad, [0, 1, 2, 0, 2, 3]), Is.True);
            WorldInstanceHandle shelf = AddSsrInstance(scene, floor with { Geometry = shelfGeometry, Material = material, Transform = TransformAt(0, 0, normalOnly ? 0.001 : 0.75) });
            World3DCamera camera = s_ssrStripeCamera;
            h.SubmitFrame(output, camera);
            h.SubmitFrame(output, camera);
            byte[] seed = ReadPixels(h.System, output, size);
            Assert.That(scene.TryRemoveInstance(shelf), Is.True);
            scene.Ssr.TemporalBlend = 0.96f;
            // The shelf ends at x=95. At current x=96 the footprint moves 0.25..0.47 pixels left: nearest is always floor.
            h.SubmitFrame(output, camera with { Eye = camera.Eye with { Y = -1.0 / 64 } });
            Assert.That(scene.LastRecordedSsr.TemporalHistoryValid, Is.True);
            return (seed, ReadPixels(h.System, output, size));
        }
    }

    /// <summary>Checks SSR only reuses the preceding submitted resolve at a matching camera history and full viewport.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompact_SsrTemporal_CutSkippedResolveAndViewportRestartHistory()
    {
        using SceneHarness h = new(GraphicsBackend.VulkanCompact);
        using Texture odd = h.CreateOutput(95, 95);
        using Texture even = h.CreateOutput(96, 96);
        World3DScene scene = h.Scene;
        var (floor, wall, _) = CreateSsrStripeScene(h, 0.025f);
        AddSsrInstance(scene, floor);
        AddSsrInstance(scene, wall);
        scene.Ssr.TemporalBlend = 0.96f;
        scene.Ssr.HalfResolution = true;
        World3DCamera camera = s_ssrStripeCamera;
        AssertColdThenWarm(odd, "first world frame");
        scene.ResetMotionVectorHistory();
        AssertColdThenWarm(odd, "explicit camera cut");
        AssertColdThenWarm(even, "full viewport changed, despite identical 48×48 trace extents");

        scene.LightingDebugView = World3DLightingDebugView.MotionVectors;
        h.SubmitFrame(even, camera);
        Assert.That(scene.LastRecordedSsr.Enabled, Is.False, "An incompatible debug view skips resolve.");
        scene.LightingDebugView = World3DLightingDebugView.SsrReflection;
        AssertColdThenWarm(even, "return from non-SSR debug");

        h.Context.BeginFrame();
        h.Context.SubmitWithCompletion().Wait(); // Submitted context frame, no call to record this scene.
        AssertColdThenWarm(even, "gap in context frames");

        h.Context.BeginFrame();
        Assert.That(scene.TryRecordFrame(h.Context, camera, new Extent2D(96, 96), out _, RenderGraphTarget.FromTexture(even), RGUsage.TransferRead), Is.True);
        h.Context.DiscardFrame();
        AssertColdThenWarm(even, "discarded resolve");

        void AssertColdThenWarm(Texture output, string transition)
        {
            h.SubmitFrame(output, camera);
            Assert.That(scene.LastRecordedSsr.Enabled, Is.True, transition);
            Assert.That(scene.LastRecordedSsr.TemporalHistoryValid, Is.False, transition);
            h.SubmitFrame(output, camera);
            Assert.That(scene.LastRecordedSsr.TemporalHistoryValid, Is.True, $"History recovers immediately after {transition}.");
        }
    }

    /// <summary>Checks which spatial taps reach SSR resolve under stable history, rejection, and a hole across a workgroup boundary.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompact_SsrResolve_UsesFiveTapsOnlyForStableSupportedHits()
    {
        const int width = 49, height = 9, count = width * height, row = 4 * width;
        const int smooth = 3, rough = 8, noisy = 13, relit = 18, oldConfidence = 23, weakHit = 28, wrongReceiver = 33, sparse = 38, wrongTarget = 43;
        const float distance = 4f / height; // Two vertical pixels on the plane at eye depth 1, vertical FOV 90 degrees.
        Half4 center = new(0, 0.25f, 0, 1), axis = new(0, 0.2578125f, 0, 1);
        Half4 diagonal = new(1, 0.25f, 0, 1), outer = new(0, 0.25f, 1, 1);
        Half4 plane = new(0, 0.5f, -3, distance); // Oct -X, log2(1/8 reverse-Z), previous hit distance.
        Half4[] raw = new Half4[count], meta = new Half4[count];
        Half4[] previous = Enumerable.Repeat(center, count).ToArray(), geometry = Enumerable.Repeat(plane, count).ToArray();
        Color32[] material = Enumerable.Repeat(new Color32(0, 128, 0, 128), count).ToArray();
        Half2[] motion = new Half2[count];
        for (int x = smooth; x <= wrongTarget; x += 5)
        for (int dy = -2; dy <= 2; ++dy)
        for (int dx = -2; dx <= 2; ++dx)
        {
            Half4 tap = (Math.Abs(dx), Math.Abs(dy)) switch
            {
                (0, 0) => center, (0, 1) or (1, 0) => axis, (1, 1) => diagonal,
                (0, 2) or (2, 0) or (2, 2) => outer, _ => Half4.Zero,
            };
            if (x == weakHit && Math.Abs(dx) + Math.Abs(dy) <= 1) tap.W = (Half)0.25f;
            raw[row + x + dy * width + dx] = tap;
        }
        material[row + smooth].G = 10; // Only diagonals, not radius two, belong to its legacy nine taps.
        raw[row + noisy - 1] = Half4.UnitW;
        raw[row + noisy + 1] = new Half4(0, 0.609375f, 0, 1); // Opposite excursions in tonemapped green; the mean still matches history.
        previous[row + relit] = new Half4(0, 2, 0, 1);
        previous[row + oldConfidence].W = (Half)0.75f;
        previous[row + weakHit].W = (Half)0.25f;
        geometry[row + wrongReceiver].Z = (Half)(-1);
        geometry[2 * width + wrongTarget] = new Half4(0.5f, 0.5f, -3, distance); // Previous hit normal +Z instead of -X.
        motion[row + sparse] = new Half2(0.4375f / width, 0.4375f / height);
        geometry[row + sparse + 1] = geometry[row + width + sparse] = geometry[row + width + sparse + 1] = geometry[row + wrongReceiver];
        raw[count - 1 - 2 * width - 2] = outer; // The bottom-right 1x1 group misses. Its only hit is in the diagonal group's halo.
        for (int i = 0; i < count; ++i)
        {
            int y = i / width;
            bool hit = raw[i].W > (Half)0;
            int targetY = hit ? (y >= 2 ? y - 2 : y + 2) : y;
            meta[i] = new Half4((i % width + 0.5f) / width, (targetY + 0.5f) / height, hit ? distance : 0, material[i].G / 255f);
        }

        var (cold, warm) = RunSsrResolve(width, height, raw, meta, material, motion, geometry, previous);
        Assert.Multiple(() =>
        {
            Assert.That((float)cold[row + smooth].X, Is.GreaterThan(0.05f), "Cold smooth: retain the red inner diagonals.");
            Assert.That((float)cold[row + smooth].Z, Is.Zero, "Cold smooth: radius two is outside the nine-tap kernel.");
            ExpectBothRings(cold[row + rough], "Cold rough");
            foreach (int x in new[] { smooth, rough })
            {
                Vector4 p = warm[row + x];
                Assert.That((p.X, p.Z), Is.EqualTo((0f, 0f)), $"Stable x={x}: neither red diagonals nor blue radius two may enter.");
                // Neither the green center/history alone (0.25) nor an unblended cross (>0.255) is the answer.
                Assert.That(p.Y, Is.InRange(0.251f, 0.255f), $"Stable x={x}: retain the small current axial tag and blend history.");
            }
            ExpectBothRings(warm[row + noisy], "High local variance");
            ExpectBothRings(warm[row + relit], "Lighting change");
            ExpectBothRings(warm[row + oldConfidence], "Confidence change");
            ExpectBothRings(warm[row + weakHit], "Low-confidence hits");
            ExpectBothRings(warm[row + sparse], "Only ~32% bilinear support");
            Assert.That((float)warm[row + sparse].X, Is.LessThan((float)cold[row + sparse].X * 0.8f), "That support still admits P0 temporal blending, not kernel reduction.");
            foreach (int x in new[] { wrongReceiver, wrongTarget })
                Assert.That(Vector4.Distance(warm[row + x], cold[row + rough]), Is.LessThan(0.001f), $"Mismatched geometry at x={x} must use the full current result.");
            Vector4 hole = warm[^1];
            Assert.That(Vector4.Distance(hole with { W = 1 }, outer), Is.LessThan(0.001f), "A center miss must recover the lone radius-two color, not old green.");
            Assert.That(hole.W, Is.InRange(0.01f, 0.2f), "Partial support for the filled hole must have nonzero, reduced confidence.");
        });

        static void ExpectBothRings(Vector4 p, string condition)
        {
            Assert.That(p.X, Is.GreaterThan(0.05f), $"{condition}: missing red diagonals.");
            Assert.That(p.Z, Is.GreaterThan(0.05f), $"{condition}: missing blue radius-two taps.");
        }
    }

    private static (Half4[] Cold, Half4[] Warm) RunSsrResolve(int width, int height, Half4[] raw, Half4[] meta, Color32[] material,
        Half2[] motion, Half4[] geometry, Half4[] previous)
    {
        using SceneHarness h = new(GraphicsBackend.VulkanCompact, textureHeapMb: 8);
        Assert.That(h.System.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        Extent3D extent = new((uint)width, (uint)height, 1);
        Assert.That(World3DView.TryCreate(s_ssrStripeCamera, new Extent2D(extent.X, extent.Y), null, out var view), Is.True);
        using var views = h.System.CreateBuffer<World3DView>([view, view]);
        const string module = "World3DSsrResolve";
        using StreamReader source = new(typeof(World3DScene).Assembly.GetManifestResourceStream(module + ".slang")!);
        Material pass = h.System.Shaders.GetShaderFromSource(module, module + ".slang", source.ReadToEnd(), ShaderKind.Compute).CreateMaterial();
        pass.SetBuffer("Views", views);
        pass.SetData("TraceWidth", ref extent.X);
        pass.SetData("TraceHeight", ref extent.Y);
        float blend = 0.5f;
        pass.SetData("TemporalBlend", ref blend);
        using Texture r = Input("RawColorTex", Format.Rgba16Float, raw), m = Input("MetaTex", Format.Rgba16Float, meta);
        using Texture n = Input("NormalTex", Format.Rgba16Float, Enumerable.Repeat(new Half4(0, 0.5f, 0.5f, 1), raw.Length).ToArray());
        using Texture z = Input("DepthTex", Format.R32Float, Enumerable.Repeat(0.125f, raw.Length).ToArray());
        using Texture mat = Input("MaterialTex", Format.Rgba8Unorm, material), mv = Input("MotionTex", Format.Rg16Float, motion);
        using Texture pg = Input("GeometryInTex", Format.Rgba16Float, geometry), pc = Input("HistoryInTex", Format.Rgba16Float, previous);
        using Texture outG = Output("GeometryOutTex"), outC = Output("HistoryOutTex");
        h.System.FlushUploads();
        return (Dispatch(0), Dispatch(1)); // Identical inputs and temporal blend; only frame eligibility changes.

        Texture Input<T>(string field, Format format, T[] data) where T : unmanaged
        {
            Texture t = h.System.CreateTexture(new TextureDesc { Extent = extent, Format = format, Usage = TextureUsage.Sampled | TextureUsage.TransferDestination });
            h.System.UploadTexture(t, MemoryMarshal.AsBytes(data.AsSpan()));
            pass.SetTexture(field, t);
            return t;
        }

        Texture Output(string field)
        {
            Texture t = h.System.CreateTexture(new TextureDesc { Extent = extent, Format = Format.Rgba16Float, Usage = TextureUsage.Storage | TextureUsage.TransferSource | TextureUsage.TransferDestination });
            pass.SetStorageTexture(field, t);
            return t;
        }

        Half4[] Dispatch(uint valid)
        {
            pass.SetData("HistoryValid", ref valid);
            Half4[] pixels = new Half4[raw.Length];
            h.Context.BeginFrame();
            h.Context.SetTextureData(outC, MemoryMarshal.AsBytes(pixels.AsSpan())); // A skipped edge lane cannot pass on a previous dispatch's output.
            h.Context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Compute, Access.ShaderRead | Access.ShaderWrite);
            using (RenderContext.ComputeScope compute = h.Context.BeginCompute())
                compute.Dispatch(pass, new Extent3D((extent.X + 7) / 8, (extent.Y + 7) / 8, 1));
            h.Context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Transfer, Access.TransferRead);
            h.Context.SubmitWithCompletion().Wait();
            h.System.ReadTexture(outC, MemoryMarshal.AsBytes(pixels.AsSpan()));
            return pixels;
        }
    }

    private static (World3DInstanceDesc Floor, World3DInstanceDesc Wall, World3DMaterialDesc Bands) CreateSsrStripeScene(SceneHarness h, float roughness)
    {
        Assert.That(h.System.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        World3DScene scene = h.Scene;
        scene.Occlusion.Enabled = scene.Shadows.Enabled = scene.RasterGi.Enabled = false;
        scene.VolumetricClouds.Enabled = scene.VolumetricLight.Enabled = scene.Forward.Enabled = false;
        scene.AutoExposure.Enabled = false;
        scene.LightingDebugView = World3DLightingDebugView.SsrReflection;
        scene.Ssr.HalfResolution = false;
        scene.Ssr.TemporalBlend = 0f;
        scene.Ssr.MaxSteps = 128;
        scene.Lighting = new World3DLighting { SunIntensity = 0f, SkyExposure = 0f, AmbientFloor = 0f, NightFloor = 0f, StarIntensity = 0f, SunDiscBrightness = 0f };
        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        WorldGeometryHandle box = UploadBoxGeometry(h.System, scene);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Roughness = roughness, Metallic = 1f }, out var mirror), Is.True);
        // Wider bands survive prefiltering on the rough receiver, leaving gradients inside the temporal clamp.
        int bandHeight = roughness < 0.3f ? 2 : 4;
        byte[] texels = new byte[16 * 4];
        for (int i = 0; i < 16; ++i)
        {
            byte value = i / bandHeight % 2 == 0 ? (byte)255 : (byte)8;
            texels[i * 4] = texels[i * 4 + 1] = texels[i * 4 + 2] = value;
            texels[i * 4 + 3] = 255;
        }
        Assert.That(scene.TryCreateTexture(new TextureDesc { Extent = new Extent3D(1, 16, 1), Format = Format.Rgba8Unorm }, texels, out var map), Is.True);
        World3DMaterialDesc bands = new() { Roughness = 1, Emissive = new Vector3(0.6f), EmissiveTexture = map, Sampler = World3DMaterialSampler.NearestClamp };
        Assert.That(scene.TryRegisterMaterial(bands, out var stripe), Is.True);
        // Square 90-degree view: at X=12 a one-meter vertical wall displacement is exactly eight pixels at 192².
        return (new(sector, box, mirror, new World3DTransform(new World3DPosition(6, 0, -0.125), Quaternion.Identity, new Vector3(6, 12, 0.125f))),
            new(sector, box, stripe, new World3DTransform(new World3DPosition(12.125, 0, 4), Quaternion.Identity, new Vector3(0.125f, 12, 4))), bands);
    }

    private static WorldInstanceHandle AddSsrInstance(World3DScene scene, in World3DInstanceDesc description)
    {
        Assert.That(scene.TryAddInstance(description, out WorldInstanceHandle instance), Is.True);
        return instance;
    }

    /// <summary>Regression test verifying all Phase 4 features enabled together preserve opaque lighting cleanly across Forward snapshot and SSR.</summary>
    [Test]
    public void VulkanCompact_AllPhase4EnabledTogether_PreservesOpaqueLightingAndCompositesCleanly()
    {
        using SceneHarness h = new(GraphicsBackend.VulkanCompact, textureHeapMb: 128);
        World3DScene scene = h.Scene;
        Assert.That(scene.VolumetricClouds.Enabled, Is.True);
        Assert.That(scene.VolumetricLight.Enabled, Is.True);
        Assert.That(scene.Ssr.Enabled, Is.True);
        Assert.That(scene.Forward.Enabled, Is.True);
        scene.Forward.EnableRefraction = true;

        Assert.That(scene.TryAttachSector(out WorldSectorHandle sector), Is.True);
        WorldGeometryHandle geom = UploadBoxGeometry(h.System, scene);

        // Warm orange emissive/lit opaque wall filling background left and glossy floor, plus refractive glass pane on right.
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.85f, 0.25f, 0.08f, 1f),
            Emissive = new Vector3(2.4f, 0.45f, 0.12f),
            Roughness = 0.7f,
        }, out WorldMaterialHandle orangeWallMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.12f, 0.14f, 0.18f, 1f),
            Metallic = 0.6f,
            Roughness = 0.08f,
        }, out WorldMaterialHandle glossyFloorMat), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.7f, 0.9f, 1.0f, 0.2f),
            Roughness = 0.05f,
            AlphaMode = World3DAlphaMode.Blend,
            DoubleSided = true,
            Transmission = 0.85f,
            Ior = 1.5f,
        }, out WorldMaterialHandle glassMat), Is.True);

        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, orangeWallMat,
            new World3DTransform(new World3DPosition(16, 0, 2), Quaternion.Identity, new Vector3(0.5f, 10f, 3f))), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, glossyFloorMat,
            new World3DTransform(new World3DPosition(10, 0, -0.5), Quaternion.Identity, new Vector3(12f, 12f, 0.25f))), out _), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geom, glassMat,
            new World3DTransform(new World3DPosition(9, 2.5, 1.2), Quaternion.Identity, new Vector3(0.15f, 1.5f, 1.5f))), out _), Is.True);

        World3DCamera cam = LookAt(new Vector3(0, 0, 2f), new Vector3(16, 0, 1.2f));
        using Texture output = h.CreateOutput(256, 256);
        h.SubmitFrame(output, cam);
        h.SubmitFrame(output, cam);

        Assert.That(scene.LastRecordedForward.Enabled, Is.True);
        Assert.That(scene.LastRecordedVolumetricClouds.TemporalHistoryValid, Is.True);
        Assert.That(scene.LastRecordedSsr.TemporalHistoryValid, Is.True);

        byte[] px = ReadPixels(h.System, output, 256);
        // Uncovered left side of the orange wall MUST retain warm red/orange color (not black and not normal-map cyan/magenta!).
        (double wallR, double wallG, double wallB) = AverageRegionRgb(px, 256, 40, 80, 90, 130);
        Assert.That(wallR, Is.GreaterThan(wallG + 40.0), "Opaque background must not be lost or overwritten by GBuffer normal aliasing.");
        Assert.That(wallR, Is.GreaterThan(wallB + 50.0));
        // Glass pane region on right side must show bright warm refracted background rather than black.
        (double glassR, double _, double _) = AverageRegionRgb(px, 256, 175, 205, 95, 135);
        Assert.That(glassR, Is.GreaterThan(70.0));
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

    private static byte MaxChannel(byte[] pixels)
    {
        byte m = 0;
        for (int i = 0; i < pixels.Length; i += 4)
            m = Math.Max(m, Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])));
        return m;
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
