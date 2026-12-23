using System;

namespace Alco;

/// <summary>Bounds the approach of the rotating core to a separating plane.</summary>
internal static class RigidSweep
{
    /// <summary>Returns a safe advancement interval along the current separating normal.</summary>
    public static double Step(ReadOnlySpan<WideVector> a, ReadOnlySpan<WideVector> b,
        WideVector pivot, WideVector normal, WideVector translation, WideVector axis,
        double angle, double radius, double gap, double remaining)
    {
        double approach = -translation.Dot(normal);
        double closingBound = approach + Math.Abs(angle) * radius;
        if (closingBound <= 0)
            return double.PositiveInfinity;

        double global = gap / closingBound;
        if (radius == 0 || global >= remaining)
            return global;

        // A fixed separating plane is tight at a rotating vertex. For a rotating face
        // use the same plane in A's frame, bounding the target's reverse motion instead.
        double fixedPlane = PlaneStep(a, pivot, normal, axis, angle, approach, radius * angle * angle, gap);
        double distanceSquared = 0;
        for (int i = 0; i < b.Length; i++)
            distanceSquared = Math.Max(distanceSquared, (b[i] - pivot).Squared);

        double length = Math.Sqrt(translation.Squared);
        double reach = Math.Sqrt(distanceSquared) + length * Math.Min(remaining, 1);
        double curvature = reach * angle * angle + 2 * Math.Abs(angle) * length;
        double rotatingPlane = curvature > 0
            ? Math.Min(1, PlaneStep(b, pivot, -normal, axis, -angle, approach, curvature, gap))
            : 0;
        return Math.Max(global, Math.Max(fixedPlane, rotatingPlane));
    }

    private static double PlaneStep(ReadOnlySpan<WideVector> core, WideVector pivot, WideVector normal,
        WideVector axis, double angle, double approach, double curvature, double gap)
    {
        // Each vertex's projected second derivative is bounded by curvature. The first
        // positive root of its quadratic lower envelope remains safe across support changes.
        double minimum = double.PositiveInfinity;
        for (int i = 0; i < core.Length; i++)
            minimum = Math.Min(minimum, normal.Dot(core[i] - pivot));

        double earliest = double.PositiveInfinity;
        for (int i = 0; i < core.Length; i++)
        {
            var r = core[i] - pivot;
            double separation = gap + (normal.Dot(r) - minimum);
            double closing = approach - angle * normal.Dot(axis.Cross(r));
            double root = Math.Sqrt(closing * closing + 2 * curvature * separation);
            double time = closing >= 0 ? 2 * separation / (root + closing) : (root - closing) / curvature;
            earliest = Math.Min(earliest, time);
        }
        return earliest;
    }
}
