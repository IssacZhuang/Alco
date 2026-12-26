using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Alco
{
    /// <summary>
    /// A static 4-wide SIMD bounding volume hierarchy over 3D axis-aligned bounding boxes,
    /// built with a 30-bit Morton LBVH via <see cref="BvhAabb3DBuilder"/> and stored
    /// in exact-sized unmanaged node and leaf buffers.
    /// </summary>
    internal sealed unsafe class BvhAabb3D : IDisposable
    {
        /// <summary>Fanout of every internal node.</summary>
        public const int Width = 4;

        /// <summary>Maximum number of items packed into a single leaf block.</summary>
        public const int MaxLeafItems = 4;

        /// <summary>Sentinel child reference representing an empty slot or empty tree.</summary>
        public const int EmptyRef = int.MinValue;

        /// <summary>Sentinel payload written into unused leaf lanes.</summary>
        public const int EmptyLeafPayload = int.MinValue;

        /// <summary>
        /// A 4-wide SoA internal BVH node (112 bytes). Layout must remain identical to <see cref="Leaf"/>.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct Node
        {
            /// <summary>Minimum X coordinates of the 4 child boxes.</summary>
            public Vector128<float> LowerX;

            /// <summary>Maximum X coordinates of the 4 child boxes.</summary>
            public Vector128<float> UpperX;

            /// <summary>Minimum Y coordinates of the 4 child boxes.</summary>
            public Vector128<float> LowerY;

            /// <summary>Maximum Y coordinates of the 4 child boxes.</summary>
            public Vector128<float> UpperY;

            /// <summary>Minimum Z coordinates of the 4 child boxes.</summary>
            public Vector128<float> LowerZ;

            /// <summary>Maximum Z coordinates of the 4 child boxes.</summary>
            public Vector128<float> UpperZ;

            /// <summary>Tagged child references: non-negative for internal node index, negative for bitwise-inverted leaf index, or <see cref="EmptyRef"/>.</summary>
            public fixed int Children[4];
        }

        /// <summary>
        /// A 4-wide SoA leaf block storing up to 4 item AABBs and payloads (112 bytes). Layout must remain identical to <see cref="Node"/>.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct Leaf
        {
            /// <summary>Minimum X coordinates of the 4 leaf boxes.</summary>
            public Vector128<float> LowerX;

            /// <summary>Maximum X coordinates of the 4 leaf boxes.</summary>
            public Vector128<float> UpperX;

            /// <summary>Minimum Y coordinates of the 4 leaf boxes.</summary>
            public Vector128<float> LowerY;

            /// <summary>Maximum Y coordinates of the 4 leaf boxes.</summary>
            public Vector128<float> UpperY;

            /// <summary>Minimum Z coordinates of the 4 leaf boxes.</summary>
            public Vector128<float> LowerZ;

            /// <summary>Maximum Z coordinates of the 4 leaf boxes.</summary>
            public Vector128<float> UpperZ;

            /// <summary>Item payloads or <see cref="EmptyLeafPayload"/> for unused lanes.</summary>
            public fixed int Indices[4];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Node* LeavesAsNodes(Leaf* leaves)
        {
            Debug.Assert(sizeof(Node) == sizeof(Leaf));
            return (Node*)leaves;
        }

        private struct ListLeafCollector : IBvhLeafVisitor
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

        private Node* _nodes;
        private Leaf* _leaves;
        private int _nodeCapacity;
        private int _leafCapacity;
        private int _rootRef = EmptyRef;
        private int _nodeCount;
        private int _leafCount;
        private int _treeDepth;
        private BvhAabb3DBuilder? _defaultBuilder;
        private bool _isDisposed;

        /// <summary>Current number of internal nodes in the tree.</summary>
        public int NodeCount => _nodeCount;

        /// <summary>Current number of leaf blocks in the tree.</summary>
        public int LeafCount => _leafCount;

        /// <summary>Maximum depth of the built tree (0 when empty).</summary>
        public int TreeDepth => _treeDepth;

        /// <summary>Exact native unmanaged bytes currently allocated for internal nodes and leaf blocks.</summary>
        public long NativeMemoryBytes => (long)_nodeCapacity * sizeof(Node) + (long)_leafCapacity * sizeof(Leaf);

        /// <summary>
        /// Builds the BVH over <paramref name="bounds"/> using an internal scratch builder and 30-bit Morton codes.
        /// Not thread-safe against concurrent queries.
        /// </summary>
        public void Build(ReadOnlySpan<BoundingBox3D> bounds)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (bounds.IsEmpty)
            {
                Clear();
                return;
            }

            _defaultBuilder ??= new BvhAabb3DBuilder();
            Build(bounds, _defaultBuilder);
        }

        /// <summary>
        /// Builds the BVH over <paramref name="bounds"/> with sequential payloads <c>0..bounds.Length-1</c>
        /// using the caller-provided shared <paramref name="builder"/>.
        /// Not thread-safe against concurrent queries.
        /// </summary>
        public void Build(ReadOnlySpan<BoundingBox3D> bounds, BvhAabb3DBuilder builder)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            ArgumentNullException.ThrowIfNull(builder);
            if (bounds.IsEmpty)
            {
                Clear();
                return;
            }

            BvhAabb3DBuildResult result = builder.Build(bounds, out ReadOnlySpan<Node> builtNodes, out ReadOnlySpan<Leaf> builtLeaves);
            CommitBuild(result, builtNodes, builtLeaves);
        }

        /// <summary>
        /// Builds the BVH over <paramref name="bounds"/> and explicit <paramref name="payloads"/>
        /// using the caller-provided shared <paramref name="builder"/>.
        /// Not thread-safe against concurrent queries.
        /// </summary>
        public void Build(ReadOnlySpan<BoundingBox3D> bounds, ReadOnlySpan<int> payloads, BvhAabb3DBuilder builder)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            ArgumentNullException.ThrowIfNull(builder);
            if (bounds.IsEmpty)
            {
                Clear();
                return;
            }

            BvhAabb3DBuildResult result = builder.Build(bounds, payloads, out ReadOnlySpan<Node> builtNodes, out ReadOnlySpan<Leaf> builtLeaves);
            CommitBuild(result, builtNodes, builtLeaves);
        }

        /// <summary>
        /// Releases native node and leaf buffers and resets the tree to empty.
        /// </summary>
        public void Clear()
        {
            if (_nodes != null)
            {
                MemoryUtility.Free(_nodes);
                _nodes = null;
                _nodeCapacity = 0;
            }
            if (_leaves != null)
            {
                MemoryUtility.Free(_leaves);
                _leaves = null;
                _leafCapacity = 0;
            }

            _rootRef = EmptyRef;
            _nodeCount = 0;
            _leafCount = 0;
            _treeDepth = 0;
        }

        private void CommitBuild(BvhAabb3DBuildResult result, ReadOnlySpan<Node> builtNodes, ReadOnlySpan<Leaf> builtLeaves)
        {
            int nodeCount = result.NodeCount;
            int leafCount = result.LeafCount;

            if (_nodeCapacity != nodeCount)
            {
                if (_nodes != null)
                {
                    MemoryUtility.Free(_nodes);
                    _nodes = null;
                }
                _nodeCapacity = nodeCount;
                if (nodeCount > 0)
                {
                    _nodes = MemoryUtility.Alloc<Node>(nodeCount);
                }
            }

            if (_leafCapacity != leafCount)
            {
                if (_leaves != null)
                {
                    MemoryUtility.Free(_leaves);
                    _leaves = null;
                }
                _leafCapacity = leafCount;
                if (leafCount > 0)
                {
                    _leaves = MemoryUtility.Alloc<Leaf>(leafCount);
                }
            }

            if (nodeCount > 0)
            {
                builtNodes.CopyTo(new Span<Node>(_nodes, nodeCount));
            }
            if (leafCount > 0)
            {
                builtLeaves.CopyTo(new Span<Leaf>(_leaves, leafCount));
            }

            _rootRef = result.RootRef;
            _nodeCount = nodeCount;
            _leafCount = leafCount;
            _treeDepth = result.TreeDepth;
        }

        // ════════════════════════════════════════════════════════════
        //  Queries (thread-safe for concurrent reads after Build)
        // ════════════════════════════════════════════════════════════

        /// <summary>Finds the lowest raw ray entry fraction over the unit segment.</summary>
        public bool TryRayCastClosest(Vector3 origin, Vector3 displacement, out int hitIndex, out float hitT) =>
            TryRayCastClosest(origin, displacement, 1f, out hitIndex, out hitT);

        /// <summary>Finds the lowest raw ray entry fraction, which can be negative for inside starts.</summary>
        public bool TryRayCastClosest(Vector3 origin, Vector3 displacement, float maxT, out int hitIndex, out float hitT)
        {
            ClosestBoxVisitor closest = new() { Payload = -1 };
            VisitRayClosest(origin, displacement, maxT, ref closest);
            hitIndex = closest.Payload;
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
            where TVisitor : IBvhBoundVisitor, allows ref struct =>
            VisitRayClosest(origin, displacement, maxT, maxT, ref visitor);

        /// <summary>Continues a ray query with a previously established raw entry bound.</summary>
        public void VisitRayClosest<TVisitor>(Vector3 origin, Vector3 displacement, float segmentMaxT,
            float initialBestT, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct =>
            VisitSweepAabbClosest(new(origin, origin), displacement, segmentMaxT, initialBestT, ref visitor);

        /// <summary>Visits ray candidates until the visitor stops.</summary>
        public void VisitRayAll<TVisitor>(Vector3 origin, Vector3 displacement, float maxT, ref TVisitor visitor)
            where TVisitor : IBvhLeafVisitor, allows ref struct =>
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
            if (!(segmentMaxT >= 0))
                return initialBestT;

            float best = MathF.Min(segmentMaxT, initialBestT);
            return VisitOrdered(new(startAabb, displacement), best, ref visitor);
        }

        /// <summary>Visits every box touched during translation until the visitor stops.</summary>
        public void VisitSweepAabbAll<TVisitor>(in BoundingBox3D startAabb, Vector3 displacement,
            float maxT, ref TVisitor visitor)
            where TVisitor : IBvhLeafVisitor, allows ref struct
        {
            BvhWalk3D.All(_nodes, LeavesAsNodes(_leaves), _rootRef, _treeDepth, null,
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

        /// <summary>
        /// Finds all leaf items whose AABB overlaps <paramref name="query"/> and appends their payloads to <paramref name="results"/>.
        /// Thread-safe for concurrent reads after building.
        /// </summary>
        public void OverlapAabb(in BoundingBox3D query, List<int> results)
        {
            ListLeafCollector collector = new(results);
            VisitOverlapAabb(query, ref collector);
        }

        /// <summary>
        /// Visits all leaf payloads whose AABB overlaps <paramref name="query"/> without heap allocation.
        /// Thread-safe for concurrent reads after building.
        /// </summary>
        public void VisitOverlapAabb<TVisitor>(in BoundingBox3D query, ref TVisitor visitor)
            where TVisitor : IBvhLeafVisitor, allows ref struct
        {
            BvhWalk3D.All(_nodes, LeavesAsNodes(_leaves), _rootRef, _treeDepth, null,
                new BvhOverlap3D(query), 0, ref visitor);
        }

        /// <summary>
        /// Finds all leaf items whose AABB contains <paramref name="point"/> and appends their payloads to <paramref name="results"/>.
        /// Thread-safe for concurrent reads after building.
        /// </summary>
        public void QueryPoint(Vector3 point, List<int> results)
        {
            ListLeafCollector collector = new(results);
            VisitPoint(point, ref collector);
        }

        /// <summary>
        /// Visits all leaf payloads whose AABB contains <paramref name="point"/> without heap allocation.
        /// Thread-safe for concurrent reads after building.
        /// </summary>
        public void VisitPoint<TVisitor>(Vector3 point, ref TVisitor visitor)
            where TVisitor : IBvhLeafVisitor, allows ref struct =>
            VisitOverlapAabb(new(point, point), ref visitor);

        private float VisitOrdered<TVisitor>(in BvhQuery3D query, float best, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct
        {
            return BvhWalk3D.Ordered(_nodes, LeavesAsNodes(_leaves), _rootRef, _treeDepth, null,
                query, best, ref visitor);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_isDisposed)
            {
                return;
            }

            Clear();
            _defaultBuilder?.Dispose();
            _defaultBuilder = null;
            _isDisposed = true;
        }
    }
}
