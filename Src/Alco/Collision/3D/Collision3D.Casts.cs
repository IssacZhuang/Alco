using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Alco;

public static partial class Collision3D
{
    /// <summary>Casts over [0, maxT]. Inside starts are ignored unless requested at fraction zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryRayCast(in Ray3D ray, in ColliderShape3D shape, out RaycastHit3D hit,
        float maxT = 1f, bool reportStartInside = false)
    {
        hit = default;
        if (!(maxT >= 0))
            return false;
        switch (shape.Type)
        {
            case ShapeType3D.Box:
                return RayBox(ray, shape, maxT, reportStartInside, out hit);
            case ShapeType3D.Sphere:
                return RaySphere(ray, shape.Sphere, maxT, reportStartInside, out hit);
            case ShapeType3D.Capsule:
                ref readonly var capsule = ref shape.Capsule;
                var core = SegmentGeometry.Project(ray.Origin, capsule.PointA, capsule.PointB).XYZ;
                if (Vector3.Distance(ray.Origin, core) < capsule.Radius)
                    return Inside(ray.Origin, shape, reportStartInside, out hit);
                return RayBoundary(ray, shape, maxT, out hit);
            default:
                return false;
        }
    }

    private static bool Inside(Vector3 origin, in ColliderShape3D shape, bool report, out RaycastHit3D hit)
    {
        hit = default;
        if (!report)
            return false;
        hit = new() { Point = origin, Normal = ClosestPoint(origin, shape).Normal, StartedInside = true };
        return true;
    }

    private static bool RaySphere(in Ray3D ray, in ShapeSphere3D sphere, float maxT, bool report,
        out RaycastHit3D hit)
    {
        hit = default;
        double radius = sphere.Radius;
        double x = (double)ray.Origin.X - sphere.Center.X;
        double y = (double)ray.Origin.Y - sphere.Center.Y;
        double z = (double)ray.Origin.Z - sphere.Center.Z;
        if (x * x + y * y + z * z < radius * radius)
        {
            if (!report || Vector3.Distance(ray.Origin, sphere.Center) >= sphere.Radius)
                return false;
            hit.Point = ray.Origin;
            hit.Normal = Radial(ray.Origin, sphere.Center, sphere.Radius, Vector3.UnitX).Normal;
            hit.StartedInside = true;
            return true;
        }

        double dx = ray.Displacement.X, dy = ray.Displacement.Y, dz = ray.Displacement.Z;
        double projection = -(x * dx + y * dy + z * dz);
        double length = dx * dx + dy * dy + dz * dz;
        if (projection < 0 || length == 0)
            return false;

        // Project first to avoid cancellation on long, nearly tangent rays.
        double mid = projection / length;
        double mx = x + dx * mid, my = y + dy * mid, mz = z + dz * mid;
        double chord = radius * radius - (mx * mx + my * my + mz * mz);
        if (chord < 0)
            return false;
        double half = Math.Sqrt(chord / length);
        double t = Math.Max(0, mid - half);
        if (!(t <= maxT))
            return false;
        hit.Fraction = (float)t;
        hit.Point = new((float)(ray.Origin.X + dx * t), (float)(ray.Origin.Y + dy * t), (float)(ray.Origin.Z + dz * t));
        double scale = 1 / radius;
        hit.Normal = radius > 0
            ? new((float)((mx - dx * half) * scale), (float)((my - dy * half) * scale), (float)((mz - dz * half) * scale))
            : -((WideVector)ray.Displacement).Unit.XYZ;
        return true;
    }

    private static bool RayBox(in Ray3D ray, in ColliderShape3D shape, float maxT, bool report,
        out RaycastHit3D hit)
    {
        hit = default;
        ref readonly var box = ref shape.Box;
        var e = box.Extends;
        var inverse = math.inverse(box.Rotation);
        var local = math.rotate(inverse, ray.Origin - box.Center);
        if (MathF.Abs(local.X) < e.X && MathF.Abs(local.Y) < e.Y && MathF.Abs(local.Z) < e.Z)
            return Inside(ray.Origin, shape, report, out hit);

        if (box.Rotation != Quaternion.Identity)
        {
            var delta = math.rotate(inverse, ray.Displacement);
            if (MathF.Abs(delta.X) < 1e-6f || MathF.Abs(delta.Y) < 1e-6f || MathF.Abs(delta.Z) < 1e-6f)
                return RayBoundary(ray, shape, maxT, out hit);

            var first = (-e - local) / delta;
            var last = (e - local) / delta;
            var near = Vector3.MinNative(first, last);
            var far = Vector3.MaxNative(first, last);
            int face = near.X > near.Y ? 0 : 1;
            if (near.Z >= near[face])
                face = 2;
            float end = MathF.Min(far.X, MathF.Min(far.Y, far.Z));
            float start = near[face];
            // Close calls use the original world faces. The tolerance only selects
            // the precision of the test and never extends the accepted segment.
            float tolerance = 1e-5f * MathF.Max(1, MathF.Abs(start));
            if (MathF.Abs(start - end) <= tolerance || MathF.Abs(start - maxT) <= tolerance ||
                MathF.Abs(start) <= tolerance)
                return RayBoundary(ray, shape, maxT, out hit);
            if (!(start >= 0 && start <= end && start <= maxT))
                return false;
            Vector3 direction = default;
            direction[face] = delta[face] > 0 ? -1 : 1;
            hit.Normal = math.rotate(box.Rotation, direction);
            hit.Fraction = start;
            hit.Point = ray.Origin + ray.Displacement * start;
            return true;
        }

        // Preserve boundary coordinates by clipping the aligned faces in double precision.
        double enter = double.NegativeInfinity, exit = double.PositiveInfinity;
        int axis = -1;
        var origin = (WideVector)ray.Origin - box.Center;
        SegmentGeometry.Slab(origin.X, ray.Displacement.X, -e.X, e.X, 0, ref enter, ref exit, ref axis);
        SegmentGeometry.Slab(origin.Y, ray.Displacement.Y, -e.Y, e.Y, 1, ref enter, ref exit, ref axis);
        SegmentGeometry.Slab(origin.Z, ray.Displacement.Z, -e.Z, e.Z, 2, ref enter, ref exit, ref axis);
        if (!(enter >= 0 && enter <= exit && enter <= maxT) || axis < 0)
            return false;
        Vector3 normal = default;
        normal[axis] = ray.Displacement[axis] > 0 ? -1 : 1;
        hit.Normal = normal;
        hit.Fraction = (float)enter;
        hit.Point = ((WideVector)ray.Origin + (WideVector)ray.Displacement * enter).XYZ;
        return true;
    }

    private static bool RayBoundary(in Ray3D ray, in ColliderShape3D shape, float maxT, out RaycastHit3D hit)
    {
        hit = default;
        if (ray.Displacement == default ||
            !TryInflatedRay(ray.Origin, ray.Displacement, shape, 0, maxT, out double t, out var n))
            return false;

        hit = new()
        {
            Point = ((WideVector)ray.Origin + (WideVector)ray.Displacement * t).XYZ,
            Normal = n.XYZ,
            Fraction = (float)t
        };
        return true;
    }

    private static bool TryInflatedRay(WideVector origin, WideVector delta, in ColliderShape3D target,
        float radius, float maxT, out double time, out WideVector normal)
    {
        if (target.Type == ShapeType3D.Sphere)
            return SegmentGeometry.TryRaySphere(origin - target.Sphere.Center, delta,
                target.Sphere.Radius + radius, maxT, out time, out normal);

        if (target.Type == ShapeType3D.Capsule)
            return SegmentGeometry.TryRayCapsule(origin, delta, target.Capsule.PointA, target.Capsule.PointB,
                target.Capsule.Radius + radius, maxT, out time, out normal);

        time = maxT;
        normal = default;
        bool found = false;
        var box = new BoxFrame(target.Box);
        // Use one orthonormal frame for planes, cylinders and corners. Even a small
        // length error can put an inward-facing part of a cylinder ahead of its face.
        WideVector x = ((WideVector)box[0]).Unit;
        WideVector z = x.Cross(box[1]).Unit;
        Span<WideVector> axes = [x, z.Cross(x), z];
        var relative = origin - box.Center;
        for (int i = 0; i < 3; i++)
        {
            WideVector axis = axes[i];
            double slope = delta.Dot(axis);
            if (slope == 0)
                continue;

            var n = slope > 0 ? -axis : axis;
            double t = (relative.Dot(n) - box.Extent[i] - radius) / Math.Abs(slope);
            if (t < 0 || t > time)
                continue;

            var p = relative + delta * t;
            int u = (i + 1) % 3, v = (i + 2) % 3;
            if (Math.Abs(p.Dot(axes[u])) > box.Extent[u] || Math.Abs(p.Dot(axes[v])) > box.Extent[v])
                continue;

            time = t;
            normal = n;
            found = true;
        }

        // A point on an approaching face is already the unique convex entry.
        if (found || radius == 0)
            return found;

        // Each corner contributes a sphere. Visit each of the twelve finite cylinders once.
        for (int i = 0; i < 8; i++)
        {
            var vertex = (WideVector)box.Center;
            for (int j = 0; j < 3; j++)
                vertex += axes[j] * ((i & (1 << j)) == 0 ? -box.Extent[j] : box.Extent[j]);
            if (SegmentGeometry.TryRaySphere(origin - vertex, delta, radius, time, out double t, out var n))
            {
                time = t;
                normal = n;
                found = true;
            }
            for (int j = 0; j < 3; j++)
            {
                if ((i & (1 << j)) != 0)
                    continue;
                if (!SegmentGeometry.TryRayCylinder(origin, delta, vertex, vertex + axes[j] * (2 * box.Extent[j]),
                        radius, time, out t, out n))
                    continue;

                time = t;
                normal = n;
                found = true;
            }
        }
        return found;
    }

    /// <summary>Finds the first contact while translating A by displacement times t over [0, maxT].</summary>
    public static bool TryShapeCast(in ColliderShape3D shapeA, Vector3 displacement, in ColliderShape3D shapeB,
        out ShapeCastHit3D hit, float maxT = 1f)
    {
        hit = default;
        if (!(maxT >= 0) || shapeA.Type == ShapeType3D.None || shapeB.Type == ShapeType3D.None)
            return false;
        if (TryComputeManifold(shapeA, shapeB, out var m))
        {
            hit = new() { StartedOverlapping = true, Point = m.Point0.PointOnB, Normal = m.Normal };
            return true;
        }
        if (displacement == default || maxT == 0)
            return false;

        if (shapeA.Type == ShapeType3D.Sphere || shapeB.Type == ShapeType3D.Sphere)
        {
            bool flip = shapeA.Type != ShapeType3D.Sphere;
            var sphere = flip ? shapeB.Sphere : shapeA.Sphere;
            WideVector delta = flip ? -displacement : displacement;
            if (!TryInflatedRay(sphere.Center, delta, (flip ? ref shapeA : ref shapeB), sphere.Radius, maxT,
                    out double time, out var normal))
                return false;

            WideVector center = sphere.Center;
            var point = (flip ? center : center + delta * time) - normal * sphere.Radius;
            hit = new() { Point = point.XYZ, Normal = (flip ? -normal : normal).XYZ, Fraction = (float)time };
            return true;
        }

        Span<WideVector> a = stackalloc WideVector[8];
        Span<WideVector> b = stackalloc WideVector[8];
        if (!Gjk.TryCast(a[..Core(shapeA, a)], b[..Core(shapeB, b)], displacement,
                Margin(shapeA) + Margin(shapeB), maxT, out var p, out var n, out double t))
            return false;

        hit = new() { Fraction = (float)t, Normal = n.XYZ, Point = (p + n * Margin(shapeB)).XYZ };
        return true;
    }

    /// <summary>Conservatively advances A about its center along the shortest quaternion arc over [0, maxT].</summary>
    public static bool TryRigidSweep(in ColliderShape3D shapeA, Vector3 deltaTranslation,
        Quaternion deltaRotation, in ColliderShape3D shapeB, out ShapeCastHit3D hit, float maxT = 1f)
    {
        hit = default;
        if (!(maxT >= 0) || shapeA.Type == ShapeType3D.None || shapeB.Type == ShapeType3D.None)
            return false;

        if (deltaRotation.W < 0)
            deltaRotation = -deltaRotation;
        var imaginary = new Vector3(deltaRotation.X, deltaRotation.Y, deltaRotation.Z);
        float length = imaginary.Length();
        float angle = 2 * MathF.Atan2(length, deltaRotation.W);
        if (angle == 0 || shapeA.Type == ShapeType3D.Sphere)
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
        WideVector rotationAxis = imaginary / length;
        Vector3 previousNormal = default;
        var pivot = mean.XYZ;
        double t = 0;
        for (int i = 0; i < 512; i++)
        {
            var rotation = Quaternion.CreateFromAxisAngle(imaginary / length, angle * (float)t);
            var offset = pivot - math.rotate(rotation, pivot) + deltaTranslation * (float)t;
            var moved = t == 0 ? shapeA : shapeA.Transform(new Transform3D(offset, rotation));
            var result = ComputeDistance(moved, shapeB);
            if (result.IsOverlapping || (t > 0 && result.Distance <= ContactTolerance))
            {
                // At machine precision the final witness difference may lose its direction.
                // Keep the last separating plane if the new direction fails the support test.
                var n = result.Normal;
                if (t > 0 && Vector3.Dot(moved.Support(-n) - shapeB.Support(n), n) < -4 * ContactTolerance)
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
