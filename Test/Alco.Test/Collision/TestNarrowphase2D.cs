using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Alco.Test.Collision;

/// <summary>Geometry, witness, sweep and allocation contracts for the 2D narrowphase.</summary>
public class TestNarrowphase2D
{
    private static readonly Vector2 X = Vector2.UnitX;
    private static readonly Vector2 Y = Vector2.UnitY;
    private const float Epsilon = 2e-5f;

    private static ColliderShape2D Shape(ShapeType2D type, Vector2 center) => type switch
    {
        ShapeType2D.Sphere => new ShapeSphere2D(center, 1),
        ShapeType2D.Box => new ShapeBox2D(center, new Vector2(2)),
        ShapeType2D.Capsule => new ShapeCapsule2D(center - Y * 0.5f, center + Y * 0.5f, 1),
        ShapeType2D.ConvexPolygon => new ShapeConvexPolygon2D(
            [center - X - Y, center + X - Y, center + X + Y, center - X + Y]),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static void Near(Vector2 actual, Vector2 expected, float tolerance = Epsilon) =>
        Assert.That(Vector2.Distance(actual, expected), Is.LessThanOrEqualTo(tolerance), $"{actual} vs {expected}");

    private static void Check(in ColliderShape2D a, in ColliderShape2D b, in ContactManifold2D m)
    {
        Assert.That(m.PointCount, Is.InRange(1, 2));
        Assert.That(m.Normal.Length(), Is.EqualTo(1).Within(Epsilon));
        float max = 0;
        Vector2 mean = default;
        for (int i = 0; i < m.PointCount; i++)
        {
            var p = m[i];
            Assert.That(p.Depth, Is.GreaterThanOrEqualTo(0));
            Near(p.PointOnB - p.PointOnA, p.Depth * m.Normal);
            Near(p.Point, (p.PointOnA + p.PointOnB) * 0.5f);
            Assert.That(Collision2D.ClosestPoint(p.PointOnA, a).SignedDistance, Is.Zero.Within(Epsilon));
            Assert.That(Collision2D.ClosestPoint(p.PointOnB, b).SignedDistance, Is.Zero.Within(Epsilon));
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
        [Values(ShapeType2D.Sphere, ShapeType2D.Box, ShapeType2D.Capsule, ShapeType2D.ConvexPolygon)] ShapeType2D first,
        [Values(ShapeType2D.Sphere, ShapeType2D.Box, ShapeType2D.Capsule, ShapeType2D.ConvexPolygon)] ShapeType2D second)
    {
        var a = Shape(first, 1.75f * X);
        var b = Shape(second, default);
        Assert.That(Collision2D.TestOverlap(a, b), Is.True);
        Assert.That(Collision2D.TestOverlap(Shape(first, 2 * X), b), Is.True);
        Assert.That(Collision2D.TryComputeManifold(a, b, out var m), Is.True);
        Assert.That(Collision2D.TryComputeManifold(b, a, out var reverse), Is.True);
        Assert.That(Collision2D.TryComputeManifold(Shape(first, 1.7501f * X), b, out var moved), Is.True);
        Check(a, b, m);
        Check(b, a, reverse);
        Near(m.Normal, X);
        Near(reverse.Normal, -X);
        Assert.That(m.MaxDepth, Is.EqualTo(0.25f).Within(Epsilon));
        int expected = first == ShapeType2D.Sphere || second == ShapeType2D.Sphere ? 1 :
            first == ShapeType2D.Capsule || second == ShapeType2D.Capsule ? 2 : 2;
        Assert.That(m.PointCount, Is.EqualTo(expected));
        Assert.That(reverse.PointCount, Is.EqualTo(expected));
        Assert.That(moved.PointCount, Is.EqualTo(expected));
        for (int i = 0; i < expected; i++)
        {
            Assert.That(moved[i].FeatureId, Is.EqualTo(m[i].FeatureId));
            bool matched = false;
            for (int j = 0; j < expected; j++)
                matched |= Vector2.Distance(m[i].PointOnA, reverse[j].PointOnB) < Epsilon &&
                           Vector2.Distance(m[i].PointOnB, reverse[j].PointOnA) < Epsilon;
            Assert.That(matched, Is.True);
        }
        var distance = Collision2D.ComputeDistance(a, b);
        Assert.That(distance.IsOverlapping, Is.True);
        Near(distance.Normal, X);
        Near(distance.PointOnB - distance.PointOnA, 0.25f * X);
    }

    /// <summary>Verifies separation, bounded casts, initial overlap and the translational rigid sweep.</summary>
    [Test]
    public void DistanceAndCasts(
        [Values(ShapeType2D.Sphere, ShapeType2D.Box, ShapeType2D.Capsule, ShapeType2D.ConvexPolygon)] ShapeType2D first,
        [Values(ShapeType2D.Sphere, ShapeType2D.Box, ShapeType2D.Capsule, ShapeType2D.ConvexPolygon)] ShapeType2D second)
    {
        var a = Shape(first, -5 * X);
        var b = Shape(second, default);
        Assert.That(Collision2D.TestOverlap(a, b), Is.False);
        Assert.That(Collision2D.TryComputeManifold(a, b, out _), Is.False);
        var distance = Collision2D.ComputeDistance(a, b);
        Assert.That(distance.IsOverlapping, Is.False);
        Assert.That(distance.Distance, Is.EqualTo(3).Within(Epsilon));
        Near(distance.Normal, -X);
        Near(distance.PointOnA - distance.PointOnB, -3 * X);
        Assert.That(Collision2D.TryShapeCast(a, 10 * X, b, out _, 0.299f), Is.False);
        Assert.That(Collision2D.TryShapeCast(a, -X, b, out _, 1), Is.False);
        Assert.That(Collision2D.TryShapeCast(a, 10 * X, b, out var hit, 1), Is.True);
        Assert.That(hit.StartedOverlapping, Is.False);
        Assert.That(hit.Fraction, Is.EqualTo(0.3f).Within(Epsilon));
        Near(hit.Normal, -X);
        Assert.That(hit.Point.X, Is.EqualTo(-1).Within(Epsilon));
        Assert.That(Collision2D.ClosestPoint(hit.Point, b).SignedDistance, Is.Zero.Within(Epsilon));
        Assert.That(Collision2D.ClosestPoint(hit.Point, Shape(first, -2 * X)).SignedDistance, Is.Zero.Within(Epsilon));
        Assert.That(Collision2D.TryRigidSweep(a, 10 * X, 0, b, out var rigid, 1), Is.True);
        Assert.That(rigid.Fraction, Is.EqualTo(hit.Fraction).Within(Epsilon));

        Assert.That(Collision2D.TryShapeCast(Shape(first, -1.9f * X), default, b, out hit, 1), Is.True);
        Assert.That(hit.StartedOverlapping, Is.True);
        Assert.That(hit.Fraction, Is.Zero);
        Near(hit.Normal, -X);
        Assert.That(Collision2D.TryShapeCast(Shape(first, -50000 * X), 100000 * X, b, out hit, 1), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.49998f).Within(1e-7));
        Assert.That(hit.Point.X, Is.EqualTo(-1).Within(Epsilon));
    }

    /// <summary>Compares time of impact with an independent scan and checks both surfaces at impact.</summary>
    [Test]
    public void ObliqueSweep(
        [Values(ShapeType2D.Sphere, ShapeType2D.Box, ShapeType2D.Capsule, ShapeType2D.ConvexPolygon)] ShapeType2D first,
        [Values(ShapeType2D.Sphere, ShapeType2D.Box, ShapeType2D.Capsule, ShapeType2D.ConvexPolygon)] ShapeType2D second)
    {
        var a = Shape(first, default).Transform(new Transform2D(-5 * X + 0.62f * Y, new Rotation2D(23)));
        var b = Shape(second, default).Transform(new Transform2D(Vector2.Zero, new Rotation2D(-37)));
        var delta = X * 9 - Y * 0.4f;
        Assert.That(Collision2D.TryShapeCast(a, delta, b, out var hit, 1), Is.True);
        Assert.That(hit.Normal.Length(), Is.EqualTo(1).Within(Epsilon));
        Assert.That(Vector2.Dot(delta, hit.Normal), Is.LessThan(0));
        var atHit = a.Transform(new Transform2D(delta * hit.Fraction));
        Assert.That(Collision2D.ClosestPoint(hit.Point, atHit).SignedDistance, Is.Zero.Within(Epsilon));
        Assert.That(Collision2D.ClosestPoint(hit.Point, b).SignedDistance, Is.Zero.Within(Epsilon));
        const float step = 0.0005f;
        for (int i = 0; i <= 2000; i++)
        {
            if (!Collision2D.TestOverlap(a.Transform(new Transform2D(delta * (i * step))), b))
                continue;
            Assert.That(i * step - hit.Fraction, Is.InRange(-Epsilon, step + Epsilon));
            return;
        }
        Assert.Fail("Sweep reported contact where the scan found none.");
    }

    /// <summary>Verifies signed distances, support points, closed containment and ray entry semantics.</summary>
    [Test]
    public void PointAndRay([Values(ShapeType2D.Sphere, ShapeType2D.Box, ShapeType2D.Capsule, ShapeType2D.ConvexPolygon)] ShapeType2D type)
    {
        var s = Shape(type, default);
        Assert.That(s.Support(X).X, Is.EqualTo(1).Within(Epsilon));
        Assert.That(s.GetBoundingBox().Min.X, Is.EqualTo(-1).Within(Epsilon));
        foreach (float x in new[] { 0.75f, 1, 1.5f })
        {
            var p = Collision2D.ClosestPoint(x * X, s);
            Assert.That(p.SignedDistance, Is.EqualTo(x - 1).Within(Epsilon));
            Assert.That(p.IsInside, Is.EqualTo(x < 1));
            Assert.That(Collision2D.TestOverlap(x * X, s), Is.EqualTo(x <= 1));
            Near(p.Point, X);
            Near(p.Normal, X);
        }
        var ray = new Ray2D(-3 * X, 4 * X);
        Assert.That(Collision2D.TryRayCast(ray, s, out var hit, 0.5f), Is.True);
        Assert.That(hit.StartedInside, Is.False);
        Assert.That(hit.Fraction, Is.EqualTo(0.5f).Within(Epsilon));
        Near(hit.Normal, -X);
        Near(hit.Point, -X);
        Assert.That(Collision2D.TryRayCast(ray, s, out _, 0.49f), Is.False);
        ray.Origin += type == ShapeType2D.Capsule ? 1.5f * Y : Y;
        Assert.That(Collision2D.TryRayCast(ray, s, out hit), Is.True);
        Assert.That(hit.Normal.Length(), Is.EqualTo(1).Within(Epsilon));
        ray.Origin += Y * 0.01f;
        Assert.That(Collision2D.TryRayCast(ray, s, out _), Is.False);
        ray.Origin = 0.75f * X;
        Assert.That(Collision2D.TryRayCast(ray, s, out _), Is.False);
        Assert.That(Collision2D.TryRayCast(ray, s, out hit, reportStartInside: true), Is.True);
        Assert.That(hit.StartedInside, Is.True);
        Assert.That(hit.Fraction, Is.Zero);
        Near(hit.Point, ray.Origin);
        Near(hit.Normal, X);
    }

    /// <summary>Exercises zero-length cores, coincident centers, empty shapes and interior sphere fallback.</summary>
    [Test]
    public void Degeneracies()
    {
        var c = ColliderShape2D.CreateCapsule(default, default, 1);
        var s = Shape(ShapeType2D.Sphere, default);
        Assert.That(Collision2D.TryComputeManifold(c, c, out var m), Is.True);
        Check(c, c, m);
        Assert.That(m.MaxDepth, Is.EqualTo(2));
        Assert.That(Collision2D.TryComputeManifold(s, s, out m), Is.True);
        Check(s, s, m);
        Assert.That(Collision2D.TryRayCast(new Ray2D(-2 * X, 4 * X), c, out var hit), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.25f));
        Assert.That(Collision2D.TryRayCast(default, c, out _), Is.False);
        Assert.That(Collision2D.TestOverlap(default(ColliderShape2D), c), Is.False);
        Assert.That(Collision2D.TryShapeCast(default, X, c, out _, 1), Is.False);
        var small = ColliderShape2D.CreateSphere(0.3f * X, 0.1f);
        var target = ColliderShape2D.CreateSphere(default, 0.2f);
        Assert.That(Collision2D.TestOverlap(small, target), Is.True);
        Assert.That(Collision2D.TryComputeManifold(small, target, out m), Is.True);
        Assert.That(Collision2D.ComputeDistance(small, target).IsOverlapping, Is.True);
        Check(small, target, m);
        Assert.That(m.MaxDepth, Is.Zero.Within(Epsilon));

        var box = Shape(ShapeType2D.Box, default);
        var inner = ColliderShape2D.CreateSphere(Y * 0.75f, 0.1f);
        Assert.That(Collision2D.TryComputeManifold(inner, box, out m), Is.True);
        Check(inner, box, m);
        Near(m.Normal, Y);
        Assert.That(m.MaxDepth, Is.EqualTo(0.35f).Within(Epsilon));
    }

    /// <summary>Distinguishes a rounded corner from a square expansion and checks its surface normal.</summary>
    [Test]
    public void RoundedBox()
    {
        var box = Shape(ShapeType2D.Box, default);
        var sphere = ColliderShape2D.CreateSphere(-4 * X + 1.4f * Y, 0.5f);
        Assert.That(Collision2D.TryShapeCast(sphere, X * 5, box, out var hit, 1), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.54f).Within(Epsilon));
        Near(hit.Point, Y - X);
        Near(hit.Normal, -0.6f * X + 0.8f * Y);
        Assert.That(Collision2D.TryShapeCast(sphere, X * 5, box, out _, 0.53f), Is.False);
        var reverse = Collision2D.TryShapeCast(box, -X * 5, sphere, out var back, 1);
        Assert.That(reverse, Is.True);
        Near(back.Normal, -hit.Normal);
        Near(back.Point, hit.Point - 5 * X * hit.Fraction);
    }

    /// <summary>Rotates an offset long box into a wall and verifies the first contact pose.</summary>
    [Test]
    public void AngularSweep()
    {
        var pivot = 5 * X - 2 * Y;
        var rod = ColliderShape2D.CreateBox(pivot, new Vector2(4, 0.2f));
        var wall = ColliderShape2D.CreateBox(pivot + Y * 1.6f, new Vector2(6, 0.2f));
        var rotation = MathF.PI * 0.5f;
        Assert.That(Collision2D.TryRigidSweep(rod, default, rotation, wall, out _, 0.2f), Is.False);
        Assert.That(Collision2D.TryRigidSweep(rod, default, rotation, wall, out var hit, 1), Is.True);
        Assert.That(hit.StartedOverlapping, Is.False);
        float angle = hit.Fraction * MathF.PI * 0.5f;
        Assert.That(2 * MathF.Sin(angle) + 0.1f * MathF.Cos(angle), Is.EqualTo(1.5f).Within(1e-5f));
        Near(hit.Normal, -Y, 0.001f);
        Assert.That(hit.Point.Y, Is.EqualTo(-0.5f).Within(Epsilon));
        Assert.That(hit.Point.X, Is.LessThan(pivot.X));
    }

    /// <summary>Measures all query families on all pairs after warming up the thread.</summary>
    [Test]
    public void NoManagedAllocations()
    {
        Assert.That(RuntimeHelpers.IsReferenceOrContainsReferences<ColliderShape2D>(), Is.False);
        Assert.That(RuntimeHelpers.IsReferenceOrContainsReferences<ContactManifold2D>(), Is.False);
        Exercise();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 8; i++)
            Exercise();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
    }

    private static void Exercise()
    {
        for (var i = ShapeType2D.Sphere; i <= ShapeType2D.ConvexPolygon; i++)
        for (var j = ShapeType2D.Sphere; j <= ShapeType2D.ConvexPolygon; j++)
        {
            var a = Shape(i, -4 * X);
            var b = Shape(j, default);
            var near = Shape(i, -1.75f * X);
            Collision2D.TestOverlap(near, b);
            Collision2D.TryComputeManifold(near, b, out _);
            Collision2D.ComputeDistance(a, b);
            Collision2D.ComputeDistance(near, b);
            Collision2D.ClosestPoint(-3 * X, b);
            Collision2D.TryRayCast(new Ray2D(-4 * X, 8 * X), b, out _);
            Collision2D.TryShapeCast(a, 8 * X, b, out _, 1);
            Collision2D.TryRigidSweep(a, 8 * X, 0.1f, b, out _, 1);
        }
    }

    /// <summary>Checks winding, invalid boundaries, transformed normals, capsule bounds and rotation handedness.</summary>
    [Test]
    public void ShapeTransforms()
    {
        var p = new ShapeConvexPolygon2D([Vector2.Zero, Y, X]);
        Assert.That(p.Count, Is.EqualTo(3));
        Near(p[1], X);
        Near(p.GetNormal(0), -Y);
        Near(p.Support(Y), Y);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShapeConvexPolygon2D([X, Y]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShapeConvexPolygon2D(new Vector2[9]));
        Assert.Throws<ArgumentException>(() => new ShapeConvexPolygon2D([X, Y, Y]));
        Assert.Throws<ArgumentException>(() => new ShapeConvexPolygon2D([Vector2.Zero, X, 0.1f * (X + Y), Y]));
        Assert.Throws<ArgumentException>(() => new ShapeConvexPolygon2D([X, -X, Y, -Y]));
        var transform = new Transform2D(4 * X, new Rotation2D(90), new Vector2(2, 3));
        var transformed = p.TransformByParent(transform);
        Near(transformed[1], 4 * X - 3 * Y);
        Near(transformed.GetNormal(0), -X);
        Near(transformed.GetBoundingBox().Max, 6 * X);
        var capsule = ColliderShape2D.CreateCapsule(Vector2.Zero, X, 0.5f).Transform(transform);
        Near(capsule.Capsule.PointB, 4 * X - 3 * Y);
        Near(capsule.GetBoundingBox().Min, new Vector2(2.5f, -4.5f));
        Near(capsule.Support(-Y), 4 * X - 4.5f * Y);
    }

    /// <summary>Checks single-vertex incidence and two-sided trimming of a longer incident edge.</summary>
    [Test]
    public void ClippedFeatures()
    {
        var b = Shape(ShapeType2D.Box, default);
        var diamond = ColliderShape2D.CreateBox(2.25f * X, new Vector2(2), new Rotation2D(45));
        Assert.That(Collision2D.TryComputeManifold(diamond, b, out var m), Is.True);
        Check(diamond, b, m);
        Assert.That(m.PointCount, Is.EqualTo(1));
        Near(m.Point0.PointOnB, X);
        Assert.That(m.MaxDepth, Is.EqualTo(MathF.Sqrt(2) - 1.25f).Within(Epsilon));

        var p = ColliderShape2D.CreateConvexPolygon([new(0.8f, -2), new(2, 0), new(0.8f, 2)]);
        Assert.That(Collision2D.TryComputeManifold(p, b, out m), Is.True);
        Check(p, b, m);
        Assert.That(m.PointCount, Is.EqualTo(2));
        Near(m.CenterPoint, X * 0.9f);
        Assert.That(MathF.Abs(m.Point0.Point.Y), Is.EqualTo(1).Within(Epsilon));
        Assert.That(Collision2D.TryComputeManifold(p.Transform(new Transform2D(0.001f * Y)), b, out var moved), Is.True);
        Assert.That(moved.Point0.FeatureId, Is.EqualTo(m.Point0.FeatureId));
        Assert.That(moved.Point1.FeatureId, Is.EqualTo(m.Point1.FeatureId));
    }

    /// <summary>Tests interior segment intersections and clipped contact along a capsule side.</summary>
    [Test]
    public void SegmentContacts()
    {
        var a = ColliderShape2D.CreateCapsule(-3 * X, 3 * X, 0.2f);
        var b = ColliderShape2D.CreateCapsule(-Y, 2 * Y, 0.3f);
        Assert.That(Collision2D.TryComputeManifold(a, b, out var m), Is.True);
        Check(a, b, m);
        Assert.That(m.MaxDepth, Is.EqualTo(1.5f).Within(Epsilon));
        Near(m.Normal, -Y);
        var polygon = Shape(ShapeType2D.ConvexPolygon, default);
        var parallel = a.Transform(new Transform2D(1.1f * Y));
        Assert.That(Collision2D.TryComputeManifold(parallel, polygon, out m), Is.True);
        Check(parallel, polygon, m);
        Assert.That(m.PointCount, Is.EqualTo(2));
        Near(m.Point0.PointOnB, -X + Y);
        Near(m.Point1.PointOnB, X + Y);
        Assert.That(Collision2D.TryComputeManifold(a, polygon, out m), Is.True);
        Check(a, polygon, m);
        Assert.That(m.MaxDepth, Is.EqualTo(1.2f).Within(Epsilon));
    }

    /// <summary>Verifies exact tangency, a narrow miss and the midpoint of flush swept edges.</summary>
    [Test]
    public void GrazingAndFlushSweep()
    {
        var box = Shape(ShapeType2D.Box, default);
        var circle = ColliderShape2D.CreateSphere(new(-4, 1.5f), 0.5f);
        Assert.That(Collision2D.TryShapeCast(circle, 5 * X, box, out var hit, 1), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.6f).Within(Epsilon));
        Near(hit.Normal, Y);
        Near(hit.Point, Y - X);
        Assert.That(Collision2D.TryShapeCast(circle.Transform(new Transform2D(0.0001f * Y)), 5 * X, box, out _, 1), Is.False);

        var a = ColliderShape2D.CreateBox(-4 * X + 1.5f * Y, new Vector2(2));
        Assert.That(Collision2D.TryShapeCast(a, 4 * X, box, out hit, 1), Is.True);
        Near(hit.Point, -X + 0.75f * Y);
        Assert.That(hit.Fraction, Is.EqualTo(0.5f).Within(Epsilon));
    }

    /// <summary>Regresses loss of the separating direction when the final simplex edge is nearly touching.</summary>
    [Test]
    public void NearlyTouchingSimplex()
    {
        var triangle = ColliderShape2D.CreateConvexPolygon(
            [new(4.086689f, -2.4511466f), new(2.14606f, -0.16336179f), new(1.6327282f, -2.9591606f)]);
        var box = ColliderShape2D.CreateBox(default, new Vector2(1.2626462f, 1.5959514f),
            new Rotation2D(-0.18065791f, -0.983546f));
        var delta = new Vector2(-2.9200876f, 1.814825f);
        Assert.That(Collision2D.TryShapeCast(triangle, delta, box, out var hit, 1), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.47155797f).Within(Epsilon));
        Assert.That(Collision2D.ClosestPoint(hit.Point, box).SignedDistance, Is.Zero.Within(Epsilon));
        var at = triangle.Transform(new Transform2D(delta * hit.Fraction));
        Assert.That(Collision2D.ClosestPoint(hit.Point, at).SignedDistance, Is.Zero.Within(Epsilon));
    }

    /// <summary>Checks simultaneous translation and rotation against poses sampled along the sweep.</summary>
    [Test]
    public void MovingAndRotating(
        [Values(ShapeType2D.Sphere, ShapeType2D.Box, ShapeType2D.Capsule, ShapeType2D.ConvexPolygon)] ShapeType2D first,
        [Values(ShapeType2D.Sphere, ShapeType2D.Box, ShapeType2D.Capsule, ShapeType2D.ConvexPolygon)] ShapeType2D second)
    {
        var pivot = -4 * X + 0.25f * Y;
        var a = Shape(first, pivot);
        var b = Shape(second, default);
        var shift = 6 * X;
        var rotation = 1.35f;
        Assert.That(Collision2D.TryRigidSweep(a, shift, rotation, b, out var hit, 1), Is.True);
        Assert.That(hit.StartedOverlapping, Is.False);
        Assert.That(hit.Normal.Length(), Is.EqualTo(1).Within(Epsilon));
        Assert.That(Collision2D.ClosestPoint(hit.Point, b).SignedDistance, Is.Zero.Within(Epsilon));
        var at = Pose(hit.Fraction);
        Assert.That(Collision2D.ClosestPoint(hit.Point, at).SignedDistance, Is.Zero.Within(Epsilon));
        Assert.That(Collision2D.TryRigidSweep(a, shift, rotation, b, out _, hit.Fraction - 0.001f), Is.False);
        Assert.That(Collision2D.TryRigidSweep(Shape(first, default), shift, rotation, b, out var start, 1), Is.True);
        Assert.That(start.StartedOverlapping, Is.True);
        Assert.That(start.Fraction, Is.Zero);
        for (int i = 0; i <= 1000; i++)
        {
            float t = i * 0.001f;
            if (!Collision2D.TestOverlap(Pose(t), b))
                continue;
            Assert.That(t - hit.Fraction, Is.InRange(-Epsilon, 0.001f + Epsilon));
            return;
        }
        Assert.Fail("The sampled poses never reached the target.");

        ColliderShape2D Pose(float t)
        {
            var q = Rotation2D.FromRadians(rotation * t);
            return a.Transform(new Transform2D(pivot - math.rotate(q, pivot) + shift * t, q));
        }
    }

    /// <summary>A capsule rotates through its maximum reach and touches the wall only momentarily.</summary>
    [Test]
    public void TangentRotation()
    {
        var a = ColliderShape2D.CreateCapsule(-2 * X, 2 * X, 0.25f);
        var b = ColliderShape2D.CreateBox(2.75f * Y, new Vector2(8, 1));
        var rotation = MathF.PI;
        Assert.That(Collision2D.TryRigidSweep(a, default, rotation, b, out var hit, 1), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.5f).Within(0.0005f));
        Near(hit.Normal, -Y, 0.0005f);
        Assert.That(hit.Point.Y, Is.EqualTo(2.25f).Within(Epsilon));
        var far = b.Transform(new Transform2D(Y * 0.0001f));
        Assert.That(Collision2D.TryRigidSweep(a, default, rotation, far, out _, 1), Is.False);
    }

    /// <summary>Checks clipped feature identity during sliding on a wider face.</summary>
    [Test]
    public void SlidingContacts()
    {
        var a = ColliderShape2D.CreateBox(1.75f * X, new Vector2(2));
        var b = ColliderShape2D.CreateBox(default, new Vector2(2, 4));
        Assert.That(Collision2D.TryComputeManifold(a, b, out var m), Is.True);
        var slide = a.Transform(new Transform2D(0.0002f * Y));
        Assert.That(Collision2D.TryComputeManifold(slide, b, out var shifted), Is.True);
        Assert.That(m.PointCount, Is.EqualTo(2));
        for (int i = 0; i < m.PointCount; i++)
        {
            Assert.That(m[i].FeatureId, Is.EqualTo(shifted[i].FeatureId));
            Near(m[i].Point + 0.0002f * Y, shifted[i].Point);
        }
    }

    /// <summary>Default convex polygons degrade to empty shapes and NaN limits never bypass cast guards.</summary>
    [Test]
    public void DefaultConvexPolygonAndNaNGuards()
    {
        ColliderShape2D emptyImplicit = default(ShapeConvexPolygon2D);
        ColliderShape2D emptyCreated = ColliderShape2D.CreateConvexPolygon(default(ShapeConvexPolygon2D));
        Assert.That(emptyImplicit.Type, Is.EqualTo(ShapeType2D.None));
        Assert.That(emptyCreated.Type, Is.EqualTo(ShapeType2D.None));

        ShapeType2D[] types = [ShapeType2D.Sphere, ShapeType2D.Box, ShapeType2D.Capsule, ShapeType2D.ConvexPolygon];
        foreach (ShapeType2D type in types)
        {
            var other = Shape(type, default);
            Assert.That(Collision2D.TestOverlap(emptyImplicit, other), Is.False);
            Assert.That(Collision2D.TestOverlap(other, emptyImplicit), Is.False);
            Assert.That(Collision2D.TryComputeManifold(emptyImplicit, other, out _), Is.False);
            Assert.That(Collision2D.TryComputeManifold(other, emptyImplicit, out _), Is.False);
            Assert.That(Collision2D.ComputeDistance(emptyImplicit, other).Distance, Is.EqualTo(float.PositiveInfinity));
            Assert.That(Collision2D.TryShapeCast(emptyImplicit, 4 * X, other, out _, 1f), Is.False);
            Assert.That(Collision2D.TryShapeCast(other, 4 * X, emptyImplicit, out _, 1f), Is.False);
            Assert.That(Collision2D.TryRigidSweep(emptyImplicit, 4 * X, 1f, other, out _, 1f), Is.False);
            Assert.That(Collision2D.TryRigidSweep(other, 4 * X, 1f, emptyImplicit, out _, 1f), Is.False);
        }

        Assert.That(Collision2D.TestOverlap(Vector2.Zero, emptyImplicit), Is.False);
        Assert.That(Collision2D.ClosestPoint(Vector2.Zero, emptyImplicit).SignedDistance, Is.EqualTo(float.PositiveInfinity));
        Assert.That(Collision2D.TryRayCast(new(-2 * X, 4 * X), emptyImplicit, out _, 1f, reportStartInside: true), Is.False);

        var a = Shape(ShapeType2D.Box, -2 * X);
        var b = Shape(ShapeType2D.Box, default);
        Assert.That(Collision2D.TryRayCast(new(-2 * X, 4 * X), b, out _, float.NaN, reportStartInside: true), Is.False);
        Assert.That(Collision2D.TryShapeCast(a, 4 * X, b, out _, float.NaN), Is.False);
        Assert.That(Collision2D.TryShapeCast(b, 4 * X, b, out _, float.NaN), Is.False);
        Assert.That(Collision2D.TryRigidSweep(a, 4 * X, 0.5f, b, out _, float.NaN), Is.False);
        Assert.That(Collision2D.TryRigidSweep(b, 4 * X, 0.5f, b, out _, float.NaN), Is.False);
    }
}
