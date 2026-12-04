using System.Diagnostics;
using Alco.Graphics;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed partial class RasterLightingPipeline : ILightingPipeline
    {
        private readonly World3DScene _scene;
        private readonly Shader _deferredLightingShader;
        private readonly SharedGiController _sharedGi;
        private ulong _shadowSceneRevision = 1;
        private int _dynamicGiInstanceCount;

        public RasterLightingPipeline(World3DScene scene)
        {
            _scene = scene;
            _sharedGi = new SharedGiController(scene);
            ShaderSystem shaders = scene._system.Shaders;

            const string lightingModule = "World3DDeferredLighting";
            _deferredLightingShader = shaders.GetShaderFromSource(lightingModule, lightingModule + ".slang",
                ReadWorldShader(lightingModule), ShaderKind.Compute);
            ValidateRoot<DeferredLightingRoot>(_deferredLightingShader.Reflection.Root
                ?? throw new InvalidOperationException($"{lightingModule} did not reflect a root layout."));
        }

        public bool RequiresHiZ => Ssr.Enabled || (RasterGi.Enabled && (RasterGi.SsrtgiEnabled || RasterGi.BentConesEnabled));
        public bool UsesRayQuerySunShadow => false;
        public BufferSlice ShadowFrameData => _frameShadowData;
        public float IndirectDiffuseIntensity => MathF.Max(0f, RasterGi.IndirectDiffuseIntensity);

        public void RegisterPreLightingNodes(RenderGraph graph, RenderChain chain)
        {
            graph.Use(new ShadowPasses(this))
                .Use(new FarShadowPasses(this))
                .Use(new PointShadowPasses(this))
                .Use(new LocalLightClusterPasses(this))
                .Use(new LocalLightTelemetryPass(this))
                .Use(new DeferredLightingNode(this, chain, _deferredLightingShader, directStage: true))
                .Use(new RasterGiPasses(this))
                .Use(new DeferredLightingNode(this, chain, _deferredLightingShader));
        }

        public void RegisterPostAtmosphereNodes(RenderGraph graph, RenderChain chain)
        {
            graph.Use(new SsrPasses(this, chain));
        }

        public void AppendCullViews(RenderContext context, in World3DCamera camera, in World3DView primaryView,
            List<World3DView> views, List<World3DCullViewGpu> cullViews, List<uint> targetSlots)
        {
            LastRecordedShadows = default;
            PrepareShadows(context, in camera, in primaryView, views, cullViews, targetSlots);
            PrepareFarShadow(context, in primaryView, views, cullViews, targetSlots);
        }

        public void PrepareFrame(RenderContext context, in World3DCamera camera, Extent2D viewport,
            in World3DView primaryView, float deltaTime)
        {
            if (!_scene._recordedWorld)
                ResetUnrenderedShadows();
            else
                _frameShadowData = UploadShadowFrame(context);

            long localLightsStart = _scene.GpuProfilingEnabled ? Stopwatch.GetTimestamp() : 0;
            _scene.SelectLocalLights(in primaryView, camera.Eye);
            PreparePointShadows(context, deltaTime);
            _scene.StageLocalLightCandidates(context);
            PrepareLocalLightClusters();
            LastRecordedLocalLightCpuMilliseconds = localLightsStart != 0 ? Stopwatch.GetElapsedTime(localLightsStart).TotalMilliseconds : 0;
            PrepareLocalLightTelemetry(context);
            PrepareRasterGi(context, in camera, viewport, in primaryView, deltaTime);
            PrepareSsr(context, viewport, in primaryView);
        }

        public void ReconcileFrame(bool submitted)
        {
            ReconcileShadows(submitted);
            ReconcileFarShadow(submitted);
            ReconcilePointShadows(submitted);
            ReconcileLocalLightTelemetry(submitted);
            ReconcileRasterGi(submitted);
            ReconcileSsr(submitted);
        }

        public void OnGeometryLodCompleted(GeometryEntry geometry, int lod)
        {
            _ = lod;
            MarkRasterGiGeometryDirty(geometry);
            MarkShadowSceneDirty();
        }

        public void OnGeometryRemoved(GeometryEntry geometry) => _ = geometry;

        public void OnInstanceAdded(int slot, InstanceEntry instance)
        {
            AddPointShadowCaster(slot, instance);
            MarkShadowSceneDirty();
            if (instance.Description.AffectsGlobalIllumination && instance.Material.Route.AlphaMode != World3DAlphaMode.Blend)
            {
                if (instance.Description.Dynamic)
                    ++_dynamicGiInstanceCount;
                else
                    MarkRasterGiSpatialDirty(instance.Spatial);
            }
        }

        public void OnInstanceUpdated(int slot, InstanceEntry previous, InstanceEntry current)
        {
            bool prevDyn = previous.Description.Dynamic && previous.Description.AffectsGlobalIllumination
                && previous.Material.Route.AlphaMode != World3DAlphaMode.Blend;
            bool currDyn = current.Description.Dynamic && current.Description.AffectsGlobalIllumination
                && current.Material.Route.AlphaMode != World3DAlphaMode.Blend;
            if (prevDyn && !currDyn)
                --_dynamicGiInstanceCount;
            else if (!prevDyn && currDyn)
                ++_dynamicGiInstanceCount;

            if (!previous.Description.Dynamic && previous.Description.AffectsGlobalIllumination
                && previous.Material.Route.AlphaMode != World3DAlphaMode.Blend)
                MarkRasterGiSpatialDirty(previous.Spatial);
            UpdatePointShadowCaster(slot, previous, current);
            MarkShadowSceneDirty();
            if (!current.Description.Dynamic && current.Description.AffectsGlobalIllumination
                && current.Material.Route.AlphaMode != World3DAlphaMode.Blend)
                MarkRasterGiSpatialDirty(current.Spatial);
        }

        public void OnInstanceRemoved(int slot, InstanceEntry instance)
        {
            if (instance.Description.AffectsGlobalIllumination && instance.Material.Route.AlphaMode != World3DAlphaMode.Blend)
            {
                if (instance.Description.Dynamic)
                    --_dynamicGiInstanceCount;
                else
                    MarkRasterGiSpatialDirty(instance.Spatial);
            }
            RemovePointShadowCaster(slot, instance);
            MarkShadowSceneDirty();
        }

        public void OnMaterialUpdated(MaterialEntry material, MaterialRoute previousRoute, MaterialRoute nextRoute,
            in MaterialGpu previousGpu, in MaterialGpu nextGpu)
        {
            if (material.Instances.Count != 0)
                MarkShadowSceneDirty();
            bool affectsOpaque = previousRoute.AlphaMode != World3DAlphaMode.Blend || nextRoute.AlphaMode != World3DAlphaMode.Blend;
            if (!affectsOpaque)
                return;

            bool changesPointDepth = ChangesPointShadowMaterial(previousRoute, nextRoute, in previousGpu, in nextGpu);
            foreach (int slot in material.Instances)
            {
                InstanceEntry inst = _scene._instances.GetLive(slot);
                if (changesPointDepth)
                    RefreshPointShadowCaster(slot, inst);
                if (!inst.Description.Dynamic && inst.Description.AffectsGlobalIllumination)
                    MarkRasterGiSpatialDirty(inst.Spatial);
            }
        }

        public void OnLocalLightUpdated(int slot, uint generation, in World3DPointLight previous, in World3DPointLight current)
        {
            if (previous.CastsShadow && !current.CastsShadow)
                ForgetPointShadowLight(slot, generation);
        }

        public void OnLocalLightRemoved(int slot, uint generation) => ForgetPointShadowLight(slot, generation);

        public void DeclareVolumetricLightReads(RenderGraphBuilder builder, RenderGraphPassBuilder pass)
        {
            if (!_frameShadowData.IsEmpty)
                pass.Read(builder.ImportBuffer(_frameShadowData.Buffer!, "World3D.ShadowFrame"), RGUsage.ComputeRead);
            if (_frameShadowArrayRG.IsValid) pass.Read(_frameShadowArrayRG, RGUsage.ComputeRead);
            if (_frameShadowMinMaxRG.IsValid) pass.Read(_frameShadowMinMaxRG, RGUsage.ComputeRead);
            if (_frameFarHeightRG.IsValid) pass.Read(_frameFarHeightRG, RGUsage.ComputeRead);
        }

        public void DeclareForwardLightingReads(RenderGraphBuilder builder, RenderGraphPassBuilder pass)
        {
            if (!_frameShadowData.IsEmpty)
                pass.Read(builder.ImportBuffer(_frameShadowData.Buffer!, "World3D.ShadowFrame"), RGUsage.PixelRead);
            ReadClusteredLocalLighting(builder, pass, RGUsage.PixelRead);
            if (_frameShadowArrayRG.IsValid) pass.Read(_frameShadowArrayRG, RGUsage.PixelRead);
            if (_frameShadowMinMaxRG.IsValid) pass.Read(_frameShadowMinMaxRG, RGUsage.PixelRead);
            if (_frameFarHeightRG.IsValid) pass.Read(_frameFarHeightRG, RGUsage.PixelRead);
            if (_sharedGi.Enabled && _sharedGi.FrameOutputDiffuseRG.IsValid)
                pass.Read(_sharedGi.FrameOutputDiffuseRG, RGUsage.PixelRead);
        }

        public Tlas? GetActiveRayQueryScene(in RenderGraphContext context) => null;

        public GPUBufferView GetForwardLocalLightingView(in RenderGraphContext context) =>
            GetLocalLightingFrameView(in context);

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
            DisposeShadowResources();
            DisposeFarShadowResources();
            DisposePointShadowResources();
            DisposeLocalLightClusters();
            DisposeLocalLightTelemetry();
            _sharedGi.Dispose();
            DisposeRasterGi();
            DisposeSsr();
        }

        private void MarkShadowSceneDirty() => ++_shadowSceneRevision;
    }
}
