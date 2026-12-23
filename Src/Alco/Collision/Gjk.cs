using System;

namespace Alco;

/// <summary>Support mapping queries on convex vertex sets with optional spherical margins.</summary>
internal static class Gjk
{
    private const double Tolerance = 1e-10;

    private readonly struct Vertex(WideVector a, WideVector b)
    {
        /// <summary>Witness on A before translation.</summary>
        public readonly WideVector A = a;
        /// <summary>Witness on B.</summary>
        public readonly WideVector B = b;
        /// <summary>Minkowski difference before translation.</summary>
        public readonly WideVector Difference = a - b;
    }

    private static WideVector Support(ReadOnlySpan<WideVector> points, WideVector dir)
    {
        var best = points[0];
        for (int i = 1; i < points.Length; i++)
        {
            if (dir.Dot(points[i] - best) > 0)
                best = points[i];
        }
        return best;
    }

    /// <summary>Computes closest witnesses on the unrounded cores.</summary>
    public static void Distance(ReadOnlySpan<WideVector> a, ReadOnlySpan<WideVector> b,
        out WideVector pointA, out WideVector pointB)
    {
        Query(a, b, default, 0, 0, false, out pointA, out pointB, out _, out _);
    }

    /// <summary>Advances a ray against the supporting planes of the rounded Minkowski difference.</summary>
    public static bool TryCast(ReadOnlySpan<WideVector> a, ReadOnlySpan<WideVector> b,
        WideVector displacement, double radius, double maxT, out WideVector pointB, out WideVector normal, out double time)
    {
        return Query(a, b, displacement, radius, maxT, true, out _, out pointB, out normal, out time);
    }

    // Van den Bergen's sub-simplex raycast. Keep the witnesses in the original frame so each
    // advancement translates the entire simplex without accumulating round-off. A spherical
    // margin shifts each support plane equally and leaves the core support features unchanged.
    private static bool Query(ReadOnlySpan<WideVector> a, ReadOnlySpan<WideVector> b,
        WideVector displacement, double radius, double maxT, bool cast, out WideVector pointA,
        out WideVector pointB, out WideVector normal, out double time)
    {
        Span<Vertex> simplex = stackalloc Vertex[4];
        int count = 1;
        simplex[0] = new(a[0], b[0]);
        pointA = a[0];
        pointB = b[0];
        time = 0;
        normal = cast && displacement.Squared > 0 ? -displacement.Unit : default;
        WideVector offset = default;

        for (int iteration = 0; iteration < 64; iteration++)
        {
            var v = ClosestVector(simplex[..count], offset);
            double distance = Math.Sqrt(v.Squared);
            if (distance <= radius + Tolerance)
            {
                if (radius > 0 && distance > Tolerance)
                    normal = v.Unit;
                return true;
            }

            var axis = v * (1 / distance);
            var next = new Vertex(Support(a, -axis), Support(b, axis));
            double lower = axis.Dot(next.Difference + offset);
            if (cast && lower > radius)
            {
                double closing = -axis.Dot(displacement);
                if (closing <= 0)
                    return false;

                time += (lower - radius) / closing;
                if (time > maxT + 1e-14)
                    return false;

                time = Math.Min(time, maxT);
                offset = displacement * time;
                normal = axis;
            }
            else if (distance - lower <= Tolerance * Math.Max(1, distance))
            {
                return !cast || distance <= radius + Tolerance;
            }

            bool duplicate = false;
            for (int i = 0; i < count; i++)
                duplicate |= (next.Difference - simplex[i].Difference).Squared == 0;
            if (!duplicate)
                simplex[count++] = next;

            count = Reduce(simplex[..count], offset, out pointA, out pointB);
            if (count == 4)
                return true;
        }
        return false;
    }

    // Subtracting the two interpolated witnesses near contact can destroy the direction
    // of the last few bits of separation. Project directly onto the active affine hull.
    private static WideVector ClosestVector(ReadOnlySpan<Vertex> simplex, WideVector offset)
    {
        var p = simplex[0].Difference + offset;
        if (simplex.Length == 1)
            return p;

        var edge = simplex[1].Difference - simplex[0].Difference;
        if (simplex.Length == 2)
            return edge.Cross(p.Cross(edge)) * (1 / edge.Squared);

        var normal = edge.Cross(simplex[2].Difference - simplex[0].Difference);
        return normal * (normal.Dot(p) / normal.Squared);
    }

    // Enumerate the Voronoi candidates of the simplex. Boundary candidates are already
    // considered when a triangle or tetrahedron is singular or has negative weights.
    private static int Reduce(Span<Vertex> simplex, WideVector offset, out WideVector pointA, out WideVector pointB)
    {
        Span<WideVector> p = stackalloc WideVector[4];
        for (int i = 0; i < simplex.Length; i++)
            p[i] = simplex[i].Difference + offset;

        if (simplex.Length == 4)
        {
            var u = p[1] - p[0];
            var v = p[2] - p[0];
            var w = p[3] - p[0];
            double det = u.Dot(v.Cross(w));
            // A supporting face can contribute four coplanar vertices. Round-off in
            // their signed volume must not turn that face into an enclosing tetrahedron.
            if (det * det > 1e-26 * u.Squared * v.Squared * w.Squared)
            {
                double x = -p[0].Dot(v.Cross(w)) / det;
                double y = -p[0].Dot(w.Cross(u)) / det;
                double z = -p[0].Dot(u.Cross(v)) / det;
                if (x >= 0 && y >= 0 && z >= 0 && x + y + z <= 1 &&
                    (p[0] + u * x + v * y + w * z).Squared <= Tolerance * Tolerance)
                {
                    pointB = simplex[0].B * (1 - x - y - z) + simplex[1].B * x + simplex[2].B * y + simplex[3].B * z;
                    pointA = pointB - offset;
                    return 4;
                }
            }
        }

        double best = double.PositiveInfinity;
        int first = 0, second = 0, third = 0;
        double s = 0, t = 0;
        for (int i = 0; i < simplex.Length; i++)
        {
            if (p[i].Squared < best)
            {
                best = p[i].Squared;
                first = i;
                s = t = 0;
            }
            for (int j = i + 1; j < simplex.Length; j++)
            {
                var edge = p[j] - p[i];
                if (edge.Squared == 0)
                    continue;

                double fraction = -p[i].Dot(edge) / edge.Squared;
                if (fraction is > 0 and < 1)
                {
                    double squared = (p[i] + edge * fraction).Squared;
                    if (squared < best)
                    {
                        best = squared;
                        first = i;
                        second = j;
                        s = fraction;
                        t = 0;
                    }
                }

                for (int k = j + 1; k < simplex.Length; k++)
                {
                    var side = p[k] - p[i];
                    var n = edge.Cross(side);
                    if (n.Squared == 0)
                        continue;

                    double x = side.Cross(p[i]).Dot(n) / n.Squared;
                    double y = p[i].Cross(edge).Dot(n) / n.Squared;
                    if (x <= 0 || y <= 0 || x + y >= 1)
                        continue;

                    double squared = (p[i] + edge * x + side * y).Squared;
                    if (squared < best)
                    {
                        best = squared;
                        first = i;
                        second = j;
                        third = k;
                        s = x;
                        t = y;
                    }
                }
            }
        }

        simplex[0] = simplex[first];
        pointA = simplex[0].A * (1 - s - t);
        pointB = simplex[0].B * (1 - s - t);
        if (s == 0)
            return 1;

        simplex[1] = simplex[second];
        pointA += simplex[1].A * s;
        pointB += simplex[1].B * s;
        if (t == 0)
            return 2;

        simplex[2] = simplex[third];
        pointA += simplex[2].A * t;
        pointB += simplex[2].B * t;
        return 3;
    }
}
