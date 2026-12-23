using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Alco;

// Subtract the opposite start face directly. This folds Minkowski inflation into
// the origin subtraction and avoids reconstructing the start box from its center.
internal readonly struct BvhQuery3D
{
    private readonly BoundingBox3D _start;
    private readonly Vector3 _inverse;
    private readonly bool _nearest;

    /// <summary>Creates a squared-distance query.</summary>
    public BvhQuery3D(in BoundingBox3D query)
    {
        _start = query;
        _nearest = true;
    }

    /// <summary>Creates a slab query for a ray or translating box.</summary>
    public BvhQuery3D(in BoundingBox3D start, Vector3 displacement)
    {
        _start = start;
        _inverse = new(Inverse(displacement.X), Inverse(displacement.Y), Inverse(displacement.Z));
    }

    private static float Inverse(float d) => d == 0 ? 0 : Math.Clamp(1 / d, -float.MaxValue, float.MaxValue);

    /// <summary>Tests one scalar box and returns its lower bound.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryMeasure(in BoundingBox3D box, float best, out float bound)
    {
        var lower = box.Min - _start.Max;
        var upper = box.Max - _start.Min;
        if (_nearest)
        {
            bound = Vector3.Max(Vector3.Zero, Vector3.Max(lower, -upper)).LengthSquared();
            return bound <= best;
        }

        bound = -float.MaxValue;
        float exit = float.MaxValue;
        return BvhSlab.Clip(lower.X, upper.X, _inverse.X, ref bound, ref exit) &&
               BvhSlab.Clip(lower.Y, upper.Y, _inverse.Y, ref bound, ref exit) &&
               BvhSlab.Clip(lower.Z, upper.Z, _inverse.Z, ref bound, ref exit) &&
               bound <= best;
    }

    /// <summary>Computes a SIMD mask and lower bounds for one node or leaf.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Measure(Vector128<float> lowerX, Vector128<float> upperX,
        Vector128<float> lowerY, Vector128<float> upperY,
        Vector128<float> lowerZ, Vector128<float> upperZ,
        float best, out Vector128<float> bounds)
    {
        lowerX -= Vector128.Create(_start.Max.X);
        upperX -= Vector128.Create(_start.Min.X);
        lowerY -= Vector128.Create(_start.Max.Y);
        upperY -= Vector128.Create(_start.Min.Y);
        lowerZ -= Vector128.Create(_start.Max.Z);
        upperZ -= Vector128.Create(_start.Min.Z);
        var zero = Vector128<float>.Zero;
        var limit = Vector128.Create(best);
        if (_nearest)
        {
            var x = Vector128.Max(zero, Vector128.Max(lowerX, -upperX));
            var y = Vector128.Max(zero, Vector128.Max(lowerY, -upperY));
            var z = Vector128.Max(zero, Vector128.Max(lowerZ, -upperZ));
            bounds = x * x + y * y + z * z;
            return Vector128.LessThanOrEqual(bounds, limit).ExtractMostSignificantBits();
        }

        bounds = Vector128.Create(-float.MaxValue);
        var exit = Vector128.Create(float.MaxValue);
        BvhSlab.Clip(lowerX, upperX, _inverse.X, ref bounds, ref exit);
        BvhSlab.Clip(lowerY, upperY, _inverse.Y, ref bounds, ref exit);
        BvhSlab.Clip(lowerZ, upperZ, _inverse.Z, ref bounds, ref exit);
        var valid = Vector128.LessThanOrEqual(Vector128.Max(bounds, zero), exit);
        return (valid & Vector128.LessThanOrEqual(bounds, limit)).ExtractMostSignificantBits();
    }
}

internal ref struct AllBoxes3D<TVisitor>(TVisitor visitor) : IBvhAabb3DRayClosestVisitor
    where TVisitor : IBvhAabb3DLeafVisitor, allows ref struct
{
    public TVisitor Visitor = visitor;

    /// <inheritdoc/>
    public float OnLeaf(int payload, float entry, float best) =>
        Visitor.OnLeaf(payload) ? best : float.NegativeInfinity;
}
