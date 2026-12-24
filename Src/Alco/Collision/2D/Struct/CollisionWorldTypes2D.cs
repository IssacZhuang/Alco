using System.Numerics;

namespace Alco;

/// <summary>Identifies a world collider or an unregistered grid cell for contact tracking.</summary>
public readonly record struct ColliderHandle2D(int Index, int Generation)
{
    /// <summary>Gets whether the two integers store signed cell coordinates instead of a world slot.</summary>
    public bool IsCell { get; private init; }

    /// <summary>Creates a contact key for a grid cell, disjoint from every world handle.</summary>
    public static ColliderHandle2D FromCell(int x, int y) => new(x, y) { IsCell = true };

    /// <summary>Indicates a world handle. Use the owning world to check liveness.</summary>
    public bool IsValid => !IsCell && Index >= 0 && Generation > 0;

    /// <summary>Represents no collider.</summary>
    public static ColliderHandle2D Invalid => default;
}

/// <summary>Describes one world-space collider and its optional owner.</summary>
public readonly record struct ColliderDesc2D
{
    /// <summary>Creates an enabled static descriptor with default filtering.</summary>
    public ColliderDesc2D() { }

    /// <summary>World-space geometry.</summary>
    public ColliderShape2D Shape { get; init; }

    /// <summary>Pair and query membership.</summary>
    public CollisionFilter Filter { get; init; } = CollisionFilter.Default;

    /// <summary>Storage tier.</summary>
    public CollisionMotionType Motion { get; init; }

    /// <summary>Optional fixed owner chunk for static geometry spanning multiple chunks.</summary>
    public int2? StaticChunk { get; init; }

    /// <summary>Optional owner returned by queries.</summary>
    public object? Target { get; init; }

    /// <summary>Owner-defined subshape identifier.</summary>
    public int SubShapeIndex { get; init; }

    /// <summary>Whether the collider participates in queries and pairs.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>Applies a caller-defined predicate before exact geometry tests.</summary>
public interface ICollisionFilter2D
{
    /// <summary>Returns true to test the candidate.</summary>
    bool ShouldCollide(ColliderHandle2D handle, object? target, int subShapeIndex);
}

/// <summary>Accepts all candidates passing the query mask.</summary>
public readonly struct AllPassCollisionFilter2D : ICollisionFilter2D
{
    /// <inheritdoc/>
    public bool ShouldCollide(ColliderHandle2D handle, object? target, int subShapeIndex) => true;
}

/// <summary>Identifies an overlapping collider.</summary>
public readonly record struct OverlapHit2D(ColliderHandle2D Handle, object? Target, int SubShapeIndex);

/// <summary>Identifies a touching collider and its contact manifold.</summary>
public readonly record struct ContactHit2D(ColliderHandle2D Handle, object? Target, int SubShapeIndex,
    ContactManifold2D Manifold);

/// <summary>Identifies the target and first contact of a shape cast.</summary>
public readonly record struct ShapeCastHitInfo2D(ColliderHandle2D Handle, object? Target, int SubShapeIndex,
    ShapeCastHit2D Hit);

/// <summary>Identifies the target and first intersection of a ray.</summary>
public readonly record struct RayCastHitInfo2D(ColliderHandle2D Handle, object? Target, int SubShapeIndex,
    RaycastHit2D Hit);

/// <summary>Returns surface witnesses and the nonnegative gap to the target.</summary>
public readonly record struct ClosestPointHit2D(ColliderHandle2D Handle, object? Target, int SubShapeIndex,
    Vector2 PointOnSelf, Vector2 PointOnTarget, Vector2 Normal, float Distance)
{
    /// <summary>Whether the query touches or overlaps the target.</summary>
    public bool IsOverlapping => Distance == 0;
}

/// <summary>Two colliders with intersecting bounds. A is always dynamic.</summary>
public readonly record struct ColliderPair2D(ColliderHandle2D A, ColliderHandle2D B);

/// <summary>An exact contact with the normal pointing from B toward dynamic collider A.</summary>
public readonly record struct ContactPair2D(ColliderHandle2D A, ColliderHandle2D B, ContactManifold2D Manifold);
