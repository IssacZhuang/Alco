using System;
using System.Numerics;

namespace Alco;

/// <summary>A closed segment expanded by a nonnegative radius.</summary>
public readonly struct ShapeCapsule2D : IShape2D
{
    /// <summary>First end of the central segment.</summary>
    public readonly Vector2 PointA;
    /// <summary>Second end of the central segment.</summary>
    public readonly Vector2 PointB;
    /// <summary>Radius of the rounded surface.</summary>
    public readonly float Radius;

    /// <summary>Creates a capsule. Coincident endpoints form a sphere.</summary>
    public ShapeCapsule2D(Vector2 pointA, Vector2 pointB, float radius)
    {
        if (!(radius >= 0 && float.IsFinite(radius)))
            throw new ArgumentOutOfRangeException(nameof(radius));

        PointA = pointA;
        PointB = pointB;
        Radius = radius;
    }

    /// <summary>Returns the enclosing axis-aligned bounds.</summary>
    public BoundingBox2D GetBoundingBox() =>
        new(Vector2.Min(PointA, PointB) - new Vector2(Radius), Vector2.Max(PointA, PointB) + new Vector2(Radius));

    /// <summary>Transforms both endpoints and scales the radius by the largest absolute scale.</summary>
    public ShapeCapsule2D TransformByParent(Transform2D parent)
    {
        var scale = Vector2.Abs(parent.Scale);
        return new(math.rotate(parent.Rotation, PointA) * parent.Scale + parent.Position,
            math.rotate(parent.Rotation, PointB) * parent.Scale + parent.Position,
            Radius * MathF.Max(scale.X, scale.Y));
    }
}
