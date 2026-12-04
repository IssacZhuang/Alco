using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using GpuBuffer = Alco.Graphics.Buffer;

namespace Alco.World3D;

[StructLayout(LayoutKind.Sequential, Size = 100)]
internal readonly record struct SharedGiDemosaicRoot(
    GPUTextureId DepthTex, GPUTextureId NormalTex, GPUTextureId MotionTex, GPUTextureId MaterialTex,
    GPUTextureId RawDiffuseTex, GPUTextureId RawSpecularTex,
    GPUTextureId PrevHistoryDiffuseTex, GPUTextureId PrevHistorySpecularTex, GPUTextureId PrevGeometryTex,
    GPUTextureId OutDiffuseTex, GPUTextureId OutSpecularTex, GPUTextureId OutGeometryTex,
    uint TraceWidth, uint TraceHeight, uint FullWidth, uint FullHeight,
    uint HalfResMode, uint FrameIndex, float TemporalBlendAlpha, GPUTextureId EmissiveTex, GPUTextureId OutNormalResponseTex,
    uint InterleavedDiffuse, GPUTextureId ReceiverOffsets, GPUTextureId PrevMomentsTex, GPUTextureId OutMomentsTex);

[StructLayout(LayoutKind.Sequential, Size = 104)]
internal readonly record struct SharedGiUpsampleRoot(
    GPUTextureId DepthTex, GPUTextureId NormalTex,
    GPUTextureId HalfDiffuseTex, GPUTextureId HalfSpecularTex,
    GPUTextureId OutDiffuseTex, GPUTextureId OutSpecularTex,
    uint FullWidth, uint FullHeight, uint HalfWidth, uint HalfHeight,
    uint FrameIndex, GPUTextureId EmissiveTex, GPUTextureId NormalResponseTex,
    GPUTextureId MotionTex, GPUTextureId MaterialTex,
    GPUTextureId PrevHistoryDiffuseTex, GPUTextureId PrevHistorySpecularTex, GPUTextureId PrevGeometryTex,
    GPUTextureId OutGeometryTex, float TemporalBlendAlpha, GPUBufferView Views, uint InterleavedDiffuse, GPUTextureId ReceiverOffsets,
    GPUTextureId PrevMomentsTex, GPUTextureId OutMomentsTex);

public sealed partial class World3DScene
{
    private readonly record struct SharedGiConfig(
        bool Enabled,
        bool SsrtgiEnabled,
        bool SsrtgiOnly,
        bool SsrtgiReference,
        bool SsrtgiWorkDiagnostics,
        float SsrtgiMaxDistanceMeters,
        int SsrtgiRaysPerReceiver,
        bool SsrtgiAdaptiveRayBudget,
        bool SsrtgiBounceMipEnabled,
        bool SsrtgiSvgfEnabled,
        int SsrtgiAtrousIterations,
        bool HalfResolutionTrace,
        bool BentConesEnabled,
        float BentConeRadiusMeters,
        float BentConeSpecularOcclusion,
        float EmissiveBoost,
        float IndirectDiffuseIntensity,
        float IndirectSpecularIntensity,
        float TemporalBlendSpeed,
        bool ForceHistoryReset,
        bool StochasticDiffuse);

    private sealed class SharedGiController : IDisposable
    {
        public const int PassBlueNoise = 2;
        public const int PassTrace = 21;
        public const int PassDemosaic = 22;
        public const int PassUpsample = 23;
        public const int PassBinClear = 30;
        public const int PassBinHistogram = 31;
        public const int PassBinPrefixSum = 32;
        public const int PassBinScatter = 33;
        public const int PassBentConesTrace = 37;
        public const int PassBentConesFilter = 38;
        public const int PassSharedResolve = 39;
        public const int PassBounceMipBase = 100;
        public const int PassAtrousBase = 200;

        private readonly World3DScene _scene;
        private readonly Texture?[] _historyDiffuse = new Texture?[2];
        private readonly Texture?[] _historySpecular = new Texture?[2];
        private readonly Texture?[] _historyGeometry = new Texture?[2];
        private readonly Texture?[] _historyMoments = new Texture?[2];

        private bool _shadersLoaded;
        private Shader? _blueNoiseShader;
        private Shader? _bounceMipShader;
        private Material? _traceMaterial;
        private Material? _workTraceMaterial;
        private Shader? _binRaysShader;
        private Shader? _sharedResolveShader;
        private Shader? _demosaicShader;
        private Shader? _upsampleShader;
        private Shader? _atrousShader;
        private Shader? _bentConesShader;

        private Texture? _blueNoise;
        private Texture? _rawDiffuse;
        private Texture? _rawSpecular;
        private Texture? _ssrtgiCoverage;
        private GpuBuffer? _ssrtgiWorkCounters;

        private bool _blueNoiseDirty = true;
        private ulong _submittedFrames;
        private ulong _submittedHistoryFrame;
        private Extent2D _submittedViewport;
        private bool _submittedHalfRes;
        private bool _submittedWorkValid;
        private SsrtgiTraceState _submittedSsrtgi;

        private bool _recordedEnabled;
        private bool _recordedBentConesEnabled;
        private bool _recordedHalfRes;
        private bool _recordedHistoryCompatible;
        private bool _recordedCollectWork;
        private bool _recordedHistoryFromAtrous0;
        private int _recordedBinRaysPerCell = 1;
        private float _recordedTemporalAlpha = 1f;
        private float _recordedEmissiveBoost = 1f;
        private float _recordedIndirectDiffuseScale = 1f;
        private float _recordedIndirectSpecularScale = 1f;
        private float _recordedBentConeRadiusMeters = 1f;
        private float _recordedBentConeSpecOccScale = 1f;
        private uint _recordedBounceMipCount = 1u;
        private SsrtgiTraceState _recordedSsrtgi;
        private BufferSlice _frameSharedGi;

        private RGTexture _frameBounceSourceRG;
        private RGTexture _frameDirectBaseRG;
        private RGTexture _frameReceiverOffsetsRG;
        private RGTexture _frameCoverageRG;
        private RGTexture _frameBentConesRG;
        private RGTexture _frameRawDiffuseRG;
        private RGTexture _frameOutputDiffuseRG;
        private RGTexture _frameOutputSpecularRG;

        private RGTexture _blueNoiseRG;
        private RGTexture _rawDiffRG;
        private RGTexture _rawSpecRG;
        private RGTexture _cellFlagsRG;
        private RGTexture _prevHistDiffRG;
        private RGTexture _prevHistSpecRG;
        private RGTexture _prevGeometryRG;
        private RGTexture _prevHistMomentsRG;
        private RGTexture _currHistDiffRG;
        private RGTexture _currHistSpecRG;
        private RGTexture _currGeometryRG;
        private RGTexture _currHistMomentsRG;
        private RGTexture _preAtrousDiffRG;
        private RGTexture _temporalDiffOutRG;
        private RGTexture _spatialDiffRG;
        private RGTexture _spatialSpecRG;
        private RGTexture _normalResponseRG;
        private RGTexture _bentConesRawRG;
        private RGTexture _bentConesFilteredRG;
        private readonly RGTexture[] _svgfDiffRG = new RGTexture[2];

        private RGBuffer _missRequestsRG;
        private RGBuffer _missResultsRG;
        private RGBuffer _binMetaRG;
        private RGBuffer _sortedMissSlotsRG;
        private RGBuffer _legacyCellsRG;
        private RGBuffer _binIndirectArgsRG;
        private RGBuffer _workCountersRG;

        public SharedGiController(World3DScene scene)
        {
            _scene = scene;
        }

        public bool Enabled => _recordedEnabled;
        public bool BentConesEnabled => _recordedBentConesEnabled;
        public bool HalfRes => _recordedHalfRes;
        public bool HistoryCompatible => _recordedHistoryCompatible;
        public bool SubmittedHalfRes => _submittedHalfRes;
        public bool HasWorkDiagnostics => _ssrtgiWorkCounters != null;
        public bool SsrtgiMatchesSubmitted => _recordedSsrtgi == _submittedSsrtgi;
        public float TemporalAlpha => _recordedTemporalAlpha;
        public float EmissiveBoost => _recordedEmissiveBoost;
        public float IndirectDiffuseScale => _recordedIndirectDiffuseScale;
        public float IndirectSpecularScale => _recordedIndirectSpecularScale;
        public float BentConeSpecOccScale => _recordedBentConeSpecOccScale;
        public uint FrameIndex => (uint)((_submittedFrames + 1u) & 1023u);
        public SsrtgiTraceState Ssrtgi => _recordedSsrtgi;
        public BufferSlice FrameSlice => _frameSharedGi;
        public Extent3D TraceExtent => _rawDiffuse?.Extent ?? default;
        public Texture BlueNoiseTexture => _blueNoise!;
        public Texture RawDiffuseTexture => _rawDiffuse!;
        public Texture RawSpecularTexture => _rawSpecular!;

        public RGTexture FrameBounceSourceRG => _frameBounceSourceRG;
        public RGTexture FrameDirectBaseRG => _frameDirectBaseRG;
        public RGTexture FrameReceiverOffsetsRG => _frameReceiverOffsetsRG;
        public RGTexture FrameCoverageRG => _frameCoverageRG;
        public RGTexture FrameBentConesRG => _frameBentConesRG;
        public RGTexture FrameRawDiffuseRG => _frameRawDiffuseRG;
        public RGTexture FrameOutputDiffuseRG => _frameOutputDiffuseRG;
        public RGTexture FrameOutputSpecularRG => _frameOutputSpecularRG;

        public RGTexture BlueNoiseRG => _blueNoiseRG;
        public RGTexture RawDiffRG => _rawDiffRG;
        public RGTexture RawSpecRG => _rawSpecRG;
        public RGTexture CellFlagsRG => _cellFlagsRG;
        public RGTexture PrevGeometryRG => _prevGeometryRG;
        public RGTexture PrevHistMomentsRG => _prevHistMomentsRG;
        public bool UseReceiverHistory => _recordedHistoryCompatible && _submittedHalfRes && _recordedTemporalAlpha < 0.999f;
        public bool CanReadPrevMoments => _recordedHistoryCompatible && _recordedSsrtgi.SvgfEnabled && _prevHistMomentsRG.IsValid;
        public RGBuffer MissRequestsRG => _missRequestsRG;
        public RGBuffer MissResultsRG => _missResultsRG;
        public RGBuffer BinMetaRG => _binMetaRG;
        public RGBuffer SortedMissSlotsRG => _sortedMissSlotsRG;
        public RGBuffer LegacyCellsRG => _legacyCellsRG;
        public RGBuffer BinIndirectArgsRG => _binIndirectArgsRG;
        public RGBuffer WorkCountersRG => _workCountersRG;

        private int PreviousHistorySlot => 1 - (int)(_submittedFrames & 1u);

        public static int NormalizeRays(int rays) => rays <= 2 ? 2 : (rays <= 4 ? 4 : 8);

        public void Invalidate()
        {
            _submittedHistoryFrame = 0;
        }

        public void PrepareFrame(RenderContext context, Extent2D viewport, in SharedGiConfig config, float deltaTime)
        {
            _recordedEnabled = false;
            _recordedBentConesEnabled = false;
            _recordedHalfRes = false;
            _recordedHistoryCompatible = false;
            _recordedCollectWork = false;
            _recordedBounceMipCount = 1u;
            _recordedSsrtgi = default;
            _frameSharedGi = default;
            _frameBounceSourceRG = default;
            _frameDirectBaseRG = default;
            _frameReceiverOffsetsRG = default;
            _frameCoverageRG = default;
            _frameBentConesRG = default;
            _frameRawDiffuseRG = default;
            _frameOutputDiffuseRG = default;
            _frameOutputSpecularRG = default;

            bool renderGi = _scene._recordedWorld && config.Enabled && viewport.X > 0 && viewport.Y > 0;
            bool collectCoverage = renderGi && config.SsrtgiEnabled && _scene.LightingDebugView == World3DLightingDebugView.SsrtgiCoverage;
            bool collectWork = renderGi && config.SsrtgiWorkDiagnostics && _scene._system.ActiveBackend != GraphicsBackend.NoGPU;
            if (!collectCoverage)
            {
                _ssrtgiCoverage?.Dispose();
                _ssrtgiCoverage = null;
            }
            if (!collectWork)
            {
                _ssrtgiWorkCounters?.Dispose();
                _ssrtgiWorkCounters = null;
            }
            if (!renderGi)
                return;

            EnsureShaders();
            EnsureResources(viewport, config.HalfResolutionTrace);
            if (collectCoverage)
            {
                _ssrtgiCoverage ??= _scene._system.CreateTexture(new TextureDesc
                {
                    Extent = _rawDiffuse!.Extent,
                    Format = Format.R32Float,
                    Usage = TextureUsage.Sampled | TextureUsage.Storage | TextureUsage.TransferSource,
                });
            }
            if (collectWork)
            {
                _workTraceMaterial ??= CreateCollectWorkMaterial<GiTraceRoot>(_traceMaterial!.Shader, collectWork: true);
                BufferSlice zeros = context.UploadTransient(default(World3DSsrtgiWork));
                _ssrtgiWorkCounters ??= _scene._system.CreateBuffer(zeros.SizeBytes, MemoryType.GpuOnly);
                _scene._gpu.AddCopy(zeros, _ssrtgiWorkCounters);
            }

            _recordedEnabled = true;
            _recordedBentConesEnabled = config.BentConesEnabled;
            _recordedHalfRes = config.HalfResolutionTrace;
            _recordedCollectWork = collectWork;
            _recordedEmissiveBoost = MathF.Max(0f, config.EmissiveBoost);
            _recordedIndirectDiffuseScale = MathF.Max(0f, config.IndirectDiffuseIntensity);
            _recordedIndirectSpecularScale = MathF.Max(0f, config.IndirectSpecularIntensity);
            _recordedBentConeRadiusMeters = Math.Max(0.05f, config.BentConeRadiusMeters);
            _recordedBentConeSpecOccScale = Math.Clamp(config.BentConeSpecularOcclusion, 0f, 1f);

            int maxRaysPerCell = config.SsrtgiReference ? 8 : NormalizeRays(config.SsrtgiRaysPerReceiver);
            _recordedSsrtgi = new SsrtgiTraceState(
                config.SsrtgiEnabled,
                config.SsrtgiEnabled && config.SsrtgiOnly,
                config.SsrtgiReference,
                Math.Clamp(config.SsrtgiMaxDistanceMeters, 0.05f, 32f),
                maxRaysPerCell,
                config.SsrtgiAdaptiveRayBudget,
                config.SsrtgiBounceMipEnabled,
                config.SsrtgiSvgfEnabled,
                Math.Clamp(config.SsrtgiAtrousIterations, 0, 4),
                config.StochasticDiffuse);

            _recordedHistoryCompatible = _scene.LastRecordedMotionHistoryValid && !config.ForceHistoryReset
                && _submittedHistoryFrame != 0 && _submittedHistoryFrame == _scene._recordedFrame - 1
                && _submittedViewport == viewport && _submittedHalfRes == _recordedHalfRes
                && _submittedSsrtgi.MatchesHistory(in _recordedSsrtgi);

            float dt = Math.Clamp(deltaTime, 0f, 0.05f);
            float blendSpeed = Math.Clamp(config.TemporalBlendSpeed, 0.25f, 60f);
            _recordedTemporalAlpha = _recordedHistoryCompatible ? Math.Clamp(1f - MathF.Exp(-blendSpeed * dt), 0.02f, 1f) : 1f;

            ref readonly DeferredLightingRoot env = ref _scene.EnsureDeferredEnvironment();
            Extent3D traceExt = _rawDiffuse!.Extent;
            SharedGiFrameGpu sharedFrame = new(
                new Vector4(env.SkyHorizonAndDiscBrightness.X, env.SkyHorizonAndDiscBrightness.Y, env.SkyHorizonAndDiscBrightness.Z, env.Sky.W),
                new Vector4(env.SkyZenith.X, env.SkyZenith.Y, env.SkyZenith.Z, FrameIndex),
                GPUTextureId.FromSampled(_blueNoise!),
                _recordedHalfRes ? 1u : 0u,
                traceExt.X,
                traceExt.Y,
                viewport.X,
                viewport.Y,
                _recordedEmissiveBoost,
                0u);
            _frameSharedGi = context.UploadTransient(in sharedFrame);
        }

        public void ReconcileFrame(bool submitted)
        {
            if (!submitted)
            {
                _submittedHistoryFrame = 0;
                _submittedWorkValid = false;
                return;
            }
            _submittedSsrtgi = _recordedSsrtgi;
            _submittedWorkValid = _recordedEnabled && _recordedCollectWork;
            if (!_recordedEnabled)
            {
                _submittedHistoryFrame = 0;
                return;
            }
            _blueNoiseDirty = false;
            ++_submittedFrames;
            _submittedViewport = _scene._graph.Viewport;
            _submittedHalfRes = _recordedHalfRes;
            _submittedHistoryFrame = _scene._recordedFrame;
        }

        public bool TryReadCoverage(out float screenWeight)
        {
            screenWeight = 0f;
            if (!_scene._submittedWorld || _submittedHistoryFrame == 0 || !_frameCoverageRG.IsValid || _ssrtgiCoverage == null)
                return false;

            int length = checked((int)(_ssrtgiCoverage.Extent.X * _ssrtgiCoverage.Extent.Y));
            float[] buffer = ArrayPool<float>.Shared.Rent(length);
            try
            {
                Span<float> weights = buffer.AsSpan(0, length);
                _scene._system.ReadTexture(_ssrtgiCoverage, MemoryMarshal.AsBytes(weights));
                double sum = 0;
                int receivers = 0;
                foreach (float weight in weights)
                {
                    if (weight < 0f)
                        continue;
                    sum += weight;
                    ++receivers;
                }
                if (receivers == 0)
                    return false;
                screenWeight = (float)(sum / receivers);
                return true;
            }
            finally
            {
                ArrayPool<float>.Shared.Return(buffer);
            }
        }

        public bool TryReadWork(out World3DSsrtgiWork work)
        {
            work = default;
            if (!_scene._submittedWorld || !_submittedWorkValid || !_frameRawDiffuseRG.IsValid || _ssrtgiWorkCounters == null)
                return false;

            _scene._system.ReadBuffer(_ssrtgiWorkCounters, MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref work, 1)));
            return true;
        }

        public void ImportPreviousDiffuse(RenderGraphBuilder builder, out RGTexture diffuse, out RGTexture geometry)
        {
            int previous = PreviousHistorySlot;
            diffuse = builder.ImportTexture(_historyDiffuse[previous]!, "World3D.Gi.PrevHistDiff");
            geometry = builder.ImportTexture(_historyGeometry[previous]!, "World3D.Gi.PrevGeometry");
        }

        public void ResetDeferredDirect()
        {
            _frameBounceSourceRG = default;
            _frameDirectBaseRG = default;
            _frameReceiverOffsetsRG = default;
        }

        public void SetupDeferredDirect(RenderGraphBuilder builder, RenderGraphPassBuilder pass, RGTexture hdr,
            out RGTexture previousGiDiffuse, out RGTexture previousGiGeometry)
        {
            previousGiDiffuse = default;
            previousGiGeometry = default;
            GBufferTargets gbuffer = _scene._gbufferTargets;
            Extent3D extent = builder.GetExtent(gbuffer.Depth);

            _frameDirectBaseRG = hdr;
            uint bounceMips = (_recordedSsrtgi.Enabled && _recordedSsrtgi.BounceMipEnabled)
                ? Math.Min(5u, ComputeMipCount(new Extent2D(extent.X, extent.Y))) : 1u;
            _recordedBounceMipCount = bounceMips;
            _frameBounceSourceRG = builder.CreateTexture(new RGTextureDesc
            {
                Name = "World3D.BounceSource",
                Extent = extent,
                Format = Format.Rgba16Float,
                MipLevels = bounceMips,
            });
            pass.Write(_frameBounceSourceRG, RGUsage.ComputeWrite);
            if (_recordedHalfRes)
            {
                _frameReceiverOffsetsRG = builder.CreateTexture(new RGTextureDesc
                {
                    Name = "World3D.Ssrtgi.ReceiverOffsets",
                    Extent = _rawDiffuse!.Extent,
                    Format = Format.R8Uint,
                });
                pass.Write(_frameReceiverOffsetsRG, RGUsage.ComputeWrite);
            }
            if (_recordedHistoryCompatible)
            {
                ImportPreviousDiffuse(builder, out previousGiDiffuse, out previousGiGeometry);
                pass.Read(previousGiDiffuse, RGUsage.ComputeRead);
                pass.Read(previousGiGeometry, RGUsage.ComputeRead);
                pass.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
            }
        }

        public void EnsureReceiverOffsets(RenderGraphBuilder builder)
        {
            if (!_recordedHalfRes || _frameReceiverOffsetsRG.IsValid)
                return;
            _frameReceiverOffsetsRG = builder.CreateTexture(new RGTextureDesc
            {
                Name = "World3D.Ssrtgi.ReceiverOffsets",
                Extent = _rawDiffuse!.Extent,
                Format = Format.R8Uint,
            });
        }

        public void SetupDeferredCompositeReads(RenderGraphPassBuilder pass)
        {
            if (_frameOutputDiffuseRG.IsValid)
                pass.Read(_frameOutputDiffuseRG, RGUsage.ComputeRead);
            if (!_recordedSsrtgi.Only && _frameOutputSpecularRG.IsValid)
                pass.Read(_frameOutputSpecularRG, RGUsage.ComputeRead);
            if (_frameRawDiffuseRG.IsValid)
                pass.Read(_frameRawDiffuseRG, RGUsage.ComputeRead);
            if (_frameCoverageRG.IsValid)
                pass.Read(_frameCoverageRG, RGUsage.ComputeRead);
            if (_frameBentConesRG.IsValid)
                pass.Read(_frameBentConesRG, RGUsage.ComputeRead);
        }

        public void ApplyDeferredDirectRoot(in RenderGraphContext context, ref DeferredLightingRoot root,
            RGTexture previousGiDiffuse, RGTexture previousGiGeometry)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            root.ReceiverOffsets = _frameReceiverOffsetsRG.IsValid
                ? context.GetTexture(_frameReceiverOffsetsRG).StorageId : GPUTextureId.Invalid;
            root.BounceSource = context.GetTexture(_frameBounceSourceRG).GetStorageId(0);
            root.EmissiveBoost = _recordedEmissiveBoost;
            root.TraceFrameIndex = FrameIndex;
            if (!_recordedHistoryCompatible)
                return;

            root.GiDiffuse = context.GetTexture(previousGiDiffuse).SampledId;
            root.PreviousGiGeometry = context.GetTexture(previousGiGeometry).SampledId;
            root.MotionVectors = context.GetTexture(gbuffer.MotionVectors).SampledId;
            root.GiFlags = _submittedHalfRes ? 2u : 0u;
            if (_submittedHalfRes && _recordedTemporalAlpha < 0.999f)
                root.GiFlags |= 4u;
        }

        public void ApplyDeferredCompositeRoot(in RenderGraphContext context, ref DeferredLightingRoot root, float specularScale)
        {
            root.ReceiverOffsets = GPUTextureId.Invalid;
            if (_frameCoverageRG.IsValid)
                root.SsrtgiCoverage = context.GetTexture(_frameCoverageRG).SampledId;
            if (_frameBentConesRG.IsValid)
            {
                root.BentCones = context.GetTexture(_frameBentConesRG).SampledId;
                root.BentConeSpecOccScale = _recordedBentConeSpecOccScale;
            }
            if (!_recordedEnabled || !_frameOutputDiffuseRG.IsValid)
                return;

            root.GiFlags = 1u;
            root.GiDiffuse = context.GetTexture(_frameOutputDiffuseRG).SampledId;
            root.GiDiffuseScale = _recordedIndirectDiffuseScale;
            if (!_recordedSsrtgi.Only && _frameOutputSpecularRG.IsValid)
            {
                root.GiSpecular = context.GetTexture(_frameOutputSpecularRG).SampledId;
                root.GiSpecularScale = MathF.Max(0f, specularScale);
            }
            if (_frameRawDiffuseRG.IsValid)
                root.GiRawDiffuse = context.GetTexture(_frameRawDiffuseRG).SampledId;
        }

        public void ResetFrameHandles()
        {
            _recordedHistoryFromAtrous0 = false;
            _recordedBinRaysPerCell = 1;
            _preAtrousDiffRG = default;
            _temporalDiffOutRG = default;
            _cellFlagsRG = default;
            _prevHistMomentsRG = default;
            _currHistMomentsRG = default;
            _bentConesRawRG = default;
            _bentConesFilteredRG = default;
            _svgfDiffRG[0] = default;
            _svgfDiffRG[1] = default;
            _missRequestsRG = default;
            _missResultsRG = default;
            _binMetaRG = default;
            _sortedMissSlotsRG = default;
            _legacyCellsRG = default;
            _binIndirectArgsRG = default;
            _workCountersRG = default;
        }

        public void SetupCommonTextures(RenderGraphBuilder builder)
        {
            _blueNoiseRG = builder.ImportTexture(_blueNoise!, "World3D.Gi.BlueNoise");
            _rawDiffRG = builder.ImportTexture(_rawDiffuse!, "World3D.Gi.RawDiffuse");
            _rawSpecRG = builder.ImportTexture(_rawSpecular!, "World3D.Gi.RawSpecular");
            int prevH = PreviousHistorySlot;
            int currH = 1 - prevH;
            _currHistDiffRG = builder.ImportTexture(_historyDiffuse[currH]!, "World3D.Gi.CurrHistDiff");
            _currHistSpecRG = builder.ImportTexture(_historySpecular[currH]!, "World3D.Gi.CurrHistSpec");
            _currGeometryRG = builder.ImportTexture(_historyGeometry[currH]!, "World3D.Gi.CurrGeometry");
            _currHistMomentsRG = builder.ImportTexture(_historyMoments[currH]!, "World3D.Gi.CurrMoments");
            ImportPreviousDiffuse(builder, out _prevHistDiffRG, out _prevGeometryRG);
            _prevHistSpecRG = builder.ImportTexture(_historySpecular[prevH]!, "World3D.Gi.PrevHistSpec");
            _prevHistMomentsRG = builder.ImportTexture(_historyMoments[prevH]!, "World3D.Gi.PrevMoments");
            if (_ssrtgiWorkCounters is { } workBuf)
                _workCountersRG = builder.ImportBuffer(workBuf, "World3D.Ssrtgi.WorkCounters");
        }

        public void SetupBinningBuffers(RenderGraphBuilder builder, int raysPerCell)
        {
            Extent3D traceExt = builder.GetExtent(_rawDiffRG);
            ulong traceCells = (ulong)traceExt.X * traceExt.Y;
            int clampedRays = Math.Clamp(raysPerCell, 1, 8);
            _recordedBinRaysPerCell = clampedRays;
            ulong totalSlots = Math.Max(1UL, traceCells * (ulong)clampedRays);
            _cellFlagsRG = builder.CreateTexture(new RGTextureDesc { Name = "World3D.Gi.CellFlags", Extent = traceExt, Format = Format.R8Uint });
            _missRequestsRG = builder.CreateBuffer(new RGBufferDesc { Name = "World3D.Gi.MissRequests", SizeBytes = totalSlots * 8UL });
            _missResultsRG = builder.CreateBuffer(new RGBufferDesc { Name = "World3D.Gi.MissResults", SizeBytes = totalSlots * 8UL });
            _binMetaRG = builder.CreateBuffer(new RGBufferDesc { Name = "World3D.Gi.BinMeta", SizeBytes = 128UL });
            _sortedMissSlotsRG = builder.CreateBuffer(new RGBufferDesc { Name = "World3D.Gi.SortedMiss", SizeBytes = totalSlots * 4UL });
            _legacyCellsRG = builder.CreateBuffer(new RGBufferDesc { Name = "World3D.Gi.LegacyCells", SizeBytes = Math.Max(4UL, traceCells * 4UL) });
            _binIndirectArgsRG = builder.CreateBuffer(new RGBufferDesc { Name = "World3D.Gi.BinArgs", SizeBytes = 9UL * 16UL });
        }

        public void SetupBinningPasses(RenderGraphBuilder builder, IRenderGraphNode owner)
        {
            {
                RenderGraphPassBuilder p = builder.AddPass("World3D.Gi.BinClear", owner, PassBinClear);
                p.Write(_binMetaRG, RGUsage.ComputeWrite);
            }
            {
                RenderGraphPassBuilder p = builder.AddPass("World3D.Gi.BinHist", owner, PassBinHistogram);
                p.Read(_cellFlagsRG, RGUsage.ComputeRead);
                p.Read(_missRequestsRG, RGUsage.ComputeRead);
                p.ReadWrite(_binMetaRG, RGUsage.ComputeReadWrite);
                p.Write(_legacyCellsRG, RGUsage.ComputeWrite);
            }
            {
                RenderGraphPassBuilder p = builder.AddPass("World3D.Gi.BinPrefix", owner, PassBinPrefixSum);
                p.ReadWrite(_binMetaRG, RGUsage.ComputeReadWrite);
                p.Write(_binIndirectArgsRG, RGUsage.ComputeWrite);
            }
            {
                RenderGraphPassBuilder p = builder.AddPass("World3D.Gi.BinScatter", owner, PassBinScatter);
                p.Read(_cellFlagsRG, RGUsage.ComputeRead);
                p.Read(_missRequestsRG, RGUsage.ComputeRead);
                p.ReadWrite(_binMetaRG, RGUsage.ComputeReadWrite);
                p.Write(_sortedMissSlotsRG, RGUsage.ComputeWrite);
            }
        }

        public void SetupPreFallback(RenderGraphBuilder builder, IRenderGraphNode owner)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            if (_blueNoiseDirty)
            {
                RenderGraphPassBuilder p = builder.AddPass("World3D.Gi.BlueNoise", owner, PassBlueNoise);
                p.Write(_blueNoiseRG, RGUsage.ComputeWrite);
                p.ProducesOutput();
            }

            if (_recordedSsrtgi.Enabled && _recordedBounceMipCount > 1u)
            {
                for (uint mip = 1; mip < _recordedBounceMipCount; ++mip)
                {
                    RenderGraphPassBuilder p = builder.AddPass($"World3D.Gi.BounceMip{mip}", owner, PassBounceMipBase + (int)(mip - 1));
                    p.ReadWrite(_frameBounceSourceRG, RGUsage.ComputeReadWrite);
                }
            }

            if (_recordedSsrtgi.Enabled && _ssrtgiCoverage is { } coverage)
                _frameCoverageRG = builder.ImportTexture(coverage, "World3D.Ssrtgi.Coverage");

            if (_recordedSsrtgi.Enabled && !_recordedSsrtgi.Only)
            {
                SetupBinningBuffers(builder, _recordedSsrtgi.MaxRaysPerCell);

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Gi.Trace", owner, PassTrace);
                    if (_workCountersRG.IsValid) p.ReadWrite(_workCountersRG, RGUsage.ComputeReadWrite);
                    p.Read(builder.ImportBuffer(_scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                    p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                    p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                    p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                    p.Read(_frameBounceSourceRG, RGUsage.ComputeRead);
                    p.Read(_scene._frameCurrHiZ, RGUsage.ComputeRead);
                    p.Read(_blueNoiseRG, RGUsage.ComputeRead);
                    if (_frameReceiverOffsetsRG.IsValid) p.Read(_frameReceiverOffsetsRG, RGUsage.ComputeRead);
                    if (_recordedHistoryCompatible && _recordedSsrtgi.SvgfEnabled) p.Read(_prevHistMomentsRG, RGUsage.ComputeRead);
                    if (_frameCoverageRG.IsValid) p.Write(_frameCoverageRG, RGUsage.ComputeWrite);
                    p.Write(_cellFlagsRG, RGUsage.ComputeWrite);
                    p.Write(_missRequestsRG, RGUsage.ComputeWrite);
                    p.Write(_missResultsRG, RGUsage.ComputeWrite);
                    p.Write(_rawDiffRG, RGUsage.ComputeWrite);
                    p.Write(_rawSpecRG, RGUsage.ComputeWrite);
                }
                SetupBinningPasses(builder, owner);
            }
            else if (_recordedSsrtgi.Enabled)
            {
                RenderGraphPassBuilder p = builder.AddPass("World3D.Gi.TraceOnly", owner, PassTrace);
                if (_workCountersRG.IsValid) p.ReadWrite(_workCountersRG, RGUsage.ComputeReadWrite);
                p.Read(builder.ImportBuffer(_scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                p.Read(_frameBounceSourceRG, RGUsage.ComputeRead);
                p.Read(_scene._frameCurrHiZ, RGUsage.ComputeRead);
                p.Read(_blueNoiseRG, RGUsage.ComputeRead);
                if (_frameReceiverOffsetsRG.IsValid) p.Read(_frameReceiverOffsetsRG, RGUsage.ComputeRead);
                if (_recordedHistoryCompatible && _recordedSsrtgi.SvgfEnabled) p.Read(_prevHistMomentsRG, RGUsage.ComputeRead);
                if (_frameCoverageRG.IsValid) p.Write(_frameCoverageRG, RGUsage.ComputeWrite);
                p.Write(_rawDiffRG, RGUsage.ComputeWrite);
                p.Write(_rawSpecRG, RGUsage.ComputeWrite);
            }
        }

        public void SetupSharedResolve(RenderGraphBuilder builder, IRenderGraphNode owner)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            RenderGraphPassBuilder p = builder.AddPass("World3D.Gi.Resolve", owner, PassSharedResolve);
            p.Read(builder.ImportBuffer(_scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
            p.Read(_missResultsRG, RGUsage.ComputeRead);
            p.Read(_cellFlagsRG, RGUsage.ComputeRead);
            p.Read(gbuffer.Depth, RGUsage.ComputeRead);
            p.Read(gbuffer.Normal, RGUsage.ComputeRead);
            p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
            p.Read(gbuffer.Material, RGUsage.ComputeRead);
            if (_frameReceiverOffsetsRG.IsValid) p.Read(_frameReceiverOffsetsRG, RGUsage.ComputeRead);
            p.Read(_blueNoiseRG, RGUsage.ComputeRead);
            p.ReadWrite(_rawDiffRG, RGUsage.ComputeReadWrite);
            p.ReadWrite(_rawSpecRG, RGUsage.ComputeReadWrite);
        }

        public void SetupPostResolve(RenderGraphBuilder builder, IRenderGraphNode owner)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            int atrousIters = _recordedSsrtgi.SvgfEnabled ? _recordedSsrtgi.AtrousIterations : 0;
            int atrousPasses = _recordedSsrtgi.ReblurMode && atrousIters == 3 ? 4 : atrousIters;
            bool feedHistoryFromAtrous0 = _recordedSsrtgi.SvgfEnabled && atrousPasses > 0;
            _recordedHistoryFromAtrous0 = feedHistoryFromAtrous0;

            RGTexture temporalDiffOutRG = _currHistDiffRG;
            if (feedHistoryFromAtrous0)
            {
                _preAtrousDiffRG = builder.CreateTexture(new RGTextureDesc
                {
                    Name = "World3D.Gi.PreAtrousDiffuse",
                    Extent = builder.GetExtent(_currHistDiffRG),
                    Format = Format.Rgba16Float,
                });
                temporalDiffOutRG = _preAtrousDiffRG;
            }
            _temporalDiffOutRG = temporalDiffOutRG;

            RenderGraphPassBuilder demosaic = builder.AddPass("World3D.Gi.Demosaic", owner, PassDemosaic);
            demosaic.Read(gbuffer.Depth, RGUsage.ComputeRead);
            demosaic.Read(gbuffer.Normal, RGUsage.ComputeRead);
            demosaic.Read(gbuffer.Emissive, RGUsage.ComputeRead);
            demosaic.Read(_rawDiffRG, RGUsage.ComputeRead);
            demosaic.Read(_rawSpecRG, RGUsage.ComputeRead);

            RenderGraphPassBuilder temporal = demosaic;
            if (_recordedHalfRes)
            {
                RGTextureDesc spatialDesc = new() { Extent = builder.GetExtent(_rawDiffRG), Format = Format.Rgba16Float };
                _spatialDiffRG = builder.CreateTexture(spatialDesc with { Name = "World3D.Gi.SpatialDiffuse" });
                _spatialSpecRG = builder.CreateTexture(spatialDesc with { Name = "World3D.Gi.SpatialSpecular" });
                _normalResponseRG = builder.CreateTexture(spatialDesc with { Name = "World3D.Gi.NormalResponse" });
                if (_frameReceiverOffsetsRG.IsValid)
                    demosaic.Read(_frameReceiverOffsetsRG, RGUsage.ComputeRead);
                demosaic.Write(_spatialDiffRG, RGUsage.ComputeWrite);
                demosaic.Write(_spatialSpecRG, RGUsage.ComputeWrite);
                demosaic.Write(_normalResponseRG, RGUsage.ComputeWrite);

                temporal = builder.AddPass("World3D.Gi.Upsample", owner, PassUpsample);
                temporal.Read(builder.ImportBuffer(_scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                temporal.Read(gbuffer.Depth, RGUsage.ComputeRead);
                temporal.Read(gbuffer.Normal, RGUsage.ComputeRead);
                temporal.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                temporal.Read(_spatialDiffRG, RGUsage.ComputeRead);
                temporal.Read(_spatialSpecRG, RGUsage.ComputeRead);
                temporal.Read(_normalResponseRG, RGUsage.ComputeRead);
                if (_frameReceiverOffsetsRG.IsValid)
                    temporal.Read(_frameReceiverOffsetsRG, RGUsage.ComputeRead);
            }
            temporal.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
            temporal.Read(gbuffer.Material, RGUsage.ComputeRead);
            temporal.Read(_prevHistDiffRG, RGUsage.ComputeRead);
            temporal.Read(_prevHistSpecRG, RGUsage.ComputeRead);
            temporal.Read(_prevGeometryRG, RGUsage.ComputeRead);
            if (_recordedSsrtgi.SvgfEnabled)
            {
                if (_recordedHistoryCompatible)
                    temporal.Read(_prevHistMomentsRG, RGUsage.ComputeRead);
                temporal.Write(_currHistMomentsRG, RGUsage.ComputeWrite);
            }
            temporal.Write(temporalDiffOutRG, RGUsage.ComputeWrite);
            temporal.Write(_currHistSpecRG, RGUsage.ComputeWrite);
            temporal.Write(_currGeometryRG, RGUsage.ComputeWrite);
            temporal.ProducesOutput();

            _frameOutputDiffuseRG = _currHistDiffRG;
            _frameOutputSpecularRG = _currHistSpecRG;
            _frameRawDiffuseRG = _rawDiffRG;

            if (atrousPasses > 0)
            {
                Extent3D fullExt = builder.GetExtent(_currHistDiffRG);
                if (feedHistoryFromAtrous0)
                {
                    if (atrousPasses > 1)
                        _svgfDiffRG[0] = builder.CreateTexture(new RGTextureDesc { Name = "World3D.Gi.SvgfDiffA", Extent = fullExt, Format = Format.Rgba16Float });
                    if (atrousPasses > 2)
                        _svgfDiffRG[1] = builder.CreateTexture(new RGTextureDesc { Name = "World3D.Gi.SvgfDiffB", Extent = fullExt, Format = Format.Rgba16Float });

                    RGTexture currSrc = _preAtrousDiffRG;
                    for (int iter = 0; iter < atrousPasses; ++iter)
                    {
                        RGTexture currDst = iter == 0 ? _currHistDiffRG : _svgfDiffRG[(iter - 1) & 1];
                        RenderGraphPassBuilder p = builder.AddPass($"World3D.Gi.Atrous{iter}", owner, PassAtrousBase + iter);
                        p.Read(builder.ImportBuffer(_scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                        p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                        p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                        p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                        p.Read(_currHistMomentsRG, RGUsage.ComputeRead);
                        p.Read(currSrc, RGUsage.ComputeRead);
                        p.Write(currDst, RGUsage.ComputeWrite);
                        if (iter == 0)
                            p.ProducesOutput();
                        currSrc = currDst;
                    }
                    _frameOutputDiffuseRG = currSrc;
                }
                else
                {
                    _svgfDiffRG[0] = builder.CreateTexture(new RGTextureDesc { Name = "World3D.Gi.SvgfDiffA", Extent = fullExt, Format = Format.Rgba16Float });
                    if (atrousPasses > 1)
                        _svgfDiffRG[1] = builder.CreateTexture(new RGTextureDesc { Name = "World3D.Gi.SvgfDiffB", Extent = fullExt, Format = Format.Rgba16Float });

                    RGTexture currSrc = _currHistDiffRG;
                    for (int iter = 0; iter < atrousPasses; ++iter)
                    {
                        RGTexture currDst = _svgfDiffRG[iter & 1];
                        RenderGraphPassBuilder p = builder.AddPass($"World3D.Gi.Atrous{iter}", owner, PassAtrousBase + iter);
                        p.Read(builder.ImportBuffer(_scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                        p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                        p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                        p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                        p.Read(_currHistMomentsRG, RGUsage.ComputeRead);
                        p.Read(currSrc, RGUsage.ComputeRead);
                        p.Write(currDst, RGUsage.ComputeWrite);
                        currSrc = currDst;
                    }
                    _frameOutputDiffuseRG = currSrc;
                }
            }

            if (_recordedBentConesEnabled)
            {
                Extent3D fullExt = builder.GetExtent(gbuffer.Depth);
                _bentConesRawRG = builder.CreateTexture(new RGTextureDesc { Name = "World3D.BentCones.Raw", Extent = fullExt, Format = Format.Rgba8Unorm });
                _bentConesFilteredRG = builder.CreateTexture(new RGTextureDesc { Name = "World3D.BentCones", Extent = fullExt, Format = Format.Rgba8Unorm });

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.BentCones.Trace", owner, PassBentConesTrace);
                    p.Read(builder.ImportBuffer(_scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                    p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                    p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                    if (_scene._frameCurrHiZ.IsValid)
                        p.Read(_scene._frameCurrHiZ, RGUsage.ComputeRead);
                    p.Write(_bentConesRawRG, RGUsage.ComputeWrite);
                }
                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.BentCones.Filter", owner, PassBentConesFilter);
                    p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                    p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                    p.Read(_bentConesRawRG, RGUsage.ComputeRead);
                    p.Write(_bentConesFilteredRG, RGUsage.ComputeWrite);
                }
                _frameBentConesRG = _bentConesFilteredRG;
            }
        }

        public bool TryExecutePass(in RenderGraphContext context, int passId)
        {
            if (passId >= PassAtrousBase && passId < PassAtrousBase + 16)
            {
                ExecuteAtrous(in context, passId - PassAtrousBase);
                return true;
            }
            if (passId >= PassBounceMipBase && passId < PassBounceMipBase + 16)
            {
                ExecuteBounceMip(in context, (uint)(passId - PassBounceMipBase + 1));
                return true;
            }
            switch (passId)
            {
                case PassBlueNoise: ExecuteBlueNoise(in context); return true;
                case PassTrace: ExecuteTrace(in context); return true;
                case PassBinClear: ExecuteBinRays(in context, 0u); return true;
                case PassBinHistogram: ExecuteBinRays(in context, 1u); return true;
                case PassBinPrefixSum: ExecuteBinRays(in context, 2u); return true;
                case PassBinScatter: ExecuteBinRays(in context, 3u); return true;
                case PassSharedResolve: ExecuteSharedResolve(in context); return true;
                case PassDemosaic: ExecuteDemosaic(in context); return true;
                case PassUpsample: ExecuteUpsample(in context); return true;
                case PassBentConesTrace: ExecuteBentCones(in context, 0u); return true;
                case PassBentConesFilter: ExecuteBentCones(in context, 1u); return true;
                default: return false;
            }
        }

        public GPUTextureId GetReceiverOffsets(in RenderGraphContext context) => _frameReceiverOffsetsRG.IsValid
            ? context.GetTexture(_frameReceiverOffsetsRG).SampledId : GPUTextureId.Invalid;

        public GPUTextureId GetReceiverOffsetsStorage(in RenderGraphContext context) => _frameReceiverOffsetsRG.IsValid
            ? context.GetTexture(_frameReceiverOffsetsRG).StorageId : GPUTextureId.Invalid;

        public void Dispose()
        {
            _blueNoise?.Dispose(); _blueNoise = null;
            DisposeScreenTextures();
            _ssrtgiWorkCounters?.Dispose(); _ssrtgiWorkCounters = null;
            _traceMaterial = null;
            _workTraceMaterial = null;
        }

        private void EnsureShaders()
        {
            if (_shadersLoaded)
                return;

            ShaderSystem shaders = _scene._system.Shaders;
            ShaderCompiler compiler = shaders.Compiler;
            compiler.RegisterVirtualModule("World3DGiCommon", "World3DGiCommon.slang", ReadWorldShader("World3DGiCommon"));
            IReadOnlyList<ShaderTypeLayout> commonTypes = compiler.LoadModuleFromSource(
                "World3DGiCommon", "World3DGiCommon.slang", ReadWorldShader("World3DGiCommon")).GetTypes();
            GpuStore.ValidateLayout<SharedGiFrameGpu>(commonTypes.First(t => t.TypeName == "World3DSharedGiFrameGpu"));

            _blueNoiseShader = _scene.LoadSceneCompute<GiBlueNoiseRoot>("World3DGiBlueNoise");
            _bounceMipShader = _scene.LoadSceneCompute<GiBounceMipRoot>("World3DGiBounceMip");
            const string traceModule = "World3DGiTrace";
            Shader traceShader = shaders.GetShaderFromSource(traceModule, traceModule + ".slang", ReadWorldShader(traceModule), ShaderKind.Compute);
            _traceMaterial = CreateCollectWorkMaterial<GiTraceRoot>(traceShader, collectWork: false);
            _binRaysShader = _scene.LoadSceneCompute<GiBinRaysRoot>("World3DGiBinRays");
            _sharedResolveShader = _scene.LoadSceneCompute<GiResolveRoot>("World3DGiResolve");
            _demosaicShader = _scene.LoadSceneCompute<SharedGiDemosaicRoot>("World3DGiDemosaic");
            _upsampleShader = _scene.LoadSceneCompute<SharedGiUpsampleRoot>("World3DGiUpsample");
            _atrousShader = _scene.LoadSceneCompute<GiAtrousRoot>("World3DGiAtrous");
            _bentConesShader = _scene.LoadSceneCompute<BentConesRoot>("World3DBentCones");
            _shadersLoaded = true;
        }

        public static Material CreateCollectWorkMaterial<TRoot>(Shader shader, bool collectWork) where TRoot : unmanaged
        {
            Material material = shader.CreateMaterial(collectWork ? shader.Name + ":Work" : shader.Name, collectWork);
            ValidateRoot<TRoot>(material.Reflection.Root
                ?? throw new InvalidOperationException($"{material.Name} did not reflect a root layout."));
            return material;
        }

        private void EnsureResources(Extent2D viewport, bool halfRes)
        {
            RenderingSystem system = _scene._system;
            if (_blueNoise == null)
            {
                _blueNoise = system.CreateTexture(new TextureDesc
                {
                    Type = TextureType.TwoD,
                    Extent = new Extent3D(64, 64, 1),
                    MipLevels = 1,
                    LayerCount = 1,
                    Format = Format.Rgba16Float,
                    Usage = TextureUsage.Sampled | TextureUsage.Storage,
                });
                _blueNoiseDirty = true;
            }

            Extent3D fullExtent = new(viewport.X, viewport.Y, 1);
            Extent3D traceExtent = halfRes ? new Extent3D((viewport.X + 1) / 2, (viewport.Y + 1) / 2, 1) : fullExtent;
            Format geometryFormat = halfRes ? Format.Rgba8Unorm : Format.Rgba16Float;
            // Odd/even viewports can share a trace extent; at 1x1 only the geometry format distinguishes the modes.
            if (_rawDiffuse?.Extent == traceExtent && _historyGeometry[^1] is { } geometry
                && geometry.Extent == fullExtent && geometry.Format == geometryFormat)
                return;

            DisposeScreenTextures();
            TextureDesc historyDesc = new()
            {
                Extent = fullExtent,
                Format = Format.Rgba16Float,
                Usage = TextureUsage.Sampled | TextureUsage.Storage,
            };
            TextureDesc traceDesc = historyDesc with { Extent = traceExtent };
            TextureDesc geometryDesc = historyDesc with { Format = geometryFormat };
            _rawDiffuse = system.CreateTexture(traceDesc);
            _rawSpecular = system.CreateTexture(traceDesc);
            for (int i = 0; i < _historyDiffuse.Length; ++i)
            {
                _historyDiffuse[i] = system.CreateTexture(historyDesc);
                _historySpecular[i] = system.CreateTexture(historyDesc);
                _historyGeometry[i] = system.CreateTexture(geometryDesc);
                _historyMoments[i] = system.CreateTexture(historyDesc);
            }
        }

        private void DisposeScreenTextures()
        {
            _rawDiffuse?.Dispose(); _rawDiffuse = null;
            _rawSpecular?.Dispose(); _rawSpecular = null;
            _ssrtgiCoverage?.Dispose(); _ssrtgiCoverage = null;
            _submittedHistoryFrame = 0;
            for (int i = 0; i < _historyDiffuse.Length; ++i)
            {
                _historyDiffuse[i]?.Dispose(); _historyDiffuse[i] = null;
                _historySpecular[i]?.Dispose(); _historySpecular[i] = null;
                _historyGeometry[i]?.Dispose(); _historyGeometry[i] = null;
                _historyMoments[i]?.Dispose(); _historyMoments[i] = null;
            }
        }

        private void ExecuteBlueNoise(in RenderGraphContext context)
        {
            GiBlueNoiseRoot root = new(_blueNoise!.GetStorageId(0), 64u, 1u, 0u);
            using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
            compute.Dispatch(_blueNoiseShader!, in root, new Extent3D(8u, 8u, 1u));
        }

        private void ExecuteBounceMip(in RenderGraphContext context, uint dstMip)
        {
            Texture bounceTex = context.GetTexture(_frameBounceSourceRG);
            uint srcMip = dstMip - 1u;
            Extent3D baseExt = bounceTex.Desc.Extent;
            uint srcW = Math.Max(1u, baseExt.X >> (int)srcMip);
            uint srcH = Math.Max(1u, baseExt.Y >> (int)srcMip);
            uint dstW = Math.Max(1u, baseExt.X >> (int)dstMip);
            uint dstH = Math.Max(1u, baseExt.Y >> (int)dstMip);

            GiBounceMipRoot root = new(
                GPUTextureId.FromSampled(bounceTex),
                bounceTex.GetStorageId(dstMip),
                srcW, srcH, dstW, dstH, srcMip, 0u);
            using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
            compute.Dispatch(_bounceMipShader!, in root, new Extent3D((dstW + 7u) / 8u, (dstH + 7u) / 8u, 1u));
        }

        private void ExecuteTrace(in RenderGraphContext context)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            Extent3D traceExt = _rawDiffuse!.Extent;
            bool usePrevMoments = _recordedHistoryCompatible && _recordedSsrtgi.SvgfEnabled && _prevHistMomentsRG.IsValid;
            bool hybrid = _recordedSsrtgi.Enabled && !_recordedSsrtgi.Only;

            GiTraceRoot root = new(
                _frameSharedGi.View,
                _scene._frameViews.View,
                _workCountersRG.IsValid ? context.GetBuffer(_workCountersRG).View : default,
                hybrid ? context.GetBuffer(_missRequestsRG).View : default,
                hybrid ? context.GetBuffer(_missResultsRG).View : default,
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                GPUTextureId.FromSampled(context.GetTexture(_frameBounceSourceRG)),
                GPUTextureId.FromSampled(context.GetTexture(_scene._frameCurrHiZ)),
                GetReceiverOffsets(in context),
                usePrevMoments ? GPUTextureId.FromSampled(context.GetTexture(_prevHistMomentsRG)) : GPUTextureId.Invalid,
                _rawDiffuse!.GetStorageId(0),
                _rawSpecular!.GetStorageId(0),
                _frameCoverageRG.IsValid ? context.GetTexture(_frameCoverageRG).StorageId : GPUTextureId.Invalid,
                _cellFlagsRG.IsValid ? context.GetTexture(_cellFlagsRG).StorageId : GPUTextureId.Invalid,
                _recordedSsrtgi.Flags,
                _recordedSsrtgi.MaxDistanceMeters,
                _scene._recordedHiZMipCount,
                _recordedBounceMipCount,
                (uint)_recordedSsrtgi.MaxRaysPerCell);

            Material trace = _ssrtgiWorkCounters == null ? _traceMaterial! : _workTraceMaterial!;
            using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
            compute.Dispatch(trace, in root, new Extent3D((traceExt.X + 7u) / 8u, (traceExt.Y + 7u) / 8u, 1u));
        }

        private void ExecuteBinRays(in RenderGraphContext context, uint mode)
        {
            Extent3D traceExt = _rawDiffuse!.Extent;
            GiBinRaysRoot root = new(
                context.GetBuffer(_missRequestsRG).View,
                context.GetBuffer(_binMetaRG).View,
                context.GetBuffer(_sortedMissSlotsRG).View,
                context.GetBuffer(_legacyCellsRG).View,
                context.GetBuffer(_binIndirectArgsRG).View,
                GPUTextureId.FromSampled(context.GetTexture(_cellFlagsRG)),
                traceExt.X,
                traceExt.Y,
                (uint)Math.Clamp(_recordedBinRaysPerCell, 1, 8),
                mode,
                0u);

            Extent3D groups = (mode == 0u || mode == 2u)
                ? new Extent3D(1u, 1u, 1u)
                : new Extent3D((traceExt.X + 7u) / 8u, (traceExt.Y + 7u) / 8u, 1u);
            using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
            compute.Dispatch(_binRaysShader!, in root, groups);
        }

        private void ExecuteSharedResolve(in RenderGraphContext context)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            Extent3D traceExt = _rawDiffuse!.Extent;
            GiResolveRoot root = new(
                _frameSharedGi.View,
                _scene._frameViews.View,
                context.GetBuffer(_missResultsRG).View,
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Material)),
                GetReceiverOffsets(in context),
                GPUTextureId.FromSampled(context.GetTexture(_cellFlagsRG)),
                _rawDiffuse!.GetStorageId(0),
                _rawSpecular!.GetStorageId(0),
                (uint)Math.Clamp(_recordedBinRaysPerCell, 1, 8),
                0u);

            using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
            compute.Dispatch(_sharedResolveShader!, in root, new Extent3D((traceExt.X + 7u) / 8u, (traceExt.Y + 7u) / 8u, 1u));
        }

        private void ExecuteDemosaic(in RenderGraphContext context)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            Extent3D traceExt = context.GetExtent(_rawDiffRG);
            Extent2D fullExt = context.Viewport;
            bool halfRes = _recordedHalfRes;

            SharedGiDemosaicRoot root = new(
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                halfRes ? GPUTextureId.Invalid : GPUTextureId.FromSampled(context.GetTexture(gbuffer.MotionVectors)),
                halfRes ? GPUTextureId.Invalid : GPUTextureId.FromSampled(context.GetTexture(gbuffer.Material)),
                GPUTextureId.FromSampled(context.GetTexture(_rawDiffRG)),
                GPUTextureId.FromSampled(context.GetTexture(_rawSpecRG)),
                halfRes ? GPUTextureId.Invalid : GPUTextureId.FromSampled(context.GetTexture(_prevHistDiffRG)),
                halfRes ? GPUTextureId.Invalid : GPUTextureId.FromSampled(context.GetTexture(_prevHistSpecRG)),
                halfRes ? GPUTextureId.Invalid : GPUTextureId.FromSampled(context.GetTexture(_prevGeometryRG)),
                context.GetTexture(halfRes ? _spatialDiffRG : _temporalDiffOutRG).GetStorageId(0),
                context.GetTexture(halfRes ? _spatialSpecRG : _currHistSpecRG).GetStorageId(0),
                halfRes ? GPUTextureId.Invalid : context.GetTexture(_currGeometryRG).GetStorageId(0),
                traceExt.X,
                traceExt.Y,
                fullExt.X,
                fullExt.Y,
                halfRes ? 1u : 0u,
                FrameIndex,
                _recordedTemporalAlpha,
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                halfRes ? context.GetTexture(_normalResponseRG).GetStorageId(0) : GPUTextureId.Invalid,
                _recordedSsrtgi.InterleavedDiffuse,
                GetReceiverOffsets(in context),
                (!halfRes && _recordedHistoryCompatible && _recordedSsrtgi.SvgfEnabled)
                    ? GPUTextureId.FromSampled(context.GetTexture(_prevHistMomentsRG)) : GPUTextureId.Invalid,
                (!halfRes && _recordedSsrtgi.SvgfEnabled)
                    ? context.GetTexture(_currHistMomentsRG).GetStorageId(0) : GPUTextureId.Invalid);

            using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
            compute.Dispatch(_demosaicShader!, in root, new Extent3D((traceExt.X + 7u) / 8u, (traceExt.Y + 7u) / 8u, 1u));
        }

        private void ExecuteUpsample(in RenderGraphContext context)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            Extent2D fullExt = context.Viewport;
            Extent3D halfExt = context.GetExtent(_spatialDiffRG);

            SharedGiUpsampleRoot root = new(
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                GPUTextureId.FromSampled(context.GetTexture(_spatialDiffRG)),
                GPUTextureId.FromSampled(context.GetTexture(_spatialSpecRG)),
                context.GetTexture(_temporalDiffOutRG).GetStorageId(0),
                context.GetTexture(_currHistSpecRG).GetStorageId(0),
                fullExt.X,
                fullExt.Y,
                halfExt.X,
                halfExt.Y,
                FrameIndex,
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                GPUTextureId.FromSampled(context.GetTexture(_normalResponseRG)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.MotionVectors)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Material)),
                GPUTextureId.FromSampled(context.GetTexture(_prevHistDiffRG)),
                GPUTextureId.FromSampled(context.GetTexture(_prevHistSpecRG)),
                GPUTextureId.FromSampled(context.GetTexture(_prevGeometryRG)),
                context.GetTexture(_currGeometryRG).GetStorageId(0),
                _recordedTemporalAlpha,
                _scene._frameViews.View,
                _recordedSsrtgi.InterleavedDiffuse,
                GetReceiverOffsets(in context),
                (_recordedHistoryCompatible && _recordedSsrtgi.SvgfEnabled)
                    ? GPUTextureId.FromSampled(context.GetTexture(_prevHistMomentsRG)) : GPUTextureId.Invalid,
                _recordedSsrtgi.SvgfEnabled
                    ? context.GetTexture(_currHistMomentsRG).GetStorageId(0) : GPUTextureId.Invalid);

            using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
            compute.Dispatch(_upsampleShader!, in root, new Extent3D((fullExt.X + 7u) / 8u, (fullExt.Y + 7u) / 8u, 1u));
        }

        private void ExecuteAtrous(in RenderGraphContext context, int passIndex)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            Extent2D fullExt = context.Viewport;
            RGTexture src;
            RGTexture dst;
            if (_recordedHistoryFromAtrous0)
            {
                src = passIndex == 0 ? _preAtrousDiffRG : (passIndex == 1 ? _currHistDiffRG : _svgfDiffRG[(passIndex - 2) & 1]);
                dst = passIndex == 0 ? _currHistDiffRG : _svgfDiffRG[(passIndex - 1) & 1];
            }
            else
            {
                src = passIndex == 0 ? _currHistDiffRG : _svgfDiffRG[(passIndex - 1) & 1];
                dst = _svgfDiffRG[passIndex & 1];
            }

            uint atrousFlags = (_recordedSsrtgi.ReblurMode ? 1u : 0u) | ((FrameIndex & 1023u) << 8);
            GiAtrousRoot root = new(
                _scene._frameViews.View,
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                GPUTextureId.FromSampled(context.GetTexture(_currHistMomentsRG)),
                GPUTextureId.FromSampled(context.GetTexture(src)),
                context.GetTexture(dst).GetStorageId(0),
                fullExt.X,
                fullExt.Y,
                1u << passIndex,
                (uint)passIndex,
                atrousFlags);

            using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
            compute.Dispatch(_atrousShader!, in root, new Extent3D((fullExt.X + 7u) / 8u, (fullExt.Y + 7u) / 8u, 1u));
        }

        private void ExecuteBentCones(in RenderGraphContext context, uint mode)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            Extent2D fullExt = context.Viewport;
            bool hasHiZ = _scene._frameCurrHiZ.IsValid && _scene._recordedHiZMipCount > 0;

            BentConesRoot root = new(
                _scene._frameViews.View,
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                GPUTextureId.Invalid,
                mode == 0u && hasHiZ ? GPUTextureId.FromSampled(context.GetTexture(_scene._frameCurrHiZ)) : GPUTextureId.Invalid,
                mode == 1u ? GPUTextureId.FromSampled(context.GetTexture(_bentConesRawRG)) : GPUTextureId.Invalid,
                context.GetTexture(mode == 0u ? _bentConesRawRG : _bentConesFilteredRG).GetStorageId(0),
                fullExt.X,
                fullExt.Y,
                hasHiZ ? _scene._recordedHiZMipCount : 0u,
                FrameIndex,
                mode,
                _recordedBentConeRadiusMeters);

            using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
            compute.Dispatch(_bentConesShader!, in root, new Extent3D((fullExt.X + 7u) / 8u, (fullExt.Y + 7u) / 8u, 1u));
        }

        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private readonly record struct SharedGiFrameGpu(
            [field: FieldOffset(0)] Vector4 SkyHorizonAndAmbientFloor,
            [field: FieldOffset(16)] Vector4 SkyZenithAndFrameIndex,
            [field: FieldOffset(32)] GPUTextureId BlueNoiseTex,
            [field: FieldOffset(36)] uint HalfResMode,
            [field: FieldOffset(40)] uint TraceWidth,
            [field: FieldOffset(44)] uint TraceHeight,
            [field: FieldOffset(48)] uint FullWidth,
            [field: FieldOffset(52)] uint FullHeight,
            [field: FieldOffset(56)] float EmissiveBoost,
            [field: FieldOffset(60)] uint Flags);

        [StructLayout(LayoutKind.Sequential, Size = 16)]
        private readonly record struct GiBlueNoiseRoot(GPUTextureId OutputLut, uint Size, uint Seed, uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 32)]
        private readonly record struct GiBounceMipRoot(
            GPUTextureId SrcTex, GPUTextureId DstTex,
            uint SrcWidth, uint SrcHeight, uint DstWidth, uint DstHeight,
            uint SrcMip, uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 104)]
        private readonly record struct GiTraceRoot(
            GPUBufferView Frame, GPUBufferView Views, GPUBufferView WorkCounters,
            GPUBufferView MissRequests, GPUBufferView MissResults,
            GPUTextureId DepthTex, GPUTextureId NormalTex, GPUTextureId EmissiveTex,
            GPUTextureId BounceSource, GPUTextureId HiZ, GPUTextureId ReceiverOffsets, GPUTextureId PrevMomentsTex,
            GPUTextureId OutDiffuseTex, GPUTextureId OutSpecularTex, GPUTextureId OutCoverage, GPUTextureId OutCellFlags,
            uint SsrtgiFlags, float SsrtgiMaxDistance, uint HiZMipCount, uint BounceMipCount, uint MaxRaysPerCell);

        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private readonly record struct GiBinRaysRoot(
            GPUBufferView MissRequests, GPUBufferView BinMeta, GPUBufferView SortedMissSlots,
            GPUBufferView LegacyCells, GPUBufferView IndirectArgs,
            GPUTextureId CellFlagsTex, uint TraceWidth, uint TraceHeight,
            uint MaxRaysPerCell, uint Mode, uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private readonly record struct GiResolveRoot(
            GPUBufferView Frame, GPUBufferView Views, GPUBufferView MissResults,
            GPUTextureId DepthTex, GPUTextureId NormalTex, GPUTextureId EmissiveTex, GPUTextureId MaterialTex,
            GPUTextureId ReceiverOffsets, GPUTextureId CellFlagsTex,
            GPUTextureId OutDiffuseTex, GPUTextureId OutSpecularTex,
            uint MaxRaysPerCell, uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 52)]
        private readonly record struct GiAtrousRoot(
            GPUBufferView Views, GPUTextureId DepthTex, GPUTextureId NormalTex, GPUTextureId EmissiveTex,
            GPUTextureId MomentsTex, GPUTextureId SrcDiffuseTex, GPUTextureId DstDiffuseTex,
            uint Width, uint Height, uint StepSize, uint PassIndex, uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 56)]
        private readonly record struct BentConesRoot(
            GPUBufferView Views, GPUTextureId DepthTex, GPUTextureId NormalTex, GPUTextureId EmissiveTex,
            GPUTextureId HiZ, GPUTextureId SrcBentConesTex, GPUTextureId OutBentConesTex,
            uint Width, uint Height, uint HiZMipCount, uint FrameIndex, uint Mode, float RadiusMeters);
    }

    private readonly record struct SsrtgiTraceState(
        bool Enabled, bool Only, bool Reference, float MaxDistanceMeters,
        int MaxRaysPerCell, bool AdaptiveRayBudget, bool BounceMipEnabled, bool SvgfEnabled, int AtrousIterations,
        bool StochasticDiffuse)
    {
        /// <summary>Gets the mode bits consumed by the diffuse tracer.</summary>
        public uint Flags => (Enabled ? 1u : 0u) | (Only ? 2u : 0u) | (Reference ? 4u : 0u) | (AdaptiveRayBudget ? 8u : 0u);

        /// <summary>Gets whether ReBLUR-style geometry-normal multi-scale denoising is active.</summary>
        public bool ReblurMode => StochasticDiffuse && SvgfEnabled && !Only;

        /// <summary>Gets whether reconstruction uses the bounds for spatially interleaved screen directions.</summary>
        public uint InterleavedDiffuse => ((Enabled || StochasticDiffuse) ? 1u : 0u) | (ReblurMode ? 2u : 0u);

        /// <summary>Gets whether two states are compatible for temporal history reuse.</summary>
        public bool MatchesHistory(in SsrtgiTraceState other) =>
            Enabled == other.Enabled && Only == other.Only && Reference == other.Reference
            && MaxDistanceMeters == other.MaxDistanceMeters && MaxRaysPerCell == other.MaxRaysPerCell
            && StochasticDiffuse == other.StochasticDiffuse;
    }
}
