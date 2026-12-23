using System.Diagnostics;
using System.Numerics;
using BenchmarkDotNet.Attributes;

namespace Alco.Benchmark;

/// <summary>Measures exact queries against 1,536 static and 512 dynamic grid colliders per dimension.</summary>
[MemoryDiagnoser]
public class BenchmarkCollisionWorld
{
    private struct Count<T> : ICollisionCollector<T>
    {
        public int Hits;

        /// <inheritdoc/>
        public bool OnHit(in T hit)
        {
            Hits++;
            return true;
        }
    }

    private readonly CollisionWorld2D _world2 = new(chunkSize: 16);
    private readonly CollisionWorld3D _world3 = new();
    private readonly ColliderHandle2D[] _moving2 = new ColliderHandle2D[512];
    private readonly ColliderHandle3D[] _moving3 = new ColliderHandle3D[512];
    private readonly Vector2[] _points2 = new Vector2[256];
    private readonly Vector3[] _points3 = new Vector3[256];
    private readonly ColliderShape2D _box2 = ColliderShape2D.CreateBox(default, new Vector2(2));
    private readonly ColliderShape3D _box3 = ColliderShape3D.CreateBox(default, new Vector3(2));
    private int _cursor;

    private static Vector2 Center2(int i) => new(3 * (i % 64), 3 * (i / 64));
    private static Vector3 Center3(int i) => new(3 * (i % 16), 3 * (i / 16 % 16), 3 * (i / 256));
    private Vector2 Next2() => _points2[_cursor++ & 255];
    private Vector3 Next3() => _points3[_cursor++ & 255];

    /// <summary>Builds mixed box and sphere scenes and reproducible query locations.</summary>
    [GlobalSetup]
    public void Setup()
    {
        for (int i = 0; i < 2048; i++)
        {
            var motion = i % 4 == 0 ? CollisionMotionType.Dynamic : CollisionMotionType.Static;
            var shape2 = (i & 1) == 0 ? ColliderShape2D.CreateSphere(Center2(i), 1)
                : ColliderShape2D.CreateBox(Center2(i), new Vector2(2));
            var shape3 = (i & 1) == 0 ? ColliderShape3D.CreateSphere(Center3(i), 1)
                : ColliderShape3D.CreateBox(Center3(i), new Vector3(2));
            var h2 = _world2.Add(new() { Shape = shape2, Motion = motion });
            var h3 = _world3.Add(new() { Shape = shape3, Motion = motion });
            if (motion != CollisionMotionType.Dynamic)
                continue;
            _moving2[i / 4] = h2;
            _moving3[i / 4] = h3;
        }

        _world2.CommitStaticChanges();
        _world3.CommitStaticChanges();
        _world2.RebuildDynamicBulk();
        _world3.RebuildDynamicBulk();
        FastRandom random = new(2718);
        for (int i = 0; i < 256; i++)
        {
            _points2[i] = Center2(random.NextInt(0, 2048)) + random.NextVector2(-1.5f, 1.5f);
            _points3[i] = Center3(random.NextInt(0, 2048)) + random.NextVector3(-1.5f, 1.5f);
        }
    }

    /// <summary>Releases both worlds and their compiled buffers.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _world2.Dispose();
        _world3.Dispose();
    }

    /// <summary>Runs a short allocation-checked timing pass without launching BenchmarkDotNet.</summary>
    public static void RunQuick()
    {
        BenchmarkCollisionWorld suite = new();
        try
        {
            suite.Setup();
            Measure(nameof(Overlap2D), suite.Overlap2D);
            Measure(nameof(Overlap3D), suite.Overlap3D);
            Measure(nameof(Contacts2D), suite.Contacts2D);
            Measure(nameof(Contacts3D), suite.Contacts3D);
            Measure(nameof(Ray2D), suite.Ray2D);
            Measure(nameof(Ray3D), suite.Ray3D);
            Measure(nameof(Sweep2D), suite.Sweep2D);
            Measure(nameof(Sweep3D), suite.Sweep3D);
            Measure(nameof(Nearest2D), suite.Nearest2D);
            Measure(nameof(Nearest3D), suite.Nearest3D);
            Measure(nameof(Manifold2D), suite.Manifold2D);
            Measure(nameof(Manifold3D), suite.Manifold3D);
            Measure(nameof(Update2D), suite.Update2D);
            Measure(nameof(Update3D), suite.Update3D);
        }
        finally
        {
            suite.Cleanup();
        }
    }

    private static void Measure(string name, Func<int> operation)
    {
        const int iterations = 32768;
        for (int i = 0; i < iterations; i++)
            operation();

        Span<double> samples = stackalloc double[5];
        int checksum = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int sample = 0; sample < samples.Length; sample++)
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++)
                checksum += operation();
            samples[sample] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / iterations;
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        samples.Sort();
        Console.WriteLine($"{name,-14} {samples[2],9:F1} ns/op  {bytes} B total  checksum {checksum}");
        if (bytes != 0 || checksum == 0)
            throw new InvalidOperationException($"Unexpected result for {name}.");
    }

    /// <summary>Counts overlapping 2D shapes.</summary>
    [Benchmark]
    public int Overlap2D()
    {
        Count<OverlapHit2D> count = default;
        _world2.Overlap(ColliderShape2D.CreateSphere(Next2(), 1), CollisionQueryFilter.All, ref count);
        return count.Hits;
    }

    /// <summary>Computes all contacts of a 2D box.</summary>
    [Benchmark]
    public int Contacts2D()
    {
        Count<ContactHit2D> count = default;
        _world2.ComputeContacts(ColliderShape2D.CreateBox(Next2(), new Vector2(2)), CollisionQueryFilter.All, ref count);
        return count.Hits;
    }

    /// <summary>Finds the first hit along a 12-unit ray.</summary>
    [Benchmark]
    public int Ray2D() => _world2.TryRayCastClosest(new(Next2(), Vector2.UnitX * 12), 1,
        CollisionQueryFilter.All, out _) ? 1 : 0;

    /// <summary>Finds the first contact of a moving sphere.</summary>
    [Benchmark]
    public int Sweep2D() => _world2.TryShapeCastClosest(ColliderShape2D.CreateSphere(Next2(), 0.25f),
        Vector2.UnitX * 12, 1, CollisionQueryFilter.All, out _) ? 1 : 0;

    /// <summary>Searches both tiers for the nearest point.</summary>
    [Benchmark]
    public int Nearest2D() => _world2.TryClosestPoint(Next2(), 10, CollisionQueryFilter.All, out _) ? 1 : 0;

    /// <summary>Clips a pair of overlapping boxes directly.</summary>
    [Benchmark]
    public int Manifold2D()
    {
        var other = ColliderShape2D.CreateBox(Vector2.UnitX, new Vector2(2));
        return Collision2D.TryComputeManifold(_box2, other, out var manifold) ? manifold.PointCount : 0;
    }

    /// <summary>Moves a dynamic sphere beyond its padding, forcing incremental reinsertion.</summary>
    [Benchmark]
    public int Update2D()
    {
        int i = _cursor++ & 1023;
        int index = i & 511;
        var center = Center2(index * 4) + (i < 512 ? Vector2.UnitY : Vector2.Zero);
        return _world2.UpdateShape(_moving2[index], ColliderShape2D.CreateSphere(center, 1)) ? 1 : 0;
    }

    /// <summary>Counts overlapping 3D shapes.</summary>
    [Benchmark]
    public int Overlap3D()
    {
        Count<OverlapHit3D> count = default;
        _world3.Overlap(ColliderShape3D.CreateSphere(Next3(), 1), CollisionQueryFilter.All, ref count);
        return count.Hits;
    }

    /// <summary>Computes all contacts of a 3D box.</summary>
    [Benchmark]
    public int Contacts3D()
    {
        Count<ContactHit3D> count = default;
        _world3.ComputeContacts(ColliderShape3D.CreateBox(Next3(), new Vector3(2)), CollisionQueryFilter.All, ref count);
        return count.Hits;
    }

    /// <summary>Finds the first hit along a 12-unit ray.</summary>
    [Benchmark]
    public int Ray3D() => _world3.TryRayCastClosest(new(Next3(), Vector3.UnitX * 12), 1,
        CollisionQueryFilter.All, out _) ? 1 : 0;

    /// <summary>Finds the first contact of a moving sphere.</summary>
    [Benchmark]
    public int Sweep3D() => _world3.TryShapeCastClosest(ColliderShape3D.CreateSphere(Next3(), 0.25f),
        Vector3.UnitX * 12, 1, CollisionQueryFilter.All, out _) ? 1 : 0;

    /// <summary>Searches both tiers for the nearest point.</summary>
    [Benchmark]
    public int Nearest3D() => _world3.TryClosestPoint(Next3(), 10, CollisionQueryFilter.All, out _) ? 1 : 0;

    /// <summary>Clips a pair of overlapping boxes directly.</summary>
    [Benchmark]
    public int Manifold3D()
    {
        var other = ColliderShape3D.CreateBox(Vector3.UnitX, new Vector3(2));
        return Collision3D.TryComputeManifold(_box3, other, out var manifold) ? manifold.PointCount : 0;
    }

    /// <summary>Moves a dynamic sphere beyond its padding, forcing incremental reinsertion.</summary>
    [Benchmark]
    public int Update3D()
    {
        int i = _cursor++ & 1023;
        int index = i & 511;
        var center = Center3(index * 4) + (i < 512 ? Vector3.UnitY : Vector3.Zero);
        return _world3.UpdateShape(_moving3[index], ColliderShape3D.CreateSphere(center, 1)) ? 1 : 0;
    }
}
