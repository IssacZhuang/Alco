using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Alco;

/// <summary>Identifies the active 2D shape.</summary>
public enum ShapeType2D : byte
{
    /// <summary>Empty shape.</summary>
    None,
    /// <summary>Sphere primitive.</summary>
    Sphere,
    /// <summary>Box primitive.</summary>
    Box,
    /// <summary>Capsule primitive.</summary>
    Capsule,
    /// <summary>Convex polygon primitive.</summary>
    ConvexPolygon,
}

/// <summary>Inline 2D shape union. Read only the member selected by <see cref="Type"/>.</summary>
[StructLayout(LayoutKind.Explicit)]
public readonly struct ColliderShape2D : IShape2D
{
    /// <summary>Discriminant of the stored primitive.</summary>
    [FieldOffset(0)] public readonly ShapeType2D Type;
    /// <summary>Payload for <see cref="ShapeType2D.Sphere"/>.</summary>
    [FieldOffset(4)] public readonly ShapeSphere2D Sphere;
    /// <summary>Payload for <see cref="ShapeType2D.Box"/>.</summary>
    [FieldOffset(4)] public readonly ShapeBox2D Box;
    /// <summary>Payload for <see cref="ShapeType2D.Capsule"/>.</summary>
    [FieldOffset(4)] public readonly ShapeCapsule2D Capsule;
    /// <summary>Payload for <see cref="ShapeType2D.ConvexPolygon"/>.</summary>
    [FieldOffset(4)] public readonly ShapeConvexPolygon2D ConvexPolygon;

    private ColliderShape2D(in ShapeSphere2D value) : this()
    {
        Type = ShapeType2D.Sphere;
        Sphere = value;
    }

    /// <summary>Wraps a sphere.</summary>
    public static ColliderShape2D CreateSphere(in ShapeSphere2D value) => new(value);

    /// <summary>Converts a sphere to a tagged shape.</summary>
    public static implicit operator ColliderShape2D(ShapeSphere2D value) => new(value);

    private ColliderShape2D(in ShapeBox2D value) : this()
    {
        Type = ShapeType2D.Box;
        Box = value;
    }

    /// <summary>Wraps a box.</summary>
    public static ColliderShape2D CreateBox(in ShapeBox2D value) => new(value);

    /// <summary>Converts a box to a tagged shape.</summary>
    public static implicit operator ColliderShape2D(ShapeBox2D value) => new(value);

    private ColliderShape2D(in ShapeCapsule2D value) : this()
    {
        Type = ShapeType2D.Capsule;
        Capsule = value;
    }

    /// <summary>Wraps a capsule.</summary>
    public static ColliderShape2D CreateCapsule(in ShapeCapsule2D value) => new(value);

    /// <summary>Converts a capsule to a tagged shape.</summary>
    public static implicit operator ColliderShape2D(ShapeCapsule2D value) => new(value);

    private ColliderShape2D(in ShapeConvexPolygon2D value) : this()
    {
        if (value.Count < 3)
            return;
        Type = ShapeType2D.ConvexPolygon;
        ConvexPolygon = value;
    }

    /// <summary>Wraps a convex polygon, or returns <see cref="ShapeType2D.None"/> when uninitialized.</summary>
    public static ColliderShape2D CreateConvexPolygon(in ShapeConvexPolygon2D value) => new(value);

    /// <summary>Converts a convex polygon to a tagged shape, yielding <see cref="ShapeType2D.None"/> when uninitialized.</summary>
    public static implicit operator ColliderShape2D(ShapeConvexPolygon2D value) => new(value);

    /// <summary>Creates a sphere with the specified center and radius.</summary>
    public static ColliderShape2D CreateSphere(Vector2 center, float radius) => new ShapeSphere2D(center, radius);

    /// <summary>Creates an axis-aligned box from its center and full size.</summary>
    public static ColliderShape2D CreateBox(Vector2 center, Vector2 size) => new ShapeBox2D(center, size);

    /// <summary>Creates an oriented box from its center, full size and rotation.</summary>
    public static ColliderShape2D CreateBox(Vector2 center, Vector2 size, Rotation2D rotation) =>
        new ShapeBox2D(center, size, rotation);

    /// <summary>Creates a rounded segment.</summary>
    public static ColliderShape2D CreateCapsule(Vector2 pointA, Vector2 pointB, float radius) =>
        new ShapeCapsule2D(pointA, pointB, radius);

    /// <summary>Creates a convex polygon from vertices in boundary order.</summary>
    public static ColliderShape2D CreateConvexPolygon(ReadOnlySpan<Vector2> vertices) =>
        new ShapeConvexPolygon2D(vertices);

    /// <summary>Returns the enclosing axis-aligned bounds.</summary>
    public BoundingBox2D GetBoundingBox() => Type switch
    {
        ShapeType2D.Sphere => Sphere.GetBoundingBox(),
        ShapeType2D.Box => Box.GetBoundingBox(),
        ShapeType2D.Capsule => Capsule.GetBoundingBox(),
        ShapeType2D.ConvexPolygon => ConvexPolygon.GetBoundingBox(),
        _ => default
    };

    /// <summary>Applies the parent transform to this shape.</summary>
    public ColliderShape2D Transform(in Transform2D parent) => Type switch
    {
        ShapeType2D.Sphere => Sphere.TransformByParent(parent),
        ShapeType2D.Box => Box.TransformByParent(parent),
        ShapeType2D.Capsule => Capsule.TransformByParent(parent),
        ShapeType2D.ConvexPolygon => ConvexPolygon.TransformByParent(parent),
        _ => default
    };

    /// <summary>Returns a point maximizing the projection onto the given direction.</summary>
    public Vector2 Support(Vector2 dir)
    {
        switch (Type)
        {
            case ShapeType2D.Box:
                var local = math.rotate(math.inverse(Box.Rotation), dir);
                var e = Box.Extends;
                var corner = new Vector2(local.X < 0 ? -e.X : e.X, local.Y < 0 ? -e.Y : e.Y);
                return Box.Center + math.rotate(Box.Rotation, corner);
            case ShapeType2D.Sphere:
                return Sphere.Center + Unit(dir) * Sphere.Radius;
            case ShapeType2D.Capsule:
                var end = Vector2.Dot(Capsule.PointB - Capsule.PointA, dir) > 0 ? Capsule.PointB : Capsule.PointA;
                return end + Unit(dir) * Capsule.Radius;
            case ShapeType2D.ConvexPolygon:
                return ConvexPolygon.Support(dir);
            default:
                return default;
        }
    }

    private static Vector2 Unit(Vector2 dir) => dir == default ? Vector2.UnitX : Vector2.Normalize(dir);
}
