using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Alco
{
    /// <summary>
    /// Flat 4-wide SIMD AABB list storing items in contiguous 80-byte <see cref="BvhAabb2D.Leaf"/> blocks
    /// without internal nodes or Morton sorting. Designed for tiny buckets or sparse chunks where linear
    /// SIMD scanning beats full tree construction in both build speed and memory footprint.
    /// </summary>
    public sealed unsafe class FlatSimdBucket2D : IDisposable
    {
        private const int Width = BvhAabb2D.Width;
        private static readonly BoundingBox2D EmptyBox = new(new Vector2(float.MaxValue), new Vector2(float.MinValue));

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

        private BvhAabb2D.Leaf* _blocks;
        private int _blockCapacity;
        private int _blockCount;
        private int _itemCount;
        private bool _isDisposed;

        /// <summary>Number of items stored in the bucket.</summary>
        public int Count => _itemCount;

        /// <summary>Number of 4-lane SIMD blocks currently populated.</summary>
        public int BlockCount => _blockCount;

        /// <summary>Exact native unmanaged bytes currently allocated for blocks.</summary>
        public long NativeMemoryBytes => (long)_blockCapacity * sizeof(BvhAabb2D.Leaf);

        /// <summary>
        /// Rebuilds the flat SIMD bucket over <paramref name="bounds"/> with sequential payloads <c>0..bounds.Length-1</c>.
        /// </summary>
        public void Build(ReadOnlySpan<BoundingBox2D> bounds)
        {
            BuildCore(bounds, ReadOnlySpan<int>.Empty, hasExplicitPayloads: false);
        }

        /// <summary>
        /// Rebuilds the flat SIMD bucket over <paramref name="bounds"/> and explicit integer <paramref name="payloads"/>.
        /// </summary>
        public void Build(ReadOnlySpan<BoundingBox2D> bounds, ReadOnlySpan<int> payloads)
        {
            if (payloads.Length < bounds.Length)
            {
                throw new ArgumentException("Payloads span length must be at least bounds span length.", nameof(payloads));
            }
            BuildCore(bounds, payloads, hasExplicitPayloads: true);
        }

        /// <summary>
        /// Frees unmanaged block storage and resets the bucket to empty.
        /// </summary>
        public void Clear()
        {
            if (_blocks != null)
            {
                MemoryUtility.Free(_blocks);
                _blocks = null;
                _blockCapacity = 0;
            }
            _blockCount = 0;
            _itemCount = 0;
        }

        private void BuildCore(ReadOnlySpan<BoundingBox2D> bounds, ReadOnlySpan<int> payloads, bool hasExplicitPayloads)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            int n = bounds.Length;
            if (n == 0)
            {
                Clear();
                return;
            }

            int blockCount = (n + (Width - 1)) / Width;
            if (_blockCapacity != blockCount)
            {
                if (_blocks != null)
                {
                    MemoryUtility.Free(_blocks);
                    _blocks = null;
                }
                _blockCapacity = blockCount;
                _blocks = MemoryUtility.Alloc<BvhAabb2D.Leaf>(blockCount);
            }

            for (int b = 0; b < blockCount; b++)
            {
                int i0 = b * Width;
                int i1 = i0 + 1;
                int i2 = i0 + 2;
                int i3 = i0 + 3;

                BoundingBox2D b0 = bounds[i0];
                BoundingBox2D b1 = i1 < n ? bounds[i1] : EmptyBox;
                BoundingBox2D b2 = i2 < n ? bounds[i2] : EmptyBox;
                BoundingBox2D b3 = i3 < n ? bounds[i3] : EmptyBox;

                int p0 = hasExplicitPayloads ? ValidatePayload(payloads[i0]) : i0;
                int p1 = i1 < n ? (hasExplicitPayloads ? ValidatePayload(payloads[i1]) : i1) : BvhAabb2D.EmptyLeafPayload;
                int p2 = i2 < n ? (hasExplicitPayloads ? ValidatePayload(payloads[i2]) : i2) : BvhAabb2D.EmptyLeafPayload;
                int p3 = i3 < n ? (hasExplicitPayloads ? ValidatePayload(payloads[i3]) : i3) : BvhAabb2D.EmptyLeafPayload;

                BvhAabb2D.Leaf* block = _blocks + b;
                block->LowerX = Vector128.Create(b0.Min.X, b1.Min.X, b2.Min.X, b3.Min.X);
                block->UpperX = Vector128.Create(b0.Max.X, b1.Max.X, b2.Max.X, b3.Max.X);
                block->LowerY = Vector128.Create(b0.Min.Y, b1.Min.Y, b2.Min.Y, b3.Min.Y);
                block->UpperY = Vector128.Create(b0.Max.Y, b1.Max.Y, b2.Max.Y, b3.Max.Y);
                block->Indices[0] = p0;
                block->Indices[1] = p1;
                block->Indices[2] = p2;
                block->Indices[3] = p3;
            }

            _blockCount = blockCount;
            _itemCount = n;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ValidatePayload(int payload)
        {
            if (payload == BvhAabb2D.EmptyLeafPayload)
            {
                throw new ArgumentException("Payload cannot equal BvhAabb2D.EmptyLeafPayload.", nameof(payload));
            }
            return payload;
        }

        /// <summary>Finds all payloads whose AABB contains <paramref name="point"/>.</summary>
        public void QueryPoint(Vector2 point, List<int> results)
        {
            ListLeafCollector collector = new(results);
            VisitPoint(point, ref collector);
        }

        /// <summary>Visits all payloads whose AABB contains <paramref name="point"/> without heap allocation.</summary>
        public void VisitPoint<TVisitor>(Vector2 point, ref TVisitor visitor)
            where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct
        {
            if (_blockCount == 0)
            {
                return;
            }

            Vector128<float> px = Vector128.Create(point.X);
            Vector128<float> py = Vector128.Create(point.Y);
            BvhAabb2D.Leaf* blocks = _blocks;

            for (int b = 0; b < _blockCount; b++)
            {
                BvhAabb2D.Leaf* block = blocks + b;
                Vector128<float> valid = Vector128.BitwiseAnd(
                    Vector128.GreaterThanOrEqual(block->UpperX, px),
                    Vector128.LessThanOrEqual(block->LowerX, px));
                valid = Vector128.BitwiseAnd(valid, Vector128.BitwiseAnd(
                    Vector128.GreaterThanOrEqual(block->UpperY, py),
                    Vector128.LessThanOrEqual(block->LowerY, py)));
                int mask = (int)valid.ExtractMostSignificantBits();
                for (int i = 0; i < Width; i++)
                {
                    if ((mask & (1 << i)) != 0)
                    {
                        int payload = block->Indices[i];
                        if (payload != BvhAabb2D.EmptyLeafPayload && !visitor.OnLeaf(payload))
                        {
                            return;
                        }
                    }
                }
            }
        }

        /// <summary>Finds all payloads whose AABB overlaps <paramref name="query"/>.</summary>
        public void OverlapAabb(in BoundingBox2D query, List<int> results)
        {
            ListLeafCollector collector = new(results);
            VisitOverlapAabb(query, ref collector);
        }

        /// <summary>Visits all payloads whose AABB overlaps <paramref name="query"/> without heap allocation.</summary>
        public void VisitOverlapAabb<TVisitor>(in BoundingBox2D query, ref TVisitor visitor)
            where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct
        {
            if (_blockCount == 0)
            {
                return;
            }

            Vector128<float> qMinX = Vector128.Create(query.Min.X);
            Vector128<float> qMinY = Vector128.Create(query.Min.Y);
            Vector128<float> qMaxX = Vector128.Create(query.Max.X);
            Vector128<float> qMaxY = Vector128.Create(query.Max.Y);
            BvhAabb2D.Leaf* blocks = _blocks;

            for (int b = 0; b < _blockCount; b++)
            {
                BvhAabb2D.Leaf* block = blocks + b;
                Vector128<float> valid = Vector128.BitwiseAnd(
                    Vector128.GreaterThanOrEqual(block->UpperX, qMinX),
                    Vector128.LessThanOrEqual(block->LowerX, qMaxX));
                valid = Vector128.BitwiseAnd(valid, Vector128.BitwiseAnd(
                    Vector128.GreaterThanOrEqual(block->UpperY, qMinY),
                    Vector128.LessThanOrEqual(block->LowerY, qMaxY)));
                int mask = (int)valid.ExtractMostSignificantBits();
                for (int i = 0; i < Width; i++)
                {
                    if ((mask & (1 << i)) != 0)
                    {
                        int payload = block->Indices[i];
                        if (payload != BvhAabb2D.EmptyLeafPayload && !visitor.OnLeaf(payload))
                        {
                            return;
                        }
                    }
                }
            }
        }

        /// <summary>Finds the lowest raw ray entry fraction over the unit segment.</summary>
        public bool RayCastClosest(Vector2 origin, Vector2 displacement, out int hitIndex, out float hitT) =>
            RayCastClosest(origin, displacement, 1f, out hitIndex, out hitT);

        /// <summary>Finds the lowest raw ray entry fraction, which can be negative for inside starts.</summary>
        public bool RayCastClosest(Vector2 origin, Vector2 displacement, float maxT, out int hitIndex, out float hitT)
        {
            ClosestBoxVisitor closest = new() { Payload = -1 };
            VisitRayClosest(origin, displacement, maxT, ref closest);
            hitIndex = closest.Payload;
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
            return VisitOrdered(new(startAabb, displacement), best, ref visitor);
        }

        /// <summary>Visits every box touched during translation until the visitor stops.</summary>
        public void VisitSweepAabbAll<TVisitor>(in BoundingBox2D startAabb, Vector2 displacement,
            float maxT, ref TVisitor visitor)
            where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct
        {
            if (maxT < 0)
                return;
            var query = new BvhQuery2D(startAabb, displacement);
            for (int i = 0; i < _blockCount; i++)
            {
                var block = _blocks + i;
                uint mask = query.Measure(block->LowerX, block->UpperX, block->LowerY, block->UpperY, maxT, out _);
                while (mask != 0)
                {
                    int payload = block->Indices[BitOperations.TrailingZeroCount(mask)];
                    mask &= mask - 1;
                    if (payload != BvhAabb2D.EmptyLeafPayload && !visitor.OnLeaf(payload))
                        return;
                }
            }
        }

        /// <summary>Visits candidates near a point and returns the tightened squared distance bound.</summary>
        public float VisitNearestAabb<TVisitor>(Vector2 point, float maxDistanceSquared, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct =>
            VisitNearestAabb(new BoundingBox2D(point, point), maxDistanceSquared, ref visitor);

        /// <summary>Prunes branches farther from the query box than the best squared distance.</summary>
        public float VisitNearestAabb<TVisitor>(in BoundingBox2D query, float maxDistanceSquared, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct =>
            VisitOrdered(new(query), maxDistanceSquared, ref visitor);

        private float VisitOrdered<TVisitor>(in BvhQuery2D query, float best, ref TVisitor visitor)
            where TVisitor : IBvhBoundVisitor, allows ref struct
        {
            // Sort a default-sized bucket together. Larger buckets use bounded batches.
            const int blocksPerBatch = 4;
            Span<BvhCandidate> stack = stackalloc BvhCandidate[Width * blocksPerBatch];
            for (int b = 0; b < _blockCount && best != float.NegativeInfinity;)
            {
                int end = Math.Min(b + blocksPerBatch, _blockCount);
                int count = 0;
                for (; b < end; b++)
                {
                    var block = _blocks + b;
                    uint mask = query.Measure(block->LowerX, block->UpperX, block->LowerY, block->UpperY,
                        best, out var bounds);
                    count = BvhCandidate.Push(stack, count, block->Indices, bounds, mask, sortedPrefix: count);
                }
                best = BvhCandidate.Visit(stack, 0, count, best, ref visitor);
            }
            return best;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_isDisposed)
            {
                return;
            }

            Clear();
            _isDisposed = true;
        }
    }
}
