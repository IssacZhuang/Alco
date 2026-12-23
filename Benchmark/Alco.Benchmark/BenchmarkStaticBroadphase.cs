using System.Numerics;
using BenchmarkDotNet.Attributes;
using BenchmarkFramework;

namespace Alco.Benchmark;

/// <summary>Measures flat and adaptive static chunks with mixed-size, clustered geometry.</summary>
[CustomConfigParam(3, 12, 64)]
public class BenchmarkStaticBroadphase
{
    private const int QueryCount = 10000;
    private readonly Ray2D[] _short = new Ray2D[QueryCount];
    private readonly Ray2D[] _long = new Ray2D[QueryCount];
    private readonly ColliderShape2D[] _small = new ColliderShape2D[QueryCount];
    private readonly ColliderShape2D[] _large = new ColliderShape2D[QueryCount];
    private readonly int[] _mutations = new int[100];
    private ColliderDesc2D[] _scene;
    private ColliderHandle2D[] _handles;
    private CollisionWorld2D _world;
    private RayBatch _rays;
    private BoxBatch _boxes;

    /// <summary>Number of static colliders.</summary>
    [Params(5000, 20000)]
    public int ColliderCount { get; set; }

    /// <summary>Chooses adaptive trees or flat SIMD buckets.</summary>
    [Params(16, int.MaxValue)]
    public int TreeBuildThreshold { get; set; }

    /// <summary>Builds reproducible geometry and queries.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _world = new(16, TreeBuildThreshold);
        _scene = new ColliderDesc2D[ColliderCount];
        _handles = new ColliderHandle2D[ColliderCount];
        FastRandom random = new(20260817);
        Vector2 cluster = default;
        for (int i = 0; i < ColliderCount; i++)
        {
            if (i % 50 == 0)
                cluster = random.NextVector2(-104, 104);
            bool small = i < ColliderCount * 0.85f;
            bool large = i >= ColliderCount * 0.95f;
            Vector2 center = small ? cluster + random.NextVector2(-8, 8) : random.NextVector2(-100, 100);
            float min = small ? 0.4f : large ? 32 : 8;
            float max = small ? 1.6f : large ? 56 : 30;
            _scene[i] = new()
            {
                Shape = (i & 1) == 0
                    ? ColliderShape2D.CreateBox(center, random.NextVector2(min, max), random.NextRotation2D())
                    : ColliderShape2D.CreateSphere(center, random.NextFloat(min, max) * 0.5f),
                SubShapeIndex = i
            };
        }
        for (int i = 0; i < QueryCount; i++)
        {
            var p = random.NextVector2(-125, 125);
            _short[i] = new(p, random.NextVector2(-4, 4));
            _long[i] = new(p, random.NextVector2(-200, 200));
            _small[i] = ColliderShape2D.CreateBox(p, random.NextVector2(2, 4));
            _large[i] = ColliderShape2D.CreateBox(p, random.NextVector2(15, 40));
        }
        for (int i = 0; i < _mutations.Length; i++)
            _mutations[i] = (int)random.NextFloat(0, ColliderCount);
        BuildChunked();
        _rays = new(_world);
        _boxes = new(_world);
    }

    /// <summary>Releases the world and batch workers.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _rays.Dispose();
        _boxes.Dispose();
        _world.Dispose();
    }

    /// <summary>Registers and compiles the entire static tier.</summary>
    [Benchmark]
    public void BuildChunked()
    {
        _world.ClearStatic();
        for (int i = 0; i < _scene.Length; i++)
            _handles[i] = _world.Add(_scene[i]);
        _world.CommitStaticChanges();
    }

    /// <summary>Replaces one hundred registrations and recompiles dirty chunks.</summary>
    [Benchmark]
    public void MutateChunked()
    {
        foreach (int i in _mutations)
        {
            _world.Remove(_handles[i]);
            _handles[i] = _world.Add(_scene[i]);
        }
        _world.CommitStaticChanges();
    }

    /// <summary>Casts short segments.</summary>
    [Benchmark]
    public void RayShort() => _rays.Run(_short);

    /// <summary>Casts long segments.</summary>
    [Benchmark]
    public void RayLong() => _rays.Run(_long);

    /// <summary>Tests small selection boxes.</summary>
    [Benchmark]
    public void BoxSmall() => _boxes.Run(_small);

    /// <summary>Tests large selection boxes.</summary>
    [Benchmark]
    public void BoxLarge() => _boxes.Run(_large);

    private sealed class RayBatch(CollisionWorld2D world) : ReusableBatchTask
    {
        private Ray2D[] _queries;
        private readonly float[] _results = new float[QueryCount];

        /// <summary>Runs a parallel batch.</summary>
        public void Run(Ray2D[] rays)
        {
            _queries = rays;
            RunParallel(rays.Length, 16);
        }

        protected override void ExecuteCore(int index) =>
            _results[index] = world.TryRayCastClosest(_queries[index], 1, CollisionQueryFilter.StaticOnly, out var hit)
                ? hit.Hit.Fraction : -1;
    }

    private sealed class BoxBatch(CollisionWorld2D world) : ReusableBatchTask
    {
        private ColliderShape2D[] _queries;
        private readonly Counter[] _results = new Counter[QueryCount];

        private struct Counter : ICollisionCollector<OverlapHit2D>
        {
            public int Count;

            /// <inheritdoc/>
            public bool OnHit(in OverlapHit2D hit)
            {
                Count++;
                return true;
            }
        }

        /// <summary>Runs a parallel batch.</summary>
        public void Run(ColliderShape2D[] boxes)
        {
            _queries = boxes;
            RunParallel(boxes.Length, 16);
        }

        protected override void ExecuteCore(int index)
        {
            _results[index] = default;
            world.Overlap(_queries[index], CollisionQueryFilter.StaticOnly, ref _results[index]);
        }
    }
}
