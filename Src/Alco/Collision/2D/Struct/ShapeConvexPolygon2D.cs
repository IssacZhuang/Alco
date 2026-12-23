using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Alco;

/// <summary>A strictly convex polygon in counterclockwise boundary order.</summary>
public readonly struct ShapeConvexPolygon2D : IShape2D
{
    /// <summary>Maximum number of vertices stored inline.</summary>
    public const int Capacity = 8;

    [InlineArray(Capacity)]
    private struct Buffer
    {
        private Vector2 _first;
    }

    private readonly Buffer _vertices;
    private readonly Buffer _normals;

    /// <summary>Number of vertices and edges.</summary>
    public int Count { get; }

    /// <summary>Validates an ordered convex boundary and reverses clockwise input.</summary>
    public ShapeConvexPolygon2D(ReadOnlySpan<Vector2> vertices)
    {
        if (vertices.Length is < 3 or > Capacity)
            throw new ArgumentOutOfRangeException(nameof(vertices));

        Count = vertices.Length;
        bool reverse = Cross(vertices[1] - vertices[0], vertices[2] - vertices[0]) < 0;
        for (int i = 0; i < Count; i++)
        {
            var vertex = vertices[reverse && i != 0 ? Count - i : i];
            if (!float.IsFinite(vertex.X) || !float.IsFinite(vertex.Y))
                throw new ArgumentException("Vertices must be finite.", nameof(vertices));
            _vertices[i] = vertex;
        }

        // Testing the entire half-space also rejects self-intersecting stars.
        for (int i = 0; i < Count; i++)
        {
            int next = (i + 1) % Count;
            var edge = _vertices[next] - _vertices[i];
            for (int j = 0; j < Count; j++)
            {
                if (j != i && j != next && !(Cross(edge, _vertices[j] - _vertices[i]) > 0))
                    throw new ArgumentException("Expected a strictly convex boundary.", nameof(vertices));
            }
            _normals[i] = new WideVector(edge.Y, -edge.X, 0).Unit.XY;
        }
    }

    /// <summary>Creates the four boundary edges of an oriented box.</summary>
    public ShapeConvexPolygon2D(in ShapeBox2D box)
    {
        Count = 4;
        var x = math.rotate(box.Rotation, Vector2.UnitX);
        var y = math.rotate(box.Rotation, Vector2.UnitY);
        _normals[0] = -y;
        _normals[1] = x;
        _normals[2] = y;
        _normals[3] = -x;
        x *= box.Extends.X;
        y *= box.Extends.Y;
        _vertices[0] = box.Center - x - y;
        _vertices[1] = box.Center + x - y;
        _vertices[2] = box.Center + x + y;
        _vertices[3] = box.Center - x + y;
    }

    private static double Cross(Vector2 a, Vector2 b) => (double)a.X * b.Y - (double)a.Y * b.X;

    /// <summary>Returns the vertex at the given boundary index.</summary>
    public Vector2 this[int index] => (uint)index < Count ? _vertices[index] :
        throw new ArgumentOutOfRangeException(nameof(index));

    /// <summary>Returns the outward normal of the edge starting at the given vertex.</summary>
    public Vector2 GetNormal(int index) => (uint)index < Count ? _normals[index] :
        throw new ArgumentOutOfRangeException(nameof(index));

    /// <summary>Returns the enclosing axis-aligned bounds.</summary>
    public BoundingBox2D GetBoundingBox()
    {
        Vector2 min = _vertices[0], max = min;
        for (int i = 1; i < Count; i++)
        {
            min = Vector2.Min(min, _vertices[i]);
            max = Vector2.Max(max, _vertices[i]);
        }
        return new(min, max);
    }

    /// <summary>Applies the parent transform and restores counterclockwise winding.</summary>
    public ShapeConvexPolygon2D TransformByParent(Transform2D parent)
    {
        Span<Vector2> points = stackalloc Vector2[Count];
        for (int i = 0; i < Count; i++)
            points[i] = math.rotate(parent.Rotation, _vertices[i]) * parent.Scale + parent.Position;

        return new(points);
    }

    /// <summary>Returns a vertex with maximum projection along the given direction.</summary>
    public Vector2 Support(Vector2 dir)
    {
        var best = _vertices[0];
        for (int i = 1; i < Count; i++)
        {
            if (Vector2.Dot(_vertices[i] - best, dir) > 0)
                best = _vertices[i];
        }
        return best;
    }
}
