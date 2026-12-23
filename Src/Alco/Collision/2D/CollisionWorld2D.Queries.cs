using System;
using System.Numerics;

namespace Alco;

public sealed partial class CollisionWorld2D
{
    private interface IQuery<THit>
    {
        bool TryHit(in Slot slot, float limit, out THit hit, out float bound);
    }

    private readonly struct OverlapQuery(in ColliderShape2D shape) : IQuery<OverlapHit2D>
    {
        private readonly ColliderShape2D _shape = shape;

        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out OverlapHit2D hit, out float bound)
        {
            bound = limit;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex);
            return Collision2D.TestOverlap(_shape, slot.Shape);
        }
    }

    private readonly struct BoundsQuery(BoundingBox2D bounds) : IQuery<OverlapHit2D>
    {
        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out OverlapHit2D hit, out float bound)
        {
            bound = limit;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex);
            return bounds.Intersects(slot.Shape.GetBoundingBox());
        }
    }

    private readonly struct PointQuery(Vector2 point) : IQuery<OverlapHit2D>
    {
        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out OverlapHit2D hit, out float bound)
        {
            bound = limit;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex);
            return Collision2D.TestOverlap(point, slot.Shape);
        }
    }

    private readonly struct ContactQuery(in ColliderShape2D shape) : IQuery<ContactHit2D>
    {
        private readonly ColliderShape2D _shape = shape;

        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out ContactHit2D hit, out float bound)
        {
            bound = limit;
            hit = default;
            if (!Collision2D.TryComputeManifold(_shape, slot.Shape, out var manifold))
                return false;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex, manifold);
            return true;
        }
    }

    private readonly struct SweepQuery(in ColliderShape2D shape, Vector2 displacement) : IQuery<ShapeCastHitInfo2D>
    {
        private readonly ColliderShape2D _shape = shape;

        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out ShapeCastHitInfo2D hit, out float bound)
        {
            hit = default;
            bound = limit;
            if (!Collision2D.TryShapeCast(_shape, displacement, slot.Shape, limit, out var result))
                return false;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex, result);
            bound = result.Fraction;
            return true;
        }
    }

    private readonly struct RayQuery(in Ray2D ray, bool reportStartInside) : IQuery<RayCastHitInfo2D>
    {
        private readonly Ray2D _ray = ray;

        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out RayCastHitInfo2D hit, out float bound)
        {
            hit = default;
            bound = limit;
            if (!Collision2D.TryRayCast(_ray, slot.Shape, out var result, limit, reportStartInside))
                return false;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex, result);
            bound = result.Fraction;
            return true;
        }
    }

    private readonly struct DistanceQuery : IQuery<ClosestPointHit2D>
    {
        private readonly Vector2 _point;
        private readonly ColliderShape2D _shape;
        private readonly bool _isPoint;

        /// <summary>Queries a point against target surfaces.</summary>
        public DistanceQuery(Vector2 point)
        {
            _point = point;
            _isPoint = true;
        }

        /// <summary>Queries a convex shape against target surfaces.</summary>
        public DistanceQuery(in ColliderShape2D shape) => _shape = shape;

        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out ClosestPointHit2D hit, out float bound)
        {
            if (_isPoint)
            {
                var result = Collision2D.ClosestPoint(_point, slot.Shape);
                hit = new(slot.Handle, slot.Target, slot.SubShapeIndex, _point, result.Point,
                    result.Normal, MathF.Max(0, result.SignedDistance));
            }
            else
            {
                var result = Collision2D.ComputeDistance(_shape, slot.Shape);
                hit = new(slot.Handle, slot.Target, slot.SubShapeIndex, result.PointOnA,
                    result.PointOnB, result.Normal, result.Distance);
            }
            bound = hit.Distance * hit.Distance;
            return bound <= limit;
        }
    }

    // Each call owns its predicate and collector, including stack-only implementations.
    private ref struct QueryVisitor<TQuery, THit, TCollector, TFilter>(
        Slot[] slots, CollisionQueryFilter queryFilter, TQuery query, float limit, TCollector collector, TFilter filter)
        : IBvhAabb2DLeafVisitor, IBvhAabb2DRayClosestVisitor, IBvhAabb2DNearestVisitor
        where TQuery : struct, IQuery<THit>
        where TCollector : ICollisionCollector<THit>, allows ref struct
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        public TCollector Collector = collector;
        public TFilter Filter = filter;
        public float Best = limit;
        public bool Stopped;

        private bool Accept(in Slot slot) => slot.Enabled && queryFilter.Matches(slot.Filter) &&
            Filter.ShouldCollide(slot.Handle, slot.Target, slot.SubShapeIndex);

        /// <inheritdoc/>
        public bool OnLeaf(int payload)
        {
            ref readonly var slot = ref slots[payload];
            if (!Accept(slot) || !query.TryHit(slot, Best, out var hit, out _))
                return true;
            Stopped = !Collector.OnHit(hit);
            return !Stopped;
        }

        /// <inheritdoc/>
        public float OnLeaf(int payload, float lowerBound, float currentBest)
        {
            ref readonly var slot = ref slots[payload];
            if (!Accept(slot) || !query.TryHit(slot, currentBest, out var hit, out float bound))
                return currentBest;

            Collector.OnHit(hit);
            Best = bound;
            return bound == 0 ? float.NegativeInfinity : bound;
        }
    }

    private struct Closest<THit> : ICollisionCollector<THit>
    {
        public THit Hit;
        public bool Found;

        /// <inheritdoc/>
        public bool OnHit(in THit hit)
        {
            Hit = hit;
            Found = true;
            return true;
        }
    }

    /// <summary>Visits shapes touching or overlapping the query.</summary>
    public void Overlap<TCollector>(in ColliderShape2D shape,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<OverlapHit2D>, allows ref struct
    {
        AllPassCollisionFilter2D filter = default;
        Overlap(shape, queryFilter, ref collector, ref filter);
    }

    /// <summary>Visits shapes touching or overlapping the query with a custom predicate.</summary>
    public void Overlap<TCollector, TFilter>(in ColliderShape2D shape,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<OverlapHit2D>, allows ref struct
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        QueryVisitor<OverlapQuery, OverlapHit2D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(shape), 0, collector, filter);
        var bounds = shape.GetBoundingBox();
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitOverlapAabb(bounds, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
            _static.VisitOverlapAabb(bounds, ref visitor);
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Stops at the first exact overlap.</summary>
    public bool HasOverlap(in ColliderShape2D shape, in CollisionQueryFilter queryFilter)
    {
        AllPassCollisionFilter2D filter = default;
        return HasOverlap(shape, queryFilter, ref filter);
    }

    /// <summary>Stops at the first exact overlap passing the predicate.</summary>
    public bool HasOverlap<TFilter>(in ColliderShape2D shape, in CollisionQueryFilter queryFilter, ref TFilter filter)
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        FirstHit<OverlapHit2D> first = default;
        Overlap(shape, queryFilter, ref first, ref filter);
        return first.Found;
    }

    /// <summary>Visits shapes containing the point.</summary>
    public void OverlapPoint<TCollector>(Vector2 point,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<OverlapHit2D>, allows ref struct
    {
        AllPassCollisionFilter2D filter = default;
        OverlapPoint(point, queryFilter, ref collector, ref filter);
    }

    /// <summary>Visits shapes containing the point with a custom predicate.</summary>
    public void OverlapPoint<TCollector, TFilter>(Vector2 point,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<OverlapHit2D>, allows ref struct
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        QueryVisitor<PointQuery, OverlapHit2D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(point), 0, collector, filter);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitPoint(point, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
            _static.VisitPoint(point, ref visitor);
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Stops at the first exact overlap.</summary>
    public bool HasOverlapPoint(Vector2 point, in CollisionQueryFilter queryFilter)
    {
        AllPassCollisionFilter2D filter = default;
        return HasOverlapPoint(point, queryFilter, ref filter);
    }

    /// <summary>Stops at the first exact overlap passing the predicate.</summary>
    public bool HasOverlapPoint<TFilter>(Vector2 point, in CollisionQueryFilter queryFilter, ref TFilter filter)
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        FirstHit<OverlapHit2D> first = default;
        OverlapPoint(point, queryFilter, ref first, ref filter);
        return first.Found;
    }

    /// <summary>Visits colliders whose tight bounds intersect the region, without testing shape overlap.</summary>
    public void OverlapBounds<TCollector>(in BoundingBox2D bounds, in CollisionQueryFilter queryFilter,
        ref TCollector collector) where TCollector : ICollisionCollector<OverlapHit2D>, allows ref struct
    {
        QueryVisitor<BoundsQuery, OverlapHit2D, TCollector, AllPassCollisionFilter2D> visitor =
            new(_slots, queryFilter, new(bounds), 0, collector, default);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitOverlapAabb(bounds, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
            _static.VisitOverlapAabb(bounds, ref visitor);
        collector = visitor.Collector;
        GC.KeepAlive(this);
    }

    /// <summary>Visits shapes intersecting the axis-aligned box.</summary>
    public void OverlapAabb<TCollector>(in BoundingBox2D bounds,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<OverlapHit2D>, allows ref struct
    {
        AllPassCollisionFilter2D filter = default;
        OverlapAabb(bounds, queryFilter, ref collector, ref filter);
    }

    /// <summary>Visits shapes intersecting the axis-aligned box with a custom predicate.</summary>
    public void OverlapAabb<TCollector, TFilter>(in BoundingBox2D bounds,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<OverlapHit2D>, allows ref struct
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        QueryVisitor<OverlapQuery, OverlapHit2D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(ColliderShape2D.CreateBox(bounds.Center, bounds.Size)), 0, collector, filter);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitOverlapAabb(bounds, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
            _static.VisitOverlapAabb(bounds, ref visitor);
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Stops at the first exact overlap.</summary>
    public bool HasOverlapAabb(in BoundingBox2D bounds, in CollisionQueryFilter queryFilter)
    {
        AllPassCollisionFilter2D filter = default;
        return HasOverlapAabb(bounds, queryFilter, ref filter);
    }

    /// <summary>Stops at the first exact overlap passing the predicate.</summary>
    public bool HasOverlapAabb<TFilter>(in BoundingBox2D bounds, in CollisionQueryFilter queryFilter, ref TFilter filter)
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        FirstHit<OverlapHit2D> first = default;
        OverlapAabb(bounds, queryFilter, ref first, ref filter);
        return first.Found;
    }

    /// <summary>Visits exact manifolds with normals pointing toward the query.</summary>
    public void ComputeContacts<TCollector>(in ColliderShape2D shape,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<ContactHit2D>, allows ref struct
    {
        AllPassCollisionFilter2D filter = default;
        ComputeContacts(shape, queryFilter, ref collector, ref filter);
    }

    /// <summary>Visits exact manifolds passing the custom predicate.</summary>
    public void ComputeContacts<TCollector, TFilter>(in ColliderShape2D shape,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<ContactHit2D>, allows ref struct
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        QueryVisitor<ContactQuery, ContactHit2D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(shape), 0, collector, filter);
        var bounds = shape.GetBoundingBox();
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitOverlapAabb(bounds, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
            _static.VisitOverlapAabb(bounds, ref visitor);
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Visits all exact intersections on the segment.</summary>
    public void ShapeCastAll<TCollector>(in ColliderShape2D shape, Vector2 displacement, float maxT,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<ShapeCastHitInfo2D>, allows ref struct
    {
        AllPassCollisionFilter2D filter = default;
        ShapeCastAll(shape, displacement, maxT, queryFilter, ref collector, ref filter);
    }

    /// <summary>Visits all exact intersections on the segment with a custom predicate.</summary>
    public void ShapeCastAll<TCollector, TFilter>(in ColliderShape2D shape, Vector2 displacement, float maxT,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<ShapeCastHitInfo2D>, allows ref struct
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        QueryVisitor<SweepQuery, ShapeCastHitInfo2D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(shape, displacement), maxT, collector, filter);
        var bounds = shape.GetBoundingBox();
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitSweepAabbAll(bounds, displacement, maxT, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
            _static.VisitSweepAabbAll(bounds, displacement, maxT, ref visitor);
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Finds the earliest exact intersection on the segment.</summary>
    public bool TryShapeCastClosest(in ColliderShape2D shape, Vector2 displacement, float maxT,
        in CollisionQueryFilter queryFilter, out ShapeCastHitInfo2D hit)
    {
        AllPassCollisionFilter2D filter = default;
        return TryShapeCastClosest(shape, displacement, maxT, queryFilter, ref filter, out hit);
    }

    /// <summary>Finds the earliest exact intersection on the segment with a custom predicate.</summary>
    public bool TryShapeCastClosest<TFilter>(in ColliderShape2D shape, Vector2 displacement, float maxT,
        in CollisionQueryFilter queryFilter, ref TFilter filter, out ShapeCastHitInfo2D hit)
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        hit = default;
        if (maxT < 0)
            return false;

        QueryVisitor<SweepQuery, ShapeCastHitInfo2D, Closest<ShapeCastHitInfo2D>, TFilter> visitor =
            new(_slots, queryFilter, new(shape, displacement), maxT, default, filter);
        var bounds = shape.GetBoundingBox();
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitSweepAabbClosest(bounds, displacement, visitor.Best, ref visitor);
        if (queryFilter.IncludeStatic && (!visitor.Collector.Found || visitor.Best > 0))
            _static.VisitSweepAabbClosest(bounds, displacement, visitor.Best, ref visitor);
        filter = visitor.Filter;
        GC.KeepAlive(this);
        hit = visitor.Collector.Hit;
        return visitor.Collector.Found;
    }

    /// <summary>Visits all exact intersections on the segment.</summary>
    public void RayCastAll<TCollector>(in Ray2D ray, float maxT,
        in CollisionQueryFilter queryFilter, ref TCollector collector, bool reportStartInside = false)
        where TCollector : ICollisionCollector<RayCastHitInfo2D>, allows ref struct
    {
        AllPassCollisionFilter2D filter = default;
        RayCastAll(ray, maxT, queryFilter, ref collector, ref filter, reportStartInside);
    }

    /// <summary>Visits all exact intersections on the segment with a custom predicate.</summary>
    public void RayCastAll<TCollector, TFilter>(in Ray2D ray, float maxT,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter, bool reportStartInside = false)
        where TCollector : ICollisionCollector<RayCastHitInfo2D>, allows ref struct
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        QueryVisitor<RayQuery, RayCastHitInfo2D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(ray, reportStartInside), maxT, collector, filter);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitRayAll(ray.Origin, ray.Displacement, maxT, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
            _static.VisitRayAll(ray.Origin, ray.Displacement, maxT, ref visitor);
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Finds the earliest exact intersection on the segment.</summary>
    public bool TryRayCastClosest(in Ray2D ray, float maxT,
        in CollisionQueryFilter queryFilter, out RayCastHitInfo2D hit, bool reportStartInside = false)
    {
        AllPassCollisionFilter2D filter = default;
        return TryRayCastClosest(ray, maxT, queryFilter, ref filter, out hit, reportStartInside);
    }

    /// <summary>Finds the earliest exact intersection on the segment with a custom predicate.</summary>
    public bool TryRayCastClosest<TFilter>(in Ray2D ray, float maxT,
        in CollisionQueryFilter queryFilter, ref TFilter filter, out RayCastHitInfo2D hit, bool reportStartInside = false)
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        hit = default;
        if (maxT < 0)
            return false;

        QueryVisitor<RayQuery, RayCastHitInfo2D, Closest<RayCastHitInfo2D>, TFilter> visitor =
            new(_slots, queryFilter, new(ray, reportStartInside), maxT, default, filter);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitRayClosest(ray.Origin, ray.Displacement, visitor.Best, ref visitor);
        if (queryFilter.IncludeStatic && (!visitor.Collector.Found || visitor.Best > 0))
            _static.VisitRayClosest(ray.Origin, ray.Displacement, visitor.Best, ref visitor);
        filter = visitor.Filter;
        GC.KeepAlive(this);
        hit = visitor.Collector.Hit;
        return visitor.Collector.Found;
    }

    /// <summary>Finds the smallest nonnegative gap within the distance limit.</summary>
    public bool TryClosestPoint(Vector2 point, float maxDistance,
        in CollisionQueryFilter queryFilter, out ClosestPointHit2D hit)
    {
        AllPassCollisionFilter2D filter = default;
        return TryClosestPoint(point, maxDistance, queryFilter, ref filter, out hit);
    }

    /// <summary>Finds the smallest nonnegative gap within the distance limit with a custom predicate.</summary>
    public bool TryClosestPoint<TFilter>(Vector2 point, float maxDistance,
        in CollisionQueryFilter queryFilter, ref TFilter filter, out ClosestPointHit2D hit)
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        hit = default;
        if (maxDistance < 0)
            return false;

        QueryVisitor<DistanceQuery, ClosestPointHit2D, Closest<ClosestPointHit2D>, TFilter> visitor =
            new(_slots, queryFilter, new(point), maxDistance * maxDistance, default, filter);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitNearestAabb(point, visitor.Best, ref visitor);
        if (queryFilter.IncludeStatic && (!visitor.Collector.Found || visitor.Best > 0))
            _static.VisitNearestAabb(point, visitor.Best, ref visitor);
        filter = visitor.Filter;
        GC.KeepAlive(this);
        hit = visitor.Collector.Hit;
        return visitor.Collector.Found;
    }

    /// <summary>Reports the closest collider within the distance limit.</summary>
    public void ClosestPoint<TCollector>(Vector2 point, float maxDistance,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<ClosestPointHit2D>, allows ref struct
    {
        AllPassCollisionFilter2D filter = default;
        ClosestPoint(point, maxDistance, queryFilter, ref collector, ref filter);
    }

    /// <summary>Reports the closest collider within the distance limit with a custom predicate.</summary>
    public void ClosestPoint<TCollector, TFilter>(Vector2 point, float maxDistance,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<ClosestPointHit2D>, allows ref struct
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        if (TryClosestPoint(point, maxDistance, queryFilter, ref filter, out var hit))
            collector.OnHit(hit);
    }

    /// <summary>Finds the smallest nonnegative gap within the distance limit.</summary>
    public bool TryClosestPoint(in ColliderShape2D shape, float maxDistance,
        in CollisionQueryFilter queryFilter, out ClosestPointHit2D hit)
    {
        AllPassCollisionFilter2D filter = default;
        return TryClosestPoint(shape, maxDistance, queryFilter, ref filter, out hit);
    }

    /// <summary>Finds the smallest nonnegative gap within the distance limit with a custom predicate.</summary>
    public bool TryClosestPoint<TFilter>(in ColliderShape2D shape, float maxDistance,
        in CollisionQueryFilter queryFilter, ref TFilter filter, out ClosestPointHit2D hit)
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        hit = default;
        if (maxDistance < 0 || shape.Type == ShapeType2D.None)
            return false;

        QueryVisitor<DistanceQuery, ClosestPointHit2D, Closest<ClosestPointHit2D>, TFilter> visitor =
            new(_slots, queryFilter, new(shape), maxDistance * maxDistance, default, filter);
        var bounds = shape.GetBoundingBox();
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitNearestAabb(bounds, visitor.Best, ref visitor);
        if (queryFilter.IncludeStatic && (!visitor.Collector.Found || visitor.Best > 0))
            _static.VisitNearestAabb(bounds, visitor.Best, ref visitor);
        filter = visitor.Filter;
        GC.KeepAlive(this);
        hit = visitor.Collector.Hit;
        return visitor.Collector.Found;
    }

    /// <summary>Reports the closest collider within the distance limit.</summary>
    public void ClosestPoint<TCollector>(in ColliderShape2D shape, float maxDistance,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<ClosestPointHit2D>, allows ref struct
    {
        AllPassCollisionFilter2D filter = default;
        ClosestPoint(shape, maxDistance, queryFilter, ref collector, ref filter);
    }

    /// <summary>Reports the closest collider within the distance limit with a custom predicate.</summary>
    public void ClosestPoint<TCollector, TFilter>(in ColliderShape2D shape, float maxDistance,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<ClosestPointHit2D>, allows ref struct
        where TFilter : ICollisionFilter2D, allows ref struct
    {
        if (TryClosestPoint(shape, maxDistance, queryFilter, ref filter, out var hit))
            collector.OnHit(hit);
    }
}
