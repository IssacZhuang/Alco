using System;
using System.Collections.Generic;
using System.Numerics;

namespace Alco.Test.Collision;

/// <summary>Cross-checks all broadphase layouts against scalar brute force.</summary>
public class TestBvhSweepAndNearest
{
    private ref struct Probe(HashSet<int> hits) : IBvhAabb2DLeafVisitor, IBvhAabb3DLeafVisitor,
        IBvhAabb2DRayClosestVisitor, IBvhAabb3DRayClosestVisitor, IBvhAabb2DNearestVisitor, IBvhAabb3DNearestVisitor
    {
        public float Best = float.PositiveInfinity;
        public bool Stop;
        public int Count;

        /// <inheritdoc/>
        public bool OnLeaf(int payload)
        {
            Assert.That(hits.Add(payload), Is.True);
            Count++;
            return !Stop;
        }

        /// <inheritdoc/>
        public float OnLeaf(int payload, float value, float limit)
        {
            Assert.That(value, Is.LessThanOrEqualTo(limit));
            Assert.That(limit, Is.LessThanOrEqualTo(Best));
            Count++;
            return Best = value;
        }
    }

    private struct Pairs(bool ordered) : IBvhPairVisitor
    {
        public readonly HashSet<(int, int)> Hits = new();
        public bool Stop;

        /// <inheritdoc/>
        public bool OnPair(int a, int b)
        {
            if (!ordered && a > b)
                (a, b) = (b, a);
            Assert.That(Hits.Add((a, b)), Is.True);
            return !Stop;
        }
    }

    private static bool Clip(float lo, float hi, float delta, ref double enter, ref double exit)
    {
        if (delta == 0)
            return lo <= 0 && hi >= 0;
        double a = lo / (double)delta, b = hi / (double)delta;
        enter = Math.Max(enter, Math.Min(a, b));
        exit = Math.Min(exit, Math.Max(a, b));
        return exit >= Math.Max(0, enter);
    }

    /// <summary>Checks every traversal before and after compiling both chunk layouts.</summary>
    [Test]
    public void RandomQueries2D()
    {
        FastRandom random = new(776);
        var boxes = new BoundingBox2D[333];
        using BvhAabb2D compiled = new();
        DynamicBvhAabb2D dynamicTree = new();
        using ChunkedBvhAabb2D chunks = new(8, 5);
        using ChunkedBvhAabb2D live = new(8, 5, ChunkedTlasMode2D.Dynamic);
        using FlatSimdBucket2D flat = new();
        for (int i = 0; i < boxes.Length; i++)
        {
            var min = random.NextVector2(-30, 30);
            boxes[i] = new(min, min + random.NextVector2(0, 5));
            dynamicTree.Insert(boxes[i], i);
            chunks.Add(boxes[i], i);
            live.Add(boxes[i], i);
        }
        compiled.Build(boxes);
        flat.Build(boxes);

        for (int q = 0; q < 160; q++)
        {
            if (q == 80)
            {
                chunks.CommitDirty();
                live.CommitDirty();
            }
            var center = random.NextVector2(-40, 40);
            var extents = q % 4 == 0 ? default : random.NextVector2(0, 4);
            var start = new BoundingBox2D(center - extents, center + extents);
            var delta = random.NextVector2(-60, 60);
            if (q % 5 == 0)
                delta.X = 0;
            if (q % 11 == 0)
                delta = default;
            float maxT = q % 7 == 0 ? 0 : random.NextFloat(0.1f, 2);
            float maxSq = q % 3 == 0 ? 9 : float.PositiveInfinity;
            float nearest = float.PositiveInfinity, first = float.PositiveInfinity, point = float.PositiveInfinity;
            HashSet<int> expected = new();
            for (int i = 0; i < boxes.Length; i++)
            {
                var box = boxes[i];
                double enter = -float.MaxValue, exit = maxT;
                bool intersects = true;
                float sq = 0;
                for (int axis = 0; axis < 2; axis++)
                {
                    float lo = box.Min[axis] - start.Max[axis], hi = box.Max[axis] - start.Min[axis];
                    float gap = Math.Max(0, Math.Max(lo, -hi));
                    sq += gap * gap;
                    intersects &= Clip(lo, hi, delta[axis], ref enter, ref exit);
                }
                if (sq <= maxSq)
                    nearest = Math.Min(nearest, sq);
                point = Math.Min(point, Vector2.DistanceSquared(center, Vector2.Clamp(center, box.Min, box.Max)));
                if (intersects)
                {
                    expected.Add(i);
                    first = Math.Min(first, (float)enter);
                }
            }

            HashSet<int> hits = new();
            Probe probe;
            void CheckSweep(float best, int count)
            {
                Assert.That(hits, Is.EquivalentTo(expected));
                Assert.That(count, Is.EqualTo(Math.Min(1, hits.Count)));
                Assert.That(best, Is.EqualTo(first).Within(0.0001f));
                hits.Clear();
            }

            void CheckDistance(float best, float bestPoint)
            {
                Assert.That(best, Is.EqualTo(nearest).Within(0.001f));
                Assert.That(bestPoint, Is.EqualTo(point).Within(0.001f));
            }

            float best, bestPoint;
            probe = new(hits) { Stop = true };
            compiled.VisitSweepAabbAll(start, delta, maxT, ref probe);
            int compiledCount = probe.Count;
            hits.Clear();
            probe = new(hits);
            compiled.VisitSweepAabbAll(start, delta, maxT, ref probe);
            compiled.VisitSweepAabbClosest(start, delta, maxT, ref probe);
            CheckSweep(probe.Best, compiledCount);
            probe = new(hits);
            compiled.VisitNearestAabb(center, float.PositiveInfinity, ref probe);
            bestPoint = probe.Best;
            probe = new(hits);
            compiled.VisitNearestAabb(start, maxSq, ref probe);
            best = probe.Best;
            CheckDistance(best, bestPoint);

            probe = new(hits) { Stop = true };
            dynamicTree.VisitSweepAabbAll(start, delta, maxT, ref probe);
            int dynamicTreeCount = probe.Count;
            hits.Clear();
            probe = new(hits);
            dynamicTree.VisitSweepAabbAll(start, delta, maxT, ref probe);
            dynamicTree.VisitSweepAabbClosest(start, delta, maxT, ref probe);
            CheckSweep(probe.Best, dynamicTreeCount);
            probe = new(hits);
            dynamicTree.VisitNearestAabb(center, float.PositiveInfinity, ref probe);
            bestPoint = probe.Best;
            probe = new(hits);
            dynamicTree.VisitNearestAabb(start, maxSq, ref probe);
            best = probe.Best;
            CheckDistance(best, bestPoint);

            probe = new(hits) { Stop = true };
            chunks.VisitSweepAabbAll(start, delta, maxT, ref probe);
            int chunksCount = probe.Count;
            hits.Clear();
            probe = new(hits);
            chunks.VisitSweepAabbAll(start, delta, maxT, ref probe);
            chunks.VisitSweepAabbClosest(start, delta, maxT, ref probe);
            CheckSweep(probe.Best, chunksCount);
            probe = new(hits);
            chunks.VisitNearestAabb(center, float.PositiveInfinity, ref probe);
            bestPoint = probe.Best;
            probe = new(hits);
            chunks.VisitNearestAabb(start, maxSq, ref probe);
            best = probe.Best;
            CheckDistance(best, bestPoint);

            probe = new(hits) { Stop = true };
            live.VisitSweepAabbAll(start, delta, maxT, ref probe);
            int liveCount = probe.Count;
            hits.Clear();
            probe = new(hits);
            live.VisitSweepAabbAll(start, delta, maxT, ref probe);
            live.VisitSweepAabbClosest(start, delta, maxT, ref probe);
            CheckSweep(probe.Best, liveCount);
            probe = new(hits);
            live.VisitNearestAabb(center, float.PositiveInfinity, ref probe);
            bestPoint = probe.Best;
            probe = new(hits);
            live.VisitNearestAabb(start, maxSq, ref probe);
            best = probe.Best;
            CheckDistance(best, bestPoint);

            probe = new(hits) { Stop = true };
            flat.VisitSweepAabbAll(start, delta, maxT, ref probe);
            int flatCount = probe.Count;
            hits.Clear();
            probe = new(hits);
            flat.VisitSweepAabbAll(start, delta, maxT, ref probe);
            flat.VisitSweepAabbClosest(start, delta, maxT, ref probe);
            CheckSweep(probe.Best, flatCount);
            probe = new(hits);
            flat.VisitNearestAabb(center, float.PositiveInfinity, ref probe);
            bestPoint = probe.Best;
            probe = new(hits);
            flat.VisitNearestAabb(start, maxSq, ref probe);
            best = probe.Best;
            CheckDistance(best, bestPoint);

        }
    }

    /// <summary>Checks unordered self pairs, ordered cross pairs and early termination on padded trees.</summary>
    [Test]
    public void RandomPairs2D()
    {
        FastRandom random = new(319);
        DynamicBvhAabb2D a = new(fattenMargin: 0.25f), b = new();
        var left = new BoundingBox2D[150];
        var right = new BoundingBox2D[103];
        for (int i = 0; i < left.Length; i++)
        {
            var p = random.NextVector2(-6, 6);
            left[i] = a.GetBounds(a.Insert(new(p, p + new Vector2(2)), i));
        }
        for (int i = 0; i < right.Length; i++)
        {
            var p = random.NextVector2(-6, 6);
            right[i] = new(p, p + new Vector2(2));
        }
        b.BulkBuild(right, []);
        HashSet<(int, int)> self = new(), cross = new();
        for (int i = 0; i < left.Length; i++)
        {
            for (int j = i + 1; j < left.Length; j++)
                if (left[i].Intersects(left[j]))
                    self.Add((i, j));
            for (int j = 0; j < right.Length; j++)
                if (left[i].Intersects(right[j]))
                    cross.Add((i, j));
        }
        Pairs pairs = new(false);
        a.VisitSelfOverlapPairs(ref pairs);
        Assert.That(pairs.Hits, Is.EquivalentTo(self));
        pairs = new(true);
        a.VisitOverlapPairs(b, ref pairs);
        Assert.That(pairs.Hits, Is.EquivalentTo(cross));
        pairs = new(false) { Stop = true };
        Assert.That(a.VisitOverlapPairs(a, ref pairs), Is.False);
        Assert.That(pairs.Hits, Has.Count.EqualTo(1));
    }

    /// <summary>Checks every traversal on binary and four-wide trees.</summary>
    [Test]
    public void RandomQueries3D()
    {
        FastRandom random = new(776);
        var boxes = new BoundingBox3D[333];
        using BvhAabb3D compiled = new();
        DynamicBvhAabb3D dynamicTree = new();
        for (int i = 0; i < boxes.Length; i++)
        {
            var min = random.NextVector3(-30, 30);
            boxes[i] = new(min, min + random.NextVector3(0, 5));
            dynamicTree.Insert(boxes[i], i);
        }
        compiled.Build(boxes);

        for (int q = 0; q < 160; q++)
        {
            var center = random.NextVector3(-40, 40);
            var extents = q % 4 == 0 ? default : random.NextVector3(0, 4);
            var start = new BoundingBox3D(center - extents, center + extents);
            var delta = random.NextVector3(-60, 60);
            if (q % 5 == 0)
                delta.X = 0;
            if (q % 11 == 0)
                delta = default;
            float maxT = q % 7 == 0 ? 0 : random.NextFloat(0.1f, 2);
            float maxSq = q % 3 == 0 ? 9 : float.PositiveInfinity;
            float nearest = float.PositiveInfinity, first = float.PositiveInfinity, point = float.PositiveInfinity;
            HashSet<int> expected = new();
            for (int i = 0; i < boxes.Length; i++)
            {
                var box = boxes[i];
                double enter = -float.MaxValue, exit = maxT;
                bool intersects = true;
                float sq = 0;
                for (int axis = 0; axis < 3; axis++)
                {
                    float lo = box.Min[axis] - start.Max[axis], hi = box.Max[axis] - start.Min[axis];
                    float gap = Math.Max(0, Math.Max(lo, -hi));
                    sq += gap * gap;
                    intersects &= Clip(lo, hi, delta[axis], ref enter, ref exit);
                }
                if (sq <= maxSq)
                    nearest = Math.Min(nearest, sq);
                point = Math.Min(point, Vector3.DistanceSquared(center, Vector3.Clamp(center, box.Min, box.Max)));
                if (intersects)
                {
                    expected.Add(i);
                    first = Math.Min(first, (float)enter);
                }
            }

            HashSet<int> hits = new();
            Probe probe;
            void CheckSweep(float best, int count)
            {
                Assert.That(hits, Is.EquivalentTo(expected));
                Assert.That(count, Is.EqualTo(Math.Min(1, hits.Count)));
                Assert.That(best, Is.EqualTo(first).Within(0.0001f));
                hits.Clear();
            }

            void CheckDistance(float best, float bestPoint)
            {
                Assert.That(best, Is.EqualTo(nearest).Within(0.001f));
                Assert.That(bestPoint, Is.EqualTo(point).Within(0.001f));
            }

            float best, bestPoint;
            probe = new(hits) { Stop = true };
            compiled.VisitSweepAabbAll(start, delta, maxT, ref probe);
            int compiledCount = probe.Count;
            hits.Clear();
            probe = new(hits);
            compiled.VisitSweepAabbAll(start, delta, maxT, ref probe);
            compiled.VisitSweepAabbClosest(start, delta, maxT, ref probe);
            CheckSweep(probe.Best, compiledCount);
            probe = new(hits);
            compiled.VisitNearestAabb(center, float.PositiveInfinity, ref probe);
            bestPoint = probe.Best;
            probe = new(hits);
            compiled.VisitNearestAabb(start, maxSq, ref probe);
            best = probe.Best;
            CheckDistance(best, bestPoint);

            probe = new(hits) { Stop = true };
            dynamicTree.VisitSweepAabbAll(start, delta, maxT, ref probe);
            int dynamicTreeCount = probe.Count;
            hits.Clear();
            probe = new(hits);
            dynamicTree.VisitSweepAabbAll(start, delta, maxT, ref probe);
            dynamicTree.VisitSweepAabbClosest(start, delta, maxT, ref probe);
            CheckSweep(probe.Best, dynamicTreeCount);
            probe = new(hits);
            dynamicTree.VisitNearestAabb(center, float.PositiveInfinity, ref probe);
            bestPoint = probe.Best;
            probe = new(hits);
            dynamicTree.VisitNearestAabb(start, maxSq, ref probe);
            best = probe.Best;
            CheckDistance(best, bestPoint);

        }
    }

    /// <summary>Checks unordered self pairs, ordered cross pairs and early termination on padded trees.</summary>
    [Test]
    public void RandomPairs3D()
    {
        FastRandom random = new(319);
        DynamicBvhAabb3D a = new(fattenMargin: 0.25f), b = new();
        var left = new BoundingBox3D[150];
        var right = new BoundingBox3D[103];
        for (int i = 0; i < left.Length; i++)
        {
            var p = random.NextVector3(-6, 6);
            left[i] = a.GetBounds(a.Insert(new(p, p + new Vector3(2)), i));
        }
        for (int i = 0; i < right.Length; i++)
        {
            var p = random.NextVector3(-6, 6);
            right[i] = new(p, p + new Vector3(2));
        }
        b.BulkBuild(right, []);
        HashSet<(int, int)> self = new(), cross = new();
        for (int i = 0; i < left.Length; i++)
        {
            for (int j = i + 1; j < left.Length; j++)
                if (left[i].Intersects(left[j]))
                    self.Add((i, j));
            for (int j = 0; j < right.Length; j++)
                if (left[i].Intersects(right[j]))
                    cross.Add((i, j));
        }
        Pairs pairs = new(false);
        a.VisitSelfOverlapPairs(ref pairs);
        Assert.That(pairs.Hits, Is.EquivalentTo(self));
        pairs = new(true);
        a.VisitOverlapPairs(b, ref pairs);
        Assert.That(pairs.Hits, Is.EquivalentTo(cross));
        pairs = new(false) { Stop = true };
        Assert.That(a.VisitOverlapPairs(a, ref pairs), Is.False);
        Assert.That(pairs.Hits, Has.Count.EqualTo(1));
    }

    /// <summary>Checks near-first pruning across SIMD blocks, parallel faces and zero-width starts.</summary>
    [Test]
    public void NearFirst()
    {
        var boxes = new BoundingBox2D[16];
        for (int i = 0; i < boxes.Length; i++)
        {
            Vector2 min = new(boxes.Length - i, 0);
            boxes[i] = new(min, min + new Vector2(0.5f, 1));
        }

        using FlatSimdBucket2D flat = new();
        flat.Build(boxes);
        using BvhAabb2D compiled = new();
        compiled.Build(boxes);
        DynamicBvhAabb2D tree = new();
        tree.BulkBuild(boxes, []);
        var start = new BoundingBox2D(new(0, -1), Vector2.Zero);
        Vector2 delta = new(20, 0);
        Probe p = new([]);
        flat.VisitSweepAabbClosest(start, delta, 1, ref p);
        Assert.That(p.Count, Is.EqualTo(1));
        Assert.That(p.Best, Is.EqualTo(0.05f));
        p = new([]);
        flat.VisitNearestAabb(start, 400, ref p);
        Assert.That(p.Count, Is.EqualTo(1));
        p = new([]);
        compiled.VisitNearestAabb(start, 400, ref p);
        Assert.That(p.Count, Is.EqualTo(1));
        p = new([]);
        tree.VisitSweepAabbClosest(start, delta, 1, ref p);
        Assert.That(p.Count, Is.EqualTo(1));
        p = new([]);
        tree.VisitSweepAabbAll(start, delta, 0.04f, ref p);
        Assert.That(p.Count, Is.Zero);
    }
}
