using System;
using System.Numerics;

namespace Alco;

public static partial class Collision3D
{
    /// <summary>Casts over [0, maxT]. Inside starts are ignored unless requested at fraction zero.</summary>
    public static bool TryRayCast(in Ray3D ray, in ColliderShape3D shape, out RaycastHit3D hit,
        float maxT = 1f, bool reportStartInside = false)
    {
        hit = default;
        if (maxT < 0 || shape.Type == ShapeType3D.None)
            return false;

        var closest = ClosestPoint(ray.Origin, shape);
        if (closest.IsInside)
        {
            if (!reportStartInside)
                return false;

            hit = new() { Point = ray.Origin, Normal = closest.Normal, StartedInside = true };
            return true;
        }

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

        if (radius == 0)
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
        float maxT, out ShapeCastHit3D hit)
    {
        hit = default;
        if (maxT < 0 || shapeA.Type == ShapeType3D.None || shapeB.Type == ShapeType3D.None)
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
    public static bool TryRigidSweep3D(in ColliderShape3D shapeA, Vector3 deltaTranslation,
        Quaternion deltaRotation, in ColliderShape3D shapeB, float maxT, out ShapeCastHit3D hit)
    {
        hit = default;
        if (maxT < 0 || shapeA.Type == ShapeType3D.None || shapeB.Type == ShapeType3D.None)
            return false;

        if (deltaRotation.W < 0)
            deltaRotation = -deltaRotation;
        var imaginary = new Vector3(deltaRotation.X, deltaRotation.Y, deltaRotation.Z);
        float length = imaginary.Length();
        float angle = 2 * MathF.Atan2(length, deltaRotation.W);
        if (angle == 0 || shapeA.Type == ShapeType3D.Sphere)
            return TryShapeCast(shapeA, deltaTranslation, shapeB, maxT, out hit);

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
