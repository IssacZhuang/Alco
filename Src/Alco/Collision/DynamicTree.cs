using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Alco;

/// <summary>Dimension-specific operations on a four-lane BVH block.</summary>
internal interface IBvhLayout<TBox, TBlock>
{
    /// <summary>Creates a block with four inactive lanes.</summary>
    static abstract TBlock Empty { get; }
    /// <summary>Expands the box by the given margin.</summary>
    static abstract TBox Fatten(in TBox box, float margin);
    /// <summary>Reads the bounds of one lane.</summary>
    static abstract TBox Read(in TBlock block, int lane);
    /// <summary>Reads a child reference or item handle.</summary>
    static abstract int Child(in TBlock block, int lane);
    /// <summary>Stores a child and its bounds.</summary>
    static abstract void Write(ref TBlock block, int lane, in TBox bounds, int child);
    /// <summary>Marks a lane inactive.</summary>
    static abstract void Clear(ref TBlock block, int lane);
    /// <summary>Reduces a block to its combined bounds.</summary>
    static abstract TBox Union(in TBlock block);
    /// <summary>Returns the enclosing box.</summary>
    static abstract TBox Merge(in TBox a, in TBox b);
    /// <summary>Tests exact equality of both endpoints.</summary>
    static abstract bool Equal(in TBox a, in TBox b);
    /// <summary>Estimates traversal cost for spatial insertion.</summary>
    static abstract float Cost(in TBox box);
    /// <summary>Returns a spatial key relative to the scene.</summary>
    static abstract uint Morton(in TBox box, in TBox scene);
    /// <summary>Returns the bit mask of intersecting lanes.</summary>
    static abstract uint Overlap(in TBlock block, in TBox box);
}

/// <summary>Mutable four-way hierarchy with stable item handles and writer-only maintenance.</summary>
internal sealed class DynamicTree<TBox, TBlock, TLayout>(int capacity)
    where TBox : unmanaged
    where TBlock : unmanaged
    where TLayout : struct, IBvhLayout<TBox, TBlock>
{
    private const int Empty = int.MinValue;
    private struct Links
    {
        /// <summary>Parent lane, or the next free block when unused.</summary>
        public int ParentSlot;
        /// <summary>Number of contiguous active lanes.</summary>
        public int Count;
    }

    // References use the compiled BVH convention (~index for leaf blocks).
    // A slot encodes block * 4 + lane. Negative locations form the handle free list.
    private TBlock[] _blocks = new TBlock[Math.Max(4, capacity / 2)];
    private Links[] _links = new Links[Math.Max(4, capacity / 2)];
    private int[] _locations = new int[capacity];
    private int[] _payloads = new int[capacity];
    private int _used, _blocksUsed, _changes;
    private int _free = int.MaxValue;
    private int _freeBlock = -1;
    private ulong[] _keys = new ulong[2 * capacity];
    // Rebuild input doubles as the reference position for detecting cumulative drift.
    private TBox[] _anchors = new TBox[capacity];

    /// <summary>Gets the live blocks for traversal.</summary>
    public TBlock[] Blocks => _blocks;
    /// <summary>Maps leaf handles to application payloads.</summary>
    public int[] Payloads => _payloads;
    /// <summary>Gets the tagged root reference.</summary>
    public int Root { get; private set; } = Empty;
    /// <summary>Gets an upper bound on the traversal depth.</summary>
    public int Depth { get; private set; }
    /// <summary>Gets the number of live handles.</summary>
    public int Count { get; private set; }
    /// <summary>Gets the union of all stored bounds.</summary>
    public TBox RootBounds => Root == Empty ? default : TLayout.Union(_blocks[Index(Root)]);

    private static int Index(int id) => id < 0 ? ~id : id;

    /// <summary>Discards all entries while retaining storage.</summary>
    public void Clear()
    {
        Root = Empty;
        Depth = Count = _used = _blocksUsed = _changes = 0;
        _free = int.MaxValue;
        _freeBlock = -1;
    }

    private void EnsureCapacity(int count)
    {
        if (_locations.Length >= count)
            return;
        int size = Math.Max(count, 2 * _locations.Length);
        Array.Resize(ref _locations, size);
        Array.Resize(ref _payloads, size);
        Array.Resize(ref _anchors, size);
        _keys = new ulong[2 * size];
    }

    private int Allocate(bool leaf)
    {
        int i = _freeBlock;
        if (i >= 0)
            _freeBlock = _links[i].ParentSlot;
        else
        {
            i = _blocksUsed++;
            if (i == _blocks.Length)
            {
                Array.Resize(ref _links, 2 * i);
                Array.Resize(ref _blocks, 2 * i);
            }
        }
        _blocks[i] = TLayout.Empty;
        _links[i] = new() { ParentSlot = -1 };
        return leaf ? ~i : i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Append(int id, int child, in TBox bounds)
    {
        int i = Index(id);
        int lane = _links[i].Count++;
        TLayout.Write(ref _blocks[i], lane, bounds, child);
        if (id < 0)
            _locations[child] = i * 4 + lane;
        else
            _links[Index(child)].ParentSlot = i * 4 + lane;
    }

    /// <summary>Checks a live handle and returns its packed slot.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Slot(int nodeHandle)
    {
        if ((uint)nodeHandle >= (uint)_used || _locations[nodeHandle] < 0)
            throw new ArgumentOutOfRangeException(nameof(nodeHandle));
        return _locations[nodeHandle];
    }

    /// <summary>Gets the stored bounds of a validated slot.</summary>
    public TBox Bounds(int slot) => TLayout.Read(_blocks[slot >> 2], slot & 3);

    /// <summary>Inserts one box and returns a stable handle.</summary>
    public int Insert(in TBox bounds, int payload)
    {
        int handle = _free;
        if (handle == int.MaxValue)
        {
            EnsureCapacity(_used + 1);
            handle = _used++;
        }
        else
            _free = ~_locations[handle];
        _payloads[handle] = payload;
        Count++;
        InsertLeaf(handle, bounds);
        Maintain();
        return handle;
    }

    private void InsertLeaf(int handle, in TBox bounds)
    {
        _anchors[handle] = bounds;
        if (Root == Empty)
        {
            Root = Allocate(true);
            Depth = 1;
        }

        int id = Root;
        while (id >= 0)
        {
            ref readonly var node = ref _blocks[id];
            float best = float.PositiveInfinity;
            int selected = 0;
            for (int j = 0; j < _links[id].Count; j++)
            {
                var child = TLayout.Read(node, j);
                float cost = TLayout.Cost(TLayout.Merge(child, bounds)) - TLayout.Cost(child);
                if (cost < best)
                {
                    selected = j;
                    best = cost;
                }
            }
            id = TLayout.Child(node, selected);
        }
        InsertChild(id, handle, bounds);
    }

    // Split overflowing blocks 2:3. Only splits propagate up the path.
    private void InsertChild(int id, int child, in TBox bounds)
    {
        int i = Index(id);
        if (_links[i].Count < 4)
        {
            Append(id, child, bounds);
            Refit(i);
            return;
        }

        int sibling = Allocate(id < 0);
        SplitBlock(id, sibling, child, bounds);
        var a = TLayout.Union(_blocks[i]);
        var b = TLayout.Union(_blocks[Index(sibling)]);
        int parent = _links[i].ParentSlot;
        if (parent < 0)
        {
            Root = Allocate(false);
            Depth++;
            Append(Root, id, a);
            Append(Root, sibling, b);
            return;
        }

        TLayout.Write(ref _blocks[parent >> 2], parent & 3, a, id);
        InsertChild(parent >> 2, sibling, b);
    }

    private void SplitBlock(int id, int sibling, int child, in TBox bounds)
    {
        var old = _blocks[Index(id)];
        // Test all ten pairings. Keeping the new child in the smaller half
        // unconditionally can make both halves span most of a large subtree.
        Span<TBox> boxes = stackalloc TBox[5];
        for (int j = 0; j < 4; j++)
            boxes[j] = TLayout.Read(old, j);
        boxes[4] = bounds;
        int first = 0, second = 4;
        float best = float.PositiveInfinity;
        for (int x = 0; x < 4; x++)
        for (int y = x + 1; y < 5; y++)
        {
            // Three remaining lanes form the other block.
            int rest = 0b11111 ^ (1 << x) ^ (1 << y);
            var other = boxes[BitOperations.TrailingZeroCount(rest)];
            rest &= rest - 1;
            other = TLayout.Merge(other, boxes[BitOperations.TrailingZeroCount(rest)]);
            other = TLayout.Merge(other, boxes[BitOperations.Log2((uint)rest)]);
            float cost = TLayout.Cost(TLayout.Merge(boxes[x], boxes[y])) + TLayout.Cost(other);
            if (cost < best)
            {
                first = x;
                second = y;
                best = cost;
            }
        }
        Append(sibling, TLayout.Child(old, first), boxes[first]);
        if (second == 4)
            Append(sibling, child, bounds);
        else
        {
            Append(sibling, TLayout.Child(old, second), boxes[second]);
            RemoveLane(id, second);
        }
        RemoveLane(id, first);
        if (second != 4)
            Append(id, child, bounds);
    }

    private void RemoveLane(int id, int lane)
    {
        int i = Index(id);
        int last = --_links[i].Count;
        ref var block = ref _blocks[i];
        if (last != lane)
        {
            int child = TLayout.Child(block, last);
            TLayout.Write(ref block, lane, TLayout.Read(block, last), child);
            if (id < 0)
                _locations[child] = i * 4 + lane;
            else
                _links[Index(child)].ParentSlot = i * 4 + lane;
        }
        TLayout.Clear(ref block, last);
    }

    /// <summary>Removes a live handle and releases empty blocks.</summary>
    public void Remove(int handle)
    {
        Detach(Slot(handle));
        _locations[handle] = ~_free;
        _free = handle;
        if (--Count == 0)
            Clear();
        else
            Maintain();
    }

    private void Detach(int slot)
    {
        bool leaf = true;
        while (slot >= 0)
        {
            int i = slot >> 2;
            RemoveLane(leaf ? ~i : i, slot & 3);
            if (_links[i].Count > 0)
            {
                Refit(i);
                return;
            }
            slot = _links[i].ParentSlot;
            _links[i].ParentSlot = _freeBlock;
            _freeBlock = i;
            leaf = false;
        }
        Root = Empty;
    }

    /// <summary>Refits local moves and spatially reinserts distant moves.</summary>
    public void Update(int handle, int slot, in TBox bounds)
    {
        int i = slot >> 2;
        if (_links[i].ParentSlot >= 0)
        {
            ref readonly var old = ref _anchors[handle];
            if (TLayout.Cost(TLayout.Merge(old, bounds)) > 2 * TLayout.Cost(old))
            {
                Detach(slot);
                InsertLeaf(handle, bounds);
                Maintain();
                return;
            }
        }
        TLayout.Write(ref _blocks[i], slot & 3, bounds, handle);
        Refit(i);
    }

    private void Refit(int i)
    {
        while (_links[i].ParentSlot >= 0)
        {
            int slot = _links[i].ParentSlot;
            var union = TLayout.Union(_blocks[i]);
            if (TLayout.Equal(union, Bounds(slot)))
                return;
            i = slot >> 2;
            int lane = slot & 3;
            ref var parent = ref _blocks[i];
            TLayout.Write(ref parent, lane, union, TLayout.Child(parent, lane));
        }
    }

    private void Maintain()
    {
        // Repair insertion-order bias on the writer. Local refits never pay this cost.
        if (++_changes < Math.Max(32, Count / 4))
            return;
        int n = 0;
        for (int h = 0; h < _used; h++)
        {
            if (_locations[h] < 0)
                continue;
            _anchors[h] = Bounds(_locations[h]);
            _keys[n++] = (uint)h;
        }
        Build();
    }

    /// <summary>Builds the hierarchy from a dense input, replacing all handles.</summary>
    public void BulkBuild(ReadOnlySpan<TBox> bounds, ReadOnlySpan<int> payloads, Span<int> handles, float margin)
    {
        if (!handles.IsEmpty && handles.Length < bounds.Length)
            throw new ArgumentException("Expected space for every handle.", nameof(handles));
        Clear();
        if (bounds.IsEmpty)
            return;
        EnsureCapacity(bounds.Length);
        Count = _used = bounds.Length;

        for (int i = 0; i < Count; i++)
        {
            _anchors[i] = margin > 0 ? TLayout.Fatten(bounds[i], margin) : bounds[i];
            _keys[i] = (uint)i;
            _payloads[i] = payloads.IsEmpty ? i : payloads[i];
        }
        Build();
        if (!handles.IsEmpty)
            for (int i = 0; i < Count; i++)
                handles[i] = i;
    }

    private void Build()
    {
        var scene = _anchors[(int)_keys[0]];
        for (int i = 1; i < Count; i++)
            scene = TLayout.Merge(scene, _anchors[(int)_keys[i]]);
        for (int i = 0; i < Count; i++)
        {
            int h = (int)_keys[i];
            _keys[i] |= (ulong)TLayout.Morton(_anchors[h], scene) << 32;
        }

        _blocksUsed = Depth = _changes = 0;
        _freeBlock = -1;
        unsafe
        {
            fixed (ulong* keys = _keys)
            {
                var sorted = BvhMorton.Sort(keys, keys + Count, Count, 3);
                Root = BuildRange(new ReadOnlySpan<ulong>(sorted, Count), 1, out _);
            }
        }
    }

    private int BuildRange(ReadOnlySpan<ulong> keys, int depth, out TBox bounds)
    {
        int id = Allocate(keys.Length <= 4);
        if (id < 0)
        {
            Depth = Math.Max(Depth, depth);
            foreach (ulong key in keys)
                Append(id, (int)key, _anchors[(int)key]);
        }
        else
        {
            int split = Split(keys);
            AddRange(id, keys[..split], depth);
            AddRange(id, keys[split..], depth);
        }
        bounds = TLayout.Union(_blocks[Index(id)]);
        return id;
    }

    private void AddRange(int parent, ReadOnlySpan<ulong> keys, int depth)
    {
        if (keys.Length > 4)
        {
            int split = Split(keys);
            int first = BuildRange(keys[..split], depth + 1, out var left);
            Append(parent, first, left);
            keys = keys[split..];
        }
        int child = BuildRange(keys, depth + 1, out var right);
        Append(parent, child, right);
    }

    private static int Split(ReadOnlySpan<ulong> keys)
    {
        uint diff = (uint)((keys[0] ^ keys[^1]) >> 32);
        if (diff == 0)
            return keys.Length / 2;
        ulong bit = 1UL << (32 + BitOperations.Log2(diff));
        int lo = 1, hi = keys.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if ((keys[mid] & bit) == 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    /// <summary>Visits unique self pairs or the Cartesian product of two distinct trees.</summary>
    public bool Pairs<TVisitor>(DynamicTree<TBox, TBlock, TLayout> other, ref TVisitor visitor)
        where TVisitor : IBvhPairVisitor, allows ref struct =>
        Root == Empty || other.Root == Empty || Cross(Root, other, other.Root, ReferenceEquals(this, other), ref visitor);

    private bool Cross<TVisitor>(int a, DynamicTree<TBox, TBlock, TLayout> other, int b, bool same, ref TVisitor visitor)
        where TVisitor : IBvhPairVisitor, allows ref struct
    {
        ref readonly var left = ref _blocks[Index(a)];
        ref readonly var right = ref other._blocks[Index(b)];
        for (int i = 0; i < _links[Index(a)].Count; i++)
        {
            int x = TLayout.Child(left, i);
            var bounds = TLayout.Read(left, i);
            uint mask = TLayout.Overlap(right, bounds) & ((1u << other._links[Index(b)].Count) - 1);
            if (same)
                mask &= 0xfu << (a < 0 ? i + 1 : i);
            while (mask != 0)
            {
                int j = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                int y = TLayout.Child(right, j);
                if (a < 0 && b < 0)
                {
                    if (!visitor.OnPair(_payloads[x], other._payloads[y]))
                        return false;
                }
                else if (a < 0)
                {
                    if (!other.Against(y, bounds, _payloads[x], false, ref visitor))
                        return false;
                }
                else if (b < 0)
                {
                    if (!Against(x, TLayout.Read(right, j), other._payloads[y], true, ref visitor))
                        return false;
                }
                else if (!Cross(x, other, y, same && i == j, ref visitor))
                    return false;
            }
        }
        return true;
    }

    private bool Against<TVisitor>(int id, in TBox box, int payload, bool reverse, ref TVisitor visitor)
        where TVisitor : IBvhPairVisitor, allows ref struct
    {
        ref readonly var block = ref _blocks[Index(id)];
        uint mask = TLayout.Overlap(block, box) & ((1u << _links[Index(id)].Count) - 1);
        while (mask != 0)
        {
            int child = TLayout.Child(block, BitOperations.TrailingZeroCount(mask));
            mask &= mask - 1;
            if (id >= 0)
            {
                if (!Against(child, box, payload, reverse, ref visitor))
                    return false;
            }
            else if (!(reverse ? visitor.OnPair(_payloads[child], payload) : visitor.OnPair(payload, _payloads[child])))
                return false;
        }
        return true;
    }
}
