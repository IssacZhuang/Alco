using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using GpuBuffer = Alco.Graphics.Buffer;

namespace Alco.World3D;

[StructLayout(LayoutKind.Sequential, Size = 92)]
internal readonly record struct RasterGiDemosaicRoot(
    GPUTextureId DepthTex, GPUTextureId NormalTex, GPUTextureId MotionTex, GPUTextureId MaterialTex,
    GPUTextureId RawDiffuseTex, GPUTextureId RawSpecularTex,
    GPUTextureId PrevHistoryDiffuseTex, GPUTextureId PrevHistorySpecularTex, GPUTextureId PrevGeometryTex,
    GPUTextureId OutDiffuseTex, GPUTextureId OutSpecularTex, GPUTextureId OutGeometryTex,
    uint TraceWidth, uint TraceHeight, uint FullWidth, uint FullHeight,
    uint HalfResMode, uint FrameIndex, float TemporalBlendAlpha, GPUTextureId EmissiveTex, GPUTextureId OutNormalResponseTex,
    uint InterleavedDiffuse, GPUTextureId ReceiverOffsets);

[StructLayout(LayoutKind.Sequential, Size = 96)]
internal readonly record struct RasterGiUpsampleRoot(
    GPUTextureId DepthTex, GPUTextureId NormalTex,
    GPUTextureId HalfDiffuseTex, GPUTextureId HalfSpecularTex,
    GPUTextureId OutDiffuseTex, GPUTextureId OutSpecularTex,
    uint FullWidth, uint FullHeight, uint HalfWidth, uint HalfHeight,
    uint FrameIndex, GPUTextureId EmissiveTex, GPUTextureId NormalResponseTex,
    GPUTextureId MotionTex, GPUTextureId MaterialTex,
    GPUTextureId PrevHistoryDiffuseTex, GPUTextureId PrevHistorySpecularTex, GPUTextureId PrevGeometryTex,
    GPUTextureId OutGeometryTex, float TemporalBlendAlpha, GPUBufferView Views, uint InterleavedDiffuse, GPUTextureId ReceiverOffsets);

public sealed partial class World3DScene
{
    private sealed partial class RasterLightingPipeline
    {
        private const int VoxelMaxCandidates = 16384;
        private const int VoxelMaxChunks = 131072;
        private const int VoxelPoolStateUints = 12;
        private const ulong VoxelCountersBytes = 40;
        private const uint VoxelIndirectStride = 16;
        private const int VoxelMaxEvictBoxes = 128;

        private readonly World3DVoxelClipmap _voxelClipmap = new();
        private readonly List<StaticDirtyBounds> _dirtyVoxelStaticBounds = [];
        private readonly List<MipDispatchDesc> _voxelMipDispatches = [];
        private readonly List<uint> _activeSurfaceBuckets = [];
        private readonly Dictionary<string, Shader> _voxelSurfaceShaders = new(StringComparer.Ordinal);
        private readonly Texture?[] _voxelVolumes = new Texture?[World3DVoxelClipmap.CascadeCount];
        private readonly Texture?[] _giHistoryDiffuse = new Texture?[2];
        private readonly Texture?[] _giHistorySpecular = new Texture?[2];
        private readonly Texture?[] _giHistoryGeometry = new Texture?[2];

        private Texture? _voxelBlueNoise;
        private Texture? _giRawDiffuse;
        private Texture? _giRawSpecular;
        private Texture? _ssrtgiCoverage;
        private GpuBuffer? _ssrtgiWorkCounters;

        private GpuBuffer? _voxelDummyBuffer;
        private GpuBuffer? _voxelPoolState;
        private GpuBuffer? _voxelCounters;
        private GpuBuffer? _voxelStaticFreeList;
        private GpuBuffer? _voxelStaticPageTable;
        private GpuBuffer? _voxelStaticReverseTable;
        private GpuBuffer? _voxelStaticDirtyMask;
        private GpuBuffer? _voxelStaticDirtyQueue;
        private GpuBuffer? _voxelStaticActiveDirtyList;
        private GpuBuffer? _voxelStaticBrickPool;
        private GpuBuffer? _voxelStaticPropBuffer;
        private GpuBuffer? _voxelDynamicDesiredMask;
        private GpuBuffer? _voxelDynamicPageTable;
        private GpuBuffer? _voxelDynamicReverseTable;
        private GpuBuffer? _voxelDynamicActiveList;
        private GpuBuffer? _voxelDynamicBrickPool;
        private GpuBuffer? _voxelDynamicPropBuffer;
        private GpuBuffer? _voxelCandidateList;
        private GpuBuffer? _voxelChunkList;
        private GpuBuffer? _voxelIndirectArgs;

        private bool _voxelShadersLoaded;
        private Shader? _voxelInitShader;
        private Shader? _voxelBlueNoiseShader;
        private Shader? _voxelPageManageShader;
        private Shader? _voxelCullInstancesShader;
        private Shader? _voxelPrepareArgsShader;
        private Shader? _voxelExpandChunksShader;
        private Shader? _voxelClearShader;
        private Shader? _voxelInjectShader;
        private Shader? _voxelMipShader;
        private Shader? _voxelMipChainShader;
        private Shader? _voxelPropagateShader;
        private Material? _rasterGiTraceMaterial;
        private Material? _rasterGiWorkTraceMaterial;
        private Shader? _rasterGiDemosaicShader;
        private Shader? _rasterGiUpsampleShader;

        private int _voxelAllocResolution;
        private int _voxelAllocStaticCapacity;
        private int _voxelAllocDynamicCapacity;
        private int _voxelAllocDynamicLevels;
        private uint _voxelVolumeMipCount;
        private bool _voxelNeedsInit = true;
        private bool _voxelBlueNoiseDirty = true;
        private bool _voxelGiForceReset = true;
        private int _voxelBootstrapFramesRemaining;
        private int _pendingVoxelBootstrapFrames;
        private ulong _submittedVoxelFrames;
        private ulong _submittedGiHistoryFrame;
        private Extent2D _giSubmittedViewport;
        private bool _giSubmittedHalfRes;
        private SsrtgiTraceState _submittedSsrtgi;
        private SsrtgiTraceState _recordedSsrtgi;
        private RGTexture _frameSsrtgiCoverageRG;
        private World3DRasterGiGpuCounters _lastVoxelReadbackCounters;

        private bool _recordedRasterGiEnabled;
        private bool _recordedVoxelHalfRes;
        private bool _recordedGiHistoryCompatible;
        private bool _recordedVoxelDynamicActive;
        private bool _recordedVoxelHasRsm;
        private float _recordedVoxelTemporalAlpha;
        private int _recordedPointLightCount;
        private BufferSlice _framePointLights;
        private BufferSlice _frameVoxelCascades;
        private BufferSlice _frameVoxelEvictBoxes;
        private BufferSlice _frameVoxelFrame;
        private World3DVoxelClipmap.FramePlan _recordedVoxelPlan;
        private int _recordedVoxelEvictBoxCount;
        private int _recordedVoxelDynamicLevels;
        private Matrix4x4 _recordedRsmInvViewProj;
        private Vector4 _recordedVoxelSkyHorizon;
        private Vector4 _recordedVoxelSkyZenith;
        private Vector4 _recordedVoxelSunColor;
        private Vector4 _recordedVoxelSunDirIntensity;
        private readonly uint[] _recordedVoxelBudgets = new uint[World3DVoxelClipmap.CascadeCount];
        private RGTexture _frameGiRawDiffuseRG;
        private RGTexture _frameGiOutputDiffuseRG;
        private RGTexture _frameGiOutputSpecularRG;

        // Trace starts at phase one; the phase and history slots advance together on submission.
        private uint VoxelFrameIndex => (uint)((_submittedVoxelFrames + 1u) & 1023u);
        private int PreviousGiHistorySlot => 1 - (int)(_submittedVoxelFrames & 1u);

        private void ImportPreviousGiDiffuse(RenderGraphBuilder builder, out RGTexture diffuse, out RGTexture geometry)
        {
            int previous = PreviousGiHistorySlot;
            diffuse = builder.ImportTexture(_giHistoryDiffuse[previous]!, "World3D.Voxel.PrevHistDiff");
            geometry = builder.ImportTexture(_giHistoryGeometry[previous]!, "World3D.Voxel.PrevGeometry");
        }

        public World3DRasterGiSettings RasterGi { get; } = new();
        public World3DRasterGiStats LastRecordedRasterGi { get; private set; }

        public void InvalidateRasterGi()
        {
            _voxelGiForceReset = true;
            _submittedGiHistoryFrame = 0;
        }

        public bool TryReadRasterGiCounters(out World3DRasterGiGpuCounters counters)
        {
            counters = default;
            if (!_scene._submittedWorld || _voxelCounters == null)
                return false;

            Span<byte> bytes = stackalloc byte[(int)VoxelCountersBytes];
            _scene._system.ReadBuffer(_voxelCounters, bytes);
            counters = MemoryMarshal.Read<World3DRasterGiGpuCounters>(bytes);
            _lastVoxelReadbackCounters = counters;
            LastRecordedRasterGi = LastRecordedRasterGi with { LastReadbackCounters = counters };
            return true;
        }

        /// <summary>Reads the mean coverage of valid receivers from a submitted diagnostic frame.</summary>
        public bool TryReadSsrtgiCoverage(out float screenWeight)
        {
            screenWeight = 0f;
            if (!_scene._submittedWorld || _submittedGiHistoryFrame == 0 || !_frameSsrtgiCoverageRG.IsValid || _ssrtgiCoverage == null)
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

        /// <summary>Reads work counters only if the submitted frame recorded the diagnostic trace.</summary>
        public bool TryReadSsrtgiWork(out World3DSsrtgiWork work)
        {
            work = default;
            if (!_scene._submittedWorld || !_frameGiRawDiffuseRG.IsValid || _ssrtgiWorkCounters == null)
                return false;

            _scene._system.ReadBuffer(_ssrtgiWorkCounters, MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref work, 1)));
            return true;
        }

        private void MarkRasterGiSpatialDirty(World3DInstanceSpatialGpu spatial)
        {
            if (!_voxelClipmap.TryGetCoarsestCommittedWorldBounds(out World3DPosition clipMin, out World3DPosition clipMax))
                return;

            double cellBaseX = (double)spatial.Cell.X * World3DSceneCoordinates.CellSize;
            double cellBaseY = (double)spatial.Cell.Y * World3DSceneCoordinates.CellSize;
            double cellBaseZ = (double)spatial.Cell.Z * World3DSceneCoordinates.CellSize;
            double cx = cellBaseX + spatial.ObjectToCell.M41 + spatial.BoundsCenterRadius.X;
            double cy = cellBaseY + spatial.ObjectToCell.M42 + spatial.BoundsCenterRadius.Y;
            double cz = cellBaseZ + spatial.ObjectToCell.M43 + spatial.BoundsCenterRadius.Z;
            double ex = Math.Max(0.0, spatial.BoundsExtent.X) + 0.05;
            double ey = Math.Max(0.0, spatial.BoundsExtent.Y) + 0.05;
            double ez = Math.Max(0.0, spatial.BoundsExtent.Z) + 0.05;

            double minX = cx - ex;
            double minY = cy - ey;
            double minZ = cz - ez;
            double maxX = cx + ex;
            double maxY = cy + ey;
            double maxZ = cz + ez;
            if (maxX < clipMin.X || minX > clipMax.X ||
                maxY < clipMin.Y || minY > clipMax.Y ||
                maxZ < clipMin.Z || minZ > clipMax.Z)
                return;

            World3DPosition dirtyMin = new(Math.Max(minX, clipMin.X), Math.Max(minY, clipMin.Y), Math.Max(minZ, clipMin.Z));
            World3DPosition dirtyMax = new(Math.Min(maxX, clipMax.X), Math.Min(maxY, clipMax.Y), Math.Min(maxZ, clipMax.Z));
            if (_dirtyVoxelStaticBounds.Count < 48)
            {
                _dirtyVoxelStaticBounds.Add(new StaticDirtyBounds(dirtyMin, dirtyMax));
            }
            else
            {
                StaticDirtyBounds last = _dirtyVoxelStaticBounds[^1];
                _dirtyVoxelStaticBounds[^1] = new StaticDirtyBounds(
                    new World3DPosition(
                        Math.Min(last.MinWorld.X, dirtyMin.X),
                        Math.Min(last.MinWorld.Y, dirtyMin.Y),
                        Math.Min(last.MinWorld.Z, dirtyMin.Z)),
                    new World3DPosition(
                        Math.Max(last.MaxWorld.X, dirtyMax.X),
                        Math.Max(last.MaxWorld.Y, dirtyMax.Y),
                        Math.Max(last.MaxWorld.Z, dirtyMax.Z)));
            }
        }

        private void MarkRasterGiGeometryDirty(GeometryEntry geometry)
        {
            foreach (int slot in geometry.Instances)
            {
                InstanceEntry inst = _scene._instances.GetLive(slot);
                if (!inst.Description.Dynamic && inst.Description.AffectsGlobalIllumination
                    && inst.Material.Route.AlphaMode != World3DAlphaMode.Blend)
                    MarkRasterGiSpatialDirty(inst.Spatial);
            }
        }

        private void PrepareRasterGi(RenderContext context, in World3DCamera camera, Extent2D viewport,
            in World3DView primaryView, float deltaTime)
        {
            _recordedRasterGiEnabled = false;
            _recordedGiHistoryCompatible = false;
            _recordedSsrtgi = default;
            _frameSsrtgiCoverageRG = default;
            _frameGiRawDiffuseRG = default;
            _frameGiOutputDiffuseRG = default;
            _frameGiOutputSpecularRG = default;
            _framePointLights = default;
            _recordedPointLightCount = 0;
            _voxelMipDispatches.Clear();
            bool renderGi = _scene._recordedWorld && RasterGi.Enabled;
            bool collectCoverage = renderGi && RasterGi.SsrtgiEnabled && _scene.LightingDebugView == World3DLightingDebugView.SsrtgiCoverage;
            bool collectWork = renderGi && RasterGi.SsrtgiWorkDiagnostics && _scene._system.ActiveBackend != GraphicsBackend.NoGPU;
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

            if (!_scene._recordedWorld)
            {
                LastRecordedRasterGi = new World3DRasterGiStats(false, 0, 0, 0f, 0, 0, 0, 0, 0, 0, _lastVoxelReadbackCounters);
                return;
            }

            if (!RasterGi.Enabled || viewport.X == 0 || viewport.Y == 0)
            {
                LastRecordedRasterGi = new World3DRasterGiStats(
                    false,
                    RasterGi.Resolution,
                    World3DVoxelClipmap.CascadeCount,
                    RasterGi.BaseVoxelSize,
                    RasterGi.StaticBrickPoolCapacity,
                    RasterGi.DynamicBrickPoolCapacity,
                    0,
                    0,
                    0,
                    _recordedPointLightCount,
                    _lastVoxelReadbackCounters);
                return;
            }

            EnsureRasterGiShaders();

            int res = World3DVoxelClipmap.NormalizeResolution(RasterGi.Resolution);
            int staticCap = Math.Clamp(RasterGi.StaticBrickPoolCapacity, 256, 32768);
            int dynLevels = Math.Clamp(RasterGi.DynamicLevelCount, 0, World3DVoxelClipmap.CascadeCount);
            int dynCap = dynLevels > 0 ? Math.Clamp(RasterGi.DynamicBrickPoolCapacity, 0, 16384) : 0;
            bool halfRes = RasterGi.HalfResolutionTrace;

            EnsureRasterGiVolumeAndPoolResources(res, staticCap, dynCap, dynLevels);
            EnsureRasterGiScreenTargets(viewport, halfRes);
            if (collectCoverage)
            {
                _ssrtgiCoverage ??= _scene._system.CreateTexture(new TextureDesc
                {
                    Extent = _giRawDiffuse!.Extent, Format = Format.R32Float,
                    Usage = TextureUsage.Sampled | TextureUsage.Storage | TextureUsage.TransferSource,
                });
            }

            if (collectWork)
            {
                _rasterGiWorkTraceMaterial ??= CreateRasterGiTraceMaterial(_rasterGiTraceMaterial!.Shader, collectWork: true);
                BufferSlice zeros = context.UploadTransient(default(World3DSsrtgiWork));
                _ssrtgiWorkCounters ??= _scene._system.CreateBuffer(zeros.SizeBytes, MemoryType.GpuOnly);
                _scene._gpu.AddCopy(zeros, _ssrtgiWorkCounters);
            }

            _recordedRasterGiEnabled = true;
            if (RasterGi.SsrtgiEnabled)
                _recordedSsrtgi = new SsrtgiTraceState(true, RasterGi.SsrtgiOnly, RasterGi.SsrtgiReference,
                    Math.Clamp(RasterGi.SsrtgiMaxDistanceMeters, 0.05f, 32f));
            _recordedVoxelHalfRes = halfRes;
            _recordedVoxelDynamicActive = dynCap > 0 && dynLevels > 0;
            _recordedVoxelDynamicLevels = dynLevels;

            bool forceReset = _voxelGiForceReset || _voxelNeedsInit;
            _voxelClipmap.Plan(camera.Eye, primaryView.OriginAnchorCell, res, RasterGi.BaseVoxelSize, forceReset, out _recordedVoxelPlan);
            if (!_recordedSsrtgi.Only)
                _scene.PrepareRasterGiPointLights(context, in primaryView, in _recordedVoxelPlan, RasterGi.MaxPointLights,
                    out _framePointLights, out _recordedPointLightCount);

            Span<World3DVoxelClipmap.EvictBoxGpu> combinedBoxes = stackalloc World3DVoxelClipmap.EvictBoxGpu[VoxelMaxEvictBoxes];
            int evictCount = 0;
            for (int i = 0; i < _recordedVoxelPlan.EvictBoxCount && evictCount < VoxelMaxEvictBoxes; ++i)
                combinedBoxes[evictCount++] = _recordedVoxelPlan.EvictBoxes[i];

            bool allCascadesReset = _recordedVoxelPlan.ResetCascadeMask == (1 << World3DVoxelClipmap.CascadeCount) - 1;
            if (_dirtyVoxelStaticBounds.Count > 0 && !allCascadesReset)
                AppendDirtyBoundsEvictBoxes(in _recordedVoxelPlan, combinedBoxes, ref evictCount);

            _recordedVoxelEvictBoxCount = evictCount;
            _frameVoxelCascades = context.UploadTransient<World3DVoxelClipmap.CascadeGpu>(_recordedVoxelPlan.Cascades);
            _frameVoxelEvictBoxes = evictCount > 0
                ? context.UploadTransient<World3DVoxelClipmap.EvictBoxGpu>(combinedBoxes[..evictCount])
                : _voxelDummyBuffer!.Slice(0, 32);

            int bpa = res / World3DVoxelClipmap.BrickSize;
            int perCascade = bpa * bpa * bpa;
            _pendingVoxelBootstrapFrames = !RasterGi.BootstrapFullVolumeOnReset
                ? 0
                : (_recordedVoxelPlan.ResetCascadeMask != 0
                    ? Math.Max(2, (perCascade * World3DVoxelClipmap.CascadeCount + staticCap - 1) / staticCap + 1)
                    : Math.Max(0, _voxelBootstrapFramesRemaining - 1));
            ComputePerCascadeBudgets(bpa, staticCap, _recordedVoxelPlan.ResetCascadeMask != 0 || _pendingVoxelBootstrapFrames > 0);

            // Transport and the temporal filter use the same submitted frame, independently of filter strength.
            _recordedGiHistoryCompatible = _scene.LastRecordedMotionHistoryValid && !allCascadesReset
                && _submittedGiHistoryFrame != 0 && _submittedGiHistoryFrame == _scene._recordedFrame - 1
                && _giSubmittedViewport == viewport && _giSubmittedHalfRes == halfRes && _submittedSsrtgi == _recordedSsrtgi;
            float dt = Math.Clamp(deltaTime, 0f, 0.25f);
            float blendSpeed = Math.Clamp(RasterGi.TemporalBlendSpeed, 0.25f, 60f);
            _recordedVoxelTemporalAlpha = _recordedGiHistoryCompatible ? Math.Clamp(1f - MathF.Exp(-blendSpeed * dt), 0.02f, 1f) : 1f;

            _recordedVoxelHasRsm = !_recordedSsrtgi.Only && _recordedShadowsEnabled
                && _recordedRsmEnabled
                && _pendingRsmState.Valid
                && _rsmDepth != null
                && Matrix4x4.Invert(_pendingRsmState.GpuCascade.LightViewProj, out _recordedRsmInvViewProj);
            if (!_recordedVoxelHasRsm)
                _recordedRsmInvViewProj = Matrix4x4.Identity;

            EvaluateLightingForRasterGi(_scene.Lighting, out _recordedVoxelSunDirIntensity, out _recordedVoxelSunColor,
                out _recordedVoxelSkyHorizon, out _recordedVoxelSkyZenith);

            PopulateActiveSurfaceBuckets();
            BuildMipDispatchList((uint)res);

            uint bpaU = (uint)_recordedVoxelPlan.BricksPerAxis;
            uint perCascadeU = bpaU * bpaU * bpaU;
            uint totalStaticSlots = World3DVoxelClipmap.CascadeCount * perCascadeU;
            uint totalDynSlots = (uint)_recordedVoxelDynamicLevels * perCascadeU;
            uint staticMaskWords = (totalStaticSlots + 31u) / 32u;
            uint dynMaskWords = _recordedVoxelDynamicActive ? (totalDynSlots + 31u) / 32u : 0u;
            bool hasDyn = _recordedVoxelDynamicActive && _voxelDynamicBrickPool != null;
            GPUBufferView dummy = _voxelDummyBuffer!.View;
            Extent3D traceExt = _giRawDiffuse!.Extent;

            VoxelFrameGpu vFrame = new(
                _recordedVoxelHasRsm ? _pendingRsmState.GpuCascade : default,
                _recordedRsmInvViewProj,
                _recordedVoxelSunColor,
                _recordedVoxelSunDirIntensity,
                _recordedVoxelSkyHorizon,
                new Vector4(_recordedVoxelSkyZenith.X, _recordedVoxelSkyZenith.Y, _recordedVoxelSkyZenith.Z, VoxelFrameIndex),
                _recordedVoxelBudgets[0],
                _recordedVoxelBudgets[1],
                _recordedVoxelBudgets[2],
                _recordedVoxelBudgets[3],
                _frameVoxelCascades.View,
                _frameVoxelEvictBoxes.View,
                _voxelPoolState!.View,
                _voxelStaticFreeList!.View,
                _voxelStaticPageTable!.View,
                _voxelStaticReverseTable!.View,
                _voxelStaticDirtyMask!.View,
                _voxelStaticDirtyQueue!.View,
                _voxelStaticActiveDirtyList!.View,
                hasDyn ? _voxelDynamicDesiredMask!.View : dummy,
                hasDyn ? _voxelDynamicPageTable!.View : dummy,
                hasDyn ? _voxelDynamicReverseTable!.View : dummy,
                hasDyn ? _voxelDynamicActiveList!.View : dummy,
                _voxelStaticBrickPool!.View,
                hasDyn ? _voxelDynamicBrickPool!.View : dummy,
                _voxelCounters!.View,
                _framePointLights.IsEmpty ? dummy : _framePointLights.View,
                dummy,
                GPUTextureId.FromSampled(_voxelBlueNoise!),
                _recordedVoxelHasRsm && _rsmDepth != null ? GPUTextureId.FromSampled(_rsmDepth) : GPUTextureId.Invalid,
                GPUTextureId.FromSampled(_voxelVolumes[0]!),
                GPUTextureId.FromSampled(_voxelVolumes[1]!),
                GPUTextureId.FromSampled(_voxelVolumes[2]!),
                GPUTextureId.FromSampled(_voxelVolumes[3]!),
                bpaU,
                (uint)staticCap,
                (uint)dynCap,
                (uint)dynLevels,
                (uint)_recordedVoxelEvictBoxCount,
                staticMaskWords,
                dynMaskWords,
                totalStaticSlots,
                totalDynSlots,
                (uint)_recordedPointLightCount,
                _recordedVoxelHasRsm ? _pendingRsmState.DepthRange : 1f,
                MathF.Max(0f, RasterGi.EmissiveBoost),
                MathF.Max(0f, RasterGi.IndirectDiffuseIntensity),
                MathF.Max(0f, RasterGi.IndirectSpecularIntensity),
                _recordedVoxelHasRsm ? 1u : 0u,
                halfRes ? 1u : 0u,
                traceExt.X,
                traceExt.Y,
                viewport.X,
                viewport.Y,
                0u,
                0u);
            _frameVoxelFrame = context.UploadTransient(in vFrame);

            LastRecordedRasterGi = new World3DRasterGiStats(
                true,
                res,
                World3DVoxelClipmap.CascadeCount,
                RasterGi.BaseVoxelSize,
                staticCap,
                dynCap,
                _recordedVoxelPlan.EvictedBrickCount,
                _recordedVoxelPlan.ResetCascadeMask,
                _recordedVoxelPlan.ShiftedCascadeMask,
                _recordedPointLightCount,
                _lastVoxelReadbackCounters);
        }

        private void ReconcileRasterGi(bool submitted)
        {
            if (!submitted)
            {
                _voxelClipmap.Rollback();
                _submittedGiHistoryFrame = 0;
                return;
            }
            _submittedSsrtgi = _recordedSsrtgi;
            if (!_recordedRasterGiEnabled)
            {
                _submittedGiHistoryFrame = 0;
                return;
            }

            _voxelClipmap.Commit();
            _voxelNeedsInit = false;
            _voxelBlueNoiseDirty = false;
            _voxelGiForceReset = false;
            _voxelBootstrapFramesRemaining = _pendingVoxelBootstrapFrames;
            _dirtyVoxelStaticBounds.Clear();
            ++_submittedVoxelFrames;
            _giSubmittedViewport = _scene._graph.Viewport;
            _giSubmittedHalfRes = _recordedVoxelHalfRes;
            _submittedGiHistoryFrame = _scene._recordedFrame;
        }

        private void AppendDirtyBoundsEvictBoxes(
            in World3DVoxelClipmap.FramePlan plan,
            Span<World3DVoxelClipmap.EvictBoxGpu> dst,
            ref int count)
        {
            int bpa = plan.BricksPerAxis;
            for (int c = 0; c < World3DVoxelClipmap.CascadeCount && count < VoxelMaxEvictBoxes; ++c)
            {
                if ((plan.ResetCascadeMask & (1 << c)) != 0)
                    continue;
                if (!_voxelClipmap.TryGetCommittedOriginBrick(c, out long origX, out long origY, out long origZ))
                    continue;

                double brickMeters = (double)plan.BaseVoxelSize * (1 << c) * World3DVoxelClipmap.BrickSize;
                double invBrick = 1.0 / brickMeters;
                long curOrigX = origX + (long)GetDeltaShift(plan.Cascades[c].ToroidalOriginX, origX, bpa);
                long curOrigY = origY + (long)GetDeltaShift(plan.Cascades[c].ToroidalOriginY, origY, bpa);
                long curOrigZ = origZ + (long)GetDeltaShift(plan.Cascades[c].ToroidalOriginZ, origZ, bpa);

                foreach (StaticDirtyBounds bounds in _dirtyVoxelStaticBounds)
                {
                    if (count >= VoxelMaxEvictBoxes)
                        break;
                    int minX = (int)Math.Floor(bounds.MinWorld.X * invBrick - curOrigX);
                    int minY = (int)Math.Floor(bounds.MinWorld.Y * invBrick - curOrigY);
                    int minZ = (int)Math.Floor(bounds.MinWorld.Z * invBrick - curOrigZ);
                    int maxX = (int)Math.Floor(bounds.MaxWorld.X * invBrick - curOrigX) + 1;
                    int maxY = (int)Math.Floor(bounds.MaxWorld.Y * invBrick - curOrigY) + 1;
                    int maxZ = (int)Math.Floor(bounds.MaxWorld.Z * invBrick - curOrigZ) + 1;
                    if (maxX <= 0 || maxY <= 0 || maxZ <= 0 || minX >= bpa || minY >= bpa || minZ >= bpa)
                        continue;

                    dst[count++] = new World3DVoxelClipmap.EvictBoxGpu(
                        Math.Clamp(minX, 0, bpa - 1),
                        Math.Clamp(minY, 0, bpa - 1),
                        Math.Clamp(minZ, 0, bpa - 1),
                        c,
                        Math.Clamp(maxX, 1, bpa),
                        Math.Clamp(maxY, 1, bpa),
                        Math.Clamp(maxZ, 1, bpa),
                        0);
                }
            }
        }

        private static int GetDeltaShift(uint targetToroidal, long committedOrigin, int bpa)
        {
            int committedTor = (int)((committedOrigin % bpa + bpa) % bpa);
            int delta = (int)targetToroidal - committedTor;
            int half = bpa / 2;
            if (delta > half) delta -= bpa;
            else if (delta < -half) delta += bpa;
            return delta;
        }

        private void ComputePerCascadeBudgets(int bpa, int staticCap, bool bootstrapActive)
        {
            int perCascade = bpa * bpa * bpa;
            if (RasterGi.BootstrapFullVolumeOnReset && bootstrapActive)
            {
                uint balancedTake = (uint)Math.Min(perCascade, Math.Max(256, staticCap / World3DVoxelClipmap.CascadeCount));
                for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                    _recordedVoxelBudgets[c] = balancedTake;
                return;
            }

            int[] src = RasterGi.StaticBrickBudgets;
            for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
            {
                int val = src != null && c < src.Length ? src[c] : 256;
                _recordedVoxelBudgets[c] = (uint)Math.Clamp(val, 1, Math.Min(perCascade, staticCap));
            }
        }

        private void PopulateActiveSurfaceBuckets()
        {
            _activeSurfaceBuckets.Clear();
            Span<bool> seen = stackalloc bool[256];
            foreach (MaterialEntry entry in _scene._materials.LiveValues())
            {
                if (entry.Instances.Count == 0)
                    continue;
                uint bucket = _scene.ResolveSurfaceBucket(entry.Route.SurfaceModule);
                if (!seen[(int)bucket])
                {
                    seen[(int)bucket] = true;
                    _activeSurfaceBuckets.Add(bucket);
                }
            }
            if (_activeSurfaceBuckets.Count == 0)
                _activeSurfaceBuckets.Add(0u);
        }

        private void BuildMipDispatchList(uint resolution)
        {
            uint curMip = 0;
            while (curMip + 3 < _voxelVolumeMipCount)
            {
                uint size1 = Math.Max(1u, resolution >> (int)(curMip + 1));
                uint size2 = Math.Max(1u, resolution >> (int)(curMip + 2));
                uint size3 = Math.Max(1u, resolution >> (int)(curMip + 3));
                if (size1 < 8u)
                    break;
                _voxelMipDispatches.Add(new MipDispatchDesc(true, curMip, size1, size2, size3));
                curMip += 3;
            }
            while (curMip + 1 < _voxelVolumeMipCount)
            {
                uint dstSize = Math.Max(1u, resolution >> (int)(curMip + 1));
                _voxelMipDispatches.Add(new MipDispatchDesc(false, curMip, dstSize, 0u, 0u));
                ++curMip;
            }
        }

        private static void EvaluateLightingForRasterGi(
            in World3DLighting lighting,
            out Vector4 sunDirIntensity,
            out Vector4 sunColor,
            out Vector4 skyHorizonAndAmbientFloor,
            out Vector4 skyZenith)
        {
            EvaluateFilteredSkyAndSun(in lighting, out Vector3 dir, out Vector3 col, out float inten, out Vector3 horizon, out Vector3 zenith);
            sunDirIntensity = new Vector4(dir, inten);
            sunColor = new Vector4(col, 0f);
            skyHorizonAndAmbientFloor = new Vector4(horizon, lighting.AmbientFloor);
            skyZenith = new Vector4(zenith, 0f);
        }

        private void EnsureRasterGiShaders()
        {
            if (_voxelShadersLoaded)
                return;

            ShaderSystem shaders = _scene._system.Shaders;
            ShaderCompiler compiler = shaders.Compiler;
            compiler.RegisterVirtualModule("World3DVoxelCommon", "World3DVoxelCommon.slang", ReadWorldShader("World3DVoxelCommon"));
            compiler.RegisterVirtualModule("World3DVoxelVoxelize", "World3DVoxelVoxelize.slang", ReadWorldShader("World3DVoxelVoxelize"));

            IReadOnlyList<ShaderTypeLayout> commonTypes = compiler.LoadModuleFromSource(
                "World3DVoxelCommon", "World3DVoxelCommon.slang", ReadWorldShader("World3DVoxelCommon")).GetTypes();
            GpuStore.ValidateLayout<World3DVoxelClipmap.CascadeGpu>(commonTypes.First(t => t.TypeName == "World3DVoxelCascadeGpu"));
            GpuStore.ValidateLayout<World3DVoxelClipmap.EvictBoxGpu>(commonTypes.First(t => t.TypeName == "World3DVoxelEvictBoxGpu"));
            GpuStore.ValidateLayout<VoxelCandidateGpu>(commonTypes.First(t => t.TypeName == "World3DVoxelCandidateGpu"));
            GpuStore.ValidateLayout<VoxelChunkGpu>(commonTypes.First(t => t.TypeName == "World3DVoxelChunkGpu"));
            GpuStore.ValidateLayout<World3DRasterGiGpuCounters>(commonTypes.First(t => t.TypeName == "World3DVoxelCountersGpu"));
            GpuStore.ValidateLayout<VoxelFrameGpu>(commonTypes.First(t => t.TypeName == "World3DVoxelFrameGpu"));

            _voxelInitShader = _scene.LoadSceneCompute<VoxelInitRoot>("World3DVoxelInit");
            _voxelBlueNoiseShader = _scene.LoadSceneCompute<VoxelBlueNoiseRoot>("World3DVoxelBlueNoise");
            _voxelPageManageShader = _scene.LoadSceneCompute<VoxelPageManageRoot>("World3DVoxelPageManage");
            _voxelCullInstancesShader = _scene.LoadSceneCompute<VoxelCullInstancesRoot>("World3DVoxelCullInstances");
            _voxelPrepareArgsShader = _scene.LoadSceneCompute<VoxelPrepareArgsRoot>("World3DVoxelPrepareArgs");
            _voxelExpandChunksShader = _scene.LoadSceneCompute<VoxelExpandChunksRoot>("World3DVoxelExpandChunks");
            _voxelClearShader = _scene.LoadSceneCompute<VoxelClearRoot>("World3DVoxelClear");
            _voxelInjectShader = _scene.LoadSceneCompute<VoxelInjectRoot>("World3DVoxelInject");
            _voxelMipShader = _scene.LoadSceneCompute<VoxelMipRoot>("World3DVoxelMip");
            _voxelMipChainShader = _scene.LoadSceneCompute<VoxelMipChainRoot>("World3DVoxelMipChain");
            _voxelPropagateShader = _scene.LoadSceneCompute<VoxelPropagateRoot>("World3DVoxelPropagate");
            const string traceModule = "World3DRasterGiTrace";
            Shader traceShader = shaders.GetShaderFromSource(traceModule, traceModule + ".slang", ReadWorldShader(traceModule), ShaderKind.Compute);
            _rasterGiTraceMaterial = CreateRasterGiTraceMaterial(traceShader, collectWork: false);
            _rasterGiDemosaicShader = _scene.LoadSceneCompute<RasterGiDemosaicRoot>("World3DRasterGiDemosaic");
            _rasterGiUpsampleShader = _scene.LoadSceneCompute<RasterGiUpsampleRoot>("World3DRasterGiUpsample");
            _voxelShadersLoaded = true;
        }

        private static Material CreateRasterGiTraceMaterial(Shader shader, bool collectWork)
        {
            Material material = shader.CreateMaterial(collectWork ? shader.Name + ":Work" : shader.Name, collectWork);
            ValidateRoot<RasterGiTraceRoot>(material.Reflection.Root
                ?? throw new InvalidOperationException($"{material.Name} did not reflect a root layout."));
            return material;
        }

        private Shader GetVoxelSurfaceShader(string surfaceModule)
        {
            if (_voxelSurfaceShaders.TryGetValue(surfaceModule, out Shader? existing))
                return existing;
            Shader shader = _scene._system.Shaders.Compose("World3DVoxelVoxelize", surfaceModule, ShaderKind.Compute);
            ValidateRoot<VoxelVoxelizeRoot>(shader.Reflection.Root
                ?? throw new InvalidOperationException($"{shader.Name} did not reflect a root layout."));
            _voxelSurfaceShaders.Add(surfaceModule, shader);
            return shader;
        }

        private void EnsureRasterGiVolumeAndPoolResources(int res, int staticCap, int dynCap, int dynLevels)
        {
            RenderingSystem system = _scene._system;
            EnsureExactBuffer(ref _voxelDummyBuffer, 64);
            EnsureExactBuffer(ref _voxelPoolState, (ulong)(VoxelPoolStateUints * sizeof(uint)));
            EnsureExactBuffer(ref _voxelCounters, VoxelCountersBytes);
            EnsureExactBuffer(ref _voxelCandidateList, (ulong)(VoxelMaxCandidates * System.Runtime.CompilerServices.Unsafe.SizeOf<VoxelCandidateGpu>()));
            EnsureExactBuffer(ref _voxelChunkList, (ulong)(VoxelMaxChunks * System.Runtime.CompilerServices.Unsafe.SizeOf<VoxelChunkGpu>()));
            EnsureExactBuffer(ref _voxelIndirectArgs, 6 * VoxelIndirectStride);

            if (_voxelBlueNoise == null)
            {
                _voxelBlueNoise = system.CreateTexture(new TextureDesc
                {
                    Type = TextureType.TwoD,
                    Extent = new Extent3D(64, 64, 1),
                    MipLevels = 1,
                    LayerCount = 1,
                    Format = Format.Rgba16Float,
                    Usage = TextureUsage.Sampled | TextureUsage.Storage,
                });
                _voxelBlueNoiseDirty = true;
            }

            bool staticChanged = _voxelAllocResolution != res || _voxelAllocStaticCapacity != staticCap;
            if (staticChanged)
            {
                int bpa = res / World3DVoxelClipmap.BrickSize;
                int totalSlots = World3DVoxelClipmap.CascadeCount * bpa * bpa * bpa;
                int maskWords = (totalSlots + 31) / 32;

                ReplaceBuffer(ref _voxelStaticFreeList, (ulong)(staticCap * sizeof(uint)));
                ReplaceBuffer(ref _voxelStaticPageTable, (ulong)(totalSlots * sizeof(uint)));
                ReplaceBuffer(ref _voxelStaticReverseTable, (ulong)(staticCap * sizeof(uint)));
                ReplaceBuffer(ref _voxelStaticDirtyMask, (ulong)(maskWords * sizeof(uint)));
                ReplaceBuffer(ref _voxelStaticDirtyQueue, (ulong)(staticCap * sizeof(uint)));
                ReplaceBuffer(ref _voxelStaticActiveDirtyList, (ulong)(staticCap * 2 * sizeof(uint)));
                ReplaceBuffer(ref _voxelStaticBrickPool, (ulong)staticCap * 512UL * 16UL);
                ReplaceBuffer(ref _voxelStaticPropBuffer, (ulong)staticCap * 512UL * 4UL);

                uint mips = 1;
                int dim = res;
                while (dim >= 8)
                {
                    dim >>= 1;
                    ++mips;
                }
                _voxelVolumeMipCount = mips;
                for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                {
                    _voxelVolumes[c]?.Dispose();
                    _voxelVolumes[c] = system.CreateTexture(new TextureDesc
                    {
                        Type = TextureType.ThreeD,
                        Extent = new Extent3D((uint)res, (uint)res, (uint)res),
                        MipLevels = mips,
                        LayerCount = 1,
                        Format = Format.Rgba16Float,
                        Usage = TextureUsage.Sampled | TextureUsage.Storage,
                    });
                }

                _voxelNeedsInit = true;
                _voxelGiForceReset = true;
                _submittedGiHistoryFrame = 0;
                _voxelClipmap.Invalidate();
            }

            bool dynChanged = _voxelAllocResolution != res
                || _voxelAllocDynamicCapacity != dynCap
                || _voxelAllocDynamicLevels != dynLevels;
            if (dynChanged)
            {
                if (dynCap > 0 && dynLevels > 0)
                {
                    int bpa = res / World3DVoxelClipmap.BrickSize;
                    int dynSlots = dynLevels * bpa * bpa * bpa;
                    int dynWords = (dynSlots + 31) / 32;
                    ReplaceBuffer(ref _voxelDynamicDesiredMask, (ulong)(dynWords * sizeof(uint)));
                    ReplaceBuffer(ref _voxelDynamicPageTable, (ulong)(dynSlots * sizeof(uint)));
                    ReplaceBuffer(ref _voxelDynamicReverseTable, (ulong)(dynCap * sizeof(uint)));
                    ReplaceBuffer(ref _voxelDynamicActiveList, (ulong)(dynCap * 2 * sizeof(uint)));
                    ReplaceBuffer(ref _voxelDynamicBrickPool, (ulong)dynCap * 512UL * 16UL);
                    ReplaceBuffer(ref _voxelDynamicPropBuffer, (ulong)dynCap * 512UL * 4UL);
                }
                else
                {
                    DisposeDynamicBuffers();
                }
            }

            _voxelAllocResolution = res;
            _voxelAllocStaticCapacity = staticCap;
            _voxelAllocDynamicCapacity = dynCap;
            _voxelAllocDynamicLevels = dynLevels;
        }

        private void EnsureRasterGiScreenTargets(Extent2D viewport, bool halfRes)
        {
            RenderingSystem system = _scene._system;
            Extent3D fullExtent = new(viewport.X, viewport.Y, 1);
            Extent3D traceExtent = halfRes ? new Extent3D((viewport.X + 1) / 2, (viewport.Y + 1) / 2, 1) : fullExtent;
            Format geometryFormat = halfRes ? Format.Rgba8Unorm : Format.Rgba16Float;
            // Odd/even viewports can share a trace extent; at 1x1 only the geometry format distinguishes the modes.
            if (_giRawDiffuse?.Extent == traceExtent && _giHistoryGeometry[^1] is { } geometry
                && geometry.Extent == fullExtent && geometry.Format == geometryFormat)
                return;

            DisposeGiScreenTextures();
            TextureDesc historyDesc = new()
            {
                Extent = fullExtent,
                Format = Format.Rgba16Float,
                Usage = TextureUsage.Sampled | TextureUsage.Storage,
            };
            TextureDesc traceDesc = historyDesc with { Extent = traceExtent };
            TextureDesc geometryDesc = historyDesc with { Format = geometryFormat };
            _giRawDiffuse = system.CreateTexture(traceDesc);
            _giRawSpecular = system.CreateTexture(traceDesc);
            for (int i = 0; i < _giHistoryDiffuse.Length; ++i)
            {
                _giHistoryDiffuse[i] = system.CreateTexture(historyDesc);
                _giHistorySpecular[i] = system.CreateTexture(historyDesc);
                _giHistoryGeometry[i] = system.CreateTexture(geometryDesc);
            }
        }

        private void EnsureExactBuffer(ref GpuBuffer? buffer, ulong bytes)
        {
            if (buffer != null && buffer.SizeBytes >= bytes)
                return;
            buffer?.Dispose();
            buffer = _scene._system.CreateBuffer(bytes, MemoryType.GpuOnly);
        }

        private void ReplaceBuffer(ref GpuBuffer? buffer, ulong bytes)
        {
            buffer?.Dispose();
            buffer = _scene._system.CreateBuffer(bytes, MemoryType.GpuOnly);
        }

        private void DisposeDynamicBuffers()
        {
            _voxelDynamicDesiredMask?.Dispose(); _voxelDynamicDesiredMask = null;
            _voxelDynamicPageTable?.Dispose(); _voxelDynamicPageTable = null;
            _voxelDynamicReverseTable?.Dispose(); _voxelDynamicReverseTable = null;
            _voxelDynamicActiveList?.Dispose(); _voxelDynamicActiveList = null;
            _voxelDynamicBrickPool?.Dispose(); _voxelDynamicBrickPool = null;
            _voxelDynamicPropBuffer?.Dispose(); _voxelDynamicPropBuffer = null;
        }

        private void DisposeGiScreenTextures()
        {
            _giRawDiffuse?.Dispose(); _giRawDiffuse = null;
            _giRawSpecular?.Dispose(); _giRawSpecular = null;
            _ssrtgiCoverage?.Dispose(); _ssrtgiCoverage = null;
            _submittedGiHistoryFrame = 0;
            for (int i = 0; i < _giHistoryDiffuse.Length; ++i)
            {
                _giHistoryDiffuse[i]?.Dispose(); _giHistoryDiffuse[i] = null;
                _giHistorySpecular[i]?.Dispose(); _giHistorySpecular[i] = null;
                _giHistoryGeometry[i]?.Dispose(); _giHistoryGeometry[i] = null;
            }
        }

        private void DisposeRasterGi()
        {
            for (int i = 0; i < _voxelVolumes.Length; ++i)
            {
                _voxelVolumes[i]?.Dispose();
                _voxelVolumes[i] = null;
            }
            _voxelBlueNoise?.Dispose(); _voxelBlueNoise = null;
            DisposeGiScreenTextures();
            _ssrtgiWorkCounters?.Dispose(); _ssrtgiWorkCounters = null;
            _rasterGiTraceMaterial = null;
            _rasterGiWorkTraceMaterial = null;
            _voxelDummyBuffer?.Dispose(); _voxelDummyBuffer = null;
            _voxelPoolState?.Dispose(); _voxelPoolState = null;
            _voxelCounters?.Dispose(); _voxelCounters = null;
            _voxelStaticFreeList?.Dispose(); _voxelStaticFreeList = null;
            _voxelStaticPageTable?.Dispose(); _voxelStaticPageTable = null;
            _voxelStaticReverseTable?.Dispose(); _voxelStaticReverseTable = null;
            _voxelStaticDirtyMask?.Dispose(); _voxelStaticDirtyMask = null;
            _voxelStaticDirtyQueue?.Dispose(); _voxelStaticDirtyQueue = null;
            _voxelStaticActiveDirtyList?.Dispose(); _voxelStaticActiveDirtyList = null;
            _voxelStaticBrickPool?.Dispose(); _voxelStaticBrickPool = null;
            _voxelStaticPropBuffer?.Dispose(); _voxelStaticPropBuffer = null;
            DisposeDynamicBuffers();
            _voxelCandidateList?.Dispose(); _voxelCandidateList = null;
            _voxelChunkList?.Dispose(); _voxelChunkList = null;
            _voxelIndirectArgs?.Dispose(); _voxelIndirectArgs = null;
            _voxelSurfaceShaders.Clear();
        }

        private sealed class RasterGiPasses(RasterLightingPipeline pipeline) : IRenderGraphNode
        {
            private const int PassInit = 1;
            private const int PassBlueNoise = 2;
            private const int PassResetAndEvict = 3;
            private const int PassSelectDirty = 4;
            private const int PassPopAndBind = 5;
            private const int PassCullInstances = 6;
            private const int PassAllocateDynamic = 7;
            private const int PassPreparePreExpand = 8;
            private const int PassClearStatic = 9;
            private const int PassClearDynamic = 10;
            private const int PassExpandChunks = 11;
            private const int PassPreparePostExpand = 12;
            private const int PassReclaimEmpty = 13;
            private const int PassPrepareFinalize = 14;
            private const int PassInjectStatic = 15;
            private const int PassInjectDynamic = 16;
            private const int PassPropGatherStatic = 17;
            private const int PassPropApplyStatic = 18;
            private const int PassPropGatherDynamic = 19;
            private const int PassPropApplyDynamic = 20;
            private const int PassTrace = 21;
            private const int PassDemosaic = 22;
            private const int PassUpsample = 23;
            private const int PassVoxelizeBase = 1000;
            private const int PassClearVolBase = 2000;
            private const int PassMip0Base = 3000;
            private const int PassMip1Base = 4000;

            private readonly RasterLightingPipeline _pipeline = pipeline;
            private readonly RGTexture[] _volRG = new RGTexture[World3DVoxelClipmap.CascadeCount];
            private RGTexture _blueNoiseRG;
            private RGTexture _rawDiffRG;
            private RGTexture _rawSpecRG;
            private RGTexture _prevHistDiffRG;
            private RGTexture _prevHistSpecRG;
            private RGTexture _prevGeometryRG;
            private RGTexture _currHistDiffRG;
            private RGTexture _currHistSpecRG;
            private RGTexture _currGeometryRG;
            private RGTexture _spatialDiffRG;
            private RGTexture _spatialSpecRG;
            private RGTexture _normalResponseRG;
            private RGBuffer _poolStateRG;
            private RGBuffer _countersRG;
            private RGBuffer _staticFreeListRG;
            private RGBuffer _staticPageTableRG;
            private RGBuffer _staticReverseTableRG;
            private RGBuffer _staticDirtyMaskRG;
            private RGBuffer _staticDirtyQueueRG;
            private RGBuffer _staticActiveDirtyRG;
            private RGBuffer _staticBrickPoolRG;
            private RGBuffer _staticPropRG;
            private RGBuffer _dynDesiredMaskRG;
            private RGBuffer _dynPageTableRG;
            private RGBuffer _dynReverseTableRG;
            private RGBuffer _dynActiveListRG;
            private RGBuffer _dynBrickPoolRG;
            private RGBuffer _dynPropRG;
            private RGBuffer _candidatesRG;
            private RGBuffer _chunksRG;
            private RGBuffer _indirectArgsRG;

            void IRenderGraphNode.Setup(RenderGraphBuilder builder)
            {
                if (!_pipeline._recordedRasterGiEnabled)
                    return;

                World3DScene scene = _pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                if (!builder.HasOutput || !gbuffer.Depth.IsValid)
                    return;

                _poolStateRG = builder.ImportBuffer(_pipeline._voxelPoolState!, "World3D.Voxel.PoolState");
                _countersRG = builder.ImportBuffer(_pipeline._voxelCounters!, "World3D.Voxel.Counters");
                _staticFreeListRG = builder.ImportBuffer(_pipeline._voxelStaticFreeList!, "World3D.Voxel.StaticFreeList");
                _staticPageTableRG = builder.ImportBuffer(_pipeline._voxelStaticPageTable!, "World3D.Voxel.StaticPageTable");
                _staticReverseTableRG = builder.ImportBuffer(_pipeline._voxelStaticReverseTable!, "World3D.Voxel.StaticReverseTable");
                _staticDirtyMaskRG = builder.ImportBuffer(_pipeline._voxelStaticDirtyMask!, "World3D.Voxel.StaticDirtyMask");
                _staticDirtyQueueRG = builder.ImportBuffer(_pipeline._voxelStaticDirtyQueue!, "World3D.Voxel.StaticDirtyQueue");
                _staticActiveDirtyRG = builder.ImportBuffer(_pipeline._voxelStaticActiveDirtyList!, "World3D.Voxel.StaticActiveDirty");
                _staticBrickPoolRG = builder.ImportBuffer(_pipeline._voxelStaticBrickPool!, "World3D.Voxel.StaticBrickPool");
                _staticPropRG = builder.ImportBuffer(_pipeline._voxelStaticPropBuffer!, "World3D.Voxel.StaticProp");
                _candidatesRG = builder.ImportBuffer(_pipeline._voxelCandidateList!, "World3D.Voxel.Candidates");
                _chunksRG = builder.ImportBuffer(_pipeline._voxelChunkList!, "World3D.Voxel.Chunks");
                _indirectArgsRG = builder.ImportBuffer(_pipeline._voxelIndirectArgs!, "World3D.Voxel.IndirectArgs");

                bool dynActive = _pipeline._recordedVoxelDynamicActive && _pipeline._voxelDynamicBrickPool != null;
                if (dynActive)
                {
                    _dynDesiredMaskRG = builder.ImportBuffer(_pipeline._voxelDynamicDesiredMask!, "World3D.Voxel.DynDesiredMask");
                    _dynPageTableRG = builder.ImportBuffer(_pipeline._voxelDynamicPageTable!, "World3D.Voxel.DynPageTable");
                    _dynReverseTableRG = builder.ImportBuffer(_pipeline._voxelDynamicReverseTable!, "World3D.Voxel.DynReverseTable");
                    _dynActiveListRG = builder.ImportBuffer(_pipeline._voxelDynamicActiveList!, "World3D.Voxel.DynActiveList");
                    _dynBrickPoolRG = builder.ImportBuffer(_pipeline._voxelDynamicBrickPool!, "World3D.Voxel.DynBrickPool");
                    _dynPropRG = builder.ImportBuffer(_pipeline._voxelDynamicPropBuffer!, "World3D.Voxel.DynProp");
                }

                for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                    _volRG[c] = builder.ImportTexture(_pipeline._voxelVolumes[c]!, $"World3D.Voxel.Vol{c}");

                _blueNoiseRG = builder.ImportTexture(_pipeline._voxelBlueNoise!, "World3D.Voxel.BlueNoise");
                _rawDiffRG = builder.ImportTexture(_pipeline._giRawDiffuse!, "World3D.Voxel.RawDiffuse");
                _rawSpecRG = builder.ImportTexture(_pipeline._giRawSpecular!, "World3D.Voxel.RawSpecular");
                int prevH = _pipeline.PreviousGiHistorySlot;
                int currH = 1 - prevH;
                _currHistDiffRG = builder.ImportTexture(_pipeline._giHistoryDiffuse[currH]!, "World3D.Voxel.CurrHistDiff");
                _currHistSpecRG = builder.ImportTexture(_pipeline._giHistorySpecular[currH]!, "World3D.Voxel.CurrHistSpec");
                _currGeometryRG = builder.ImportTexture(_pipeline._giHistoryGeometry[currH]!, "World3D.Voxel.CurrGeometry");
                _pipeline.ImportPreviousGiDiffuse(builder, out _prevHistDiffRG, out _prevGeometryRG);
                _prevHistSpecRG = builder.ImportTexture(_pipeline._giHistorySpecular[prevH]!, "World3D.Voxel.PrevHistSpec");

                if (_pipeline._voxelNeedsInit)
                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.Init", PassInit);
                    p.Write(_poolStateRG, RGUsage.ComputeWrite);
                    p.Write(_staticFreeListRG, RGUsage.ComputeWrite);
                    p.Write(_staticPageTableRG, RGUsage.ComputeWrite);
                    p.Write(_staticReverseTableRG, RGUsage.ComputeWrite);
                    p.Write(_countersRG, RGUsage.ComputeWrite);
                    p.ProducesOutput();
                }

                if (_pipeline._voxelBlueNoiseDirty)
                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.BlueNoise", PassBlueNoise);
                    p.Write(_blueNoiseRG, RGUsage.ComputeWrite);
                    p.ProducesOutput();
                }

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.ResetEvict", PassResetAndEvict);
                    p.ReadWrite(_poolStateRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_staticFreeListRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_staticPageTableRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_staticReverseTableRG, RGUsage.ComputeReadWrite);
                    p.Write(_staticDirtyMaskRG, RGUsage.ComputeWrite);
                    p.Write(_countersRG, RGUsage.ComputeWrite);
                    if (dynActive)
                    {
                        p.Write(_dynDesiredMaskRG, RGUsage.ComputeWrite);
                        p.Write(_dynPageTableRG, RGUsage.ComputeWrite);
                        p.Write(_dynReverseTableRG, RGUsage.ComputeWrite);
                    }
                    p.ProducesOutput();
                }

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.SelectDirty", PassSelectDirty);
                    p.Read(_staticPageTableRG, RGUsage.ComputeRead);
                    p.ReadWrite(_poolStateRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_countersRG, RGUsage.ComputeReadWrite);
                    p.Write(_staticDirtyQueueRG, RGUsage.ComputeWrite);
                }

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.PopBind", PassPopAndBind);
                    p.Read(_staticDirtyQueueRG, RGUsage.ComputeRead);
                    p.Read(_staticFreeListRG, RGUsage.ComputeRead);
                    p.ReadWrite(_poolStateRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_countersRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_staticPageTableRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_staticReverseTableRG, RGUsage.ComputeReadWrite);
                    p.Write(_staticDirtyMaskRG, RGUsage.ComputeWrite);
                    p.Write(_staticActiveDirtyRG, RGUsage.ComputeWrite);
                    p.ProducesOutput();
                }

                bool hasInstances = scene._instances.End > 0 && scene._gpu.Directory != null;
                if (hasInstances)
                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.Cull", PassCullInstances);
                    scene._gpu.ReadTables(builder, p, RGUsage.ComputeRead, materials: true);
                    p.Read(_staticDirtyMaskRG, RGUsage.ComputeRead);
                    if (dynActive)
                        p.ReadWrite(_dynDesiredMaskRG, RGUsage.ComputeReadWrite);
                    p.Write(_candidatesRG, RGUsage.ComputeWrite);
                    p.ReadWrite(_countersRG, RGUsage.ComputeReadWrite);
                }

                if (dynActive)
                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.AllocDyn", PassAllocateDynamic);
                    p.Read(_dynDesiredMaskRG, RGUsage.ComputeRead);
                    p.ReadWrite(_poolStateRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_countersRG, RGUsage.ComputeReadWrite);
                    p.Write(_dynPageTableRG, RGUsage.ComputeWrite);
                    p.Write(_dynReverseTableRG, RGUsage.ComputeWrite);
                    p.Write(_dynActiveListRG, RGUsage.ComputeWrite);
                }

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.PrepPre", PassPreparePreExpand);
                    p.Read(_poolStateRG, RGUsage.ComputeRead);
                    p.ReadWrite(_countersRG, RGUsage.ComputeReadWrite);
                    p.Write(_indirectArgsRG, RGUsage.ComputeWrite);
                }

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.ClearStatic", PassClearStatic);
                    p.Read(_indirectArgsRG, RGUsage.IndirectRead);
                    p.Read(_staticActiveDirtyRG, RGUsage.ComputeRead);
                    p.Read(_countersRG, RGUsage.ComputeRead);
                    p.ReadWrite(_staticBrickPoolRG, RGUsage.ComputeReadWrite);
                    p.ProducesOutput();
                }

                if (dynActive)
                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.ClearDyn", PassClearDynamic);
                    p.Read(_indirectArgsRG, RGUsage.IndirectRead);
                    p.Read(_dynActiveListRG, RGUsage.ComputeRead);
                    p.Read(_countersRG, RGUsage.ComputeRead);
                    p.ReadWrite(_dynBrickPoolRG, RGUsage.ComputeReadWrite);
                }

                if (hasInstances)
                {
                    {
                        RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.ExpandChunks", PassExpandChunks);
                        p.Read(_indirectArgsRG, RGUsage.IndirectRead);
                        p.Read(_candidatesRG, RGUsage.ComputeRead);
                        p.ReadWrite(_countersRG, RGUsage.ComputeReadWrite);
                        p.Write(_chunksRG, RGUsage.ComputeWrite);
                    }

                    {
                        RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.PrepPost", PassPreparePostExpand);
                        p.ReadWrite(_countersRG, RGUsage.ComputeReadWrite);
                        p.ReadWrite(_indirectArgsRG, RGUsage.ComputeReadWrite);
                    }

                    for (int bi = 0; bi < _pipeline._activeSurfaceBuckets.Count; ++bi)
                    {
                        uint bucket = _pipeline._activeSurfaceBuckets[bi];
                        RenderGraphPassBuilder p = builder.AddPass($"World3D.Voxel.Voxelize{bucket}", PassVoxelizeBase + bi);
                        p.Read(_indirectArgsRG, RGUsage.IndirectRead);
                        scene._gpu.ReadTables(builder, p, RGUsage.ComputeRead, materials: true);
                        foreach (DrawBucket db in scene._drawLayout.Buckets)
                            p.Read(builder.ImportBuffer(db.Key.Page, "World3D.GeometryPayload"), RGUsage.ComputeRead);
                        p.Read(_staticDirtyMaskRG, RGUsage.ComputeRead);
                        p.Read(_staticPageTableRG, RGUsage.ComputeRead);
                        p.Read(_candidatesRG, RGUsage.ComputeRead);
                        p.Read(_chunksRG, RGUsage.ComputeRead);
                        p.Read(_countersRG, RGUsage.ComputeRead);
                        p.ReadWrite(_staticBrickPoolRG, RGUsage.ComputeReadWrite);
                        if (dynActive)
                        {
                            p.Read(_dynDesiredMaskRG, RGUsage.ComputeRead);
                            p.Read(_dynPageTableRG, RGUsage.ComputeRead);
                            p.ReadWrite(_dynBrickPoolRG, RGUsage.ComputeReadWrite);
                        }
                        p.ProducesOutput();
                    }
                }
                else
                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.PrepPostEmpty", PassPreparePostExpand);
                    p.ReadWrite(_countersRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_indirectArgsRG, RGUsage.ComputeReadWrite);
                }

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.ReclaimEmpty", PassReclaimEmpty);
                    p.Read(_indirectArgsRG, RGUsage.IndirectRead);
                    p.Read(_staticActiveDirtyRG, RGUsage.ComputeRead);
                    p.Read(_staticBrickPoolRG, RGUsage.ComputeRead);
                    p.ReadWrite(_poolStateRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_staticFreeListRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_staticReverseTableRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_staticPageTableRG, RGUsage.ComputeReadWrite);
                    p.ReadWrite(_countersRG, RGUsage.ComputeReadWrite);
                    p.ProducesOutput();
                }

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.FinalizeCounters", PassPrepareFinalize);
                    p.Read(_poolStateRG, RGUsage.ComputeRead);
                    p.ReadWrite(_countersRG, RGUsage.ComputeReadWrite);
                    p.ProducesOutput();
                }

                for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                {
                    RenderGraphPassBuilder p = builder.AddPass($"World3D.Voxel.ClearVol{c}", PassClearVolBase + c);
                    p.Write(_volRG[c], RGUsage.ComputeWrite);
                }

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.InjectStatic", PassInjectStatic);
                    DeclareCommonInjectReads(builder, p);
                    p.Read(_staticReverseTableRG, RGUsage.ComputeRead);
                    p.Read(_staticBrickPoolRG, RGUsage.ComputeRead);
                    for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                        p.ReadWrite(_volRG[c], RGUsage.ComputeReadWrite);
                }

                if (dynActive)
                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.InjectDyn", PassInjectDynamic);
                    DeclareCommonInjectReads(builder, p);
                    p.Read(_indirectArgsRG, RGUsage.IndirectRead);
                    p.Read(_countersRG, RGUsage.ComputeRead);
                    p.Read(_dynReverseTableRG, RGUsage.ComputeRead);
                    p.Read(_dynBrickPoolRG, RGUsage.ComputeRead);
                    for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                        p.ReadWrite(_volRG[c], RGUsage.ComputeReadWrite);
                }

                SetupMipPasses(builder, PassMip0Base, "Mip0");

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.PropGatherStatic", PassPropGatherStatic);
                    for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                        p.Read(_volRG[c], RGUsage.ComputeRead);
                    p.Read(_staticReverseTableRG, RGUsage.ComputeRead);
                    p.Read(_staticBrickPoolRG, RGUsage.ComputeRead);
                    p.Write(_staticPropRG, RGUsage.ComputeWrite);
                }

                if (dynActive)
                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.PropGatherDyn", PassPropGatherDynamic);
                    for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                        p.Read(_volRG[c], RGUsage.ComputeRead);
                    p.Read(_countersRG, RGUsage.ComputeRead);
                    p.Read(_dynReverseTableRG, RGUsage.ComputeRead);
                    p.Read(_dynBrickPoolRG, RGUsage.ComputeRead);
                    p.Write(_dynPropRG, RGUsage.ComputeWrite);
                }

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.PropApplyStatic", PassPropApplyStatic);
                    p.Read(_staticReverseTableRG, RGUsage.ComputeRead);
                    p.Read(_staticPropRG, RGUsage.ComputeRead);
                    for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                        p.ReadWrite(_volRG[c], RGUsage.ComputeReadWrite);
                }

                if (dynActive)
                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.Voxel.PropApplyDyn", PassPropApplyDynamic);
                    p.Read(_countersRG, RGUsage.ComputeRead);
                    p.Read(_dynReverseTableRG, RGUsage.ComputeRead);
                    p.Read(_dynPropRG, RGUsage.ComputeRead);
                    for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                        p.ReadWrite(_volRG[c], RGUsage.ComputeReadWrite);
                }

                SetupMipPasses(builder, PassMip1Base, "Mip1");

                {
                    RenderGraphPassBuilder p = builder.AddPass("World3D.RasterGi.Trace", PassTrace);
                    if (_pipeline._ssrtgiWorkCounters is { } counters)
                        p.ReadWrite(builder.ImportBuffer(counters, "World3D.Ssrtgi.WorkCounters"), RGUsage.ComputeReadWrite);
                    p.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                    if (!_pipeline._frameShadowData.IsEmpty)
                        p.Read(builder.ImportBuffer(_pipeline._frameShadowData.Buffer!, "World3D.ShadowFrame"), RGUsage.ComputeRead);
                    p.Read(gbuffer.Depth, RGUsage.ComputeRead);
                    p.Read(gbuffer.Normal, RGUsage.ComputeRead);
                    p.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                    p.Read(gbuffer.Material, RGUsage.ComputeRead);
                    if (_pipeline._recordedSsrtgi.Enabled)
                    {
                        p.Read(_pipeline._frameBounceSourceRG, RGUsage.ComputeRead);
                        p.Read(scene._frameCurrHiZ, RGUsage.ComputeRead);
                        if (_pipeline._frameReceiverOffsetsRG.IsValid)
                            p.Read(_pipeline._frameReceiverOffsetsRG, RGUsage.ComputeRead);
                        if (_pipeline._ssrtgiCoverage is { } coverage)
                        {
                            _pipeline._frameSsrtgiCoverageRG = builder.ImportTexture(coverage, "World3D.Ssrtgi.Coverage");
                            p.Write(_pipeline._frameSsrtgiCoverageRG, RGUsage.ComputeWrite);
                        }
                    }
                    p.Read(_blueNoiseRG, RGUsage.ComputeRead);
                    if (!_pipeline._recordedSsrtgi.Only)
                    {
                        for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                            p.Read(_volRG[c], RGUsage.ComputeRead);
                    }
                    if (_pipeline._recordedVoxelHasRsm)
                    {
                        if (_pipeline._frameRsmFluxRG.IsValid) p.Read(_pipeline._frameRsmFluxRG, RGUsage.ComputeRead);
                        if (_pipeline._frameRsmNormalRG.IsValid) p.Read(_pipeline._frameRsmNormalRG, RGUsage.ComputeRead);
                        if (_pipeline._frameRsmDepthRG.IsValid) p.Read(_pipeline._frameRsmDepthRG, RGUsage.ComputeRead);
                    }
                    p.Write(_rawDiffRG, RGUsage.ComputeWrite);
                    p.Write(_rawSpecRG, RGUsage.ComputeWrite);
                }

                RenderGraphPassBuilder demosaic = builder.AddPass("World3D.RasterGi.Demosaic", PassDemosaic);
                demosaic.Read(gbuffer.Depth, RGUsage.ComputeRead);
                demosaic.Read(gbuffer.Normal, RGUsage.ComputeRead);
                demosaic.Read(_rawDiffRG, RGUsage.ComputeRead);
                demosaic.Read(_rawSpecRG, RGUsage.ComputeRead);

                // Only the full-resolution pass resolves history, whether it is Demosaic or Upsample.
                RenderGraphPassBuilder temporal = demosaic;
                if (_pipeline._recordedVoxelHalfRes)
                {
                    RGTextureDesc spatialDesc = new() { Extent = builder.GetExtent(_rawDiffRG), Format = Format.Rgba16Float };
                    _spatialDiffRG = builder.CreateTexture(spatialDesc with { Name = "World3D.Voxel.SpatialDiffuse" });
                    _spatialSpecRG = builder.CreateTexture(spatialDesc with { Name = "World3D.Voxel.SpatialSpecular" });
                    _normalResponseRG = builder.CreateTexture(spatialDesc with { Name = "World3D.Voxel.NormalResponse" });
                    demosaic.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                    if (_pipeline._frameReceiverOffsetsRG.IsValid)
                        demosaic.Read(_pipeline._frameReceiverOffsetsRG, RGUsage.ComputeRead);
                    demosaic.Write(_spatialDiffRG, RGUsage.ComputeWrite);
                    demosaic.Write(_spatialSpecRG, RGUsage.ComputeWrite);
                    demosaic.Write(_normalResponseRG, RGUsage.ComputeWrite);

                    temporal = builder.AddPass("World3D.RasterGi.Upsample", PassUpsample);
                    temporal.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                    temporal.Read(gbuffer.Depth, RGUsage.ComputeRead);
                    temporal.Read(gbuffer.Normal, RGUsage.ComputeRead);
                    temporal.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                    temporal.Read(_spatialDiffRG, RGUsage.ComputeRead);
                    temporal.Read(_spatialSpecRG, RGUsage.ComputeRead);
                    temporal.Read(_normalResponseRG, RGUsage.ComputeRead);
                    if (_pipeline._frameReceiverOffsetsRG.IsValid)
                        temporal.Read(_pipeline._frameReceiverOffsetsRG, RGUsage.ComputeRead);
                }
                temporal.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
                temporal.Read(gbuffer.Material, RGUsage.ComputeRead);
                temporal.Read(_prevHistDiffRG, RGUsage.ComputeRead);
                temporal.Read(_prevHistSpecRG, RGUsage.ComputeRead);
                temporal.Read(_prevGeometryRG, RGUsage.ComputeRead);
                temporal.Write(_currHistDiffRG, RGUsage.ComputeWrite);
                temporal.Write(_currHistSpecRG, RGUsage.ComputeWrite);
                temporal.Write(_currGeometryRG, RGUsage.ComputeWrite);
                temporal.ProducesOutput();

                _pipeline._frameGiOutputDiffuseRG = _currHistDiffRG;
                _pipeline._frameGiOutputSpecularRG = _currHistSpecRG;
                _pipeline._frameGiRawDiffuseRG = _rawDiffRG;
            }

            private void DeclareCommonInjectReads(RenderGraphBuilder builder, RenderGraphPassBuilder p)
            {
                World3DScene scene = _pipeline._scene;
                p.Read(builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                if (!_pipeline._frameShadowData.IsEmpty)
                    p.Read(builder.ImportBuffer(_pipeline._frameShadowData.Buffer!, "World3D.ShadowFrame"), RGUsage.ComputeRead);
                if (_pipeline._frameShadowArrayRG.IsValid) p.Read(_pipeline._frameShadowArrayRG, RGUsage.ComputeRead);
                if (_pipeline._frameShadowMinMaxRG.IsValid) p.Read(_pipeline._frameShadowMinMaxRG, RGUsage.ComputeRead);
                if (_pipeline._frameFarHeightRG.IsValid) p.Read(_pipeline._frameFarHeightRG, RGUsage.ComputeRead);
                if (scene._frameCloudShadowRG.IsValid) p.Read(scene._frameCloudShadowRG, RGUsage.ComputeRead);
                if (_pipeline._recordedVoxelHasRsm)
                {
                    if (_pipeline._frameRsmFluxRG.IsValid) p.Read(_pipeline._frameRsmFluxRG, RGUsage.ComputeRead);
                    if (_pipeline._frameRsmDepthRG.IsValid) p.Read(_pipeline._frameRsmDepthRG, RGUsage.ComputeRead);
                }
            }

            private void SetupMipPasses(RenderGraphBuilder builder, int baseId, string prefix)
            {
                int count = _pipeline._voxelMipDispatches.Count;
                for (int c = 0; c < World3DVoxelClipmap.CascadeCount; ++c)
                {
                    for (int s = 0; s < count; ++s)
                    {
                        RenderGraphPassBuilder p = builder.AddPass($"World3D.Voxel.{prefix}.C{c}S{s}", baseId + c * 16 + s);
                        p.ReadWrite(_volRG[c], RGUsage.ComputeReadWrite);
                    }
                }
            }

            void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
            {
                if (passId >= PassMip1Base)
                {
                    int offset = passId - PassMip1Base;
                    ExecuteMipDispatch(in context, offset / 16, offset % 16);
                    return;
                }
                if (passId >= PassMip0Base)
                {
                    int offset = passId - PassMip0Base;
                    ExecuteMipDispatch(in context, offset / 16, offset % 16);
                    return;
                }
                if (passId >= PassClearVolBase)
                {
                    ExecuteClearVolume(in context, passId - PassClearVolBase);
                    return;
                }
                if (passId >= PassVoxelizeBase)
                {
                    ExecuteVoxelize(in context, _pipeline._activeSurfaceBuckets[passId - PassVoxelizeBase]);
                    return;
                }

                switch (passId)
                {
                    case PassInit: ExecuteInit(in context); break;
                    case PassBlueNoise: ExecuteBlueNoise(in context); break;
                    case PassResetAndEvict: ExecutePageManage(in context, 0u); break;
                    case PassSelectDirty: ExecutePageManage(in context, 1u); break;
                    case PassPopAndBind: ExecutePageManage(in context, 2u); break;
                    case PassCullInstances: ExecuteCullInstances(in context); break;
                    case PassAllocateDynamic: ExecutePageManage(in context, 3u); break;
                    case PassPreparePreExpand: ExecutePrepareArgs(in context, 0u); break;
                    case PassClearStatic: ExecuteClearPool(in context, dynamicPool: false); break;
                    case PassClearDynamic: ExecuteClearPool(in context, dynamicPool: true); break;
                    case PassExpandChunks: ExecuteExpandChunks(in context); break;
                    case PassPreparePostExpand: ExecutePrepareArgs(in context, 1u); break;
                    case PassReclaimEmpty: ExecutePageManage(in context, 4u); break;
                    case PassPrepareFinalize: ExecutePrepareArgs(in context, 2u); break;
                    case PassInjectStatic: ExecuteInject(in context, dynamicPool: false); break;
                    case PassInjectDynamic: ExecuteInject(in context, dynamicPool: true); break;
                    case PassPropGatherStatic: ExecutePropagate(in context, mode: 0u, dynamicPool: false); break;
                    case PassPropGatherDynamic: ExecutePropagate(in context, mode: 0u, dynamicPool: true); break;
                    case PassPropApplyStatic: ExecutePropagate(in context, mode: 1u, dynamicPool: false); break;
                    case PassPropApplyDynamic: ExecutePropagate(in context, mode: 1u, dynamicPool: true); break;
                    case PassTrace: ExecuteTrace(in context); break;
                    case PassDemosaic: ExecuteDemosaic(in context); break;
                    case PassUpsample: ExecuteUpsample(in context); break;
                }
            }

            private void ExecuteInit(in RenderGraphContext context)
            {
                uint bpa = (uint)_pipeline._recordedVoxelPlan.BricksPerAxis;
                uint totalSlots = World3DVoxelClipmap.CascadeCount * bpa * bpa * bpa;
                uint staticCap = (uint)_pipeline._voxelAllocStaticCapacity;
                uint itemCount = Math.Max(staticCap, totalSlots);

                VoxelInitRoot root = new(
                    _pipeline._voxelPoolState!.View,
                    _pipeline._voxelStaticFreeList!.View,
                    _pipeline._voxelStaticPageTable!.View,
                    _pipeline._voxelStaticReverseTable!.View,
                    _pipeline._voxelCounters!.View,
                    _pipeline._voxelStaticPropBuffer!.View,
                    staticCap,
                    totalSlots,
                    itemCount,
                    _pipeline._recordedVoxelBudgets[0],
                    _pipeline._recordedVoxelBudgets[1],
                    _pipeline._recordedVoxelBudgets[2],
                    _pipeline._recordedVoxelBudgets[3],
                    0u);
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(_pipeline._voxelInitShader!, in root, new Extent3D((itemCount + 63u) / 64u, 1u, 1u));
            }

            private void ExecuteBlueNoise(in RenderGraphContext context)
            {
                VoxelBlueNoiseRoot root = new(
                    _pipeline._voxelBlueNoise!.GetStorageId(0),
                    64u,
                    1u,
                    0u);
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(_pipeline._voxelBlueNoiseShader!, in root, new Extent3D(8u, 8u, 1u));
            }

            private void ExecutePageManage(in RenderGraphContext context, uint mode)
            {
                uint bpa = (uint)_pipeline._recordedVoxelPlan.BricksPerAxis;
                uint perCascade = bpa * bpa * bpa;
                uint totalStaticSlots = World3DVoxelClipmap.CascadeCount * perCascade;
                uint totalDynSlots = (uint)_pipeline._recordedVoxelDynamicLevels * perCascade;
                uint staticMaskWords = (totalStaticSlots + 31u) / 32u;
                uint dynMaskWords = _pipeline._recordedVoxelDynamicActive ? (totalDynSlots + 31u) / 32u : 0u;
                uint staticCap = (uint)_pipeline._voxelAllocStaticCapacity;
                uint dynCap = _pipeline._recordedVoxelDynamicActive ? (uint)_pipeline._voxelAllocDynamicCapacity : 0u;

                uint itemCount = mode switch
                {
                    0u => Math.Max(totalStaticSlots, Math.Max(staticMaskWords, Math.Max(totalDynSlots, dynCap))),
                    1u => totalStaticSlots,
                    2u => staticCap,
                    3u => totalDynSlots,
                    _ => 0u,
                };

                VoxelPageManageRoot root = new(
                    _pipeline._frameVoxelFrame.View,
                    mode,
                    itemCount);

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                if (mode == 4u)
                {
                    compute.DispatchIndirect(_pipeline._voxelPageManageShader!, in root,
                        _pipeline._voxelIndirectArgs!.Slice(4 * VoxelIndirectStride, 12));
                }
                else if (itemCount > 0u)
                {
                    compute.Dispatch(_pipeline._voxelPageManageShader!, in root, new Extent3D((itemCount + 63u) / 64u, 1u, 1u));
                }
            }

            private void ExecuteCullInstances(in RenderGraphContext context)
            {
                World3DScene scene = _pipeline._scene;
                uint instCount = (uint)scene._instances.End;
                if (instCount == 0u || scene._gpu.Directory == null)
                    return;

                bool hasDyn = _pipeline._recordedVoxelDynamicActive && _pipeline._voxelDynamicBrickPool != null;
                VoxelCullInstancesRoot root = new(
                    scene._recordedView.OriginAnchorCell,
                    scene._gpu.Directory.View,
                    _pipeline._frameVoxelCascades.View,
                    _pipeline._voxelStaticDirtyMask!.View,
                    hasDyn ? _pipeline._voxelDynamicDesiredMask!.View : _pipeline._voxelDummyBuffer!.View,
                    _pipeline._voxelCandidateList!.View,
                    _pipeline._voxelCounters!.View,
                    instCount,
                    VoxelMaxCandidates,
                    (uint)_pipeline._recordedVoxelPlan.BricksPerAxis,
                    (uint)_pipeline._recordedVoxelDynamicLevels,
                    1u,
                    hasDyn ? 1u : 0u,
                    0u,
                    0u);

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(_pipeline._voxelCullInstancesShader!, in root, new Extent3D((instCount + 63u) / 64u, 1u, 1u));
            }

            private void ExecutePrepareArgs(in RenderGraphContext context, uint mode)
            {
                VoxelPrepareArgsRoot root = new(
                    _pipeline._voxelPoolState!.View,
                    _pipeline._voxelCounters!.View,
                    _pipeline._voxelIndirectArgs!.Slice(0 * VoxelIndirectStride, 16).View,
                    _pipeline._voxelIndirectArgs!.Slice(1 * VoxelIndirectStride, 16).View,
                    _pipeline._voxelIndirectArgs!.Slice(2 * VoxelIndirectStride, 16).View,
                    _pipeline._voxelIndirectArgs!.Slice(3 * VoxelIndirectStride, 16).View,
                    _pipeline._voxelIndirectArgs!.Slice(4 * VoxelIndirectStride, 16).View,
                    _pipeline._voxelIndirectArgs!.Slice(5 * VoxelIndirectStride, 16).View,
                    mode,
                    (uint)_pipeline._voxelAllocStaticCapacity,
                    _pipeline._recordedVoxelDynamicActive ? (uint)_pipeline._voxelAllocDynamicCapacity : 0u,
                    VoxelMaxCandidates,
                    VoxelMaxChunks,
                    0u,
                    0u,
                    0u);

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(_pipeline._voxelPrepareArgsShader!, in root, new Extent3D(1u, 1u, 1u));
            }

            private void ExecuteClearPool(in RenderGraphContext context, bool dynamicPool)
            {
                uint capacity = dynamicPool ? (uint)_pipeline._voxelAllocDynamicCapacity : (uint)_pipeline._voxelAllocStaticCapacity;
                VoxelClearRoot root = new(
                    dynamicPool ? _pipeline._voxelDynamicActiveList!.View : _pipeline._voxelStaticActiveDirtyList!.View,
                    dynamicPool ? _pipeline._voxelDynamicBrickPool!.View : _pipeline._voxelStaticBrickPool!.View,
                    _pipeline._voxelCounters!.View,
                    GPUTextureId.Invalid,
                    0u,
                    dynamicPool ? 6u : 5u,
                    capacity,
                    0u);

                int slot = dynamicPool ? 1 : 0;
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.DispatchIndirect(_pipeline._voxelClearShader!, in root, _pipeline._voxelIndirectArgs!.Slice((ulong)slot * VoxelIndirectStride, 12));
            }

            private void ExecuteClearVolume(in RenderGraphContext context, int cascade)
            {
                uint res = (uint)_pipeline._recordedVoxelPlan.Resolution;
                VoxelClearRoot root = new(
                    _pipeline._voxelDummyBuffer!.View,
                    _pipeline._voxelDummyBuffer!.View,
                    _pipeline._voxelCounters!.View,
                    _pipeline._voxelVolumes[cascade]!.GetStorageId(0),
                    1u,
                    0u,
                    0u,
                    res);

                uint g = (res + 3u) / 4u;
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(_pipeline._voxelClearShader!, in root, new Extent3D(g, g, g));
            }

            private void ExecuteExpandChunks(in RenderGraphContext context)
            {
                VoxelExpandChunksRoot root = new(
                    _pipeline._voxelCandidateList!.View,
                    _pipeline._voxelChunkList!.View,
                    _pipeline._voxelCounters!.View,
                    VoxelMaxCandidates,
                    VoxelMaxChunks);

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.DispatchIndirect(_pipeline._voxelExpandChunksShader!, in root, _pipeline._voxelIndirectArgs!.Slice(2 * VoxelIndirectStride, 12));
            }

            private void ExecuteVoxelize(in RenderGraphContext context, uint surfaceBucket)
            {
                World3DScene scene = _pipeline._scene;
                string module = scene._surfaceBucketModules[(int)surfaceBucket];
                Shader shader = _pipeline.GetVoxelSurfaceShader(module);
                bool hasDyn = _pipeline._recordedVoxelDynamicActive && _pipeline._voxelDynamicBrickPool != null;
                GPUBufferView dummy = _pipeline._voxelDummyBuffer!.View;

                VoxelVoxelizeRoot root = new(
                    scene._recordedView.OriginAnchorCell,
                    scene._gpu.Directory!.View,
                    _pipeline._frameVoxelCascades.View,
                    _pipeline._voxelStaticDirtyMask!.View,
                    _pipeline._voxelStaticPageTable!.View,
                    _pipeline._voxelStaticBrickPool!.View,
                    hasDyn ? _pipeline._voxelDynamicDesiredMask!.View : dummy,
                    hasDyn ? _pipeline._voxelDynamicPageTable!.View : dummy,
                    hasDyn ? _pipeline._voxelDynamicBrickPool!.View : dummy,
                    _pipeline._voxelCandidateList!.View,
                    _pipeline._voxelChunkList!.View,
                    _pipeline._voxelCounters!.View,
                    (uint)_pipeline._recordedVoxelPlan.BricksPerAxis,
                    (uint)_pipeline._voxelAllocStaticCapacity,
                    hasDyn ? (uint)_pipeline._voxelAllocDynamicCapacity : 0u,
                    VoxelMaxChunks,
                    surfaceBucket,
                    hasDyn ? 1u : 0u,
                    0u,
                    0u);

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.DispatchIndirect(shader, in root, _pipeline._voxelIndirectArgs!.Slice(3 * VoxelIndirectStride, 12));
            }

            private void ExecuteInject(in RenderGraphContext context, bool dynamicPool)
            {
                World3DScene scene = _pipeline._scene;
                uint capacity = dynamicPool ? (uint)_pipeline._voxelAllocDynamicCapacity : (uint)_pipeline._voxelAllocStaticCapacity;
                VoxelInjectRoot root = new(
                    _pipeline._frameVoxelFrame.View,
                    scene._frameViews.View,
                    _pipeline._frameShadowData.View,
                    _pipeline._voxelVolumes[0]!.GetStorageId(0),
                    _pipeline._voxelVolumes[1]!.GetStorageId(0),
                    _pipeline._voxelVolumes[2]!.GetStorageId(0),
                    _pipeline._voxelVolumes[3]!.GetStorageId(0),
                    dynamicPool ? 1u : 0u,
                    0u);

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                if (dynamicPool)
                    compute.DispatchIndirect(_pipeline._voxelInjectShader!, in root, _pipeline._voxelIndirectArgs!.Slice(5 * VoxelIndirectStride, 12));
                else
                    compute.Dispatch(_pipeline._voxelInjectShader!, in root, new Extent3D(capacity, 1u, 1u));
            }

            private void ExecuteMipDispatch(in RenderGraphContext context, int cascade, int stepIdx)
            {
                MipDispatchDesc desc = _pipeline._voxelMipDispatches[stepIdx];
                Texture vol = _pipeline._voxelVolumes[cascade]!;
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                if (desc.IsChain)
                {
                    VoxelMipChainRoot root = new(
                        GPUTextureId.FromSampled(vol),
                        vol.GetStorageId(desc.SrcMip + 1),
                        vol.GetStorageId(desc.SrcMip + 2),
                        vol.GetStorageId(desc.SrcMip + 3),
                        desc.SrcMip,
                        desc.Size1,
                        desc.Size2,
                        desc.Size3);
                    uint g = (desc.Size1 + 3u) / 4u;
                    compute.Dispatch(_pipeline._voxelMipChainShader!, in root, new Extent3D(g, g, g));
                }
                else
                {
                    VoxelMipRoot root = new(
                        GPUTextureId.FromSampled(vol),
                        vol.GetStorageId(desc.SrcMip + 1),
                        desc.SrcMip,
                        desc.Size1,
                        0u,
                        0u);
                    uint g = (desc.Size1 + 3u) / 4u;
                    compute.Dispatch(_pipeline._voxelMipShader!, in root, new Extent3D(g, g, g));
                }
            }

            private void ExecutePropagate(in RenderGraphContext context, uint mode, bool dynamicPool)
            {
                uint capacity = dynamicPool ? (uint)_pipeline._voxelAllocDynamicCapacity : (uint)_pipeline._voxelAllocStaticCapacity;
                VoxelPropagateRoot root = new(
                    _pipeline._frameVoxelCascades.View,
                    dynamicPool ? _pipeline._voxelDynamicReverseTable!.View : _pipeline._voxelStaticReverseTable!.View,
                    dynamicPool ? _pipeline._voxelDynamicBrickPool!.View : _pipeline._voxelStaticBrickPool!.View,
                    dynamicPool ? _pipeline._voxelDynamicPropBuffer!.View : _pipeline._voxelStaticPropBuffer!.View,
                    _pipeline._voxelCounters!.View,
                    mode == 0u ? GPUTextureId.FromSampled(_pipeline._voxelVolumes[0]!) : _pipeline._voxelVolumes[0]!.GetStorageId(0),
                    mode == 0u ? GPUTextureId.FromSampled(_pipeline._voxelVolumes[1]!) : _pipeline._voxelVolumes[1]!.GetStorageId(0),
                    mode == 0u ? GPUTextureId.FromSampled(_pipeline._voxelVolumes[2]!) : _pipeline._voxelVolumes[2]!.GetStorageId(0),
                    mode == 0u ? GPUTextureId.FromSampled(_pipeline._voxelVolumes[3]!) : _pipeline._voxelVolumes[3]!.GetStorageId(0),
                    Math.Clamp(_pipeline.RasterGi.PropagationDecay, 0f, 1.5f),
                    mode,
                    dynamicPool ? 1u : 0u,
                    (uint)_pipeline._recordedVoxelPlan.BricksPerAxis,
                    capacity,
                    0u,
                    0u,
                    0u);

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                if (dynamicPool)
                    compute.DispatchIndirect(_pipeline._voxelPropagateShader!, in root, _pipeline._voxelIndirectArgs!.Slice(5 * VoxelIndirectStride, 12));
                else
                    compute.Dispatch(_pipeline._voxelPropagateShader!, in root, new Extent3D(capacity, 1u, 1u));
            }

            private GPUTextureId GetReceiverOffsets(in RenderGraphContext context) => _pipeline._frameReceiverOffsetsRG.IsValid
                ? context.GetTexture(_pipeline._frameReceiverOffsetsRG).SampledId : GPUTextureId.Invalid;

            private void ExecuteTrace(in RenderGraphContext context)
            {
                World3DScene scene = _pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                Extent3D traceExt = _pipeline._giRawDiffuse!.Extent;

                RasterGiTraceRoot root = new(
                    _pipeline._frameVoxelFrame.View,
                    scene._frameViews.View,
                    _pipeline._frameShadowData.View,
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Material)),
                    _pipeline._recordedSsrtgi.Only ? GPUTextureId.Invalid : _pipeline._voxelVolumes[0]!.SampledId,
                    _pipeline._recordedSsrtgi.Only ? GPUTextureId.Invalid : _pipeline._voxelVolumes[1]!.SampledId,
                    _pipeline._recordedSsrtgi.Only ? GPUTextureId.Invalid : _pipeline._voxelVolumes[2]!.SampledId,
                    _pipeline._recordedSsrtgi.Only ? GPUTextureId.Invalid : _pipeline._voxelVolumes[3]!.SampledId,
                    _pipeline._giRawDiffuse!.GetStorageId(0),
                    _pipeline._giRawSpecular!.GetStorageId(0),
                    _pipeline._recordedSsrtgi.Enabled ? context.GetTexture(_pipeline._frameBounceSourceRG).SampledId : GPUTextureId.Invalid,
                    _pipeline._recordedSsrtgi.Enabled ? context.GetTexture(scene._frameCurrHiZ).SampledId : GPUTextureId.Invalid,
                    _pipeline._frameSsrtgiCoverageRG.IsValid ? context.GetTexture(_pipeline._frameSsrtgiCoverageRG).StorageId : GPUTextureId.Invalid,
                    _pipeline._recordedSsrtgi.Flags, _pipeline._recordedSsrtgi.MaxDistanceMeters,
                    _pipeline._recordedSsrtgi.Enabled ? scene._recordedHiZMipCount : 0u,
                    _pipeline._ssrtgiWorkCounters?.View ?? default,
                    GetReceiverOffsets(in context));

                Material trace = _pipeline._ssrtgiWorkCounters == null ? _pipeline._rasterGiTraceMaterial! : _pipeline._rasterGiWorkTraceMaterial!;
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(trace, in root, new Extent3D((traceExt.X + 7u) / 8u, (traceExt.Y + 7u) / 8u, 1u));
            }

            private void ExecuteDemosaic(in RenderGraphContext context)
            {
                World3DScene scene = _pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                Extent3D traceExt = context.GetExtent(_rawDiffRG);
                Extent2D fullExt = context.Viewport;
                bool halfRes = _pipeline._recordedVoxelHalfRes;

                RasterGiDemosaicRoot root = new(
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                    halfRes ? GPUTextureId.Invalid : GPUTextureId.FromSampled(context.GetTexture(gbuffer.MotionVectors)),
                    halfRes ? GPUTextureId.Invalid : GPUTextureId.FromSampled(context.GetTexture(gbuffer.Material)),
                    GPUTextureId.FromSampled(context.GetTexture(_rawDiffRG)),
                    GPUTextureId.FromSampled(context.GetTexture(_rawSpecRG)),
                    halfRes ? GPUTextureId.Invalid : GPUTextureId.FromSampled(context.GetTexture(_prevHistDiffRG)),
                    halfRes ? GPUTextureId.Invalid : GPUTextureId.FromSampled(context.GetTexture(_prevHistSpecRG)),
                    halfRes ? GPUTextureId.Invalid : GPUTextureId.FromSampled(context.GetTexture(_prevGeometryRG)),
                    context.GetTexture(halfRes ? _spatialDiffRG : _currHistDiffRG).GetStorageId(0),
                    context.GetTexture(halfRes ? _spatialSpecRG : _currHistSpecRG).GetStorageId(0),
                    halfRes ? GPUTextureId.Invalid : context.GetTexture(_currGeometryRG).GetStorageId(0),
                    traceExt.X,
                    traceExt.Y,
                    fullExt.X,
                    fullExt.Y,
                    halfRes ? 1u : 0u,
                    _pipeline.VoxelFrameIndex,
                    _pipeline._recordedVoxelTemporalAlpha,
                    halfRes ? GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)) : GPUTextureId.Invalid,
                    halfRes ? context.GetTexture(_normalResponseRG).GetStorageId(0) : GPUTextureId.Invalid,
                    _pipeline._recordedSsrtgi.InterleavedDiffuse,
                    GetReceiverOffsets(in context));

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(_pipeline._rasterGiDemosaicShader!, in root, new Extent3D((traceExt.X + 7u) / 8u, (traceExt.Y + 7u) / 8u, 1u));
            }

            private void ExecuteUpsample(in RenderGraphContext context)
            {
                World3DScene scene = _pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                Extent2D fullExt = context.Viewport;
                Extent3D halfExt = context.GetExtent(_spatialDiffRG);

                RasterGiUpsampleRoot root = new(
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                    GPUTextureId.FromSampled(context.GetTexture(_spatialDiffRG)),
                    GPUTextureId.FromSampled(context.GetTexture(_spatialSpecRG)),
                    context.GetTexture(_currHistDiffRG).GetStorageId(0),
                    context.GetTexture(_currHistSpecRG).GetStorageId(0),
                    fullExt.X,
                    fullExt.Y,
                    halfExt.X,
                    halfExt.Y,
                    _pipeline.VoxelFrameIndex,
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                    GPUTextureId.FromSampled(context.GetTexture(_normalResponseRG)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.MotionVectors)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Material)),
                    GPUTextureId.FromSampled(context.GetTexture(_prevHistDiffRG)),
                    GPUTextureId.FromSampled(context.GetTexture(_prevHistSpecRG)),
                    GPUTextureId.FromSampled(context.GetTexture(_prevGeometryRG)),
                    context.GetTexture(_currGeometryRG).GetStorageId(0),
                    _pipeline._recordedVoxelTemporalAlpha,
                    scene._frameViews.View,
                    _pipeline._recordedSsrtgi.InterleavedDiffuse,
                    GetReceiverOffsets(in context));

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(_pipeline._rasterGiUpsampleShader!, in root, new Extent3D((fullExt.X + 7u) / 8u, (fullExt.Y + 7u) / 8u, 1u));
            }
        }

        private readonly record struct StaticDirtyBounds(World3DPosition MinWorld, World3DPosition MaxWorld);
        private readonly record struct MipDispatchDesc(bool IsChain, uint SrcMip, uint Size1, uint Size2, uint Size3);

        [StructLayout(LayoutKind.Sequential, Size = 16)]
        private readonly record struct VoxelCandidateGpu(uint InstanceSlot, uint CascadeIndex, uint Lod, uint TriangleCount);

        [StructLayout(LayoutKind.Sequential, Size = 8)]
        private readonly record struct VoxelChunkGpu(uint CandidateIndex, uint StartTriangle);

        [StructLayout(LayoutKind.Sequential, Size = 80)]
        private readonly record struct VoxelInitRoot(
            GPUBufferView PoolState, GPUBufferView StaticFreeList, GPUBufferView StaticPageTable,
            GPUBufferView StaticReverseTable, GPUBufferView StaticCounters, GPUBufferView StaticPropBuffer,
            uint StaticCapacity, uint TotalStaticSlots, uint ItemCount,
            uint Budget0, uint Budget1, uint Budget2, uint Budget3, uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 16)]
        private readonly record struct VoxelBlueNoiseRoot(GPUTextureId OutputLut, uint Size, uint Seed, uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 16)]
        private readonly record struct VoxelPageManageRoot(GPUBufferView Frame, uint Mode, uint ItemCount);

        [StructLayout(LayoutKind.Explicit, Size = 96)]
        private readonly record struct VoxelCullInstancesRoot(
            [field: FieldOffset(0)] World3DCell OriginAnchorCell,
            [field: FieldOffset(16)] GPUBufferView Directory,
            [field: FieldOffset(24)] GPUBufferView Cascades,
            [field: FieldOffset(32)] GPUBufferView StaticDirtyMask,
            [field: FieldOffset(40)] GPUBufferView DynamicDesiredMask,
            [field: FieldOffset(48)] GPUBufferView CandidateList,
            [field: FieldOffset(56)] GPUBufferView Counters,
            [field: FieldOffset(64)] uint InstanceCount,
            [field: FieldOffset(68)] uint MaxCandidates,
            [field: FieldOffset(72)] uint BricksPerAxis,
            [field: FieldOffset(76)] uint DynamicLevelCount,
            [field: FieldOffset(80)] uint HasStaticDirty,
            [field: FieldOffset(84)] uint EnableDynamic,
            [field: FieldOffset(88)] uint Reserved0,
            [field: FieldOffset(92)] uint Reserved1);

        [StructLayout(LayoutKind.Sequential, Size = 96)]
        private readonly record struct VoxelPrepareArgsRoot(
            GPUBufferView PoolState, GPUBufferView Counters,
            GPUBufferView ClearStaticArgs, GPUBufferView ClearDynamicArgs,
            GPUBufferView ExpandChunksArgs, GPUBufferView VoxelizeArgs,
            GPUBufferView ReclaimEmptyArgs, GPUBufferView InjectDynamicArgs,
            uint Mode, uint StaticCapacity, uint DynamicCapacity, uint MaxCandidates,
            uint MaxChunks, uint Reserved0, uint Reserved1, uint Reserved2);

        [StructLayout(LayoutKind.Sequential, Size = 32)]
        private readonly record struct VoxelExpandChunksRoot(
            GPUBufferView CandidateList, GPUBufferView ChunkList, GPUBufferView Counters,
            uint MaxCandidates, uint MaxChunks);

        [StructLayout(LayoutKind.Sequential, Size = 44)]
        private readonly record struct VoxelClearRoot(
            GPUBufferView ActiveBrickList, GPUBufferView BrickPool, GPUBufferView Counters,
            GPUTextureId VolumeTex, uint Mode, uint BrickLimitCounterOffset, uint BrickCapacity, uint VolumeResolution);

        [StructLayout(LayoutKind.Explicit, Size = 136)]
        private readonly record struct VoxelVoxelizeRoot(
            [field: FieldOffset(0)] World3DCell OriginAnchorCell,
            [field: FieldOffset(16)] GPUBufferView Directory,
            [field: FieldOffset(24)] GPUBufferView Cascades,
            [field: FieldOffset(32)] GPUBufferView StaticDirtyMask,
            [field: FieldOffset(40)] GPUBufferView StaticPageTable,
            [field: FieldOffset(48)] GPUBufferView StaticBrickPool,
            [field: FieldOffset(56)] GPUBufferView DynamicDesiredMask,
            [field: FieldOffset(64)] GPUBufferView DynamicPageTable,
            [field: FieldOffset(72)] GPUBufferView DynamicBrickPool,
            [field: FieldOffset(80)] GPUBufferView CandidateList,
            [field: FieldOffset(88)] GPUBufferView ChunkList,
            [field: FieldOffset(96)] GPUBufferView Counters,
            [field: FieldOffset(104)] uint BricksPerAxis,
            [field: FieldOffset(108)] uint StaticCapacity,
            [field: FieldOffset(112)] uint DynamicCapacity,
            [field: FieldOffset(116)] uint MaxChunks,
            [field: FieldOffset(120)] uint TargetSurfaceBucket,
            [field: FieldOffset(124)] uint EnableDynamic,
            [field: FieldOffset(128)] uint Reserved0,
            [field: FieldOffset(132)] uint Reserved1);

        [StructLayout(LayoutKind.Sequential, Size = 48)]
        private readonly record struct VoxelInjectRoot(
            GPUBufferView Frame, GPUBufferView Views, GPUBufferView ShadowFrame,
            GPUTextureId Vol0, GPUTextureId Vol1, GPUTextureId Vol2, GPUTextureId Vol3,
            uint DynamicMode, uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 24)]
        private readonly record struct VoxelMipRoot(
            GPUTextureId SrcTex, GPUTextureId DstTex, uint SrcMip, uint DstSize, uint Reserved0, uint Reserved1);

        [StructLayout(LayoutKind.Sequential, Size = 32)]
        private readonly record struct VoxelMipChainRoot(
            GPUTextureId SrcTex, GPUTextureId DstMip1, GPUTextureId DstMip2, GPUTextureId DstMip3,
            uint SrcMip, uint DstMip1Size, uint DstMip2Size, uint DstMip3Size);

        [StructLayout(LayoutKind.Sequential, Size = 88)]
        private readonly record struct VoxelPropagateRoot(
            GPUBufferView Cascades, GPUBufferView ReverseTable, GPUBufferView BrickPool,
            GPUBufferView PropBrickBuffer, GPUBufferView Counters,
            GPUTextureId Vol0, GPUTextureId Vol1, GPUTextureId Vol2, GPUTextureId Vol3,
            float PropagationDecay, uint Mode, uint DynamicMode, uint BricksPerAxis, uint PoolCapacity,
            uint Reserved0, uint Reserved1, uint Reserved2);

        private readonly record struct SsrtgiTraceState(bool Enabled, bool Only, bool Reference, float MaxDistanceMeters)
        {
            /// <summary>Gets the mode bits consumed by the diffuse tracer.</summary>
            public uint Flags => (Enabled ? 1u : 0u) | (Only ? 2u : 0u) | (Reference ? 4u : 0u);

            /// <summary>Gets whether reconstruction uses the bounds for spatially interleaved screen directions.</summary>
            public uint InterleavedDiffuse => Enabled ? 1u : 0u;
        }

        [StructLayout(LayoutKind.Sequential, Size = 100)]
        private readonly record struct RasterGiTraceRoot(
            GPUBufferView Frame, GPUBufferView Views, GPUBufferView ShadowFrame,
            GPUTextureId DepthTex, GPUTextureId NormalTex, GPUTextureId EmissiveTex, GPUTextureId MaterialTex,
            GPUTextureId Vol0, GPUTextureId Vol1, GPUTextureId Vol2, GPUTextureId Vol3,
            GPUTextureId OutDiffuseTex, GPUTextureId OutSpecularTex,
            GPUTextureId BounceSource, GPUTextureId HiZ, GPUTextureId OutCoverage,
            uint SsrtgiFlags, float SsrtgiMaxDistance, uint HiZMipCount, GPUBufferView WorkCounters, GPUTextureId ReceiverOffsets);

        [StructLayout(LayoutKind.Explicit, Size = 496)]
        private readonly record struct VoxelFrameGpu(
            [field: FieldOffset(0)] World3DCascadeGpu RsmCascade,
            [field: FieldOffset(96)] Matrix4x4 InvRsmLightViewProj,
            [field: FieldOffset(160)] Vector4 SunColor,
            [field: FieldOffset(176)] Vector4 SunDirIntensity,
            [field: FieldOffset(192)] Vector4 SkyHorizonAndAmbientFloor,
            [field: FieldOffset(208)] Vector4 SkyZenithAndFrameIndex,
            [field: FieldOffset(224)] uint Budget0,
            [field: FieldOffset(228)] uint Budget1,
            [field: FieldOffset(232)] uint Budget2,
            [field: FieldOffset(236)] uint Budget3,
            [field: FieldOffset(240)] GPUBufferView Cascades,
            [field: FieldOffset(248)] GPUBufferView EvictBoxes,
            [field: FieldOffset(256)] GPUBufferView PoolState,
            [field: FieldOffset(264)] GPUBufferView StaticFreeList,
            [field: FieldOffset(272)] GPUBufferView StaticPageTable,
            [field: FieldOffset(280)] GPUBufferView StaticReverseTable,
            [field: FieldOffset(288)] GPUBufferView StaticDirtyMask,
            [field: FieldOffset(296)] GPUBufferView DirtyQueue,
            [field: FieldOffset(304)] GPUBufferView ActiveDirtyList,
            [field: FieldOffset(312)] GPUBufferView DynamicDesiredMask,
            [field: FieldOffset(320)] GPUBufferView DynamicPageTable,
            [field: FieldOffset(328)] GPUBufferView DynamicReverseTable,
            [field: FieldOffset(336)] GPUBufferView DynamicActiveList,
            [field: FieldOffset(344)] GPUBufferView StaticBrickPool,
            [field: FieldOffset(352)] GPUBufferView DynamicBrickPool,
            [field: FieldOffset(360)] GPUBufferView Counters,
            [field: FieldOffset(368)] GPUBufferView PointLights,
            [field: FieldOffset(376)] GPUBufferView ReservedView0,
            [field: FieldOffset(384)] GPUTextureId BlueNoiseTex,
            [field: FieldOffset(388)] GPUTextureId RsmDepthTex,
            [field: FieldOffset(392)] GPUTextureId Vol0,
            [field: FieldOffset(396)] GPUTextureId Vol1,
            [field: FieldOffset(400)] GPUTextureId Vol2,
            [field: FieldOffset(404)] GPUTextureId Vol3,
            [field: FieldOffset(408)] uint BricksPerAxis,
            [field: FieldOffset(412)] uint StaticCapacity,
            [field: FieldOffset(416)] uint DynamicCapacity,
            [field: FieldOffset(420)] uint DynamicLevelCount,
            [field: FieldOffset(424)] uint EvictBoxCount,
            [field: FieldOffset(428)] uint StaticMaskWords,
            [field: FieldOffset(432)] uint DynamicMaskWords,
            [field: FieldOffset(436)] uint TotalStaticSlots,
            [field: FieldOffset(440)] uint TotalDynamicSlots,
            [field: FieldOffset(444)] uint PointLightCount,
            [field: FieldOffset(448)] float RsmDepthRange,
            [field: FieldOffset(452)] float EmissiveBoost,
            [field: FieldOffset(456)] float IndirectDiffuseIntensity,
            [field: FieldOffset(460)] float IndirectSpecularIntensity,
            [field: FieldOffset(464)] uint HasRsm,
            [field: FieldOffset(468)] uint HalfResMode,
            [field: FieldOffset(472)] uint TraceWidth,
            [field: FieldOffset(476)] uint TraceHeight,
            [field: FieldOffset(480)] uint FullWidth,
            [field: FieldOffset(484)] uint FullHeight,
            [field: FieldOffset(488)] uint Reserved0,
            [field: FieldOffset(492)] uint Reserved1);
    }
}
