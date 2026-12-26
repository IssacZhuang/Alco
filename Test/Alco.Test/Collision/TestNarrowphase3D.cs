using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Alco.Test.Collision;

/// <summary>Geometry, witness, sweep and allocation contracts for the 3D narrowphase.</summary>
public class TestNarrowphase3D
{
    private static readonly Vector3 X = Vector3.UnitX;
    private static readonly Vector3 Y = Vector3.UnitY;
    private const float Epsilon = 2e-5f;

    private static ColliderShape3D Shape(ShapeType3D type, Vector3 center) => type switch
    {
        ShapeType3D.Sphere => new ShapeSphere3D(center, 1),
        ShapeType3D.Box => new ShapeBox3D(center, new Vector3(2)),
        ShapeType3D.Capsule => new ShapeCapsule3D(center - Y * 0.5f, center + Y * 0.5f, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static void Near(Vector3 actual, Vector3 expected, float tolerance = Epsilon) =>
        Assert.That(Vector3.Distance(actual, expected), Is.LessThanOrEqualTo(tolerance), $"{actual} vs {expected}");

    private static void Check(in ColliderShape3D a, in ColliderShape3D b, in ContactManifold3D m)
    {
        Assert.That(m.PointCount, Is.InRange(1, 4));
        Assert.That(m.Normal.Length(), Is.EqualTo(1).Within(Epsilon));
        float max = 0;
        Vector3 mean = default;
        for (int i = 0; i < m.PointCount; i++)
        {
            var p = m[i];
            Assert.That(p.Depth, Is.GreaterThanOrEqualTo(0));
            Near(p.PointOnB - p.PointOnA, p.Depth * m.Normal);
            Near(p.Point, (p.PointOnA + p.PointOnB) * 0.5f);
            Assert.That(Collision3D.ClosestPoint(p.PointOnA, a).SignedDistance, Is.Zero.Within(Epsilon));
            Assert.That(Collision3D.ClosestPoint(p.PointOnB, b).SignedDistance, Is.Zero.Within(Epsilon));
            for (int j = 0; j < i; j++)
                Assert.That(p.FeatureId, Is.Not.EqualTo(m[j].FeatureId));
            max = MathF.Max(max, p.Depth);
            mean += p.Point;
        }
        Near(m.CenterPoint, mean / m.PointCount);
        Assert.That(m.MaxDepth, Is.EqualTo(max));
    }

    /// <summary>Checks closed overlap, separating direction, surface witnesses and persistent features.</summary>
    [Test]
    public void Contacts(
        [Values(ShapeType3D.Sphere, ShapeType3D.Box, ShapeType3D.Capsule)] ShapeType3D first,
        [Values(ShapeType3D.Sphere, ShapeType3D.Box, ShapeType3D.Capsule)] ShapeType3D second)
    {
        var a = Shape(first, 1.75f * X);
        var b = Shape(second, default);
        Assert.That(Collision3D.TestOverlap(a, b), Is.True);
        Assert.That(Collision3D.TestOverlap(Shape(first, 2 * X), b), Is.True);
        Assert.That(Collision3D.TryComputeManifold(a, b, out var m), Is.True);
        Assert.That(Collision3D.TryComputeManifold(b, a, out var reverse), Is.True);
        Assert.That(Collision3D.TryComputeManifold(Shape(first, 1.7501f * X), b, out var moved), Is.True);
        Check(a, b, m);
        Check(b, a, reverse);
        Near(m.Normal, X);
        Near(reverse.Normal, -X);
        Assert.That(m.MaxDepth, Is.EqualTo(0.25f).Within(Epsilon));
        int expected = first == ShapeType3D.Sphere || second == ShapeType3D.Sphere ? 1 :
            first == ShapeType3D.Capsule || second == ShapeType3D.Capsule ? 2 : 4;
        Assert.That(m.PointCount, Is.EqualTo(expected));
        Assert.That(reverse.PointCount, Is.EqualTo(expected));
        Assert.That(moved.PointCount, Is.EqualTo(expected));
        for (int i = 0; i < expected; i++)
        {
            Assert.That(moved[i].FeatureId, Is.EqualTo(m[i].FeatureId));
            bool matched = false;
            for (int j = 0; j < expected; j++)
                matched |= Vector3.Distance(m[i].PointOnA, reverse[j].PointOnB) < Epsilon &&
                           Vector3.Distance(m[i].PointOnB, reverse[j].PointOnA) < Epsilon;
            Assert.That(matched, Is.True);
        }
        var distance = Collision3D.ComputeDistance(a, b);
        Assert.That(distance.IsOverlapping, Is.True);
        Near(distance.Normal, X);
        Near(distance.PointOnB - distance.PointOnA, 0.25f * X);
    }

    /// <summary>Verifies separation, bounded casts, initial overlap and the translational rigid sweep.</summary>
    [Test]
    public void DistanceAndCasts(
        [Values(ShapeType3D.Sphere, ShapeType3D.Box, ShapeType3D.Capsule)] ShapeType3D first,
        [Values(ShapeType3D.Sphere, ShapeType3D.Box, ShapeType3D.Capsule)] ShapeType3D second)
    {
        var a = Shape(first, -5 * X);
        var b = Shape(second, default);
        Assert.That(Collision3D.TestOverlap(a, b), Is.False);
        Assert.That(Collision3D.TryComputeManifold(a, b, out _), Is.False);
        var distance = Collision3D.ComputeDistance(a, b);
        Assert.That(distance.IsOverlapping, Is.False);
        Assert.That(distance.Distance, Is.EqualTo(3).Within(Epsilon));
        Near(distance.Normal, -X);
        Near(distance.PointOnA - distance.PointOnB, -3 * X);
        Assert.That(Collision3D.TryShapeCast(a, 10 * X, b, out _, 0.299f), Is.False);
        Assert.That(Collision3D.TryShapeCast(a, -X, b, out _, 1), Is.False);
        Assert.That(Collision3D.TryShapeCast(a, 10 * X, b, out var hit, 1), Is.True);
        Assert.That(hit.StartedOverlapping, Is.False);
        Assert.That(hit.Fraction, Is.EqualTo(0.3f).Within(Epsilon));
        Near(hit.Normal, -X);
        Assert.That(hit.Point.X, Is.EqualTo(-1).Within(Epsilon));
        Assert.That(Collision3D.ClosestPoint(hit.Point, b).SignedDistance, Is.Zero.Within(Epsilon));
        Assert.That(Collision3D.ClosestPoint(hit.Point, Shape(first, -2 * X)).SignedDistance, Is.Zero.Within(Epsilon));
        Assert.That(Collision3D.TryRigidSweep(a, 10 * X, Quaternion.Identity, b, out var rigid, 1), Is.True);
        Assert.That(rigid.Fraction, Is.EqualTo(hit.Fraction).Within(Epsilon));

        Assert.That(Collision3D.TryShapeCast(Shape(first, -1.9f * X), default, b, out hit, 1), Is.True);
        Assert.That(hit.StartedOverlapping, Is.True);
        Assert.That(hit.Fraction, Is.Zero);
        Near(hit.Normal, -X);
        Assert.That(Collision3D.TryShapeCast(Shape(first, -50000 * X), 100000 * X, b, out hit, 1), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.49998f).Within(1e-7));
        Assert.That(hit.Point.X, Is.EqualTo(-1).Within(Epsilon));
    }

    /// <summary>Compares time of impact with an independent scan and checks both surfaces at impact.</summary>
    [Test]
    public void ObliqueSweep(
        [Values(ShapeType3D.Sphere, ShapeType3D.Box, ShapeType3D.Capsule)] ShapeType3D first,
        [Values(ShapeType3D.Sphere, ShapeType3D.Box, ShapeType3D.Capsule)] ShapeType3D second)
    {
        var a = Shape(first, default).Transform(new Transform3D(-5 * X + 0.62f * Y, math.quaternion(15, -17, 23)));
        var b = Shape(second, default).Transform(new Transform3D(Vector3.Zero, math.quaternion(-12, 24, -37)));
        var delta = X * 9 - Y * 0.4f;
        Assert.That(Collision3D.TryShapeCast(a, delta, b, out var hit, 1), Is.True);
        Assert.That(hit.Normal.Length(), Is.EqualTo(1).Within(Epsilon));
        Assert.That(Vector3.Dot(delta, hit.Normal), Is.LessThan(0));
        var atHit = a.Transform(new Transform3D(delta * hit.Fraction));
        Assert.That(Collision3D.ClosestPoint(hit.Point, atHit).SignedDistance, Is.Zero.Within(Epsilon));
        Assert.That(Collision3D.ClosestPoint(hit.Point, b).SignedDistance, Is.Zero.Within(Epsilon));
        const float step = 0.0005f;
        for (int i = 0; i <= 2000; i++)
        {
            if (!Collision3D.TestOverlap(a.Transform(new Transform3D(delta * (i * step))), b))
                continue;
            Assert.That(i * step - hit.Fraction, Is.InRange(-Epsilon, step + Epsilon));
            return;
        }
        Assert.Fail("Sweep reported contact where the scan found none.");
    }

    /// <summary>Verifies signed distances, support points, closed containment and ray entry semantics.</summary>
    [Test]
    public void PointAndRay([Values(ShapeType3D.Sphere, ShapeType3D.Box, ShapeType3D.Capsule)] ShapeType3D type)
    {
        var s = Shape(type, default);
        Assert.That(s.Support(X).X, Is.EqualTo(1).Within(Epsilon));
        Assert.That(s.GetBoundingBox().Min.X, Is.EqualTo(-1).Within(Epsilon));
        foreach (float x in new[] { 0.75f, 1, 1.5f })
        {
            var p = Collision3D.ClosestPoint(x * X, s);
            Assert.That(p.SignedDistance, Is.EqualTo(x - 1).Within(Epsilon));
            Assert.That(p.IsInside, Is.EqualTo(x < 1));
            Assert.That(Collision3D.TestOverlap(x * X, s), Is.EqualTo(x <= 1));
            Near(p.Point, X);
            Near(p.Normal, X);
        }
        var ray = new Ray3D(-3 * X, 4 * X);
        Assert.That(Collision3D.TryRayCast(ray, s, out var hit, 0.5f), Is.True);
        Assert.That(hit.StartedInside, Is.False);
        Assert.That(hit.Fraction, Is.EqualTo(0.5f).Within(Epsilon));
        Near(hit.Normal, -X);
        Near(hit.Point, -X);
        Assert.That(Collision3D.TryRayCast(ray, s, out _, 0.49f), Is.False);
        ray.Origin += type == ShapeType3D.Capsule ? 1.5f * Y : Y;
        Assert.That(Collision3D.TryRayCast(ray, s, out hit), Is.True);
        Assert.That(hit.Normal.Length(), Is.EqualTo(1).Within(Epsilon));
        ray.Origin += Y * 0.01f;
        Assert.That(Collision3D.TryRayCast(ray, s, out _), Is.False);
        ray.Origin = 0.75f * X;
        Assert.That(Collision3D.TryRayCast(ray, s, out _), Is.False);
        Assert.That(Collision3D.TryRayCast(ray, s, out hit, reportStartInside: true), Is.True);
        Assert.That(hit.StartedInside, Is.True);
        Assert.That(hit.Fraction, Is.Zero);
        Near(hit.Point, ray.Origin);
        Near(hit.Normal, X);
    }

    /// <summary>Exercises zero-length cores, coincident centers, empty shapes and interior sphere fallback.</summary>
    [Test]
    public void Degeneracies()
    {
        var c = ColliderShape3D.CreateCapsule(default, default, 1);
        var s = Shape(ShapeType3D.Sphere, default);
        Assert.That(Collision3D.TryComputeManifold(c, c, out var m), Is.True);
        Check(c, c, m);
        Assert.That(m.MaxDepth, Is.EqualTo(2));
        Assert.That(Collision3D.TryComputeManifold(s, s, out m), Is.True);
        Check(s, s, m);
        Assert.That(Collision3D.TryRayCast(new Ray3D(-2 * X, 4 * X), c, out var hit), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.25f));
        Assert.That(Collision3D.TryRayCast(default, c, out _), Is.False);
        Assert.That(Collision3D.TestOverlap(default(ColliderShape3D), c), Is.False);
        Assert.That(Collision3D.TryShapeCast(default, X, c, out _, 1), Is.False);
        var small = ColliderShape3D.CreateSphere(0.3f * X, 0.1f);
        var target = ColliderShape3D.CreateSphere(default, 0.2f);
        Assert.That(Collision3D.TestOverlap(small, target), Is.True);
        Assert.That(Collision3D.TryComputeManifold(small, target, out m), Is.True);
        Assert.That(Collision3D.ComputeDistance(small, target).IsOverlapping, Is.True);
        Check(small, target, m);
        Assert.That(m.MaxDepth, Is.Zero.Within(Epsilon));

        var box = Shape(ShapeType3D.Box, default);
        var inner = ColliderShape3D.CreateSphere(Y * 0.75f, 0.1f);
        Assert.That(Collision3D.TryComputeManifold(inner, box, out m), Is.True);
        Check(inner, box, m);
        Near(m.Normal, Y);
        Assert.That(m.MaxDepth, Is.EqualTo(0.35f).Within(Epsilon));
    }

    /// <summary>Distinguishes a rounded corner from a square expansion and checks its surface normal.</summary>
    [Test]
    public void RoundedBox()
    {
        var box = Shape(ShapeType3D.Box, default);
        var sphere = ColliderShape3D.CreateSphere(-4 * X + 1.4f * Y, 0.5f);
        Assert.That(Collision3D.TryShapeCast(sphere, X * 5, box, out var hit, 1), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.54f).Within(Epsilon));
        Near(hit.Point, Y - X);
        Near(hit.Normal, -0.6f * X + 0.8f * Y);
        Assert.That(Collision3D.TryShapeCast(sphere, X * 5, box, out _, 0.53f), Is.False);
        var reverse = Collision3D.TryShapeCast(box, -X * 5, sphere, out var back, 1);
        Assert.That(reverse, Is.True);
        Near(back.Normal, -hit.Normal);
        Near(back.Point, hit.Point - 5 * X * hit.Fraction);
    }

    /// <summary>Rotates an offset long box into a wall and verifies the first contact pose.</summary>
    [Test]
    public void AngularSweep()
    {
        var pivot = 5 * X - 2 * Y;
        var rod = ColliderShape3D.CreateBox(pivot, new Vector3(4, 0.2f, 0.2f));
        var wall = ColliderShape3D.CreateBox(pivot + Y * 1.6f, new Vector3(6, 0.2f, 1));
        var rotation = math.quaternion(0, 0, 90);
        Assert.That(Collision3D.TryRigidSweep(rod, default, rotation, wall, out _, 0.2f), Is.False);
        Assert.That(Collision3D.TryRigidSweep(rod, default, rotation, wall, out var hit, 1), Is.True);
        Assert.That(hit.StartedOverlapping, Is.False);
        float angle = hit.Fraction * MathF.PI * 0.5f;
        Assert.That(2 * MathF.Sin(angle) + 0.1f * MathF.Cos(angle), Is.EqualTo(1.5f).Within(1e-5f));
        Near(hit.Normal, -Y, 0.001f);
        Assert.That(hit.Point.Y, Is.EqualTo(-0.5f).Within(Epsilon));
        Assert.That(hit.Point.X, Is.GreaterThan(pivot.X));
    }

    /// <summary>Measures all query families on all pairs after warming up the thread.</summary>
    [Test]
    public void NoManagedAllocations()
    {
        Assert.That(RuntimeHelpers.IsReferenceOrContainsReferences<ColliderShape3D>(), Is.False);
        Assert.That(RuntimeHelpers.IsReferenceOrContainsReferences<ContactManifold3D>(), Is.False);
        Exercise();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 8; i++)
            Exercise();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
    }

    private static void Exercise()
    {
        for (var i = ShapeType3D.Sphere; i <= ShapeType3D.Capsule; i++)
        for (var j = ShapeType3D.Sphere; j <= ShapeType3D.Capsule; j++)
        {
            var a = Shape(i, -4 * X);
            var b = Shape(j, default);
            var near = Shape(i, -1.75f * X);
            Collision3D.TestOverlap(near, b);
            Collision3D.TryComputeManifold(near, b, out _);
            Collision3D.ComputeDistance(a, b);
            Collision3D.ComputeDistance(near, b);
            Collision3D.ClosestPoint(-3 * X, b);
            Collision3D.TryRayCast(new Ray3D(-4 * X, 8 * X), b, out _);
            Collision3D.TryShapeCast(a, 8 * X, b, out _, 1);
            Collision3D.TryRigidSweep(a, 8 * X, math.quaternion(1, 2, 3), b, out _, 1);
        }
    }

    /// <summary>Checks parent-first quaternion composition and rotated capsule bounds.</summary>
    [Test]
    public void ShapeTransforms()
    {
        var transform = new Transform3D(4 * X, math.quaternion(0, 0, 90), new Vector3(2, 3, 1));
        var capsule = ColliderShape3D.CreateCapsule(Vector3.Zero, X, 0.5f).Transform(transform);
        Near(capsule.Capsule.PointB, 4 * X + 3 * Y);
        Near(capsule.GetBoundingBox().Max, new Vector3(5.5f, 4.5f, 1.5f));
        Near(capsule.Support(Y), 4 * X + 4.5f * Y);
        var box = ColliderShape3D.CreateBox(X, new Vector3(2), math.quaternion(0, 90, 0)).Transform(transform);
        Near(math.rotate(box.Box.Rotation, X), Vector3.UnitZ);
        Near(box.Box.Center, 4 * X + 3 * Y);
        Near(math.rotate(math.inverse(box.Box.Rotation), Vector3.UnitZ), X);
    }

    /// <summary>Two long skew edges separate despite overlap on every face axis of both boxes.</summary>
    [Test]
    public void EdgeCrossAxis()
    {
        var size = new Vector3(4, 0.2f, 0.2f);
        var rotation = math.quaternion(0, 30, 45);
        var cross = Vector3.Normalize(Vector3.Cross(X, math.rotate(rotation, X)));
        var a = new ShapeBox3D(default, size);
        var b = new ShapeBox3D(cross * 0.45f, size, rotation);
        Assert.That(CollisionUtility3D.IntersectAABBWorldToLocal(a, b), Is.True);
        Assert.That(CollisionUtility3D.IntersectAABBWorldToLocal(b, a), Is.True);
        Assert.That(CollisionUtility3D.BoxBox(a, b), Is.False);
        Assert.That(CollisionUtility3D.BoxBox(b, a), Is.False);
        Assert.That(Collision3D.TestOverlap(a, b), Is.False);
        Assert.That(Collision3D.TryComputeManifold(a, b, out _), Is.False);
        var separated = Collision3D.ComputeDistance(a, b);
        Near(separated.Normal, -cross);
        Assert.That(separated.Distance, Is.GreaterThan(0.1f));

        b.Center = cross * 0.22f;
        Assert.That(CollisionUtility3D.BoxBox(a, b), Is.True);
        Assert.That(Collision3D.TryComputeManifold(a, b, out var m), Is.True);
        Assert.That(m.PointCount, Is.EqualTo(1));
        Near(m.Normal, -cross);
        Check(a, b, m);
        Assert.That(Collision3D.TryComputeManifold(b, a, out var reverse), Is.True);
        Near(m.Normal, -reverse.Normal);
        Near(m.Point0.PointOnA, reverse.Point0.PointOnB);
        Assert.That(m.MaxDepth + separated.Distance, Is.EqualTo(0.23f).Within(Epsilon));
    }

    /// <summary>Checks incident corner, incident edge and octagon reduction on a reference face.</summary>
    [Test]
    public void ClippedFeatures()
    {
        var z = Vector3.UnitZ;
        var floor = ColliderShape3D.CreateBox(default, new Vector3(8, 8, 2));
        var corner = ColliderShape3D.CreateBox(2.6f * z, new Vector3(2), math.quaternion(30, 30, 0));
        Assert.That(Collision3D.TryComputeManifold(corner, floor, out var m), Is.True);
        Check(corner, floor, m);
        Assert.That(m.PointCount, Is.EqualTo(1));
        Near(m.Normal, z);
        Near(m.Point0.PointOnA, corner.Support(-z));
        var edge = ColliderShape3D.CreateBox(2.25f * z, new Vector3(2), math.quaternion(0, 45, 0));
        Assert.That(Collision3D.TryComputeManifold(edge, floor, out m), Is.True);
        Check(edge, floor, m);
        Assert.That(m.PointCount, Is.EqualTo(2));
        Assert.That(m.MaxDepth, Is.EqualTo(MathF.Sqrt(2) - 1.25f).Within(Epsilon));

        var cube = Shape(ShapeType3D.Box, default);
        var top = ColliderShape3D.CreateBox(1.75f * z, new Vector3(2), math.quaternion(0, 0, 45));
        Assert.That(Collision3D.TryComputeManifold(top, cube, out m), Is.True);
        Check(top, cube, m);
        Assert.That(m.PointCount, Is.EqualTo(4));
        var d1 = m.Point0.Point - m.Point2.Point;
        var d2 = m.Point1.Point - m.Point3.Point;
        float area = MathF.Abs(Vector3.Dot(Vector3.Cross(d1, d2), z)) * 0.5f;
        Assert.That(area, Is.EqualTo(2 * (1 + MathF.Pow(MathF.Sqrt(2) - 1, 2))).Within(Epsilon));
        var tilted = ColliderShape3D.CreateBox(1.75f * z, new Vector3(2), math.quaternion(0.3f, 0.2f, 45));
        Assert.That(Collision3D.TryComputeManifold(tilted, cube, out m), Is.True);
        Check(tilted, cube, m);
        Assert.That(m.PointCount, Is.EqualTo(4));
        Assert.That(m.Point0.Depth, Is.EqualTo(m.MaxDepth));
    }

    /// <summary>Distinguishes parallel face contacts from a single crossing of a supporting edge.</summary>
    [Test]
    public void SegmentContacts()
    {
        var box = Shape(ShapeType3D.Box, default);
        var c = ColliderShape3D.CreateCapsule(-3 * X + 1.1f * Y, 3 * X + 1.1f * Y, 0.2f);
        Assert.That(Collision3D.TryComputeManifold(c, box, out var m), Is.True);
        Check(c, box, m);
        Assert.That(m.PointCount, Is.EqualTo(2));
        Near(m.Point0.PointOnB, -X + Y);
        Near(m.Point1.PointOnB, X + Y);
        var crossing = ColliderShape3D.CreateCapsule(1.8f * X, 1.8f * Y, 0.2f);
        Assert.That(Collision3D.TryComputeManifold(crossing, box, out m), Is.True);
        Check(crossing, box, m);
        Assert.That(m.PointCount, Is.EqualTo(1));
        Near(m.Point0.PointOnB, X + Y);
        Near(m.Normal, Vector3.Normalize(X + Y));
        var outside = crossing.Transform(new Transform3D(0.2f * (X + Y)));
        Assert.That(Collision3D.TryComputeManifold(outside, box, out m), Is.True);
        Check(outside, box, m);
        Assert.That(m.PointCount, Is.EqualTo(1));
        var miss = crossing.Transform(new Transform3D(0.25f * (X + Y)));
        Assert.That(Collision3D.TestOverlap(miss, box), Is.False);
        var perpendicular = ColliderShape3D.CreateCapsule(-Y, 2 * Y, 0.1f);
        Assert.That(Collision3D.TryComputeManifold(c, perpendicular, out m), Is.True);
        Check(c, perpendicular, m);
        Assert.That(m.PointCount, Is.EqualTo(1));
        Assert.That(m.MaxDepth, Is.EqualTo(0.3f).Within(Epsilon));
    }

    /// <summary>Checks spherical corners of the inflated box and long rays through thin capsules.</summary>
    [Test]
    public void CornerAndLongRay()
    {
        var box = Shape(ShapeType3D.Box, default);
        var ball = ColliderShape3D.CreateSphere(new(-4, 1.3f, 1.4f), 0.5f);
        Assert.That(Collision3D.TryShapeCast(ball, 5 * X, box, out var hit, 1), Is.True);
        Near(hit.Point, new(-1, 1, 1), 0.0005f);
        var side = ColliderShape3D.CreateSphere(new(-4, 1.2f, 1.3f), 0.7f);
        Assert.That(Collision3D.TryShapeCast(side, 5 * X, box, out hit, 1), Is.True);
        Near(hit.Point, new(-1, 1, 1));
        Assert.That(hit.Fraction, Is.EqualTo(0.48f).Within(Epsilon));
        var capsule = ColliderShape3D.CreateCapsule(-Y, Y, 0.15f);
        var ray = new Ray3D(-50000 * X + 0.05f * Vector3.UnitZ, 100000 * X);
        Assert.That(Collision3D.TryRayCast(ray, capsule, out var entry), Is.True);
        Near(entry.Point, new Vector3(-MathF.Sqrt(0.02f), 0, 0.05f));
        Assert.That(entry.Normal.Length(), Is.EqualTo(1).Within(Epsilon));
        ray.Origin += 0.101f * Vector3.UnitZ;
        Assert.That(Collision3D.TryRayCast(ray, capsule, out _), Is.False);
    }

    /// <summary>Regresses degeneracy of the final nearly coplanar simplex in a skew box sweep.</summary>
    [Test]
    public void NearlyTouchingSimplex()
    {
        var a = ColliderShape3D.CreateBox(new(3.2296453f, -2.8315718f, 3.3871331f),
            new Vector3(1.2754806f, 1.3571246f, 0.38653633f) * 2,
            new Quaternion(0.73531586f, -0.01254195f, 0.67588085f, -0.048356205f));
        var b = ColliderShape3D.CreateBox(default, new Vector3(1.2153786f, 1.3972865f, 1.2394656f) * 2,
            new Quaternion(0.62794894f, 0.40361303f, -0.57266176f, -0.33887345f));
        var delta = new Vector3(-2.5264213f, 3.827677f, -2.4791713f);
        Assert.That(Collision3D.TryShapeCast(a, delta, b, out var hit, 1), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.6115692f).Within(Epsilon));
        Assert.That(Collision3D.ClosestPoint(hit.Point, b).SignedDistance, Is.Zero.Within(Epsilon));
        var at = a.Transform(new Transform3D(delta * hit.Fraction));
        Assert.That(Collision3D.ClosestPoint(hit.Point, at).SignedDistance, Is.Zero.Within(Epsilon));
    }

    /// <summary>Checks simultaneous translation and rotation against poses sampled along the sweep.</summary>
    [Test]
    public void MovingAndRotating(
        [Values(ShapeType3D.Sphere, ShapeType3D.Box, ShapeType3D.Capsule)] ShapeType3D first,
        [Values(ShapeType3D.Sphere, ShapeType3D.Box, ShapeType3D.Capsule)] ShapeType3D second)
    {
        var pivot = -4 * X + 0.25f * Y;
        var a = Shape(first, pivot);
        var b = Shape(second, default);
        var shift = 6 * X;
        var rotation = math.quaternion(30, 45, 75);
        Assert.That(Collision3D.TryRigidSweep(a, shift, rotation, b, out var hit, 1), Is.True);
        Assert.That(hit.StartedOverlapping, Is.False);
        Assert.That(hit.Normal.Length(), Is.EqualTo(1).Within(Epsilon));
        Assert.That(Collision3D.ClosestPoint(hit.Point, b).SignedDistance, Is.Zero.Within(Epsilon));
        var at = Pose(hit.Fraction);
        Assert.That(Collision3D.ClosestPoint(hit.Point, at).SignedDistance, Is.Zero.Within(Epsilon));
        Assert.That(Collision3D.TryRigidSweep(a, shift, rotation, b, out _, hit.Fraction - 0.001f), Is.False);
        Assert.That(Collision3D.TryRigidSweep(Shape(first, default), shift, rotation, b, out var start, 1), Is.True);
        Assert.That(start.StartedOverlapping, Is.True);
        Assert.That(start.Fraction, Is.Zero);
        for (int i = 0; i <= 1000; i++)
        {
            float t = i * 0.001f;
            if (!Collision3D.TestOverlap(Pose(t), b))
                continue;
            Assert.That(t - hit.Fraction, Is.InRange(-Epsilon, 0.001f + Epsilon));
            return;
        }
        Assert.Fail("The sampled poses never reached the target.");

        ColliderShape3D Pose(float t)
        {
            var q = math.slerp(Quaternion.Identity, rotation, t);
            return a.Transform(new Transform3D(pivot - math.rotate(q, pivot) + shift * t, q));
        }
    }

    /// <summary>A capsule rotates through its maximum reach and touches the wall only momentarily.</summary>
    [Test]
    public void TangentRotation()
    {
        var a = ColliderShape3D.CreateCapsule(-2 * X, 2 * X, 0.25f);
        var b = ColliderShape3D.CreateBox(2.75f * Y, new Vector3(8, 1, 1));
        var rotation = math.quaternion(0, 0, 180);
        Assert.That(Collision3D.TryRigidSweep(a, default, rotation, b, out var hit, 1), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.5f).Within(0.0005f));
        Near(hit.Normal, -Y, 0.0005f);
        Assert.That(hit.Point.Y, Is.EqualTo(2.25f).Within(Epsilon));
        var far = b.Transform(new Transform3D(Y * 0.0001f));
        Assert.That(Collision3D.TryRigidSweep(a, default, rotation, far, out _, 1), Is.False);
    }

    /// <summary>Checks clipped feature identity during sliding on a wider face.</summary>
    [Test]
    public void SlidingContacts()
    {
        var a = ColliderShape3D.CreateBox(1.75f * X, new Vector3(2));
        var b = ColliderShape3D.CreateBox(default, new Vector3(2, 4, 4));
        Assert.That(Collision3D.TryComputeManifold(a, b, out var m), Is.True);
        var slide = a.Transform(new Transform3D(0.0002f * Y));
        Assert.That(Collision3D.TryComputeManifold(slide, b, out var shifted), Is.True);
        Assert.That(m.PointCount, Is.EqualTo(4));
        for (int i = 0; i < m.PointCount; i++)
        {
            Assert.That(m[i].FeatureId, Is.EqualTo(shifted[i].FeatureId));
            Near(m[i].Point + 0.0002f * Y, shifted[i].Point);
        }
    }

    /// <summary>NaN upper bounds never bypass 3D ray, shape cast, or rigid sweep guards.</summary>
    [Test]
    public void NaNMaxTGuards()
    {
        var a = Shape(ShapeType3D.Box, -2 * X);
        var b = Shape(ShapeType3D.Box, default);
        var rot = math.quaternion(0, 0, 45);
        Assert.That(Collision3D.TryRayCast(new(-2 * X, 4 * X), b, out _, float.NaN, reportStartInside: true), Is.False);
        Assert.That(Collision3D.TryShapeCast(a, 4 * X, b, out _, float.NaN), Is.False);
        Assert.That(Collision3D.TryShapeCast(b, 4 * X, b, out _, float.NaN), Is.False);
        Assert.That(Collision3D.TryRigidSweep(a, 4 * X, rot, b, out _, float.NaN), Is.False);
        Assert.That(Collision3D.TryRigidSweep(b, 4 * X, rot, b, out _, float.NaN), Is.False);
    }
}
