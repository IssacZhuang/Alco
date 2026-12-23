using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Alco
{
    /// <summary>
    /// Top-level acceleration strategy used by <see cref="ChunkedBvhAabb2D"/> to index active chunks.
    /// </summary>
    public enum ChunkedTlasMode2D
    {
        /// <summary>
        /// Uses an incremental <see cref="DynamicBvhAabb2D"/> TLAS updated immediately on chunk changes,
        /// avoiding full-TLAS rebuild stalls on streaming chunk loads and unloads.
        /// </summary>
        Dynamic = 0,

        /// <summary>
        /// Builds a compiled 4-wide SIMD 30-bit <see cref="BvhAabb2D"/> TLAS on <see cref="ChunkedBvhAabb2D.CommitDirty"/>
        /// for maximum steady-state query throughput while falling back to the incremental TLAS before commit.
        /// </summary>
        MortonSimd = 1,
    }

    /// <summary>
    /// Generational handle identifying a registered AABB entry inside <see cref="ChunkedBvhAabb2D"/>.
    /// </summary>
    public readonly struct ChunkedEntryHandle2D : IEquatable<ChunkedEntryHandle2D>
    {
        /// <summary>Internal slot index of the entry.</summary>
        public int Index { get; }

        /// <summary>Slot generation used to detect stale handles after removal or chunk unload.</summary>
        public int Generation { get; }

        /// <summary>Returns true if this handle carries a non-zero generation.</summary>
        public bool IsValid => Generation > 0;

        /// <summary>Canonical invalid handle.</summary>
        public static ChunkedEntryHandle2D Invalid => default;

        /// <summary>Initializes an entry handle.</summary>
        public ChunkedEntryHandle2D(int index, int generation)
        {
            Index = index;
            Generation = generation;
        }

        /// <inheritdoc/>
        public bool Equals(ChunkedEntryHandle2D other) => Index == other.Index && Generation == other.Generation;

        /// <inheritdoc/>
        public override bool Equals(object? obj) => obj is ChunkedEntryHandle2D other && Equals(other);

        /// <inheritdoc/>
        public override int GetHashCode() => HashCode.Combine(Index, Generation);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(ChunkedEntryHandle2D left, ChunkedEntryHandle2D right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(ChunkedEntryHandle2D left, ChunkedEntryHandle2D right) => !left.Equals(right);
    }

    /// <summary>
    /// Unbounded two-level single-owner chunked AABB spatial index.
    /// Each entry is owned by exactly one signed <c>chunkCoord</c> determined from its AABB center (zero duplicate storage across chunks).
    /// Each chunk maintains tight loose bounds and builds either a <see cref="FlatSimdBucket2D"/> (small chunks) or a
    /// 20-bit <see cref="BvhAabb2D"/> (dense chunks) on <see cref="CommitDirty"/> using one shared <see cref="BvhAabb2DBuilder"/>.
    /// Queries remain immediately accurate before <see cref="CommitDirty"/> is called.
    /// </summary>
    public sealed class ChunkedBvhAabb2D : IDisposable
    {
        private struct Entry
        {
            public BoundingBox2D Bounds;
            public int Payload;
            public int2 ChunkCoord;
            public int ChunkSlot;
            public int NextFree;
            public int Generation;
            public bool Alive;
            public bool FixedChunk;
        }

        private sealed class Chunk : IDisposable
        {
            public int2 Coord;
            public int DenseIndex;
            public int TlasNodeHandle = DynamicBvhAabb2D.NullNode;
            public int[] EntrySlots = new int[4];
            public int Count;
            public BoundingBox2D LooseBounds;
            public bool BoundsDirty;
            public bool AccelerationDirty;
            public int DirtyIndex = -1;
            public FlatSimdBucket2D? FlatBucket;
            public BvhAabb2D? TreeBvh;

            public void AddSlot(int entrySlot, Entry[] entries)
            {
                if (Count == EntrySlots.Length)
                {
                    Array.Resize(ref EntrySlots, EntrySlots.Length * 2);
                }
                entries[entrySlot].ChunkSlot = Count;
                EntrySlots[Count++] = entrySlot;
            }

            public void RemoveSlot(int entrySlot, Entry[] entries)
            {
                int slotIdx = entries[entrySlot].ChunkSlot;
                int lastIdx = --Count;
                if (slotIdx != lastIdx)
                {
                    int movedEntry = EntrySlots[lastIdx];
                    EntrySlots[slotIdx] = movedEntry;
                    entries[movedEntry].ChunkSlot = slotIdx;
                }
            }

            public long NativeMemoryBytes
            {
                get
                {
                    long bytes = 0;
                    if (FlatBucket != null) bytes += FlatBucket.NativeMemoryBytes;
                    if (TreeBvh != null) bytes += TreeBvh.NativeMemoryBytes;
                    return bytes;
                }
            }

            public void Dispose()
            {
                FlatBucket?.Dispose();
                FlatBucket = null;
                TreeBvh?.Dispose();
                TreeBvh = null;
            }
        }

        private ref struct StatefulLeaf<TVisitor, TState>(ref TVisitor visitor, ref TState state) : IBvhAabb2DLeafVisitor
            where TVisitor : struct, IBvhAabb2DLeafVisitor<TState>
        {
            private readonly ref TVisitor _visitor = ref visitor;
            private readonly ref TState _state = ref state;

            /// <inheritdoc/>
            public bool OnLeaf(int payload) => _visitor.OnLeaf(payload, ref _state);
        }

        private ref struct StatefulRay<TVisitor, TState>(ref TVisitor visitor, ref TState state) : IBvhAabb2DRayClosestVisitor
            where TVisitor : struct, IBvhAabb2DRayClosestVisitor<TState>
        {
            private readonly ref TVisitor _visitor = ref visitor;
            private readonly ref TState _state = ref state;

            /// <inheritdoc/>
            public float OnLeaf(int payload, float entry, float best) => _visitor.OnLeaf(payload, entry, best, ref _state);
        }

        private ref struct LeafForwarder<TVisitor>(TVisitor visitor) : IBvhAabb2DLeafVisitor
            where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct
        {
            public TVisitor Visitor = visitor;
            public bool Stopped;

            /// <inheritdoc/>
            public bool OnLeaf(int payload)
            {
                Stopped = !Visitor.OnLeaf(payload);
                return !Stopped;
            }
        }

        private ref struct OverlapChunks<TVisitor>(ChunkedBvhAabb2D owner, BoundingBox2D query, TVisitor visitor)
            : IBvhAabb2DLeafVisitor where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct
        {
            /// <summary>Propagates cancellation across chunks.</summary>
            public LeafForwarder<TVisitor> Inner = new(visitor);

            /// <inheritdoc/>
            public bool OnLeaf(int payload)
            {
                var chunk = owner._chunks[payload];
                if (chunk.AccelerationDirty)
                {
                    for (int i = 0; i < chunk.Count; i++)
                    {
                        ref readonly var entry = ref owner._entries[chunk.EntrySlots[i]];
                        if (Overlaps(entry.Bounds, query) && !Inner.OnLeaf(entry.Payload))
                            return false;
                    }
                    return true;
                }

                if (chunk.TreeBvh is { LeafCount: > 0 } tree)
                    tree.VisitOverlapAabb(query, ref Inner);
                else
                    chunk.FlatBucket!.VisitOverlapAabb(query, ref Inner);
                return !Inner.Stopped;
            }
        }

        private ref struct AllSweepChunks<TVisitor>(ChunkedBvhAabb2D owner, BoundingBox2D start, Vector2 delta,
            float maxT, TVisitor visitor) : IBvhAabb2DLeafVisitor where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct
        {
            /// <summary>Propagates cancellation across chunks.</summary>
            public LeafForwarder<TVisitor> Inner = new(visitor);

            /// <inheritdoc/>
            public bool OnLeaf(int payload)
            {
                var chunk = owner._chunks[payload];
                if (chunk.AccelerationDirty)
                {
                    var query = new BvhQuery2D(start, delta);
                    for (int i = 0; i < chunk.Count; i++)
                    {
                        ref readonly var entry = ref owner._entries[chunk.EntrySlots[i]];
                        if (query.TryMeasure(entry.Bounds, maxT, out _) && !Inner.OnLeaf(entry.Payload))
                            return false;
                    }
                    return true;
                }
                if (chunk.TreeBvh is { LeafCount: > 0 } tree)
                    tree.VisitSweepAabbAll(start, delta, maxT, ref Inner);
                else
                    chunk.FlatBucket!.VisitSweepAabbAll(start, delta, maxT, ref Inner);
                return !Inner.Stopped;
            }
        }

        private ref struct SweepChunks<TVisitor>(ChunkedBvhAabb2D owner, BoundingBox2D start, Vector2 delta,
            float maxT, TVisitor visitor) : IBvhBoundVisitor where TVisitor : IBvhBoundVisitor, allows ref struct
        {
            public TVisitor Visitor = visitor;

            /// <inheritdoc/>
            public float OnLeaf(int payload, float entry, float best)
            {
                var chunk = owner._chunks[payload];
                if (chunk.AccelerationDirty)
                    return owner.VisitUnbuilt(chunk, new(start, delta), best, ref Visitor);
                return chunk.TreeBvh is { LeafCount: > 0 } tree
                    ? tree.VisitSweepAabbClosest(start, delta, maxT, best, ref Visitor)
                    : chunk.FlatBucket!.VisitSweepAabbClosest(start, delta, maxT, best, ref Visitor);
            }
        }

        private ref struct NearestChunks<TVisitor>(ChunkedBvhAabb2D owner, BoundingBox2D query, TVisitor visitor)
            : IBvhBoundVisitor where TVisitor : IBvhBoundVisitor, allows ref struct
        {
            public TVisitor Visitor = visitor;

            /// <inheritdoc/>
            public float OnLeaf(int payload, float distanceSquared, float best)
            {
                var chunk = owner._chunks[payload];
                if (chunk.AccelerationDirty)
                    return owner.VisitUnbuilt(chunk, new(query), best, ref Visitor);
                return chunk.TreeBvh is { LeafCount: > 0 } tree
                    ? tree.VisitNearestAabb(query, best, ref Visitor)
                    : chunk.FlatBucket!.VisitNearestAabb(query, best, ref Visitor);
            }
        }

        private float VisitUnbuilt<TVisitor>(Chunk chunk, in BvhQuery2D query, float best, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct
        {
            for (int i = 0; i < chunk.Count && best != float.NegativeInfinity; i++)
            {
                ref readonly var entry = ref _entries[chunk.EntrySlots[i]];
                if (query.TryMeasure(entry.Bounds, best, out float bound))
                    best = MathF.Min(best, visitor.OnLeaf(entry.Payload, bound, best));
            }
            return best;
        }

        private struct ListLeafCollector : IBvhAabb2DLeafVisitor
        {
            private readonly List<int> _results;

            public ListLeafCollector(List<int> results) => _results = results;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool OnLeaf(int payload)
            {
                _results.Add(payload);
                return true;
            }
        }

        private sealed class BlasWorkerScratch : IDisposable
        {
            /// <summary>Reusable native build buffers.</summary>
            public readonly BvhAabb2DBuilder Builder = new();
            /// <summary>Gathered chunk bounds.</summary>
            public BoundingBox2D[] Bounds = new BoundingBox2D[16];
            /// <summary>Gathered chunk payloads.</summary>
            public int[] Payloads = new int[16];

            /// <summary>Reserves space for a chunk.</summary>
            public void EnsureCapacity(int count)
            {
                if (Bounds.Length < count)
                {
                    int cap = Math.Max(count, Bounds.Length * 2);
                    Bounds = new BoundingBox2D[cap];
                    Payloads = new int[cap];
                }
            }

            /// <inheritdoc/>
            public void Dispose() => Builder.Dispose();
        }

        private sealed class ParallelBlasCommitJob(ChunkedBvhAabb2D owner) : IBatchRangeJob
        {
            private int _next;

            /// <summary>Number of independent builders for this commit.</summary>
            public int Count { get; private set; }

            /// <summary>Resets the work queue before scheduling the workers.</summary>
            public void Reset(int workers)
            {
                Count = workers;
                _next = -1;
            }

            /// <inheritdoc/>
            public void Execute(int startIndex, int count)
            {
                // Each job index owns a builder. Claim chunks as workers finish to balance uneven loads.
                var scratch = owner._workerScratchPool[startIndex];
                int i;
                while ((i = Interlocked.Increment(ref _next)) < owner._commitBatchChunks.Count)
                {
                    Chunk chunk = owner._commitBatchChunks[i];
                    owner.RebuildChunkBlasWithScratch(chunk, scratch);
                    chunk.AccelerationDirty = false;
                }
            }
        }

        private readonly int _chunkSize;
        private readonly float _invChunkSize;
        private readonly int _treeBuildThreshold;
        private readonly ChunkedTlasMode2D _tlasMode;
        private readonly Dictionary<int2, Chunk> _chunkTable = new();
        private readonly Stack<Chunk> _spareChunks = new();
        private readonly List<Chunk> _chunks = new();
        private readonly List<Chunk> _dirtyChunks = new();
        private readonly List<Chunk> _commitBatchChunks = new();
        private readonly List<BlasWorkerScratch> _workerScratchPool = new();
        private readonly DynamicBvhAabb2D _dynamicTlas = new(initialCapacity: 128, fattenMargin: 0f);
        private readonly BvhAabb2D _simdTlas = new();
        private readonly BvhAabb2DBuilder _sharedBuilder = new();
        private ParallelBlasCommitJob? _parallelBlasCommitJob;

        private Entry[] _entries = new Entry[128];
        private int _entryCount;
        private int _highWaterMark;
        private int _freeEntryHead = -1;
        private bool _simdTlasDirty;
        private BoundingBox2D[] _chunkBoundsScratch = new BoundingBox2D[16];
        private int[] _chunkPayloadsScratch = new int[16];
        private BoundingBox2D[] _tlasBoundsScratch = new BoundingBox2D[64];
        private int[] _tlasPayloadsScratch = new int[64];
        private bool _isDisposed;

        /// <summary>Gets the world-space edge length of each square owner chunk.</summary>
        public int ChunkSize => _chunkSize;

        /// <summary>Gets the entry count threshold above which a chunk builds a 20-bit <see cref="BvhAabb2D"/> instead of a <see cref="FlatSimdBucket2D"/>.</summary>
        public int TreeBuildThreshold => _treeBuildThreshold;

        /// <summary>Gets the configured TLAS strategy.</summary>
        public ChunkedTlasMode2D TlasMode => _tlasMode;

        /// <summary>Gets the number of active AABB entries registered across all loaded chunks.</summary>
        public int EntryCount => _entryCount;

        /// <summary>Gets the number of non-empty chunks currently loaded.</summary>
        public int ChunkCount => _chunks.Count;

        /// <summary>Gets the number of chunks with un-rebuilt local edits pending <see cref="CommitDirty"/>.</summary>
        public int DirtyChunkCount => _dirtyChunks.Count;

        /// <summary>Gets total unmanaged memory bytes used by the builders, TLAS, and all chunk BLAS storage.</summary>
        public long NativeMemoryBytes
        {
            get
            {
                long total = _sharedBuilder.NativeMemoryBytes + _simdTlas.NativeMemoryBytes;
                foreach (BlasWorkerScratch scratch in _workerScratchPool)
                {
                    total += scratch.Builder.NativeMemoryBytes;
                }
                for (int i = 0; i < _chunks.Count; i++)
                {
                    total += _chunks[i].NativeMemoryBytes;
                }
                return total;
            }
        }

        /// <summary>
        /// Initializes a <see cref="ChunkedBvhAabb2D"/> index with arbitrary signed world chunk coordinates.
        /// </summary>
        public ChunkedBvhAabb2D(
            int chunkSize = ChunkUtility.DefaultChunkSize,
            int treeBuildThreshold = 16,
            ChunkedTlasMode2D tlasMode = ChunkedTlasMode2D.MortonSimd)
        {
            if (chunkSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be positive.");
            }
            if (treeBuildThreshold < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(treeBuildThreshold), "Tree build threshold cannot be negative.");
            }

            _chunkSize = chunkSize;
            _invChunkSize = 1f / chunkSize;
            _treeBuildThreshold = treeBuildThreshold;
            _tlasMode = tlasMode;
        }

        /// <summary>
        /// Inserts a new AABB entry with caller <paramref name="payload"/> into its single owner chunk and returns its generational handle.
        /// Immediately visible to queries even before <see cref="CommitDirty"/>.
        /// </summary>
        public ChunkedEntryHandle2D Add(in BoundingBox2D bounds, int payload, int2? ownerChunk = null)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (payload == BvhAabb2D.EmptyLeafPayload)
            {
                throw new ArgumentException("Payload cannot equal BvhAabb2D.EmptyLeafPayload.", nameof(payload));
            }

            int slot = AllocateEntrySlot(out int generation);
            int2 coord = ownerChunk ?? ComputeOwnerChunk(bounds);
            Chunk chunk = GetOrCreateChunk(coord);

            _entries[slot] = new Entry
            {
                Bounds = bounds,
                Payload = payload,
                ChunkCoord = coord,
                FixedChunk = ownerChunk.HasValue,
                ChunkSlot = -1,
                NextFree = -1,
                Generation = generation,
                Alive = true,
            };
            _entryCount++;

            bool isFirst = chunk.Count == 0;
            chunk.AddSlot(slot, _entries);

            if (isFirst)
            {
                chunk.LooseBounds = bounds;
                chunk.BoundsDirty = false;
                chunk.TlasNodeHandle = _dynamicTlas.Insert(chunk.LooseBounds, chunk.DenseIndex);
                MarkSimdTlasDirty();
            }
            else if (!ContainsBox(chunk.LooseBounds, bounds))
            {
                chunk.LooseBounds = BoundingBox2D.Merge(chunk.LooseBounds, bounds);
                _dynamicTlas.UpdateBounds(chunk.TlasNodeHandle, chunk.LooseBounds);
                MarkSimdTlasDirty();
            }

            MarkChunkDirty(chunk);
            return new ChunkedEntryHandle2D(slot, generation);
        }

        /// <summary>
        /// Removes the entry identified by <paramref name="handle"/>.
        /// Returns <c>false</c> if <paramref name="handle"/> is invalid or stale.
        /// </summary>
        public bool Remove(ChunkedEntryHandle2D handle)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (!TryResolveAliveEntry(handle, out int slot))
            {
                return false;
            }

            ref Entry entry = ref _entries[slot];
            int2 coord = entry.ChunkCoord;
            BoundingBox2D removedBounds = entry.Bounds;

            if (_chunkTable.TryGetValue(coord, out Chunk? chunk))
            {
                chunk.RemoveSlot(slot, _entries);
                if (chunk.Count == 0)
                {
                    RemoveEmptyChunk(chunk);
                }
                else
                {
                    if (TouchesBoundary(chunk.LooseBounds, removedBounds))
                    {
                        chunk.BoundsDirty = true;
                        MarkSimdTlasDirty();
                    }
                    MarkChunkDirty(chunk);
                }
            }

            FreeEntrySlot(slot);
            return true;
        }

        /// <summary>
        /// Updates the bounds of an active entry, migrating between chunks unless an owner was specified.
        /// Returns <c>false</c> if <paramref name="handle"/> is invalid or stale.
        /// </summary>
        public bool UpdateBounds(ChunkedEntryHandle2D handle, in BoundingBox2D newBounds)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (!TryResolveAliveEntry(handle, out int slot))
            {
                return false;
            }

            ref Entry entry = ref _entries[slot];
            BoundingBox2D oldBounds = entry.Bounds;
            int2 oldCoord = entry.ChunkCoord;
            int2 newCoord = entry.FixedChunk ? oldCoord : ComputeOwnerChunk(newBounds);

            entry.Bounds = newBounds;

            if (oldCoord == newCoord)
            {
                if (_chunkTable.TryGetValue(oldCoord, out Chunk? chunk))
                {
                    BoundingBox2D oldLoose = chunk.LooseBounds;
                    if (!ContainsBox(oldLoose, newBounds))
                    {
                        chunk.LooseBounds = BoundingBox2D.Merge(oldLoose, newBounds);
                        _dynamicTlas.UpdateBounds(chunk.TlasNodeHandle, chunk.LooseBounds);
                        MarkSimdTlasDirty();
                    }
                    if (TouchesBoundary(oldLoose, oldBounds))
                    {
                        chunk.BoundsDirty = true;
                        MarkSimdTlasDirty();
                    }
                    MarkChunkDirty(chunk);
                }
                return true;
            }

            if (_chunkTable.TryGetValue(oldCoord, out Chunk? oldChunk))
            {
                oldChunk.RemoveSlot(slot, _entries);
                if (oldChunk.Count == 0)
                {
                    RemoveEmptyChunk(oldChunk);
                    _spareChunks.Push(oldChunk);
                }
                else
                {
                    if (TouchesBoundary(oldChunk.LooseBounds, oldBounds))
                    {
                        oldChunk.BoundsDirty = true;
                        MarkSimdTlasDirty();
                    }
                    MarkChunkDirty(oldChunk);
                }
            }

            Chunk newChunk = GetOrCreateChunk(newCoord);
            entry.ChunkCoord = newCoord;
            bool firstInNew = newChunk.Count == 0;
            newChunk.AddSlot(slot, _entries);

            if (firstInNew)
            {
                newChunk.LooseBounds = newBounds;
                newChunk.BoundsDirty = false;
                newChunk.TlasNodeHandle = _dynamicTlas.Insert(newChunk.LooseBounds, newChunk.DenseIndex);
                MarkSimdTlasDirty();
            }
            else if (!ContainsBox(newChunk.LooseBounds, newBounds))
            {
                newChunk.LooseBounds = BoundingBox2D.Merge(newChunk.LooseBounds, newBounds);
                _dynamicTlas.UpdateBounds(newChunk.TlasNodeHandle, newChunk.LooseBounds);
                MarkSimdTlasDirty();
            }

            MarkChunkDirty(newChunk);
            return true;
        }

        /// <summary>Gets the user payload associated with <paramref name="handle"/> if active.</summary>
        public bool TryGetPayload(ChunkedEntryHandle2D handle, out int payload)
        {
            if (TryResolveAliveEntry(handle, out int slot))
            {
                payload = _entries[slot].Payload;
                return true;
            }
            payload = 0;
            return false;
        }

        /// <summary>Gets the current AABB associated with <paramref name="handle"/> if active.</summary>
        public bool TryGetBounds(ChunkedEntryHandle2D handle, out BoundingBox2D bounds)
        {
            if (TryResolveAliveEntry(handle, out int slot))
            {
                bounds = _entries[slot].Bounds;
                return true;
            }
            bounds = default;
            return false;
        }

        /// <summary>Returns true if the specified chunk coordinate currently has a non-empty chunk loaded.</summary>
        public bool ContainsChunk(int2 chunkCoord) => _chunkTable.TryGetValue(chunkCoord, out Chunk? chunk) && chunk.Count > 0;

        /// <summary>Gets the tight union AABB of all entries owned by <paramref name="chunkCoord"/>, if loaded.</summary>
        public bool TryGetChunkBounds(int2 chunkCoord, out BoundingBox2D looseBounds)
        {
            if (!_chunkTable.TryGetValue(chunkCoord, out Chunk? chunk) || chunk.Count == 0)
            {
                looseBounds = default;
                return false;
            }

            looseBounds = chunk.BoundsDirty ? MeasureChunkBounds(chunk) : chunk.LooseBounds;
            return true;
        }

        /// <summary>
        /// Unloads an entire owner chunk and all entries belonging to it, freeing its acceleration buffers
        /// and incrementing generations to invalidate any outstanding handles.
        /// Returns the number of entries removed.
        /// </summary>
        public int UnloadChunk(int2 chunkCoord, Action<int>? onEntryRemoved = null)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (!_chunkTable.TryGetValue(chunkCoord, out Chunk? chunk))
            {
                return 0;
            }

            int count = chunk.Count;
            RemoveEmptyChunk(chunk);

            for (int i = 0; i < count; i++)
            {
                int slot = chunk.EntrySlots[i];
                int payload = _entries[slot].Payload;
                FreeEntrySlot(slot);
                onEntryRemoved?.Invoke(payload);
            }

            chunk.Count = 0;
            return count;
        }

        /// <summary>
        /// Rebuilds only the chunks whose contents changed since the last commit, and refreshes
        /// the compiled SIMD TLAS if <see cref="TlasMode"/> is <see cref="ChunkedTlasMode2D.MortonSimd"/>.
        /// When <paramref name="scheduler"/> is provided and more than two dirty chunks need rebuilding,
        /// chunk BLAS builds execute in parallel on <see cref="JobLane.Frame"/>.
        /// </summary>
        /// <param name="scheduler">Optional job scheduler used to parallelize multi-chunk BLAS rebuilds.</param>
        public void CommitDirty(JobScheduler? scheduler = null)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            _commitBatchChunks.Clear();
            for (int i = 0; i < _dirtyChunks.Count; i++)
            {
                Chunk chunk = _dirtyChunks[i];
                chunk.DirtyIndex = -1;
                if (chunk.Count == 0)
                {
                    continue;
                }

                if (chunk.BoundsDirty)
                {
                    RecomputeChunkBounds(chunk);
                }

                _commitBatchChunks.Add(chunk);
            }

            int batchCount = _commitBatchChunks.Count;
            if (batchCount > 2 && scheduler != null && !scheduler.IsDisposed)
            {
                _parallelBlasCommitJob ??= new ParallelBlasCommitJob(this);
                int workers = Math.Min(batchCount, scheduler.FrameWorkerCount + 1);
                while (_workerScratchPool.Count < workers)
                    _workerScratchPool.Add(new());
                _parallelBlasCommitJob.Reset(workers);
                JobHandle handle = scheduler.ScheduleBatch(_parallelBlasCommitJob, batchSize: 1, lane: JobLane.Frame);
                scheduler.Complete(handle);
            }
            else
            {
                for (int i = 0; i < batchCount; i++)
                {
                    Chunk chunk = _commitBatchChunks[i];
                    RebuildChunkBlas(chunk);
                    chunk.AccelerationDirty = false;
                }
            }

            _commitBatchChunks.Clear();
            _dirtyChunks.Clear();

            if (_tlasMode == ChunkedTlasMode2D.MortonSimd && _simdTlasDirty)
            {
                RebuildSimdTlas();
            }
        }

        private void RebuildChunkBlasWithScratch(Chunk chunk, BlasWorkerScratch scratch)
        {
            int count = chunk.Count;
            scratch.EnsureCapacity(count);

            for (int i = 0; i < count; i++)
            {
                ref readonly Entry entry = ref _entries[chunk.EntrySlots[i]];
                scratch.Bounds[i] = entry.Bounds;
                scratch.Payloads[i] = entry.Payload;
            }

            ReadOnlySpan<BoundingBox2D> bounds = scratch.Bounds.AsSpan(0, count);
            ReadOnlySpan<int> payloads = scratch.Payloads.AsSpan(0, count);

            if (count <= _treeBuildThreshold)
            {
                chunk.TreeBvh?.Clear();
                chunk.FlatBucket ??= new FlatSimdBucket2D();
                chunk.FlatBucket.Build(bounds, payloads);
            }
            else
            {
                chunk.FlatBucket?.Clear();
                chunk.TreeBvh ??= new BvhAabb2D();
                chunk.TreeBvh.Build(bounds, payloads, scratch.Builder, use30BitMorton: false);
            }
        }

        /// <summary>Releases compiled buffers while retaining queryable entries and their handles.</summary>
        public void ReleaseAcceleration()
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            foreach (var chunk in _chunks)
            {
                chunk.Dispose();
                MarkChunkDirty(chunk);
            }
            ReleaseBuildBuffers();
            MarkSimdTlasDirty();
        }

        private void ReleaseBuildBuffers()
        {
            _simdTlas.Clear();
            _sharedBuilder.Clear();
            foreach (var scratch in _workerScratchPool)
                scratch.Dispose();
            _workerScratchPool.Clear();
        }

        /// <summary>
        /// Clears all entries and chunks, disposing chunk acceleration buffers while advancing
        /// active handle generations so stale handles never match future additions.
        /// </summary>
        public void Clear()
        {
            for (int i = 0; i < _chunks.Count; i++)
            {
                _chunks[i].Dispose();
            }

            _chunkTable.Clear();
            _spareChunks.Clear();
            _chunks.Clear();
            _dirtyChunks.Clear();
            _dynamicTlas.Clear();
            ReleaseBuildBuffers();
            _simdTlasDirty = false;

            for (int i = 0; i < _highWaterMark; i++)
            {
                if (_entries[i].Alive)
                {
                    int nextGen = _entries[i].Generation + 1;
                    _entries[i].Generation = nextGen > 0 ? nextGen : 1;
                    _entries[i].Alive = false;
                }
            }
            _entryCount = 0;
            _highWaterMark = 0;
            _freeEntryHead = -1;
        }

        /// <summary>Finds all payloads whose AABB contains <paramref name="point"/>.</summary>
        public void QueryPoint(Vector2 point, List<int> results)
        {
            ListLeafCollector collector = new(results);
            VisitPoint(point, ref collector);
        }

        private bool UseSimd => _tlasMode == ChunkedTlasMode2D.MortonSimd && !_simdTlasDirty;

        /// <summary>Visits boxes containing the point, including boundaries.</summary>
        public void VisitPoint<TVisitor>(Vector2 point, ref TVisitor visitor)
            where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct =>
            VisitOverlapAabb(new(point, point), ref visitor);

        /// <summary>Visits point matches with caller-owned state.</summary>
        public void VisitPoint<TVisitor, TState>(Vector2 point, ref TVisitor visitor, ref TState state)
            where TVisitor : struct, IBvhAabb2DLeafVisitor<TState> =>
            VisitOverlapAabb(new(point, point), ref visitor, ref state);

        /// <summary>Appends intersecting payloads to the results.</summary>
        public void OverlapAabb(in BoundingBox2D query, List<int> results)
        {
            ListLeafCollector collector = new(results);
            VisitOverlapAabb(query, ref collector);
        }

        /// <summary>Visits all boxes intersecting the query until the visitor stops.</summary>
        public void VisitOverlapAabb<TVisitor>(in BoundingBox2D query, ref TVisitor visitor)
            where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct
        {
            OverlapChunks<TVisitor> outer = new(this, query, visitor);
            if (UseSimd)
                _simdTlas.VisitOverlapAabb(query, ref outer);
            else
                _dynamicTlas.VisitOverlapAabb(query, ref outer);
            visitor = outer.Inner.Visitor;
        }

        /// <summary>Visits intersecting boxes with caller-owned state.</summary>
        public void VisitOverlapAabb<TVisitor, TState>(in BoundingBox2D query, ref TVisitor visitor, ref TState state)
            where TVisitor : struct, IBvhAabb2DLeafVisitor<TState>
        {
            StatefulLeaf<TVisitor, TState> adapter = new(ref visitor, ref state);
            VisitOverlapAabb(query, ref adapter);
        }

        /// <summary>Visits ray matches with caller-owned state.</summary>
        public void VisitRayAll<TVisitor, TState>(Vector2 origin, Vector2 displacement, float maxT, ref TVisitor visitor, ref TState state)
            where TVisitor : struct, IBvhAabb2DLeafVisitor<TState>
        {
            StatefulLeaf<TVisitor, TState> adapter = new(ref visitor, ref state);
            VisitRayAll(origin, displacement, maxT, ref adapter);
        }

        /// <summary>Visits ray candidates near first with caller-owned state.</summary>
        public void VisitRayClosest<TVisitor, TState>(Vector2 origin, Vector2 displacement, float maxT, ref TVisitor visitor, ref TState state)
            where TVisitor : struct, IBvhAabb2DRayClosestVisitor<TState>
        {
            StatefulRay<TVisitor, TState> adapter = new(ref visitor, ref state);
            VisitRayClosest(origin, displacement, maxT, ref adapter);
        }

        /// <summary>Finds the lowest raw ray entry fraction over the unit segment.</summary>
        public bool RayCastClosest(Vector2 origin, Vector2 displacement, out int hitPayload, out float hitT) =>
            RayCastClosest(origin, displacement, 1f, out hitPayload, out hitT);

        /// <summary>Finds the lowest raw ray entry fraction, which can be negative for inside starts.</summary>
        public bool RayCastClosest(Vector2 origin, Vector2 displacement, float maxT, out int hitPayload, out float hitT)
        {
            ClosestBoxVisitor closest = new() { Payload = -1 };
            VisitRayClosest(origin, displacement, maxT, ref closest);
            hitPayload = closest.Payload;
            hitT = closest.Entry;
            return closest.Found;
        }

        /// <summary>Tests whether the ray segment intersects any leaf.</summary>
        public bool RayCastAny(Vector2 origin, Vector2 displacement, float maxT = 1f)
        {
            AnyBoxVisitor any = default;
            VisitRayAll(origin, displacement, maxT, ref any);
            return any.Found;
        }

        /// <summary>Visits ray candidates near first with a shrinking fraction limit.</summary>
        public void VisitRayClosest<TVisitor>(Vector2 origin, Vector2 displacement, float maxT, ref TVisitor visitor)
            where TVisitor : IBvhAabb2DRayClosestVisitor, allows ref struct =>
            VisitRayClosest(origin, displacement, maxT, maxT, ref visitor);

        /// <summary>Continues a ray query with a previously established raw entry bound.</summary>
        public void VisitRayClosest<TVisitor>(Vector2 origin, Vector2 displacement, float segmentMaxT,
            float initialBestT, ref TVisitor visitor)
            where TVisitor : IBvhAabb2DRayClosestVisitor, allows ref struct =>
            VisitSweepAabbClosest(new(origin, origin), displacement, segmentMaxT, initialBestT, ref visitor);

        /// <summary>Visits ray candidates until the visitor stops.</summary>
        public void VisitRayAll<TVisitor>(Vector2 origin, Vector2 displacement, float maxT, ref TVisitor visitor)
            where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct =>
            VisitSweepAabbAll(new(origin, origin), displacement, maxT, ref visitor);

        /// <summary>Visits swept boxes near first and returns the tightened raw entry bound.</summary>
        public float VisitSweepAabbClosest<TVisitor>(in BoundingBox2D startAabb, Vector2 displacement,
            float maxT, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct =>
            VisitSweepAabbClosest(startAabb, displacement, maxT, maxT, ref visitor);

        /// <summary>Continues a sweep with an existing bound, which may be negative for inside starts.</summary>
        public float VisitSweepAabbClosest<TVisitor>(in BoundingBox2D startAabb, Vector2 displacement,
            float segmentMaxT, float initialBestT, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct
        {
            if (segmentMaxT < 0)
                return initialBestT;

            float best = MathF.Min(segmentMaxT, initialBestT);
            SweepChunks<TVisitor> outer = new(this, startAabb, displacement, segmentMaxT, visitor);
            best = UseSimd
                ? _simdTlas.VisitSweepAabbClosest(startAabb, displacement, segmentMaxT, best, ref outer)
                : _dynamicTlas.VisitSweepAabbClosest(startAabb, displacement, segmentMaxT, best, ref outer);
            visitor = outer.Visitor;
            return best;
        }

        /// <summary>Visits every box touched during translation until the visitor stops.</summary>
        public void VisitSweepAabbAll<TVisitor>(in BoundingBox2D startAabb, Vector2 displacement,
            float maxT, ref TVisitor visitor)
            where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct
        {
            AllSweepChunks<TVisitor> outer = new(this, startAabb, displacement, maxT, visitor);
            if (UseSimd)
                _simdTlas.VisitSweepAabbAll(startAabb, displacement, maxT, ref outer);
            else
                _dynamicTlas.VisitSweepAabbAll(startAabb, displacement, maxT, ref outer);
            visitor = outer.Inner.Visitor;
        }

        /// <summary>Visits candidates near a point and returns the tightened squared distance bound.</summary>
        public float VisitNearestAabb<TVisitor>(Vector2 point, float maxDistanceSquared, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct =>
            VisitNearestAabb(new BoundingBox2D(point, point), maxDistanceSquared, ref visitor);

        /// <summary>Prunes branches farther from the query box than the best squared distance.</summary>
        public float VisitNearestAabb<TVisitor>(in BoundingBox2D query, float maxDistanceSquared, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct
        {
            NearestChunks<TVisitor> outer = new(this, query, visitor);
            float best = UseSimd
                ? _simdTlas.VisitNearestAabb(query, maxDistanceSquared, ref outer)
                : _dynamicTlas.VisitNearestAabb(query, maxDistanceSquared, ref outer);
            visitor = outer.Visitor;
            return best;
        }

        private Chunk GetOrCreateChunk(int2 coord)
        {
            if (_chunkTable.TryGetValue(coord, out Chunk? existing))
            {
                return existing;
            }

            Chunk created = _spareChunks.TryPop(out var spare) ? spare : new();
            created.Coord = coord;
            created.DenseIndex = _chunks.Count;
            _chunks.Add(created);
            _chunkTable.TryAdd(coord, created);
            return created;
        }

        private void RemoveEmptyChunk(Chunk chunk)
        {
            _chunkTable.Remove(chunk.Coord);

            if (chunk.TlasNodeHandle != DynamicBvhAabb2D.NullNode)
            {
                _dynamicTlas.Remove(chunk.TlasNodeHandle);
                chunk.TlasNodeHandle = DynamicBvhAabb2D.NullNode;
            }

            if (chunk.DirtyIndex >= 0)
            {
                var last = _dirtyChunks[^1];
                _dirtyChunks[chunk.DirtyIndex] = last;
                last.DirtyIndex = chunk.DirtyIndex;
                _dirtyChunks.RemoveAt(_dirtyChunks.Count - 1);
                chunk.DirtyIndex = -1;
            }

            int removeIdx = chunk.DenseIndex;
            int lastIdx = _chunks.Count - 1;
            if (removeIdx != lastIdx)
            {
                Chunk moved = _chunks[lastIdx];
                _chunks[removeIdx] = moved;
                moved.DenseIndex = removeIdx;
                if (moved.TlasNodeHandle != DynamicBvhAabb2D.NullNode)
                {
                    _dynamicTlas.SetPayload(moved.TlasNodeHandle, removeIdx);
                }
            }
            _chunks.RemoveAt(lastIdx);

            chunk.Dispose();
            MarkSimdTlasDirty();
        }

        private void RecomputeChunkBounds(Chunk chunk)
        {
            if (chunk.Count == 0)
            {
                chunk.BoundsDirty = false;
                return;
            }

            var union = MeasureChunkBounds(chunk);
            chunk.LooseBounds = union;
            chunk.BoundsDirty = false;

            if (chunk.TlasNodeHandle != DynamicBvhAabb2D.NullNode)
            {
                _dynamicTlas.UpdateBounds(chunk.TlasNodeHandle, union);
            }
        }

        private BoundingBox2D MeasureChunkBounds(Chunk chunk)
        {
            BoundingBox2D union = _entries[chunk.EntrySlots[0]].Bounds;
            for (int i = 1; i < chunk.Count; i++)
            {
                union = BoundingBox2D.Merge(union, _entries[chunk.EntrySlots[i]].Bounds);
            }
            return union;
        }

        private void RebuildChunkBlas(Chunk chunk)
        {
            int count = chunk.Count;
            if (_chunkBoundsScratch.Length < count)
            {
                int cap = Math.Max(count, _chunkBoundsScratch.Length * 2);
                _chunkBoundsScratch = new BoundingBox2D[cap];
                _chunkPayloadsScratch = new int[cap];
            }

            for (int i = 0; i < count; i++)
            {
                ref readonly Entry entry = ref _entries[chunk.EntrySlots[i]];
                _chunkBoundsScratch[i] = entry.Bounds;
                _chunkPayloadsScratch[i] = entry.Payload;
            }

            ReadOnlySpan<BoundingBox2D> bounds = _chunkBoundsScratch.AsSpan(0, count);
            ReadOnlySpan<int> payloads = _chunkPayloadsScratch.AsSpan(0, count);

            if (count <= _treeBuildThreshold)
            {
                if (chunk.TreeBvh != null)
                {
                    chunk.TreeBvh.Clear();
                }
                chunk.FlatBucket ??= new FlatSimdBucket2D();
                chunk.FlatBucket.Build(bounds, payloads);
            }
            else
            {
                if (chunk.FlatBucket != null)
                {
                    chunk.FlatBucket.Clear();
                }
                chunk.TreeBvh ??= new BvhAabb2D();
                chunk.TreeBvh.Build(bounds, payloads, _sharedBuilder, use30BitMorton: false);
            }
        }

        private void RebuildSimdTlas()
        {
            int chunkCount = _chunks.Count;
            if (chunkCount == 0)
            {
                _simdTlas.Clear();
                _simdTlasDirty = false;
                return;
            }

            if (_tlasBoundsScratch.Length < chunkCount)
            {
                int cap = Math.Max(chunkCount, _tlasBoundsScratch.Length * 2);
                _tlasBoundsScratch = new BoundingBox2D[cap];
                _tlasPayloadsScratch = new int[cap];
            }

            for (int i = 0; i < chunkCount; i++)
            {
                Chunk chunk = _chunks[i];
                if (chunk.BoundsDirty)
                {
                    RecomputeChunkBounds(chunk);
                }
                _tlasBoundsScratch[i] = chunk.LooseBounds;
                _tlasPayloadsScratch[i] = i;
            }

            _simdTlas.Build(
                _tlasBoundsScratch.AsSpan(0, chunkCount),
                _tlasPayloadsScratch.AsSpan(0, chunkCount),
                _sharedBuilder,
                use30BitMorton: true);
            _simdTlasDirty = false;
        }

        private void MarkChunkDirty(Chunk chunk)
        {
            chunk.AccelerationDirty = true;
            if (chunk.DirtyIndex < 0)
            {
                chunk.DirtyIndex = _dirtyChunks.Count;
                _dirtyChunks.Add(chunk);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkSimdTlasDirty()
        {
            if (_tlasMode == ChunkedTlasMode2D.MortonSimd)
            {
                _simdTlasDirty = true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int2 ComputeOwnerChunk(in BoundingBox2D bounds)
        {
            float cx = (bounds.Min.X + bounds.Max.X) * 0.5f * _invChunkSize;
            float cy = (bounds.Min.Y + bounds.Max.Y) * 0.5f * _invChunkSize;
            return new int2((int)MathF.Floor(cx), (int)MathF.Floor(cy));
        }

        private int AllocateEntrySlot(out int generation)
        {
            if (_freeEntryHead >= 0)
            {
                int slot = _freeEntryHead;
                _freeEntryHead = _entries[slot].NextFree;
                generation = _entries[slot].Generation > 0 ? _entries[slot].Generation : 1;
                return slot;
            }

            if (_highWaterMark == _entries.Length)
            {
                Array.Resize(ref _entries, _entries.Length * 2);
            }

            int idx = _highWaterMark++;
            generation = _entries[idx].Generation > 0 ? _entries[idx].Generation : 1;
            return idx;
        }

        private void FreeEntrySlot(int slot)
        {
            int nextGen = _entries[slot].Generation + 1;
            _entries[slot].Generation = nextGen > 0 ? nextGen : 1;
            _entries[slot].Alive = false;
            _entries[slot].NextFree = _freeEntryHead;
            _freeEntryHead = slot;
            _entryCount--;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryResolveAliveEntry(ChunkedEntryHandle2D handle, out int slot)
        {
            slot = handle.Index;
            return (uint)slot < (uint)_highWaterMark &&
                   _entries[slot].Alive &&
                   _entries[slot].Generation == handle.Generation;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ContainsBox(in BoundingBox2D outer, in BoundingBox2D inner) =>
            outer.Min.X <= inner.Min.X && outer.Min.Y <= inner.Min.Y &&
            outer.Max.X >= inner.Max.X && outer.Max.Y >= inner.Max.Y;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TouchesBoundary(in BoundingBox2D outer, in BoundingBox2D inner) =>
            inner.Min.X <= outer.Min.X || inner.Min.Y <= outer.Min.Y ||
            inner.Max.X >= outer.Max.X || inner.Max.Y >= outer.Max.Y;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Overlaps(in BoundingBox2D a, in BoundingBox2D b) =>
            a.Min.X <= b.Max.X && b.Min.X <= a.Max.X &&
            a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y;

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_isDisposed)
            {
                return;
            }

            Clear();
            _simdTlas.Dispose();
            _sharedBuilder.Dispose();
            _isDisposed = true;
        }
    }
}
