using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Alco;

public static partial class Collision2D
{
    /// <summary>Casts over [0, maxT]. Inside starts are ignored unless requested at fraction zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryRayCast(in Ray2D ray, in ColliderShape2D shape, out RaycastHit2D hit,
        float maxT = 1f, bool reportStartInside = false)
    {
        hit = default;
        if (!(maxT >= 0))
            return false;
        switch (shape.Type)
        {
            case ShapeType2D.Box:
                return RayBox(ray, shape, maxT, reportStartInside, out hit);
            case ShapeType2D.Sphere:
                return RaySphere(ray, shape.Sphere, maxT, reportStartInside, out hit);
            case ShapeType2D.Capsule:
                ref readonly var capsule = ref shape.Capsule;
                var core = SegmentGeometry.Project(ray.Origin, capsule.PointA, capsule.PointB).XY;
                if (Vector2.Distance(ray.Origin, core) < capsule.Radius)
                    return Inside(ray.Origin, shape, reportStartInside, out hit);
                return RayBoundary(ray, shape, maxT, out hit);
            case ShapeType2D.ConvexPolygon:
                ref readonly var polygon = ref shape.ConvexPolygon;
                if (polygon.Count < 3)
                    return false;
                for (int i = 0; i < polygon.Count; i++)
                    if (Vector2.Dot(ray.Origin - polygon[i], polygon.GetNormal(i)) >= 0)
                        return RayBoundary(ray, shape, maxT, out hit);
                return Inside(ray.Origin, shape, reportStartInside, out hit);
            default:
                return false;
        }
    }

    private static bool Inside(Vector2 origin, in ColliderShape2D shape, bool report, out RaycastHit2D hit)
    {
        hit = default;
        if (!report)
            return false;
        hit = new() { Point = origin, Normal = ClosestPoint(origin, shape).Normal, StartedInside = true };
        return true;
    }

    private static bool RaySphere(in Ray2D ray, in ShapeSphere2D sphere, float maxT, bool report,
        out RaycastHit2D hit)
    {
        hit = default;
        double radius = sphere.Radius;
        double x = (double)ray.Origin.X - sphere.Center.X;
        double y = (double)ray.Origin.Y - sphere.Center.Y;
        if (x * x + y * y < radius * radius)
        {
            if (!report || Vector2.Distance(ray.Origin, sphere.Center) >= sphere.Radius)
                return false;
            hit.Point = ray.Origin;
            hit.Normal = Radial(ray.Origin, sphere.Center, sphere.Radius, Vector2.UnitX).Normal;
            hit.StartedInside = true;
            return true;
        }

        double dx = ray.Displacement.X, dy = ray.Displacement.Y;
        double projection = -(x * dx + y * dy);
        double length = dx * dx + dy * dy;
        if (projection < 0 || length == 0)
            return false;

        // Project first to avoid cancellation on long, nearly tangent rays.
        double mid = projection / length;
        double mx = x + dx * mid, my = y + dy * mid;
        double chord = radius * radius - (mx * mx + my * my);
        if (chord < 0)
            return false;
        double half = Math.Sqrt(chord / length);
        double t = Math.Max(0, mid - half);
        if (!(t <= maxT))
            return false;
        hit.Fraction = (float)t;
        hit.Point = new((float)(ray.Origin.X + dx * t), (float)(ray.Origin.Y + dy * t));
        double scale = 1 / radius;
        hit.Normal = radius > 0
            ? new((float)((mx - dx * half) * scale), (float)((my - dy * half) * scale))
            : -((WideVector)ray.Displacement).Unit.XY;
        return true;
    }

    private static bool RayBox(in Ray2D ray, in ColliderShape2D shape, float maxT, bool report,
        out RaycastHit2D hit)
    {
        hit = default;
        ref readonly var box = ref shape.Box;
        var e = box.Extends;
        var inverse = math.inverse(box.Rotation);
        var local = math.rotate(inverse, ray.Origin - box.Center);
        if (MathF.Abs(local.X) < e.X && MathF.Abs(local.Y) < e.Y)
            return Inside(ray.Origin, shape, report, out hit);

        if (box.Rotation != Rotation2D.Identity)
        {
            var delta = math.rotate(inverse, ray.Displacement);
            // The polygon rounds its world vertices to float. Near-parallel rays
            // amplify that displacement, especially far from the world origin.
            float scale = MathF.Max(1, MathF.Max(MathF.Abs(box.Center.X) + e.X, MathF.Abs(box.Center.Y) + e.Y));
            float transverse = MathF.Min(MathF.Abs(delta.X), MathF.Abs(delta.Y));
            if (transverse < 0.002f * scale)
                return RayBoundary(ray, shape, maxT, out hit);

            var first = (-e - local) / delta;
            var last = (e - local) / delta;
            var near = Vector2.MinNative(first, last);
            var far = Vector2.MaxNative(first, last);
            int face = near.X > near.Y ? 0 : 1;
            float end = MathF.Min(far.X, far.Y);
            float start = near[face];
            // Close calls use the original world faces. The tolerance only selects
            // the precision of the test and never extends the accepted segment.
            float tolerance = 1e-4f * MathF.Max(1, MathF.Abs(start));
            if (MathF.Abs(start - end) <= tolerance || MathF.Abs(start - maxT) <= tolerance ||
                MathF.Abs(start) <= tolerance || MathF.Abs(near.X - near.Y) <= tolerance)
                return RayBoundary(ray, shape, maxT, out hit);
            if (!(start >= 0 && start <= end && start <= maxT))
                return false;
            Vector2 direction = default;
            direction[face] = delta[face] > 0 ? -1 : 1;
            hit.Normal = math.rotate(box.Rotation, direction);
            hit.Fraction = start;
            hit.Point = ray.Origin + ray.Displacement * start;
            return true;
        }

        // Preserve boundary coordinates by clipping the aligned faces in double precision.
        double enter = double.NegativeInfinity, exit = double.PositiveInfinity;
        int axis = -1;
        var min = box.Center - e;
        var max = box.Center + e;
        SegmentGeometry.Slab(ray.Origin.X, ray.Displacement.X, min.X, max.X, 0, ref enter, ref exit, ref axis);
        double xEntry = enter;
        SegmentGeometry.Slab(ray.Origin.Y, ray.Displacement.Y, min.Y, max.Y, 1, ref enter, ref exit, ref axis);
        if (!(enter >= 0 && enter <= exit && enter <= maxT) || axis < 0)
            return false;
        // At a shared corner the last entering edge in polygon order wins.
        if (xEntry == enter && (ray.Displacement.X > 0 || ray.Displacement.Y > 0))
            axis = 0;
        Vector2 normal = default;
        normal[axis] = ray.Displacement[axis] > 0 ? -1 : 1;
        hit.Normal = normal;
        hit.Fraction = (float)enter;
        hit.Point = ((WideVector)ray.Origin + (WideVector)ray.Displacement * enter).XY;
        return true;
    }

    private static bool RayBoundary(in Ray2D ray, in ColliderShape2D shape, float maxT, out RaycastHit2D hit)
    {
        hit = default;
        if (ray.Displacement == default ||
            !TryInflatedRay(ray.Origin, ray.Displacement, shape, 0, maxT, out double t, out var n))
            return false;

        hit = new()
        {
            Point = ((WideVector)ray.Origin + (WideVector)ray.Displacement * t).XY,
            Normal = n.XY,
            Fraction = (float)t
        };
        return true;
    }

    private static bool TryInflatedRay(WideVector origin, WideVector delta, in ColliderShape2D target,
        float radius, float maxT, out double time, out WideVector normal)
    {
        if (target.Type == ShapeType2D.Sphere)
            return SegmentGeometry.TryRaySphere(origin - target.Sphere.Center, delta,
                target.Sphere.Radius + radius, maxT, out time, out normal);

        if (target.Type == ShapeType2D.Capsule)
            return SegmentGeometry.TryRayCapsule(origin, delta, target.Capsule.PointA, target.Capsule.PointB,
                target.Capsule.Radius + radius, maxT, out time, out normal);

        time = maxT;
        normal = default;
        bool found = false;
        var polygon = Polygon(target);
        for (int i = 0; i < polygon.Count; i++)
        {
            WideVector vertex = polygon[i];
            var side = (WideVector)End(polygon, i) - vertex;
            // The offset line must be exactly tangent to its two corner circles.
            WideVector n = side.Squared > 0 ? new WideVector(side.Y, -side.X, 0).Unit : polygon.GetNormal(i);
            double approach = -n.Dot(delta);
            if (approach > 0)
            {
                double t = (n.Dot(origin - vertex) - radius) / approach;
                if (t >= 0 && t <= time)
                {
                    double along = (origin - vertex + delta * t).Dot(side);
                    if (along >= 0 && along <= side.Squared)
                    {
                        time = t;
                        normal = n;
                        if (radius > 0)
                            return true; // An entering face already lies on the convex offset boundary.
                        found = true;
                    }
                }
            }

            if (radius > 0 && SegmentGeometry.TryRaySphere(origin - vertex, delta, radius, time, out var cornerT, out var cornerN))
            {
                time = cornerT;
                normal = cornerN;
                found = true;
            }
        }
        return found;
    }

    /// <summary>Finds the first contact while translating A by displacement times t over [0, maxT].</summary>
    public static bool TryShapeCast(in ColliderShape2D shapeA, Vector2 displacement, in ColliderShape2D shapeB,
        out ShapeCastHit2D hit, float maxT = 1f)
    {
        hit = default;
        if (!(maxT >= 0) || shapeA.Type == ShapeType2D.None || shapeB.Type == ShapeType2D.None)
            return false;
        if (TryComputeManifold(shapeA, shapeB, out var m))
        {
            hit = new() { StartedOverlapping = true, Point = m.Point0.PointOnB, Normal = m.Normal };
            return true;
        }
        if (displacement == default || maxT == 0)
            return false;

        if (shapeA.Type == ShapeType2D.Sphere || shapeB.Type == ShapeType2D.Sphere)
        {
            bool flip = shapeA.Type != ShapeType2D.Sphere;
            var sphere = flip ? shapeB.Sphere : shapeA.Sphere;
            WideVector delta = flip ? -displacement : displacement;
            if (!TryInflatedRay(sphere.Center, delta, (flip ? ref shapeA : ref shapeB), sphere.Radius, maxT,
                    out double time, out var normal))
                return false;

            WideVector center = sphere.Center;
            var point = (flip ? center : center + delta * time) - normal * sphere.Radius;
            hit = new() { Point = point.XY, Normal = (flip ? -normal : normal).XY, Fraction = (float)time };
            return true;
        }

        if (shapeA.Type == ShapeType2D.Box && shapeB.Type == ShapeType2D.Box)
            return TryBoxCast(shapeA.Box, displacement, shapeB.Box, maxT, out hit);

        Span<WideVector> a = stackalloc WideVector[8];
        Span<WideVector> b = stackalloc WideVector[8];
        if (!Gjk.TryCast(a[..Core(shapeA, a)], b[..Core(shapeB, b)], displacement,
                Margin(shapeA) + Margin(shapeB), maxT, out var p, out var n, out double t))
            return false;

        hit = new() { Fraction = (float)t, Normal = n.XY, Point = (p + n * Margin(shapeB)).XY };
        return true;
    }

    private static double BoxRadius(in ShapeBox2D box, WideVector n) =>
        Math.Abs(n.Dot(math.rotate(box.Rotation, Vector2.UnitX))) * box.Extends.X +
        Math.Abs(n.Dot(math.rotate(box.Rotation, Vector2.UnitY))) * box.Extends.Y;

    private static bool TryBoxCast(in ShapeBox2D a, WideVector delta, in ShapeBox2D b,
        float maxT, out ShapeCastHit2D hit)
    {
        hit = default;
        WideVector relative = (WideVector)a.Center - b.Center;
        WideVector n = default;
        double lo = 0, hi = maxT;
        for (int i = 0; i < 4; i++)
        {
            WideVector axis = math.rotate(i < 2 ? a.Rotation : b.Rotation, (i & 1) == 0 ? Vector2.UnitX : Vector2.UnitY);
            double extent = BoxRadius(a, axis) + BoxRadius(b, axis);
            double slope = delta.Dot(axis);
            double previous = lo;
            if (!SegmentGeometry.Clip(relative.Dot(axis), slope, -extent, extent, ref lo, ref hi))
                return false;
            if (lo > previous)
                n = slope > 0 ? -axis : axis;
        }

        if (n.Squared == 0)
            return false;

        // Intersect the two supporting features along the tangent at entry. A vertex is
        // a zero-width interval, while two flush edges give their overlap midpoint.
        n = n.Unit;
        WideVector tangent = new(-n.Y, n.X, 0);
        SupportInterval(a, -n, tangent, out double a0, out double a1);
        SupportInterval(b, n, tangent, out double b0, out double b1);
        double shift = tangent.Dot(relative + delta * lo);
        double along = (Math.Max(a0 + shift, b0) + Math.Min(a1 + shift, b1)) * 0.5;
        var point = (WideVector)b.Center + n * BoxRadius(b, n) + tangent * along;
        hit = new() { Fraction = (float)lo, Point = point.XY, Normal = n.XY };
        return true;
    }

    private static void SupportInterval(in ShapeBox2D box, WideVector n, WideVector tangent,
        out double lo, out double hi)
    {
        lo = hi = 0;
        for (int i = 0; i < 2; i++)
        {
            WideVector axis = math.rotate(box.Rotation, i == 0 ? Vector2.UnitX : Vector2.UnitY);
            double projection = n.Dot(axis);
            double t = tangent.Dot(axis) * box.Extends[i];
            if (Math.Abs(projection) < 1e-12)
            {
                lo -= Math.Abs(t);
                hi += Math.Abs(t);
            }
            else
            {
                lo += Math.Sign(projection) * t;
                hi += Math.Sign(projection) * t;
            }
        }
    }

    /// <summary>Conservatively advances A about its center (vertex mean for polygons) over [0, maxT].</summary>
    public static bool TryRigidSweep(in ColliderShape2D shapeA, Vector2 deltaTranslation,
        float deltaRotationRadians, in ColliderShape2D shapeB, out ShapeCastHit2D hit, float maxT = 1f)
    {
        hit = default;
        if (!(maxT >= 0) || shapeA.Type == ShapeType2D.None || shapeB.Type == ShapeType2D.None)
            return false;
        float angle = deltaRotationRadians;
        if (angle == 0 || shapeA.Type == ShapeType2D.Sphere)
            return TryShapeCast(shapeA, deltaTranslation, shapeB, out hit, maxT);

        Span<WideVector> vertices = stackalloc WideVector[8];
        int count = Core(shapeA, vertices);
        Span<WideVector> target = stackalloc WideVector[8];
        int targetCount = Core(shapeB, target);
        WideVector mean = default;
        for (int i = 0; i < count; i++)
            mean += vertices[i];
        mean *= 1.0 / count;
        double radiusSquared = 0;
        for (int i = 0; i < count; i++)
            radiusSquared = Math.Max(radiusSquared, (vertices[i] - mean).Squared);

        // The isotropic margin is invariant under rotation. Only core vertices contribute.
        double radius = Math.Sqrt(radiusSquared);
        WideVector rotationAxis = new(0, 0, -1);
        Vector2 previousNormal = default;
        var pivot = mean.XY;
        double t = 0;
        for (int i = 0; i < 512; i++)
        {
            var rotation = Rotation2D.FromRadians(angle * (float)t);
            var offset = pivot - math.rotate(rotation, pivot) + deltaTranslation * (float)t;
            var moved = t == 0 ? shapeA : shapeA.Transform(new Transform2D(offset, rotation));
            var result = ComputeDistance(moved, shapeB);
            if (result.IsOverlapping || (t > 0 && result.Distance <= ContactTolerance))
            {
                // At machine precision the final witness difference may lose its direction.
                // Keep the last separating plane if the new direction fails the support test.
                var n = result.Normal;
                if (t > 0 && Vector2.Dot(moved.Support(-n) - shapeB.Support(n), n) < -4 * ContactTolerance)
                    n = previousNormal;
                hit = new()
                {
                    Fraction = (float)t, Point = result.PointOnB, Normal = n,
                    StartedOverlapping = t == 0
                };
                return true;
            }

            if (t >= maxT)
                return false;

            Core(moved, vertices);
            var center = pivot + deltaTranslation * (float)t;
            double step = RigidSweep.Step(vertices[..count], target[..targetCount], center, result.Normal,
                deltaTranslation, rotationAxis, angle, radius, result.Distance, maxT - t);
            if (!double.IsFinite(step))
                return false;
            previousNormal = result.Normal;
            t = Math.Min(t + step, maxT);
        }
        return false;
    }
}
