using System;
using System.Collections.Generic;
using System.Numerics;

namespace Alco;

public sealed partial class CollisionWorld3D
{
    private readonly struct AllPassFilter : ICollisionFilter3D
    {
        public bool ShouldCollide(ColliderHandle3D handle, object? target, int subShapeIndex) => true;
    }

    private interface IQuery<THit>
    {
        bool TryHit(in Slot slot, float limit, out THit hit, out float bound);
    }

    private readonly struct OverlapQuery(in ColliderShape3D shape) : IQuery<OverlapHit3D>
    {
        private readonly ColliderShape3D _shape = shape;

        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out OverlapHit3D hit, out float bound)
        {
            bound = limit;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex);
            return Collision3D.TestOverlap(_shape, slot.Shape);
        }
    }

    private readonly struct BoundsQuery(BoundingBox3D bounds) : IQuery<OverlapHit3D>
    {
        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out OverlapHit3D hit, out float bound)
        {
            bound = limit;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex);
            return bounds.Intersects(slot.Bounds);
        }
    }

    private readonly struct PointQuery(Vector3 point) : IQuery<OverlapHit3D>
    {
        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out OverlapHit3D hit, out float bound)
        {
            bound = limit;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex);
            return Collision3D.TestOverlap(point, slot.Shape);
        }
    }

    private readonly struct ContactQuery(in ColliderShape3D shape) : IQuery<ContactHit3D>
    {
        private readonly ColliderShape3D _shape = shape;

        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out ContactHit3D hit, out float bound)
        {
            bound = limit;
            hit = default;
            if (!Collision3D.TryComputeManifold(_shape, slot.Shape, out var manifold))
                return false;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex, manifold);
            return true;
        }
    }

    private readonly struct SweepQuery(in ColliderShape3D shape, Vector3 displacement) : IQuery<ShapeCastHitInfo3D>
    {
        private readonly ColliderShape3D _shape = shape;

        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out ShapeCastHitInfo3D hit, out float bound)
        {
            hit = default;
            bound = limit;
            if (!Collision3D.TryShapeCast(_shape, displacement, slot.Shape, out var result, limit))
                return false;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex, result);
            bound = result.Fraction;
            return true;
        }
    }

    private readonly struct RayQuery(in Ray3D ray, bool reportStartInside) : IQuery<RayCastHitInfo3D>
    {
        private readonly Ray3D _ray = ray;

        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out RayCastHitInfo3D hit, out float bound)
        {
            hit = default;
            bound = limit;
            if (!Collision3D.TryRayCast(_ray, slot.Shape, out var result, limit, reportStartInside))
                return false;
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex, result);
            bound = result.Fraction;
            return true;
        }
    }

    private readonly struct PointDistanceQuery(Vector3 point) : IQuery<ClosestPointHit3D>
    {
        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out ClosestPointHit3D hit, out float bound)
        {
            var result = Collision3D.ClosestPoint(point, slot.Shape);
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex, point, result.Point,
                result.Normal, MathF.Max(0, result.SignedDistance));
            bound = hit.Distance * hit.Distance;
            return bound <= limit;
        }
    }

    private readonly struct DistanceQuery(in ColliderShape3D shape) : IQuery<ClosestPointHit3D>
    {
        private readonly ColliderShape3D _shape = shape;

        /// <inheritdoc/>
        public bool TryHit(in Slot slot, float limit, out ClosestPointHit3D hit, out float bound)
        {
            var result = Collision3D.ComputeDistance(_shape, slot.Shape);
            hit = new(slot.Handle, slot.Target, slot.SubShapeIndex, result.PointOnA,
                result.PointOnB, result.Normal, result.Distance);
            bound = hit.Distance * hit.Distance;
            return bound <= limit;
        }
    }

    // Each call owns its predicate and collector, including stack-only implementations.
    private ref struct QueryVisitor<TQuery, THit, TCollector, TFilter>(
        Slot[] slots, CollisionQueryFilter queryFilter, TQuery query, float limit, TCollector collector, TFilter filter)
        : IBvhLeafVisitor, IBvhBoundVisitor
        where TQuery : struct, IQuery<THit>
        where TCollector : ICollisionCollector<THit>, allows ref struct
        where TFilter : ICollisionFilter3D, allows ref struct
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

    /// <summary>Visits all shapes touching or overlapping the query.</summary>
    public void Overlap<TCollector>(in ColliderShape3D shape, ref TCollector collector)
        where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct =>
        Overlap(shape, CollisionQueryFilter.All, ref collector);

    /// <summary>Appends all shapes touching or overlapping the query to <paramref name="results"/>.</summary>
    public void Overlap(in ColliderShape3D shape, List<OverlapHit3D> results) =>
        Overlap(shape, CollisionQueryFilter.All, results);

    /// <summary>Appends matching shapes touching or overlapping the query to <paramref name="results"/>.</summary>
    public void Overlap(in ColliderShape3D shape, in CollisionQueryFilter queryFilter, List<OverlapHit3D> results)
    {
        ListCollector<OverlapHit3D> collector = new(results);
        Overlap(shape, queryFilter, ref collector);
    }

    /// <summary>Visits shapes touching or overlapping the query.</summary>
    public void Overlap<TCollector>(in ColliderShape3D shape,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct
    {
        AllPassFilter filter = default;
        Overlap(shape, queryFilter, ref collector, ref filter);
    }

    /// <summary>Visits shapes touching or overlapping the query with a custom predicate.</summary>
    public void Overlap<TCollector, TFilter>(in ColliderShape3D shape,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        QueryVisitor<OverlapQuery, OverlapHit3D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(shape), 0, collector, filter);
        var bounds = shape.GetBoundingBox();
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitOverlapAabb(bounds, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
        {
            if (_staticDirty)
                _liveStatic.VisitOverlapAabb(bounds, ref visitor);
            else
                _static.VisitOverlapAabb(bounds, ref visitor);
        }
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Stops at the first exact overlap across all colliders.</summary>
    public bool HasOverlap(in ColliderShape3D shape) => HasOverlap(shape, CollisionQueryFilter.All);

    /// <summary>Stops at the first exact overlap.</summary>
    public bool HasOverlap(in ColliderShape3D shape, in CollisionQueryFilter queryFilter)
    {
        AllPassFilter filter = default;
        return HasOverlap(shape, queryFilter, ref filter);
    }

    /// <summary>Stops at the first exact overlap passing the predicate.</summary>
    public bool HasOverlap<TFilter>(in ColliderShape3D shape, in CollisionQueryFilter queryFilter, ref TFilter filter)
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        FirstHit<OverlapHit3D> first = default;
        Overlap(shape, queryFilter, ref first, ref filter);
        return first.Found;
    }

    /// <summary>Visits all shapes containing the point.</summary>
    public void OverlapPoint<TCollector>(Vector3 point, ref TCollector collector)
        where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct =>
        OverlapPoint(point, CollisionQueryFilter.All, ref collector);

    /// <summary>Appends all shapes containing the point to <paramref name="results"/>.</summary>
    public void OverlapPoint(Vector3 point, List<OverlapHit3D> results) =>
        OverlapPoint(point, CollisionQueryFilter.All, results);

    /// <summary>Appends matching shapes containing the point to <paramref name="results"/>.</summary>
    public void OverlapPoint(Vector3 point, in CollisionQueryFilter queryFilter, List<OverlapHit3D> results)
    {
        ListCollector<OverlapHit3D> collector = new(results);
        OverlapPoint(point, queryFilter, ref collector);
    }

    /// <summary>Visits shapes containing the point.</summary>
    public void OverlapPoint<TCollector>(Vector3 point,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct
    {
        AllPassFilter filter = default;
        OverlapPoint(point, queryFilter, ref collector, ref filter);
    }

    /// <summary>Visits shapes containing the point with a custom predicate.</summary>
    public void OverlapPoint<TCollector, TFilter>(Vector3 point,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        QueryVisitor<PointQuery, OverlapHit3D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(point), 0, collector, filter);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitPoint(point, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
        {
            if (_staticDirty)
                _liveStatic.VisitPoint(point, ref visitor);
            else
                _static.VisitPoint(point, ref visitor);
        }
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Stops at the first exact overlap across all colliders.</summary>
    public bool HasOverlapPoint(Vector3 point) => HasOverlapPoint(point, CollisionQueryFilter.All);

    /// <summary>Stops at the first exact overlap.</summary>
    public bool HasOverlapPoint(Vector3 point, in CollisionQueryFilter queryFilter)
    {
        AllPassFilter filter = default;
        return HasOverlapPoint(point, queryFilter, ref filter);
    }

    /// <summary>Stops at the first exact overlap passing the predicate.</summary>
    public bool HasOverlapPoint<TFilter>(Vector3 point, in CollisionQueryFilter queryFilter, ref TFilter filter)
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        FirstHit<OverlapHit3D> first = default;
        OverlapPoint(point, queryFilter, ref first, ref filter);
        return first.Found;
    }

    /// <summary>Visits all colliders whose tight bounds intersect the region, without testing shape overlap.</summary>
    public void OverlapBroadphase<TCollector>(in BoundingBox3D bounds, ref TCollector collector)
        where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct =>
        OverlapBroadphase(bounds, CollisionQueryFilter.All, ref collector);

    /// <summary>Appends all colliders whose tight bounds intersect the region to <paramref name="results"/>.</summary>
    public void OverlapBroadphase(in BoundingBox3D bounds, List<OverlapHit3D> results) =>
        OverlapBroadphase(bounds, CollisionQueryFilter.All, results);

    /// <summary>Appends matching colliders whose tight bounds intersect the region to <paramref name="results"/>.</summary>
    public void OverlapBroadphase(in BoundingBox3D bounds, in CollisionQueryFilter queryFilter, List<OverlapHit3D> results)
    {
        ListCollector<OverlapHit3D> collector = new(results);
        OverlapBroadphase(bounds, queryFilter, ref collector);
    }

    /// <summary>Visits colliders whose tight bounds intersect the region, without testing shape overlap.</summary>
    public void OverlapBroadphase<TCollector>(in BoundingBox3D bounds, in CollisionQueryFilter queryFilter,
        ref TCollector collector) where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct
    {
        QueryVisitor<BoundsQuery, OverlapHit3D, TCollector, AllPassFilter> visitor =
            new(_slots, queryFilter, new(bounds), 0, collector, default);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitOverlapAabb(bounds, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
        {
            if (_staticDirty)
                _liveStatic.VisitOverlapAabb(bounds, ref visitor);
            else
                _static.VisitOverlapAabb(bounds, ref visitor);
        }
        collector = visitor.Collector;
        GC.KeepAlive(this);
    }

    /// <summary>Visits all shapes intersecting the axis-aligned box.</summary>
    public void OverlapAabb<TCollector>(in BoundingBox3D bounds, ref TCollector collector)
        where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct =>
        OverlapAabb(bounds, CollisionQueryFilter.All, ref collector);

    /// <summary>Appends all shapes intersecting the axis-aligned box to <paramref name="results"/>.</summary>
    public void OverlapAabb(in BoundingBox3D bounds, List<OverlapHit3D> results) =>
        OverlapAabb(bounds, CollisionQueryFilter.All, results);

    /// <summary>Appends matching shapes intersecting the axis-aligned box to <paramref name="results"/>.</summary>
    public void OverlapAabb(in BoundingBox3D bounds, in CollisionQueryFilter queryFilter, List<OverlapHit3D> results)
    {
        ListCollector<OverlapHit3D> collector = new(results);
        OverlapAabb(bounds, queryFilter, ref collector);
    }

    /// <summary>Visits shapes intersecting the axis-aligned box.</summary>
    public void OverlapAabb<TCollector>(in BoundingBox3D bounds,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct
    {
        AllPassFilter filter = default;
        OverlapAabb(bounds, queryFilter, ref collector, ref filter);
    }

    /// <summary>Visits shapes intersecting the axis-aligned box with a custom predicate.</summary>
    public void OverlapAabb<TCollector, TFilter>(in BoundingBox3D bounds,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<OverlapHit3D>, allows ref struct
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        QueryVisitor<OverlapQuery, OverlapHit3D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(ColliderShape3D.CreateBox(bounds.Center, bounds.Size)), 0, collector, filter);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitOverlapAabb(bounds, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
        {
            if (_staticDirty)
                _liveStatic.VisitOverlapAabb(bounds, ref visitor);
            else
                _static.VisitOverlapAabb(bounds, ref visitor);
        }
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Stops at the first exact overlap across all colliders.</summary>
    public bool HasOverlapAabb(in BoundingBox3D bounds) => HasOverlapAabb(bounds, CollisionQueryFilter.All);

    /// <summary>Stops at the first exact overlap.</summary>
    public bool HasOverlapAabb(in BoundingBox3D bounds, in CollisionQueryFilter queryFilter)
    {
        AllPassFilter filter = default;
        return HasOverlapAabb(bounds, queryFilter, ref filter);
    }

    /// <summary>Stops at the first exact overlap passing the predicate.</summary>
    public bool HasOverlapAabb<TFilter>(in BoundingBox3D bounds, in CollisionQueryFilter queryFilter, ref TFilter filter)
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        FirstHit<OverlapHit3D> first = default;
        OverlapAabb(bounds, queryFilter, ref first, ref filter);
        return first.Found;
    }

    /// <summary>Visits exact manifolds across all colliders with normals pointing toward the query.</summary>
    public void ComputeContacts<TCollector>(in ColliderShape3D shape, ref TCollector collector)
        where TCollector : ICollisionCollector<ContactHit3D>, allows ref struct =>
        ComputeContacts(shape, CollisionQueryFilter.All, ref collector);

    /// <summary>Appends exact manifolds across all colliders to <paramref name="results"/>.</summary>
    public void ComputeContacts(in ColliderShape3D shape, List<ContactHit3D> results) =>
        ComputeContacts(shape, CollisionQueryFilter.All, results);

    /// <summary>Appends matching exact manifolds to <paramref name="results"/>.</summary>
    public void ComputeContacts(in ColliderShape3D shape, in CollisionQueryFilter queryFilter, List<ContactHit3D> results)
    {
        ListCollector<ContactHit3D> collector = new(results);
        ComputeContacts(shape, queryFilter, ref collector);
    }

    /// <summary>Visits exact manifolds with normals pointing toward the query.</summary>
    public void ComputeContacts<TCollector>(in ColliderShape3D shape,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<ContactHit3D>, allows ref struct
    {
        AllPassFilter filter = default;
        ComputeContacts(shape, queryFilter, ref collector, ref filter);
    }

    /// <summary>Visits exact manifolds passing the custom predicate.</summary>
    public void ComputeContacts<TCollector, TFilter>(in ColliderShape3D shape,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<ContactHit3D>, allows ref struct
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        QueryVisitor<ContactQuery, ContactHit3D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(shape), 0, collector, filter);
        var bounds = shape.GetBoundingBox();
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitOverlapAabb(bounds, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
        {
            if (_staticDirty)
                _liveStatic.VisitOverlapAabb(bounds, ref visitor);
            else
                _static.VisitOverlapAabb(bounds, ref visitor);
        }
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Visits all exact intersections on the segment across all colliders.</summary>
    public void ShapeCastAll<TCollector>(in ColliderShape3D shape, Vector3 displacement, ref TCollector collector, float maxT = 1f)
        where TCollector : ICollisionCollector<ShapeCastHitInfo3D>, allows ref struct =>
        ShapeCastAll(shape, displacement, maxT, CollisionQueryFilter.All, ref collector);

    /// <summary>Appends all exact intersections on the segment across all colliders to <paramref name="results"/>.</summary>
    public void ShapeCastAll(in ColliderShape3D shape, Vector3 displacement, List<ShapeCastHitInfo3D> results, float maxT = 1f) =>
        ShapeCastAll(shape, displacement, maxT, CollisionQueryFilter.All, results);

    /// <summary>Appends matching exact intersections on the segment to <paramref name="results"/>.</summary>
    public void ShapeCastAll(in ColliderShape3D shape, Vector3 displacement, float maxT,
        in CollisionQueryFilter queryFilter, List<ShapeCastHitInfo3D> results)
    {
        ListCollector<ShapeCastHitInfo3D> collector = new(results);
        ShapeCastAll(shape, displacement, maxT, queryFilter, ref collector);
    }

    /// <summary>Visits all exact intersections on the segment.</summary>
    public void ShapeCastAll<TCollector>(in ColliderShape3D shape, Vector3 displacement, float maxT,
        in CollisionQueryFilter queryFilter, ref TCollector collector)
        where TCollector : ICollisionCollector<ShapeCastHitInfo3D>, allows ref struct
    {
        AllPassFilter filter = default;
        ShapeCastAll(shape, displacement, maxT, queryFilter, ref collector, ref filter);
    }

    /// <summary>Visits all exact intersections on the segment with a custom predicate.</summary>
    public void ShapeCastAll<TCollector, TFilter>(in ColliderShape3D shape, Vector3 displacement, float maxT,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter)
        where TCollector : ICollisionCollector<ShapeCastHitInfo3D>, allows ref struct
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        if (!(maxT >= 0) || shape.Type == ShapeType3D.None)
            return;

        QueryVisitor<SweepQuery, ShapeCastHitInfo3D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(shape, displacement), maxT, collector, filter);
        var bounds = shape.GetBoundingBox();
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitSweepAabbAll(bounds, displacement, maxT, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
        {
            if (_staticDirty)
                _liveStatic.VisitSweepAabbAll(bounds, displacement, maxT, ref visitor);
            else
                _static.VisitSweepAabbAll(bounds, displacement, maxT, ref visitor);
        }
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Finds the earliest exact intersection on the segment across all colliders.</summary>
    public bool TryShapeCastClosest(in ColliderShape3D shape, Vector3 displacement, out ShapeCastHitInfo3D hit, float maxT = 1f) =>
        TryShapeCastClosest(shape, displacement, maxT, CollisionQueryFilter.All, out hit);

    /// <summary>Finds the earliest exact intersection on the segment.</summary>
    public bool TryShapeCastClosest(in ColliderShape3D shape, Vector3 displacement, float maxT,
        in CollisionQueryFilter queryFilter, out ShapeCastHitInfo3D hit)
    {
        AllPassFilter filter = default;
        return TryShapeCastClosest(shape, displacement, maxT, queryFilter, ref filter, out hit);
    }

    /// <summary>Finds the earliest exact intersection on the segment with a custom predicate.</summary>
    public bool TryShapeCastClosest<TFilter>(in ColliderShape3D shape, Vector3 displacement, float maxT,
        in CollisionQueryFilter queryFilter, ref TFilter filter, out ShapeCastHitInfo3D hit)
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        hit = default;
        if (!(maxT >= 0) || shape.Type == ShapeType3D.None)
            return false;

        QueryVisitor<SweepQuery, ShapeCastHitInfo3D, Closest<ShapeCastHitInfo3D>, TFilter> visitor =
            new(_slots, queryFilter, new(shape, displacement), maxT, default, filter);
        var bounds = shape.GetBoundingBox();
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitSweepAabbClosest(bounds, displacement, visitor.Best, ref visitor);
        if (queryFilter.IncludeStatic && (!visitor.Collector.Found || visitor.Best > 0))
        {
            if (_staticDirty)
                _liveStatic.VisitSweepAabbClosest(bounds, displacement, visitor.Best, ref visitor);
            else
                _static.VisitSweepAabbClosest(bounds, displacement, visitor.Best, ref visitor);
        }
        filter = visitor.Filter;
        GC.KeepAlive(this);
        hit = visitor.Collector.Hit;
        return visitor.Collector.Found;
    }

    /// <summary>Visits all exact intersections on the segment across all colliders.</summary>
    public void RayCastAll<TCollector>(in Ray3D ray, ref TCollector collector, float maxT = 1f, bool reportStartInside = false)
        where TCollector : ICollisionCollector<RayCastHitInfo3D>, allows ref struct =>
        RayCastAll(ray, maxT, CollisionQueryFilter.All, ref collector, reportStartInside);

    /// <summary>Appends all exact intersections on the segment across all colliders to <paramref name="results"/>.</summary>
    public void RayCastAll(in Ray3D ray, List<RayCastHitInfo3D> results, float maxT = 1f, bool reportStartInside = false) =>
        RayCastAll(ray, maxT, CollisionQueryFilter.All, results, reportStartInside);

    /// <summary>Appends matching exact intersections on the segment to <paramref name="results"/>.</summary>
    public void RayCastAll(in Ray3D ray, float maxT, in CollisionQueryFilter queryFilter,
        List<RayCastHitInfo3D> results, bool reportStartInside = false)
    {
        ListCollector<RayCastHitInfo3D> collector = new(results);
        RayCastAll(ray, maxT, queryFilter, ref collector, reportStartInside);
    }

    /// <summary>Visits all exact intersections on the segment.</summary>
    public void RayCastAll<TCollector>(in Ray3D ray, float maxT,
        in CollisionQueryFilter queryFilter, ref TCollector collector, bool reportStartInside = false)
        where TCollector : ICollisionCollector<RayCastHitInfo3D>, allows ref struct
    {
        AllPassFilter filter = default;
        RayCastAll(ray, maxT, queryFilter, ref collector, ref filter, reportStartInside);
    }

    /// <summary>Visits all exact intersections on the segment with a custom predicate.</summary>
    public void RayCastAll<TCollector, TFilter>(in Ray3D ray, float maxT,
        in CollisionQueryFilter queryFilter, ref TCollector collector, ref TFilter filter, bool reportStartInside = false)
        where TCollector : ICollisionCollector<RayCastHitInfo3D>, allows ref struct
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        if (!(maxT >= 0))
            return;

        QueryVisitor<RayQuery, RayCastHitInfo3D, TCollector, TFilter> visitor =
            new(_slots, queryFilter, new(ray, reportStartInside), maxT, collector, filter);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitRayAll(ray.Origin, ray.Displacement, maxT, ref visitor);
        if (queryFilter.IncludeStatic && !visitor.Stopped)
        {
            if (_staticDirty)
                _liveStatic.VisitRayAll(ray.Origin, ray.Displacement, maxT, ref visitor);
            else
                _static.VisitRayAll(ray.Origin, ray.Displacement, maxT, ref visitor);
        }
        collector = visitor.Collector;
        filter = visitor.Filter;
        GC.KeepAlive(this);
    }

    /// <summary>Finds the earliest exact intersection on the segment across all colliders.</summary>
    public bool TryRayCastClosest(in Ray3D ray, out RayCastHitInfo3D hit, float maxT = 1f, bool reportStartInside = false) =>
        TryRayCastClosest(ray, maxT, CollisionQueryFilter.All, out hit, reportStartInside);

    /// <summary>Finds the earliest exact intersection on the segment.</summary>
    public bool TryRayCastClosest(in Ray3D ray, float maxT,
        in CollisionQueryFilter queryFilter, out RayCastHitInfo3D hit, bool reportStartInside = false)
    {
        AllPassFilter filter = default;
        return TryRayCastClosest(ray, maxT, queryFilter, ref filter, out hit, reportStartInside);
    }

    /// <summary>Finds the earliest exact intersection on the segment with a custom predicate.</summary>
    public bool TryRayCastClosest<TFilter>(in Ray3D ray, float maxT,
        in CollisionQueryFilter queryFilter, ref TFilter filter, out RayCastHitInfo3D hit, bool reportStartInside = false)
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        hit = default;
        if (!(maxT >= 0))
            return false;

        QueryVisitor<RayQuery, RayCastHitInfo3D, Closest<RayCastHitInfo3D>, TFilter> visitor =
            new(_slots, queryFilter, new(ray, reportStartInside), maxT, default, filter);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitRayClosest(ray.Origin, ray.Displacement, visitor.Best, ref visitor);
        if (queryFilter.IncludeStatic && (!visitor.Collector.Found || visitor.Best > 0))
        {
            if (_staticDirty)
                _liveStatic.VisitRayClosest(ray.Origin, ray.Displacement, visitor.Best, ref visitor);
            else
                _static.VisitRayClosest(ray.Origin, ray.Displacement, visitor.Best, ref visitor);
        }
        filter = visitor.Filter;
        GC.KeepAlive(this);
        hit = visitor.Collector.Hit;
        return visitor.Collector.Found;
    }

    /// <summary>Finds the smallest nonnegative gap within the distance limit across all colliders.</summary>
    public bool TryClosestPoint(Vector3 point, float maxDistance, out ClosestPointHit3D hit) =>
        TryClosestPoint(point, maxDistance, CollisionQueryFilter.All, out hit);

    /// <summary>Finds the smallest nonnegative gap within the distance limit.</summary>
    public bool TryClosestPoint(Vector3 point, float maxDistance,
        in CollisionQueryFilter queryFilter, out ClosestPointHit3D hit)
    {
        AllPassFilter filter = default;
        return TryClosestPoint(point, maxDistance, queryFilter, ref filter, out hit);
    }

    /// <summary>Finds the smallest nonnegative gap within the distance limit with a custom predicate.</summary>
    public bool TryClosestPoint<TFilter>(Vector3 point, float maxDistance,
        in CollisionQueryFilter queryFilter, ref TFilter filter, out ClosestPointHit3D hit)
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        hit = default;
        if (!(maxDistance >= 0))
            return false;

        QueryVisitor<PointDistanceQuery, ClosestPointHit3D, Closest<ClosestPointHit3D>, TFilter> visitor =
            new(_slots, queryFilter, new(point), maxDistance * maxDistance, default, filter);
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitNearestAabb(point, visitor.Best, ref visitor);
        if (queryFilter.IncludeStatic && (!visitor.Collector.Found || visitor.Best > 0))
        {
            if (_staticDirty)
                _liveStatic.VisitNearestAabb(point, visitor.Best, ref visitor);
            else
                _static.VisitNearestAabb(point, visitor.Best, ref visitor);
        }
        filter = visitor.Filter;
        GC.KeepAlive(this);
        hit = visitor.Collector.Hit;
        return visitor.Collector.Found;
    }

    /// <summary>Finds the smallest nonnegative gap within the distance limit across all colliders.</summary>
    public bool TryClosestPoint(in ColliderShape3D shape, float maxDistance, out ClosestPointHit3D hit) =>
        TryClosestPoint(shape, maxDistance, CollisionQueryFilter.All, out hit);

    /// <summary>Finds the smallest nonnegative gap within the distance limit.</summary>
    public bool TryClosestPoint(in ColliderShape3D shape, float maxDistance,
        in CollisionQueryFilter queryFilter, out ClosestPointHit3D hit)
    {
        AllPassFilter filter = default;
        return TryClosestPoint(shape, maxDistance, queryFilter, ref filter, out hit);
    }

    /// <summary>Finds the smallest nonnegative gap within the distance limit with a custom predicate.</summary>
    public bool TryClosestPoint<TFilter>(in ColliderShape3D shape, float maxDistance,
        in CollisionQueryFilter queryFilter, ref TFilter filter, out ClosestPointHit3D hit)
        where TFilter : ICollisionFilter3D, allows ref struct
    {
        hit = default;
        if (!(maxDistance >= 0) || shape.Type == ShapeType3D.None)
            return false;

        QueryVisitor<DistanceQuery, ClosestPointHit3D, Closest<ClosestPointHit3D>, TFilter> visitor =
            new(_slots, queryFilter, new(shape), maxDistance * maxDistance, default, filter);
        var bounds = shape.GetBoundingBox();
        if (queryFilter.IncludeDynamic)
            _dynamic.VisitNearestAabb(bounds, visitor.Best, ref visitor);
        if (queryFilter.IncludeStatic && (!visitor.Collector.Found || visitor.Best > 0))
        {
            if (_staticDirty)
                _liveStatic.VisitNearestAabb(bounds, visitor.Best, ref visitor);
            else
                _static.VisitNearestAabb(bounds, visitor.Best, ref visitor);
        }
        filter = visitor.Filter;
        GC.KeepAlive(this);
        hit = visitor.Collector.Hit;
        return visitor.Collector.Found;
    }
}
