using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Alco;

/// <summary>Visits candidates in a branch-and-bound query.</summary>
public interface IBvhBoundVisitor
{
    /// <summary>Returns a tighter upper bound, or negative infinity to stop.</summary>
    float OnLeaf(int payload, float lowerBound, float currentBest);
}

/// <summary>Visits squared AABB distances in 2D.</summary>
public interface IBvhAabb2DNearestVisitor : IBvhBoundVisitor;

/// <summary>Visits squared AABB distances in 3D.</summary>
public interface IBvhAabb3DNearestVisitor : IBvhBoundVisitor;

/// <summary>Receives overlapping leaf payloads.</summary>
public interface IBvhPairVisitor
{
    /// <summary>Returns false to stop pair generation.</summary>
    bool OnPair(int payloadA, int payloadB);
}

internal readonly record struct BvhCandidate(int Index, float Bound)
{
    // Descending order puts the nearest lane on top of the traversal stack.
    /// <summary>Appends up to four nonempty lanes in stack order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe int Push(Span<BvhCandidate> stack, int count, int* indices, Vector128<float> bounds, uint mask,
        int sortedPrefix = 0)
    {
        int start = count - sortedPrefix;
        while (mask != 0)
        {
            int lane = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int index = indices[lane];
            if (index == int.MinValue)
                continue;

            float bound = bounds[lane];
            int j = count++;
            while (j > start && stack[j - 1].Bound < bound)
            {
                stack[j] = stack[j - 1];
                j--;
            }
            stack[j] = new(index, bound);
        }
        return count;
    }

    /// <summary>Visits a sorted leaf block and tightens the bound between lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Visit<TVisitor>(scoped ReadOnlySpan<BvhCandidate> stack, int start, int end, float best, ref TVisitor visitor)
        where TVisitor : IBvhBoundVisitor, allows ref struct
    {
        while (end > start)
        {
            var item = stack[--end];
            if (item.Bound > best)
                break;
            best = MathF.Min(best, visitor.OnLeaf(item.Index, item.Bound, best));
        }
        return best;
    }
}

internal static class BvhSlab
{
    /// <summary>Clips four intervals, treating parallel axes as closed containment tests.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Clip(Vector128<float> lower, Vector128<float> upper, float inverse,
        ref Vector128<float> enter, ref Vector128<float> exit)
    {
        if (inverse == 0)
        {
            var valid = Vector128.LessThanOrEqual(lower, Vector128<float>.Zero) &
                        Vector128.GreaterThanOrEqual(upper, Vector128<float>.Zero);
            exit = Vector128.ConditionalSelect(valid, exit, Vector128.Create(-1f));
            return;
        }

        enter = Vector128.Max(enter, (inverse > 0 ? lower : upper) * inverse);
        exit = Vector128.Min(exit, (inverse > 0 ? upper : lower) * inverse);
    }

    /// <summary>Clips a single axis of a binary node or uncompiled entry.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Clip(float lower, float upper, float inverse, ref float enter, ref float exit)
    {
        if (inverse == 0)
            return lower <= 0 && upper >= 0;

        enter = MathF.Max(enter, (inverse > 0 ? lower : upper) * inverse);
        exit = MathF.Min(exit, (inverse > 0 ? upper : lower) * inverse);
        return exit >= MathF.Max(enter, 0);
    }
}

internal struct ClosestBoxVisitor : IBvhAabb2DRayClosestVisitor, IBvhAabb3DRayClosestVisitor
{
    public bool Found;
    public int Payload;
    public float Entry;

    /// <inheritdoc/>
    public float OnLeaf(int payload, float entry, float best)
    {
        if (Found && entry >= best)
            return best;
        Found = true;
        Payload = payload;
        return Entry = entry;
    }
}

internal struct AnyBoxVisitor : IBvhAabb2DLeafVisitor, IBvhAabb3DLeafVisitor
{
    public bool Found;

    /// <inheritdoc/>
    public bool OnLeaf(int payload)
    {
        Found = true;
        return false;
    }
}
