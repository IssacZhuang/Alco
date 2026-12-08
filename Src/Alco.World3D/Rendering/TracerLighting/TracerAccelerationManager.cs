using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.Rendering;
using GpuBuffer = Alco.Graphics.Buffer;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed class TracerAccelerationManager : IDisposable
    {
        private const byte MaskOpaqueStatic = 0x01;
        private const byte MaskAlphaMask = 0x02;
        private const byte MaskDynamic = 0x04;
        private const byte MaskFarProxy = 0x08;
        private const byte MaskGi = 0x10;
        private const byte MaskGiOpaque = 0x20;
        private const int CompactionChunkCapacity = 64;

        private enum BlasState : byte
        {
            Empty,
            Building,
            PendingSize,
            ReadyToCompact,
            Compacting,
            Ready,
        }

        private enum TlasAction : byte
        {
            None,
            Build,
            Refit,
        }

        private readonly World3DScene _scene;
        private readonly Dictionary<GeometryEntry, GeometryBlasBucket> _geometryBuckets = [];
        private readonly Dictionary<int, TrackedInstance> _trackedInstances = [];
        private readonly List<BuildRequest> _buildQueue = [];
        private readonly Queue<BlasSlot> _compactionQueue = new();
        private readonly List<BlasBuildJob> _frameBuilds = [];
        private readonly List<BlasCompactJob> _frameCompactions = [];
        private readonly List<BlasSlot> _pendingSizeSlots = [];
        private readonly List<TlasInstanceDesc> _frameTlasInstances = [];
        private readonly List<CompactionChunk> _compactionChunks = [];
        private readonly Stack<int> _freeCompactionSlots = new();
        private readonly HashSet<GpuBuffer> _frameReadPayloadBuffers = [];
        private readonly Tlas?[] _tlasRing = new Tlas?[2];

        private int _activeTlasSlot = -1;
        private Tlas? _activeTlas;
        private World3DCell _tlasOriginAnchorCell;
        private bool _hasBuiltTlasOnce;
        private bool _topologyDirty = true;
        private bool _transformsDirty;
        private int _consecutiveRefits;
        private uint _planCounter;

        private TlasAction _frameTlasAction;
        private Tlas? _frameSourceTlas;
        private Tlas? _frameTargetTlas;
        private Tlas? _frameAllocatedTlas;
        private int _frameTargetTlasSlot = -1;
        private bool _frameClearTlas;
        private bool _frameHasTlas;
        private World3DCell _frameAnchorCell;
        private int _frameLod0Count;
        private int _frameLod1Count;
        private int _frameLod2Count;
        private int _frameLod3Count;
        private ulong _totalSavedBytes;

        public TracerAccelerationManager(World3DScene scene)
        {
            _scene = scene;
        }

        public Tlas? ActiveTlas => _frameHasTlas ? _frameTargetTlas : null;
        public int ActiveTlasInstanceCount => _frameHasTlas ? _frameTlasInstances.Count : 0;
        public ulong ActiveTlasBytes => _frameHasTlas && _frameTargetTlas != null ? _frameTargetTlas.SizeBytes : 0ul;
        public bool HasTlas => _frameHasTlas && _frameTargetTlas != null;
        public bool FrameHasBuilds => _frameBuilds.Count > 0;
        public bool FrameHasCompactions => _frameCompactions.Count > 0;
        public bool FrameHasTlasWork => _frameTlasAction != TlasAction.None;
        public bool FrameTlasIsRefit => _frameTlasAction == TlasAction.Refit;
        public Tlas? FrameSourceTlas => _frameSourceTlas;
        public Tlas? FrameTargetTlas => _frameTargetTlas;
        public int FrameBuildCount => _frameBuilds.Count;
        public int FrameCompactionCount => _frameCompactions.Count;
        public ReadOnlySpan<TlasInstanceDesc> FrameTlasInstances => CollectionsMarshal.AsSpan(_frameTlasInstances);
        public World3DCell FrameAnchorCell => _frameAnchorCell;
        public bool FrameTlasRebuilt => _frameTlasAction == TlasAction.Build;
        public bool FrameTlasRefitted => _frameTlasAction == TlasAction.Refit;
        public int FrameLod0Count => _frameLod0Count;
        public int FrameLod1Count => _frameLod1Count;
        public int FrameLod2Count => _frameLod2Count;
        public int FrameLod3Count => _frameLod3Count;

        public void OnGeometryLodCompleted(GeometryEntry geometry, int lod)
        {
            _ = geometry;
            _ = lod;
            _topologyDirty = true;
        }

        public void OnGeometryRemoved(GeometryEntry geometry)
        {
            if (!_geometryBuckets.Remove(geometry, out GeometryBlasBucket? bucket))
                return;

            foreach (BlasSlot? slot in bucket.Slots)
            {
                if (slot == null)
                    continue;
                if (slot.ReadbackSlot >= 0)
                {
                    _freeCompactionSlots.Push(slot.ReadbackSlot);
                    slot.ReadbackSlot = -1;
                }
                _pendingSizeSlots.Remove(slot);
                slot.PendingBlas?.Dispose();
                slot.PendingBlas = null;
                slot.Blas?.Dispose();
                slot.Blas = null;
                slot.State = BlasState.Empty;
            }
            _topologyDirty = true;
        }

        public void OnInstanceAdded(int slot, InstanceEntry instance)
        {
            _ = instance;
            _trackedInstances[slot] = new TrackedInstance(slot);
            _topologyDirty = true;
        }

        public void OnInstanceUpdated(int slot, InstanceEntry previous, InstanceEntry current)
        {
            if (!_trackedInstances.ContainsKey(slot))
            {
                _trackedInstances[slot] = new TrackedInstance(slot);
                _topologyDirty = true;
                return;
            }

            bool topologyChanged = !ReferenceEquals(previous.Geometry, current.Geometry)
                || previous.Material.Route.AlphaMode != current.Material.Route.AlphaMode
                || previous.Description.CastsShadow != current.Description.CastsShadow
                || previous.Description.Dynamic != current.Description.Dynamic
                || previous.Description.AffectsGlobalIllumination != current.Description.AffectsGlobalIllumination
                || (previous.Description.Fade > 0.001f) != (current.Description.Fade > 0.001f);

            if (topologyChanged)
                _topologyDirty = true;
            else if (previous.Description.Transform != current.Description.Transform)
                _transformsDirty = true;
        }

        public void OnInstanceRemoved(int slot, InstanceEntry instance)
        {
            _ = instance;
            if (_trackedInstances.Remove(slot))
                _topologyDirty = true;
        }

        public void OnMaterialUpdated(MaterialEntry material, MaterialRoute previousRoute, MaterialRoute nextRoute,
            in MaterialGpu previousGpu, in MaterialGpu nextGpu)
        {
            _ = previousGpu;
            _ = nextGpu;
            if (material.Instances.Count != 0 && previousRoute.AlphaMode != nextRoute.AlphaMode)
                _topologyDirty = true;
        }

        public void PrepareFrame(RenderContext context, in World3DCamera camera, in World3DView primaryView)
        {
            _frameBuilds.Clear();
            _frameCompactions.Clear();
            _frameTlasInstances.Clear();
            _frameTlasAction = TlasAction.None;
            _frameSourceTlas = null;
            _frameTargetTlas = null;
            _frameAllocatedTlas = null;
            _frameTargetTlasSlot = -1;
            _frameClearTlas = false;
            _frameHasTlas = false;
            _frameLod0Count = 0;
            _frameLod1Count = 0;
            _frameLod2Count = 0;
            _frameLod3Count = 0;

            PollCompletedCompactionQueries(context);

            if (!_scene._recordedWorld)
            {
                _frameHasTlas = _activeTlas != null;
                _frameTargetTlas = _activeTlas;
                _frameAnchorCell = _tlasOriginAnchorCell;
                return;
            }

            ++_planCounter;
            _buildQueue.Clear();

            World3DTracerBvhSettings bvh = _scene.Tracer.Bvh;
            World3DCell anchor = primaryView.OriginAnchorCell;
            _frameAnchorCell = anchor;
            if (!_hasBuiltTlasOnce || anchor != _tlasOriginAnchorCell)
                _topologyDirty = true;

            float lodScale = Math.Max(0f, bvh.LodDistanceScale);
            float lodBias = float.IsFinite(bvh.LodDistanceBiasMeters) ? bvh.LodDistanceBiasMeters : 0f;
            float hyst = Math.Clamp(bvh.LodHysteresisFraction, 0f, 0.5f);
            float maxDist = bvh.MaxDistanceMeters;
            float farProxyDist = Math.Max(0f, bvh.FarProxyDistanceMeters);

            foreach (TrackedInstance tracked in _trackedInstances.Values)
            {
                InstanceEntry entry = _scene._instances.GetLive(tracked.Slot);
                World3DInstanceDesc desc = entry.Description;
                World3DAlphaMode alphaMode = entry.Material.Route.AlphaMode;

                bool eligible = alphaMode != World3DAlphaMode.Blend && desc.Fade > 0.001f
                    && (desc.CastsShadow || desc.AffectsGlobalIllumination);
                if (!eligible)
                {
                    if (tracked.WasInTlas)
                    {
                        _topologyDirty = true;
                        tracked.ResetBinding();
                    }
                    continue;
                }

                World3DInstanceSpatialGpu spatial = entry.Spatial;
                double cx = (double)spatial.Cell.X * World3DSceneCoordinates.CellSize + spatial.ObjectToCell.M41 + spatial.BoundsCenterRadius.X;
                double cy = (double)spatial.Cell.Y * World3DSceneCoordinates.CellSize + spatial.ObjectToCell.M42 + spatial.BoundsCenterRadius.Y;
                double cz = (double)spatial.Cell.Z * World3DSceneCoordinates.CellSize + spatial.ObjectToCell.M43 + spatial.BoundsCenterRadius.Z;
                double dx = cx - camera.Eye.X;
                double dy = cy - camera.Eye.Y;
                double dz = cz - camera.Eye.Z;
                double distToCenter = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                float radius = spatial.BoundsCenterRadius.W;

                if (maxDist > 0f && distToCenter - radius > maxDist)
                {
                    if (tracked.WasInTlas)
                    {
                        _topologyDirty = true;
                        tracked.ResetBinding();
                    }
                    continue;
                }

                float effectiveDist = Math.Max(0f, (float)distToCenter - radius * 0.5f) * lodScale + lodBias;
                int desiredLod = SelectLod(entry.Geometry, effectiveDist, tracked.LastSelectedLod, hyst, out ResidentLod desiredResident);
                if (desiredLod < 0)
                {
                    if (tracked.WasInTlas)
                    {
                        _topologyDirty = true;
                        tracked.ResetBinding();
                    }
                    continue;
                }

                bool opaque = alphaMode == World3DAlphaMode.Opaque;
                byte mask = ComputeInstanceMask(desc, opaque, distToCenter >= farProxyDist);
                GeometryBlasBucket bucket = GetOrCreateBucket(entry.Geometry);
                BlasSlot slot = bucket.GetOrCreateSlot(desiredLod, opaque);

                bool needsBuild = slot.State == BlasState.Empty
                    || (slot.State != BlasState.Building && !slot.SourceLod.Equals(desiredResident.Gpu));
                if (needsBuild && slot.QueuedPlanId != _planCounter)
                {
                    slot.QueuedPlanId = _planCounter;
                    _buildQueue.Add(new BuildRequest(slot, desiredLod, opaque, desiredResident));
                }

                tracked.LastSelectedLod = desiredLod;
                tracked.DesiredOpaque = opaque;
                tracked.DesiredMask = mask;
                tracked.DesiredSlot = slot;
                tracked.DesiredBucket = bucket;
                tracked.DesiredSpatial = spatial;
                tracked.PendingInclude = true;
            }

            ProcessBuildQueue(bvh);
            ProcessCompactionQueue(bvh);

            foreach (TrackedInstance tracked in _trackedInstances.Values)
            {
                if (!tracked.PendingInclude)
                    continue;
                tracked.PendingInclude = false;

                InstanceEntry entry = _scene._instances.GetLive(tracked.Slot);
                Blas? chosenBlas = null;
                int chosenLod = tracked.LastSelectedLod;

                BlasSlot desired = tracked.DesiredSlot!;
                if (desired.PendingBlas != null || (desired.Blas != null && desired.SourceLod.Equals(
                        TryGetAvailableLod(entry.Geometry, chosenLod, out ResidentLod resLod) ? resLod.Gpu : default)))
                {
                    TryResolveFrameBlas(desired, out chosenBlas);
                }
                else
                {
                    BlasSlot? fallback = FindClosestReadyFallback(entry.Geometry, tracked.DesiredBucket!, tracked.LastSelectedLod,
                        tracked.DesiredOpaque, out int fallbackLod, out Blas? fallbackBlas);
                    if (fallback != null && fallbackBlas != null)
                    {
                        chosenBlas = fallbackBlas;
                        chosenLod = fallbackLod;
                    }
                }

                if (chosenBlas == null)
                {
                    if (tracked.WasInTlas)
                    {
                        _topologyDirty = true;
                        tracked.ResetBinding();
                    }
                    continue;
                }

                uint instanceId = PackInstanceId(tracked.Slot, chosenLod);
                if (!tracked.WasInTlas
                    || !ReferenceEquals(tracked.BoundBlas, chosenBlas)
                    || tracked.BoundInstanceId != instanceId
                    || tracked.BoundMask != tracked.DesiredMask)
                {
                    _topologyDirty = true;
                }
                else if (tracked.BoundSpatial.Cell != tracked.DesiredSpatial.Cell
                    || tracked.BoundSpatial.ObjectToCell != tracked.DesiredSpatial.ObjectToCell)
                {
                    _transformsDirty = true;
                }

                tracked.WasInTlas = true;
                tracked.BoundBlas = chosenBlas;
                tracked.BoundInstanceId = instanceId;
                tracked.BoundMask = tracked.DesiredMask;
                tracked.BoundSpatial = tracked.DesiredSpatial;

                Matrix4x4 transform = tracked.DesiredSpatial.ObjectToCell;
                transform.M41 += (tracked.DesiredSpatial.Cell.X - anchor.X) * (float)World3DSceneCoordinates.CellSize;
                transform.M42 += (tracked.DesiredSpatial.Cell.Y - anchor.Y) * (float)World3DSceneCoordinates.CellSize;
                transform.M43 += (tracked.DesiredSpatial.Cell.Z - anchor.Z) * (float)World3DSceneCoordinates.CellSize;

                _frameTlasInstances.Add(new TlasInstanceDesc
                {
                    Blas = chosenBlas,
                    Transform = transform,
                    InstanceId = instanceId,
                    Mask = tracked.DesiredMask,
                });

                switch (chosenLod)
                {
                    case 0: ++_frameLod0Count; break;
                    case 1: ++_frameLod1Count; break;
                    case 2: ++_frameLod2Count; break;
                    default: ++_frameLod3Count; break;
                }
            }

            PlanTlasOperation(bvh);
        }

        public void DeclareBvhPasses(RenderGraphBuilder builder, IRenderGraphNode owner,
            out RGAccelerationStructure tlasHandle, out RGBuffer compactQueryHandle, out RGBuffer compactReadbackHandle)
        {
            tlasHandle = default;
            compactQueryHandle = default;
            compactReadbackHandle = default;

            if (!_scene._recordedWorld)
                return;

            if (_frameBuilds.Count > 0)
            {
                RenderGraphPassBuilder blasPass = builder.AddPass("World3D.Tracer.BlasBuild", owner, 0);
                _frameReadPayloadBuffers.Clear();
                bool hasCompactQueries = false;
                for (int i = 0; i < _frameBuilds.Count; ++i)
                {
                    BlasBuildJob job = _frameBuilds[i];
                    if (_frameReadPayloadBuffers.Add(job.PayloadBuffer))
                        blasPass.Read(builder.ImportBuffer(job.PayloadBuffer, "World3D.GeometryPayload"), RGUsage.AccelerationStructureRead);
                    RGAccelerationStructure rgBlas = builder.ImportAccelerationStructure(job.Blas, "World3D.Tracer.Blas");
                    job.RgHandle = rgBlas;
                    _frameBuilds[i] = job;
                    blasPass.Write(rgBlas, RGUsage.AccelerationStructureWrite);
                    if (job.ReadbackSlot >= 0)
                        hasCompactQueries = true;
                }
                blasPass.ProducesOutput();
                _frameReadPayloadBuffers.Clear();

                if (hasCompactQueries)
                {
                    RenderGraphPassBuilder queryPass = builder.AddPass("World3D.Tracer.BlasCompactQuery", owner, 2);
                    RenderGraphPassBuilder readbackPass = builder.AddPass("World3D.Tracer.BlasCompactReadback", owner, 3);
                    for (int i = 0; i < _frameBuilds.Count; ++i)
                    {
                        BlasBuildJob job = _frameBuilds[i];
                        if (job.ReadbackSlot < 0)
                            continue;
                        CompactionChunk chunk = _compactionChunks[job.ReadbackSlot / CompactionChunkCapacity];
                        queryPass.Read(job.RgHandle, RGUsage.AccelerationStructureRead);
                        if (!chunk.ImportedThisFrame)
                        {
                            chunk.ImportedGpu = builder.ImportBuffer(chunk.GpuBuffer, "World3D.Tracer.CompactSizeGpu");
                            chunk.ImportedReadback = builder.ImportBuffer(chunk.ReadbackBuffer, "World3D.Tracer.CompactSizeReadback", RGUsage.HostRead);
                            chunk.ImportedThisFrame = true;
                            queryPass.Write(chunk.ImportedGpu, RGUsage.AccelerationStructureWrite | RGUsage.TransferWrite);
                            readbackPass.Read(chunk.ImportedGpu, RGUsage.TransferRead);
                            readbackPass.Write(chunk.ImportedReadback, RGUsage.TransferWrite);
                        }
                    }
                    queryPass.ProducesOutput();
                    readbackPass.ProducesOutput();
                    for (int c = 0; c < _compactionChunks.Count; ++c)
                        _compactionChunks[c].ImportedThisFrame = false;
                }
            }

            if (_frameCompactions.Count > 0)
            {
                RenderGraphPassBuilder compactPass = builder.AddPass("World3D.Tracer.BlasCompact", owner, 1);
                for (int i = 0; i < _frameCompactions.Count; ++i)
                {
                    BlasCompactJob job = _frameCompactions[i];
                    RGAccelerationStructure rgSrc = FindOrImportBlas(builder, job.SourceBlas, "World3D.Tracer.BlasSrc");
                    RGAccelerationStructure rgDst = builder.ImportAccelerationStructure(job.DestinationBlas, "World3D.Tracer.BlasCompact");
                    job.RgDestination = rgDst;
                    _frameCompactions[i] = job;
                    compactPass.Read(rgSrc, RGUsage.AccelerationStructureRead);
                    compactPass.Write(rgDst, RGUsage.AccelerationStructureWrite);
                }
                compactPass.ProducesOutput();
            }

            if (_frameHasTlas && _frameTargetTlas != null)
            {
                tlasHandle = builder.ImportAccelerationStructure(_frameTargetTlas, "World3D.Tracer.TLAS");
                if (_frameTlasAction != TlasAction.None)
                {
                    RenderGraphPassBuilder tlasPass = builder.AddPass(
                        _frameTlasAction == TlasAction.Refit ? "World3D.Tracer.TlasRefit" : "World3D.Tracer.TlasBuild",
                        owner, 4);
                    for (int i = 0; i < _frameBuilds.Count; ++i)
                        tlasPass.Read(_frameBuilds[i].RgHandle, RGUsage.AccelerationStructureRead);
                    for (int i = 0; i < _frameCompactions.Count; ++i)
                        tlasPass.Read(_frameCompactions[i].RgDestination, RGUsage.AccelerationStructureRead);

                    if (_frameTlasAction == TlasAction.Refit && _frameSourceTlas != null && !ReferenceEquals(_frameSourceTlas, _frameTargetTlas))
                    {
                        RGAccelerationStructure srcTlas = builder.ImportAccelerationStructure(_frameSourceTlas, "World3D.Tracer.TlasSrc");
                        tlasPass.Read(srcTlas, RGUsage.AccelerationStructureRead);
                        tlasPass.Write(tlasHandle, RGUsage.AccelerationStructureWrite);
                    }
                    else if (_frameTlasAction == TlasAction.Refit)
                    {
                        tlasPass.ReadWrite(tlasHandle, RGUsage.AccelerationStructureReadWrite);
                    }
                    else
                    {
                        tlasPass.Write(tlasHandle, RGUsage.AccelerationStructureWrite);
                    }
                    tlasPass.ProducesOutput();
                }
            }
        }

        public void ExecuteBvhPass(RenderContext commands, int passId)
        {
            switch (passId)
            {
                case 0:
                    for (int i = 0; i < _frameBuilds.Count; ++i)
                    {
                        BlasBuildJob job = _frameBuilds[i];
                        commands.BuildBlas(job.Blas, [job.Geometry]);
                    }
                    break;
                case 1:
                    for (int i = 0; i < _frameCompactions.Count; ++i)
                    {
                        BlasCompactJob job = _frameCompactions[i];
                        commands.CopyCompactedAccelerationStructure(job.SourceBlas, job.DestinationBlas);
                    }
                    break;
                case 2:
                    for (int i = 0; i < _frameBuilds.Count; ++i)
                    {
                        BlasBuildJob job = _frameBuilds[i];
                        if (job.ReadbackSlot < 0)
                            continue;
                        BufferSlice slice = GetCompactionGpuSlice(job.ReadbackSlot);
                        commands.WriteAccelerationStructureCompactedSize(job.Blas, slice);
                    }
                    break;
                case 3:
                    for (int i = 0; i < _frameBuilds.Count; ++i)
                    {
                        BlasBuildJob job = _frameBuilds[i];
                        if (job.ReadbackSlot < 0)
                            continue;
                        commands.CopyBuffer(GetCompactionGpuSlice(job.ReadbackSlot), GetCompactionReadbackSlice(job.ReadbackSlot));
                    }
                    break;
                case 4:
                    if (_frameTlasAction == TlasAction.Build && _frameTargetTlas != null)
                        commands.BuildTlas(_frameTargetTlas, CollectionsMarshal.AsSpan(_frameTlasInstances));
                    else if (_frameTlasAction == TlasAction.Refit && _frameTargetTlas != null)
                        commands.UpdateTlas(_frameTargetTlas, CollectionsMarshal.AsSpan(_frameTlasInstances), _frameSourceTlas);
                    break;
            }
        }

        public void ReconcileFrame(bool submitted)
        {
            if (submitted)
            {
                for (int i = 0; i < _frameBuilds.Count; ++i)
                {
                    BlasBuildJob job = _frameBuilds[i];
                    BlasSlot slot = job.Slot;
                    slot.Blas?.Dispose();
                    slot.Blas = job.Blas;
                    slot.PendingBlas = null;
                    slot.SourceLod = job.SourceLod;
                    slot.Opaque = job.Opaque;
                    slot.IsCompacted = false;
                    slot.OriginalSizeBytes = job.Blas.SizeBytes;
                    slot.CompactedBytes = 0;
                    slot.TriangleCount = job.Geometry.TriangleCount;

                    if (job.ReadbackSlot >= 0)
                    {
                        slot.State = BlasState.PendingSize;
                        slot.ReadbackSlot = job.ReadbackSlot;
                        slot.QueryFrameId = _scene._recordedFrame;
                        _pendingSizeSlots.Add(slot);
                    }
                    else
                    {
                        slot.State = BlasState.Ready;
                        slot.ReadbackSlot = -1;
                        slot.QueryFrameId = 0;
                    }
                }

                for (int i = 0; i < _frameCompactions.Count; ++i)
                {
                    BlasCompactJob job = _frameCompactions[i];
                    BlasSlot slot = job.Slot;
                    ulong saved = slot.OriginalSizeBytes > job.DestinationBlas.SizeBytes
                        ? slot.OriginalSizeBytes - job.DestinationBlas.SizeBytes
                        : 0ul;
                    _totalSavedBytes += saved;
                    job.SourceBlas.Dispose();
                    slot.Blas = job.DestinationBlas;
                    slot.PendingBlas = null;
                    slot.IsCompacted = true;
                    slot.State = BlasState.Ready;
                }

                if (_scene._recordedWorld && _frameClearTlas)
                {
                    for (int i = 0; i < _tlasRing.Length; ++i)
                    {
                        _tlasRing[i]?.Dispose();
                        _tlasRing[i] = null;
                    }
                    _activeTlas = null;
                    _activeTlasSlot = -1;
                    _hasBuiltTlasOnce = false;
                    _consecutiveRefits = 0;
                }
                else if (_scene._recordedWorld && _frameHasTlas && _frameTargetTlas != null)
                {
                    if (_frameTlasAction != TlasAction.None && _frameTargetTlasSlot >= 0)
                    {
                        Tlas? oldRing = _tlasRing[_frameTargetTlasSlot];
                        if (oldRing != null && !ReferenceEquals(oldRing, _frameTargetTlas))
                            oldRing.Dispose();
                        _tlasRing[_frameTargetTlasSlot] = _frameTargetTlas;
                        _activeTlasSlot = _frameTargetTlasSlot;
                        _activeTlas = _frameTargetTlas;
                    }
                    _tlasOriginAnchorCell = _frameAnchorCell;
                    _hasBuiltTlasOnce = true;
                    if (_frameTlasAction == TlasAction.Build)
                        _consecutiveRefits = 0;
                    else if (_frameTlasAction == TlasAction.Refit)
                        ++_consecutiveRefits;
                    _topologyDirty = false;
                    _transformsDirty = false;
                }
            }
            else
            {
                for (int i = 0; i < _frameBuilds.Count; ++i)
                {
                    BlasBuildJob job = _frameBuilds[i];
                    job.Blas.Dispose();
                    job.Slot.PendingBlas = null;
                    job.Slot.State = job.Slot.Blas != null ? BlasState.Ready : BlasState.Empty;
                    if (job.ReadbackSlot >= 0)
                        _freeCompactionSlots.Push(job.ReadbackSlot);
                }

                for (int i = 0; i < _frameCompactions.Count; ++i)
                {
                    BlasCompactJob job = _frameCompactions[i];
                    job.DestinationBlas.Dispose();
                    job.Slot.PendingBlas = null;
                    job.Slot.State = BlasState.ReadyToCompact;
                    _compactionQueue.Enqueue(job.Slot);
                }

                _frameAllocatedTlas?.Dispose();
                if (_frameBuilds.Count > 0 || _frameCompactions.Count > 0 || _frameTlasAction != TlasAction.None)
                    _topologyDirty = true;
                foreach (TrackedInstance tracked in _trackedInstances.Values)
                    tracked.ResetBinding();
            }

            _frameBuilds.Clear();
            _frameCompactions.Clear();
            _frameAllocatedTlas = null;
        }

        public void CollectStats(out int residentBlasCount, out int compactedBlasCount,
            out int pendingBuildCount, out int pendingCompactCount, out ulong totalBlasBytes, out ulong totalSavedBytes)
        {
            residentBlasCount = 0;
            compactedBlasCount = 0;
            pendingBuildCount = Math.Max(0, _buildQueue.Count - _frameBuilds.Count);
            pendingCompactCount = _pendingSizeSlots.Count + _compactionQueue.Count;
            totalBlasBytes = 0;
            totalSavedBytes = _totalSavedBytes;

            foreach (GeometryBlasBucket bucket in _geometryBuckets.Values)
            {
                foreach (BlasSlot? slot in bucket.Slots)
                {
                    Blas? effectiveBlas = slot?.PendingBlas ?? slot?.Blas;
                    if (effectiveBlas == null)
                        continue;
                    ++residentBlasCount;
                    totalBlasBytes += effectiveBlas.SizeBytes;
                    if (slot!.IsCompacted || slot.State == BlasState.Compacting)
                    {
                        ++compactedBlasCount;
                        if (slot.State == BlasState.Compacting && slot.OriginalSizeBytes > effectiveBlas.SizeBytes)
                            totalSavedBytes += slot.OriginalSizeBytes - effectiveBlas.SizeBytes;
                    }
                }
            }
        }

        public void Dispose()
        {
            foreach (GeometryBlasBucket bucket in _geometryBuckets.Values)
            {
                foreach (BlasSlot? slot in bucket.Slots)
                {
                    if (slot == null)
                        continue;
                    slot.PendingBlas?.Dispose();
                    slot.Blas?.Dispose();
                }
            }
            _geometryBuckets.Clear();
            _trackedInstances.Clear();
            _buildQueue.Clear();
            _compactionQueue.Clear();
            _pendingSizeSlots.Clear();
            _frameBuilds.Clear();
            _frameCompactions.Clear();
            _frameTlasInstances.Clear();

            for (int i = 0; i < _tlasRing.Length; ++i)
            {
                _tlasRing[i]?.Dispose();
                _tlasRing[i] = null;
            }
            _activeTlas = null;

            for (int i = 0; i < _compactionChunks.Count; ++i)
            {
                _compactionChunks[i].GpuBuffer.Dispose();
                _compactionChunks[i].ReadbackBuffer.Dispose();
            }
            _compactionChunks.Clear();
            _freeCompactionSlots.Clear();
        }

        private void PollCompletedCompactionQueries(RenderContext context)
        {
            for (int i = _pendingSizeSlots.Count - 1; i >= 0; --i)
            {
                BlasSlot slot = _pendingSizeSlots[i];
                if (!context.IsFrameCompleted(slot.QueryFrameId))
                    continue;

                ulong compactedBytes = 0;
                if (slot.ReadbackSlot >= 0)
                {
                    BufferSlice slice = GetCompactionReadbackSlice(slot.ReadbackSlot);
                    slice.Buffer!.GetData(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref compactedBytes, 1)), slice.ByteOffset);
                    _freeCompactionSlots.Push(slot.ReadbackSlot);
                    slot.ReadbackSlot = -1;
                }
                _pendingSizeSlots.RemoveAt(i);

                if (slot.Blas != null && compactedBytes > 0 && compactedBytes < slot.Blas.SizeBytes)
                {
                    slot.CompactedBytes = compactedBytes;
                    slot.State = BlasState.ReadyToCompact;
                    _compactionQueue.Enqueue(slot);
                }
                else if (slot.Blas != null)
                {
                    slot.State = BlasState.Ready;
                }
                else
                {
                    slot.State = BlasState.Empty;
                }
            }
        }

        private void ProcessBuildQueue(World3DTracerBvhSettings bvh)
        {
            if (_buildQueue.Count == 0)
                return;

            ulong budget = bvh.BuildBudgetBytesPerFrame;
            ulong spentBytes = 0;
            bool allowCompactionCap = bvh.EnableCompaction && _scene._system.Caps.AccelerationStructureCompaction;

            for (int i = 0; i < _buildQueue.Count; ++i)
            {
                BuildRequest req = _buildQueue[i];
                GeometryLodGpu lodGpu = req.Resident.Gpu;
                ulong pageOffset = lodGpu.VertexByteOffset;
                GpuBuffer payloadBuf = req.Resident.Allocation.Buffer;
                uint triCount = lodGpu.IndexCount / 3u;

                BlasGeometry blasGeom = new()
                {
                    Positions = payloadBuf.Slice(pageOffset, (ulong)lodGpu.VertexCount * (uint)VertexPBR.SizeInBytes),
                    PositionStride = (uint)VertexPBR.SizeInBytes,
                    VertexCount = lodGpu.VertexCount,
                    Indices = payloadBuf.Slice(lodGpu.IndexByteOffset, (ulong)lodGpu.IndexCount * sizeof(uint)),
                    IndexType = IndexType.UInt32,
                    TriangleCount = triCount,
                    Opaque = req.Opaque,
                };

                AccelerationStructureBuildFlags flags = (allowCompactionCap && triCount >= bvh.CompactionMinTriangles)
                    ? AccelerationStructureBuildFlags.AllowCompaction
                    : AccelerationStructureBuildFlags.None;

                AccelerationStructureBuildSizes sizes = _scene._system.GetBlasBuildSizes([blasGeom], flags);
                if (_frameBuilds.Count > 0 && spentBytes + sizes.Size > budget)
                    break;

                Blas blas = _scene._system.CreateBlas(sizes.Size, flags);
                int readbackSlot = (flags & AccelerationStructureBuildFlags.AllowCompaction) != 0
                    ? AllocateCompactionSlot()
                    : -1;

                if (req.Slot.ReadbackSlot >= 0)
                {
                    _freeCompactionSlots.Push(req.Slot.ReadbackSlot);
                    req.Slot.ReadbackSlot = -1;
                    _pendingSizeSlots.Remove(req.Slot);
                }

                req.Slot.PendingBlas = blas;
                req.Slot.State = BlasState.Building;
                _frameBuilds.Add(new BlasBuildJob(req.Slot, blas, blasGeom, lodGpu, req.Opaque, payloadBuf, readbackSlot));
                spentBytes += sizes.Size;
                _topologyDirty = true;
            }
        }

        private void ProcessCompactionQueue(World3DTracerBvhSettings bvh)
        {
            if (_compactionQueue.Count == 0)
                return;

            ulong budget = bvh.CompactionBudgetBytesPerFrame;
            ulong spentBytes = 0;
            while (_compactionQueue.TryPeek(out BlasSlot? slot))
            {
                if (slot.State != BlasState.ReadyToCompact || slot.Blas == null)
                {
                    _compactionQueue.Dequeue();
                    continue;
                }
                if (_frameCompactions.Count > 0 && spentBytes + slot.CompactedBytes > budget)
                    break;

                _compactionQueue.Dequeue();
                Blas compacted = _scene._system.CreateBlas(slot.CompactedBytes, AccelerationStructureBuildFlags.None);
                slot.PendingBlas = compacted;
                slot.State = BlasState.Compacting;
                _frameCompactions.Add(new BlasCompactJob(slot, slot.Blas, compacted));
                spentBytes += slot.CompactedBytes;
                _topologyDirty = true;
            }
        }

        private void PlanTlasOperation(World3DTracerBvhSettings bvh)
        {
            if (_frameTlasInstances.Count == 0)
            {
                _frameHasTlas = false;
                _frameTlasAction = TlasAction.None;
                _frameClearTlas = _activeTlas != null;
                return;
            }

            _frameHasTlas = true;
            bool supportsRefit = bvh.EnableTlasRefit && _scene._system.Caps.AccelerationStructureUpdate;
            AccelerationStructureBuildFlags tlasFlags = supportsRefit
                ? AccelerationStructureBuildFlags.AllowUpdate
                : AccelerationStructureBuildFlags.None;

            if (!_topologyDirty && !_transformsDirty && _activeTlas != null && _frameBuilds.Count == 0 && _frameCompactions.Count == 0)
            {
                _frameTlasAction = TlasAction.None;
                _frameTargetTlas = _activeTlas;
                return;
            }

            ReadOnlySpan<TlasInstanceDesc> span = CollectionsMarshal.AsSpan(_frameTlasInstances);
            AccelerationStructureBuildSizes sizes = _scene._system.GetTlasBuildSizes(span, tlasFlags);

            bool canRefit = !_topologyDirty && _transformsDirty && supportsRefit && _activeTlas != null
                && (_activeTlas.BuildFlags & AccelerationStructureBuildFlags.AllowUpdate) != 0
                && _consecutiveRefits < Math.Max(0, bvh.MaxConsecutiveTlasRefits);

            int targetSlot = _activeTlasSlot < 0 ? 0 : 1 - _activeTlasSlot;
            Tlas? ringCandidate = _tlasRing[targetSlot];
            if (ringCandidate != null && ringCandidate.SizeBytes >= sizes.Size && ringCandidate.BuildFlags == tlasFlags)
            {
                _frameTargetTlas = ringCandidate;
            }
            else
            {
                ulong capacity = Math.Max(sizes.Size, sizes.Size + (sizes.Size >> 2));
                _frameAllocatedTlas = _scene._system.CreateTlas(capacity, tlasFlags);
                _frameTargetTlas = _frameAllocatedTlas;
            }

            _frameTargetTlasSlot = targetSlot;
            _frameSourceTlas = canRefit ? _activeTlas : null;
            _frameTlasAction = canRefit ? TlasAction.Refit : TlasAction.Build;
        }

        private static bool TryResolveFrameBlas(BlasSlot slot, out Blas? blas)
        {
            if (slot.PendingBlas != null)
            {
                blas = slot.PendingBlas;
                return true;
            }
            if (slot.Blas != null && slot.State is BlasState.Ready or BlasState.PendingSize or BlasState.ReadyToCompact)
            {
                blas = slot.Blas;
                return true;
            }
            blas = null;
            return false;
        }

        private BlasSlot? FindClosestReadyFallback(GeometryEntry geometry, GeometryBlasBucket bucket, int desiredLod, bool opaque,
            out int fallbackLod, out Blas? fallbackBlas)
        {
            BlasSlot? best = null;
            int bestDist = int.MaxValue;
            fallbackLod = -1;
            fallbackBlas = null;

            for (int lod = 0; lod < MaxGeometryLods; ++lod)
            {
                if (lod == desiredLod)
                    continue;
                BlasSlot? candidate = bucket.GetSlot(lod, opaque);
                if (candidate == null || !TryGetAvailableLod(geometry, lod, out ResidentLod res))
                    continue;
                if (candidate.PendingBlas == null && !candidate.SourceLod.Equals(res.Gpu))
                    continue;
                if (!TryResolveFrameBlas(candidate, out Blas? candBlas))
                    continue;
                int d = Math.Abs(lod - desiredLod);
                if (d < bestDist || (d == bestDist && lod < fallbackLod))
                {
                    best = candidate;
                    bestDist = d;
                    fallbackLod = lod;
                    fallbackBlas = candBlas;
                }
            }
            return best;
        }

        private int SelectLod(GeometryEntry geometry, float effectiveDist, int previousLod, float hyst, out ResidentLod selectedResident)
        {
            int nearest = -1;
            int selected = -1;
            float nearestThreshold = 0f;
            float selectedThreshold = 0f;
            ResidentLod nearestResident = default;
            selectedResident = default;

            for (int lod = 0; lod < MaxGeometryLods; ++lod)
            {
                if (!TryGetAvailableLod(geometry, lod, out ResidentLod res))
                    continue;
                float threshold = res.Gpu.MinimumDistance;
                if (nearest < 0 || threshold < nearestThreshold)
                {
                    nearest = lod;
                    nearestThreshold = threshold;
                    nearestResident = res;
                }
                if (threshold <= effectiveDist && (selected < 0 || threshold > selectedThreshold))
                {
                    selected = lod;
                    selectedThreshold = threshold;
                    selectedResident = res;
                }
            }

            if (selected < 0)
            {
                selected = nearest;
                selectedResident = nearestResident;
            }
            if (selected < 0)
                return -1;

            if (previousLod >= 0 && previousLod != selected && TryGetAvailableLod(geometry, previousLod, out ResidentLod prevRes))
            {
                float prevThresh = prevRes.Gpu.MinimumDistance;
                float candThresh = selectedResident.Gpu.MinimumDistance;
                bool keepPrevious = candThresh > prevThresh
                    ? effectiveDist < candThresh * (1f + hyst)
                    : effectiveDist > prevThresh * (1f - hyst);
                if (keepPrevious)
                {
                    selected = previousLod;
                    selectedResident = prevRes;
                }
            }
            return selected;
        }

        private bool TryGetAvailableLod(GeometryEntry geometry, int lod, out ResidentLod resident)
        {
            int staged = _scene._stagedDrawLods.GetValueOrDefault(geometry);
            ResidentLod? entry = (staged & (1 << lod)) != 0
                ? geometry.Pending[lod]!.Value.Replacement
                : geometry.Resident[lod];
            if (entry is ResidentLod res)
            {
                resident = res;
                return true;
            }
            resident = default;
            return false;
        }

        private GeometryBlasBucket GetOrCreateBucket(GeometryEntry geometry)
        {
            if (!_geometryBuckets.TryGetValue(geometry, out GeometryBlasBucket? bucket))
            {
                bucket = new GeometryBlasBucket();
                _geometryBuckets.Add(geometry, bucket);
            }
            return bucket;
        }

        private int AllocateCompactionSlot()
        {
            if (_freeCompactionSlots.TryPop(out int slot))
                return slot;

            int baseSlot = _compactionChunks.Count * CompactionChunkCapacity;
            ulong byteCount = CompactionChunkCapacity * sizeof(ulong);
            GpuBuffer gpuBuf = _scene._system.CreateBuffer(byteCount, MemoryType.GpuOnly);
            GpuBuffer readbackBuf = _scene._system.CreateBuffer(byteCount, MemoryType.Readback);
            _compactionChunks.Add(new CompactionChunk(gpuBuf, readbackBuf));
            for (int i = CompactionChunkCapacity - 1; i >= 1; --i)
                _freeCompactionSlots.Push(baseSlot + i);
            return baseSlot;
        }

        private BufferSlice GetCompactionGpuSlice(int slot)
        {
            CompactionChunk chunk = _compactionChunks[slot / CompactionChunkCapacity];
            ulong offset = (ulong)(slot % CompactionChunkCapacity) * sizeof(ulong);
            return chunk.GpuBuffer.Slice(offset, sizeof(ulong));
        }

        private BufferSlice GetCompactionReadbackSlice(int slot)
        {
            CompactionChunk chunk = _compactionChunks[slot / CompactionChunkCapacity];
            ulong offset = (ulong)(slot % CompactionChunkCapacity) * sizeof(ulong);
            return chunk.ReadbackBuffer.Slice(offset, sizeof(ulong));
        }

        private RGAccelerationStructure FindOrImportBlas(RenderGraphBuilder builder, Blas blas, string name)
        {
            for (int i = 0; i < _frameBuilds.Count; ++i)
            {
                if (ReferenceEquals(_frameBuilds[i].Blas, blas))
                    return _frameBuilds[i].RgHandle;
            }
            return builder.ImportAccelerationStructure(blas, name);
        }

        private static byte ComputeInstanceMask(in World3DInstanceDesc desc, bool opaque, bool farProxy)
        {
            byte mask = 0;
            if (desc.CastsShadow)
            {
                if (!opaque)
                    mask |= MaskAlphaMask;
                else if (desc.Dynamic)
                    mask |= MaskDynamic;
                else
                    mask |= farProxy ? MaskFarProxy : MaskOpaqueStatic;
            }
            if (desc.AffectsGlobalIllumination)
            {
                mask |= MaskGi;
                if (opaque)
                    mask |= MaskGiOpaque;
            }
            return mask;
        }

        private static uint PackInstanceId(int instanceSlot, int blasLod)
        {
            Debug.Assert((uint)instanceSlot <= 0x3FFFFu && (uint)blasLod < MaxGeometryLods);
            return (((uint)blasLod & 3u) << 18) | ((uint)instanceSlot & 0x3FFFFu);
        }

        private sealed class GeometryBlasBucket
        {
            public readonly BlasSlot?[] Slots = new BlasSlot?[MaxGeometryLods * 2];

            public BlasSlot? GetSlot(int lod, bool opaque) => Slots[lod * 2 + (opaque ? 0 : 1)];

            public BlasSlot GetOrCreateSlot(int lod, bool opaque)
            {
                int index = lod * 2 + (opaque ? 0 : 1);
                return Slots[index] ??= new BlasSlot();
            }
        }

        private sealed class BlasSlot
        {
            public BlasState State;
            public Blas? Blas;
            public Blas? PendingBlas;
            public GeometryLodGpu SourceLod;
            public bool Opaque;
            public bool IsCompacted;
            public ulong OriginalSizeBytes;
            public ulong CompactedBytes;
            public uint TriangleCount;
            public int ReadbackSlot = -1;
            public ulong QueryFrameId;
            public uint QueuedPlanId;
        }

        private sealed class TrackedInstance(int slot)
        {
            public readonly int Slot = slot;
            public int LastSelectedLod = -1;
            public bool WasInTlas;
            public Blas? BoundBlas;
            public uint BoundInstanceId;
            public byte BoundMask;
            public World3DInstanceSpatialGpu BoundSpatial;

            public bool PendingInclude;
            public bool DesiredOpaque;
            public byte DesiredMask;
            public BlasSlot? DesiredSlot;
            public GeometryBlasBucket? DesiredBucket;
            public World3DInstanceSpatialGpu DesiredSpatial;

            public void ResetBinding()
            {
                WasInTlas = false;
                BoundBlas = null;
                BoundInstanceId = 0;
                BoundMask = 0;
                BoundSpatial = default;
            }
        }

        private sealed class CompactionChunk(GpuBuffer gpuBuffer, GpuBuffer readbackBuffer)
        {
            public readonly GpuBuffer GpuBuffer = gpuBuffer;
            public readonly GpuBuffer ReadbackBuffer = readbackBuffer;
            public RGBuffer ImportedGpu;
            public RGBuffer ImportedReadback;
            public bool ImportedThisFrame;
        }

        private readonly record struct BuildRequest(BlasSlot Slot, int Lod, bool Opaque, ResidentLod Resident);

        private struct BlasBuildJob(BlasSlot slot, Blas blas, in BlasGeometry geometry, in GeometryLodGpu sourceLod,
            bool opaque, GpuBuffer payloadBuffer, int readbackSlot)
        {
            public readonly BlasSlot Slot = slot;
            public readonly Blas Blas = blas;
            public readonly BlasGeometry Geometry = geometry;
            public readonly GeometryLodGpu SourceLod = sourceLod;
            public readonly bool Opaque = opaque;
            public readonly GpuBuffer PayloadBuffer = payloadBuffer;
            public readonly int ReadbackSlot = readbackSlot;
            public RGAccelerationStructure RgHandle;
        }

        private struct BlasCompactJob(BlasSlot slot, Blas sourceBlas, Blas destinationBlas)
        {
            public readonly BlasSlot Slot = slot;
            public readonly Blas SourceBlas = sourceBlas;
            public readonly Blas DestinationBlas = destinationBlas;
            public RGAccelerationStructure RgDestination;
        }
    }
}
