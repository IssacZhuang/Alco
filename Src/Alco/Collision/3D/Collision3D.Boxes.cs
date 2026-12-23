using System;
using System.Numerics;

namespace Alco;

public static partial class Collision3D
{
    private readonly struct BoxFrame(in ShapeBox3D box)
    {
        /// <summary>World-space box center.</summary>
        public readonly Vector3 Center = box.Center;
        /// <summary>Half lengths on the local axes.</summary>
        public readonly Vector3 Extent = box.Extends;
        private readonly Vector3 _x = math.rotate(box.Rotation, Vector3.UnitX);
        private readonly Vector3 _y = math.rotate(box.Rotation, Vector3.UnitY);
        private readonly Vector3 _z = math.rotate(box.Rotation, Vector3.UnitZ);

        /// <summary>World direction of a local axis.</summary>
        public Vector3 this[int i] => i == 0 ? _x : i == 1 ? _y : _z;

        /// <summary>Half-width of the projection onto a direction.</summary>
        public float Radius(Vector3 n) => MathF.Abs(Vector3.Dot(n, _x)) * Extent.X +
            MathF.Abs(Vector3.Dot(n, _y)) * Extent.Y + MathF.Abs(Vector3.Dot(n, _z)) * Extent.Z;

        /// <summary>Corner selected by the positive-axis mask.</summary>
        public WideVector Vertex(int mask) => (WideVector)Center +
            (WideVector)_x * ((mask & 1) == 0 ? -Extent.X : Extent.X) +
            (WideVector)_y * ((mask & 2) == 0 ? -Extent.Y : Extent.Y) +
            (WideVector)_z * ((mask & 4) == 0 ? -Extent.Z : Extent.Z);

        /// <summary>Finds the extreme edge parallel to axis i and its adjacent face mask.</summary>
        public uint SupportEdge(int i, Vector3 n, out Vector3 start, out Vector3 end)
        {
            int j = (i + 1) % 3, k = (i + 2) % 3;
            float sj = Vector3.Dot(this[j], n) < 0 ? -1 : 1;
            float sk = Vector3.Dot(this[k], n) < 0 ? -1 : 1;
            var center = Center + this[j] * (Extent[j] * sj) + this[k] * (Extent[k] * sk);
            var half = this[i] * Extent[i];
            start = center - half;
            end = center + half;
            return FaceBit(j, sj) | FaceBit(k, sk);
        }
    }

    // Indices 0..2 and 3..5 select faces. The remaining nine encode the two edge directions.
    private static bool AlignedAxis(in ShapeBox3D a, in ShapeBox3D b, out Vector3 normal, out int axis)
    {
        var delta = a.Center - b.Center;
        var overlap = a.Extends + b.Extends - Vector3.Abs(delta);
        axis = overlap.X <= overlap.Y ? 0 : 1;
        if (overlap.Z < overlap[axis])
            axis = 2;
        normal = default;
        normal[axis] = delta[axis] < 0 ? -1 : 1;
        return overlap[axis] >= 0;
    }

    private static bool TryBoxAxis(in BoxFrame a, in BoxFrame b, out Vector3 normal, out int index)
    {
        normal = default;
        index = 0;
        var delta = a.Center - b.Center;
        float best = float.PositiveInfinity;
        for (int i = 0; i < 15; i++)
        {
            Vector3 n;
            if (i < 6)
                n = i < 3 ? a[i] : b[i - 3];
            else
            {
                n = Vector3.Cross(a[(i - 6) / 3], b[i % 3]);
                if (n.LengthSquared() <= 1e-12f)
                    continue;
                n = Vector3.Normalize(n);
            }

            float projection = Vector3.Dot(delta, n);
            float depth = a.Radius(n) + b.Radius(n) - MathF.Abs(projection);
            if (depth < 0)
                return false;

            // Apply preference only after the separating test. Never discard a separating edge axis.
            float score = i < 6 ? depth : depth * 1.02f + 0.0001f;
            if (score >= best)
                continue;

            best = score;
            normal = projection < 0 ? -n : n;
            index = i;
        }
        return true;
    }

    private static bool TryBoxes(in BoxFrame a, in BoxFrame b, out ContactManifold3D manifold)
    {
        manifold = default;
        if (!TryBoxAxis(a, b, out var n, out int index))
            return false;

        if (index < 3)
            return TryClipFaces(a, b, index, -n, true, out manifold);
        if (index < 6)
            return TryClipFaces(b, a, index - 3, n, false, out manifold);

        uint idA = a.SupportEdge((index - 6) / 3, -n, out var a0, out var a1);
        uint idB = b.SupportEdge(index % 3, n, out var b0, out var b1);
        SegmentGeometry.Closest(a0, a1, b0, b1, out var p, out var q);
        manifold = new(n, [Contact(p.XYZ, q.XYZ, n, idA, idB)]);
        return true;
    }

    private readonly struct ClipVertex(Vector3 point, uint incident, uint reference)
    {
        /// <summary>Point on the incident face.</summary>
        public readonly Vector3 Point = point;
        /// <summary>Adjacent incident faces.</summary>
        public readonly uint Incident = incident;
        /// <summary>Adjacent reference faces.</summary>
        public readonly uint Reference = reference;
    }

    private static int ClipPlane(ReadOnlySpan<ClipVertex> input, Span<ClipVertex> output,
        Vector3 center, Vector3 n, float extent, uint side)
    {
        int count = 0;
        var previous = input[^1];
        float before = Vector3.Dot(previous.Point - center, n) - extent;
        foreach (var current in input)
        {
            float after = Vector3.Dot(current.Point - center, n) - extent;
            if ((before < 0 && after > 0) || (before > 0 && after < 0))
            {
                float t = before / (before - after);
                // Intersections inherit the common features of both endpoints and this side plane.
                output[count++] = new(Vector3.Lerp(previous.Point, current.Point, t),
                    previous.Incident & current.Incident, (previous.Reference & current.Reference) | side);
            }
            if (after <= 0)
                output[count++] = current;

            previous = current;
            before = after;
        }
        return count;
    }

    private static bool TryClipFaces(in BoxFrame reference, in BoxFrame incident, int axis, Vector3 n,
        bool flip, out ContactManifold3D manifold)
    {
        manifold = default;
        int face = 0;
        for (int i = 1; i < 3; i++)
        {
            if (MathF.Abs(Vector3.Dot(incident[i], n)) > MathF.Abs(Vector3.Dot(incident[face], n)))
                face = i;
        }

        int u = (face + 1) % 3, v = (face + 2) % 3;
        float sign = Vector3.Dot(incident[face], n) > 0 ? -1 : 1;
        var center = incident.Center + incident[face] * (incident.Extent[face] * sign);
        uint refFace = FaceBit(axis, Vector3.Dot(n, reference[axis]));
        Span<ClipVertex> vertices = stackalloc ClipVertex[8];
        Span<ClipVertex> scratch = stackalloc ClipVertex[8];
        for (int i = 0; i < 4; i++)
        {
            float su = i is 1 or 2 ? 1 : -1;
            float sv = i < 2 ? -1 : 1;
            var p = center + incident[u] * (incident.Extent[u] * su) + incident[v] * (incident.Extent[v] * sv);
            vertices[i] = new(p, FaceBit(face, sign) | FaceBit(u, su) | FaceBit(v, sv), refFace);
        }

        int count = 4;
        for (int i = 1; i <= 2; i++)
        {
            int j = (axis + i) % 3;
            count = ClipPlane(vertices[..count], scratch, reference.Center, reference[j], reference.Extent[j], FaceBit(j, 1));
            if (count == 0)
                return false;
            count = ClipPlane(scratch[..count], vertices, reference.Center, -reference[j], reference.Extent[j], FaceBit(j, -1));
            if (count == 0)
                return false;
        }

        Span<ContactPoint3D> contacts = stackalloc ContactPoint3D[8];
        int valid = 0;
        for (int i = 0; i < count; i++)
        {
            var vertex = vertices[i];
            float depth = reference.Extent[axis] - Vector3.Dot(vertex.Point - reference.Center, n);
            if (depth < -ContactTolerance)
                continue;

            var q = vertex.Point + n * MathF.Max(0, depth);
            var point = Contact(vertex.Point, q, n, vertex.Incident, vertex.Reference, flip);
            bool duplicate = false;
            for (int j = 0; j < valid; j++)
                duplicate |= Vector3.DistanceSquared(contacts[j].Point, point.Point) <= 1e-14f;
            if (!duplicate)
                contacts[valid++] = point;
        }
        if (valid == 0)
            return false;

        manifold = Reduce(contacts[..valid], flip ? -n : n);
        return true;
    }

    private static ContactManifold3D Reduce(ReadOnlySpan<ContactPoint3D> points, Vector3 normal)
    {
        if (points.Length <= 4)
            return new(normal, points);

        int deepest = 0;
        for (int i = 1; i < points.Length; i++)
            if (points[i].Depth > points[deepest].Depth) deepest = i;

        // The clipping order is cyclic. At most 35 quads contain the deepest vertex.
        float best = -1;
        int b = 0, c = 0, d = 0;
        for (int i = 1; i < points.Length - 2; i++)
        for (int j = i + 1; j < points.Length - 1; j++)
        for (int k = j + 1; k < points.Length; k++)
        {
            int ib = (deepest + i) % points.Length;
            int ic = (deepest + j) % points.Length;
            int id = (deepest + k) % points.Length;
            var diagonalA = points[ic].Point - points[deepest].Point;
            var diagonalB = points[id].Point - points[ib].Point;
            float area = MathF.Abs(Vector3.Dot(normal, Vector3.Cross(diagonalA, diagonalB)));
            if (area <= best)
                continue;

            best = area;
            b = ib;
            c = ic;
            d = id;
        }
        return new(normal, [points[deepest], points[b], points[c], points[d]]);
    }
}
