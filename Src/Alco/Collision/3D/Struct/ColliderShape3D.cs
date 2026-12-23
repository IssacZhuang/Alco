using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Alco;

/// <summary>Identifies the active 3D shape.</summary>
public enum ShapeType3D : byte
{
    /// <summary>Empty shape.</summary>
    None,
    /// <summary>Sphere primitive.</summary>
    Sphere,
    /// <summary>Box primitive.</summary>
    Box,
    /// <summary>Capsule primitive.</summary>
    Capsule,
}

/// <summary>Inline 3D shape union. Read only the member selected by <see cref="Type"/>.</summary>
[StructLayout(LayoutKind.Explicit)]
public readonly struct ColliderShape3D : IShape3D
{
    /// <summary>Discriminant of the stored primitive.</summary>
    [FieldOffset(0)] public readonly ShapeType3D Type;
    /// <summary>Payload for <see cref="ShapeType3D.Sphere"/>.</summary>
    [FieldOffset(4)] public readonly ShapeSphere3D Sphere;
    /// <summary>Payload for <see cref="ShapeType3D.Box"/>.</summary>
    [FieldOffset(4)] public readonly ShapeBox3D Box;
    /// <summary>Payload for <see cref="ShapeType3D.Capsule"/>.</summary>
    [FieldOffset(4)] public readonly ShapeCapsule3D Capsule;

    private ColliderShape3D(in ShapeSphere3D value) : this()
    {
        Type = ShapeType3D.Sphere;
        Sphere = value;
    }

    /// <summary>Wraps a sphere.</summary>
    public static ColliderShape3D CreateSphere(in ShapeSphere3D value) => new(value);

    /// <summary>Converts a sphere to a tagged shape.</summary>
    public static implicit operator ColliderShape3D(ShapeSphere3D value) => new(value);

    private ColliderShape3D(in ShapeBox3D value) : this()
    {
        Type = ShapeType3D.Box;
        Box = value;
    }

    /// <summary>Wraps a box.</summary>
    public static ColliderShape3D CreateBox(in ShapeBox3D value) => new(value);

    /// <summary>Converts a box to a tagged shape.</summary>
    public static implicit operator ColliderShape3D(ShapeBox3D value) => new(value);

    private ColliderShape3D(in ShapeCapsule3D value) : this()
    {
        Type = ShapeType3D.Capsule;
        Capsule = value;
    }

    /// <summary>Wraps a capsule.</summary>
    public static ColliderShape3D CreateCapsule(in ShapeCapsule3D value) => new(value);

    /// <summary>Converts a capsule to a tagged shape.</summary>
    public static implicit operator ColliderShape3D(ShapeCapsule3D value) => new(value);

    /// <summary>Creates a sphere with the specified center and radius.</summary>
    public static ColliderShape3D CreateSphere(Vector3 center, float radius) => new ShapeSphere3D(center, radius);

    /// <summary>Creates an axis-aligned box from its center and full size.</summary>
    public static ColliderShape3D CreateBox(Vector3 center, Vector3 size) => new ShapeBox3D(center, size);

    /// <summary>Creates an oriented box from its center, full size and rotation.</summary>
    public static ColliderShape3D CreateBox(Vector3 center, Vector3 size, Quaternion rotation) =>
        new ShapeBox3D(center, size, rotation);

    /// <summary>Creates a rounded segment.</summary>
    public static ColliderShape3D CreateCapsule(Vector3 pointA, Vector3 pointB, float radius) =>
        new ShapeCapsule3D(pointA, pointB, radius);

    /// <summary>Returns the enclosing axis-aligned bounds.</summary>
    public BoundingBox3D GetBoundingBox() => Type switch
    {
        ShapeType3D.Sphere => Sphere.GetBoundingBox(),
        ShapeType3D.Box => Box.GetBoundingBox(),
        ShapeType3D.Capsule => Capsule.GetBoundingBox(),
        _ => default
    };

    /// <summary>Applies the parent transform to this shape.</summary>
    public ColliderShape3D Transform(in Transform3D parent) => Type switch
    {
        ShapeType3D.Sphere => Sphere.TransformByParent(parent),
        ShapeType3D.Box => Box.TransformByParent(parent),
        ShapeType3D.Capsule => Capsule.TransformByParent(parent),
        _ => default
    };

    /// <summary>Returns a point maximizing the projection onto the given direction.</summary>
    public Vector3 Support(Vector3 dir)
    {
        switch (Type)
        {
            case ShapeType3D.Box:
                var local = math.rotate(math.inverse(Box.Rotation), dir);
                var e = Box.Extends;
                var corner = new Vector3(local.X < 0 ? -e.X : e.X, local.Y < 0 ? -e.Y : e.Y, local.Z < 0 ? -e.Z : e.Z);
                return Box.Center + math.rotate(Box.Rotation, corner);
            case ShapeType3D.Sphere:
                return Sphere.Center + Unit(dir) * Sphere.Radius;
            case ShapeType3D.Capsule:
                var end = Vector3.Dot(Capsule.PointB - Capsule.PointA, dir) > 0 ? Capsule.PointB : Capsule.PointA;
                return end + Unit(dir) * Capsule.Radius;
            default:
                return default;
        }
    }

    private static Vector3 Unit(Vector3 dir) => dir == default ? Vector3.UnitX : Vector3.Normalize(dir);
}
