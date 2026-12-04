using System.Numerics;
using Alco.Graphics;
using GpuBuffer = Alco.Graphics.Buffer;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed partial class TracerLightingPipeline : ILightingPipeline
    {
        private readonly World3DScene _scene;
        private readonly TracerAccelerationManager _bvh;
        private readonly Shader _deferredLightingShader;
        private readonly SharedGiController _sharedGi;

        private BufferSlice _frameShadowData;
        private RGAccelerationStructure _frameTlasRG;

        public TracerLightingPipeline(World3DScene scene)
        {
            _scene = scene;
            _bvh = new TracerAccelerationManager(scene);
            _sharedGi = new SharedGiController(scene);

            ShaderSystem shaders = scene._system.Shaders;
            ShaderCompiler compiler = shaders.Compiler;
            compiler.RegisterVirtualModule("World3DTracerCommon", "World3DTracerCommon.slang", ReadWorldShader("World3DTracerCommon"));
            compiler.RegisterVirtualModule("World3DNormalCone", "World3DNormalCone.slang", ReadWorldShader("World3DNormalCone"));

            const string lightingModule = "World3DDeferredLighting";
            _deferredLightingShader = shaders.GetShaderFromSource(lightingModule, lightingModule + ".slang",
                ReadWorldShader(lightingModule), ShaderKind.Compute);
            ValidateRoot<DeferredLightingRoot>(_deferredLightingShader.Reflection.Root
                ?? throw new InvalidOperationException($"{lightingModule} did not reflect a root layout."));
        }

        public bool RequiresHiZ => _scene.Tracer.Gi.Enabled && (_scene.Tracer.Gi.SsrtgiEnabled || _scene.Tracer.Gi.BentConesEnabled);
        public bool UsesRayQuerySunShadow => true;
        public BufferSlice ShadowFrameData => _frameShadowData;
        public float IndirectDiffuseIntensity => _scene.Tracer.Gi.Enabled ? MathF.Max(0f, _scene.Tracer.Gi.IndirectDiffuseIntensity) : 0f;
        public double LastRecordedLocalLightCpuMilliseconds => 0;
        public World3DTracerStats LastRecordedStats { get; private set; }

        public void RegisterPreLightingNodes(RenderGraph graph, RenderChain chain)
        {
            graph.Use(new TracerBvhPasses(this))
                .Use(new TracerNormalConePasses(this))
                .Use(new TracerRtSunShadowPasses(this))
                .Use(new TracerDeferredLightingNode(this, chain, _deferredLightingShader, directStage: true))
                .Use(new TracerGiPasses(this))
                .Use(new TracerDeferredLightingNode(this, chain, _deferredLightingShader));
        }

        public void RegisterPostAtmosphereNodes(RenderGraph graph, RenderChain chain)
        {
            _ = graph;
            _ = chain;
        }

        public void AppendCullViews(RenderContext context, in World3DCamera camera, in World3DView primaryView,
            List<World3DView> views, List<World3DCullViewGpu> cullViews, List<uint> targetSlots)
        {
            _ = context;
            _ = camera;
            _ = primaryView;
            _ = views;
            _ = cullViews;
            _ = targetSlots;
        }

        public void PrepareFrame(RenderContext context, in World3DCamera camera, Extent2D viewport,
            in World3DView primaryView, float deltaTime)
        {
            _frameShadowData = default;
            _bvh.PrepareFrame(context, in camera, in primaryView);
            PrepareSunShadow(context, in camera, viewport);
            _frameShadowData = UploadShadowFrame(context);
            PrepareGi(context, in camera, viewport, in primaryView, deltaTime);

            _bvh.CollectStats(out int residentBlas, out int compactedBlas, out int pendingBuilds,
                out int pendingCompactions, out ulong totalBlasBytes, out ulong totalSavedBytes);
            LastRecordedStats = new World3DTracerStats(
                Active: _scene._recordedWorld,
                HasTlas: _bvh.HasTlas,
                ActiveTlasInstanceCount: _bvh.ActiveTlasInstanceCount,
                ResidentBlasCount: residentBlas,
                CompactedBlasCount: compactedBlas,
                PendingBlasBuildCount: pendingBuilds,
                PendingBlasCompactionCount: pendingCompactions,
                FrameBlasBuilds: _bvh.FrameBuildCount,
                FrameBlasCompactions: _bvh.FrameCompactionCount,
                TotalBlasBytes: totalBlasBytes,
                TotalBlasSavedBytes: totalSavedBytes,
                ActiveTlasBytes: _bvh.ActiveTlasBytes,
                TlasRebuiltThisFrame: _bvh.FrameTlasRebuilt,
                TlasRefittedThisFrame: _bvh.FrameTlasRefitted,
                TlasOriginAnchorCell: _bvh.FrameAnchorCell,
                Lod0InstanceCount: _bvh.FrameLod0Count,
                Lod1InstanceCount: _bvh.FrameLod1Count,
                Lod2InstanceCount: _bvh.FrameLod2Count,
                Lod3InstanceCount: _bvh.FrameLod3Count,
                SunShadowEnabled: _recordedSunShadowActive,
                NormalConeMipCount: _recordedNormalConeMipCount);
        }

        public void ReconcileFrame(bool submitted)
        {
            _bvh.ReconcileFrame(submitted);
            ReconcileSunShadow(submitted);
            ReconcileGi(submitted);
        }

        public void OnGeometryLodCompleted(GeometryEntry geometry, int lod) => _bvh.OnGeometryLodCompleted(geometry, lod);

        public void OnGeometryRemoved(GeometryEntry geometry) => _bvh.OnGeometryRemoved(geometry);

        public void OnInstanceAdded(int slot, InstanceEntry instance) => _bvh.OnInstanceAdded(slot, instance);

        public void OnInstanceUpdated(int slot, InstanceEntry previous, InstanceEntry current) =>
            _bvh.OnInstanceUpdated(slot, previous, current);

        public void OnInstanceRemoved(int slot, InstanceEntry instance) => _bvh.OnInstanceRemoved(slot, instance);

        public void OnMaterialUpdated(MaterialEntry material, MaterialRoute previousRoute, MaterialRoute nextRoute,
            in MaterialGpu previousGpu, in MaterialGpu nextGpu) =>
            _bvh.OnMaterialUpdated(material, previousRoute, nextRoute, in previousGpu, in nextGpu);

        public void OnLocalLightUpdated(int slot, uint generation, in World3DPointLight previous, in World3DPointLight current)
        {
            _ = slot;
            _ = generation;
            _ = previous;
            _ = current;
        }

        public void OnLocalLightRemoved(int slot, uint generation)
        {
            _ = slot;
            _ = generation;
        }

        public void DeclareVolumetricLightReads(RenderGraphBuilder builder, RenderGraphPassBuilder pass)
        {
            if (!_frameShadowData.IsEmpty)
                pass.Read(builder.ImportBuffer(_frameShadowData.Buffer!, "World3D.ShadowFrame"), RGUsage.ComputeRead);
            if (_frameTlasRG.IsValid && _scene._gpu.Directory != null)
            {
                pass.Read(_frameTlasRG, RGUsage.ComputeRead);
                _scene._gpu.ReadTables(builder, pass, RGUsage.ComputeRead, materials: true);
                _scene._gpu.ReadAllGeometryPayloadPages(builder, pass, RGUsage.ComputeRead);
            }
        }

        public void DeclareForwardLightingReads(RenderGraphBuilder builder, RenderGraphPassBuilder pass)
        {
            if (!_frameShadowData.IsEmpty)
                pass.Read(builder.ImportBuffer(_frameShadowData.Buffer!, "World3D.ShadowFrame"), RGUsage.PixelRead);
            if (_frameTlasRG.IsValid && _scene._gpu.Directory != null)
            {
                pass.Read(_frameTlasRG, RGUsage.PixelRead);
                _scene._gpu.ReadAllGeometryPayloadPages(builder, pass, RGUsage.PixelRead);
            }
            if (_sharedGi.Enabled && _sharedGi.FrameOutputDiffuseRG.IsValid)
                pass.Read(_sharedGi.FrameOutputDiffuseRG, RGUsage.PixelRead);
        }

        public Tlas? GetActiveRayQueryScene(in RenderGraphContext context)
        {
            _ = context;
            return _bvh.ActiveTlas;
        }

        public GPUBufferView GetForwardLocalLightingView(in RenderGraphContext context)
        {
            _ = context;
            return default;
        }

        public bool TryGetForwardIndirectDiffuse(in RenderGraphContext context, out GPUTextureId texture)
        {
            if (_sharedGi.Enabled && _sharedGi.FrameOutputDiffuseRG.IsValid)
            {
                texture = GPUTextureId.FromSampled(context.GetTexture(_sharedGi.FrameOutputDiffuseRG));
                return true;
            }
            texture = GPUTextureId.Invalid;
            return false;
        }

        public bool TryReadSsrtgiCoverage(out float screenWeight) => _sharedGi.TryReadCoverage(out screenWeight);

        public bool TryReadSsrtgiWork(out World3DSsrtgiWork work) => _sharedGi.TryReadWork(out work);

        public void Dispose()
        {
            _bvh.Dispose();
            DisposeSunShadowResources();
            _sharedGi.Dispose();
            DisposeGi();
        }

        private BufferSlice UploadShadowFrame(RenderContext context)
        {
            if (!_scene._recordedWorld)
                return default;

            bool hasTlas = _bvh.HasTlas;
            uint flags = ShadowFlagRtSunShadow;
            if (_scene.Tracer.SunShadow.Enabled) flags |= ShadowFlagEnabled;
            if (hasTlas) flags |= ShadowFlagTlasActive;
            if (_scene.Tracer.SunShadow.EnableAlphaMask) flags |= ShadowFlagAlphaMask;
            if (_scene._recordedHiZBuildEnabled && _scene._frameCurrHiZTexture != null) flags |= ShadowFlagHiZActive;
            if (_scene._recordedCloudShadowActive && _scene._cloudShadowTex != null) flags |= ShadowFlagCloudShadowActive;

            float maxDistance = Math.Max(_scene.Tracer.SunShadow.MaxDistanceMeters, 10f);
            World3DShadowFrameGpu gpu = new(
                default,
                default,
                default,
                default,
                default,
                default,
                new Vector4(maxDistance, 0f, maxDistance, 0f),
                default,
                default,
                new Vector4(_recordedSunDir, 0f),
                default,
                flags,
                _scene._recordedHiZMip0.X,
                _scene._recordedHiZMip0.Y,
                _scene._recordedHiZMipCount,
                (uint)_scene.LightingDebugView,
                0u,
                0u,
                0u,
                default,
                default,
                default,
                _scene._recordedHiZBuildEnabled && _scene._frameCurrHiZTexture != null ? GPUTextureId.FromSampled(_scene._frameCurrHiZTexture) : default,
                default,
                default,
                _scene._recordedCloudShadowActive && _scene._cloudShadowTex != null ? GPUTextureId.FromSampled(_scene._cloudShadowTex) : default,
                _recordedSunShadowActive && _rtSunShadowOutput != null ? GPUTextureId.FromSampled(_rtSunShadowOutput) : GPUTextureId.Invalid,
                _scene._recordedCloudShadowOriginAndExtent,
                _scene._recordedCloudShadowAltitudeParams);

            return context.UploadTransient(in gpu);
        }
    }
}
