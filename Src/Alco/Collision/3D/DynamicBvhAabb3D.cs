using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Alco
{
    /// <summary>Four-wide 3D AABB hierarchy with stable handles and writer-side spatial maintenance.</summary>
    public unsafe sealed class DynamicBvhAabb3D
    {
        /// <summary>Sentinel node handle indicating null / unallocated node.</summary>
        public const int NullNode = -1;

        private struct ListLeafCollector : IBvhAabb3DLeafVisitor
        {
            private readonly List<int> _results;

            /// <summary>Appends matches to the caller’s list.</summary>
            public ListLeafCollector(List<int> results) => _results = results;

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool OnLeaf(int payload)
            {
                _results.Add(payload);
                return true;
            }
        }

        private readonly DynamicTree<BoundingBox3D, BvhAabb3D.Node, BvhLayout3D> _tree;

        /// <summary>Gets or sets the AABB inflation margin applied around stored leaf bounds to absorb minor movement.</summary>
        public float FattenMargin { get; set; }

        /// <summary>Gets the number of active leaf items currently stored in the tree.</summary>
        public int Count => _tree.Count;

        /// <summary>Gets the allocated item handle capacity.</summary>
        public int Capacity => _tree.Payloads.Length;

        /// <summary>Gets the union bounds of all active items, or <c>default</c> when empty.</summary>
        public BoundingBox3D RootBounds => _tree.RootBounds;

        /// <summary>
        /// Initializes an empty <see cref="DynamicBvhAabb3D"/> with the specified capacity and optional AABB fatten margin.
        /// </summary>
        public DynamicBvhAabb3D(int initialCapacity = 64, float fattenMargin = 0f)
        {
            int cap = Math.Max(4, initialCapacity);
            FattenMargin = Math.Max(0f, fattenMargin);
            _tree = new(cap);
        }

        /// <summary>Removes all items while retaining allocated capacity.</summary>
        public void Clear() => _tree.Clear();

        /// <summary>
        /// Rebuilds the entire tree in balanced 30-bit Morton order over <paramref name="bounds"/> with sequential payloads <c>0..bounds.Length-1</c>,
        /// returning the created node handles in <paramref name="outHandles"/>.
        /// </summary>
        public void BulkBuild(ReadOnlySpan<BoundingBox3D> bounds, Span<int> outHandles)
        {
            _tree.BulkBuild(bounds, [], outHandles, FattenMargin);
        }

        /// <summary>
        /// Rebuilds the entire tree in balanced 30-bit Morton order over <paramref name="bounds"/> and explicit <paramref name="payloads"/>,
        /// returning the created node handles in <paramref name="outHandles"/>.
        /// </summary>
        public void BulkBuild(ReadOnlySpan<BoundingBox3D> bounds, ReadOnlySpan<int> payloads, Span<int> outHandles)
        {
            if (payloads.Length < bounds.Length)
                throw new ArgumentException("Expected a payload for every box.", nameof(payloads));
            _tree.BulkBuild(bounds, payloads, outHandles, FattenMargin);
        }

        /// <summary>Inserts a new item with the given <paramref name="bounds"/> and <paramref name="payload"/> and returns its stable node handle.</summary>
        public int Insert(in BoundingBox3D bounds, int payload) => _tree.Insert(Fatten(bounds), payload);

        /// <summary>Removes the item associated with <paramref name="nodeHandle"/> from the tree.</summary>
        public void Remove(int nodeHandle) => _tree.Remove(nodeHandle);

        /// <summary>
        /// Updates the bounds of an existing item identified by <paramref name="nodeHandle"/>, reusing the same handle.
        /// Returns <c>true</c> if the tree or stored bounds changed.
        /// </summary>
        public bool UpdateBounds(int nodeHandle, in BoundingBox3D newBounds)
        {
            int slot = _tree.Slot(nodeHandle);
            var old = _tree.Bounds(slot);
            if (FattenMargin > 0 ? ContainsBox(old, newBounds) : EqualBoxes(old, newBounds))
                return false;
            _tree.Update(nodeHandle, slot, Fatten(newBounds));
            return true;
        }

        /// <summary>Gets the stored (possibly fattened) bounds of the item at <paramref name="nodeHandle"/>.</summary>
        public BoundingBox3D GetBounds(int nodeHandle) => _tree.Bounds(_tree.Slot(nodeHandle));

        /// <summary>Gets the payload stored at <paramref name="nodeHandle"/>.</summary>
        public int GetPayload(int nodeHandle)
        {
            _tree.Slot(nodeHandle);
            return _tree.Payloads[nodeHandle];
        }

        /// <summary>Updates the payload stored at an active <paramref name="nodeHandle"/>.</summary>
        public void SetPayload(int nodeHandle, int payload)
        {
            _tree.Slot(nodeHandle);
            _tree.Payloads[nodeHandle] = payload;
        }

        /// <summary>Finds all leaf payloads whose AABB contains <paramref name="point"/>.</summary>
        public void QueryPoint(Vector3 point, List<int> results)
        {
            ListLeafCollector collector = new(results);
            VisitPoint(point, ref collector);
        }

        /// <summary>Visits all leaf payloads whose AABB contains <paramref name="point"/> without heap allocation.</summary>
        public void VisitPoint<TVisitor>(Vector3 point, ref TVisitor visitor)
            where TVisitor : IBvhAabb3DLeafVisitor, allows ref struct =>
            VisitOverlapAabb(new(point, point), ref visitor);

        /// <summary>Finds all leaf payloads whose AABB overlaps <paramref name="query"/>.</summary>
        public void OverlapAabb(in BoundingBox3D query, List<int> results)
        {
            ListLeafCollector collector = new(results);
            VisitOverlapAabb(query, ref collector);
        }

        /// <summary>Visits all leaf payloads whose AABB overlaps <paramref name="query"/> without heap allocation.</summary>
        public void VisitOverlapAabb<TVisitor>(in BoundingBox3D query, ref TVisitor visitor)
            where TVisitor : IBvhAabb3DLeafVisitor, allows ref struct
        {
            fixed (BvhAabb3D.Node* nodes = _tree.Blocks)
                BvhWalk3D.All(nodes, nodes, _tree.Root, _tree.Depth, _tree.Payloads,
                    new BvhOverlap3D(query), 0, ref visitor);
        }

        /// <summary>Finds the lowest raw ray entry fraction over the unit segment.</summary>
        public bool RayCastClosest(Vector3 origin, Vector3 displacement, out int hitPayload, out float hitT) =>
            RayCastClosest(origin, displacement, 1f, out hitPayload, out hitT);

        /// <summary>Finds the lowest raw ray entry fraction, which can be negative for inside starts.</summary>
        public bool RayCastClosest(Vector3 origin, Vector3 displacement, float maxT, out int hitPayload, out float hitT)
        {
            ClosestBoxVisitor closest = new() { Payload = -1 };
            VisitRayClosest(origin, displacement, maxT, ref closest);
            hitPayload = closest.Payload;
            hitT = closest.Entry;
            return closest.Found;
        }

        /// <summary>Tests whether the ray segment intersects any leaf.</summary>
        public bool RayCastAny(Vector3 origin, Vector3 displacement, float maxT = 1f)
        {
            AnyBoxVisitor any = default;
            VisitRayAll(origin, displacement, maxT, ref any);
            return any.Found;
        }

        /// <summary>Visits ray candidates near first with a shrinking fraction limit.</summary>
        public void VisitRayClosest<TVisitor>(Vector3 origin, Vector3 displacement, float maxT, ref TVisitor visitor)
            where TVisitor : IBvhAabb3DRayClosestVisitor, allows ref struct =>
            VisitRayClosest(origin, displacement, maxT, maxT, ref visitor);

        /// <summary>Continues a ray query with a previously established raw entry bound.</summary>
        public void VisitRayClosest<TVisitor>(Vector3 origin, Vector3 displacement, float segmentMaxT,
            float initialBestT, ref TVisitor visitor)
            where TVisitor : IBvhAabb3DRayClosestVisitor, allows ref struct =>
            VisitSweepAabbClosest(new(origin, origin), displacement, segmentMaxT, initialBestT, ref visitor);

        /// <summary>Visits ray candidates until the visitor stops.</summary>
        public void VisitRayAll<TVisitor>(Vector3 origin, Vector3 displacement, float maxT, ref TVisitor visitor)
            where TVisitor : IBvhAabb3DLeafVisitor, allows ref struct =>
            VisitSweepAabbAll(new(origin, origin), displacement, maxT, ref visitor);

        /// <summary>Visits swept boxes near first and returns the tightened raw entry bound.</summary>
        public float VisitSweepAabbClosest<TVisitor>(in BoundingBox3D startAabb, Vector3 displacement,
            float maxT, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct =>
            VisitSweepAabbClosest(startAabb, displacement, maxT, maxT, ref visitor);

        /// <summary>Continues a sweep with an existing bound, which may be negative for inside starts.</summary>
        public float VisitSweepAabbClosest<TVisitor>(in BoundingBox3D startAabb, Vector3 displacement,
            float segmentMaxT, float initialBestT, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct
        {
            if (segmentMaxT < 0)
                return initialBestT;

            float best = MathF.Min(segmentMaxT, initialBestT);
            return VisitOrdered(new(startAabb, displacement), best, ref visitor);
        }

        /// <summary>Visits every box touched during translation until the visitor stops.</summary>
        public void VisitSweepAabbAll<TVisitor>(in BoundingBox3D startAabb, Vector3 displacement,
            float maxT, ref TVisitor visitor)
            where TVisitor : IBvhAabb3DLeafVisitor, allows ref struct
        {
            fixed (BvhAabb3D.Node* nodes = _tree.Blocks)
                BvhWalk3D.All(nodes, nodes, _tree.Root, _tree.Depth, _tree.Payloads,
                    new BvhQuery3D(startAabb, displacement), maxT, ref visitor);
        }

        /// <summary>Visits candidates near a point and returns the tightened squared distance bound.</summary>
        public float VisitNearestAabb<TVisitor>(Vector3 point, float maxDistanceSquared, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct =>
            VisitNearestAabb(new BoundingBox3D(point, point), maxDistanceSquared, ref visitor);

        /// <summary>Prunes branches farther from the query box than the best squared distance.</summary>
        public float VisitNearestAabb<TVisitor>(in BoundingBox3D query, float maxDistanceSquared, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct =>
            VisitOrdered(new(query), maxDistanceSquared, ref visitor);

        private float VisitOrdered<TVisitor>(in BvhQuery3D query, float best, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct
        {
            fixed (BvhAabb3D.Node* nodes = _tree.Blocks)
                return BvhWalk3D.Ordered(nodes, nodes, _tree.Root, _tree.Depth, _tree.Payloads,
                    query, best, ref visitor);
        }

        /// <summary>Visits each unordered pair of intersecting stored boxes once. Returns false on early stop.</summary>
        public bool VisitSelfOverlapPairs<TVisitor>(ref TVisitor visitor)
            where TVisitor : IBvhPairVisitor, allows ref struct =>
            _tree.Pairs(_tree, ref visitor);

        /// <summary>Visits overlapping payloads from this tree and another tree, in that order.</summary>
        public bool VisitOverlapPairs<TVisitor>(DynamicBvhAabb3D other, ref TVisitor visitor)
            where TVisitor : IBvhPairVisitor, allows ref struct =>
            _tree.Pairs(other._tree, ref visitor);

        private BoundingBox3D Fatten(in BoundingBox3D bounds) =>
            FattenMargin > 0 ? BvhLayout3D.Fatten(bounds, FattenMargin) : bounds;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ContainsBox(in BoundingBox3D outer, in BoundingBox3D inner) =>
            outer.Min.X <= inner.Min.X && outer.Min.Y <= inner.Min.Y && outer.Min.Z <= inner.Min.Z &&
            outer.Max.X >= inner.Max.X && outer.Max.Y >= inner.Max.Y && outer.Max.Z >= inner.Max.Z;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool EqualBoxes(in BoundingBox3D a, in BoundingBox3D b) =>
            a.Min.X == b.Min.X && a.Min.Y == b.Min.Y && a.Min.Z == b.Min.Z &&
            a.Max.X == b.Max.X && a.Max.Y == b.Max.Y && a.Max.Z == b.Max.Z;
    }
}
