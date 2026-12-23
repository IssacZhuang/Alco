using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;

namespace Alco.Test;

/// <summary>Guards closed segment limits, live tree edits and read-only traversal.</summary>
public sealed class TestCollisionFastPaths
{
    private struct Counter : ICollisionCollector<RayCastHitInfo2D>, ICollisionCollector<RayCastHitInfo3D>
    {
        /// <summary>Number of accepted hits.</summary>
        public int Count;

        /// <inheritdoc/>
        public bool OnHit(in RayCastHitInfo2D hit)
        {
            Count++;
            return true;
        }

        /// <inheritdoc/>
        public bool OnHit(in RayCastHitInfo3D hit)
        {
            Count++;
            return true;
        }
    }

    /// <summary>Checks all primitive starts and one-ULP clipping on both sides of the endpoint.</summary>
    [Test]
    public void ClosedSegments2D()
    {
        var x = Vector2.UnitX;
        var y = Vector2.UnitY;
        ColliderShape2D[] shapes =
        [
            ColliderShape2D.CreateBox(default, new(2)),
            ColliderShape2D.CreateSphere(default, 1),
            ColliderShape2D.CreateCapsule(-y, y, 1),
            new ShapeConvexPolygon2D([new(-1, -1), new(1, -1), new(1, 1), new(-1, 1)])
        ];
        foreach (var shape in shapes)
        {
            var ray = new Ray2D(-3 * x, 2 * x);
            Assert.That(Collision2D.TryRayCast(ray, shape, out var hit), Is.True);
            Assert.That(hit.Fraction, Is.EqualTo(1));
            Assert.That(hit.StartedInside, Is.False);
            Assert.That(Collision2D.TryRayCast(ray, shape, out _, MathF.BitDecrement(1)), Is.False);
            Assert.That(Collision2D.TryRayCast(new(-3 * x, MathF.BitDecrement(2) * x), shape, out _), Is.False);
            Assert.That(Collision2D.TryRayCast(new(-3 * x, default), shape, out _, 1, true), Is.False);
            Assert.That(Collision2D.TryRayCast(default, shape, out _), Is.False);
            Assert.That(Collision2D.TryRayCast(default, shape, out hit, 0, true), Is.True);
            Assert.That(hit.StartedInside, Is.True);
            Assert.That(hit.Fraction, Is.Zero);
            Assert.That(hit.Point, Is.EqualTo(Vector2.Zero));
            Assert.That(hit.Normal.Length(), Is.EqualTo(1).Within(1e-5f));
            Assert.That(Collision2D.TryRayCast(new(-x, x), shape, out hit, 0, true), Is.True);
            Assert.That(hit.StartedInside, Is.False);
        }

        var rotation = new Rotation2D(37);
        var box = ColliderShape2D.CreateBox(default, new(2), rotation);
        var delta = math.rotate(rotation, 6 * x);
        var near = math.rotate(rotation, -3 * x + 0.99999f * y);
        var far = math.rotate(rotation, -3 * x + 1.00001f * y);
        Assert.That(Collision2D.TryRayCast(new(near, delta), box, out var graze), Is.True);
        Assert.That(graze.Fraction, Is.EqualTo(1f / 3).Within(1e-5f));
        Assert.That(Collision2D.TryRayCast(new(far, delta), box, out _), Is.False);
    }

    /// <summary>World-space vertex rounding must not move the entry to the adjacent face.</summary>
    [Test]
    public void CornerEntryUsesApproachingFace()
    {
        var box = ColliderShape2D.CreateBox(new(81.03064f, 71.03734f), new(1.5333762f, 1.80123448f),
            new Rotation2D(-0.5990222f, 0.8007324f));
        Ray2D ray = new(new(91.21529f, 58.85293f), new(-9.057247f, 11.956851f));
        Assert.That(Collision2D.TryRayCast(ray, box, out var hit), Is.True);
        Assert.That(hit.Fraction, Is.EqualTo(0.99712896f).Within(1e-6f));
        Assert.That(Vector2.Distance(hit.Normal, new(0.5990236f, -0.8007314f)), Is.LessThan(1e-5f));
        Assert.That(Collision2D.TryRayCast(ray, box, out _, 0.99712f), Is.False);

        var aligned = ColliderShape2D.CreateBox(default, new(2));
        Assert.That(Collision2D.TryRayCast(new(new(2, -2), new(-2, 2)), aligned, out hit), Is.True);
        Assert.That(hit.Normal, Is.EqualTo(Vector2.UnitX));
    }

    /// <summary>Publishes edits before parallel reads, including a replacement in a recycled slot.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void LiveEdits2D(bool rebuild)
    {
        using CollisionWorld2D world = new();
        var x = Vector2.UnitX;
        var y = Vector2.UnitY;
        var query = new CollisionQueryFilter(1, IncludeStatic: false);
        ColliderHandle2D Add(Vector2 center) => world.Add(new()
        {
            Motion = CollisionMotionType.Dynamic,
            Shape = ColliderShape2D.CreateSphere(center, 1)
        });
        var a = Add(4 * x);
        for (int i = 0; i < 600; i++)
            Add(i * x + 10 * y);
        if (rebuild)
            world.RebuildDynamicBulk();

        Ray2D ray = new(default, 8 * x);
        bool Cast() => world.TryRayCastClosest(ray, 1, query, out _);
        Assert.That(Cast(), Is.True);
        world.UpdateShape(a, ColliderShape2D.CreateSphere(4.05f * x, 1));
        Assert.That(world.HasOverlapPoint(5.03f * x, query), Is.True);
        world.SetEnabled(a, false);
        Assert.That(Cast(), Is.False);
        world.SetEnabled(a, true);
        Assert.That(Cast(), Is.True);
        world.UpdateFilter(a, new(2));
        Assert.That(Cast(), Is.False);
        world.UpdateFilter(a, new(1));
        Assert.That(Cast(), Is.True);
        world.UpdateShape(a, ColliderShape2D.CreateSphere(1000 * y, 1));
        Assert.That(Cast(), Is.False);
        Assert.That(world.HasOverlapPoint(1000 * y, query), Is.True);
        world.Remove(a);
        Assert.That(world.HasOverlapPoint(1000 * y, query), Is.False);
        var b = Add(4 * x);
        Assert.That(b.Index, Is.EqualTo(a.Index));
        Assert.That(world.SetEnabled(a, false), Is.False);
        var c = Add(4 * x);
        Parallel.For(0, 512, _ =>
        {
            Counter hits = default;
            world.RayCastAll(ray, 1, query, ref hits);
            if (hits.Count != 2 || !world.TryRayCastClosest(ray, 1, query, out var hit) ||
                (hit.Handle != b && hit.Handle != c) || hit.Hit.Fraction != 0.375f ||
                !world.HasOverlapPoint(4 * x, query) || !world.TryClosestPoint(2 * x, 2, query, out var closest) ||
                closest.Distance != 1)
                throw new InvalidOperationException("Inconsistent coincident hits.");
        });
        world.Remove(b);
        Assert.That(world.TryRayCastClosest(ray, 1, query, out var remaining), Is.True);
        Assert.That(remaining.Handle, Is.EqualTo(c));
    }

    /// <summary>Checks all primitive starts and one-ULP clipping on both sides of the endpoint.</summary>
    [Test]
    public void ClosedSegments3D()
    {
        var x = Vector3.UnitX;
        var y = Vector3.UnitY;
        ColliderShape3D[] shapes =
        [
            ColliderShape3D.CreateBox(default, new(2)),
            ColliderShape3D.CreateSphere(default, 1),
            ColliderShape3D.CreateCapsule(-y, y, 1),
        ];
        foreach (var shape in shapes)
        {
            var ray = new Ray3D(-3 * x, 2 * x);
            Assert.That(Collision3D.TryRayCast(ray, shape, out var hit), Is.True);
            Assert.That(hit.Fraction, Is.EqualTo(1));
            Assert.That(hit.StartedInside, Is.False);
            Assert.That(Collision3D.TryRayCast(ray, shape, out _, MathF.BitDecrement(1)), Is.False);
            Assert.That(Collision3D.TryRayCast(new(-3 * x, MathF.BitDecrement(2) * x), shape, out _), Is.False);
            Assert.That(Collision3D.TryRayCast(new(-3 * x, default), shape, out _, 1, true), Is.False);
            Assert.That(Collision3D.TryRayCast(default, shape, out _), Is.False);
            Assert.That(Collision3D.TryRayCast(default, shape, out hit, 0, true), Is.True);
            Assert.That(hit.StartedInside, Is.True);
            Assert.That(hit.Fraction, Is.Zero);
            Assert.That(hit.Point, Is.EqualTo(Vector3.Zero));
            Assert.That(hit.Normal.Length(), Is.EqualTo(1).Within(1e-5f));
            Assert.That(Collision3D.TryRayCast(new(-x, x), shape, out hit, 0, true), Is.True);
            Assert.That(hit.StartedInside, Is.False);
        }

        var rotation = Quaternion.CreateFromYawPitchRoll(0.4f, 0.2f, 0.3f);
        var box = ColliderShape3D.CreateBox(default, new(2), rotation);
        var delta = math.rotate(rotation, 6 * x);
        var near = math.rotate(rotation, -3 * x + 0.99999f * y);
        var far = math.rotate(rotation, -3 * x + 1.00001f * y);
        Assert.That(Collision3D.TryRayCast(new(near, delta), box, out var graze), Is.True);
        Assert.That(graze.Fraction, Is.EqualTo(1f / 3).Within(1e-5f));
        Assert.That(Collision3D.TryRayCast(new(far, delta), box, out _), Is.False);
    }

    /// <summary>Publishes edits before parallel reads, including a replacement in a recycled slot.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void LiveEdits3D(bool rebuild)
    {
        using CollisionWorld3D world = new();
        var x = Vector3.UnitX;
        var y = Vector3.UnitY;
        var query = new CollisionQueryFilter(1, IncludeStatic: false);
        ColliderHandle3D Add(Vector3 center) => world.Add(new()
        {
            Motion = CollisionMotionType.Dynamic,
            Shape = ColliderShape3D.CreateSphere(center, 1)
        });
        var a = Add(4 * x);
        for (int i = 0; i < 600; i++)
            Add(i * x + 10 * y);
        if (rebuild)
            world.RebuildDynamicBulk();

        Ray3D ray = new(default, 8 * x);
        bool Cast() => world.TryRayCastClosest(ray, 1, query, out _);
        Assert.That(Cast(), Is.True);
        world.UpdateShape(a, ColliderShape3D.CreateSphere(4.05f * x, 1));
        Assert.That(world.HasOverlapPoint(5.03f * x, query), Is.True);
        world.SetEnabled(a, false);
        Assert.That(Cast(), Is.False);
        world.SetEnabled(a, true);
        Assert.That(Cast(), Is.True);
        world.UpdateFilter(a, new(2));
        Assert.That(Cast(), Is.False);
        world.UpdateFilter(a, new(1));
        Assert.That(Cast(), Is.True);
        world.UpdateShape(a, ColliderShape3D.CreateSphere(1000 * y, 1));
        Assert.That(Cast(), Is.False);
        Assert.That(world.HasOverlapPoint(1000 * y, query), Is.True);
        world.Remove(a);
        Assert.That(world.HasOverlapPoint(1000 * y, query), Is.False);
        var b = Add(4 * x);
        Assert.That(b.Index, Is.EqualTo(a.Index));
        Assert.That(world.SetEnabled(a, false), Is.False);
        var c = Add(4 * x);
        Parallel.For(0, 512, _ =>
        {
            Counter hits = default;
            world.RayCastAll(ray, 1, query, ref hits);
            if (hits.Count != 2 || !world.TryRayCastClosest(ray, 1, query, out var hit) ||
                (hit.Handle != b && hit.Handle != c) || hit.Hit.Fraction != 0.375f ||
                !world.HasOverlapPoint(4 * x, query) || !world.TryClosestPoint(2 * x, 2, query, out var closest) ||
                closest.Distance != 1)
                throw new InvalidOperationException("Inconsistent coincident hits.");
        });
        world.Remove(b);
        Assert.That(world.TryRayCastClosest(ray, 1, query, out var remaining), Is.True);
        Assert.That(remaining.Handle, Is.EqualTo(c));
    }

    /// <summary>Reusing either world through full clears, incremental inserts and rebuilds must stay allocation-free.</summary>
    [Test]
    public void RepeatedPopulationRetainsStorage()
    {
        using CollisionWorld2D world2 = new();
        using CollisionWorld3D world3 = new();
        void Populate()
        {
            world2.Clear();
            world3.Clear();
            for (int i = 0; i < 128; i++)
            {
                world2.Add(new()
                {
                    Shape = ColliderShape2D.CreateSphere(i * Vector2.UnitX, 1),
                    Motion = CollisionMotionType.Dynamic
                });
                world3.Add(new()
                {
                    Shape = ColliderShape3D.CreateSphere(i * Vector3.UnitX, 1),
                    Motion = CollisionMotionType.Dynamic
                });
            }
            world2.RebuildDynamicBulk();
            world3.RebuildDynamicBulk();
        }

        Populate();
        Populate();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
            Populate();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.That(bytes, Is.Zero);
    }

    private readonly struct Pairs(HashSet<(int, int)> pairs) : IBvhPairVisitor
    {
        /// <inheritdoc/>
        public bool OnPair(int a, int b)
        {
            if (a == b || !pairs.Add(a < b ? (a, b) : (b, a)))
                throw new InvalidOperationException("Duplicate or reflexive pair.");
            return true;
        }
    }

    /// <summary>Checks live pair coverage after splits, compaction, gradual drift and long moves.</summary>
    [Test]
    public void PairsAfterChurn()
    {
        const int count = 257;
        DynamicBvhAabb2D tree2 = new();
        DynamicBvhAabb3D tree3 = new();
        int[] ids2 = new int[count], ids3 = new int[count];
        var boxes = new BoundingBox2D[count];
        var random = new Random(1284);
        HashSet<(int, int)> expected = [], actual = [];
        Pairs visitor = new(actual);
        for (int pass = 0; pass < 12; pass++)
        {
            for (int i = 0; i < count; i++)
            {
                bool replace = pass == 0 || (i + pass) % 5 == 0;
                var min = replace || i % 7 == 0
                    ? new Vector2(random.Next(32), random.Next(32))
                    : boxes[i].Min + new Vector2(i % 2 == 0 ? 0.5f : -0.5f, 0);
                boxes[i] = new(min, min + Vector2.One);
                var box3 = new BoundingBox3D(new(min, 0), new(min + Vector2.One, 1));
                if (replace)
                {
                    if (pass != 0)
                    {
                        tree2.Remove(ids2[i]);
                        tree3.Remove(ids3[i]);
                    }
                    ids2[i] = tree2.Insert(boxes[i], i);
                    ids3[i] = tree3.Insert(box3, i);
                }
                else
                {
                    tree2.UpdateBounds(ids2[i], boxes[i]);
                    tree3.UpdateBounds(ids3[i], box3);
                }
            }
            expected.Clear();
            for (int i = 0; i < count; i++)
            for (int j = i + 1; j < count; j++)
                if (boxes[i].Intersects(boxes[j]))
                    expected.Add((i, j));

            actual.Clear();
            tree2.VisitSelfOverlapPairs(ref visitor);
            Assert.That(actual.SetEquals(expected), Is.True);
            actual.Clear();
            tree3.VisitSelfOverlapPairs(ref visitor);
            Assert.That(actual.SetEquals(expected), Is.True);
        }
    }
}
