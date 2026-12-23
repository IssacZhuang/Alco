using System;
using System.Numerics;

namespace Alco;

/// <summary>Allocation-free convex queries. The unit normal points from target B toward query A.</summary>
public static partial class Collision2D
{
    private const float ContactTolerance = 1e-6f;

    /// <summary>Tests containment, including the boundary.</summary>
    public static bool TestOverlap(Vector2 point, in ColliderShape2D shape) => shape.Type switch
    {
        ShapeType2D.Sphere => CollisionUtility2D.PointSphere(point, shape.Sphere),
        ShapeType2D.Box => CollisionUtility2D.PointBox(point, shape.Box),
        _ => ClosestPoint(point, shape).SignedDistance <= 0
    };

    /// <summary>Tests containment, including the boundary.</summary>
    public static bool TestOverlap(in ColliderShape2D shape, Vector2 point) => TestOverlap(point, shape);

    /// <summary>Tests whether two closed shapes intersect.</summary>
    public static bool TestOverlap(in ColliderShape2D a, in ColliderShape2D b)
    {
        if (a.Type == ShapeType2D.Box && b.Type == ShapeType2D.Box)
            return CollisionUtility2D.BoxBox(a.Box, b.Box);
        if (a.Type == ShapeType2D.Sphere)
            return SphereOverlap(a.Sphere, b);
        if (b.Type == ShapeType2D.Sphere)
            return SphereOverlap(b.Sphere, a);
        if (a.Type == ShapeType2D.Capsule && b.Type == ShapeType2D.Capsule)
        {
            SegmentGeometry.Closest(a.Capsule.PointA, a.Capsule.PointB, b.Capsule.PointA, b.Capsule.PointB,
                out var pa, out var pb);
            double radius = a.Capsule.Radius + b.Capsule.Radius;
            return (pa - pb).Squared <= radius * radius;
        }
        if (IsPolygon(a) && IsPolygon(b))
        {
            var p = Polygon(a);
            var q = Polygon(b);
            return FaceDepth(p, q, out _) >= 0 && FaceDepth(q, p, out _) >= 0;
        }
        return TryComputeManifold(a, b, out _);
    }

    private static bool SphereOverlap(in ShapeSphere2D sphere, in ColliderShape2D other) => other.Type switch
    {
        ShapeType2D.Sphere => CollisionUtility2D.SphereSphere(sphere, other.Sphere),
        ShapeType2D.Box => CollisionUtility2D.BoxSphere(other.Box, sphere),
        ShapeType2D.Capsule => CapsuleSphere(other.Capsule, sphere),
        _ => ClosestPoint(sphere.Center, other).SignedDistance <= sphere.Radius
    };

    private static bool CapsuleSphere(in ShapeCapsule2D capsule, in ShapeSphere2D sphere)
    {
        var core = SegmentGeometry.Project(sphere.Center, capsule.PointA, capsule.PointB);
        return (float)Math.Sqrt((core - sphere.Center).Squared) <= sphere.Radius + capsule.Radius;
    }

    /// <summary>Returns the nearest boundary point, outward normal and signed distance.</summary>
    public static ClosestPointResult2D ClosestPoint(Vector2 point, in ColliderShape2D shape) =>
        ClosestPoint(point, shape, out _);

    private static ClosestPointResult2D ClosestPoint(Vector2 point, in ColliderShape2D shape, out uint feature)
    {
        feature = 1;
        switch (shape.Type)
        {
            case ShapeType2D.Box:
                return ClosestBox(point, shape.Box, out feature);
            case ShapeType2D.ConvexPolygon:
                return ClosestPolygon(point, shape.ConvexPolygon, out feature);
            case ShapeType2D.Sphere:
                return Radial(point, shape.Sphere.Center, shape.Sphere.Radius, Vector2.UnitX);
            case ShapeType2D.Capsule:
                ref readonly var capsule = ref shape.Capsule;
                var p = SegmentGeometry.Project(point, capsule.PointA, capsule.PointB).XY;
                feature = SegmentFeature(p, capsule);
                return Radial(point, p, capsule.Radius,
                    Vector2.DistanceSquared(point, p) == 0 ? Perpendicular(capsule.PointB - capsule.PointA) : default);
            default:
                return new() { SignedDistance = float.PositiveInfinity };
        }
    }

    private static ClosestPointResult2D Radial(Vector2 point, Vector2 center, float radius, Vector2 fallback)
    {
        var delta = point - center;
        float length = delta.Length();
        var n = length > 0 ? delta / length : fallback;
        return new() { Point = center + n * radius, Normal = n, SignedDistance = length - radius };
    }

    private static Vector2 Perpendicular(Vector2 v)
    {
        if (v == default)
            return Vector2.UnitX;
        return Vector2.Normalize(new(v.Y, -v.X));
    }

    private static uint SegmentFeature(Vector2 point, in ShapeCapsule2D capsule) =>
        point == capsule.PointA ? 1u : point == capsule.PointB ? 2u : 3u;

    private static ClosestPointResult2D ClosestBox(Vector2 point, in ShapeBox2D box, out uint feature)
    {
        var local = math.rotate(math.inverse(box.Rotation), point - box.Center);
        var e = box.Extends;
        var clamped = Vector2.Clamp(local, -e, e);
        var delta = local - clamped;
        float distance = delta.Length();
        Vector2 normal;
        feature = 0;
        if (distance > 0)
        {
            normal = delta / distance;
            for (int i = 0; i < 2; i++)
            {
                if (delta[i] != 0)
                    feature |= FaceBit(i, delta[i]);
            }
        }
        else
        {
            var gaps = e - Vector2.Abs(local);
            int axis = gaps.X <= gaps.Y ? 0 : 1;
            normal = default;
            normal[axis] = local[axis] >= 0 ? 1 : -1;
            distance = -gaps[axis];
            clamped = local - normal * distance;
            feature = FaceBit(axis, normal[axis]);
        }
        return new()
        {
            Normal = math.rotate(box.Rotation, normal),
            Point = box.Center + math.rotate(box.Rotation, clamped),
            SignedDistance = distance
        };
    }

    private static uint FaceBit(int axis, float sign) => 1u << (2 * axis + (sign > 0 ? 1 : 0));

    /// <summary>Computes surface contacts for overlapping or touching shapes.</summary>
    public static bool TryComputeManifold(in ColliderShape2D a, in ColliderShape2D b, out ContactManifold2D manifold)
    {
        manifold = default;
        if (a.Type == ShapeType2D.None || b.Type == ShapeType2D.None)
            return false;

        if (a.Type == ShapeType2D.Sphere || b.Type == ShapeType2D.Sphere)
        {
            bool flip = a.Type != ShapeType2D.Sphere;
            var pair = SphereDistance(a, b, out uint feature);
            if (!pair.IsOverlapping)
                return false;

            var contact = Contact(pair.PointOnA, pair.PointOnB, pair.Normal, flip ? feature : 1, flip ? 1 : feature);
            manifold = new(pair.Normal, [contact]);
            return true;
        }
        if (a.Type == ShapeType2D.Capsule && b.Type == ShapeType2D.Capsule)
            return TryCapsules(a.Capsule, b.Capsule, out manifold);
        if (a.Type == ShapeType2D.Capsule)
            return TryCapsulePolygon(a.Capsule, Polygon(b), false, out manifold);
        if (b.Type == ShapeType2D.Capsule)
            return TryCapsulePolygon(b.Capsule, Polygon(a), true, out manifold);

        if (a.Type == ShapeType2D.Box && b.Type == ShapeType2D.Box &&
            a.Box.Rotation == Rotation2D.Identity && b.Box.Rotation == Rotation2D.Identity)
            return TryAlignedBoxes(a.Box, b.Box, out manifold);
        return TryPolygons(Polygon(a), Polygon(b), out manifold);
    }

    // Each half of the ID describes one local feature. Swapping the shapes swaps the halves.
    private static ContactPoint2D Contact(Vector2 a, Vector2 b, Vector2 normal, uint idA, uint idB, bool flip = false) =>
        new()
        {
            PointOnA = flip ? b : a,
            PointOnB = flip ? a : b,
            Depth = MathF.Max(0, Vector2.Dot(b - a, normal)),
            FeatureId = flip ? (idB << 16) | idA : (idA << 16) | idB
        };

    private static bool TryCapsules(in ShapeCapsule2D a, in ShapeCapsule2D b, out ContactManifold2D manifold)
    {
        manifold = default;
        SegmentGeometry.Closest(a.PointA, a.PointB, b.PointA, b.PointB, out var x, out var y);
        double sum = a.Radius + b.Radius;
        var delta = x - y;
        if (delta.Squared > sum * sum)
            return false;

        var axisA = a.PointB - a.PointA;
        var axisB = b.PointB - b.PointA;
        bool parallel = SegmentGeometry.TryParallelInterval(a.PointA, a.PointB, b.PointA, b.PointB,
            out var lo, out var hi);
        Vector2 n;
        if (delta.Squared > 1e-20)
            n = delta.Unit.XY;
        else if (!parallel && MathF.Abs(Cross(axisA, axisB)) > 1e-7f * axisA.Length() * axisB.Length())
            return CrossingCapsules(a, b, out manifold);
        else
            n = Perpendicular(axisA == default ? axisB : axisA);

        if (parallel)
        {
            var first = CapsulePair(lo.XY, SegmentGeometry.Project(lo, b.PointA, b.PointB).XY, a, b, n);
            var last = CapsulePair(hi.XY, SegmentGeometry.Project(hi, b.PointA, b.PointB).XY, a, b, n);
            manifold = new(n, [first, last]);
            return true;
        }

        manifold = new(n, [CapsulePair(x.XY, y.XY, a, b, n)]);
        return true;
    }

    private static ContactPoint2D CapsulePair(Vector2 p, Vector2 q, in ShapeCapsule2D a, in ShapeCapsule2D b, Vector2 n) =>
        Contact(p - n * a.Radius, q + n * b.Radius, n, SegmentFeature(p, a), SegmentFeature(q, b));

    private static DistanceResult2D SphereDistance(in ColliderShape2D a, in ColliderShape2D b, out uint feature)
    {
        bool flip = a.Type != ShapeType2D.Sphere;
        var sphere = flip ? b.Sphere : a.Sphere;
        ref readonly var target = ref (flip ? ref a : ref b);
        Vector2 normal, point;
        float gap;
        if (target.Type is ShapeType2D.Sphere or ShapeType2D.Capsule)
        {
            bool isSphere = target.Type == ShapeType2D.Sphere;
            ref readonly var c = ref target.Capsule;
            WideVector center = isSphere ? target.Sphere.Center :
                SegmentGeometry.Project(sphere.Center, c.PointA, c.PointB);
            var delta = (WideVector)sphere.Center - center;
            float radius = Margin(target);
            // Add the radii before subtracting. Subtracting them separately can lose exact contact.
            double distance = Math.Sqrt(delta.Squared);
            gap = (float)distance - (sphere.Radius + radius);
            normal = distance > 0 ? (delta * (1 / distance)).XY :
                isSphere ? Vector2.UnitX : Perpendicular(c.PointB - c.PointA);
            point = center.XY + normal * radius;
            feature = isSphere ? 1 : SegmentFeature(center.XY, c);
        }
        else
        {
            var closest = ClosestPoint(sphere.Center, target, out feature);
            gap = closest.SignedDistance - sphere.Radius;
            point = closest.Point;
            normal = closest.Normal;
        }

        var onSphere = sphere.Center - normal * sphere.Radius;
        return new()
        {
            PointOnA = flip ? point : onSphere,
            PointOnB = flip ? onSphere : point,
            Normal = flip ? -normal : normal,
            Distance = MathF.Max(0, gap)
        };
    }

    /// <summary>Computes the Euclidean gap and witnesses. Touching and overlapping pairs have zero gap.</summary>
    public static DistanceResult2D ComputeDistance(in ColliderShape2D a, in ColliderShape2D b)
    {
        if (a.Type == ShapeType2D.None || b.Type == ShapeType2D.None)
            return new() { Distance = float.PositiveInfinity };

        if (a.Type == ShapeType2D.Sphere || b.Type == ShapeType2D.Sphere)
            return SphereDistance(a, b, out _);

        WideVector pa, pb;
        if (a.Type == ShapeType2D.Capsule && b.Type == ShapeType2D.Capsule)
            SegmentGeometry.Closest(a.Capsule.PointA, a.Capsule.PointB, b.Capsule.PointA, b.Capsule.PointB, out pa, out pb);
        else
        {
            Span<WideVector> va = stackalloc WideVector[8];
            Span<WideVector> vb = stackalloc WideVector[8];
            Gjk.Distance(va[..Core(a, va)], vb[..Core(b, vb)], out pa, out pb);
        }
        double ra = Margin(a), rb = Margin(b);
        var delta = pa - pb;
        double gap = Math.Sqrt(delta.Squared) - ra - rb;
        if (gap <= ContactTolerance && TryComputeManifold(a, b, out var m))
        {
            return new() { PointOnA = m.Point0.PointOnA, PointOnB = m.Point0.PointOnB, Normal = m.Normal };
        }

        var normal = delta.Squared > 0 ? delta.Unit : (WideVector)Vector2.UnitX;
        return new()
        {
            PointOnA = (pa - normal * ra).XY, PointOnB = (pb + normal * rb).XY,
            Normal = normal.XY, Distance = (float)Math.Max(0, gap)
        };
    }

    private static float Margin(in ColliderShape2D shape) => shape.Type switch
    {
        ShapeType2D.Capsule => shape.Capsule.Radius,
        ShapeType2D.Sphere => shape.Sphere.Radius,
        _ => 0
    };

    private static int Core(in ColliderShape2D shape, Span<WideVector> vertices)
    {
        if (shape.Type == ShapeType2D.Capsule)
        {
            vertices[0] = shape.Capsule.PointA;
            vertices[1] = shape.Capsule.PointB;
            return 2;
        }
        if (shape.Type == ShapeType2D.Sphere)
        {
            vertices[0] = shape.Sphere.Center;
            return 1;
        }
        var polygon = Polygon(shape);
        for (int i = 0; i < polygon.Count; i++)
            vertices[i] = polygon[i];
        return polygon.Count;
    }
}
