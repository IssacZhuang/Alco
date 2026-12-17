using System;
using System.Collections.Generic;
using System.Numerics;

namespace Alco.Test
{
    /// <summary>
    /// Correctness tests for the 4-wide <see cref="BvhAabb3D"/>, cross-validated against a double-precision brute-force reference and edge cases.
    /// </summary>
    public class TestBvhAabb3D
    {
        // ════════════════════════════════════════════════════════════
        //  Double-precision brute-force reference
        // ════════════════════════════════════════════════════════════

        /// <summary>Computes the raw slab entry fraction of one box, or NaN when the segment misses it.</summary>
        private static double BoxEntry(BoundingBox3D b, Vector3 origin, Vector3 displacement)
        {
            double invX = displacement.X != 0 ? 1.0 / displacement.X : double.MaxValue;
            double invY = displacement.Y != 0 ? 1.0 / displacement.Y : double.MaxValue;
            double invZ = displacement.Z != 0 ? 1.0 / displacement.Z : double.MaxValue;
            double tx1 = (b.Min.X - origin.X) * invX;
            double tx2 = (b.Max.X - origin.X) * invX;
            double tmin = Math.Min(tx1, tx2);
            double tmax = Math.Max(tx1, tx2);
            double ty1 = (b.Min.Y - origin.Y) * invY;
            double ty2 = (b.Max.Y - origin.Y) * invY;
            tmin = Math.Max(tmin, Math.Min(ty1, ty2));
            tmax = Math.Min(tmax, Math.Max(ty1, ty2));
            double tz1 = (b.Min.Z - origin.Z) * invZ;
            double tz2 = (b.Max.Z - origin.Z) * invZ;
            tmin = Math.Max(tmin, Math.Min(tz1, tz2));
            tmax = Math.Min(tmax, Math.Max(tz1, tz2));
            if (tmax >= Math.Max(tmin, 0) && tmin <= 1)
            {
                return tmin; // raw entry: negative when the origin starts inside the box
            }
            return double.NaN;
        }

        private static void BruteClosest(BoundingBox3D[] boxes, Vector3 origin, Vector3 displacement, out bool hit, out double t)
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

        private static bool BruteAny(BoundingBox3D[] boxes, Vector3 origin, Vector3 displacement)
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

        private static void BruteOverlap(BoundingBox3D[] boxes, BoundingBox3D query, List<int> results)
        {
            for (int i = 0; i < boxes.Length; i++)
            {
                if (query.Min.X <= boxes[i].Max.X && boxes[i].Min.X <= query.Max.X &&
                    query.Min.Y <= boxes[i].Max.Y && boxes[i].Min.Y <= query.Max.Y &&
                    query.Min.Z <= boxes[i].Max.Z && boxes[i].Min.Z <= query.Max.Z)
                {
                    results.Add(i);
                }
            }
            results.Sort();
        }

        private static void BrutePoint(BoundingBox3D[] boxes, Vector3 point, List<int> results)
        {
            for (int i = 0; i < boxes.Length; i++)
            {
                if (boxes[i].Min.X <= point.X && point.X <= boxes[i].Max.X &&
                    boxes[i].Min.Y <= point.Y && point.Y <= boxes[i].Max.Y &&
                    boxes[i].Min.Z <= point.Z && point.Z <= boxes[i].Max.Z)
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
        private static BoundingBox3D[] MakeScene(FastRandom random, int count)
        {
            BoundingBox3D[] boxes = new BoundingBox3D[count];
            for (int i = 0; i < count; i++)
            {
                if (i % 11 == 10)
                {
                    Vector3 p = random.NextVector3(-100, 100);
                    boxes[i] = new BoundingBox3D(p, p); // zero-size point box
                }
                else if (i > 0 && i % 13 == 12)
                {
                    boxes[i] = boxes[i - 1]; // exact duplicate
                }
                else if (i % 17 == 16)
                {
                    float half = random.NextFloat(0.5f, 4f);
                    boxes[i] = new BoundingBox3D(new Vector3(7 - half), new Vector3(7 + half)); // shared centroid cluster
                }
                else
                {
                    Vector3 c = random.NextVector3(-100, 100);
                    Vector3 half = random.NextVector3(0.5f, 8f);
                    boxes[i] = new BoundingBox3D(c - half, c + half);
                }
            }
            return boxes;
        }

        // ════════════════════════════════════════════════════════════
        //  Cross-validation
        // ════════════════════════════════════════════════════════════

        /// <summary>Cross-validates every query method against the brute-force reference.</summary>
        private static void CrossValidate(BvhAabb3D bvh, BoundingBox3D[] boxes, FastRandom random, int rayCount, int queryCount)
        {
            List<int> expected = new List<int>();
            List<int> actual = new List<int>();

            for (int i = 0; i < rayCount; i++)
            {
                Vector3 origin;
                Vector3 direction;
                switch (i % 6)
                {
                    case 0: // ray starting inside a known box (negative raw entry)
                        origin = (boxes[random.NextInt(0, boxes.Length)].Min + boxes[random.NextInt(0, boxes.Length)].Max) * 0.5f;
                        direction = random.NextVector3(-6, 6);
                        break;
                    case 1: // axis-parallel +X
                        origin = random.NextVector3(-130, 130);
                        direction = new Vector3(random.NextFloat(1, 12), 0, 0);
                        break;
                    case 2: // axis-parallel -Z
                        origin = random.NextVector3(-130, 130);
                        direction = new Vector3(0, 0, -random.NextFloat(1, 12));
                        break;
                    case 3: // plane-parallel diagonal (zero Z component)
                        origin = random.NextVector3(-130, 130);
                        direction = new Vector3(random.NextFloat(-8, 8), random.NextFloat(-8, 8), 0);
                        break;
                    default:
                        origin = random.NextVector3(-130, 130);
                        direction = random.NextVector3(-8, 8);
                        break;
                }

                bool expectedHit = false;
                double expectedT = 0;
                BruteClosest(boxes, origin, direction, out expectedHit, out expectedT);
                bool actualHit = bvh.RayCastClosest(origin, direction, out int actualIndex, out float actualT);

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
                Vector3 center = random.NextVector3(-120, 120);
                Vector3 half = random.NextVector3(0.5f, 15f);
                BoundingBox3D query = new(center - half, center + half);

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
                Vector3 point = i % 2 == 0
                    ? (boxes[random.NextInt(0, boxes.Length)].Min + boxes[random.NextInt(0, boxes.Length)].Max) * 0.5f
                    : random.NextVector3(-110, 110);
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
        [Test(Description = "BVH AABB 3D: randomized cross-validation against a double-precision brute-force reference")]
        public void TestBvhAabb3DRandomizedCrossValidation()
        {
            FastRandom random = new(12345);
            BoundingBox3D[] boxes = MakeScene(random, 600);
            using BvhAabb3D bvh = new();
            bvh.Build(boxes);
            CrossValidate(bvh, boxes, random, 3000, 500);
        }

        /// <summary>
        /// Tests a large scene against the brute-force reference.
        /// </summary>
        [Test(Description = "BVH AABB 3D: larger scene keeps the same query results as the reference")]
        public void TestBvhAabb3DLargeSceneCrossValidation()
        {
            FastRandom random = new(777);
            BoundingBox3D[] boxes = MakeScene(random, 5000);
            using BvhAabb3D bvh = new();
            bvh.Build(boxes);
            CrossValidate(bvh, boxes, random, 500, 100);
        }

        // ════════════════════════════════════════════════════════════
        //  Edge cases
        // ════════════════════════════════════════════════════════════

        /// <summary>
        /// Tests that an empty input leaves the tree inert for every query.
        /// </summary>
        [Test(Description = "BVH AABB 3D: empty input leaves the tree inert for every query")]
        public void TestBvhAabb3DEmptyInput()
        {
            using BvhAabb3D bvh = new();
            bvh.Build(Span<BoundingBox3D>.Empty);

            Assert.That(bvh.NodeCount, Is.EqualTo(0));
            Assert.That(bvh.TreeDepth, Is.EqualTo(0));
            Assert.IsFalse(bvh.RayCastClosest(Vector3.Zero, Vector3.One, out int index, out float t));
            Assert.That(index, Is.EqualTo(-1));
            Assert.IsFalse(bvh.RayCastAny(Vector3.Zero, Vector3.One));

            List<int> results = new();
            bvh.OverlapAabb(new BoundingBox3D(Vector3.One * -100, Vector3.One * 100), results);
            bvh.QueryPoint(Vector3.Zero, results);
            Assert.That(results.Count, Is.EqualTo(0));
        }

        /// <summary>
        /// Tests item counts around the leaf-block boundary.
        /// </summary>
        [Test(Description = "BVH AABB 3D: item counts around the 4-item leaf-block boundary stay correct")]
        public void TestBvhAabb3DSmallCounts()
        {
            FastRandom random = new(42);
            foreach (int count in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 17 })
            {
                BoundingBox3D[] boxes = MakeScene(random, count);
                using BvhAabb3D bvh = new();
                bvh.Build(boxes);
                CrossValidate(bvh, boxes, random, 200, 40);
            }
        }

        /// <summary>
        /// Tests that identical boxes are all reachable.
        /// </summary>
        [Test(Description = "BVH AABB 3D: 300 identical boxes (identical Morton codes) are all reachable")]
        public void TestBvhAabb3DIdenticalBoxes()
        {
            BoundingBox3D box = new(Vector3.One * -1, Vector3.One);
            BoundingBox3D[] boxes = new BoundingBox3D[300];
            Array.Fill(boxes, box);
            using BvhAabb3D bvh = new();
            bvh.Build(boxes);

            // a query covering the scene must return every item exactly once
            List<int> results = new();
            bvh.OverlapAabb(new BoundingBox3D(Vector3.One * -2, Vector3.One * 2), results);
            Assert.That(results.Count, Is.EqualTo(300));

            results.Clear();
            bvh.QueryPoint(Vector3.Zero, results);
            Assert.That(results.Count, Is.EqualTo(300));

            Assert.IsTrue(bvh.RayCastAny(new Vector3(-5, 0, 0), new Vector3(10, 0, 0)));
            Assert.IsTrue(bvh.RayCastClosest(new Vector3(-5, 0, 0), new Vector3(10, 0, 0), out int index, out float t));
            Assert.That(t, Is.EqualTo(0.4f).Within(1e-4)); // x=-1 plane: (-1 - -5) / 10
            Assert.IsTrue(index >= 0 && index < 300);

            // starting inside all of them: the raw entry must be negative
            Assert.IsTrue(bvh.RayCastClosest(Vector3.Zero, new Vector3(2, 0, 0), out _, out t));
            Assert.IsTrue(t < 0f);
        }

        /// <summary>
        /// Tests that zero-displacement rays behave as point-in-box tests.
        /// </summary>
        [Test(Description = "BVH AABB 3D: zero-displacement rays behave as point-in-box tests")]
        public void TestBvhAabb3DZeroDisplacementRay()
        {
            BoundingBox3D[] boxes =
            {
                new(new Vector3(-10, -10, -10), new Vector3(10, 10, 10)),
            };
            using BvhAabb3D bvh = new();
            bvh.Build(boxes);

            Assert.IsTrue(bvh.RayCastAny(new Vector3(1, 2, 3), Vector3.Zero));
            Assert.IsTrue(bvh.RayCastClosest(new Vector3(1, 2, 3), Vector3.Zero, out _, out float t));
            Assert.IsTrue(t < 0f); // origin inside: raw entry behind the origin

            Assert.IsFalse(bvh.RayCastAny(new Vector3(20, 0, 0), Vector3.Zero));
            Assert.IsFalse(bvh.RayCastClosest(new Vector3(20, 0, 0), Vector3.Zero, out _, out _));
        }

        /// <summary>
        /// Tests that rebuilding with different sizes reuses scratch without corrupting results.
        /// </summary>
        [Test(Description = "BVH AABB 3D: rebuilding with different sizes reuses scratch without corrupting results")]
        public void TestBvhAabb3DRebuildReuse()
        {
            FastRandom random = new(99);
            using BvhAabb3D bvh = new();

            BoundingBox3D[] big = MakeScene(random, 1000);
            bvh.Build(big);
            CrossValidate(bvh, big, random, 300, 60);

            BoundingBox3D[] small = MakeScene(random, 3);
            bvh.Build(small);
            CrossValidate(bvh, small, random, 300, 60);

            BoundingBox3D[] bigger = MakeScene(random, 4000);
            bvh.Build(bigger);
            CrossValidate(bvh, bigger, random, 300, 60);
        }

        /// <summary>
        /// Tests that rebuilding the same input produces identical query results.
        /// </summary>
        [Test(Description = "BVH AABB 3D: rebuilding the same input produces identical query results")]
        public void TestBvhAabb3DDeterministicRebuild()
        {
            FastRandom random = new(4242);
            BoundingBox3D[] boxes = MakeScene(random, 400);
            using BvhAabb3D first = new();
            using BvhAabb3D second = new();
            first.Build(boxes);
            second.Build(boxes);

            for (int i = 0; i < 500; i++)
            {
                Vector3 origin = random.NextVector3(-130, 130);
                Vector3 direction = random.NextVector3(-8, 8);
                bool hitA = first.RayCastClosest(origin, direction, out int indexA, out float tA);
                bool hitB = second.RayCastClosest(origin, direction, out int indexB, out float tB);
                Assert.That(hitB, Is.EqualTo(hitA));
                Assert.That(indexB, Is.EqualTo(indexA));
                Assert.That(tB, Is.EqualTo(tA));
            }
        }

        private struct CollectingVisitor : IBvhAabb3DLeafVisitor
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

        private struct ClosestVisitor : IBvhAabb3DRayClosestVisitor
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

        private struct StatefulLeafVisitor : IBvhAabb3DLeafVisitor<List<int>>
        {
            public bool OnLeaf(int payload, ref List<int> state)
            {
                state.Add(payload);
                return true;
            }
        }

        private struct StatefulRayClosestVisitor : IBvhAabb3DRayClosestVisitor<(bool HasHit, int Payload, float BestT)>
        {
            public float OnLeaf(int payload, float entryT, float currentBestT, ref (bool HasHit, int Payload, float BestT) state)
            {
                if (!state.HasHit || entryT < state.BestT)
                {
                    state = (true, payload, entryT);
                    return entryT;
                }
                return currentBestT;
            }
        }

        /// <summary>
        /// Verifies shared builder reuse, custom/negative payloads, native memory accounting,
        /// maxT ray limits, negative initialBestT traversal, Clear, and zero-alloc visitors.
        /// </summary>
        [Test(Description = "BVH AABB 3D: builder reuse, payloads, visitors, maxT, negative initialBestT, and Clear")]
        public void TestBvhAabb3DBuilderPayloadsVisitorsAndMaxT()
        {
            FastRandom random = new(9001);
            BoundingBox3D[] sparseBoxes = new BoundingBox3D[400];
            int[] payloads = new int[sparseBoxes.Length];
            for (int i = 0; i < sparseBoxes.Length; i++)
            {
                Vector3 center = (i % 10 == 0)
                    ? new Vector3(-100000f + i, -100000f + i, -100000f + i)
                    : random.NextVector3(-50f, 50f);
                sparseBoxes[i] = new BoundingBox3D(center - new Vector3(1f), center + new Vector3(1f));
                payloads[i] = -(i + 10);
            }

            using BvhAabb3DBuilder builder = new();
            using BvhAabb3D bvh = new();
            bvh.Build(sparseBoxes, payloads, builder);

            Assert.That(bvh.LeafCount, Is.GreaterThan(0));
            Assert.That(bvh.NativeMemoryBytes, Is.GreaterThan(0));

            for (int i = 0; i < 200; i++)
            {
                Vector3 pt = (i < 20)
                    ? new Vector3(-100000f + i * 10, -100000f + i * 10, -100000f + i * 10)
                    : random.NextVector3(-60f, 60f);

                List<int> list = new();
                bvh.QueryPoint(pt, list);
                list.Sort();

                List<int> visited = new();
                CollectingVisitor v = new(visited);
                bvh.VisitPoint(pt, ref v);
                visited.Sort();
                Assert.That(visited, Is.EqualTo(list));
            }

            // Verify maxT < 1 and maxT > 1 against sequential indices
            BoundingBox3D[] segBoxes =
            {
                new(new Vector3(10f, -1f, -1f), new Vector3(12f, 1f, 1f)),
                new(new Vector3(20f, -1f, -1f), new Vector3(22f, 1f, 1f)),
            };
            using BvhAabb3D maxTBvh = new();
            maxTBvh.Build(segBoxes);
            Assert.That(maxTBvh.RayCastAny(Vector3.Zero, new Vector3(15f, 0f, 0f), 0.5f), Is.False);
            Assert.That(maxTBvh.RayCastClosest(Vector3.Zero, new Vector3(15f, 0f, 0f), 1.5f, out int hitIdx, out float hitT), Is.True);
            Assert.That(hitIdx, Is.EqualTo(0));
            Assert.That(hitT, Is.EqualTo(10f / 15f).Within(1e-4f));

            Assert.That(maxTBvh.RayCastClosest(new Vector3(13f, 0f, 0f), new Vector3(5f, 0f, 0f), 1f, out _, out _), Is.False);
            Assert.That(maxTBvh.RayCastClosest(new Vector3(13f, 0f, 0f), new Vector3(5f, 0f, 0f), 1.5f, out int hitFarIdx, out float hitFarT), Is.True);
            Assert.That(hitFarIdx, Is.EqualTo(1));
            Assert.That(hitFarT, Is.EqualTo(7f / 5f).Within(1e-4f));

            ClosestVisitor closestVisitor = new() { BestT = 2f };
            maxTBvh.VisitRayClosest(Vector3.Zero, new Vector3(15f, 0f, 0f), 1.5f, ref closestVisitor);
            Assert.That(closestVisitor.HasHit, Is.True);
            Assert.That(closestVisitor.HitPayload, Is.EqualTo(0));
            Assert.That(closestVisitor.BestT, Is.EqualTo(10f / 15f).Within(1e-4f));

            // Verify VisitRayClosest with negative initialBestT across an internal-node tree
            BoundingBox3D[] originInsideBoxes =
            {
                new(new Vector3(-5f, -1f, -1f), new Vector3(5f, 1f, 1f)),   // entryT = -0.5 for origin 0, disp (10,0,0)
                new(new Vector3(-1f, -1f, -1f), new Vector3(5f, 1f, 1f)),   // entryT = -0.1
                new(new Vector3(10f, -1f, -1f), new Vector3(12f, 1f, 1f)),
                new(new Vector3(20f, -1f, -1f), new Vector3(22f, 1f, 1f)),
                new(new Vector3(30f, -1f, -1f), new Vector3(32f, 1f, 1f)),
                new(new Vector3(40f, -1f, -1f), new Vector3(42f, 1f, 1f)),
            };
            using BvhAabb3D insideBvh = new();
            insideBvh.Build(originInsideBoxes, builder);
            Assert.That(insideBvh.NodeCount, Is.GreaterThan(0));

            ClosestVisitor negAllowed = new() { BestT = -0.25f };
            insideBvh.VisitRayClosest(Vector3.Zero, new Vector3(10f, 0f, 0f), segmentMaxT: 1f, initialBestT: -0.25f, ref negAllowed);
            Assert.That(negAllowed.HasHit, Is.True);
            Assert.That(negAllowed.HitPayload, Is.EqualTo(0));
            Assert.That(negAllowed.BestT, Is.EqualTo(-0.5f).Within(1e-4f));

            ClosestVisitor negPruned = new() { BestT = -0.75f };
            insideBvh.VisitRayClosest(Vector3.Zero, new Vector3(10f, 0f, 0f), segmentMaxT: 1f, initialBestT: -0.75f, ref negPruned);
            Assert.That(negPruned.HasHit, Is.False);

            // Verify stateful visitor interface contracts
            List<int> statefulList = new();
            StatefulLeafVisitor statefulLeaf = default;
            Assert.That(statefulLeaf.OnLeaf(7, ref statefulList), Is.True);
            Assert.That(statefulList, Is.EqualTo(new[] { 7 }));

            var rayState = (HasHit: false, Payload: -1, BestT: 1f);
            StatefulRayClosestVisitor statefulRay = default;
            Assert.That(statefulRay.OnLeaf(9, 0.25f, 1f, ref rayState), Is.EqualTo(0.25f));
            Assert.That(rayState, Is.EqualTo((true, 9, 0.25f)));

            // Verify VisitOverlapAabb & VisitRayAll early-out
            List<int> overlapTwo = new();
            CollectingVisitor stopOne = new(overlapTwo, stopAfter: 1);
            maxTBvh.VisitOverlapAabb(new BoundingBox3D(new Vector3(0f, -2f, -2f), new Vector3(30f, 2f, 2f)), ref stopOne);
            Assert.That(overlapTwo.Count, Is.EqualTo(1));

            List<int> rayAllOne = new();
            CollectingVisitor rayStop = new(rayAllOne, stopAfter: 1);
            maxTBvh.VisitRayAll(Vector3.Zero, new Vector3(30f, 0f, 0f), 1f, ref rayStop);
            Assert.That(rayAllOne.Count, Is.EqualTo(1));

            bvh.Clear();
            Assert.That(bvh.NodeCount, Is.EqualTo(0));
            Assert.That(bvh.LeafCount, Is.EqualTo(0));
            Assert.That(bvh.NativeMemoryBytes, Is.EqualTo(0));
        }
    }
}
