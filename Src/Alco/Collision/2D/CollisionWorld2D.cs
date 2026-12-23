using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Alco;

/// <summary>Indexes static and dynamic 2D shapes. Queries may run concurrently between mutations.</summary>
public sealed partial class CollisionWorld2D : AutoDisposable
{
    private struct Slot
    {
        public ColliderHandle2D Handle;
        public CollisionFilter Filter;
        public object? Target;
        public int SubShapeIndex;
        public bool Enabled;
        /// <summary>Published collision geometry.</summary>
        public ColliderShape2D Shape;
        /// <summary>Tight bounds, independent of dynamic padding.</summary>
        public BoundingBox2D Bounds;
        public bool IsStatic;
        public int Node;
        public ChunkedEntryHandle2D StaticEntry;
        public int DenseIndex;
        public int NextFree;
    }

    private Slot[] _slots = new Slot[64];
    private int _used;
    private int _free = -1;
    private readonly List<int> _dynamicIds = new();
    private readonly List<int> _staticIds = new();
    private readonly DynamicBvhAabb2D _dynamic;
    private BoundingBox2D[] _buildBounds = [];
    private int[] _buildHandles = [];
    private readonly ChunkedBvhAabb2D _static;
    private readonly Action<int> _releaseOnUnload;

    /// <summary>Creates a world with configurable chunk acceleration and dynamic padding.</summary>
    public CollisionWorld2D(int chunkSize = ChunkUtility.DefaultChunkSize, int treeBuildThreshold = 16,
        ChunkedTlasMode2D tlasMode = ChunkedTlasMode2D.MortonSimd, float dynamicFattenMargin = 0.1f)
    {
        _static = new(chunkSize, treeBuildThreshold, tlasMode);
        _releaseOnUnload = Release;
        _dynamic = new(fattenMargin: dynamicFattenMargin);
    }

    /// <summary>Number of nonempty owner chunks.</summary>
    public int StaticChunkCount => _static.ChunkCount;

    /// <summary>Number of chunks pending compilation.</summary>
    public int DirtyStaticChunkCount => _static.DirtyChunkCount;

    /// <summary>Bytes held by native trees and build buffers.</summary>
    public long NativeMemoryBytes => _static.NativeMemoryBytes;

    /// <summary>Removes all static colliders owned by the chunk and returns the number removed.</summary>
    public int UnloadStaticChunk(int2 chunkCoord) => _static.UnloadChunk(chunkCoord, _releaseOnUnload);

    /// <summary>Compiles dirty chunks and refreshes the top-level tree.</summary>
    public void CommitStaticChanges(JobScheduler? scheduler = null) => _static.CommitDirty(scheduler);

    /// <summary>Frees compiled static buffers without invalidating colliders. Queries use dirty chunks until the next commit.</summary>
    public void ReleaseStaticAcceleration() => _static.ReleaseAcceleration();

    /// <summary>Number of registered colliders, including disabled ones.</summary>
    public int Count => StaticCount + DynamicCount;

    /// <summary>Number of static registrations.</summary>
    public int StaticCount => _staticIds.Count;

    /// <summary>Number of dynamic registrations.</summary>
    public int DynamicCount => _dynamicIds.Count;

    /// <summary>Registers a collider and makes it immediately queryable.</summary>
    public ColliderHandle2D Add(in ColliderDesc2D desc)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (desc.Shape.Type == ShapeType2D.None)
            throw new ArgumentException("A collider requires a shape.", nameof(desc));

        if (_free < 0 && _used == _slots.Length)
            Array.Resize(ref _slots, _used * 2);
        int index = _free >= 0 ? _free : _used++;
        ref var slot = ref _slots[index];
        if (_free >= 0)
            _free = slot.NextFree;
        bool isStatic = desc.Motion == CollisionMotionType.Static;
        var ids = isStatic ? _staticIds : _dynamicIds;
        slot = new()
        {
            Handle = new(index, Math.Max(1, slot.Handle.Generation)),
            Shape = desc.Shape,
            Filter = desc.Filter,
            Target = desc.Target,
            SubShapeIndex = desc.SubShapeIndex,
            Enabled = desc.Enabled,
            IsStatic = isStatic,
            DenseIndex = ids.Count
        };
        ids.Add(index);
        var bounds = slot.Bounds = slot.Shape.GetBoundingBox();
        if (isStatic)
            slot.StaticEntry = _static.Add(bounds, index, desc.StaticChunk);
        else
            slot.Node = _dynamic.Insert(bounds, index);
        return slot.Handle;
    }

    /// <summary>Checks that the handle still identifies the same registration.</summary>
    public bool IsAlive(ColliderHandle2D handle) =>
        handle.IsValid && (uint)handle.Index < (uint)_used && _slots[handle.Index].Handle == handle;

    /// <summary>Replaces the geometry and immediately updates its index.</summary>
    public bool UpdateShape(ColliderHandle2D handle, in ColliderShape2D shape)
    {
        if (!IsAlive(handle) || shape.Type == ShapeType2D.None)
            return false;

        ref var slot = ref _slots[handle.Index];
        slot.Shape = shape;
        var bounds = slot.Bounds = shape.GetBoundingBox();
        if (slot.IsStatic)
            _static.UpdateBounds(slot.StaticEntry, bounds);
        else
            _dynamic.UpdateBounds(slot.Node, bounds);
        return true;
    }

    /// <summary>Changes the filter of a live collider.</summary>
    public bool UpdateFilter(ColliderHandle2D handle, in CollisionFilter filter)
    {
        if (!IsAlive(handle))
            return false;
        _slots[handle.Index].Filter = filter;
        return true;
    }

    /// <summary>Changes query participation without invalidating the handle.</summary>
    public bool SetEnabled(ColliderHandle2D handle, bool enabled)
    {
        if (!IsAlive(handle))
            return false;
        _slots[handle.Index].Enabled = enabled;
        return true;
    }

    /// <summary>Checks whether a live registration participates in queries.</summary>
    public bool IsEnabled(ColliderHandle2D handle) => IsAlive(handle) && _slots[handle.Index].Enabled;

    /// <summary>Reads the shape of a live registration.</summary>
    public bool TryGetShape(ColliderHandle2D handle, out ColliderShape2D shape)
    {
        bool alive = IsAlive(handle);
        shape = alive ? _slots[handle.Index].Shape : default;
        return alive;
    }

    /// <summary>Reads the filter of a live registration.</summary>
    public bool TryGetFilter(ColliderHandle2D handle, out CollisionFilter filter)
    {
        bool alive = IsAlive(handle);
        filter = alive ? _slots[handle.Index].Filter : default;
        return alive;
    }

    /// <summary>Reads the target of a live registration.</summary>
    public bool TryGetTarget(ColliderHandle2D handle, out object? target)
    {
        bool alive = IsAlive(handle);
        target = alive ? _slots[handle.Index].Target : default;
        return alive;
    }

    /// <summary>Removes a live registration. Stale handles have no effect.</summary>
    public bool Remove(ColliderHandle2D handle)
    {
        if (!IsAlive(handle))
            return false;

        ref readonly var slot = ref _slots[handle.Index];
        if (slot.IsStatic)
            _static.Remove(slot.StaticEntry);
        else
            _dynamic.Remove(slot.Node);
        Release(handle.Index);
        return true;
    }

    private void Release(int index)
    {
        ref var slot = ref _slots[index];
        var ids = slot.IsStatic ? _staticIds : _dynamicIds;
        int moved = ids[^1];
        ids[slot.DenseIndex] = moved;
        _slots[moved].DenseIndex = slot.DenseIndex;
        ids.RemoveAt(ids.Count - 1);
        int generation = slot.Handle.Generation;
        slot = new()
        {
            Handle = new(-1, generation == int.MaxValue ? 1 : generation + 1),
            NextFree = _free
        };
        _free = index;
    }

    /// <summary>Rebuilds the dynamic tier in Morton order without changing world handles.</summary>
    public void RebuildDynamicBulk()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_buildHandles.Length < DynamicCount)
            _buildHandles = new int[Math.Max(DynamicCount, _buildHandles.Length * 2)];
        _dynamic.BulkBuild(GatherBounds(_dynamicIds), CollectionsMarshal.AsSpan(_dynamicIds), _buildHandles);
        for (int i = 0; i < DynamicCount; i++)
            _slots[_dynamicIds[i]].Node = _buildHandles[i];
    }

    private ReadOnlySpan<BoundingBox2D> GatherBounds(List<int> ids)
    {
        if (_buildBounds.Length < ids.Count)
            _buildBounds = new BoundingBox2D[Math.Max(ids.Count, _buildBounds.Length * 2)];
        for (int i = 0; i < ids.Count; i++)
            _buildBounds[i] = _slots[ids[i]].Bounds;
        return _buildBounds.AsSpan(0, ids.Count);
    }

    /// <summary>Invalidates all dynamic handles and retains capacity for reuse.</summary>
    public void ClearDynamic()
    {
        _dynamic.Clear();
        while (_dynamicIds.Count > 0)
            Release(_dynamicIds[^1]);
    }

    /// <summary>Invalidates all static handles and releases compiled buffers.</summary>
    public void ClearStatic()
    {
        _static.Clear();
        while (_staticIds.Count > 0)
            Release(_staticIds[^1]);
    }

    /// <summary>Invalidates all handles in both tiers.</summary>
    public void Clear()
    {
        ClearDynamic();
        ClearStatic();
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        _static?.Dispose();
        if (!disposing)
            return;

        _dynamic.Clear();
        _slots = [];
        _used = 0;
        _dynamicIds.Clear();
        _staticIds.Clear();
        _buildBounds = [];
        _buildHandles = [];
    }
}
