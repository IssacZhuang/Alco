using System.Reflection;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>
/// Compiles the embedded Alco.World3D shader inventory and composed ISurface variants across Spirv, SpirvCompact, Dxil, and MetalSource.
/// </summary>
[Category("NoGPU")]
[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class ValidateShader
{
    private const int ExpectedEmbeddedShaderCount = 77;
    private const uint SpirvCapabilityRayQueryKhr = 4472u;

    private static readonly string[] s_libraryModules =
    [
        "World3DSceneData",
        "World3DSurface",
        "World3DPbrStandard",
        "World3DAtmosphere",
        "World3DOcclusionCommon",
        "World3DScreenTrace",
        "World3DShadowSample",
        "World3DLightClusterCommon",
        "World3DPointShadowSample",
        "World3DGiCommon",
        "World3DVoxelCommon",
        "World3DCloudCommon",
    ];

    private static readonly string[] s_tracerLibraryModules =
    [
        "World3DTracerCommon",
    ];

    private static readonly (string Module, uint RootBytes)[] s_tracerComputeKernels =
    [
        ("World3DRtSunShadow", 112u),
        ("World3DVolumetricLightMarchTracer", 112u),
        ("World3DTracerGiBvhFallback", 152u),
        ("World3DTracerRadCacheUpdate", 48u),
        ("World3DTracerGiRestir", 128u),
    ];

    private static readonly (string Module, uint RootBytes)[] s_computeKernels =
    [
        // Deferred & Geometry
        ("World3DCullSelect", 100u),
        ("World3DBuildArgs", 72u),
        ("World3DDeferredLighting", 208u),
        // Clustered Local Lights
        ("World3DLightClusterClear", 24u),
        ("World3DLightClusterBin", 88u),
        ("World3DLightClusterRefine", 128u),
        // Occlusion & Shadows
        ("World3DHiZBuild", 32u),
        ("World3DOcclusionPrepare", 64u),
        ("World3DOcclusionRetest", 60u),
        ("World3DShadowMinMaxReduce", 24u),
        ("World3DShadowMinMaxDilate", 24u),
        ("World3DFarHeightBuild", 48u),
        ("World3DPointShadowCull", 72u),
        // SharedGI
        ("World3DGiBlueNoise", 16u),
        ("World3DGiBounceMip", 32u),
        ("World3DGiTrace", 104u),
        ("World3DGiBinRays", 64u),
        ("World3DGiResolve", 64u),
        ("World3DGiDemosaic", 100u),
        ("World3DGiUpsample", 104u),
        ("World3DGiAtrous", 52u),
        ("World3DBentCones", 56u),
        // RasterGI
        ("World3DVoxelInit", 80u),
        ("World3DVoxelPageManage", 16u),
        ("World3DVoxelCullInstances", 96u),
        ("World3DVoxelPrepareArgs", 96u),
        ("World3DVoxelExpandChunks", 32u),
        ("World3DVoxelClear", 44u),
        ("World3DVoxelInject", 72u),
        ("World3DVoxelMip", 24u),
        ("World3DVoxelMipChain", 32u),
        ("World3DVoxelPropagate", 96u),
        ("World3DRasterGiVoxelFallback", 136u),
        ("World3DRasterGiResolve", 88u),
        // Volumetric Clouds & Light
        ("World3DCloudNoise", 20u),
        ("World3DCloudShadow", 36u),
        ("World3DCloudMarch", 40u),
        ("World3DCloudTemporal", 48u),
        ("World3DCloudComposite", 48u),
        ("World3DVolumetricLightMarch", 112u),
        ("World3DVolumetricLightComposite", 40u),
        // Forward Sorting
        ("World3DForwardCullKey", 64u),
        ("World3DForwardSort", 32u),
        ("World3DForwardEmitArgs", 40u),
        ("World3DForwardSnapshot", 24u),
        // SSR
        ("World3DSsrBlueNoise", 20u),
        ("World3DSsrColorMip", 32u),
        ("World3DSsrTrace", 96u),
        ("World3DSsrResolve", 64u),
        ("World3DSsrComposite", 88u),
        // Tracer (non-RayQuery kernels that compile on all targets)
        ("World3DNormalCone", 48u),
        ("World3DRtSunShadowDenoise", 88u),
        ("World3DTracerRadianceCache", 64u),
    ];

    /// <summary>Verifies that every embedded shader is in the validation inventory without duplicates.</summary>
    [Test]
    public void EmbeddedShaderManifest_MatchesExpectedSet()
    {
        Assembly assembly = typeof(World3DScene).Assembly;
        string[] resources = assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".slang", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.That(resources.Length, Is.EqualTo(ExpectedEmbeddedShaderCount));
        Assert.That(resources.Distinct(StringComparer.OrdinalIgnoreCase).Count(), Is.EqualTo(ExpectedEmbeddedShaderCount));

        HashSet<string> expected = new(StringComparer.Ordinal);
        expected.UnionWith(s_libraryModules);
        expected.UnionWith(s_tracerLibraryModules);
        foreach ((string kernel, _) in s_computeKernels)
            expected.Add(kernel);
        foreach ((string kernel, _) in s_tracerComputeKernels)
            expected.Add(kernel);
        expected.Add("World3DGBuffer");
        expected.Add("World3DShadowDepth");
        expected.Add("World3DRsm");
        expected.Add("World3DVoxelVoxelize");
        expected.Add("World3DForward");
        expected.Add("World3DForwardTracer");

        Assert.That(expected.Count, Is.EqualTo(ExpectedEmbeddedShaderCount));
        foreach (string resource in resources)
        {
            string stem = resource[..^".slang".Length];
            Assert.That(expected.Contains(stem), Is.True, $"Embedded shader '{resource}' is missing from ValidateShader inventory.");
        }
    }

    /// <summary>Compiles every World3D module, reflected ABI struct, compute kernel, and composed template on each target.</summary>
    [TestCase(ShaderTarget.Spirv)]
    [TestCase(ShaderTarget.SpirvCompact)]
    [TestCase(ShaderTarget.Dxil)]
    [TestCase(ShaderTarget.MetalSource)]
    public void ValidateAllModulesAndComposedSurfaces(ShaderTarget target)
    {
        if (!ShaderCompiler.IsTargetSupported(target))
            Assert.Ignore($"The bundled shader compiler cannot emit {target} on this host.");

        using ShaderCompiler compiler = new(target, World3DTestHost.CreateShaderOptions(searchPaths: []));
        MotionVectorUtility.RegisterShaderModule(compiler);
        RegisterAllWorld3DModules(compiler);

        string customSurfacePath = Path.Combine(TestContext.CurrentContext.TestDirectory,
            "Assets", "Shaders", "Materials", "ParameterizedSurface.slang");
        Assert.That(File.Exists(customSurfacePath), Is.True, $"Missing test surface shader '{customSurfacePath}'.");
        compiler.RegisterVirtualModule("ParameterizedSurface", "ParameterizedSurface.slang", File.ReadAllText(customSurfacePath));

        ValidateSharedStructReflection(compiler);

        foreach (string library in s_libraryModules)
        {
            ShaderModule module = compiler.LoadModule(library);
            Assert.That(module, Is.Not.Null, library);
        }

        foreach ((string kernel, uint rootBytes) in s_computeKernels)
        {
            if (kernel is "World3DGiTrace" or "World3DRasterGiVoxelFallback")
            {
                ValidateKernel(kernel, rootBytes, "false");
                ValidateKernel(kernel, rootBytes, "true");
                continue;
            }
            ValidateKernel(kernel, rootBytes);
        }

        void ValidateKernel(string kernel, uint rootBytes, string? collectWork = null)
        {
            ShaderCompileOptions? options = collectWork == null ? null : new() { SpecializationArgs = [collectWork] };
            CompiledShader compiled = compiler.Compile(kernel, ShaderPipelineKind.Compute, options);
            ShaderRootLayout root = compiled.Reflection.Root
                ?? throw new AssertionException($"Kernel '{kernel}' ({target}) did not reflect a [GPURoot].");
            Assert.That(root.SizeBytes, Is.EqualTo(rootBytes), $"{kernel} ({target}) root size");
            Assert.That(root.Fields, Is.Not.Empty, $"{kernel} ({target}) root fields");
            if (kernel == "World3DDeferredLighting")
            {
                AssertTextureId("GiDiffuse", 40);
                AssertTextureId("MotionVectors", 156);
                AssertScalar("GiFlags", 160, ShaderScalarType.UInt32);
                AssertTextureId("BounceSource", 176);
                AssertTextureId("DirectBase", 180);
                AssertTextureId("SsrtgiCoverage", 184);
                AssertTextureId("PreviousGiGeometry", 188);
                AssertTextureId("ReceiverOffsets", 192);
                AssertScalar("TraceFrameIndex", 196, ShaderScalarType.UInt32);
                AssertTextureId("BentCones", 200);
                AssertScalar("BentConeSpecOccScale", 204, ShaderScalarType.Float32);
                if (target is ShaderTarget.Spirv or ShaderTarget.SpirvCompact)
                    Assert.That(HasSpirvCapability(compiled.GetStage(ShaderStageKind.Compute).Code.Span, SpirvCapabilityRayQueryKhr),
                        Is.False, $"{kernel} ({target}) must not emit OpCapability RayQueryKHR.");
            }
            else if (kernel is "World3DVolumetricLightMarch" or "World3DTracerRadianceCache")
            {
                if (target is ShaderTarget.Spirv or ShaderTarget.SpirvCompact)
                    Assert.That(HasSpirvCapability(compiled.GetStage(ShaderStageKind.Compute).Code.Span, SpirvCapabilityRayQueryKhr),
                        Is.False, $"{kernel} ({target}) must not emit OpCapability RayQueryKHR.");
            }
            else if (kernel == "World3DGiTrace")
            {
                AssertBufferView("WorkCounters", 16);
                AssertBufferView("MissRequests", 24);
                AssertBufferView("MissResults", 32);
                AssertTextureId("BounceSource", 52);
                AssertTextureId("HiZ", 56);
                AssertTextureId("ReceiverOffsets", 60);
                AssertTextureId("PrevMomentsTex", 64);
                AssertTextureId("OutCoverage", 76);
                AssertTextureId("OutCellFlags", 80);
                AssertScalar("SsrtgiFlags", 84, ShaderScalarType.UInt32);
                AssertScalar("SsrtgiMaxDistance", 88, ShaderScalarType.Float32);
                AssertScalar("HiZMipCount", 92, ShaderScalarType.UInt32);
                AssertScalar("BounceMipCount", 96, ShaderScalarType.UInt32);
                AssertScalar("MaxRaysPerCell", 100, ShaderScalarType.UInt32);
                if (target is ShaderTarget.Spirv or ShaderTarget.SpirvCompact)
                    Assert.That(HasSpirvAtomicAdd(compiled.GetStage(ShaderStageKind.Compute).Code.Span), Is.EqualTo(collectWork == "true"),
                        $"{kernel} ({target}, collectWork={collectWork}): only the instrumented kernel may contain OpAtomicIAdd.");
            }
            else if (kernel == "World3DRasterGiVoxelFallback")
            {
                if (target is ShaderTarget.Spirv or ShaderTarget.SpirvCompact)
                    Assert.That(HasSpirvAtomicAdd(compiled.GetStage(ShaderStageKind.Compute).Code.Span), Is.EqualTo(collectWork == "true"),
                        $"{kernel} ({target}, collectWork={collectWork}): only the instrumented kernel may contain OpAtomicIAdd.");
            }
            else if (kernel == "World3DGiDemosaic")
            {
                AssertTextureId(nameof(SharedGiDemosaicRoot.OutDiffuseTex), 36);
                AssertTextureId(nameof(SharedGiDemosaicRoot.OutSpecularTex), 40);
                AssertTextureId(nameof(SharedGiDemosaicRoot.EmissiveTex), 76);
                AssertTextureId(nameof(SharedGiDemosaicRoot.OutNormalResponseTex), 80);
                AssertScalar(nameof(SharedGiDemosaicRoot.InterleavedDiffuse), 84, ShaderScalarType.UInt32);
                AssertTextureId(nameof(SharedGiDemosaicRoot.ReceiverOffsets), 88);
                AssertTextureId(nameof(SharedGiDemosaicRoot.PrevMomentsTex), 92);
                AssertTextureId(nameof(SharedGiDemosaicRoot.OutMomentsTex), 96);
            }
            else if (kernel == "World3DGiUpsample")
            {
                AssertTextureId(nameof(SharedGiUpsampleRoot.EmissiveTex), 44);
                AssertTextureId(nameof(SharedGiUpsampleRoot.NormalResponseTex), 48);
                AssertTextureId(nameof(SharedGiUpsampleRoot.MotionTex), 52);
                AssertTextureId(nameof(SharedGiUpsampleRoot.MaterialTex), 56);
                AssertTextureId(nameof(SharedGiUpsampleRoot.PrevHistoryDiffuseTex), 60);
                AssertTextureId(nameof(SharedGiUpsampleRoot.PrevHistorySpecularTex), 64);
                AssertTextureId(nameof(SharedGiUpsampleRoot.PrevGeometryTex), 68);
                AssertTextureId(nameof(SharedGiUpsampleRoot.OutGeometryTex), 72);
                AssertScalar(nameof(SharedGiUpsampleRoot.TemporalBlendAlpha), 76, ShaderScalarType.Float32);
                AssertBufferView(nameof(SharedGiUpsampleRoot.Views), 80);
                AssertScalar(nameof(SharedGiUpsampleRoot.InterleavedDiffuse), 88, ShaderScalarType.UInt32);
                AssertTextureId(nameof(SharedGiUpsampleRoot.ReceiverOffsets), 92);
                AssertTextureId(nameof(SharedGiUpsampleRoot.PrevMomentsTex), 96);
                AssertTextureId(nameof(SharedGiUpsampleRoot.OutMomentsTex), 100);
            }

            void AssertScalar(string name, uint offset, ShaderScalarType type)
            {
                ShaderFieldLayout field = root.Find(name) ?? throw new AssertionException($"{kernel} ({target}) missing {name}.");
                Assert.That((field.OffsetBytes, field.Type.ScalarType), Is.EqualTo((offset, type)), $"{kernel} ({target}) {name}");
            }

            void AssertTextureId(string name, uint offset)
            {
                ShaderFieldLayout field = root.Find(name) ?? throw new AssertionException($"{kernel} ({target}) missing {name}.");
                Assert.That((field.OffsetBytes, field.SizeBytes, field.Semantic), Is.EqualTo((offset, 4u, ShaderFieldSemantic.TextureId)),
                    $"{kernel} ({target}) {name} texture ID");
            }

            void AssertBufferView(string name, uint offset)
            {
                ShaderFieldLayout field = root.Find(name) ?? throw new AssertionException($"{kernel} ({target}) missing {name}.");
                Assert.That((field.OffsetBytes, field.SizeBytes, field.Semantic), Is.EqualTo((offset, 8u, ShaderFieldSemantic.BufferView)),
                    $"{kernel} ({target}) {name} buffer view");
            }
        }

        ReadOnlySpan<string> surfaces = ["World3DPbrStandard", "ParameterizedSurface"];
        ReadOnlySpan<string> alphaSpecs = ["false", "true"];
        (string Template, uint RootBytes)[] rasterTemplates =
        [
            ("World3DGBuffer", 64u),
            ("World3DShadowDepth", 40u),
            ("World3DRsm", 80u),
        ];

        foreach (string surface in surfaces)
        {
            foreach ((string template, uint rootBytes) in rasterTemplates)
            {
                foreach (string alphaTest in alphaSpecs)
                {
                    CompiledShader compiled = compiler.CompileComposed(template, surface, ShaderPipelineKind.Graphics,
                        new ShaderCompileOptions { SpecializationArgs = [alphaTest] });
                    ShaderRootLayout root = compiled.Reflection.Root
                        ?? throw new AssertionException($"{template}+{surface} ({target}) missing [GPURoot].");
                    Assert.That(root.SizeBytes, Is.EqualTo(rootBytes), $"{template}+{surface} ({target}, alphaTest={alphaTest})");
                }
            }

            CompiledShader voxelize = compiler.CompileComposed("World3DVoxelVoxelize", surface, ShaderPipelineKind.Compute);
            Assert.That(voxelize.Reflection.Root?.SizeBytes, Is.EqualTo(136u), $"World3DVoxelVoxelize+{surface} ({target})");

            CompiledShader forward = compiler.CompileComposed("World3DForward", surface, ShaderPipelineKind.Graphics);
            Assert.That(forward.Reflection.Root?.SizeBytes, Is.EqualTo(128u), $"World3DForward+{surface} ({target})");
            if (target is ShaderTarget.Spirv or ShaderTarget.SpirvCompact)
            {
                Assert.That(HasSpirvCapability(forward.GetStage(ShaderStageKind.Vertex).Code.Span, SpirvCapabilityRayQueryKhr),
                    Is.False, $"World3DForward+{surface} VS ({target}) must not emit OpCapability RayQueryKHR.");
                Assert.That(HasSpirvCapability(forward.GetStage(ShaderStageKind.Pixel).Code.Span, SpirvCapabilityRayQueryKhr),
                    Is.False, $"World3DForward+{surface} PS ({target}) must not emit OpCapability RayQueryKHR.");
            }
        }

        if (target == ShaderTarget.SpirvCompact)
            return;

        foreach (string tracerLib in s_tracerLibraryModules)
        {
            ShaderModule module = compiler.LoadModule(tracerLib);
            Assert.That(module, Is.Not.Null, tracerLib);
        }

        foreach ((string kernel, uint rootBytes) in s_tracerComputeKernels)
        {
            if (kernel == "World3DTracerGiBvhFallback")
            {
                foreach (string collectWork in new[] { "false", "true" })
                {
                    CompiledShader variant = compiler.Compile(kernel, ShaderPipelineKind.Compute,
                        new ShaderCompileOptions { SpecializationArgs = [collectWork] });
                    ShaderRootLayout variantRoot = variant.Reflection.Root
                        ?? throw new AssertionException($"Tracer kernel '{kernel}' ({target}, collectWork={collectWork}) did not reflect a [GPURoot].");
                    Assert.That(variantRoot.SizeBytes, Is.EqualTo(rootBytes), $"{kernel} ({target}, collectWork={collectWork}) root size");
                    Assert.That(variantRoot.Fields, Is.Not.Empty, $"{kernel} ({target}, collectWork={collectWork}) root fields");
                    if (target == ShaderTarget.Spirv)
                    {
                        ReadOnlySpan<byte> code = variant.GetStage(ShaderStageKind.Compute).Code.Span;
                        Assert.That(HasSpirvCapability(code, SpirvCapabilityRayQueryKhr), Is.True,
                            $"{kernel} ({target}, collectWork={collectWork}) must emit OpCapability RayQueryKHR.");
                    }
                }
                continue;
            }

            CompiledShader compiled = compiler.Compile(kernel, ShaderPipelineKind.Compute);
            ShaderRootLayout root = compiled.Reflection.Root
                ?? throw new AssertionException($"Tracer kernel '{kernel}' ({target}) did not reflect a [GPURoot].");
            Assert.That(root.SizeBytes, Is.EqualTo(rootBytes), $"{kernel} ({target}) root size");
            Assert.That(root.Fields, Is.Not.Empty, $"{kernel} ({target}) root fields");
            if (target == ShaderTarget.Spirv)
            {
                ReadOnlySpan<byte> code = compiled.GetStage(ShaderStageKind.Compute).Code.Span;
                Assert.That(HasSpirvCapability(code, SpirvCapabilityRayQueryKhr), Is.True,
                    $"{kernel} ({target}) must emit OpCapability RayQueryKHR ({SpirvCapabilityRayQueryKhr}). Found capabilities: [{string.Join(", ", ListSpirvCapabilities(code))}]");
            }
        }

        foreach (string surface in surfaces)
        {
            CompiledShader forwardTracer = compiler.CompileComposed("World3DForwardTracer", surface, ShaderPipelineKind.Graphics);
            Assert.That(forwardTracer.Reflection.Root?.SizeBytes, Is.EqualTo(128u), $"World3DForwardTracer+{surface} ({target})");
            if (target == ShaderTarget.Spirv)
            {
                Assert.That(HasSpirvCapability(forwardTracer.GetStage(ShaderStageKind.Pixel).Code.Span, SpirvCapabilityRayQueryKhr),
                    Is.True, $"World3DForwardTracer+{surface} PS ({target}) must emit OpCapability RayQueryKHR.");
            }
        }
    }

    private static List<uint> ListSpirvCapabilities(ReadOnlySpan<byte> code)
    {
        const int headerWords = 5;
        const uint opCapability = 17u;
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(code);
        List<uint> caps = [];
        for (int i = headerWords; i < words.Length;)
        {
            uint instruction = words[i];
            int wordCount = (int)(instruction >> 16);
            if (wordCount == 0 || wordCount > words.Length - i)
                break;
            if ((instruction & 0xffffu) == opCapability && wordCount >= 2)
                caps.Add(words[i + 1]);
            i += wordCount;
        }
        return caps;
    }

    private static bool HasSpirvCapability(ReadOnlySpan<byte> code, uint capability)
    {
        const int headerWords = 5;
        const uint opCapability = 17u;
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(code);
        Assert.That(code.Length % sizeof(uint), Is.Zero);
        Assert.That(words.Length, Is.GreaterThanOrEqualTo(headerWords));
        Assert.That(words[0], Is.EqualTo(0x0723_0203u));
        for (int i = headerWords; i < words.Length;)
        {
            uint instruction = words[i];
            int wordCount = (int)(instruction >> 16);
            if (wordCount == 0 || wordCount > words.Length - i)
                throw new AssertionException($"Invalid SPIR-V instruction length at word {i}.");
            if ((instruction & 0xffffu) == opCapability && wordCount >= 2 && words[i + 1] == capability)
                return true;
            i += wordCount;
        }
        return false;
    }

    private static bool HasSpirvAtomicAdd(ReadOnlySpan<byte> code)
    {
        const int headerWords = 5;
        const uint opAtomicIAdd = 234;
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(code);
        Assert.That(code.Length % sizeof(uint), Is.Zero);
        Assert.That(words.Length, Is.GreaterThanOrEqualTo(headerWords));
        Assert.That(words[0], Is.EqualTo(0x0723_0203u));
        for (int i = headerWords; i < words.Length;)
        {
            uint instruction = words[i];
            int wordCount = (int)(instruction >> 16);
            if (wordCount == 0 || wordCount > words.Length - i)
                throw new AssertionException($"Invalid SPIR-V instruction length at word {i}.");
            if ((instruction & 0xffffu) == opAtomicIAdd)
                return true;
            i += wordCount;
        }
        return false;
    }

    private static void RegisterAllWorld3DModules(ShaderCompiler compiler)
    {
        Assembly assembly = typeof(World3DScene).Assembly;
        foreach (string resource in assembly.GetManifestResourceNames())
        {
            if (!resource.EndsWith(".slang", StringComparison.OrdinalIgnoreCase))
                continue;
            string moduleName = resource[..^".slang".Length];
            using Stream stream = assembly.GetManifestResourceStream(resource)!;
            using StreamReader reader = new(stream);
            compiler.RegisterVirtualModule(moduleName, resource, reader.ReadToEnd());
        }
    }

    private static void ValidateSharedStructReflection(ShaderCompiler compiler)
    {
        IReadOnlyList<ShaderTypeLayout> sceneTypes = compiler.LoadModule("World3DSceneData").GetTypes();
        AssertStruct(sceneTypes, "World3DInstanceSpatialGpu", 112u, "ObjectToCell", rowMajor: true);
        AssertStruct(sceneTypes, "World3DView", 192u, "CameraVP", rowMajor: true);
        AssertStruct(sceneTypes, "World3DCullViewGpu", 128u, "ViewProj", rowMajor: true);
        AssertStruct(sceneTypes, "World3DOccludedCandidate", 8u);
        AssertStruct(sceneTypes, "World3DPointLightGpu", 48u);
        AssertStruct(sceneTypes, "World3DLocalLightGpu", 64u);
        AssertStruct(sceneTypes, "World3DInstanceGpu", 128u);
        AssertStruct(sceneTypes, "World3DMaterialGpu", 64u);
        AssertStruct(sceneTypes, "World3DGeometryLodGpu", 64u);
        AssertStruct(sceneTypes, "World3DVertexGpu", 48u);

        IReadOnlyList<ShaderTypeLayout> shadowTypes = compiler.LoadModule("World3DShadowSample").GetTypes();
        AssertStruct(shadowTypes, "World3DShadowFrameGpu", 672u);

        IReadOnlyList<ShaderTypeLayout> clusterTypes = compiler.LoadModule("World3DLightClusterCommon").GetTypes();
        AssertStruct(clusterTypes, "World3DLightClusterGridGpu", 24u);
        AssertStruct(clusterTypes, "World3DLightClusterFrameGpu", 48u);
        AssertStruct(clusterTypes, "World3DLocalLightingFrameGpu", 72u);
        AssertStruct(clusterTypes, "World3DLightClusterCandidateGpu", 8u);
        AssertStruct(clusterTypes, "World3DClusterLightGpu", 48u);
        AssertStruct(clusterTypes, "World3DLightClusterCountersGpu", 16u);

        IReadOnlyList<ShaderTypeLayout> pointShadowTypes = compiler.LoadModule("World3DPointShadowSample").GetTypes();
        AssertStruct(pointShadowTypes, "World3DPointShadowFrameGpu", 24u);
        AssertStruct(pointShadowTypes, "World3DPointShadowPageGpu", 48u);

        IReadOnlyList<ShaderTypeLayout> pointShadowCullTypes = compiler.LoadModule("World3DPointShadowCull").GetTypes();
        AssertStruct(pointShadowCullTypes, "PointShadowCandidateGpu", 8u);
        AssertStruct(pointShadowCullTypes, "PointShadowBatchGpu", 16u);

        IReadOnlyList<ShaderTypeLayout> giTypes = compiler.LoadModule("World3DGiCommon").GetTypes();
        AssertStruct(giTypes, "World3DSharedGiFrameGpu", 64u);

        IReadOnlyList<ShaderTypeLayout> radCacheTypes = compiler.LoadModule("World3DTracerRadianceCache").GetTypes();
        AssertStruct(radCacheTypes, "World3DTracerGiFrameGpu", 112u);
        AssertStruct(radCacheTypes, "World3DTracerRadCacheProbeGpu", 32u);
        AssertStruct(radCacheTypes, "World3DTracerGiReservoirGpu", 32u);
        AssertStruct(radCacheTypes, "World3DTracerRadianceCacheCountersGpu", 32u);

        IReadOnlyList<ShaderTypeLayout> voxelTypes = compiler.LoadModule("World3DVoxelCommon").GetTypes();
        AssertStruct(voxelTypes, "World3DVoxelCascadeGpu", 32u);
        AssertStruct(voxelTypes, "World3DVoxelEvictBoxGpu", 32u);
        AssertStruct(voxelTypes, "World3DVoxelCandidateGpu", 16u);
        AssertStruct(voxelTypes, "World3DVoxelChunkGpu", 8u);
        AssertStruct(voxelTypes, "World3DVoxelCountersGpu", 40u);
        AssertStruct(voxelTypes, "World3DVoxelFrameGpu", 496u);

        IReadOnlyList<ShaderTypeLayout> cloudTypes = compiler.LoadModule("World3DCloudCommon").GetTypes();
        AssertStruct(cloudTypes, "World3DCloudFrameGpu", 176u);
    }

    private static void AssertStruct(IReadOnlyList<ShaderTypeLayout> types, string name, uint expectedBytes,
        string? matrixField = null, bool rowMajor = false)
    {
        ShaderTypeLayout? layout = types.FirstOrDefault(t => t.TypeName == name);
        Assert.That(layout, Is.Not.Null, $"Missing reflected struct '{name}'.");
        Assert.That(layout!.SizeBytes, Is.EqualTo(expectedBytes), $"{name}.SizeBytes");
        if (matrixField != null && rowMajor)
        {
            ShaderFieldLayout? field = layout.FindField(matrixField);
            Assert.That(field, Is.Not.Null, $"{name}.{matrixField}");
            Assert.That(field!.Type.MatrixLayout, Is.EqualTo(ShaderMatrixLayout.RowMajor), $"{name}.{matrixField}");
        }
    }
}
