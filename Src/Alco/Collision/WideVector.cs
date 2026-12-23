using System;
using System.Numerics;

namespace Alco;

/// <summary>Double-precision intermediates for simplex, segment and ray projections. Planar queries use Z = 0.</summary>
internal readonly struct WideVector(double x, double y, double z)
{
    /// <summary>First component.</summary>
    public readonly double X = x;
    /// <summary>Second component.</summary>
    public readonly double Y = y;
    /// <summary>Third component.</summary>
    public readonly double Z = z;

    /// <summary>Widens a planar point.</summary>
    public static implicit operator WideVector(Vector2 v) => new(v.X, v.Y, 0);
    /// <summary>Widens a spatial point.</summary>
    public static implicit operator WideVector(Vector3 v) => new(v.X, v.Y, v.Z);
    /// <summary>Returns the planar result.</summary>
    public Vector2 XY => new((float)X, (float)Y);
    /// <summary>Returns the spatial result.</summary>
    public Vector3 XYZ => new((float)X, (float)Y, (float)Z);

    /// <summary>Adds two vectors.</summary>
    public static WideVector operator +(WideVector a, WideVector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    /// <summary>Subtracts two vectors.</summary>
    public static WideVector operator -(WideVector a, WideVector b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    /// <summary>Reverses a vector.</summary>
    public static WideVector operator -(WideVector a) => new(-a.X, -a.Y, -a.Z);
    /// <summary>Scales a vector.</summary>
    public static WideVector operator *(WideVector a, double t) => new(a.X * t, a.Y * t, a.Z * t);

    /// <summary>Returns the scalar product.</summary>
    public double Dot(WideVector b) => X * b.X + Y * b.Y + Z * b.Z;
    /// <summary>Returns the cross product.</summary>
    public WideVector Cross(WideVector b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    /// <summary>Squared Euclidean length.</summary>
    public double Squared => Dot(this);
    /// <summary>Returns the unit direction of a nonzero vector.</summary>
    public WideVector Unit => this * (1 / Math.Sqrt(Squared));
}
