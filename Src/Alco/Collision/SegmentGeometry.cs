using System;
using System.Runtime.CompilerServices;

namespace Alco;

/// <summary>Segment projections and rounded ray intersections in two or three dimensions.</summary>
internal static class SegmentGeometry
{
    /// <summary>Clips one closed slab and remembers its entering face.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Slab(double origin, double delta, double min, double max, int axis,
        ref double enter, ref double exit, ref int face)
    {
        if (delta == 0)
        {
            if (origin < min || origin > max)
                exit = double.NegativeInfinity;
            return;
        }
        double near = ((delta > 0 ? min : max) - origin) / delta;
        double far = ((delta > 0 ? max : min) - origin) / delta;
        if (near >= enter)
        {
            enter = near;
            face = axis;
        }
        exit = Math.Min(exit, far);
    }

    /// <summary>Returns the nearest point on a closed segment.</summary>
    public static WideVector Project(WideVector p, WideVector a, WideVector b)
    {
        var d = b - a;
        return d.Squared == 0 ? a : a + d * Math.Clamp(d.Dot(p - a) / d.Squared, 0, 1);
    }

    /// <summary>Finds a closest pair, including endpoint and zero-length cases.</summary>
    public static void Closest(WideVector a, WideVector endA, WideVector b, WideVector endB,
        out WideVector pointA, out WideVector pointB)
    {
        var u = endA - a;
        var v = endB - b;
        var w = b - a;
        var cross = u.Cross(v);
        double t = 0;
        if (cross.Squared > 0)
            t = Math.Clamp(w.Cross(v).Dot(cross) / cross.Squared, 0, 1);

        pointB = Project(a + u * t, b, endB);
        pointA = Project(pointB, a, endA);
    }

    /// <summary>Clips a segment parameter range to the slab [min, max].</summary>
    public static bool Clip(double start, double delta, double min, double max, ref double lo, ref double hi)
    {
        if (delta == 0)
            return start >= min && start <= max;

        double t0 = (min - start) / delta;
        double t1 = (max - start) / delta;
        lo = Math.Max(lo, Math.Min(t0, t1));
        hi = Math.Min(hi, Math.Max(t0, t1));
        return lo <= hi;
    }

    /// <summary>Returns the common projected interval of distinct parallel segments on the first segment.</summary>
    public static bool TryParallelInterval(WideVector a, WideVector endA, WideVector b, WideVector endB,
        out WideVector first, out WideVector last)
    {
        first = last = default;
        var u = endA - a;
        var v = endB - b;
        if (u.Squared == 0 || v.Squared == 0 || u.Cross(v).Squared > 1e-12 * u.Squared * v.Squared)
            return false;

        double p = (b - a).Dot(u);
        double q = (endB - a).Dot(u);
        double lo = Math.Max(0, Math.Min(p, q) / u.Squared);
        double hi = Math.Min(1, Math.Max(p, q) / u.Squared);
        if (hi <= lo)
            return false;

        first = a + u * lo;
        last = a + u * hi;
        return true;
    }

    /// <summary>Finds the earliest entry on the cylindrical side or either round end.</summary>
    public static bool TryRayCapsule(WideVector origin, WideVector delta, WideVector a, WideVector b,
        double radius, double maxT, out double time, out WideVector normal)
    {
        // A valid entering point on the finite cylinder is already on the convex hull.
        if (TryRayCylinder(origin, delta, a, b, radius, maxT, out time, out normal))
            return true;

        bool found = TryRaySphere(origin - a, delta, radius, maxT, out time, out normal);
        if ((b - a).Squared == 0 ||
            !TryRaySphere(origin - b, delta, radius, found ? time : maxT, out double t, out var n))
            return found;

        time = t;
        normal = n;
        return true;
    }

    /// <summary>Intersects the side surface between two end planes.</summary>
    public static bool TryRayCylinder(WideVector origin, WideVector delta, WideVector a, WideVector b,
        double radius, double maxT, out double time, out WideVector normal)
    {
        var axis = b - a;
        if (axis.Squared == 0)
        {
            time = 0;
            normal = default;
            return false;
        }

        double along = (origin - a).Dot(axis) / axis.Squared;
        double slope = delta.Dot(axis) / axis.Squared;
        return TryRaySphere(origin - a - axis * along, delta - axis * slope, radius, maxT, out time, out normal)
            && along + time * slope is >= 0 and <= 1;
    }

    /// <summary>Intersects a centered sphere by projecting onto the line before measuring the half chord.</summary>
    public static bool TryRaySphere(WideVector relative, WideVector delta, double radius, double maxT,
        out double time, out WideVector normal)
    {
        normal = default;
        time = 0;
        double lengthSquared = delta.Squared;
        double projection = -relative.Dot(delta);
        if (lengthSquared == 0 || projection < 0 || relative.Squared < radius * radius)
            return false;

        double mid = projection / lengthSquared;
        var closest = relative + delta * mid;
        double chordSquared = radius * radius - closest.Squared;
        if (chordSquared < 0)
            return false;

        double half = Math.Sqrt(chordSquared / lengthSquared);
        time = Math.Max(0, mid - half);
        if (time > maxT)
            return false;

        normal = radius > 0 ? (closest - delta * half).Unit : -delta.Unit;
        return true;
    }
}
