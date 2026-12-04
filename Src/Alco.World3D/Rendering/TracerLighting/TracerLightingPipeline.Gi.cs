using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using GpuBuffer = Alco.Graphics.Buffer;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed partial class TracerLightingPipeline
    {
        private const uint RadCacheSlotCount = 524288u;
        private const ulong RadCacheBufferBytes = (ulong)RadCacheSlotCount * 16UL;
        private const ulong RadCacheCountersBytes = 32UL;
        private const uint RadCacheMaxProbes = 8192u;
        private const ulong RadCacheProbeQueueBytes = (ulong)RadCacheMaxProbes * 32UL;
        private const ulong RadCacheProbeCounterBytes = ((1UL + RadCacheMaxProbes) * 4UL + 15UL) & ~15UL;
        private const ulong RestirReservoirBytes = 32UL;
        private const double GiPointLightRangeMeters = 256.0;

        private bool _giShadersLoaded;
        private Shader? _radCacheShader;
        private Shader? _radCacheUpdateShader;
        private Shader? _restirShader;
        private Material? _bvhFallbackMaterial;
        private Material? _bvhWorkFallbackMaterial;
        private GpuBuffer? _giDummyBuffer;
        private GpuBuffer? _radCacheKeysAndState;
        private GpuBuffer? _radCacheAccum;
        private GpuBuffer? _radCacheCounters;
        private GpuBuffer? _radCacheProbeQueue;
        private GpuBuffer? _radCacheProbeCounter;
        private readonly GpuBuffer?[] _restirTemporalReservoirs = new GpuBuffer?[2];
        private readonly Texture?[] _restirTemporalGeo = new Texture?[2];
        private Extent3D _restirHistoryExtent;
        private int _restirHistorySlot;
        private bool _submittedRestirValid;
        private bool _restirNeedsReset = true;
        private World3DCell _submittedRestirAnchorCell;
        private World3DCell _recordedAnchorCell;
        private bool _recordedRestirActive;
        private bool _recordedRestirHistoryValid;
        private bool _recordedRestirResetApplied;
        private Vector4 _recordedPrevToCurrAnchorOffset;
        private float _recordedRestirTemporalBlendSpeed = 3.0f;
        private BufferSlice _frameTracerGi;
        private BufferSlice _frameGiPointLights;
        private int _recordedGiPointLightCount;
        private bool _recordedRadCacheEnabled;
        private bool _recordedRadCacheCollectCounters;
        private bool _recordedRadCacheUpdateActive;
        private bool _recordedRadCacheClearApplied;
        private bool _radCacheNeedsClear = true;
        private uint _radCacheFrameIndex = 1u;
        private bool _submittedRadCacheCountersValid;
        private World3DTracerRadianceCacheCounters _lastRadCacheCounters;

        public World3DTracerGiStats LastRecordedGi { get; private set; }

        public void InvalidateGi()
        {
            _sharedGi.Invalidate();
            _radCacheNeedsClear = true;
            _submittedRadCacheCountersValid = false;
            _submittedRestirValid = false;
            _restirNeedsReset = true;
        }

        public bool TryReadRadianceCacheCounters(out World3DTracerRadianceCacheCounters counters)
        {
            counters = default;
            if (!_scene._submittedWorld || !_submittedRadCacheCountersValid || _radCacheCounters == null)
                return false;

            Span<byte> bytes = stackalloc byte[(int)RadCacheCountersBytes];
            _scene._system.ReadBuffer(_radCacheCounters, bytes);
            counters = MemoryMarshal.Read<World3DTracerRadianceCacheCounters>(bytes);
            _lastRadCacheCounters = counters;
            LastRecordedGi = LastRecordedGi with { LastReadbackCounters = counters };
            return true;
        }

        private static SharedGiConfig BuildSharedGiConfig(World3DTracerGiSettings gi) => new(
            gi.Enabled,
            gi.SsrtgiEnabled,
            gi.SsrtgiOnly,
            gi.SsrtgiReference,
            gi.SsrtgiWorkDiagnostics,
            gi.SsrtgiMaxDistanceMeters,
            gi.SsrtgiRaysPerReceiver,
            gi.SsrtgiAdaptiveRayBudget,
            gi.SsrtgiBounceMipEnabled,
            gi.SsrtgiSvgfEnabled,
            gi.SsrtgiAtrousIterations,
            gi.HalfResolutionTrace,
            gi.BentConesEnabled,
            gi.BentConeRadiusMeters,
            gi.BentConeSpecularOcclusion,
            gi.EmissiveBoost,
            gi.IndirectDiffuseIntensity,
            gi.IndirectSpecularIntensity,
            gi.TemporalBlendSpeed,
            ForceHistoryReset: false,
            StochasticDiffuse: true);

        private void PrepareGi(RenderContext context, in World3DCamera camera, Extent2D viewport,
            in World3DView primaryView, float deltaTime)
        {
            _frameTracerGi = default;
            _frameGiPointLights = default;
            _recordedGiPointLightCount = 0;
            _recordedRadCacheEnabled = false;
            _recordedRadCacheCollectCounters = false;
            _recordedRadCacheUpdateActive = false;
            _recordedRadCacheClearApplied = false;
            _recordedRestirActive = false;
            _recordedRestirHistoryValid = false;
            _recordedRestirResetApplied = false;
            _recordedPrevToCurrAnchorOffset = Vector4.Zero;
            _recordedAnchorCell = primaryView.OriginAnchorCell;

            World3DTracerGiSettings gi = _scene.Tracer.Gi;
            if (!_scene._recordedWorld || !gi.Enabled || viewport.X == 0 || viewport.Y == 0)
            {
                _sharedGi.PrepareFrame(context, viewport, default, deltaTime);
                if (!gi.Enabled)
                {
                    if (_radCacheKeysAndState != null)
                    {
                        _radCacheKeysAndState.Dispose(); _radCacheKeysAndState = null;
                        _radCacheAccum?.Dispose(); _radCacheAccum = null;
                        _radCacheCounters?.Dispose(); _radCacheCounters = null;
                        _radCacheProbeQueue?.Dispose(); _radCacheProbeQueue = null;
                        _radCacheProbeCounter?.Dispose(); _radCacheProbeCounter = null;
                        _radCacheNeedsClear = true;
                        _submittedRadCacheCountersValid = false;
                    }
                    DisposeRestirResources();
                }
                _submittedRestirValid = false;
                LastRecordedGi = new World3DTracerGiStats(
                    false, false, _radCacheFrameIndex, 0, false, _lastRadCacheCounters);
                return;
            }

            _sharedGi.PrepareFrame(context, viewport, BuildSharedGiConfig(gi), deltaTime);
            EnsureGiShaders();

            bool radCacheActive = gi.RadianceCacheEnabled && !gi.SsrtgiOnly;
            bool collectCounters = radCacheActive && gi.RadianceCacheCollectCounters
                && _scene._system.ActiveBackend != GraphicsBackend.NoGPU;
            bool restirActive = !gi.SsrtgiEnabled && gi.RestirGiEnabled;
            EnsureGiResources(radCacheActive, collectCounters, restirActive, context);

            if (restirActive)
            {
                bool historyValid = _submittedRestirValid && !_restirNeedsReset && _sharedGi.HistoryCompatible;
                if (historyValid)
                {
                    _recordedPrevToCurrAnchorOffset = new Vector4(
                        (float)((_submittedRestirAnchorCell.X - primaryView.OriginAnchorCell.X) * World3DSceneCoordinates.CellSize),
                        (float)((_submittedRestirAnchorCell.Y - primaryView.OriginAnchorCell.Y) * World3DSceneCoordinates.CellSize),
                        (float)((_submittedRestirAnchorCell.Z - primaryView.OriginAnchorCell.Z) * World3DSceneCoordinates.CellSize),
                        0f);
                }
                _recordedRestirActive = true;
                _recordedRestirHistoryValid = historyValid;
                _recordedRestirResetApplied = _restirNeedsReset;
                _recordedRestirTemporalBlendSpeed = Math.Clamp(gi.TemporalBlendSpeed, 0.5f, 60f);
            }
            else
            {
                _submittedRestirValid = false;
            }

            if (_sharedGi.HasWorkDiagnostics)
                _bvhWorkFallbackMaterial ??= SharedGiController.CreateCollectWorkMaterial<TracerGiBvhFallbackRoot>(
                    _bvhFallbackMaterial!.Shader, collectWork: true);

            if (!_sharedGi.Ssrtgi.Only && gi.MaxPointLights > 0)
            {
                RegionalBounds bounds = new(
                    camera.Eye.X - GiPointLightRangeMeters,
                    camera.Eye.Y - GiPointLightRangeMeters,
                    camera.Eye.Z - GiPointLightRangeMeters,
                    camera.Eye.X + GiPointLightRangeMeters,
                    camera.Eye.Y + GiPointLightRangeMeters,
                    camera.Eye.Z + GiPointLightRangeMeters);
                _scene.PrepareGiPointLights(context, in bounds, camera.Eye, new Vector3((float)GiPointLightRangeMeters),
                    gi.MaxPointLights, out _frameGiPointLights, out _recordedGiPointLightCount, out _);
            }

            ref readonly DeferredLightingRoot env = ref _scene.EnsureDeferredEnvironment();

            GPUBufferView dummy = _giDummyBuffer!.View;
            uint frameIdx = Math.Max(1u, _radCacheFrameIndex);
            uint flags = 0u;
            if (radCacheActive) flags |= 1u;
            if (gi.EnableAlphaMask) flags |= 2u;
            if (collectCounters) flags |= 4u;
            if (radCacheActive && gi.RadianceCacheSecondaryBounce) flags |= 8u;
            if (_bvh.HasTlas) flags |= 16u;

            TracerGiFrameGpu tf = new(
                new Vector4(env.SunColorAndDiscCosRadius.X, env.SunColorAndDiscCosRadius.Y, env.SunColorAndDiscCosRadius.Z, Math.Clamp(gi.MaxTraceDistanceMeters, 1f, 4096f)),
                env.SunDirectionAndIntensity,
                radCacheActive ? _radCacheKeysAndState!.View : dummy,
                radCacheActive ? _radCacheAccum!.View : dummy,
                collectCounters && _radCacheCounters != null ? _radCacheCounters.View : default,
                !_frameGiPointLights.IsEmpty ? _frameGiPointLights.View : dummy,
                radCacheActive && _radCacheProbeQueue != null ? _radCacheProbeQueue.View : default,
                radCacheActive && _radCacheProbeCounter != null ? _radCacheProbeCounter.View : default,
                (uint)_recordedGiPointLightCount,
                frameIdx,
                (uint)Math.Max(1, gi.RadianceCacheMaxIdleFrames),
                flags,
                Math.Clamp(gi.RadianceCacheEmaMaxSamples, 1f, 256f),
                Math.Clamp(gi.RadianceCacheMinAlpha, 0.01f, 1f),
                MathF.Max(0f, gi.RadianceCacheMultiBounceIntensity),
                0u);
            _frameTracerGi = context.UploadTransient(in tf);

            _recordedRadCacheEnabled = radCacheActive;
            _recordedRadCacheCollectCounters = collectCounters;
            _recordedRadCacheUpdateActive = radCacheActive && gi.RadianceCacheSecondaryBounce && _bvh.HasTlas;
            _recordedRadCacheClearApplied = radCacheActive && _radCacheNeedsClear;
            LastRecordedGi = new World3DTracerGiStats(
                true,
                radCacheActive,
                frameIdx,
                _recordedGiPointLightCount,
                collectCounters,
                _lastRadCacheCounters);
        }

        private void ReconcileGi(bool submitted)
        {
            _sharedGi.ReconcileFrame(submitted);
            if (!submitted)
            {
                _submittedRadCacheCountersValid = false;
                _submittedRestirValid = false;
                return;
            }
            _submittedRadCacheCountersValid = _sharedGi.Enabled && _recordedRadCacheEnabled && _recordedRadCacheCollectCounters;
            if (_sharedGi.Enabled && _recordedRestirActive)
            {
                _restirHistorySlot = 1 - _restirHistorySlot;
                _submittedRestirValid = true;
                _submittedRestirAnchorCell = _recordedAnchorCell;
                if (_recordedRestirResetApplied)
                    _restirNeedsReset = false;
            }
            else
            {
                _submittedRestirValid = false;
            }
            if (!_sharedGi.Enabled || !_recordedRadCacheEnabled)
                return;

            if (_recordedRadCacheClearApplied)
                _radCacheNeedsClear = false;
            _radCacheFrameIndex = _radCacheFrameIndex == uint.MaxValue ? 1u : _radCacheFrameIndex + 1u;
        }

        private void EnsureGiShaders()
        {
            if (_giShadersLoaded)
                return;

            ShaderSystem shaders = _scene._system.Shaders;
            ShaderCompiler compiler = shaders.Compiler;
            const string cacheModule = "World3DTracerRadianceCache";
            string cacheSource = ReadWorldShader(cacheModule);
            compiler.RegisterVirtualModule(cacheModule, cacheModule + ".slang", cacheSource);
            IReadOnlyList<ShaderTypeLayout> cacheTypes = compiler.LoadModuleFromSource(
                cacheModule, cacheModule + ".slang", cacheSource).GetTypes();
            GpuStore.ValidateLayout<TracerGiFrameGpu>(cacheTypes.First(t => t.TypeName == "World3DTracerGiFrameGpu"));
            GpuStore.ValidateLayout<World3DTracerRadianceCacheCounters>(
                cacheTypes.First(t => t.TypeName == "World3DTracerRadianceCacheCountersGpu"));

            _radCacheShader = _scene.LoadSceneCompute<TracerRadianceCacheRoot>(cacheModule);
            _radCacheUpdateShader = _scene.LoadSceneCompute<TracerRadCacheUpdateRoot>("World3DTracerRadCacheUpdate");
            _restirShader = _scene.LoadSceneCompute<TracerGiRestirRoot>("World3DTracerGiRestir");
            const string fallbackModule = "World3DTracerGiBvhFallback";
            Shader fallbackShader = shaders.GetShaderFromSource(
                fallbackModule, fallbackModule + ".slang", ReadWorldShader(fallbackModule), ShaderKind.Compute);
            _bvhFallbackMaterial = SharedGiController.CreateCollectWorkMaterial<TracerGiBvhFallbackRoot>(
                fallbackShader, collectWork: false);
            _giShadersLoaded = true;
        }

        private void EnsureGiResources(bool radCacheEnabled, bool collectCounters, bool restirActive, RenderContext context)
        {
            RenderingSystem system = _scene._system;
            _giDummyBuffer ??= system.CreateBuffer(64, MemoryType.GpuOnly);

            if (!restirActive)
            {
                DisposeRestirResources();
            }
            else
            {
                Extent3D traceExtent = _sharedGi.TraceExtent;
                if (traceExtent.X > 0u && traceExtent.Y > 0u
                    && (traceExtent != _restirHistoryExtent || _restirTemporalReservoirs[0] == null))
                {
                    DisposeRestirResources();
                    ulong bufBytes = (ulong)traceExtent.X * traceExtent.Y * RestirReservoirBytes;
                    TextureDesc geoDesc = new()
                    {
                        Extent = traceExtent,
                        Format = Format.Rgba16Float,
                        Usage = TextureUsage.Sampled | TextureUsage.Storage,
                    };
                    for (int i = 0; i < 2; ++i)
                    {
                        _restirTemporalReservoirs[i] = system.CreateBuffer(bufBytes, MemoryType.GpuOnly);
                        _restirTemporalGeo[i] = system.CreateTexture(geoDesc);
                    }
                    _restirHistoryExtent = traceExtent;
                    _submittedRestirValid = false;
                    _restirNeedsReset = true;
                }
            }

            if (!radCacheEnabled)
            {
                if (!_scene.Tracer.Gi.RadianceCacheEnabled)
                {
                    _radCacheKeysAndState?.Dispose(); _radCacheKeysAndState = null;
                    _radCacheAccum?.Dispose(); _radCacheAccum = null;
                    _radCacheCounters?.Dispose(); _radCacheCounters = null;
                    _radCacheProbeQueue?.Dispose(); _radCacheProbeQueue = null;
                    _radCacheProbeCounter?.Dispose(); _radCacheProbeCounter = null;
                    _radCacheNeedsClear = true;
                    _submittedRadCacheCountersValid = false;
                }
                else if (!collectCounters)
                {
                    _radCacheCounters?.Dispose();
                    _radCacheCounters = null;
                }
                return;
            }

            if (_radCacheKeysAndState == null)
            {
                _radCacheKeysAndState = system.CreateBuffer(RadCacheBufferBytes, MemoryType.GpuOnly);
                _radCacheAccum = system.CreateBuffer(RadCacheBufferBytes, MemoryType.GpuOnly);
                _radCacheNeedsClear = true;
            }

            _radCacheProbeQueue ??= system.CreateBuffer(RadCacheProbeQueueBytes, MemoryType.GpuOnly);
            _radCacheProbeCounter ??= system.CreateBuffer(RadCacheProbeCounterBytes, MemoryType.GpuOnly);
            BufferSlice zeroCounter = context.UploadTransient(0u);
            _scene._gpu.AddCopy(zeroCounter, _radCacheProbeCounter.Slice(0UL, 4UL));

            if (!collectCounters)
            {
                _radCacheCounters?.Dispose();
                _radCacheCounters = null;
            }
            else
            {
                BufferSlice zeros = context.UploadTransient(default(World3DTracerRadianceCacheCounters));
                _radCacheCounters ??= system.CreateBuffer(RadCacheCountersBytes, MemoryType.GpuOnly);
                _scene._gpu.AddCopy(zeros, _radCacheCounters);
            }
        }

        private void DisposeRestirResources()
        {
            for (int i = 0; i < 2; ++i)
            {
                _restirTemporalReservoirs[i]?.Dispose();
                _restirTemporalReservoirs[i] = null;
                _restirTemporalGeo[i]?.Dispose();
                _restirTemporalGeo[i] = null;
            }
            _restirHistoryExtent = default;
            _restirHistorySlot = 0;
            _submittedRestirValid = false;
            _restirNeedsReset = true;
        }

        private void DisposeGi()
        {
            _giDummyBuffer?.Dispose(); _giDummyBuffer = null;
            _radCacheKeysAndState?.Dispose(); _radCacheKeysAndState = null;
            _radCacheAccum?.Dispose(); _radCacheAccum = null;
            _radCacheCounters?.Dispose(); _radCacheCounters = null;
            _radCacheProbeQueue?.Dispose(); _radCacheProbeQueue = null;
            _radCacheProbeCounter?.Dispose(); _radCacheProbeCounter = null;
            DisposeRestirResources();
            _bvhFallbackMaterial = null;
            _bvhWorkFallbackMaterial = null;
            _radCacheShader = null;
            _radCacheUpdateShader = null;
            _restirShader = null;
            _giShadersLoaded = false;
        }

        private sealed class TracerGiPasses(TracerLightingPipeline pipeline) : IRenderGraphNode
        {
            private const int PassRadCacheClear = 40;
            private const int PassFallbackOctants = 41;
            private const int PassFallbackLegacy = 42;
            private const int PassFallbackDirect = 43;
            private const int PassRadCacheInjectScreen = 44;
            private const int PassRadCacheMaintain = 45;
            private const int PassDirectRayGen = 46;
            private const int PassRestirTemporal = 47;
            private const int PassRestirSpatial = 48;
            private const int PassRadCacheUpdate = 49;

            private readonly TracerLightingPipeline _pipeline = pipeline;
            private RGBuffer _radCacheKeysRG;
            private RGBuffer _radCacheAccumRG;
            private RGBuffer _radCacheCountersRG;
            private RGBuffer _radCacheProbeQueueRG;
            private RGBuffer _radCacheProbeCounterRG;
            private RGBuffer _restirInitReservoirsRG;
            private RGBuffer _prevRestirReservoirsRG;
            private RGBuffer _currRestirReservoirsRG;
            private RGTexture _prevRestirGeoRG;
            private RGTexture _currRestirGeoRG;

            void IRenderGraphNode.Setup(RenderGraphBuilder builder)
            {
                SharedGiController gi = _pipeline._sharedGi;
                gi.ResetFrameHandles();
                _radCacheKeysRG = default;
                _radCacheAccumRG = default;
                _radCacheCountersRG = default;
                _radCacheProbeQueueRG = default;
                _radCacheProbeCounterRG = default;
                _restirInitReservoirsRG = default;
                _prevRestirReservoirsRG = default;
                _currRestirReservoirsRG = default;
                _prevRestirGeoRG = default;
                _currRestirGeoRG = default;

                if (!gi.Enabled)
                    return;

                World3DScene scene = _pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                if (!builder.HasOutput || !gbuffer.Depth.IsValid)
                    return;

                gi.SetupCommonTextures(builder);

                if (_pipeline._recordedRadCacheEnabled && _pipeline._radCacheKeysAndState != null)
                {
                    _radCacheKeysRG = builder.ImportBuffer(_pipeline._radCacheKeysAndState, "World3D.TracerGi.RadCacheKeys");
                    _radCacheAccumRG = builder.ImportBuffer(_pipeline._radCacheAccum!, "World3D.TracerGi.RadCacheAccum");
                    if (_pipeline._radCacheProbeQueue != null)
                        _radCacheProbeQueueRG = builder.ImportBuffer(_pipeline._radCacheProbeQueue, "World3D.TracerGi.ProbeQueue");
                    if (_pipeline._radCacheProbeCounter != null)
                        _radCacheProbeCounterRG = builder.ImportBuffer(_pipeline._radCacheProbeCounter, "World3D.TracerGi.ProbeCounter");
                    if (_pipeline._radCacheCounters != null)
                        _radCacheCountersRG = builder.ImportBuffer(_pipeline._radCacheCounters, "World3D.TracerGi.RadCacheCounters");

                    if (_pipeline._radCacheNeedsClear)
                    {
                        RenderGraphPassBuilder clear = builder.AddPass("World3D.TracerGi.RadCacheClear", PassRadCacheClear);
                        clear.Write(_radCacheKeysRG, RGUsage.ComputeWrite);
                        clear.Write(_radCacheAccumRG, RGUsage.ComputeWrite);
                        if (_radCacheProbeCounterRG.IsValid) clear.Write(_radCacheProbeCounterRG, RGUsage.ComputeWrite);
                        clear.ProducesOutput();
                    }
                }

                gi.SetupPreFallback(builder, this);

                if (gi.Ssrtgi.Enabled && !gi.Ssrtgi.Only)
                {
                    {
                        RenderGraphPassBuilder p = builder.AddPass("World3D.TracerGi.BvhFallbackOctants", PassFallbackOctants);
                        p.Read(gi.BinIndirectArgsRG, RGUsage.IndirectRead);
                        p.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                        if (gi.WorkCountersRG.IsValid) p.ReadWrite(gi.WorkCountersRG, RGUsage.ComputeReadWrite);
                        p.Read(gi.BinMetaRG, RGUsage.ComputeRead);
                        p.Read(gi.SortedMissSlotsRG, RGUsage.ComputeRead);
                        p.Read(gi.MissRequestsRG, RGUsage.ComputeRead);
                        p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                        p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                        p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                        if (gi.FrameReceiverOffsetsRG.IsValid) p.Read(gi.FrameReceiverOffsetsRG, RGUsage.ComputeRead);
                        p.Read(gi.BlueNoiseRG, RGUsage.ComputeRead);
                        DeclareFallbackSceneReads(builder, p);
                        p.ReadWrite(gi.MissResultsRG, RGUsage.ComputeReadWrite);
                    }
                    {
                        RenderGraphPassBuilder p = builder.AddPass("World3D.TracerGi.BvhFallbackLegacy", PassFallbackLegacy);
                        p.Read(gi.BinIndirectArgsRG, RGUsage.IndirectRead);
                        p.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                        if (gi.WorkCountersRG.IsValid) p.ReadWrite(gi.WorkCountersRG, RGUsage.ComputeReadWrite);
                        p.Read(gi.BinMetaRG, RGUsage.ComputeRead);
                        p.Read(gi.LegacyCellsRG, RGUsage.ComputeRead);
                        p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                        p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                        p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                        p.Read(gbuffer.Material, RGUsage.ComputeRead);
                        if (gi.FrameReceiverOffsetsRG.IsValid) p.Read(gi.FrameReceiverOffsetsRG, RGUsage.ComputeRead);
                        p.Read(gi.BlueNoiseRG, RGUsage.ComputeRead);
                        DeclareFallbackSceneReads(builder, p);
                        if (gi.FrameCoverageRG.IsValid) p.ReadWrite(gi.FrameCoverageRG, RGUsage.ComputeReadWrite);
                        p.ReadWrite(gi.RawDiffRG, RGUsage.ComputeReadWrite);
                        p.ReadWrite(gi.RawSpecRG, RGUsage.ComputeReadWrite);
                    }
                    gi.SetupSharedResolve(builder, this);
                }
                else if (!gi.Ssrtgi.Enabled)
                {
                    bool useRestir = _pipeline._recordedRestirActive;
                    int raysPerCell = useRestir ? 1 : gi.Ssrtgi.MaxRaysPerCell;
                    gi.EnsureReceiverOffsets(builder);
                    gi.SetupBinningBuffers(builder, raysPerCell);

                    if (useRestir)
                    {
                        Extent3D traceExt = gi.TraceExtent;
                        ulong traceCells = Math.Max(1UL, (ulong)traceExt.X * traceExt.Y);
                        _restirInitReservoirsRG = builder.CreateBuffer(new RGBufferDesc
                        {
                            Name = "World3D.TracerGi.RestirInit",
                            SizeBytes = traceCells * RestirReservoirBytes,
                        });
                        int currSlot = _pipeline._restirHistorySlot;
                        int prevSlot = 1 - currSlot;
                        _prevRestirReservoirsRG = builder.ImportBuffer(_pipeline._restirTemporalReservoirs[prevSlot]!, "World3D.TracerGi.PrevRestir");
                        _currRestirReservoirsRG = builder.ImportBuffer(_pipeline._restirTemporalReservoirs[currSlot]!, "World3D.TracerGi.CurrRestir");
                        _prevRestirGeoRG = builder.ImportTexture(_pipeline._restirTemporalGeo[prevSlot]!, "World3D.TracerGi.PrevRestirGeo");
                        _currRestirGeoRG = builder.ImportTexture(_pipeline._restirTemporalGeo[currSlot]!, "World3D.TracerGi.CurrRestirGeo");
                    }

                    {
                        RenderGraphPassBuilder p = builder.AddPass("World3D.TracerGi.DirectRayGen", PassDirectRayGen);
                        if (gi.WorkCountersRG.IsValid) p.ReadWrite(gi.WorkCountersRG, RGUsage.ComputeReadWrite);
                        p.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                        p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                        p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                        p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                        if (gi.FrameReceiverOffsetsRG.IsValid)
                        {
                            p.Read(gbuffer.Material, RGUsage.ComputeRead);
                            if (gi.UseReceiverHistory)
                            {
                                p.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
                                p.Read(gi.PrevGeometryRG, RGUsage.ComputeRead);
                            }
                            p.Write(gi.FrameReceiverOffsetsRG, RGUsage.ComputeWrite);
                        }
                        p.Read(gi.BlueNoiseRG, RGUsage.ComputeRead);
                        p.Write(gi.CellFlagsRG, RGUsage.ComputeWrite);
                        p.Write(gi.MissRequestsRG, RGUsage.ComputeWrite);
                        if (useRestir)
                        {
                            p.Write(_restirInitReservoirsRG, RGUsage.ComputeWrite);
                        }
                        else
                        {
                            p.Write(gi.MissResultsRG, RGUsage.ComputeWrite);
                            p.Write(gi.RawDiffRG, RGUsage.ComputeWrite);
                            p.Write(gi.RawSpecRG, RGUsage.ComputeWrite);
                        }
                        if (gi.FrameCoverageRG.IsValid) p.Write(gi.FrameCoverageRG, RGUsage.ComputeWrite);
                    }

                    gi.SetupBinningPasses(builder, this);

                    {
                        RenderGraphPassBuilder p = builder.AddPass("World3D.TracerGi.BvhFallbackOctants", PassFallbackOctants);
                        p.Read(gi.BinIndirectArgsRG, RGUsage.IndirectRead);
                        p.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                        if (gi.WorkCountersRG.IsValid) p.ReadWrite(gi.WorkCountersRG, RGUsage.ComputeReadWrite);
                        p.Read(gi.BinMetaRG, RGUsage.ComputeRead);
                        p.Read(gi.SortedMissSlotsRG, RGUsage.ComputeRead);
                        p.Read(gi.MissRequestsRG, RGUsage.ComputeRead);
                        p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                        p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                        p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                        if (gi.FrameReceiverOffsetsRG.IsValid) p.Read(gi.FrameReceiverOffsetsRG, RGUsage.ComputeRead);
                        p.Read(gi.BlueNoiseRG, RGUsage.ComputeRead);
                        DeclareFallbackSceneReads(builder, p);
                        if (useRestir)
                            p.ReadWrite(_restirInitReservoirsRG, RGUsage.ComputeReadWrite);
                        else
                            p.ReadWrite(gi.MissResultsRG, RGUsage.ComputeReadWrite);
                    }

                    if (useRestir)
                    {
                        {
                            RenderGraphPassBuilder p = builder.AddPass("World3D.TracerGi.RestirTemporal", PassRestirTemporal);
                            p.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                            p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                            p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                            p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                            p.Read(gbuffer.Material, RGUsage.ComputeRead);
                            p.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
                            if (gi.FrameReceiverOffsetsRG.IsValid) p.Read(gi.FrameReceiverOffsetsRG, RGUsage.ComputeRead);
                            p.Read(_restirInitReservoirsRG, RGUsage.ComputeRead);
                            p.Read(_prevRestirReservoirsRG, RGUsage.ComputeRead);
                            p.Read(_prevRestirGeoRG, RGUsage.ComputeRead);
                            p.Write(_currRestirReservoirsRG, RGUsage.ComputeWrite);
                            p.Write(_currRestirGeoRG, RGUsage.ComputeWrite);
                            p.ProducesOutput();
                        }
                        {
                            RenderGraphPassBuilder p = builder.AddPass("World3D.TracerGi.RestirSpatial", PassRestirSpatial);
                            p.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                            p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                            p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                            p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                            p.Read(gbuffer.Material, RGUsage.ComputeRead);
                            if (gi.FrameReceiverOffsetsRG.IsValid) p.Read(gi.FrameReceiverOffsetsRG, RGUsage.ComputeRead);
                            p.Read(gi.BlueNoiseRG, RGUsage.ComputeRead);
                            p.Read(_currRestirReservoirsRG, RGUsage.ComputeRead);
                            p.Read(_currRestirGeoRG, RGUsage.ComputeRead);
                            if (_pipeline._recordedRadCacheEnabled && _radCacheKeysRG.IsValid) p.ReadWrite(_radCacheKeysRG, RGUsage.ComputeReadWrite);
                            if (_pipeline._frameTlasRG.IsValid) p.Read(_pipeline._frameTlasRG, RGUsage.AccelerationStructureRead);
                            p.Write(gi.RawDiffRG, RGUsage.ComputeWrite);
                            p.Write(gi.RawSpecRG, RGUsage.ComputeWrite);
                        }
                    }
                    else
                    {
                        gi.SetupSharedResolve(builder, this);
                    }
                }

                gi.SetupPostResolve(builder, this);

                if (_pipeline._recordedRadCacheEnabled && _radCacheKeysRG.IsValid)
                {
                    if (_pipeline._recordedRadCacheUpdateActive && _radCacheProbeQueueRG.IsValid && _pipeline._frameTlasRG.IsValid)
                    {
                        RenderGraphPassBuilder p = builder.AddPass("World3D.TracerGi.RadCacheUpdate", PassRadCacheUpdate);
                        p.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                        p.Read(_pipeline._frameTlasRG, RGUsage.AccelerationStructureRead);
                        scene._gpu.ReadTables(builder, p, RGUsage.ComputeRead, materials: true);
                        scene._gpu.ReadAllGeometryPayloadPages(builder, p, RGUsage.ComputeRead);
                        p.Read(_radCacheProbeQueueRG, RGUsage.ComputeRead);
                        p.Read(_radCacheProbeCounterRG, RGUsage.ComputeRead);
                        p.ReadWrite(_radCacheKeysRG, RGUsage.ComputeReadWrite);
                        p.ReadWrite(_radCacheAccumRG, RGUsage.ComputeReadWrite);
                        if (_radCacheCountersRG.IsValid) p.ReadWrite(_radCacheCountersRG, RGUsage.ComputeReadWrite);
                    }
                    {
                        RenderGraphPassBuilder p = builder.AddPass("World3D.TracerGi.RadCacheInject", PassRadCacheInjectScreen);
                        p.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                        p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                        p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                        p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                        p.Read(gbuffer.Albedo, RGUsage.ComputeRead);
                        p.Read(gi.FrameOutputDiffuseRG, RGUsage.ComputeRead);
                        p.ReadWrite(_radCacheKeysRG, RGUsage.ComputeReadWrite);
                        p.ReadWrite(_radCacheAccumRG, RGUsage.ComputeReadWrite);
                        if (_radCacheCountersRG.IsValid) p.ReadWrite(_radCacheCountersRG, RGUsage.ComputeReadWrite);
                    }
                    {
                        RenderGraphPassBuilder p = builder.AddPass("World3D.TracerGi.RadCacheMaintain", PassRadCacheMaintain);
                        p.ReadWrite(_radCacheKeysRG, RGUsage.ComputeReadWrite);
                        p.ReadWrite(_radCacheAccumRG, RGUsage.ComputeReadWrite);
                        if (_radCacheCountersRG.IsValid) p.ReadWrite(_radCacheCountersRG, RGUsage.ComputeReadWrite);
                        p.ProducesOutput();
                    }
                }
            }

            void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
            {
                if (_pipeline._sharedGi.TryExecutePass(in context, passId))
                    return;

                switch (passId)
                {
                    case PassRadCacheClear: ExecuteRadCache(in context, mode: 0u); break;
                    case PassDirectRayGen: ExecuteDirectRayGen(in context); break;
                    case PassFallbackOctants: ExecuteFallbackOctants(in context); break;
                    case PassFallbackLegacy: ExecuteFallbackDirectOrLegacy(in context, mode: 1u); break;
                    case PassFallbackDirect: ExecuteFallbackDirectOrLegacy(in context, mode: 2u); break;
                    case PassRestirTemporal: ExecuteRestir(in context, mode: 0u); break;
                    case PassRestirSpatial: ExecuteRestir(in context, mode: 1u); break;
                    case PassRadCacheUpdate: ExecuteRadCacheUpdate(in context); break;
                    case PassRadCacheInjectScreen: ExecuteRadCache(in context, mode: 2u); break;
                    case PassRadCacheMaintain: ExecuteRadCache(in context, mode: 1u); break;
                }
            }

            private void DeclareFallbackSceneReads(RenderGraphBuilder builder, RenderGraphPassBuilder p)
            {
                World3DScene scene = _pipeline._scene;
                if (_pipeline._frameTlasRG.IsValid && scene._gpu.Directory != null)
                {
                    p.Read(_pipeline._frameTlasRG, RGUsage.AccelerationStructureRead);
                    scene._gpu.ReadTables(builder, p, RGUsage.ComputeRead, materials: true);
                    scene._gpu.ReadAllGeometryPayloadPages(builder, p, RGUsage.ComputeRead);
                }
                if (_radCacheKeysRG.IsValid) p.ReadWrite(_radCacheKeysRG, RGUsage.ComputeReadWrite);
                if (_radCacheAccumRG.IsValid) p.ReadWrite(_radCacheAccumRG, RGUsage.ComputeReadWrite);
                if (_radCacheProbeQueueRG.IsValid) p.ReadWrite(_radCacheProbeQueueRG, RGUsage.ComputeReadWrite);
                if (_radCacheProbeCounterRG.IsValid) p.ReadWrite(_radCacheProbeCounterRG, RGUsage.ComputeReadWrite);
                if (_radCacheCountersRG.IsValid) p.ReadWrite(_radCacheCountersRG, RGUsage.ComputeReadWrite);
            }

            private TracerGiBvhFallbackRoot CreateFallbackRoot(in RenderGraphContext context, uint mode, uint octantIndex)
            {
                World3DScene scene = _pipeline._scene;
                SharedGiController gi = _pipeline._sharedGi;
                GBufferTargets gbuffer = scene._gbufferTargets;
                GPUBufferView directory = scene._gpu.Directory?.View ?? default;
                bool useRestirDirect = !gi.Ssrtgi.Enabled && _pipeline._recordedRestirActive;
                uint maxRays = useRestirDirect ? 1u : (uint)gi.Ssrtgi.MaxRaysPerCell;
                bool writeReceiverOffsets = mode == 3u && gi.FrameReceiverOffsetsRG.IsValid;
                bool useReceiverHistory = writeReceiverOffsets && gi.UseReceiverHistory;
                uint restirFlags = (useRestirDirect ? 1u : 0u) | (useReceiverHistory ? 2u : 0u);
                bool writeTextures = mode is 1u or 2u || (mode == 3u && !useRestirDirect);

                return new TracerGiBvhFallbackRoot(
                    gi.FrameSlice.View,
                    _pipeline._frameTracerGi.View,
                    scene._frameViews.View,
                    directory,
                    gi.WorkCountersRG.IsValid ? context.GetBuffer(gi.WorkCountersRG).View : default,
                    (mode is 0u or 1u) && gi.BinMetaRG.IsValid ? context.GetBuffer(gi.BinMetaRG).View : default,
                    mode == 0u && gi.SortedMissSlotsRG.IsValid ? context.GetBuffer(gi.SortedMissSlotsRG).View : default,
                    mode == 1u && gi.LegacyCellsRG.IsValid ? context.GetBuffer(gi.LegacyCellsRG).View : default,
                    (mode is 0u or 3u) && gi.MissRequestsRG.IsValid ? context.GetBuffer(gi.MissRequestsRG).View : default,
                    (mode is 0u or 3u) && !useRestirDirect && gi.MissResultsRG.IsValid ? context.GetBuffer(gi.MissResultsRG).View : default,
                    (mode is 0u or 3u) && useRestirDirect && _restirInitReservoirsRG.IsValid ? context.GetBuffer(_restirInitReservoirsRG).View : default,
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                    (mode is 1u or 2u || writeReceiverOffsets) ? GPUTextureId.FromSampled(context.GetTexture(gbuffer.Material)) : GPUTextureId.Invalid,
                    writeReceiverOffsets ? gi.GetReceiverOffsetsStorage(in context) : gi.GetReceiverOffsets(in context),
                    writeTextures ? gi.RawDiffuseTexture.GetStorageId(0) : GPUTextureId.Invalid,
                    writeTextures ? gi.RawSpecularTexture.GetStorageId(0) : GPUTextureId.Invalid,
                    (mode != 0u && gi.FrameCoverageRG.IsValid) ? context.GetTexture(gi.FrameCoverageRG).StorageId : GPUTextureId.Invalid,
                    (mode == 3u && gi.CellFlagsRG.IsValid) ? context.GetTexture(gi.CellFlagsRG).StorageId : GPUTextureId.Invalid,
                    useReceiverHistory ? GPUTextureId.FromSampled(context.GetTexture(gbuffer.MotionVectors)) : GPUTextureId.Invalid,
                    useReceiverHistory ? GPUTextureId.FromSampled(context.GetTexture(gi.PrevGeometryRG)) : GPUTextureId.Invalid,
                    gi.Ssrtgi.MaxDistanceMeters,
                    maxRays,
                    mode,
                    octantIndex,
                    restirFlags);
            }

            private void ExecuteDirectRayGen(in RenderGraphContext context)
            {
                SharedGiController gi = _pipeline._sharedGi;
                Material fallback = !gi.HasWorkDiagnostics ? _pipeline._bvhFallbackMaterial! : _pipeline._bvhWorkFallbackMaterial!;
                TracerGiBvhFallbackRoot root = CreateFallbackRoot(in context, mode: 3u, octantIndex: 0u);
                Extent3D traceExt = gi.TraceExtent;
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(fallback, in root, new Extent3D((traceExt.X + 7u) / 8u, (traceExt.Y + 7u) / 8u, 1u));
            }

            private void ExecuteFallbackOctants(in RenderGraphContext context)
            {
                SharedGiController gi = _pipeline._sharedGi;
                Material fallback = !gi.HasWorkDiagnostics ? _pipeline._bvhFallbackMaterial! : _pipeline._bvhWorkFallbackMaterial!;
                GpuBuffer argBuffer = context.GetBuffer(gi.BinIndirectArgsRG);
                Tlas? tlas = _pipeline._bvh.ActiveTlas;

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                if (tlas != null)
                    compute.SetRayQueryScene(tlas);
                for (uint oct = 0u; oct < 8u; ++oct)
                {
                    TracerGiBvhFallbackRoot root = CreateFallbackRoot(in context, mode: 0u, octantIndex: oct);
                    compute.DispatchIndirect(fallback, in root, argBuffer.Slice((ulong)oct * 16UL, 12UL));
                }
            }

            private void ExecuteFallbackDirectOrLegacy(in RenderGraphContext context, uint mode)
            {
                SharedGiController gi = _pipeline._sharedGi;
                Material fallback = !gi.HasWorkDiagnostics ? _pipeline._bvhFallbackMaterial! : _pipeline._bvhWorkFallbackMaterial!;
                TracerGiBvhFallbackRoot root = CreateFallbackRoot(in context, mode, octantIndex: 0u);
                Tlas? tlas = _pipeline._bvh.ActiveTlas;

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                if (tlas != null)
                    compute.SetRayQueryScene(tlas);
                if (mode == 2u)
                {
                    Extent3D traceExt = gi.TraceExtent;
                    compute.Dispatch(fallback, in root, new Extent3D((traceExt.X + 7u) / 8u, (traceExt.Y + 7u) / 8u, 1u));
                }
                else
                {
                    compute.DispatchIndirect(fallback, in root, context.GetBuffer(gi.BinIndirectArgsRG).Slice(8UL * 16UL, 12UL));
                }
            }

            private void ExecuteRestir(in RenderGraphContext context, uint mode)
            {
                World3DScene scene = _pipeline._scene;
                SharedGiController gi = _pipeline._sharedGi;
                GBufferTargets gbuffer = scene._gbufferTargets;
                Extent3D traceExt = gi.TraceExtent;
                bool historyValid = _pipeline._recordedRestirHistoryValid;

                TracerGiRestirRoot root = new(
                    gi.FrameSlice.View,
                    _pipeline._frameTracerGi.View,
                    scene._frameViews.View,
                    mode == 0u && _restirInitReservoirsRG.IsValid ? context.GetBuffer(_restirInitReservoirsRG).View : default,
                    mode == 0u && _prevRestirReservoirsRG.IsValid ? context.GetBuffer(_prevRestirReservoirsRG).View : default,
                    context.GetBuffer(_currRestirReservoirsRG).View,
                    _pipeline._recordedPrevToCurrAnchorOffset,
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Material)),
                    mode == 0u ? GPUTextureId.FromSampled(context.GetTexture(gbuffer.MotionVectors)) : GPUTextureId.Invalid,
                    gi.GetReceiverOffsets(in context),
                    mode == 0u ? GPUTextureId.FromSampled(context.GetTexture(_prevRestirGeoRG)) : GPUTextureId.Invalid,
                    mode == 0u ? context.GetTexture(_currRestirGeoRG).GetStorageId(0) : GPUTextureId.FromSampled(context.GetTexture(_currRestirGeoRG)),
                    mode == 1u ? gi.RawDiffuseTexture.GetStorageId(0) : GPUTextureId.Invalid,
                    mode == 1u ? gi.RawSpecularTexture.GetStorageId(0) : GPUTextureId.Invalid,
                    mode,
                    historyValid ? 1u : 0u,
                    _pipeline._recordedRestirTemporalBlendSpeed,
                    0u,
                    0u,
                    0u);

                Tlas? tlas = mode == 1u ? _pipeline._bvh.ActiveTlas : null;
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                if (tlas != null)
                    compute.SetRayQueryScene(tlas);
                compute.Dispatch(_pipeline._restirShader!, in root, new Extent3D((traceExt.X + 7u) / 8u, (traceExt.Y + 7u) / 8u, 1u));
            }

            private void ExecuteRadCacheUpdate(in RenderGraphContext context)
            {
                Tlas? tlas = _pipeline._bvh.ActiveTlas;
                if (tlas == null)
                    return;

                World3DScene scene = _pipeline._scene;
                SharedGiController gi = _pipeline._sharedGi;
                GPUBufferView directory = scene._gpu.Directory?.View ?? default;
                TracerRadCacheUpdateRoot root = new(
                    gi.FrameSlice.View,
                    _pipeline._frameTracerGi.View,
                    scene._frameViews.View,
                    directory,
                    Math.Clamp(scene.Tracer.Gi.MaxTraceDistanceMeters, 1f, 4096f),
                    gi.FrameIndex,
                    0u,
                    0u);

                uint groupsX = (RadCacheMaxProbes + 63u) / 64u;
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.SetRayQueryScene(tlas);
                compute.Dispatch(_pipeline._radCacheUpdateShader!, in root, new Extent3D(groupsX, 1u, 1u));
            }

            private void ExecuteRadCache(in RenderGraphContext context, uint mode)
            {
                World3DScene scene = _pipeline._scene;
                SharedGiController gi = _pipeline._sharedGi;
                GBufferTargets gbuffer = scene._gbufferTargets;
                Extent2D viewport = context.Viewport;

                TracerRadianceCacheRoot root = new(
                    gi.FrameSlice.View,
                    _pipeline._frameTracerGi.View,
                    scene._frameViews.View,
                    mode == 2u ? GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)) : GPUTextureId.Invalid,
                    mode == 2u ? GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)) : GPUTextureId.Invalid,
                    mode == 2u ? GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)) : GPUTextureId.Invalid,
                    mode == 2u ? GPUTextureId.FromSampled(context.GetTexture(gi.FrameOutputDiffuseRG)) : GPUTextureId.Invalid,
                    mode == 2u ? GPUTextureId.FromSampled(context.GetTexture(gbuffer.Albedo)) : GPUTextureId.Invalid,
                    mode,
                    viewport.X,
                    viewport.Y,
                    _pipeline._radCacheFrameIndex,
                    0u);

                uint groupsX = mode == 2u
                    ? (((viewport.X + 1u) >> 1) * ((viewport.Y + 1u) >> 1) + 63u) / 64u
                    : (RadCacheSlotCount + 63u) / 64u;
                if (groupsX == 0u)
                    return;

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(_pipeline._radCacheShader!, in root, new Extent3D(groupsX, 1u, 1u));
            }
        }

        [StructLayout(LayoutKind.Explicit, Size = 112)]
        private readonly record struct TracerGiFrameGpu(
            [field: FieldOffset(0)] Vector4 SunColorAndMaxDistance,
            [field: FieldOffset(16)] Vector4 SunDirAndIntensity,
            [field: FieldOffset(32)] GPUBufferView CacheKeysAndState,
            [field: FieldOffset(40)] GPUBufferView CacheAccum,
            [field: FieldOffset(48)] GPUBufferView CacheCounters,
            [field: FieldOffset(56)] GPUBufferView PointLights,
            [field: FieldOffset(64)] GPUBufferView ProbeQueue,
            [field: FieldOffset(72)] GPUBufferView ProbeCounter,
            [field: FieldOffset(80)] uint PointLightCount,
            [field: FieldOffset(84)] uint CacheFrameIndex,
            [field: FieldOffset(88)] uint CacheMaxIdleFrames,
            [field: FieldOffset(92)] uint Flags,
            [field: FieldOffset(96)] float CacheEmaMaxSamples,
            [field: FieldOffset(100)] float CacheMinAlpha,
            [field: FieldOffset(104)] float MultiBounceIntensity,
            [field: FieldOffset(108)] uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private readonly record struct TracerRadianceCacheRoot(
            GPUBufferView SharedFrame, GPUBufferView TracerFrame, GPUBufferView Views,
            GPUTextureId DepthTex, GPUTextureId NormalTex, GPUTextureId EmissiveTex,
            GPUTextureId GiDiffuseTex, GPUTextureId AlbedoTex,
            uint Mode, uint Width, uint Height, uint FrameIndex, uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 48)]
        private readonly record struct TracerRadCacheUpdateRoot(
            GPUBufferView SharedFrame, GPUBufferView TracerFrame, GPUBufferView Views, GPUBufferView Directory,
            float MaxTraceDistance, uint FrameIndex, uint Reserved0, uint Reserved1);

        [StructLayout(LayoutKind.Sequential, Size = 152)]
        private readonly record struct TracerGiBvhFallbackRoot(
            GPUBufferView SharedFrame, GPUBufferView TracerFrame, GPUBufferView Views, GPUBufferView Directory,
            GPUBufferView WorkCounters, GPUBufferView BinMeta, GPUBufferView SortedMissSlots,
            GPUBufferView LegacyCells, GPUBufferView MissRequests, GPUBufferView MissResults, GPUBufferView OutReservoirs,
            GPUTextureId DepthTex, GPUTextureId NormalTex, GPUTextureId EmissiveTex, GPUTextureId MaterialTex,
            GPUTextureId ReceiverOffsets, GPUTextureId OutDiffuseTex, GPUTextureId OutSpecularTex,
            GPUTextureId OutCoverage, GPUTextureId OutCellFlags,
            GPUTextureId MotionTex, GPUTextureId PrevGeometryTex,
            float SsrtgiMaxDistance, uint MaxRaysPerCell, uint Mode, uint OctantIndex, uint RestirFlags);

        [StructLayout(LayoutKind.Sequential, Size = 128)]
        private readonly record struct TracerGiRestirRoot(
            GPUBufferView SharedFrame, GPUBufferView TracerFrame, GPUBufferView Views,
            GPUBufferView InitReservoirs, GPUBufferView PrevTemporalReservoirs, GPUBufferView CurrTemporalReservoirs,
            Vector4 PrevToCurrAnchorOffset,
            GPUTextureId DepthTex, GPUTextureId NormalTex, GPUTextureId EmissiveTex, GPUTextureId MaterialTex,
            GPUTextureId MotionTex, GPUTextureId ReceiverOffsets,
            GPUTextureId PrevGeoTex, GPUTextureId CurrGeoTex,
            GPUTextureId OutDiffuseTex, GPUTextureId OutSpecularTex,
            uint Mode, uint HistoryValid, float TemporalBlendSpeed, uint Reserved0, uint Reserved1, uint Reserved2);
    }
}
