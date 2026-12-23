using System;
using System.Numerics;

namespace Alco;

/// <summary>A closed segment expanded by a nonnegative radius.</summary>
public readonly struct ShapeCapsule3D : IShape3D
{
    /// <summary>First end of the central segment.</summary>
    public readonly Vector3 PointA;
    /// <summary>Second end of the central segment.</summary>
    public readonly Vector3 PointB;
    /// <summary>Radius of the rounded surface.</summary>
    public readonly float Radius;

    /// <summary>Creates a capsule. Coincident endpoints form a sphere.</summary>
    public ShapeCapsule3D(Vector3 pointA, Vector3 pointB, float radius)
    {
        if (!(radius >= 0 && float.IsFinite(radius)))
            throw new ArgumentOutOfRangeException(nameof(radius));

        PointA = pointA;
        PointB = pointB;
        Radius = radius;
    }

    /// <summary>Returns the enclosing axis-aligned bounds.</summary>
    public BoundingBox3D GetBoundingBox() =>
        new(Vector3.Min(PointA, PointB) - new Vector3(Radius), Vector3.Max(PointA, PointB) + new Vector3(Radius));

    /// <summary>Transforms both endpoints and scales the radius by the largest absolute scale.</summary>
    public ShapeCapsule3D TransformByParent(Transform3D parent)
    {
        var scale = Vector3.Abs(parent.Scale);
        return new(math.rotate(parent.Rotation, PointA) * parent.Scale + parent.Position,
            math.rotate(parent.Rotation, PointB) * parent.Scale + parent.Position,
            Radius * MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z)));
    }
}
