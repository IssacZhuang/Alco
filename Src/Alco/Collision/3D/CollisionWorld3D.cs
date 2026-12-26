using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Alco;

/// <summary>Indexes static and dynamic 3D shapes. Queries may run concurrently between mutations.</summary>
public sealed partial class CollisionWorld3D : AutoDisposable
{
    private struct Slot
    {
        public ColliderHandle3D Handle;
        public CollisionFilter Filter;
        public object? Target;
        public int SubShapeIndex;
        public bool Enabled;
        /// <summary>Published collision geometry.</summary>
        public ColliderShape3D Shape;
        /// <summary>Tight bounds, independent of dynamic padding.</summary>
        public BoundingBox3D Bounds;
        public bool IsStatic;
        public int Node;
        public int DenseIndex;
        public int NextFree;
    }

    private Slot[] _slots = new Slot[64];
    private int _used;
    private int _free = -1;
    private readonly List<int> _dynamicIds = new();
    private readonly List<int> _staticIds = new();
    private readonly DynamicBvhAabb3D _dynamic;
    private BoundingBox3D[] _buildBounds = [];
    private int[] _buildHandles = [];
    private readonly DynamicBvhAabb3D _liveStatic = new();
    private readonly BvhAabb3D _static = new();
    private readonly BvhAabb3DBuilder _builder = new();
    private bool _staticDirty;

    /// <summary>Creates a world with configurable dynamic padding.</summary>
    public CollisionWorld3D(float dynamicFattenMargin = 0.1f)
    {
        _dynamic = new(fattenMargin: dynamicFattenMargin);
    }

    /// <summary>Bytes held by the compiled tree and its build buffers.</summary>
    public long NativeMemoryBytes => _static.NativeMemoryBytes + _builder.NativeMemoryBytes;

    /// <summary>Compiles the live static tier into a four-wide tree.</summary>
    public void CommitStaticChanges()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (!_staticDirty)
            return;

        _static.Build(GatherBounds(_staticIds), CollectionsMarshal.AsSpan(_staticIds), _builder);
        _staticDirty = false;
    }

    /// <summary>Frees compiled static buffers without invalidating colliders. Queries use the live static tree until the next commit.</summary>
    public void ReleaseStaticAcceleration()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _static.Clear();
        _builder.Clear();
        _staticDirty = _staticIds.Count > 0;
    }

    /// <summary>Number of registered colliders, including disabled ones.</summary>
    public int Count => StaticCount + DynamicCount;

    /// <summary>Number of static registrations.</summary>
    public int StaticCount => _staticIds.Count;

    /// <summary>Number of dynamic registrations.</summary>
    public int DynamicCount => _dynamicIds.Count;

    /// <summary>Registers a collider and makes it immediately queryable.</summary>
    public ColliderHandle3D Add(in ColliderDesc3D desc)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (desc.Shape.Type == ShapeType3D.None)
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
        {
            slot.Node = _liveStatic.Insert(bounds, index);
            _staticDirty = true;
        }
        else
            slot.Node = _dynamic.Insert(bounds, index);
        return slot.Handle;
    }

    /// <summary>Checks that the handle still identifies the same registration.</summary>
    public bool IsAlive(ColliderHandle3D handle) =>
        handle.IsValid && (uint)handle.Index < (uint)_used && _slots[handle.Index].Handle == handle;

    /// <summary>Replaces the geometry and immediately updates its index.</summary>
    public bool UpdateShape(ColliderHandle3D handle, in ColliderShape3D shape)
    {
        if (!IsAlive(handle) || shape.Type == ShapeType3D.None)
            return false;

        ref var slot = ref _slots[handle.Index];
        slot.Shape = shape;
        var bounds = slot.Bounds = shape.GetBoundingBox();
        if (slot.IsStatic)
            _staticDirty |= _liveStatic.UpdateBounds(slot.Node, bounds);
        else
            _dynamic.UpdateBounds(slot.Node, bounds);
        return true;
    }

    /// <summary>Changes the filter of a live collider.</summary>
    public bool UpdateFilter(ColliderHandle3D handle, in CollisionFilter filter)
    {
        if (!IsAlive(handle))
            return false;
        _slots[handle.Index].Filter = filter;
        return true;
    }

    /// <summary>Changes query participation without invalidating the handle.</summary>
    public bool SetEnabled(ColliderHandle3D handle, bool enabled)
    {
        if (!IsAlive(handle))
            return false;
        _slots[handle.Index].Enabled = enabled;
        return true;
    }

    /// <summary>Checks whether a live registration participates in queries.</summary>
    public bool IsEnabled(ColliderHandle3D handle) => IsAlive(handle) && _slots[handle.Index].Enabled;

    /// <summary>Reads the shape of a live registration.</summary>
    public bool TryGetShape(ColliderHandle3D handle, out ColliderShape3D shape)
    {
        bool alive = IsAlive(handle);
        shape = alive ? _slots[handle.Index].Shape : default;
        return alive;
    }

    /// <summary>Reads the filter of a live registration.</summary>
    public bool TryGetFilter(ColliderHandle3D handle, out CollisionFilter filter)
    {
        bool alive = IsAlive(handle);
        filter = alive ? _slots[handle.Index].Filter : default;
        return alive;
    }

    /// <summary>Reads the target of a live registration.</summary>
    public bool TryGetTarget(ColliderHandle3D handle, out object? target)
    {
        bool alive = IsAlive(handle);
        target = alive ? _slots[handle.Index].Target : default;
        return alive;
    }

    /// <summary>Removes a live registration. Stale handles have no effect.</summary>
    public bool Remove(ColliderHandle3D handle)
    {
        if (!IsAlive(handle))
            return false;

        ref readonly var slot = ref _slots[handle.Index];
        if (slot.IsStatic)
        {
            _liveStatic.Remove(slot.Node);
            _staticDirty = true;
        }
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

    private ReadOnlySpan<BoundingBox3D> GatherBounds(List<int> ids)
    {
        if (_buildBounds.Length < ids.Count)
            _buildBounds = new BoundingBox3D[Math.Max(ids.Count, _buildBounds.Length * 2)];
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
        _liveStatic.Clear();
        _builder.Clear();
        _staticDirty = false;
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
        _builder.Dispose();
        if (!disposing)
            return;

        _dynamic.Clear();
        _liveStatic.Clear();
        _slots = [];
        _used = 0;
        _dynamicIds.Clear();
        _staticIds.Clear();
        _buildBounds = [];
        _buildHandles = [];
    }
}
