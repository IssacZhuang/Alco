using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Numerics;

namespace Alco.Test;

/// <summary>
/// Covers 2D collision world builds and shape, point, and ray casts, including the Morton builder.
/// </summary>
public class TestCollisionWorld2D
{
    /// <summary>
    /// Test collision target backed by a 2D box shape.
    /// </summary>
    private sealed class TestBoxTarget
    {
        public int id;
        public ShapeBox2D shape;
    }

    /// <summary>
    /// Test collision target backed by a 2D sphere shape.
    /// </summary>
    private sealed class TestSphereTarget
    {
        public int id;
        public ShapeSphere2D shape;
    }

    private readonly struct TestCollector : ICollisionCollector<OverlapHit2D>, ICollisionCollector<RayCastHitInfo2D>
    {
        public readonly List<int> HitIds = new();

        /// <summary>Creates an empty collector.</summary>
        public TestCollector() { }

        /// <inheritdoc/>
        public bool OnHit(in OverlapHit2D hit) => Add(hit.Target);

        /// <inheritdoc/>
        public bool OnHit(in RayCastHitInfo2D hit) => Add(hit.Target);

        private bool Add(object? target)
        {
            HitIds.Add(target is TestBoxTarget box ? box.id : ((TestSphereTarget)target!).id);
            return true;
        }
    }

    /// <summary>
    /// Tests sphere shape casts and world rebuild reuse.
    /// </summary>
    [Test(Description = "collision world 2d")]
    public void TestShapeCast2D()
    {
        using CollisionWorld2D world = new CollisionWorld2D();

        ShapeSphere2D shape1 = new ShapeSphere2D
        {
            Center = new Vector2(10, 0),
            Radius = 10.1f
        };
        TestCollector collector1 = new TestCollector();

        ShapeSphere2D shape2 = new ShapeSphere2D
        {
            Center = new Vector2(70, 0),
            Radius = 10.1f
        };
        TestCollector collector2 = new TestCollector();

        int boxCount = 100;
        for (int i = 0; i < boxCount; i++)
        {
            TestBoxTarget target = new TestBoxTarget
            {
                id = i,
                shape = new ShapeBox2D(new Vector2(i, 0), new Vector2(1, 1), Rotation2D.Identity)
            };
            world.Add(new() { Target = target, Shape = target.shape, Motion = CollisionMotionType.Dynamic });
        };

        world.RebuildDynamicBulk();

        world.Overlap(shape1, CollisionQueryFilter.All, ref collector1);
        world.Overlap(shape2, CollisionQueryFilter.All, ref collector2);

        Assert.That(collector1.HitIds.Count, Is.EqualTo(21));
        Assert.That(collector2.HitIds.Count, Is.EqualTo(21));


        //reuse test: no target

        collector1.HitIds.Clear();
        collector2.HitIds.Clear();
        world.ClearDynamic();

        world.RebuildDynamicBulk();

        world.Overlap(shape1, CollisionQueryFilter.All, ref collector1);
        world.Overlap(shape2, CollisionQueryFilter.All, ref collector2);

        Assert.That(collector1.HitIds.Count, Is.EqualTo(0));
        Assert.That(collector2.HitIds.Count, Is.EqualTo(0));


        // reuse test with target

        collector1.HitIds.Clear();
        collector2.HitIds.Clear();
        world.ClearDynamic();

        for (int i = 0; i < boxCount; i++)
        {
            TestBoxTarget target = new TestBoxTarget
            {
                id = i,
                shape = new ShapeBox2D(new Vector2(i, 0), new Vector2(1, 1), Rotation2D.Identity)
            };
            world.Add(new() { Target = target, Shape = target.shape, Motion = CollisionMotionType.Dynamic });
        };

        world.RebuildDynamicBulk();

        world.Overlap(shape1, CollisionQueryFilter.All, ref collector1);
        world.Overlap(shape2, CollisionQueryFilter.All, ref collector2);

        Assert.That(collector1.HitIds.Count, Is.EqualTo(21));
        Assert.That(collector2.HitIds.Count, Is.EqualTo(21));

    }

    /// <summary>
    /// Tests that a point cast reports all boxes containing the point.
    /// </summary>
    [Test]
    public void TestPointCast2D()
    {
        using CollisionWorld2D world = new CollisionWorld2D();

        Vector2 point = new Vector2(0, 0);
        TestCollector collector1 = new TestCollector();

        TestBoxTarget box1 = new TestBoxTarget
        {
            id = 0,
            shape = new ShapeBox2D(new Vector2(0, 0), new Vector2(1, 1), Rotation2D.Identity)
        };

        TestBoxTarget box2 = new TestBoxTarget
        {
            id = 1,
            shape = new ShapeBox2D(new Vector2(0.2f, 0), new Vector2(1, 1), Rotation2D.Identity)
        };

        TestBoxTarget box3 = new TestBoxTarget
        {
            id = 2,
            shape = new ShapeBox2D(new Vector2(0.4f, 0), new Vector2(1, 1), Rotation2D.Identity)
        };

        TestBoxTarget box4 = new TestBoxTarget
        {
            id = 3,
            shape = new ShapeBox2D(new Vector2(0.6f, 0), new Vector2(1, 1), Rotation2D.Identity)
        };

        world.Add(new() { Target = box1, Shape = box1.shape, Motion = CollisionMotionType.Dynamic });
        world.Add(new() { Target = box2, Shape = box2.shape, Motion = CollisionMotionType.Dynamic });
        world.Add(new() { Target = box3, Shape = box3.shape, Motion = CollisionMotionType.Dynamic });
        world.Add(new() { Target = box4, Shape = box4.shape, Motion = CollisionMotionType.Dynamic });

        world.RebuildDynamicBulk();

        world.OverlapPoint(point, CollisionQueryFilter.All, ref collector1);
        Assert.That(collector1.HitIds.Count, Is.EqualTo(3));
    }

    /// <summary>
    /// Tests closest-hit ray casts for hit and miss cases.
    /// </summary>
    [Test]
    public void TestRayCast2D()
    {
        using CollisionWorld2D world = new CollisionWorld2D();

        // Single hit target to avoid dependency on BVH traversal order
        TestBoxTarget targetHit = new TestBoxTarget
        {
            id = 42,
            shape = new ShapeBox2D(new Vector2(0, 0), new Vector2(1, 1), Rotation2D.Identity)
        };
        world.Add(new() { Target = targetHit, Shape = targetHit.shape, Motion = CollisionMotionType.Dynamic });

        world.RebuildDynamicBulk();

        // Ray from left to right along x-axis at y=0; should hit the box with id 0 first
        Ray2D ray1 = new Ray2D(new Vector2(-10, 0), new Vector2(100, 0));
        bool hit1 = world.TryRayCastClosest(ray1, 1, CollisionQueryFilter.All, out var hitObject1);

        // Ray above boxes at y=5, no hit expected
        Ray2D ray2 = new Ray2D(new Vector2(-10, 5), new Vector2(100, 0));
        bool hit2 = world.TryRayCastClosest(ray2, 1, CollisionQueryFilter.All, out var hitObject2);

        Assert.That(hit1, Is.True);
        Assert.That(hitObject1.Target, Is.Not.Null);
        Assert.That(((TestBoxTarget)hitObject1.Target!).id, Is.EqualTo(42));

        Assert.That(hit2, Is.False);
        Assert.That(hitObject2.Target, Is.Null);
    }

    /// <summary>
    /// Tests that a multi-hit ray cast reports every intersected box.
    /// </summary>
    [Test]
    public void TestRayCastMulti2D()
    {
        using CollisionWorld2D world = new CollisionWorld2D();

        for (int i = 0; i < 5; i++)
        {
            TestBoxTarget target = new TestBoxTarget
            {
                id = i,
                shape = new ShapeBox2D(new Vector2(i * 10, 0), new Vector2(1, 1), Rotation2D.Identity)
            };
            world.Add(new() { Target = target, Shape = target.shape, Motion = CollisionMotionType.Dynamic });
        }

        world.RebuildDynamicBulk();

        // Ray passing through all 5 boxes
        Ray2D ray = new Ray2D(new Vector2(-5, 0), new Vector2(100, 0));
        TestCollector collector = new TestCollector();
        world.RayCastAll(ray, 1, CollisionQueryFilter.All, ref collector);

        Assert.That(collector.HitIds.Count, Is.EqualTo(5));
    }

    /// <summary>
    /// Tests that a ray starting inside a sphere reports no hit.
    /// </summary>
    [Test]
    public void TestRayFromInsideSphere2D()
    {
        using CollisionWorld2D world = new CollisionWorld2D();

        TestSphereTarget target = new TestSphereTarget
        {
            id = 0,
            shape = new ShapeSphere2D { Center = new Vector2(10, 0), Radius = 5f }
        };
        world.Add(new() { Target = target, Shape = target.shape, Motion = CollisionMotionType.Dynamic });
        world.RebuildDynamicBulk();

        // Ray starts at the center of the sphere, moving outward — should NOT hit
        Ray2D ray = new Ray2D(new Vector2(10, 0), new Vector2(1, 0));
        Assert.That(world.TryRayCastClosest(ray, 1, CollisionQueryFilter.All, out _), Is.False);
    }

    /// <summary>
    /// Tests that a ray starting inside a box reports no hit.
    /// </summary>
    [Test]
    public void TestRayFromInsideBox2D()
    {
        using CollisionWorld2D world = new CollisionWorld2D();

        TestBoxTarget target = new TestBoxTarget
        {
            id = 0,
            shape = new ShapeBox2D(new Vector2(10, 0), new Vector2(5, 5), Rotation2D.Identity)
        };
        world.Add(new() { Target = target, Shape = target.shape, Motion = CollisionMotionType.Dynamic });
        world.RebuildDynamicBulk();

        // Ray starts at the center of the box, moving outward — should NOT hit
        Ray2D ray = new Ray2D(new Vector2(10, 0), new Vector2(1, 0));
        Assert.That(world.TryRayCastClosest(ray, 1, CollisionQueryFilter.All, out _), Is.False);
    }

    /// <summary>
    /// Tests that a ray from outside a sphere reports a hit.
    /// </summary>
    [Test]
    public void TestRayFromOutsideToInsideSphere2D()
    {
        using CollisionWorld2D world = new CollisionWorld2D();

        TestSphereTarget target = new TestSphereTarget
        {
            id = 0,
            shape = new ShapeSphere2D { Center = new Vector2(10, 0), Radius = 5f }
        };
        world.Add(new() { Target = target, Shape = target.shape, Motion = CollisionMotionType.Dynamic });
        world.RebuildDynamicBulk();

        // Ray starts outside the sphere, moving toward it — should hit
        Ray2D ray = new Ray2D(new Vector2(0, 0), new Vector2(20, 0));
        Assert.That(world.TryRayCastClosest(ray, 1, CollisionQueryFilter.All, out var hitTarget), Is.True);
        Assert.That(((TestSphereTarget)hitTarget.Target!).id, Is.EqualTo(0));
    }

    /// <summary>
    /// Compares bulk rebuilds with incremental insertion across repeated cycles.
    /// </summary>
    [Test]
    public void TestBulkRebuildWorld2D()
    {
        using CollisionWorld2D defaultWorld = new CollisionWorld2D();
        using CollisionWorld2D mortonWorld = new();

        for (int cycle = 0; cycle < 3; cycle++)
        {
            defaultWorld.ClearDynamic();
            mortonWorld.ClearDynamic();

            for (int i = 0; i < 40; i++)
            {
                Vector2 pos = new Vector2((i * 7) % 31, (i * 13) % 19);
                TestBoxTarget box = new TestBoxTarget
                {
                    id = i,
                    shape = new ShapeBox2D(pos, new Vector2(1, 1), Rotation2D.Identity)
                };
                TestSphereTarget sphere = new TestSphereTarget
                {
                    id = 100 + i,
                    shape = new ShapeSphere2D { Center = pos + new Vector2(0.5f, 0.5f), Radius = 0.75f }
                };
                defaultWorld.Add(new() { Target = box, Shape = box.shape, Motion = CollisionMotionType.Dynamic });
                defaultWorld.Add(new() { Target = sphere, Shape = sphere.shape, Motion = CollisionMotionType.Dynamic });
                mortonWorld.Add(new() { Target = box, Shape = box.shape, Motion = CollisionMotionType.Dynamic });
                mortonWorld.Add(new() { Target = sphere, Shape = sphere.shape, Motion = CollisionMotionType.Dynamic });
            }

            mortonWorld.RebuildDynamicBulk();

            ShapeSphere2D castSphere = new ShapeSphere2D { Center = new Vector2(15, 9), Radius = 5 };
            TestCollector defaultCollector = new TestCollector();
            TestCollector mortonCollector = new TestCollector();
            defaultWorld.Overlap(castSphere, CollisionQueryFilter.All, ref defaultCollector);
            mortonWorld.Overlap(castSphere, CollisionQueryFilter.All, ref mortonCollector);
            defaultCollector.HitIds.Sort();
            mortonCollector.HitIds.Sort();
            Assert.That(mortonCollector.HitIds, Is.EqualTo(defaultCollector.HitIds));
            Assert.That(mortonCollector.HitIds.Count, Is.GreaterThan(0));

            Ray2D ray = new Ray2D(new Vector2(-5, -5), new Vector2(80, 40));
            TestCollector defaultRay = new TestCollector();
            TestCollector mortonRay = new TestCollector();
            defaultWorld.RayCastAll(ray, 1, CollisionQueryFilter.All, ref defaultRay);
            mortonWorld.RayCastAll(ray, 1, CollisionQueryFilter.All, ref mortonRay);
            defaultRay.HitIds.Sort();
            mortonRay.HitIds.Sort();
            Assert.That(mortonRay.HitIds, Is.EqualTo(defaultRay.HitIds));
            Assert.That(mortonRay.HitIds.Count, Is.GreaterThan(0));

            bool defaultHit = defaultWorld.TryRayCastClosest(ray, 1, CollisionQueryFilter.All, out var defaultTarget);
            bool mortonHit = mortonWorld.TryRayCastClosest(ray, 1, CollisionQueryFilter.All, out var mortonTarget);
            Assert.That(mortonHit, Is.EqualTo(defaultHit));
            Assert.That(mortonHit, Is.True);
            Assert.That(mortonTarget.Target, Is.EqualTo(defaultTarget.Target));
            Assert.That(mortonTarget.Hit.Fraction, Is.EqualTo(defaultTarget.Hit.Fraction));
        }
    }

    private static readonly Vector2 X = Vector2.UnitX;
    private static readonly Vector2 Y = Vector2.UnitY;

    private ref struct Results<T> : ICollisionCollector<T>
    {
        public T Last;
        public int Count;
        public bool Stop;

        /// <inheritdoc/>
        public bool OnHit(in T hit)
        {
            Last = hit;
            Count++;
            return !Stop;
        }
    }

    private ref struct Predicate(ColliderHandle2D accepted) : ICollisionFilter2D
    {
        public int Calls;

        /// <inheritdoc/>
        public bool ShouldCollide(ColliderHandle2D handle, object? target, int subShapeIndex)
        {
            Calls++;
            return handle == accepted && subShapeIndex == 42 && target != null;
        }
    }

    private static ColliderShape2D Shape(int kind, Vector2 center) => kind switch
    {
        0 => ColliderShape2D.CreateSphere(center, 1),
        1 => ColliderShape2D.CreateBox(center, new Vector2(2)),
        3 => ColliderShape2D.CreateConvexPolygon([center - X - Y, center + X - Y, center + X + Y, center - X + Y]),
        _ => ColliderShape2D.CreateCapsule(center - Y, center + Y, 1)
    };

    /// <summary>Verifies immediate changes, slot reuse and independent tier clearing.</summary>
    [Test]
    public void Lifecycle()
    {
        using CollisionWorld2D world = new();
        object target = new();
        var stat = world.Add(new() { Shape = Shape(1, X), Target = target });
        var moving = world.Add(new() { Shape = Shape(0, X), Motion = CollisionMotionType.Dynamic });
        Assert.That(world.Count, Is.EqualTo(2));
        Assert.That(world.IsAlive(ColliderHandle2D.Invalid), Is.False);
        Assert.That(world.TryGetShape(stat, out var shape), Is.True);
        Assert.That(shape.Box.Center, Is.EqualTo(X));
        Assert.That(world.TryGetTarget(stat, out var owner), Is.True);
        Assert.That(owner, Is.SameAs(target));
        Assert.That(world.TryGetFilter(stat, out var filter), Is.True);
        Assert.That(filter, Is.EqualTo(CollisionFilter.Default));
        Assert.That(world.HasOverlapPoint(X, CollisionQueryFilter.StaticOnly), Is.True);
        world.CommitStaticChanges();
        world.RebuildDynamicBulk();
        Assert.That(world.UpdateShape(stat, Shape(2, 100 * X)), Is.True);
        Assert.That(world.UpdateShape(moving, Shape(1, -X * 10)), Is.True);
        Assert.That(world.HasOverlapPoint(X, CollisionQueryFilter.All), Is.False);
        Assert.That(world.HasOverlapPoint(100 * X, CollisionQueryFilter.StaticOnly), Is.True);
        Assert.That(world.HasOverlapPoint(-10 * X, CollisionQueryFilter.DynamicOnly), Is.True);
        world.CommitStaticChanges();
        Assert.That(world.HasOverlapPoint(100 * X, CollisionQueryFilter.StaticOnly), Is.True);
        Assert.That(world.SetEnabled(stat, false), Is.True);
        Assert.That(world.HasOverlapPoint(100 * X, CollisionQueryFilter.All), Is.False);
        Assert.That(world.SetEnabled(stat, true), Is.True);
        Assert.That(world.UpdateFilter(stat, new(6, 1, 7)), Is.True);
        Assert.That(world.HasOverlapPoint(100 * X, new(MaskBits: 1)), Is.False);
        Assert.That(world.HasOverlapPoint(100 * X, new(MaskBits: 2, RequiredCategoryBits: 6)), Is.True);
        Assert.That(world.HasOverlapPoint(100 * X, new(RequiredCategoryBits: 7)), Is.False);
        Assert.That(world.HasOverlapPoint(100 * X, new(IgnoreGroupId: 7)), Is.False);
        Assert.That(world.TryGetFilter(stat, out filter), Is.True);
        Assert.That(filter.IgnoreGroupId, Is.EqualTo(7));
        Assert.That(world.Remove(stat), Is.True);
        Assert.That(world.Remove(stat), Is.False);
        var next = world.Add(new() { Shape = Shape(0, X), Enabled = false });
        Assert.That(next.Index, Is.EqualTo(stat.Index));
        Assert.That(next.Generation, Is.Not.EqualTo(stat.Generation));
        Assert.That(world.TryGetTarget(stat, out _), Is.False);
        Assert.That(world.TryGetShape(stat, out _), Is.False);
        Assert.That(world.TryGetFilter(stat, out _), Is.False);
        Assert.That(world.SetEnabled(stat, true), Is.False);
        Assert.That(world.UpdateFilter(stat, default), Is.False);
        Assert.That(world.UpdateShape(stat, shape), Is.False);
        Assert.That(world.HasOverlapPoint(X, CollisionQueryFilter.All), Is.False);
        world.ClearDynamic();
        Assert.That(world.IsAlive(moving), Is.False);
        Assert.That(world.IsAlive(next), Is.True);
        Assert.That(world.StaticCount, Is.EqualTo(1));
        moving = world.Add(new() { Shape = shape, Motion = CollisionMotionType.Dynamic });
        world.ClearStatic();
        Assert.That(world.IsAlive(next), Is.False);
        Assert.That(world.DynamicCount, Is.EqualTo(1));
        world.Clear();
        Assert.That(world.IsAlive(moving), Is.False);
        Assert.That(world.Count, Is.Zero);
    }

    /// <summary>Unloading an owner chunk invalidates even disabled entries and leaves moved entries intact.</summary>
    [TestCase(ChunkedTlasMode2D.Dynamic)]
    [TestCase(ChunkedTlasMode2D.MortonSimd)]
    public void UnloadAndReuse(ChunkedTlasMode2D mode)
    {
        using CollisionWorld2D world = new(8, 1, mode);
        var first = world.Add(new() { Shape = Shape(0, -X) });
        var second = world.Add(new() { Shape = Shape(0, -X), Enabled = false });
        var moved = world.Add(new() { Shape = Shape(0, -X) });
        Assert.That(world.DirtyStaticChunkCount, Is.EqualTo(1));
        world.CommitStaticChanges();
        Assert.That(world.DirtyStaticChunkCount, Is.Zero);
        world.UpdateShape(moved, Shape(0, 9 * X));
        Assert.That(world.StaticChunkCount, Is.EqualTo(2));
        Assert.That(world.UnloadStaticChunk(new(-1, 0)), Is.EqualTo(2));
        Assert.That(world.UnloadStaticChunk(new(-1, 0)), Is.Zero);
        Assert.That(world.StaticChunkCount, Is.EqualTo(1));
        world.Add(new() { Shape = Shape(0, -X) });
        world.Add(new() { Shape = Shape(0, -X) });
        Assert.That(world.Remove(first), Is.False);
        Assert.That(world.Remove(second), Is.False);
        Assert.That(world.IsAlive(moved), Is.True);
        Assert.That(world.HasOverlapPoint(9 * X, CollisionQueryFilter.All), Is.True);
        world.CommitStaticChanges();
        Assert.That(world.StaticCount, Is.EqualTo(3));
    }

    /// <summary>Checks all shape combinations in both tiers before and after compilation.</summary>
    [TestCase(CollisionMotionType.Static)]
    [TestCase(CollisionMotionType.Dynamic)]
    public void AllQueryFamilies(CollisionMotionType motion)
    {
        using CollisionWorld2D world = new();
        var all = CollisionQueryFilter.All;
        for (int a = 0; a < 4; a++)
        for (int b = 0; b < 4; b++)
        {
            var shape = Shape(a, X * 0.5f);
            var target = Shape(b, X);
            object owner = new();
            var handle = world.Add(new() { Shape = target, Motion = motion, Target = owner, SubShapeIndex = 42 });
            for (int pass = 0; pass < 2; pass++)
            {
                Predicate filter = new(handle);
                Results<OverlapHit2D> overlaps = default;
                world.Overlap(shape, all, ref overlaps, ref filter);
                world.OverlapPoint(X, all, ref overlaps, ref filter);
                world.OverlapAabb(shape.GetBoundingBox(), all, ref overlaps, ref filter);
                Assert.That(overlaps.Count, Is.EqualTo(3));
                Assert.That(overlaps.Last, Is.EqualTo(new OverlapHit2D(handle, owner, 42)));
                Assert.That(filter.Calls, Is.EqualTo(3));
                Results<ContactHit2D> contacts = default;
                world.ComputeContacts(shape, all, ref contacts, ref filter);
                Assert.That(contacts.Count, Is.EqualTo(1));
                Assert.That(contacts.Last.Manifold.MaxDepth, Is.GreaterThan(0));
                Assert.That(Vector2.Dot(contacts.Last.Manifold.Normal, X), Is.LessThan(0));
                var start = Shape(a, -4 * X);
                var delta = 10 * X;
                Assert.That(world.TryShapeCastClosest(start, delta, 1, all, ref filter, out var sweep), Is.True);
                Assert.That(sweep.Hit.Fraction, Is.EqualTo(0.3f).Within(0.0001f));
                Results<ShapeCastHitInfo2D> sweeps = default;
                world.ShapeCastAll(start, delta, 1, all, ref sweeps, ref filter);
                Assert.That(sweeps.Last, Is.EqualTo(sweep));
                Assert.That(world.TryShapeCastClosest(start, delta, 0.25f, all, out _), Is.False);
                Assert.That(world.TryShapeCastClosest(shape, default, 0, all, out var initial), Is.True);
                Assert.That(initial.Hit.StartedOverlapping, Is.True);
                Ray2D ray = new(-4 * X, delta);
                Assert.That(world.TryRayCastClosest(ray, 1, all, ref filter, out var rayHit), Is.True);
                Assert.That(rayHit.Hit.Fraction, Is.EqualTo(0.4f).Within(0.0001f));
                Results<RayCastHitInfo2D> rays = default;
                world.RayCastAll(ray, 1, all, ref rays, ref filter);
                Assert.That(rays.Last, Is.EqualTo(rayHit));
                Assert.That(world.TryRayCastClosest(new(X, delta), 1, all, out _), Is.False);
                Assert.That(world.TryRayCastClosest(new(X, delta), 1, all, out var inside, true), Is.True);
                Assert.That(inside.Hit.StartedInside, Is.True);
                Assert.That(world.TryClosestPoint(-4 * X, 4, all, ref filter, out var point), Is.True);
                Assert.That(point.PointOnTarget, Is.EqualTo(Vector2.Zero));
                Assert.That(world.TryClosestPoint(start, 3, all, ref filter, out var nearest), Is.True);
                Assert.That(nearest.Distance, Is.EqualTo(3).Within(0.0001f));
                Assert.That(world.TryClosestPoint(start, 2.99f, all, out _), Is.False);
                Assert.That(world.TryClosestPoint(X, 0, all, out var contained), Is.True);
                Assert.That(contained.IsOverlapping, Is.True);
                world.CommitStaticChanges();
                world.RebuildDynamicBulk();
            }
            world.Clear();
        }
    }

    /// <summary>Checks predicate rejection, early stops, nearest limits and exact pair filtering.</summary>
    [Test]
    public void FiltersAndPairs()
    {
        using CollisionWorld2D world = new(dynamicFattenMargin: 2);
        var all = CollisionQueryFilter.All;
        var a = world.Add(new() { Shape = Shape(0, X), Motion = CollisionMotionType.Dynamic, Filter = new(1, 3, 1) });
        var b = world.Add(new() { Shape = Shape(0, X * 2), Motion = CollisionMotionType.Dynamic, Filter = new(2, 3, 2) });
        var c = world.Add(new() { Shape = Shape(0, X * 3), Filter = new(1, 3, 1), Target = this, SubShapeIndex = 42 });
        world.Add(new() { Shape = Shape(0, X * 3), Filter = new(1, 0) });
        world.Add(new() { Shape = Shape(0, X * 3), Filter = new(4, 3) });
        world.Add(new() { Shape = Shape(0, X * 3), Enabled = false });
        world.Add(new() { Shape = Shape(0, X * 5) });
        var diagonal = world.Add(new() { Shape = Shape(0, 3.8f * X + 1.8f * Y) });
        for (int i = 0; i < 2; i++)
        {
            Results<ColliderPair2D> pairs = default;
            world.CollectPotentialDynamicPairs(ref pairs);
            Assert.That(pairs.Count, Is.EqualTo(3));
            Results<ContactPair2D> contacts = default;
            world.ComputeDynamicContactPairs(ref contacts);
            Assert.That(contacts.Count, Is.EqualTo(2));
            Assert.That(contacts.Last.A, Is.EqualTo(b));
            Assert.That(contacts.Last.B, Is.EqualTo(c));
            Assert.That(contacts.Last.Manifold.Normal, Is.EqualTo(-X));
            pairs = default;
            world.CollectPotentialDynamicPairs(ref pairs, false);
            Assert.That(pairs.Count, Is.EqualTo(1));
            pairs = new() { Stop = true };
            world.CollectPotentialDynamicPairs(ref pairs);
            Assert.That(pairs.Count, Is.EqualTo(1));
            Predicate filter = new(c);
            Ray2D ray = new(-X * 2, X * 10);
            Assert.That(world.TryRayCastClosest(ray, 1, all, out var first), Is.True);
            Assert.That(first.Handle, Is.EqualTo(a));
            Assert.That(world.TryRayCastClosest(ray, 1, all, ref filter, out var later), Is.True);
            Assert.That(later.Handle, Is.EqualTo(c));
            Assert.That(filter.Calls, Is.GreaterThan(1));
            Results<RayCastHitInfo2D> rays = new() { Stop = true };
            world.RayCastAll(ray, 1, all, ref rays);
            Assert.That(rays.Count, Is.EqualTo(1));
            Results<OverlapHit2D> overlaps = new() { Stop = true };
            world.Overlap(Shape(1, 2 * X), all, ref overlaps);
            Assert.That(overlaps.Count, Is.EqualTo(1));
            world.CommitStaticChanges();
        }
        world.SetEnabled(b, false);
        world.Remove(diagonal);
        Results<ColliderPair2D> remaining = default;
        world.CollectPotentialDynamicPairs(ref remaining);
        Assert.That(remaining.Count, Is.Zero);
    }

    private static int Read(CollisionWorld2D world, ColliderHandle2D handle)
    {
        Predicate filter = new(handle);
        var all = CollisionQueryFilter.All;
        Results<OverlapHit2D> overlaps = default;
        Results<ContactHit2D> contacts = default;
        Results<RayCastHitInfo2D> rays = default;
        Results<ShapeCastHitInfo2D> sweeps = default;
        int nearestCount = 0;
        var shape = Shape(1, X);
        var start = Shape(0, -4 * X);
        Ray2D ray = new(-4 * X, X * 10);
        world.Overlap(shape, all, ref overlaps, ref filter);
        world.OverlapAabb(shape.GetBoundingBox(), all, ref overlaps);
        world.OverlapPoint(X, all, ref overlaps);
        world.ComputeContacts(shape, all, ref contacts);
        world.RayCastAll(ray, 1, all, ref rays);
        world.ShapeCastAll(start, ray.Displacement, 1, all, ref sweeps);
        if (world.TryClosestPoint(start, 10, all, out _))
            nearestCount++;
        if (world.TryClosestPoint(ray.Origin, 10, all, ref filter, out _))
            nearestCount++;
        if (!world.TryRayCastClosest(ray, 1, all, out var first) || first.Handle != handle ||
            !world.TryShapeCastClosest(start, ray.Displacement, 1, all, out var sweep) || sweep.Handle != handle)
            return -1;
        return overlaps.Count + contacts.Count + rays.Count + sweeps.Count + nearestCount;
    }

    /// <summary>Runs all five query families concurrently against both tiers.</summary>
    [Test]
    public void ConcurrentReads()
    {
        using CollisionWorld2D world = new();
        var handle = world.Add(new() { Shape = Shape(0, X), Target = this, SubShapeIndex = 42 });
        for (int i = 0; i < 128; i++)
            world.Add(new() { Shape = Shape(i % 4, (i + 2) * X), Motion = (CollisionMotionType)(i % 2) });
        world.RebuildDynamicBulk();
        for (int pass = 0; pass < 2; pass++)
        {
            int expected = Read(world, handle);
            Assert.That(expected, Is.GreaterThan(10));
            Parallel.For(0, 1000, _ =>
            {
                if (Read(world, handle) != expected)
                    throw new InvalidOperationException("Concurrent query mismatch.");
            });
            world.CommitStaticChanges();
        }
    }

    /// <summary>Measures steady-state reads, updates, chunk moves, pair generation and bulk rebuilds.</summary>
    [Test]
    public void ZeroAllocations()
    {
        using CollisionWorld2D world = new();
        var stat = world.Add(new() { Shape = Shape(0, X), Target = this, SubShapeIndex = 42 });
        var moving = world.Add(new() { Shape = Shape(0, X * 2), Motion = CollisionMotionType.Dynamic });
        var movingStatic = world.Add(new() { Shape = Shape(1, X * 100) });
        for (int i = 0; i < 48; i++)
            world.Add(new() { Shape = Shape(1, X * (200 + i)), Motion = (CollisionMotionType)(i & 1) });
        world.CommitStaticChanges();
        for (int pass = 0; pass < 2; pass++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            int sum = 0;
            for (int i = 0; i < 256; i++)
            {
                sum += Read(world, stat);
                world.UpdateShape(moving, Shape(0, X * (2 + (i & 1))));
                world.UpdateShape(movingStatic, Shape(1, (i & 1) == 0 ? -100 * X : 100 * X));
                Results<ContactPair2D> pairs = default;
                world.ComputeDynamicContactPairs(ref pairs);
                world.RebuildDynamicBulk();
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Assert.That(sum, Is.Positive);
            if (pass > 0)
                Assert.That(bytes, Is.Zero);
        }
    }

    /// <summary>Checks disposal of compiled trees and build scratch, including repeat disposal.</summary>
    [Test]
    public void NativeBuffers()
    {
        using CollisionWorld2D world = new();
        for (int i = 0; i < 128; i++)
            world.Add(new() { Shape = Shape(1, (i / 24 * 100 + i % 4) * X) });
        using JobScheduler scheduler = new(frameWorkerCount: 2, backgroundWorkerCount: 1);
        world.CommitStaticChanges(scheduler);
        Assert.That(world.NativeMemoryBytes, Is.Positive);
        world.Dispose();
        Assert.That(world.NativeMemoryBytes, Is.Zero);
        Assert.That(world.Count, Is.Zero);
        world.Dispose();
    }

    /// <summary>Verifies closed upper bounds, zero displacement and predicate-free early termination.</summary>
    [Test]
    public void InclusiveLimits()
    {
        using CollisionWorld2D world = new(dynamicFattenMargin: 0);
        var all = CollisionQueryFilter.All;
        var target = world.Add(new() { Shape = Shape(1, 5 * X) });
        world.Add(new() { Shape = Shape(1, 8 * X), Motion = CollisionMotionType.Dynamic });
        for (int pass = 0; pass < 2; pass++)
        {
            Ray2D ray = new(default, 8 * X);
            Assert.That(world.TryRayCastClosest(ray, 0.5f, all, out var rayHit), Is.True);
            Assert.That(rayHit.Handle, Is.EqualTo(target));
            Assert.That(world.TryRayCastClosest(ray, MathF.BitDecrement(0.5f), all, out _), Is.False);
            Assert.That(world.TryRayCastClosest(new(X * 5, default), 0, all, out _, true), Is.True);
            Assert.That(world.TryShapeCastClosest(Shape(0, X), 4 * X, 0.5f, all, out var cast), Is.True);
            Assert.That(cast.Handle, Is.EqualTo(target));
            Assert.That(world.TryClosestPoint(Vector2.Zero, 4, all, out var point), Is.True);
            Assert.That(point.Handle, Is.EqualTo(target));
            Assert.That(world.TryClosestPoint(X * 5, -1, all, out _), Is.False);
            Assert.That(world.TryClosestPoint(Vector2.Zero, MathF.BitDecrement(4), all, out _), Is.False);
            Assert.That(world.TryShapeCastClosest(Shape(1, X), default, 1, all, out _), Is.False);
            Results<ShapeCastHitInfo2D> sweeps = new() { Stop = true };
            world.ShapeCastAll(Shape(0, X), 10 * X, 1, all, ref sweeps);
            Assert.That(sweeps.Count, Is.EqualTo(1));
            world.CommitStaticChanges();
        }
    }

    /// <summary>Exercises the same clear, register, rebuild and point-query cycle as a batch client.</summary>
    [Test]
    public void BatchCycleAllocations()
    {
        using CollisionWorld2D world = new();
        for (int pass = 0; pass < 2; pass++)
        {
            Results<OverlapHit2D> hits = default;
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int cycle = 0; cycle < 32; cycle++)
            {
                world.ClearDynamic();
                for (int i = 0; i < 128; i++)
                    world.Add(new() { Shape = Shape(1, X * i), Target = this, Motion = CollisionMotionType.Dynamic });
                world.RebuildDynamicBulk();
                world.OverlapPoint(X, CollisionQueryFilter.DynamicOnly, ref hits);
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Assert.That(hits.Count, Is.EqualTo(96));
            if (pass > 0)
                Assert.That(bytes, Is.Zero);
        }
    }

    /// <summary>Checks that abandoned worlds release all tracked tree and builder allocations.</summary>
    [Test, NonParallelizable]
    public void Finalization()
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference Build()
        {
            CollisionWorld2D world = new();
            for (int i = 0; i < 100; i++)
                world.Add(new() { Shape = Shape(0, X * (i % 5)) });
            world.CommitStaticChanges();
            Assert.That(world.NativeMemoryBytes, Is.Positive);
            return new(world);
        }

        HashSet<IntPtr> before = new();
        foreach (var allocation in AllocationTracker.GetAllocated())
            before.Add(allocation.pointer);
        var weak = Build();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(weak.IsAlive, Is.False);
        foreach (var allocation in AllocationTracker.GetAllocated())
        {
            if (allocation.stackTrace.Contains(nameof(CollisionWorld2D), StringComparison.Ordinal))
                Assert.That(before.Contains(allocation.pointer), Is.True, allocation.stackTrace);
        }
    }

    /// <summary>Compares mixed-tier queries with exhaustive narrowphase tests across live edits.</summary>
    [TestCase(ChunkedTlasMode2D.MortonSimd, 16)]
    [TestCase(ChunkedTlasMode2D.MortonSimd, int.MaxValue)]
    [TestCase(ChunkedTlasMode2D.Dynamic, 2)]
    public void MixedScene(ChunkedTlasMode2D mode, int threshold)
    {
        using CollisionWorld2D world = new(4, threshold, mode);
        FastRandom random = new(938);
        ColliderShape2D[] shapes = new ColliderShape2D[80];
        ColliderHandle2D[] handles = new ColliderHandle2D[shapes.Length];
        var all = CollisionQueryFilter.All;

        ColliderShape2D Sample(int i)
        {
            var center = random.NextVector2(-8, 8);
            return i % 4 == 1
                ? ColliderShape2D.CreateBox(center, random.NextVector2(0.3f, 3), random.NextRotation2D())
                : Shape(i % 4, center);
        }

        for (int i = 0; i < shapes.Length; i++)
        {
            shapes[i] = Sample(i);
            handles[i] = world.Add(new() { Shape = shapes[i], Motion = (CollisionMotionType)(i / 3 % 2) });
        }
        for (int pass = 0; pass < 4; pass++)
        {
            if (pass == 2)
            {
                for (int i = 0; i < shapes.Length; i += 5)
                {
                    shapes[i] = Sample(i + 1);
                    world.UpdateShape(handles[i], shapes[i]);
                }
            }
            if ((pass & 1) != 0)
            {
                world.CommitStaticChanges();
                world.RebuildDynamicBulk();
            }
            for (int i = 0; i < 30; i++)
            {
                var query = Sample(i);
                var ray = new Ray2D(random.NextVector2(-10, 10), random.NextVector2(-16, 16));
                int touches = 0, manifolds = 0, rayCount = 0, castCount = 0;
                float distance = float.PositiveInfinity, rayT = 1, castT = 1;
                foreach (ref readonly var target in shapes.AsSpan())
                {
                    if (Collision2D.TestOverlap(query, target))
                        touches++;
                    if (Collision2D.TryComputeManifold(query, target, out _))
                        manifolds++;
                    if (Collision2D.TryRayCast(ray, target, out var hit))
                    {
                        rayCount++;
                        rayT = Math.Min(rayT, hit.Fraction);
                    }
                    if (Collision2D.TryShapeCast(query, ray.Displacement, target, out var sweep, 1))
                    {
                        castCount++;
                        castT = Math.Min(castT, sweep.Fraction);
                    }
                    distance = Math.Min(distance, Collision2D.ComputeDistance(query, target).Distance);
                }
                Results<OverlapHit2D> overlaps = default;
                Results<ContactHit2D> contacts = default;
                Results<RayCastHitInfo2D> rays = default;
                Results<ShapeCastHitInfo2D> casts = default;
                world.Overlap(query, all, ref overlaps);
                world.ComputeContacts(query, all, ref contacts);
                world.RayCastAll(ray, 1, all, ref rays);
                world.ShapeCastAll(query, ray.Displacement, 1, all, ref casts);
                Assert.That(overlaps.Count, Is.EqualTo(touches));
                Assert.That(contacts.Count, Is.EqualTo(manifolds));
                Assert.That(rays.Count, Is.EqualTo(rayCount));
                Assert.That(casts.Count, Is.EqualTo(castCount));
                Assert.That(world.TryRayCastClosest(ray, 1, all, out var firstRay), Is.EqualTo(rayCount > 0));
                Assert.That(world.TryShapeCastClosest(query, ray.Displacement, 1, all, out var firstCast),
                    Is.EqualTo(castCount > 0));
                if (rayCount > 0)
                    Assert.That(firstRay.Hit.Fraction, Is.EqualTo(rayT).Within(1e-5f));
                if (castCount > 0)
                    Assert.That(firstCast.Hit.Fraction, Is.EqualTo(castT).Within(1e-5f));
                Assert.That(world.TryClosestPoint(query, float.PositiveInfinity, all, out var nearest), Is.True);
                Assert.That(nearest.Distance, Is.EqualTo(distance).Within(1e-5f));
            }
        }
    }

    /// <summary>Checks broadphase regions, large objects, signed chunks and fixed ownership across updates.</summary>
    [TestCase(ChunkedTlasMode2D.Dynamic)]
    [TestCase(ChunkedTlasMode2D.MortonSimd)]
    public void StaticChunkBoundaries(ChunkedTlasMode2D mode)
    {
        using CollisionWorld2D world = new(32, 4, mode);
        var all = CollisionQueryFilter.All;
        var far = new Vector2(50000);
        var pinned = world.Add(new() { Shape = Shape(0, -far), StaticChunk = new(0, 0) });
        var huge = world.Add(new() { Shape = ColliderShape2D.CreateBox(new(-30), new(80)) });
        world.Add(new() { Shape = Shape(0, far) });
        world.Add(new() { Shape = Shape(1, default) });
        Assert.That(world.HasOverlapPoint(-far, all), Is.True);
        world.CommitStaticChanges();
        Assert.That(world.NativeMemoryBytes, Is.Positive);
        world.ReleaseStaticAcceleration();
        Assert.That(world.NativeMemoryBytes, Is.Zero);
        Assert.That(world.IsAlive(pinned), Is.True);
        Assert.That(world.HasOverlapPoint(-far, all), Is.True);
        world.CommitStaticChanges();
        Assert.That(world.NativeMemoryBytes, Is.Positive);
        Assert.That(world.TryRayCastClosest(new(far - 10 * X, 20 * X), 0.4f, all, out _), Is.False);
        Assert.That(world.TryRayCastClosest(new(far - 10 * X, 20 * X), 0.5f, all, out var hit), Is.True);
        Assert.That(hit.Hit.Fraction, Is.EqualTo(0.45f).Within(0.001f));
        Results<OverlapHit2D> region = default;
        var bounds = new BoundingBox2D(far + new Vector2(0.9f), far + Vector2.One);
        world.OverlapBroadphase(bounds, all, ref region);
        Assert.That(region.Count, Is.EqualTo(1));
        Assert.That(world.HasOverlapAabb(bounds, all), Is.False);
        Assert.That(world.HasOverlapPoint(new(5), all), Is.True);
        Assert.That(world.Remove(huge), Is.True);
        Assert.That(world.HasOverlapPoint(new(5), all), Is.False);
        world.UpdateShape(pinned, Shape(0, -far + 100 * X));
        world.CommitStaticChanges();
        Assert.That(world.HasOverlapPoint(-far + 100 * X, all), Is.True);
        Results<OverlapHit2D> stop = new() { Stop = true };
        world.Overlap(ColliderShape2D.CreateBox(default, new(120000)), all, ref stop);
        Assert.That(stop.Count, Is.EqualTo(1));
        Assert.That(world.UnloadStaticChunk(new(0, 0)), Is.EqualTo(2));
        Assert.That(world.IsAlive(pinned), Is.False);
        Assert.That(world.StaticCount, Is.EqualTo(1));
    }

    /// <summary>Default convex polygons cannot enter the world and NaN query limits produce no hits.</summary>
    [Test]
    public void DefaultPolygonRejectedAndNaNLimitsReturnEmpty()
    {
        using CollisionWorld2D world = new();
        Assert.Throws<ArgumentException>(() => world.Add(new() { Shape = default(ShapeConvexPolygon2D) }));

        var handle = world.Add(new() { Shape = ColliderShape2D.CreateBox(default, new(2)), Motion = CollisionMotionType.Static });
        world.Add(new() { Shape = ColliderShape2D.CreateBox(default, new(2)), Motion = CollisionMotionType.Dynamic });
        world.CommitStaticChanges();
        Assert.That(world.UpdateShape(handle, default(ShapeConvexPolygon2D)), Is.False);

        var all = CollisionQueryFilter.All;
        var ray = new Ray2D(-3 * X, 6 * X);
        var probe = ColliderShape2D.CreateSphere(-3 * X, 0.5f);
        Results<RayCastHitInfo2D> rays = default;
        Results<ShapeCastHitInfo2D> casts = default;

        world.RayCastAll(ray, float.NaN, all, ref rays, reportStartInside: true);
        world.ShapeCastAll(probe, 6 * X, float.NaN, all, ref casts);
        Assert.That(rays.Count, Is.Zero);
        Assert.That(casts.Count, Is.Zero);
        Assert.That(world.TryRayCastClosest(ray, float.NaN, all, out _, reportStartInside: true), Is.False);
        Assert.That(world.TryShapeCastClosest(probe, 6 * X, float.NaN, all, out _), Is.False);
        Assert.That(world.TryClosestPoint(Vector2.Zero, float.NaN, all, out _), Is.False);
        Assert.That(world.TryClosestPoint(probe, float.NaN, all, out _), Is.False);
    }

    /// <summary>Verifies zero-initialized filter/descriptor defaults and List/filterless convenience overloads.</summary>
    [Test]
    public void SafeDefaultsAndConvenienceOverloads()
    {
        Assert.That(default(CollisionFilter), Is.EqualTo(CollisionFilter.Default));
        Assert.That(default(CollisionQueryFilter), Is.EqualTo(CollisionQueryFilter.All));

        ColliderDesc2D defaultDesc = default;
        Assert.That(defaultDesc.Enabled, Is.True);
        Assert.That(defaultDesc.Filter, Is.EqualTo(CollisionFilter.Default));
        defaultDesc = defaultDesc with { Shape = Shape(1, X) };

        using CollisionWorld2D world = new();
        var handle = world.Add(defaultDesc);
        Assert.That(world.IsEnabled(handle), Is.True);
        Assert.That(world.HasOverlapPoint(X), Is.True);
        Assert.That(world.HasOverlap(Shape(0, X * 0.5f)), Is.True);
        Assert.That(world.HasOverlapAabb(Shape(0, X * 0.5f).GetBoundingBox()), Is.True);

        List<OverlapHit2D> overlaps = new();
        world.Overlap(Shape(0, X * 0.5f), overlaps);
        Assert.That(overlaps, Has.Count.EqualTo(1));
        overlaps.Clear();
        world.OverlapPoint(X, overlaps);
        Assert.That(overlaps, Has.Count.EqualTo(1));
        overlaps.Clear();
        world.OverlapAabb(Shape(0, X * 0.5f).GetBoundingBox(), overlaps);
        Assert.That(overlaps, Has.Count.EqualTo(1));
        overlaps.Clear();
        world.OverlapBroadphase(Shape(0, X * 0.5f).GetBoundingBox(), overlaps);
        Assert.That(overlaps, Has.Count.EqualTo(1));

        List<ContactHit2D> contacts = new();
        world.ComputeContacts(Shape(0, X * 0.5f), contacts);
        Assert.That(contacts, Has.Count.EqualTo(1));

        List<RayCastHitInfo2D> rays = new();
        world.RayCastAll(new(-4 * X, 10 * X), rays);
        Assert.That(rays, Has.Count.EqualTo(1));
        Assert.That(world.TryRayCastClosest(new(-4 * X, 10 * X), out var rayHit), Is.True);
        Assert.That(rayHit.Handle, Is.EqualTo(handle));

        List<ShapeCastHitInfo2D> sweeps = new();
        world.ShapeCastAll(Shape(0, -4 * X), 10 * X, sweeps);
        Assert.That(sweeps, Has.Count.EqualTo(1));
        Assert.That(world.TryShapeCastClosest(Shape(0, -4 * X), 10 * X, out var sweepHit), Is.True);
        Assert.That(sweepHit.Handle, Is.EqualTo(handle));

        Assert.That(world.TryClosestPoint(-4 * X, 5f, out var ptHit), Is.True);
        Assert.That(ptHit.Handle, Is.EqualTo(handle));
        Assert.That(world.TryClosestPoint(Shape(0, -4 * X), 5f, out var shHit), Is.True);
        Assert.That(shHit.Handle, Is.EqualTo(handle));
    }
}
