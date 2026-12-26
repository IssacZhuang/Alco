using BenchmarkDotNet.Attributes;
using System;
using System.Numerics;
using Alco;
using BepuPhysics.Trees;
using BepuUtilities;
using BepuUtilities.Memory;

namespace Alco.Benchmark;

/// <summary>
/// Benchmarks 2D and 3D BVH construction and ray casting across engine and Bepu implementations.
/// </summary>
public class BenchmarkBvh
{
    private const int ColliderCount = 1500;
    private const int RayCount = 10000;
    private readonly BoundingBox2D[] _aabbs2D = new BoundingBox2D[ColliderCount];
    private readonly BoundingBox3D[] _aabbs3D = new BoundingBox3D[ColliderCount];
    private readonly Ray2D[] _rays2D = new Ray2D[RayCount];
    private readonly Ray3D[] _rays3D = new Ray3D[RayCount];
    private readonly int[] _handles = new int[ColliderCount];
    private readonly BvhAabb2D _bvhAabb2D = new();
    private readonly BvhAabb3D _bvhAabb3D = new();
    private readonly DynamicBvhAabb2D _dynamic2D = new();
    private readonly DynamicBvhAabb3D _dynamic3D = new();
    private readonly BufferPool _bepuPool = new();
    private Tree _bepuTreeAdd;
    private Tree _bepuTreeBinned;
    private Buffer<NodeChild> _bepuSubtrees;
    private RayBatch _castAabb2D;
    private RayBatch _castAabb3D;
    private RayBatch _castDynamic2D;
    private RayBatch _castDynamic3D;
    private RayBatch _castBepuAdd;
    private RayBatch _castBepuBinned;

    /// <summary>Generates reproducible bounds and queries for each index.</summary>
    [GlobalSetup]
    public void Setup()
    {
        FastRandom random = new(12345);
        for (int i = 0; i < ColliderCount; i++)
        {
            Vector2 p = random.NextVector2(-100, 100);
            Vector3 q = random.NextVector3(-100, 100);
            _aabbs2D[i] = i < ColliderCount / 2
                ? new ShapeBox2D(p, random.NextVector2(1, 10), random.NextRotation2D()).GetBoundingBox()
                : new ShapeSphere2D(p, random.NextFloat(1, 10)).GetBoundingBox();
            _aabbs3D[i] = i < ColliderCount / 2
                ? new ShapeBox3D(q, random.NextVector3(1, 10), random.NextQuaternionRotation()).GetBoundingBox()
                : new ShapeSphere3D(q, random.NextFloat(1, 10)).GetBoundingBox();
        }
        for (int i = 0; i < RayCount; i++)
        {
            _rays2D[i] = new(random.NextVector2(-125, 125), random.NextVector2(-6, 6));
            _rays3D[i] = new(random.NextVector3(-125, 125), random.NextVector3(-6, 6));
        }

        BuildBvhAabb2D();
        BuildBvhAabb3D();
        BuildDynamic2D();
        BuildDynamic3D();
        _bepuTreeAdd = new Tree(_bepuPool, ColliderCount);
        _bepuTreeBinned = new Tree(_bepuPool, ColliderCount);
        _bepuPool.Take(ColliderCount, out _bepuSubtrees);
        BuildBepuAdd();
        BuildBepuBinned();
        _castAabb2D = new(i => _bvhAabb2D.TryRayCastClosest(_rays2D[i].Origin, _rays2D[i].Displacement, out _, out _));
        _castAabb3D = new(i => _bvhAabb3D.TryRayCastClosest(_rays3D[i].Origin, _rays3D[i].Displacement, out _, out _));
        _castDynamic2D = new(i => _dynamic2D.TryRayCastClosest(_rays2D[i].Origin, _rays2D[i].Displacement, out _, out _));
        _castDynamic3D = new(i => _dynamic3D.TryRayCastClosest(_rays3D[i].Origin, _rays3D[i].Displacement, out _, out _));
        _castBepuAdd = new(i => CastBepu(ref _bepuTreeAdd, i));
        _castBepuBinned = new(i => CastBepu(ref _bepuTreeBinned, i));
    }

    /// <summary>Releases tree and worker storage.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _castAabb2D.Dispose();
        _castAabb3D.Dispose();
        _castDynamic2D.Dispose();
        _castDynamic3D.Dispose();
        _castBepuAdd.Dispose();
        _castBepuBinned.Dispose();
        _bvhAabb2D.Dispose();
        _bvhAabb3D.Dispose();
        _bepuTreeAdd.Dispose(_bepuPool);
        _bepuTreeBinned.Dispose(_bepuPool);
        _bepuPool.Return(ref _bepuSubtrees);
        _bepuPool.Clear();
    }

    private void BuildBepuAdd()
    {
        _bepuTreeAdd.Clear();
        for (int i = 0; i < ColliderCount; i++)
        {
            BoundingBox3D bounds = _aabbs3D[i];
            _bepuTreeAdd.Add(new BoundingBox { Min = bounds.Min, Max = bounds.Max }, _bepuPool);
        }
    }

    private unsafe void BuildBepuBinned()
    {
        int n = ColliderCount;
        for (int i = 0; i < n; i++)
        {
            BoundingBox3D bounds = _aabbs3D[i];
            _bepuSubtrees[i] = new NodeChild { Min = bounds.Min, Max = bounds.Max, Index = Tree.Encode(i), LeafCount = 1 };
        }
        Tree.BinnedBuild(_bepuSubtrees, _bepuTreeBinned.Nodes, _bepuTreeBinned.Metanodes, _bepuTreeBinned.Leaves, _bepuPool);
        _bepuTreeBinned.NodeCount = n - 1;
        _bepuTreeBinned.LeafCount = n;
    }

    private sealed class RayBatch(Action<int> cast) : ReusableBatchTask
    {
        /// <summary>Runs the selected traversal in parallel.</summary>
        public void Run() => RunParallel(RayCount, 16);

        /// <inheritdoc/>
        protected override void ExecuteCore(int index) => cast(index);
    }

    private unsafe struct BepuRay(BoundingBox3D[] bounds, Ray3D ray) : IRayLeafTester
    {
        /// <inheritdoc/>
        public void TestLeaf(int leafIndex, RayData* data, float* maximumT, BufferPool pool)
        {
            float entry = *maximumT;
            if (CollisionUtility3D.RayAABB(ray, bounds[leafIndex], ref entry, out _))
                *maximumT = Math.Clamp(entry, 0, *maximumT);
        }
    }

    private void CastBepu(ref Tree tree, int index)
    {
        float limit = 1;
        var ray = _rays3D[index];
        BepuRay tester = new(_aabbs3D, ray);
        tree.RayCast(ray.Origin, ray.Displacement, ref limit, _bepuPool, ref tester);
    }

    /// <summary>Builds the 2D SIMD tree.</summary>
    [Benchmark]
    public void BuildBvhAabb2D() => _bvhAabb2D.Build(_aabbs2D);

    /// <summary>Builds the 3D SIMD tree.</summary>
    [Benchmark]
    public void BuildBvhAabb3D() => _bvhAabb3D.Build(_aabbs3D);

    /// <summary>Bulk builds the 2D dynamic tree.</summary>
    [Benchmark]
    public void BuildDynamic2D() => _dynamic2D.BulkBuild(_aabbs2D, _handles);

    /// <summary>Bulk builds the 3D dynamic tree.</summary>
    [Benchmark]
    public void BuildDynamic3D() => _dynamic3D.BulkBuild(_aabbs3D, _handles);

    /// <summary>Builds the Bepu tree by insertion.</summary>
    [Benchmark]
    public void BuildBepuAddBench() => BuildBepuAdd();

    /// <summary>Builds the binned Bepu tree.</summary>
    [Benchmark]
    public void BuildBepuBinnedBench() => BuildBepuBinned();

    /// <summary>Traverses the Aabb2D index with the ray batch.</summary>
    [Benchmark]
    public void CastRayAabb2D() => _castAabb2D.Run();

    /// <summary>Traverses the Aabb3D index with the ray batch.</summary>
    [Benchmark]
    public void CastRayAabb3D() => _castAabb3D.Run();

    /// <summary>Traverses the Dynamic2D index with the ray batch.</summary>
    [Benchmark]
    public void CastRayDynamic2D() => _castDynamic2D.Run();

    /// <summary>Traverses the Dynamic3D index with the ray batch.</summary>
    [Benchmark]
    public void CastRayDynamic3D() => _castDynamic3D.Run();

    /// <summary>Traverses the BepuAdd index with the ray batch.</summary>
    [Benchmark]
    public void CastRayBepuAdd() => _castBepuAdd.Run();

    /// <summary>Traverses the BepuBinned index with the ray batch.</summary>
    [Benchmark]
    public void CastRayBepuBinned() => _castBepuBinned.Run();
}
