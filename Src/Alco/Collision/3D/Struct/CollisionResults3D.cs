using System;
using System.Numerics;

namespace Alco;

/// <summary>A pair of surface points with PointOnB − PointOnA equal to Normal times Depth.</summary>
public readonly struct ContactPoint3D
{
    /// <summary>Surface witness on the query shape.</summary>
    public Vector3 PointOnA { get; init; }
    /// <summary>Surface witness on the target.</summary>
    public Vector3 PointOnB { get; init; }
    /// <summary>Nonnegative penetration along the separating normal.</summary>
    public float Depth { get; init; }
    /// <summary>Stable identifier of the paired geometric features.</summary>
    public uint FeatureId { get; init; }

    /// <summary>Midpoint of the two witnesses.</summary>
    public Vector3 Point => (PointOnA + PointOnB) * 0.5f;
}

/// <summary>Up to 4 contacts sharing a separating normal.</summary>
public readonly struct ContactManifold3D
{
    /// <summary>Unit translation direction for separating A from B.</summary>
    public readonly Vector3 Normal;
    /// <summary>Number of valid contacts.</summary>
    public readonly int PointCount;
    /// <summary>Contact at index 0, when present.</summary>
    public readonly ContactPoint3D Point0;
    /// <summary>Contact at index 1, when present.</summary>
    public readonly ContactPoint3D Point1;
    /// <summary>Contact at index 2, when present.</summary>
    public readonly ContactPoint3D Point2;
    /// <summary>Contact at index 3, when present.</summary>
    public readonly ContactPoint3D Point3;

    /// <summary>Copies the active contacts into fixed storage.</summary>
    public ContactManifold3D(Vector3 normal, ReadOnlySpan<ContactPoint3D> points)
    {
        if (points.Length > 4)
            throw new ArgumentOutOfRangeException(nameof(points));

        Normal = normal;
        PointCount = points.Length;
        Point0 = PointCount > 0 ? points[0] : default;
        Point1 = PointCount > 1 ? points[1] : default;
        Point2 = PointCount > 2 ? points[2] : default;
        Point3 = PointCount > 3 ? points[3] : default;
    }

    /// <summary>Returns an active contact by zero-based index.</summary>
    public ContactPoint3D this[int index] => index switch
    {
        0 when PointCount > 0 => Point0,
        1 when PointCount > 1 => Point1,
        2 when PointCount > 2 => Point2,
        3 when PointCount > 3 => Point3,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    /// <summary>Largest penetration, or zero for an empty manifold.</summary>
    public float MaxDepth => MathF.Max(MathF.Max(Point0.Depth, Point1.Depth), MathF.Max(Point2.Depth, Point3.Depth));

    /// <summary>Mean of the active contact midpoints, or zero when empty.</summary>
    public Vector3 CenterPoint => PointCount == 0 ? default :
        (Point0.Point + Point1.Point + Point2.Point + Point3.Point) / PointCount;
}

/// <summary>Closest boundary point and signed distance from a query point.</summary>
public readonly struct ClosestPointResult3D
{
    /// <summary>Closest surface point.</summary>
    public Vector3 Point { get; init; }
    /// <summary>Outward unit normal.</summary>
    public Vector3 Normal { get; init; }
    /// <summary>Negative inside, positive outside and zero on the boundary.</summary>
    public float SignedDistance { get; init; }

    /// <summary>Whether the query point lies strictly inside.</summary>
    public bool IsInside => SignedDistance < 0;
}

/// <summary>Closest surface witnesses, using a contact pair for overlapping shapes.</summary>
public readonly struct DistanceResult3D
{
    /// <summary>Surface witness on the query shape.</summary>
    public Vector3 PointOnA { get; init; }
    /// <summary>Surface witness on the target.</summary>
    public Vector3 PointOnB { get; init; }
    /// <summary>Unit normal pointing from B toward A.</summary>
    public Vector3 Normal { get; init; }
    /// <summary>Nonnegative gap between the shapes.</summary>
    public float Distance { get; init; }

    /// <summary>Whether the shapes overlap or touch.</summary>
    public bool IsOverlapping => Distance == 0;
}

/// <summary>First contact of a swept shape with its target.</summary>
public readonly struct ShapeCastHit3D
{
    /// <summary>Parameter along the sweep.</summary>
    public float Fraction { get; init; }
    /// <summary>Contact position on the target.</summary>
    public Vector3 Point { get; init; }
    /// <summary>Unit normal pointing from B toward A.</summary>
    public Vector3 Normal { get; init; }
    /// <summary>Whether the shapes already touched or overlapped at the start.</summary>
    public bool StartedOverlapping { get; init; }
}
