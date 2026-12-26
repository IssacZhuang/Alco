using System;
using System.Numerics;

namespace Alco;

public static partial class Collision2D
{
    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static bool IsPolygon(in ColliderShape2D shape) =>
        shape.Type is ShapeType2D.Box or ShapeType2D.ConvexPolygon;

    private static ShapeConvexPolygon2D Polygon(in ColliderShape2D shape) =>
        shape.Type == ShapeType2D.Box ? new(shape.Box) : shape.ConvexPolygon;

    private static Vector2 End(in ShapeConvexPolygon2D p, int edge) => p[(edge + 1) % p.Count];

    private static uint Edge(int i) => (uint)(i + 1);

    private static uint Vertex(int i) => (uint)(i + 9);

    private static uint Feature(in ShapeConvexPolygon2D p, int edge, Vector2 point)
    {
        if (point == p[edge])
            return Vertex(edge);
        return point == End(p, edge) ? Vertex((edge + 1) % p.Count) : Edge(edge);
    }

    private static ClosestPointResult2D ClosestPolygon(Vector2 point, in ShapeConvexPolygon2D polygon, out uint feature)
    {
        if (polygon.Count < 3)
        {
            feature = 0;
            return new() { SignedDistance = float.PositiveInfinity };
        }

        double best = double.PositiveInfinity;
        Vector2 closest = default;
        bool inside = true;
        int edge = 0;
        for (int i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            inside &= Vector2.Dot(point - a, polygon.GetNormal(i)) <= 0;
            var p = SegmentGeometry.Project(point, a, End(polygon, i));
            double squared = (p - point).Squared;
            if (squared >= best)
                continue;

            closest = p.XY;
            edge = i;
            best = squared;
        }

        feature = Feature(polygon, edge, closest);
        var delta = point - closest;
        var n = inside || delta == default ? polygon.GetNormal(edge) : Vector2.Normalize(delta);
        return new() { Point = closest, Normal = n, SignedDistance = (inside ? -1 : 1) * (float)Math.Sqrt(best) };
    }

    private static float FaceDepth(in ShapeConvexPolygon2D p, in ShapeConvexPolygon2D q, out int edge)
    {
        edge = 0;
        if (p.Count < 3 || q.Count < 3)
            return float.NegativeInfinity;

        float best = float.PositiveInfinity;
        for (int i = 0; i < p.Count; i++)
        {
            var n = p.GetNormal(i);
            float depth = Vector2.Dot(p[i] - q.Support(-n), n);
            if (depth < 0)
                return depth;
            if (depth < best)
            {
                best = depth;
                edge = i;
            }
        }
        return best;
    }

    private static bool TryAlignedBoxes(in ShapeBox2D a, in ShapeBox2D b, out ContactManifold2D manifold)
    {
        // Keep the polygon edge order and witness IDs, including equal-depth ties.
        var positive = (a.Center + a.Extends) - (b.Center - b.Extends);
        var negative = (b.Center + b.Extends) - (a.Center - a.Extends);
        float depth = MathF.Min(MathF.Min(positive.X, negative.X), MathF.Min(positive.Y, negative.Y));
        if (depth < 0)
        {
            manifold = default;
            return false;
        }
        int ia = depth == negative.Y ? 0 : depth == positive.X ? 1 : depth == positive.Y ? 2 : 3;
        int ib = depth == positive.Y ? 0 : depth == negative.X ? 1 : depth == negative.Y ? 2 : 3;
        return ClipPolygons(new(a), new(b), depth, depth, ia, ib, out manifold);
    }

    private static bool TryPolygons(in ShapeConvexPolygon2D a, in ShapeConvexPolygon2D b, out ContactManifold2D manifold)
    {
        manifold = default;
        float da = FaceDepth(a, b, out int ia);
        if (da < 0)
            return false;
        float db = FaceDepth(b, a, out int ib);
        if (db < 0)
            return false;

        // Prefer a consistent reference edge until the competing axis is appreciably shallower.
        return ClipPolygons(a, b, da, db, ia, ib, out manifold);
    }

    private static bool ClipPolygons(in ShapeConvexPolygon2D a, in ShapeConvexPolygon2D b,
        float da, float db, int ia, int ib, out ContactManifold2D manifold)
    {
        var diff = a.GetNormal(ia) - b.GetNormal(ib);
        bool preferA = (MathF.Abs(diff.X) >= MathF.Abs(diff.Y) ? diff.X : diff.Y) >= 0;
        bool useA = preferA ? db >= 0.95f * da - 0.001f : da < 0.95f * db - 0.001f;
        if (useA)
            return TryClipEdges(a, b, ia, true, out manifold) || TryClipEdges(b, a, ib, false, out manifold);
        return TryClipEdges(b, a, ib, false, out manifold) || TryClipEdges(a, b, ia, true, out manifold);
    }

    private static bool TryClipEdges(in ShapeConvexPolygon2D reference, in ShapeConvexPolygon2D incident,
        int edge, bool flip, out ContactManifold2D manifold)
    {
        manifold = default;
        var n = reference.GetNormal(edge);
        int other = 0;
        float min = float.PositiveInfinity;
        for (int i = 0; i < incident.Count; i++)
        {
            float dot = Vector2.Dot(n, incident.GetNormal(i));
            if (dot < min)
            {
                min = dot;
                other = i;
            }
        }

        // Sutherland-Hodgman on a segment reduces to trimming its two parameters.
        WideVector start = incident[other];
        var delta = (WideVector)End(incident, other) - start;
        WideVector tangent = new Vector2(-n.Y, n.X);
        var origin = reference[edge];
        double lo = 0, hi = 1;
        double length = tangent.Dot((WideVector)End(reference, edge) - origin);
        if (!SegmentGeometry.Clip(tangent.Dot(start - origin), tangent.Dot(delta), 0, length, ref lo, ref hi))
            return false;

        Span<ContactPoint2D> points = stackalloc ContactPoint2D[2];
        int count = 0;
        for (int i = 0; i < 2; i++)
        {
            var p = (start + delta * (i == 0 ? lo : hi)).XY;
            float depth = Vector2.Dot(origin - p, n);
            if (depth < -ContactTolerance || (count != 0 && p == (start + delta * lo).XY))
                continue;

            var q = p + n * MathF.Max(0, depth);
            uint id = Feature(incident, other, p);
            uint referenceId = Edge(edge);
            if (id == Edge(other))
            {
                bool atEnd = tangent.Dot((WideVector)p - origin) > length * 0.5;
                referenceId = Vertex(atEnd ? (edge + 1) % reference.Count : edge);
            }
            points[count++] = Contact(p, q, n, id, referenceId, flip);
        }
        if (count == 0)
            return false;

        manifold = new(flip ? -n : n, points[..count]);
        return true;
    }

    private static bool CrossingCapsules(in ShapeCapsule2D a, in ShapeCapsule2D b, out ContactManifold2D manifold)
    {
        // The origin is inside the segment difference parallelogram. Its nearest side
        // pairs one endpoint with an interior point of the other segment.
        float best = float.PositiveInfinity;
        Vector2 normal = default, pa = default, pb = default;
        for (int i = 0; i < 4; i++)
        {
            bool flip = i >= 2;
            var line = flip ? a : b;
            var other = flip ? b : a;
            var n = Perpendicular(line.PointB - line.PointA) * ((i & 1) == 0 ? 1 : -1);
            var p = Vector2.Dot(n, other.PointA - other.PointB) < 0 ? other.PointA : other.PointB;
            float depth = Vector2.Dot(line.PointA - p, n);
            if (depth >= best)
                continue;

            best = depth;
            normal = flip ? -n : n;
            var q = p + depth * n;
            pa = flip ? q : p;
            pb = flip ? p : q;
        }
        manifold = new(normal, [CapsulePair(pa, pb, a, b, normal)]);
        return true;
    }

    private static bool TryCapsulePolygon(in ShapeCapsule2D c, in ShapeConvexPolygon2D polygon,
        bool flip, out ContactManifold2D manifold)
    {
        manifold = default;
        if (polygon.Count < 3)
            return false;
        var axis = c.PointB - c.PointA;
        float best = float.PositiveInfinity;
        int edge = 0;
        Vector2 n = default, onSegment = default, onPolygon = default;

        // For intersecting cores the minimum translation is a polygon face or a segment normal.
        for (int i = 0; i < polygon.Count; i++)
        {
            var dir = polygon.GetNormal(i);
            var p = Vector2.Dot(axis, dir) >= 0 ? c.PointA : c.PointB;
            float depth = Vector2.Dot(polygon[i] - p, dir);
            if (depth < -c.Radius)
                return false;
            if (depth < best)
            {
                best = depth;
                n = dir;
                onSegment = p;
                onPolygon = p + n * depth;
                edge = i;
            }
        }

        if (axis != default)
        {
            var dir = Perpendicular(axis);
            for (int i = 0; i < 2; i++, dir = -dir)
            {
                var q = polygon.Support(dir);
                float depth = Vector2.Dot(q - c.PointA, dir);
                if (depth < -c.Radius)
                    return false;
                if (depth >= best)
                    continue;

                best = depth;
                n = dir;
                onPolygon = q;
                onSegment = q - dir * depth;
                for (int j = 0; j < polygon.Count; j++)
                    if (polygon[j] == q) edge = j;
            }
        }

        if (best < 0)
        {
            // Face tests alone cannot reject the regions outside rounded corners.
            double min = double.PositiveInfinity;
            for (int i = 0; i < polygon.Count; i++)
            {
                SegmentGeometry.Closest(c.PointA, c.PointB, polygon[i], End(polygon, i), out var x, out var y);
                var delta = x - y;
                if (delta.Squared >= min)
                    continue;

                min = delta.Squared;
                onSegment = x.XY;
                onPolygon = y.XY;
                if (min > 0)
                    n = delta.Unit.XY;
                edge = i;
            }
            if (min > (double)c.Radius * c.Radius)
                return false;
        }

        for (int i = 0; i < polygon.Count; i++)
        {
            if (Vector2.Dot(polygon.GetNormal(i), n) < 0.999999f ||
                !SegmentGeometry.TryParallelInterval(c.PointA, c.PointB, polygon[i], End(polygon, i),
                    out var lo, out var hi))
                continue;

            n = polygon.GetNormal(i);
            var p = lo.XY;
            var q = hi.XY;
            float dp = Vector2.Dot(polygon[i] - p, n);
            float dq = Vector2.Dot(polygon[i] - q, n);
            var first = Contact(p - n * c.Radius, p + n * dp, n, 1, Edge(i), flip);
            var last = Contact(q - n * c.Radius, q + n * dq, n, 2, Edge(i), flip);
            manifold = new(flip ? -n : n, [first, last]);
            return true;
        }

        var contact = Contact(onSegment - n * c.Radius, onPolygon, n, SegmentFeature(onSegment, c),
            Feature(polygon, edge, onPolygon), flip);
        manifold = new(flip ? -n : n, [contact]);
        return true;
    }
}
