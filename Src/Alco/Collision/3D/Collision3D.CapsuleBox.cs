using System;
using System.Numerics;

namespace Alco;

public static partial class Collision3D
{
    private static bool TryCapsuleBox(in ShapeCapsule3D c, in BoxFrame box, bool flip, out ContactManifold3D manifold)
    {
        manifold = default;
        var axis = c.PointB - c.PointA;
        var center = (c.PointA + c.PointB) * 0.5f;
        float best = float.PositiveInfinity;
        int feature = 0;
        Vector3 n = default;

        // The segment and box form a zonotope with three face and three edge directions.
        for (int i = 0; i < 6; i++)
        {
            var dir = box[i % 3];
            if (i >= 3)
            {
                dir = Vector3.Cross(dir, axis);
                if (dir.LengthSquared() <= 1e-12f * axis.LengthSquared())
                    continue;
                dir = Vector3.Normalize(dir);
            }

            float projection = Vector3.Dot(center - box.Center, dir);
            float depth = box.Radius(dir) + MathF.Abs(Vector3.Dot(axis, dir)) * 0.5f - MathF.Abs(projection);
            if (depth < -c.Radius)
                return false;
            if (depth >= best)
                continue;

            best = depth;
            feature = i;
            n = projection >= 0 ? dir : -dir;
        }

        Vector3 p, q;
        uint id;
        if (best < 0)
        {
            ClosestSegmentBox(c, box, out var core, out var offset, out id);
            if (offset.Squared > (double)c.Radius * c.Radius)
                return false;
            if (offset.Squared > 0)
                n = offset.Unit.XYZ;
            p = core.XYZ;
            q = (core - offset).XYZ;
        }
        else if (feature < 3)
        {
            p = Vector3.Dot(axis, n) >= 0 ? c.PointA : c.PointB;
            q = p + n * best;
            id = FaceBit(feature, Vector3.Dot(n, box[feature]));
        }
        else
        {
            id = box.SupportEdge(feature - 3, n, out var a, out var b);
            SegmentGeometry.Closest(c.PointA, c.PointB, a, b, out var s, out var t);
            p = s.XYZ;
            q = t.XYZ;
        }

        if (axis != default && MathF.Abs(Vector3.Dot(n, axis)) <= 1e-6f * axis.Length() &&
            TryClipCapsule(c, box, n, flip, out manifold))
            return true;

        var contact = Contact(p - n * c.Radius, q, n, SegmentFeature(p, c), id, flip);
        manifold = new(flip ? -n : n, [contact]);
        return true;
    }

    private static void ClosestSegmentBox(in ShapeCapsule3D c, in BoxFrame box,
        out WideVector point, out WideVector offset, out uint feature)
    {
        WideVector start = c.PointA;
        var delta = (WideVector)c.PointB - start;
        var relative = start - box.Center;
        Span<double> cuts = stackalloc double[8];
        cuts[0] = 0;
        cuts[1] = 1;
        int count = 2;
        for (int i = 0; i < 3; i++)
        {
            double d = delta.Dot(box[i]);
            if (d == 0)
                continue;
            double p = relative.Dot(box[i]);
            double t0 = (-box.Extent[i] - p) / d;
            double t1 = (box.Extent[i] - p) / d;
            if (t0 is > 0 and < 1) cuts[count++] = t0;
            if (t1 is > 0 and < 1) cuts[count++] = t1;
        }
        cuts[..count].Sort();

        // Between consecutive slab crossings the squared point-to-box distance is quadratic.
        double best = double.PositiveInfinity;
        point = offset = default;
        feature = 0;
        for (int k = 1; k < count; k++)
        {
            double lo = cuts[k - 1], hi = cuts[k];
            double mid = (lo + hi) * 0.5;
            WideVector intercept = default, slope = default;
            uint mask = 0;
            for (int i = 0; i < 3; i++)
            {
                WideVector axis = box[i];
                double x = relative.Dot(axis), dx = delta.Dot(axis);
                double atMid = x + dx * mid;
                if (Math.Abs(atMid) <= box.Extent[i])
                    continue;

                intercept += axis * (x - Math.CopySign(box.Extent[i], atMid));
                slope += axis * dx;
                mask |= FaceBit(i, (float)atMid);
            }
            double t = slope.Squared == 0 ? mid : Math.Clamp(-intercept.Dot(slope) / slope.Squared, lo, hi);
            var separation = intercept + slope * t;
            if (separation.Squared >= best)
                continue;
            best = separation.Squared;
            point = start + delta * t;
            offset = separation;
            feature = mask;
        }
    }

    private static bool TryClipCapsule(in ShapeCapsule3D capsule, in BoxFrame box,
        Vector3 n, bool flip, out ContactManifold3D manifold)
    {
        manifold = default;
        WideVector start = capsule.PointA;
        var delta = (WideVector)capsule.PointB - start;
        double lo = 0, hi = 1;
        uint id = 0;
        for (int i = 0; i < 3; i++)
        {
            float dot = Vector3.Dot(n, box[i]);
            if (MathF.Abs(dot) > 1e-6f)
            {
                // An edge normal can be perpendicular to the segment even when the edge
                // itself is skew. Both adjacent face coordinates must stay constant.
                if (Math.Abs(delta.Dot(box[i])) > 1e-6 * Math.Sqrt(delta.Squared))
                    return false;
                id |= FaceBit(i, dot);
                continue;
            }
            if (!SegmentGeometry.Clip((start - box.Center).Dot(box[i]), delta.Dot(box[i]),
                    -box.Extent[i], box.Extent[i], ref lo, ref hi))
                return false;
        }
        if (hi <= lo)
            return false;

        var p = (start + delta * lo).XYZ;
        var q = (start + delta * hi).XYZ;
        float height = box.Radius(n);
        float dp = height - Vector3.Dot(p - box.Center, n);
        float dq = height - Vector3.Dot(q - box.Center, n);
        var first = Contact(p - n * capsule.Radius, p + n * dp, n, 1, id, flip);
        var last = Contact(q - n * capsule.Radius, q + n * dq, n, 2, id, flip);
        manifold = new(flip ? -n : n, [first, last]);
        return true;
    }
}
