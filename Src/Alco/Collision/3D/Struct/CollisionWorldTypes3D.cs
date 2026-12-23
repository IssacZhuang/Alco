using System.Numerics;

namespace Alco;

/// <summary>Identifies a collider slot and its generation within one world.</summary>
public readonly record struct ColliderHandle3D(int Index, int Generation)
{
    /// <summary>Indicates a nonempty handle. Use the owning world to check liveness.</summary>
    public bool IsValid => Index >= 0 && Generation > 0;

    /// <summary>Represents no collider.</summary>
    public static ColliderHandle3D Invalid => default;
}

/// <summary>Describes one world-space collider and its optional owner.</summary>
public readonly record struct ColliderDesc3D
{
    /// <summary>Creates an enabled static descriptor with default filtering.</summary>
    public ColliderDesc3D() { }

    /// <summary>World-space geometry.</summary>
    public ColliderShape3D Shape { get; init; }

    /// <summary>Pair and query membership.</summary>
    public CollisionFilter Filter { get; init; } = CollisionFilter.Default;

    /// <summary>Storage tier.</summary>
    public CollisionMotionType Motion { get; init; }

    /// <summary>Optional owner returned by queries.</summary>
    public object? Target { get; init; }

    /// <summary>Owner-defined subshape identifier.</summary>
    public int SubShapeIndex { get; init; }

    /// <summary>Whether the collider participates in queries and pairs.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>Applies a caller-defined predicate before exact geometry tests.</summary>
public interface ICollisionFilter3D
{
    /// <summary>Returns true to test the candidate.</summary>
    bool ShouldCollide(ColliderHandle3D handle, object? target, int subShapeIndex);
}

/// <summary>Accepts all candidates passing the query mask.</summary>
public readonly struct AllPassCollisionFilter3D : ICollisionFilter3D
{
    /// <inheritdoc/>
    public bool ShouldCollide(ColliderHandle3D handle, object? target, int subShapeIndex) => true;
}

/// <summary>Identifies an overlapping collider.</summary>
public readonly record struct OverlapHit3D(ColliderHandle3D Handle, object? Target, int SubShapeIndex);

/// <summary>Identifies a touching collider and its contact manifold.</summary>
public readonly record struct ContactHit3D(ColliderHandle3D Handle, object? Target, int SubShapeIndex,
    ContactManifold3D Manifold);

/// <summary>Identifies the target and first contact of a shape cast.</summary>
public readonly record struct ShapeCastHitInfo3D(ColliderHandle3D Handle, object? Target, int SubShapeIndex,
    ShapeCastHit3D Hit);

/// <summary>Identifies the target and first intersection of a ray.</summary>
public readonly record struct RayCastHitInfo3D(ColliderHandle3D Handle, object? Target, int SubShapeIndex,
    RaycastHit3D Hit);

/// <summary>Returns surface witnesses and the nonnegative gap to the target.</summary>
public readonly record struct ClosestPointHit3D(ColliderHandle3D Handle, object? Target, int SubShapeIndex,
    Vector3 PointOnSelf, Vector3 PointOnTarget, Vector3 Normal, float Distance)
{
    /// <summary>Whether the query touches or overlaps the target.</summary>
    public bool IsOverlapping => Distance == 0;
}

/// <summary>Two colliders with intersecting bounds. A is always dynamic.</summary>
public readonly record struct ColliderPair3D(ColliderHandle3D A, ColliderHandle3D B);

/// <summary>An exact contact with the normal pointing from B toward dynamic collider A.</summary>
public readonly record struct ContactPair3D(ColliderHandle3D A, ColliderHandle3D B, ContactManifold3D Manifold);
