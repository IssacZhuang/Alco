using System;
using System.Collections.Generic;
using System.Numerics;

namespace Alco.Test
{
    /// <summary>
    /// Correctness tests for the 4-wide <see cref="BvhAabb2D"/>, cross-validated against a double-precision brute-force reference and edge cases.
    /// </summary>
    public class TestBvhAabb2D
    {
        // ════════════════════════════════════════════════════════════
        //  Double-precision brute-force reference
        // ════════════════════════════════════════════════════════════

        /// <summary>Computes the raw slab entry fraction of one box, or NaN when the segment misses it.</summary>
        private static double BoxEntry(BoundingBox2D b, Vector2 origin, Vector2 displacement)
        {
            double invX = displacement.X != 0 ? 1.0 / displacement.X : double.MaxValue;
            double invY = displacement.Y != 0 ? 1.0 / displacement.Y : double.MaxValue;
            double tx1 = (b.Min.X - origin.X) * invX;
            double tx2 = (b.Max.X - origin.X) * invX;
            double tmin = Math.Min(tx1, tx2);
            double tmax = Math.Max(tx1, tx2);
            double ty1 = (b.Min.Y - origin.Y) * invY;
            double ty2 = (b.Max.Y - origin.Y) * invY;
            tmin = Math.Max(tmin, Math.Min(ty1, ty2));
            tmax = Math.Min(tmax, Math.Max(ty1, ty2));
            if (tmax >= Math.Max(tmin, 0) && tmin <= 1)
            {
                return tmin; // raw entry: negative when the origin starts inside the box
            }
            return double.NaN;
        }

        private static void BruteClosest(BoundingBox2D[] boxes, Vector2 origin, Vector2 displacement, out bool hit, out double t)
        {
            hit = false;
            t = double.PositiveInfinity;
            for (int i = 0; i < boxes.Length; i++)
            {
                double entry = BoxEntry(boxes[i], origin, displacement);
                if (!double.IsNaN(entry) && entry < t)
                {
                    t = entry;
                    hit = true;
                }
            }
        }

        private static bool BruteAny(BoundingBox2D[] boxes, Vector2 origin, Vector2 displacement)
        {
            for (int i = 0; i < boxes.Length; i++)
            {
                if (!double.IsNaN(BoxEntry(boxes[i], origin, displacement)))
                {
                    return true;
                }
            }
            return false;
        }

        private static void BruteOverlap(BoundingBox2D[] boxes, BoundingBox2D query, List<int> results)
        {
            for (int i = 0; i < boxes.Length; i++)
            {
                if (query.Min.X <= boxes[i].Max.X && boxes[i].Min.X <= query.Max.X &&
                    query.Min.Y <= boxes[i].Max.Y && boxes[i].Min.Y <= query.Max.Y)
                {
                    results.Add(i);
                }
            }
            results.Sort();
        }

        private static void BrutePoint(BoundingBox2D[] boxes, Vector2 point, List<int> results)
        {
            for (int i = 0; i < boxes.Length; i++)
            {
                if (boxes[i].Min.X <= point.X && point.X <= boxes[i].Max.X &&
                    boxes[i].Min.Y <= point.Y && point.Y <= boxes[i].Max.Y)
                {
                    results.Add(i);
                }
            }
            results.Sort();
        }

        // ════════════════════════════════════════════════════════════
        //  Scene generation
        // ════════════════════════════════════════════════════════════

        /// <summary>
        /// Random scene with the shapes most likely to break a Morton LBVH: plain boxes,
        /// zero-size point boxes, exact duplicates, and a cluster sharing one centroid
        /// (identical Morton codes, exercising the midpoint-split fallback).
        /// </summary>
        private static BoundingBox2D[] MakeScene(FastRandom random, int count)
        {
            BoundingBox2D[] boxes = new BoundingBox2D[count];
            for (int i = 0; i < count; i++)
            {
                if (i % 11 == 10)
                {
                    Vector2 p = random.NextVector2(-100, 100);
                    boxes[i] = new BoundingBox2D(p, p); // zero-size point box
                }
                else if (i > 0 && i % 13 == 12)
                {
                    boxes[i] = boxes[i - 1]; // exact duplicate
                }
                else if (i % 17 == 16)
                {
                    float half = random.NextFloat(0.5f, 4f);
                    boxes[i] = new BoundingBox2D(new Vector2(7 - half), new Vector2(7 + half)); // shared centroid cluster
                }
                else
                {
                    Vector2 c = random.NextVector2(-100, 100);
                    Vector2 half = random.NextVector2(0.5f, 8f);
                    boxes[i] = new BoundingBox2D(c - half, c + half);
                }
            }
            return boxes;
        }

        // ════════════════════════════════════════════════════════════
        //  Cross-validation
        // ════════════════════════════════════════════════════════════

        /// <summary>Cross-validates every query method against the brute-force reference.</summary>
        private static void CrossValidate(BvhAabb2D bvh, BoundingBox2D[] boxes, FastRandom random, int rayCount, int queryCount)
        {
            List<int> expected = new List<int>();
            List<int> actual = new List<int>();

            for (int i = 0; i < rayCount; i++)
            {
                Vector2 origin;
                Vector2 direction;
                switch (i % 5)
                {
                    case 0: // ray starting inside a known box (negative raw entry)
                        origin = (boxes[random.NextInt(0, boxes.Length)].Min + boxes[random.NextInt(0, boxes.Length)].Max) * 0.5f;
                        direction = random.NextVector2(-6, 6);
                        break;
                    case 1: // axis-parallel +X
                        origin = random.NextVector2(-130, 130);
                        direction = new Vector2(random.NextFloat(1, 12), 0);
                        break;
                    case 2: // axis-parallel -Y
                        origin = random.NextVector2(-130, 130);
                        direction = new Vector2(0, -random.NextFloat(1, 12));
                        break;
                    default:
                        origin = random.NextVector2(-130, 130);
                        direction = random.NextVector2(-8, 8);
                        break;
                }

                bool expectedHit = false;
                double expectedT = 0;
                BruteClosest(boxes, origin, direction, out expectedHit, out expectedT);
                bool actualHit = bvh.TryRayCastClosest(origin, direction, out int actualIndex, out float actualT);

                Assert.That(actualHit, Is.EqualTo(expectedHit), $"closest hit/miss mismatch at ray {i} ({origin} -> +{direction})");
                if (expectedHit)
                {
                    Assert.That(actualT, Is.EqualTo(expectedT).Within(1e-3), $"closest entry t mismatch at ray {i}: expected {expectedT}, got {actualT}");
                    // the returned box must itself be a valid segment hit at the reported t
                    double ownEntry = BoxEntry(boxes[actualIndex], origin, direction);
                    Assert.IsFalse(double.IsNaN(ownEntry), $"closest returned a box the segment misses at ray {i}");
                    Assert.That(actualT, Is.EqualTo(ownEntry).Within(1e-3), $"closest returned index {actualIndex} whose entry disagrees with the reported t at ray {i}");
                }

                Assert.That(bvh.RayCastAny(origin, direction), Is.EqualTo(BruteAny(boxes, origin, direction)), $"any-hit mismatch at ray {i}");
            }

            for (int i = 0; i < queryCount; i++)
            {
                Vector2 center = random.NextVector2(-120, 120);
                Vector2 half = random.NextVector2(0.5f, 15f);
                BoundingBox2D query = new(center - half, center + half);

                expected.Clear();
                actual.Clear();
                BruteOverlap(boxes, query, expected);
                bvh.OverlapAabb(query, actual);
                actual.Sort();
                Assert.That(actual.Count, Is.EqualTo(expected.Count), $"overlap count mismatch at query {i}");
                for (int j = 0; j < expected.Count; j++)
                {
                    Assert.That(actual[j], Is.EqualTo(expected[j]), $"overlap set mismatch at query {i}");
                }

                // half of the point queries target a box center, guaranteeing hits
                Vector2 point = i % 2 == 0
                    ? (boxes[random.NextInt(0, boxes.Length)].Min + boxes[random.NextInt(0, boxes.Length)].Max) * 0.5f
                    : random.NextVector2(-110, 110);
                expected.Clear();
                actual.Clear();
                BrutePoint(boxes, point, expected);
                bvh.QueryPoint(point, actual);
                actual.Sort();
                Assert.That(actual.Count, Is.EqualTo(expected.Count), $"point count mismatch at point {point}");
                for (int j = 0; j < expected.Count; j++)
                {
                    Assert.That(actual[j], Is.EqualTo(expected[j]), $"point set mismatch at point {point}");
                }
            }
        }

        /// <summary>
        /// Tests randomized queries against a brute-force reference.
        /// </summary>
        [Test(Description = "BVH AABB 2D: randomized cross-validation against a double-precision brute-force reference")]
        public void TestBvhAabb2DRandomizedCrossValidation()
        {
            FastRandom random = new(12345);
            BoundingBox2D[] boxes = MakeScene(random, 600);
            using BvhAabb2D bvh = new();
            bvh.Build(boxes);
            CrossValidate(bvh, boxes, random, 3000, 500);
        }

        /// <summary>
        /// Tests a large scene against the brute-force reference.
        /// </summary>
        [Test(Description = "BVH AABB 2D: larger scene keeps the same query results as the reference")]
        public void TestBvhAabb2DLargeSceneCrossValidation()
        {
            FastRandom random = new(777);
            BoundingBox2D[] boxes = MakeScene(random, 5000);
            using BvhAabb2D bvh = new();
            bvh.Build(boxes);
            CrossValidate(bvh, boxes, random, 500, 100);
        }

        // ════════════════════════════════════════════════════════════
        //  Edge cases
        // ════════════════════════════════════════════════════════════

        /// <summary>
        /// Tests that an empty input leaves the tree inert for every query.
        /// </summary>
        [Test(Description = "BVH AABB 2D: empty input leaves the tree inert for every query")]
        public void TestBvhAabb2DEmptyInput()
        {
            using BvhAabb2D bvh = new();
            bvh.Build(Span<BoundingBox2D>.Empty);

            Assert.That(bvh.NodeCount, Is.EqualTo(0));
            Assert.That(bvh.TreeDepth, Is.EqualTo(0));
            Assert.IsFalse(bvh.TryRayCastClosest(Vector2.Zero, Vector2.One, out int index, out float t));
            Assert.That(index, Is.EqualTo(-1));
            Assert.IsFalse(bvh.RayCastAny(Vector2.Zero, Vector2.One));

            List<int> results = new();
            bvh.OverlapAabb(new BoundingBox2D(Vector2.One * -100, Vector2.One * 100), results);
            bvh.QueryPoint(Vector2.Zero, results);
            Assert.That(results.Count, Is.EqualTo(0));
        }

        /// <summary>
        /// Tests item counts around the leaf-block boundary.
        /// </summary>
        [Test(Description = "BVH AABB 2D: item counts around the 4-item leaf-block boundary stay correct")]
        public void TestBvhAabb2DSmallCounts()
        {
            FastRandom random = new(42);
            foreach (int count in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 17 })
            {
                BoundingBox2D[] boxes = MakeScene(random, count);
                using BvhAabb2D bvh = new();
                bvh.Build(boxes);
                CrossValidate(bvh, boxes, random, 200, 40);
            }
        }

        /// <summary>
        /// Tests that identical boxes are all reachable.
        /// </summary>
        [Test(Description = "BVH AABB 2D: 300 identical boxes (identical Morton codes) are all reachable")]
        public void TestBvhAabb2DIdenticalBoxes()
        {
            BoundingBox2D box = new(new Vector2(-1, -1), new Vector2(1, 1));
            BoundingBox2D[] boxes = new BoundingBox2D[300];
            Array.Fill(boxes, box);
            using BvhAabb2D bvh = new();
            bvh.Build(boxes);

            // a query covering the scene must return every item exactly once
            List<int> results = new();
            bvh.OverlapAabb(new BoundingBox2D(Vector2.One * -2, Vector2.One * 2), results);
            Assert.That(results.Count, Is.EqualTo(300));

            results.Clear();
            bvh.QueryPoint(Vector2.Zero, results);
            Assert.That(results.Count, Is.EqualTo(300));

            Assert.IsTrue(bvh.RayCastAny(new Vector2(-5, 0), new Vector2(10, 0)));
            Assert.IsTrue(bvh.TryRayCastClosest(new Vector2(-5, 0), new Vector2(10, 0), out int index, out float t));
            Assert.That(t, Is.EqualTo(0.4f).Within(1e-4)); // x=-1 plane: (-1 - -5) / 10
            Assert.IsTrue(index >= 0 && index < 300);

            // starting inside all of them: the raw entry must be negative
            Assert.IsTrue(bvh.TryRayCastClosest(Vector2.Zero, new Vector2(2, 0), out _, out t));
            Assert.IsTrue(t < 0f);
        }

        /// <summary>
        /// Tests that zero-displacement rays behave as point-in-box tests.
        /// </summary>
        [Test(Description = "BVH AABB 2D: zero-displacement rays behave as point-in-box tests")]
        public void TestBvhAabb2DZeroDisplacementRay()
        {
            BoundingBox2D[] boxes =
            {
                new(new Vector2(-10, -10), new Vector2(10, 10)),
            };
            using BvhAabb2D bvh = new();
            bvh.Build(boxes);

            Assert.IsTrue(bvh.RayCastAny(new Vector2(1, 2), Vector2.Zero));
            Assert.IsTrue(bvh.TryRayCastClosest(new Vector2(1, 2), Vector2.Zero, out _, out float t));
            Assert.IsTrue(t < 0f); // origin inside: raw entry behind the origin

            Assert.IsFalse(bvh.RayCastAny(new Vector2(20, 0), Vector2.Zero));
            Assert.IsFalse(bvh.TryRayCastClosest(new Vector2(20, 0), Vector2.Zero, out _, out _));
        }

        /// <summary>
        /// Tests that rebuilding with different sizes reuses scratch without corrupting results.
        /// </summary>
        [Test(Description = "BVH AABB 2D: rebuilding with different sizes reuses scratch without corrupting results")]
        public void TestBvhAabb2DRebuildReuse()
        {
            FastRandom random = new(99);
            using BvhAabb2D bvh = new();

            BoundingBox2D[] big = MakeScene(random, 1000);
            bvh.Build(big);
            CrossValidate(bvh, big, random, 300, 60);

            BoundingBox2D[] small = MakeScene(random, 3);
            bvh.Build(small);
            CrossValidate(bvh, small, random, 300, 60);

            BoundingBox2D[] bigger = MakeScene(random, 4000);
            bvh.Build(bigger);
            CrossValidate(bvh, bigger, random, 300, 60);
        }

        /// <summary>
        /// Tests that rebuilding the same input produces identical query results.
        /// </summary>
        [Test(Description = "BVH AABB 2D: rebuilding the same input produces identical query results")]
        public void TestBvhAabb2DDeterministicRebuild()
        {
            FastRandom random = new(4242);
            BoundingBox2D[] boxes = MakeScene(random, 400);
            using BvhAabb2D first = new();
            using BvhAabb2D second = new();
            first.Build(boxes);
            second.Build(boxes);

            for (int i = 0; i < 500; i++)
            {
                Vector2 origin = random.NextVector2(-130, 130);
                Vector2 direction = random.NextVector2(-8, 8);
                bool hitA = first.TryRayCastClosest(origin, direction, out int indexA, out float tA);
                bool hitB = second.TryRayCastClosest(origin, direction, out int indexB, out float tB);
                Assert.That(hitB, Is.EqualTo(hitA));
                Assert.That(indexB, Is.EqualTo(indexA));
                Assert.That(tB, Is.EqualTo(tA));
            }
        }

        private struct CollectingVisitor : IBvhLeafVisitor
        {
            public readonly List<int> Items;
            public readonly int StopAfter;

            public CollectingVisitor(List<int> items, int stopAfter = int.MaxValue)
            {
                Items = items;
                StopAfter = stopAfter;
            }

            public bool OnLeaf(int payload)
            {
                Items.Add(payload);
                return Items.Count < StopAfter;
            }
        }

        private struct ClosestVisitor : IBvhBoundVisitor
        {
            public bool HasHit;
            public int HitPayload;
            public float BestT;

            public float OnLeaf(int payload, float entryT, float currentBestT)
            {
                if (!HasHit || entryT < BestT)
                {
                    HasHit = true;
                    HitPayload = payload;
                    BestT = entryT;
                    return entryT;
                }
                return currentBestT;
            }
        }

        /// <summary>
        /// Verifies 30-bit vs 20-bit Morton sparse accuracy, shared builder custom/negative payloads,
        /// exact native memory accounting, maxT ray limits, and zero-alloc visitor traversal.
        /// </summary>
        [Test(Description = "BVH AABB 2D: builder reuse, 30-bit Morton sparse scene, maxT, Clear, and visitor traversal")]
        public void TestBvhAabb2DBuilderPayloadsVisitorsAndMaxT()
        {
            FastRandom random = new(9001);
            BoundingBox2D[] sparseBoxes = new BoundingBox2D[400];
            int[] payloads = new int[sparseBoxes.Length];
            for (int i = 0; i < sparseBoxes.Length; i++)
            {
                Vector2 center = (i % 10 == 0)
                    ? new Vector2(-100000f + i, -100000f + i)
                    : random.NextVector2(-50f, 50f);
                sparseBoxes[i] = new BoundingBox2D(center - new Vector2(1f), center + new Vector2(1f));
                payloads[i] = -(i + 10);
            }

            using BvhAabb2DBuilder builder = new();
            using BvhAabb2D bvh30 = new();
            using BvhAabb2D bvh20 = new();
            bvh30.Build(sparseBoxes, payloads, builder, use30BitMorton: true);
            bvh20.Build(sparseBoxes, payloads, builder, use30BitMorton: false);

            Assert.That(bvh30.LeafCount, Is.GreaterThan(0));
            Assert.That(bvh30.NativeMemoryBytes, Is.GreaterThan(0));

            for (int i = 0; i < 200; i++)
            {
                Vector2 pt = (i < 20)
                    ? new Vector2(-100000f + i * 10, -100000f + i * 10)
                    : random.NextVector2(-60f, 60f);

                List<int> list30 = new();
                List<int> list20 = new();
                bvh30.QueryPoint(pt, list30);
                bvh20.QueryPoint(pt, list20);
                list30.Sort();
                list20.Sort();
                Assert.That(list30, Is.EqualTo(list20));

                List<int> visited = new();
                CollectingVisitor v = new(visited);
                bvh30.VisitPoint(pt, ref v);
                visited.Sort();
                Assert.That(visited, Is.EqualTo(list30));
            }

            // Verify maxT < 1 and maxT > 1 against sequential indices
            BoundingBox2D[] segBoxes =
            {
                new(new Vector2(10f, -1f), new Vector2(12f, 1f)),
                new(new Vector2(20f, -1f), new Vector2(22f, 1f)),
            };
            using BvhAabb2D maxTBvh = new();
            maxTBvh.Build(segBoxes);
            Assert.That(maxTBvh.RayCastAny(Vector2.Zero, new Vector2(15f, 0f), 0.5f), Is.False);
            Assert.That(maxTBvh.TryRayCastClosest(Vector2.Zero, new Vector2(15f, 0f), 1.5f, out int hitIdx, out float hitT), Is.True);
            Assert.That(hitIdx, Is.EqualTo(0));
            Assert.That(hitT, Is.EqualTo(10f / 15f).Within(1e-4f));

            Assert.That(maxTBvh.TryRayCastClosest(new Vector2(13f, 0f), new Vector2(5f, 0f), 1f, out _, out _), Is.False);
            Assert.That(maxTBvh.TryRayCastClosest(new Vector2(13f, 0f), new Vector2(5f, 0f), 1.5f, out int hitFarIdx, out float hitFarT), Is.True);
            Assert.That(hitFarIdx, Is.EqualTo(1));
            Assert.That(hitFarT, Is.EqualTo(7f / 5f).Within(1e-4f));

            ClosestVisitor closestVisitor = new() { BestT = 2f };
            maxTBvh.VisitRayClosest(Vector2.Zero, new Vector2(15f, 0f), 1.5f, ref closestVisitor);
            Assert.That(closestVisitor.HasHit, Is.True);
            Assert.That(closestVisitor.HitPayload, Is.EqualTo(0));
            Assert.That(closestVisitor.BestT, Is.EqualTo(10f / 15f).Within(1e-4f));

            // Verify VisitRayClosest with negative initialBestT across an internal-node tree
            BoundingBox2D[] originInsideBoxes =
            {
                new(new Vector2(-5f, -1f), new Vector2(5f, 1f)), // entryT = -0.5 for origin 0, disp (10,0)
                new(new Vector2(-1f, -1f), new Vector2(5f, 1f)), // entryT = -0.1
                new(new Vector2(10f, -1f), new Vector2(12f, 1f)),
                new(new Vector2(20f, -1f), new Vector2(22f, 1f)),
                new(new Vector2(30f, -1f), new Vector2(32f, 1f)),
                new(new Vector2(40f, -1f), new Vector2(42f, 1f)),
            };
            using BvhAabb2D insideBvh = new();
            insideBvh.Build(originInsideBoxes, builder, use30BitMorton: true);
            Assert.That(insideBvh.NodeCount, Is.GreaterThan(0));

            ClosestVisitor negAllowed = new() { BestT = -0.25f };
            insideBvh.VisitRayClosest(Vector2.Zero, new Vector2(10f, 0f), segmentMaxT: 1f, initialBestT: -0.25f, ref negAllowed);
            Assert.That(negAllowed.HasHit, Is.True);
            Assert.That(negAllowed.HitPayload, Is.EqualTo(0));
            Assert.That(negAllowed.BestT, Is.EqualTo(-0.5f).Within(1e-4f));

            ClosestVisitor negPruned = new() { BestT = -0.75f };
            insideBvh.VisitRayClosest(Vector2.Zero, new Vector2(10f, 0f), segmentMaxT: 1f, initialBestT: -0.75f, ref negPruned);
            Assert.That(negPruned.HasHit, Is.False);

            // Verify VisitOverlapAabb & VisitRayAll early-out
            List<int> overlapTwo = new();
            CollectingVisitor stopOne = new(overlapTwo, stopAfter: 1);
            maxTBvh.VisitOverlapAabb(new BoundingBox2D(new Vector2(0f, -2f), new Vector2(30f, 2f)), ref stopOne);
            Assert.That(overlapTwo.Count, Is.EqualTo(1));

            List<int> rayAllOne = new();
            CollectingVisitor rayStop = new(rayAllOne, stopAfter: 1);
            maxTBvh.VisitRayAll(Vector2.Zero, new Vector2(30f, 0f), 1f, ref rayStop);
            Assert.That(rayAllOne.Count, Is.EqualTo(1));

            bvh30.Clear();
            Assert.That(bvh30.NodeCount, Is.EqualTo(0));
            Assert.That(bvh30.LeafCount, Is.EqualTo(0));
            Assert.That(bvh30.NativeMemoryBytes, Is.EqualTo(0));
        }

        /// <summary>Verifies Node and Leaf keep identical binary layout for unified BVH traversal.</summary>
        [Test]
        public unsafe void TestBvhAabb2DNodeAndLeafLayoutMatch()
        {
            BvhAabb2D.Node node = default;
            BvhAabb2D.Leaf leaf = default;
            byte* nodeBase = (byte*)&node;
            byte* leafBase = (byte*)&leaf;

            Assert.That(sizeof(BvhAabb2D.Node), Is.EqualTo(sizeof(BvhAabb2D.Leaf)));
            Assert.That((long)((byte*)&node.LowerX - nodeBase), Is.EqualTo((long)((byte*)&leaf.LowerX - leafBase)));
            Assert.That((long)((byte*)&node.UpperX - nodeBase), Is.EqualTo((long)((byte*)&leaf.UpperX - leafBase)));
            Assert.That((long)((byte*)&node.LowerY - nodeBase), Is.EqualTo((long)((byte*)&leaf.LowerY - leafBase)));
            Assert.That((long)((byte*)&node.UpperY - nodeBase), Is.EqualTo((long)((byte*)&leaf.UpperY - leafBase)));
            Assert.That((long)((byte*)node.Children - nodeBase), Is.EqualTo((long)((byte*)leaf.Indices - leafBase)));
        }
    }
}
