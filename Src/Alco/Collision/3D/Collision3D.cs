using System;
using System.Numerics;

namespace Alco;

/// <summary>Allocation-free convex queries. The unit normal points from target B toward query A.</summary>
public static partial class Collision3D
{
    private const float ContactTolerance = 1e-6f;

    /// <summary>Tests containment, including the boundary.</summary>
    public static bool TestOverlap(Vector3 point, in ColliderShape3D shape) => shape.Type switch
    {
        ShapeType3D.Sphere => CollisionUtility3D.PointSphere(point, shape.Sphere),
        ShapeType3D.Box => CollisionUtility3D.PointBox(point, shape.Box),
        _ => ClosestPoint(point, shape).SignedDistance <= 0
    };

    /// <summary>Tests containment, including the boundary.</summary>
    public static bool TestOverlap(in ColliderShape3D shape, Vector3 point) => TestOverlap(point, shape);

    /// <summary>Tests whether two closed shapes intersect.</summary>
    public static bool TestOverlap(in ColliderShape3D a, in ColliderShape3D b)
    {
        if (a.Type == ShapeType3D.Box && b.Type == ShapeType3D.Box)
            return a.Box.Rotation == Quaternion.Identity && b.Box.Rotation == Quaternion.Identity
                ? AlignedAxis(a.Box, b.Box, out _, out _)
                : TryBoxAxis(new(a.Box), new(b.Box), out _, out _);
        if (a.Type == ShapeType3D.Sphere)
            return SphereOverlap(a.Sphere, b);
        if (b.Type == ShapeType3D.Sphere)
            return SphereOverlap(b.Sphere, a);
        if (a.Type == ShapeType3D.Capsule && b.Type == ShapeType3D.Capsule)
        {
            SegmentGeometry.Closest(a.Capsule.PointA, a.Capsule.PointB, b.Capsule.PointA, b.Capsule.PointB,
                out var pa, out var pb);
            double radius = a.Capsule.Radius + b.Capsule.Radius;
            return (pa - pb).Squared <= radius * radius;
        }
        return TryComputeManifold(a, b, out _);
    }

    private static bool SphereOverlap(in ShapeSphere3D sphere, in ColliderShape3D other) => other.Type switch
    {
        ShapeType3D.Sphere => CollisionUtility3D.SphereSphere(sphere, other.Sphere),
        ShapeType3D.Box => CollisionUtility3D.BoxSphere(other.Box, sphere),
        ShapeType3D.Capsule => CapsuleSphere(other.Capsule, sphere),
        _ => ClosestPoint(sphere.Center, other).SignedDistance <= sphere.Radius
    };

    private static bool CapsuleSphere(in ShapeCapsule3D capsule, in ShapeSphere3D sphere)
    {
        var core = SegmentGeometry.Project(sphere.Center, capsule.PointA, capsule.PointB);
        return (float)Math.Sqrt((core - sphere.Center).Squared) <= sphere.Radius + capsule.Radius;
    }

    /// <summary>Returns the nearest boundary point, outward normal and signed distance.</summary>
    public static ClosestPointResult3D ClosestPoint(Vector3 point, in ColliderShape3D shape) =>
        ClosestPoint(point, shape, out _);

    private static ClosestPointResult3D ClosestPoint(Vector3 point, in ColliderShape3D shape, out uint feature)
    {
        feature = 1;
        switch (shape.Type)
        {
            case ShapeType3D.Box:
                return ClosestBox(point, shape.Box, out feature);
            case ShapeType3D.Sphere:
                return Radial(point, shape.Sphere.Center, shape.Sphere.Radius, Vector3.UnitX);
            case ShapeType3D.Capsule:
                ref readonly var capsule = ref shape.Capsule;
                var p = SegmentGeometry.Project(point, capsule.PointA, capsule.PointB).XYZ;
                feature = SegmentFeature(p, capsule);
                return Radial(point, p, capsule.Radius,
                    Vector3.DistanceSquared(point, p) == 0 ? Perpendicular(capsule.PointB - capsule.PointA) : default);
            default:
                return new() { SignedDistance = float.PositiveInfinity };
        }
    }

    private static ClosestPointResult3D Radial(Vector3 point, Vector3 center, float radius, Vector3 fallback)
    {
        var delta = point - center;
        float length = delta.Length();
        var n = length > 0 ? delta / length : fallback;
        return new() { Point = center + n * radius, Normal = n, SignedDistance = length - radius };
    }

    private static Vector3 Perpendicular(Vector3 v)
    {
        if (v == default)
            return Vector3.UnitX;
        var axis = MathF.Abs(v.X) < MathF.Abs(v.Y) ? Vector3.UnitX : Vector3.UnitY;
        return Vector3.Normalize(Vector3.Cross(v, axis));
    }

    private static uint SegmentFeature(Vector3 point, in ShapeCapsule3D capsule) =>
        point == capsule.PointA ? 1u : point == capsule.PointB ? 2u : 3u;

    private static ClosestPointResult3D ClosestBox(Vector3 point, in ShapeBox3D box, out uint feature)
    {
        var local = math.rotate(math.inverse(box.Rotation), point - box.Center);
        var e = box.Extends;
        var clamped = Vector3.Clamp(local, -e, e);
        var delta = local - clamped;
        float distance = delta.Length();
        Vector3 normal;
        feature = 0;
        if (distance > 0)
        {
            normal = delta / distance;
            for (int i = 0; i < 3; i++)
            {
                if (delta[i] != 0)
                    feature |= FaceBit(i, delta[i]);
            }
        }
        else
        {
            var gaps = e - Vector3.Abs(local);
            int axis = gaps.X <= gaps.Y ? 0 : 1;
            if (gaps.Z < gaps[axis]) axis = 2;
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
    public static bool TryComputeManifold(in ColliderShape3D a, in ColliderShape3D b, out ContactManifold3D manifold)
    {
        manifold = default;
        if (a.Type == ShapeType3D.None || b.Type == ShapeType3D.None)
            return false;

        if (a.Type == ShapeType3D.Sphere || b.Type == ShapeType3D.Sphere)
        {
            bool flip = a.Type != ShapeType3D.Sphere;
            var pair = SphereDistance(a, b, out uint feature);
            if (!pair.IsOverlapping)
                return false;

            var contact = Contact(pair.PointOnA, pair.PointOnB, pair.Normal, flip ? feature : 1, flip ? 1 : feature);
            manifold = new(pair.Normal, [contact]);
            return true;
        }
        if (a.Type == ShapeType3D.Capsule && b.Type == ShapeType3D.Capsule)
            return TryCapsules(a.Capsule, b.Capsule, out manifold);
        if (a.Type == ShapeType3D.Capsule)
            return TryCapsuleBox(a.Capsule, new(b.Box), false, out manifold);
        if (b.Type == ShapeType3D.Capsule)
            return TryCapsuleBox(b.Capsule, new(a.Box), true, out manifold);

        if (a.Box.Rotation == Quaternion.Identity && b.Box.Rotation == Quaternion.Identity)
        {
            return AlignedAxis(a.Box, b.Box, out var normal, out int axis) &&
                TryClipFaces(new(a.Box), new(b.Box), axis, -normal, true, out manifold);
        }
        return TryBoxes(new(a.Box), new(b.Box), out manifold);
    }

    // Each half of the ID describes one local feature. Swapping the shapes swaps the halves.
    private static ContactPoint3D Contact(Vector3 a, Vector3 b, Vector3 normal, uint idA, uint idB, bool flip = false) =>
        new()
        {
            PointOnA = flip ? b : a,
            PointOnB = flip ? a : b,
            Depth = MathF.Max(0, Vector3.Dot(b - a, normal)),
            FeatureId = flip ? (idB << 16) | idA : (idA << 16) | idB
        };

    private static bool TryCapsules(in ShapeCapsule3D a, in ShapeCapsule3D b, out ContactManifold3D manifold)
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
        Vector3 n;
        if (delta.Squared > 1e-20)
            n = delta.Unit.XYZ;
        else if (!parallel && Vector3.Cross(axisA, axisB).LengthSquared() > 1e-14f * axisA.LengthSquared() * axisB.LengthSquared())
            n = Vector3.Normalize(Vector3.Cross(axisA, axisB));
        else
            n = Perpendicular(axisA == default ? axisB : axisA);

        if (parallel)
        {
            var first = CapsulePair(lo.XYZ, SegmentGeometry.Project(lo, b.PointA, b.PointB).XYZ, a, b, n);
            var last = CapsulePair(hi.XYZ, SegmentGeometry.Project(hi, b.PointA, b.PointB).XYZ, a, b, n);
            manifold = new(n, [first, last]);
            return true;
        }

        manifold = new(n, [CapsulePair(x.XYZ, y.XYZ, a, b, n)]);
        return true;
    }

    private static ContactPoint3D CapsulePair(Vector3 p, Vector3 q, in ShapeCapsule3D a, in ShapeCapsule3D b, Vector3 n) =>
        Contact(p - n * a.Radius, q + n * b.Radius, n, SegmentFeature(p, a), SegmentFeature(q, b));

    private static DistanceResult3D SphereDistance(in ColliderShape3D a, in ColliderShape3D b, out uint feature)
    {
        bool flip = a.Type != ShapeType3D.Sphere;
        var sphere = flip ? b.Sphere : a.Sphere;
        ref readonly var target = ref (flip ? ref a : ref b);
        Vector3 normal, point;
        float gap;
        if (target.Type is ShapeType3D.Sphere or ShapeType3D.Capsule)
        {
            bool isSphere = target.Type == ShapeType3D.Sphere;
            ref readonly var c = ref target.Capsule;
            WideVector center = isSphere ? target.Sphere.Center :
                SegmentGeometry.Project(sphere.Center, c.PointA, c.PointB);
            var delta = (WideVector)sphere.Center - center;
            float radius = Margin(target);
            // Add the radii before subtracting. Subtracting them separately can lose exact contact.
            double distance = Math.Sqrt(delta.Squared);
            gap = (float)distance - (sphere.Radius + radius);
            normal = distance > 0 ? (delta * (1 / distance)).XYZ :
                isSphere ? Vector3.UnitX : Perpendicular(c.PointB - c.PointA);
            point = center.XYZ + normal * radius;
            feature = isSphere ? 1 : SegmentFeature(center.XYZ, c);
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
    public static DistanceResult3D ComputeDistance(in ColliderShape3D a, in ColliderShape3D b)
    {
        if (a.Type == ShapeType3D.None || b.Type == ShapeType3D.None)
            return new() { Distance = float.PositiveInfinity };

        if (a.Type == ShapeType3D.Sphere || b.Type == ShapeType3D.Sphere)
            return SphereDistance(a, b, out _);

        WideVector pa, pb;
        if (a.Type == ShapeType3D.Capsule && b.Type == ShapeType3D.Capsule)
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

        var normal = delta.Squared > 0 ? delta.Unit : (WideVector)Vector3.UnitX;
        return new()
        {
            PointOnA = (pa - normal * ra).XYZ, PointOnB = (pb + normal * rb).XYZ,
            Normal = normal.XYZ, Distance = (float)Math.Max(0, gap)
        };
    }

    private static float Margin(in ColliderShape3D shape) => shape.Type switch
    {
        ShapeType3D.Capsule => shape.Capsule.Radius,
        ShapeType3D.Sphere => shape.Sphere.Radius,
        _ => 0
    };

    private static int Core(in ColliderShape3D shape, Span<WideVector> vertices)
    {
        if (shape.Type == ShapeType3D.Capsule)
        {
            vertices[0] = shape.Capsule.PointA;
            vertices[1] = shape.Capsule.PointB;
            return 2;
        }
        if (shape.Type == ShapeType3D.Sphere)
        {
            vertices[0] = shape.Sphere.Center;
            return 1;
        }
        var frame = new BoxFrame(shape.Box);
        for (int i = 0; i < 8; i++)
            vertices[i] = frame.Vertex(i);
        return 8;
    }
}
