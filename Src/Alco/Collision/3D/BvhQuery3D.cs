using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

using Node = Alco.BvhAabb3D.Node;

namespace Alco;

internal interface IBvhMask3D
{
    /// <summary>Returns matching lanes of a single block.</summary>
    uint Mask(in Node node, float limit);
}

internal readonly struct BvhOverlap3D(BoundingBox3D box) : IBvhMask3D
{
    /// <inheritdoc/>
    public uint Mask(in Node node, float limit) => BvhLayout3D.Overlap(node, box);
}

// Subtract the opposite start face directly. This folds Minkowski inflation into
// the origin subtraction and avoids reconstructing the start box from its center.
internal readonly struct BvhQuery3D : IBvhMask3D
{
    private readonly BoundingBox3D _start;
    private readonly Vector3 _inverse;
    private readonly bool _nearest;

    /// <summary>Whether this query measures squared gaps.</summary>
    public bool IsNearest => _nearest;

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

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Mask(in Node node, float limit) =>
        Measure(node.LowerX, node.UpperX, node.LowerY, node.UpperY, node.LowerZ, node.UpperZ, limit, out _);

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

/// <summary>Traverses compiled and live blocks without changing the index.</summary>
internal static unsafe class BvhWalk3D
{
    // Node and Leaf have identical SoA bounds followed by four signed indices.
    // Dynamic leaf indices address the payload table. Compiled ones are payloads.
    /// <summary>Visits all selected lanes, propagating cancellation across blocks.</summary>
    [SkipLocalsInit]
    public static void All<TMask, TVisitor>(Node* nodes, Node* leaves, int root, int depth, int[]? payloads,
        TMask query, float limit, ref TVisitor visitor)
        where TMask : struct, IBvhMask3D
        where TVisitor : IBvhAabb3DLeafVisitor, allows ref struct
    {
        if (root == int.MinValue || limit < 0)
            return;
        Span<int> stack = depth <= 21 ? stackalloc int[64] : stackalloc int[depth * 3 + 1];
        int count = 0;
        int id = root;
        while (true)
        {
            Node* node = id < 0 ? leaves + ~id : nodes + id;
            uint mask = query.Mask(*node, limit);
            if (id >= 0)
            {
                // At most three deferred siblings per level.
                for (int lane = 3; lane >= 0; lane--)
                {
                    if ((mask & (1u << lane)) == 0)
                        continue;
                    int child = node->Children[lane];
                    if (child != int.MinValue)
                        stack[count++] = child;
                }
            }
            else
            {
                while (mask != 0)
                {
                    int item = node->Children[BitOperations.TrailingZeroCount(mask)];
                    mask &= mask - 1;
                    if (item != int.MinValue && !visitor.OnLeaf(payloads == null ? item : payloads[item]))
                        return;
                }
            }
            if (count == 0)
                return;
            id = stack[--count];
        }
    }

    /// <summary>Traverses nearest or time-ordered candidates with a shrinking limit.</summary>
    [SkipLocalsInit]
    public static float Ordered<TVisitor>(Node* nodes, Node* leaves, int root, int depth, int[]? payloads,
        in BvhQuery3D query, float best, ref TVisitor visitor)
        where TVisitor : IBvhBoundVisitor, allows ref struct
    {
        if (root == int.MinValue)
            return best;
        Span<BvhCandidate> stack = depth <= 20 ? stackalloc BvhCandidate[64] : stackalloc BvhCandidate[depth * 3 + 4];
        int count = 1;
        stack[0] = new(root, float.NegativeInfinity);
        while (count > 0 && best != float.NegativeInfinity)
        {
            var item = stack[--count];
            if (item.Bound > best)
                continue;

            int id = item.Index;
            Node* node = id < 0 ? leaves + ~id : nodes + id;
            uint mask = query.Measure(node->LowerX, node->UpperX, node->LowerY, node->UpperY, node->LowerZ, node->UpperZ,
                best, out var bounds);
            if (mask == 0)
                continue;
            // A wide initial distance limit often admits every child. Both layouts
            // pack active lanes first, even when the query limit is infinite.
            int end = mask == 15 && query.IsNearest && node->Children[3] != int.MinValue
                ? BvhCandidate.PushFour(stack, count, node->Children, bounds)
                : BvhCandidate.Push(stack, count, node->Children, bounds, mask);
            if (id >= 0)
                count = end;
            else
                best = BvhCandidate.Visit(stack, count, end, best, ref visitor, payloads);
        }
        return best;
    }
}
