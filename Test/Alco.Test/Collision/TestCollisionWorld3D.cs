#nullable enable
using System.Collections.Generic;
using System.Numerics;
using TestFramework;

namespace Alco.Test;

/// <summary>
/// Covers 3D collision world builds and shape, point, and ray casts.
/// </summary>
public class TestCollisionWorld3D
{
    /// <summary>
    /// Test collision target backed by a 3D box shape.
    /// </summary>
    public class TestBoxTarget
    {
        public int id;
        public ShapeBox3D shape;
    }

    /// <summary>
    /// Test collision target backed by a 3D sphere shape.
    /// </summary>
    public class TestSphereTarget
    {
        public int id;
        public ShapeSphere3D shape;
    }

    /// <summary>
    /// Collects hit ids from collision and ray casts.
    /// </summary>
    public struct TestCollector : ICollisionCastCollector, IRayCastCollector3D
    {
        public List<int> hitIds;
        /// <summary>
        /// Initializes an empty hit id list.
        /// </summary>
        public TestCollector() { hitIds = new List<int>(); }

        /// <summary>
        /// Records the id of a hit box target and continues the cast.
        /// </summary>
        /// <param name="target">Object reported by the cast.</param>
        /// <returns>True to continue collecting hits.</returns>
        public bool OnHit(object target)
        {
            if (target is TestBoxTarget box)
            {
                hitIds.Add(box.id);
            }
            return true;
        }

        /// <summary>
        /// Records the id of a hit box target and continues the cast.
        /// </summary>
        /// <param name="target">Object reported by the cast.</param>
        /// <param name="hit">Hit details, which are ignored.</param>
        /// <returns>True to continue collecting hits.</returns>
        public bool OnHit(object target, RaycastHit3D hit)
        {
            if (target is TestBoxTarget box)
            {
                hitIds.Add(box.id);
            }
            return true;
        }
    }

    /// <summary>
    /// Tests sphere shape casts and world rebuild reuse.
    /// </summary>
    [Test(Description = "collision world 3d")]
    public void TestShapeCast3D()
    {
        using CollisionWorld3D world = new CollisionWorld3D();

        ShapeSphere3D shape1 = new ShapeSphere3D
        {
            Center = new Vector3(10, 0, 0),
            Radius = 10.1f
        };

        ShapeSphere3D shape2 = new ShapeSphere3D
        {
            Center = new Vector3(70, 0, 0),
            Radius = 10.1f
        };

        int boxCount = 100;
        for (int i = 0; i < boxCount; i++)
        {
            TestBoxTarget target = new TestBoxTarget
            {
                id = i,
                shape = new ShapeBox3D(new Vector3(i, 0, 0), new Vector3(1, 1, 1), Quaternion.Identity)
            };
            world.PushCollisionTarget(target, target.shape);
        };

        world.BuildTree();

        TestCollector collector1 = new TestCollector();
        world.CastSphere(ref collector1, shape1);
        Assert.That(collector1.hitIds.Count, Is.EqualTo(21));

        TestCollector collector2 = new TestCollector();
        world.CastSphere(ref collector2, shape2);
        Assert.That(collector2.hitIds.Count, Is.EqualTo(21));


        //reuse test: no target
        world.ClearAll();
        world.BuildTree();
        collector1 = new TestCollector();
        world.CastSphere(ref collector1, shape1);
        Assert.That(collector1.hitIds.Count, Is.EqualTo(0));


        // reuse test with target
        world.ClearAll();

        for (int i = 0; i < boxCount; i++)
        {
            TestBoxTarget target = new TestBoxTarget
            {
                id = i,
                shape = new ShapeBox3D(new Vector3(i, 0, 0), new Vector3(1, 1, 1), Quaternion.Identity)
            };
            world.PushCollisionTarget(target, target.shape);
        };

        world.BuildTree();
        collector1 = new TestCollector();
        world.CastSphere(ref collector1, shape1);
        collector2 = new TestCollector();
        world.CastSphere(ref collector2, shape2);
        Assert.That(collector1.hitIds.Count, Is.EqualTo(21));
        Assert.That(collector2.hitIds.Count, Is.EqualTo(21));
    }

    /// <summary>
    /// Tests that a point cast reports all boxes containing the point.
    /// </summary>
    [Test]
    public void TestPointCast3D()
    {
        using CollisionWorld3D world = new CollisionWorld3D();

        Vector3 point = new Vector3(0, 0, 0);

        //hit 
        TestBoxTarget box1 = new TestBoxTarget
        {
            id = 0,
            shape = new ShapeBox3D(new Vector3(0, 0, 0), new Vector3(1, 1, 1), Quaternion.Identity)
        };

        //hit
        TestBoxTarget box2 = new TestBoxTarget
        {
            id = 1,
            shape = new ShapeBox3D(new Vector3(0.2f, 0, 0), new Vector3(1, 1, 1), Quaternion.Identity)
        };

        //hit
        TestBoxTarget box3 = new TestBoxTarget
        {
            id = 2,
            shape = new ShapeBox3D(new Vector3(0.4f, 0, 0), new Vector3(1, 1, 1), Quaternion.Identity)
        };

        //not hit
        TestBoxTarget box4 = new TestBoxTarget
        {
            id = 3,
            shape = new ShapeBox3D(new Vector3(0.6f, 0, 0), new Vector3(1, 1, 1), Quaternion.Identity)
        };

        world.PushCollisionTarget(box1, box1.shape);
        world.PushCollisionTarget(box2, box2.shape);
        world.PushCollisionTarget(box3, box3.shape);
        world.PushCollisionTarget(box4, box4.shape);

        world.BuildTree();

        TestCollector collector = new TestCollector();
        world.CastPoint(ref collector, point);
        Assert.That(collector.hitIds.Count, Is.EqualTo(3));
    }

    /// <summary>
    /// Tests closest-hit ray casts for hit and miss cases.
    /// </summary>
    [Test]
    public void TestRayCast3D()
    {
        using CollisionWorld3D world = new CollisionWorld3D();

        // Single hit target to avoid dependency on BVH traversal order
        TestBoxTarget targetHit = new TestBoxTarget
        {
            id = 42,
            shape = new ShapeBox3D(new Vector3(0, 0, 0), new Vector3(1, 1, 1), Quaternion.Identity)
        };
        world.PushCollisionTarget(targetHit, targetHit.shape);

        world.BuildTree();

        // Ray from left to right along x-axis at y=0,z=0; should hit the box with id 42
        Ray3D ray1 = new Ray3D(new Vector3(-10, 0, 0), new Vector3(100, 0, 0));
        Assert.That(world.TryCastRayClosestHit(ray1, out TestBoxTarget? hitTarget1, out _), Is.True);
        Assert.That(hitTarget1?.id, Is.EqualTo(42));

        // Ray above boxes at y=5, no hit expected
        Ray3D ray2 = new Ray3D(new Vector3(-10, 5, 0), new Vector3(100, 0, 0));
        Assert.That(world.TryCastRayClosestHit(ray2, out TestBoxTarget? hitTarget2, out _), Is.False);
        Assert.That(hitTarget2, Is.Null);
    }

    /// <summary>
    /// Tests that a multi-hit ray cast reports every intersected box.
    /// </summary>
    [Test]
    public void TestRayCastMulti3D()
    {
        using CollisionWorld3D world = new CollisionWorld3D();

        for (int i = 0; i < 5; i++)
        {
            TestBoxTarget target = new TestBoxTarget
            {
                id = i,
                shape = new ShapeBox3D(new Vector3(i * 10, 0, 0), new Vector3(1, 1, 1), Quaternion.Identity)
            };
            world.PushCollisionTarget(target, target.shape);
        }

        world.BuildTree();

        // Ray passing through all 5 boxes
        Ray3D ray = new Ray3D(new Vector3(-5, 0, 0), new Vector3(100, 0, 0));
        TestCollector collector = new TestCollector();
        world.CastRay(ref collector, ray);

        Assert.That(collector.hitIds.Count, Is.EqualTo(5));
    }

    /// <summary>
    /// Tests that a ray starting inside a sphere reports no hit.
    /// </summary>
    [Test]
    public void TestRayFromInsideSphere3D()
    {
        using CollisionWorld3D world = new CollisionWorld3D();

        TestSphereTarget target = new TestSphereTarget
        {
            id = 0,
            shape = new ShapeSphere3D { Center = new Vector3(10, 0, 0), Radius = 5f }
        };
        world.PushCollisionTarget(target, target.shape);
        world.BuildTree();

        // Ray starts at the center of the sphere, moving outward — should NOT hit
        Ray3D ray = new Ray3D(new Vector3(10, 0, 0), new Vector3(1, 0, 0));
        Assert.That(world.TryCastRayClosestHit<TestSphereTarget>(ray, out _, out _), Is.False);
    }

    /// <summary>
    /// Tests that a ray starting inside a box reports no hit.
    /// </summary>
    [Test]
    public void TestRayFromInsideBox3D()
    {
        using CollisionWorld3D world = new CollisionWorld3D();

        TestBoxTarget target = new TestBoxTarget
        {
            id = 0,
            shape = new ShapeBox3D(new Vector3(10, 0, 0), new Vector3(5, 5, 5), Quaternion.Identity)
        };
        world.PushCollisionTarget(target, target.shape);
        world.BuildTree();

        // Ray starts at the center of the box, moving outward — should NOT hit
        Ray3D ray = new Ray3D(new Vector3(10, 0, 0), new Vector3(1, 0, 0));
        Assert.That(world.TryCastRayClosestHit<TestBoxTarget>(ray, out _, out _), Is.False);
    }

    /// <summary>
    /// Tests that a ray from outside a sphere reports a hit.
    /// </summary>
    [Test]
    public void TestRayFromOutsideToInsideSphere3D()
    {
        using CollisionWorld3D world = new CollisionWorld3D();

        TestSphereTarget target = new TestSphereTarget
        {
            id = 0,
            shape = new ShapeSphere3D { Center = new Vector3(10, 0, 0), Radius = 5f }
        };
        world.PushCollisionTarget(target, target.shape);
        world.BuildTree();

        // Ray starts outside the sphere, moving toward it — should hit
        Ray3D ray = new Ray3D(new Vector3(0, 0, 0), new Vector3(20, 0, 0));
        Assert.That(world.TryCastRayClosestHit<TestSphereTarget>(ray, out var hitTarget, out _), Is.True);
        Assert.That(hitTarget!.id, Is.EqualTo(0));
    }

    private struct AllTargetCollector : ICollisionCastCollector, IRayCastCollector3D
    {
        public readonly List<int> HitIds = new();

        public AllTargetCollector() { }

        public bool OnHit(object target)
        {
            if (target is TestBoxTarget box)
            {
                HitIds.Add(box.id);
            }
            else if (target is TestSphereTarget sphere)
            {
                HitIds.Add(sphere.id);
            }
            return true;
        }

        public bool OnHit(object target, RaycastHit3D hit) => OnHit(target);
    }

    /// <summary>
    /// Tests that the Morton builder casts identically to the default builder across rebuilds.
    /// </summary>
    [Test]
    public void TestMortonBuilderWorld3D()
    {
        using CollisionWorld3D defaultWorld = new CollisionWorld3D();
        using CollisionWorld3D mortonWorld = new CollisionWorld3D { Builder = new MortonBvhBuilder3D() };

        for (int cycle = 0; cycle < 3; cycle++)
        {
            defaultWorld.ClearAll();
            mortonWorld.ClearAll();

            for (int i = 0; i < 40; i++)
            {
                Vector3 pos = new Vector3((i * 7) % 31, (i * 13) % 19, (i * 5) % 17);
                TestBoxTarget box = new TestBoxTarget
                {
                    id = i,
                    shape = new ShapeBox3D(pos, new Vector3(1, 1, 1), Quaternion.Identity)
                };
                TestSphereTarget sphere = new TestSphereTarget
                {
                    id = 100 + i,
                    shape = new ShapeSphere3D { Center = pos + new Vector3(0.5f, 0.5f, 0.5f), Radius = 0.75f }
                };
                defaultWorld.PushCollisionTarget(box, box.shape);
                defaultWorld.PushCollisionTarget(sphere, sphere.shape);
                mortonWorld.PushCollisionTarget(box, box.shape);
                mortonWorld.PushCollisionTarget(sphere, sphere.shape);
            }

            defaultWorld.BuildTree();
            mortonWorld.BuildTree();

            ShapeSphere3D castSphere = new ShapeSphere3D { Center = new Vector3(15, 9, 8), Radius = 6 };
            AllTargetCollector defaultCollector = new();
            AllTargetCollector mortonCollector = new();
            defaultWorld.CastSphere(ref defaultCollector, castSphere);
            mortonWorld.CastSphere(ref mortonCollector, castSphere);
            defaultCollector.HitIds.Sort();
            mortonCollector.HitIds.Sort();
            Assert.That(mortonCollector.HitIds, Is.EqualTo(defaultCollector.HitIds));
            Assert.That(mortonCollector.HitIds.Count, Is.GreaterThan(0));

            Ray3D ray = new Ray3D(new Vector3(-5, -5, -5), new Vector3(40, 40, 40));
            AllTargetCollector defaultRay = new();
            AllTargetCollector mortonRay = new();
            defaultWorld.CastRay(ref defaultRay, ray);
            mortonWorld.CastRay(ref mortonRay, ray);
            defaultRay.HitIds.Sort();
            mortonRay.HitIds.Sort();
            Assert.That(mortonRay.HitIds, Is.EqualTo(defaultRay.HitIds));
            Assert.That(mortonRay.HitIds.Count, Is.GreaterThan(0));

            bool defaultHit = defaultWorld.TryCastRayClosestHit<object>(ray, out object? defaultTarget, out RaycastHit3D defaultHitInfo);
            bool mortonHit = mortonWorld.TryCastRayClosestHit<object>(ray, out object? mortonTarget, out RaycastHit3D mortonHitInfo);
            Assert.That(mortonHit, Is.EqualTo(defaultHit));
            Assert.That(mortonHit, Is.True);
            Assert.That(mortonTarget, Is.EqualTo(defaultTarget));
            Assert.That(mortonHitInfo.Fraction, Is.EqualTo(defaultHitInfo.Fraction));
        }
    }
}
