using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Alco;

// Subtract the opposite start face directly. This folds Minkowski inflation into
// the origin subtraction and avoids reconstructing the start box from its center.
internal readonly struct BvhQuery2D
{
    private readonly BoundingBox2D _start;
    private readonly Vector2 _inverse;
    private readonly bool _nearest;

    /// <summary>Creates a squared-distance query.</summary>
    public BvhQuery2D(in BoundingBox2D query)
    {
        _start = query;
        _nearest = true;
    }

    /// <summary>Creates a slab query for a ray or translating box.</summary>
    public BvhQuery2D(in BoundingBox2D start, Vector2 displacement)
    {
        _start = start;
        _inverse = new(Inverse(displacement.X), Inverse(displacement.Y));
    }

    private static float Inverse(float d) => d == 0 ? 0 : Math.Clamp(1 / d, -float.MaxValue, float.MaxValue);

    /// <summary>Tests one scalar box and returns its lower bound.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryMeasure(in BoundingBox2D box, float best, out float bound)
    {
        var lower = box.Min - _start.Max;
        var upper = box.Max - _start.Min;
        if (_nearest)
        {
            bound = Vector2.Max(Vector2.Zero, Vector2.Max(lower, -upper)).LengthSquared();
            return bound <= best;
        }

        bound = -float.MaxValue;
        float exit = float.MaxValue;
        return BvhSlab.Clip(lower.X, upper.X, _inverse.X, ref bound, ref exit) &&
               BvhSlab.Clip(lower.Y, upper.Y, _inverse.Y, ref bound, ref exit) &&
               bound <= best;
    }

    /// <summary>Computes a SIMD mask and lower bounds for one node or leaf.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Measure(Vector128<float> lowerX, Vector128<float> upperX,
        Vector128<float> lowerY, Vector128<float> upperY,
        float best, out Vector128<float> bounds)
    {
        lowerX -= Vector128.Create(_start.Max.X);
        upperX -= Vector128.Create(_start.Min.X);
        lowerY -= Vector128.Create(_start.Max.Y);
        upperY -= Vector128.Create(_start.Min.Y);
        var zero = Vector128<float>.Zero;
        var limit = Vector128.Create(best);
        if (_nearest)
        {
            var x = Vector128.Max(zero, Vector128.Max(lowerX, -upperX));
            var y = Vector128.Max(zero, Vector128.Max(lowerY, -upperY));
            bounds = x * x + y * y;
            return Vector128.LessThanOrEqual(bounds, limit).ExtractMostSignificantBits();
        }

        bounds = Vector128.Create(-float.MaxValue);
        var exit = Vector128.Create(float.MaxValue);
        BvhSlab.Clip(lowerX, upperX, _inverse.X, ref bounds, ref exit);
        BvhSlab.Clip(lowerY, upperY, _inverse.Y, ref bounds, ref exit);
        var valid = Vector128.LessThanOrEqual(Vector128.Max(bounds, zero), exit);
        return (valid & Vector128.LessThanOrEqual(bounds, limit)).ExtractMostSignificantBits();
    }
}

internal ref struct AllBoxes2D<TVisitor>(TVisitor visitor) : IBvhAabb2DRayClosestVisitor
    where TVisitor : IBvhAabb2DLeafVisitor, allows ref struct
{
    public TVisitor Visitor = visitor;

    /// <inheritdoc/>
    public float OnLeaf(int payload, float entry, float best) =>
        Visitor.OnLeaf(payload) ? best : float.NegativeInfinity;
}
