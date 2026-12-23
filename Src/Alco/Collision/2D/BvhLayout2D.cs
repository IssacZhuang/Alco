using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Node = Alco.BvhAabb2D.Node;

namespace Alco;

/// <summary>Reads and refits four 2D boxes in the compiled node format.</summary>
internal readonly unsafe struct BvhLayout2D : IBvhLayout<BoundingBox2D, Node>
{
    /// <inheritdoc/>
    public static Node Empty
    {
        get
        {
            Node node = default;
            node.LowerX = Vector128.Create(float.MaxValue);
            node.UpperX = Vector128.Create(float.MinValue);
            node.LowerY = Vector128.Create(float.MaxValue);
            node.UpperY = Vector128.Create(float.MinValue);
            for (int i = 0; i < 4; i++)
                node.Children[i] = int.MinValue;
            return node;
        }
    }

    /// <inheritdoc/>
    public static BoundingBox2D Fatten(in BoundingBox2D box, float margin) =>
        new(box.Min - new Vector2(margin), box.Max + new Vector2(margin));

    /// <inheritdoc/>
    public static BoundingBox2D Read(in Node node, int lane) =>
        new(new(node.LowerX[lane], node.LowerY[lane]), new(node.UpperX[lane], node.UpperY[lane]));

    /// <inheritdoc/>
    public static int Child(in Node node, int lane) => node.Children[lane];

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Write(ref Node node, int lane, in BoundingBox2D box, int child)
    {
        node.LowerX = node.LowerX.WithElement(lane, box.Min.X);
        node.UpperX = node.UpperX.WithElement(lane, box.Max.X);
        node.LowerY = node.LowerY.WithElement(lane, box.Min.Y);
        node.UpperY = node.UpperY.WithElement(lane, box.Max.Y);
        node.Children[lane] = child;
    }

    /// <inheritdoc/>
    public static void Clear(ref Node node, int lane) =>
        Write(ref node, lane, new(new Vector2(float.MaxValue), new Vector2(float.MinValue)), int.MinValue);

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BoundingBox2D Union(in Node node) =>
        new(new(Min(node.LowerX), Min(node.LowerY)), new(Max(node.UpperX), Max(node.UpperY)));

    private static float Min(Vector128<float> v) => AdvSimd.Arm64.IsSupported
        ? AdvSimd.Arm64.MinAcross(v).ToScalar()
        : MathF.Min(MathF.Min(v[0], v[1]), MathF.Min(v[2], v[3]));

    private static float Max(Vector128<float> v) => AdvSimd.Arm64.IsSupported
        ? AdvSimd.Arm64.MaxAcross(v).ToScalar()
        : MathF.Max(MathF.Max(v[0], v[1]), MathF.Max(v[2], v[3]));

    /// <inheritdoc/>
    public static BoundingBox2D Merge(in BoundingBox2D a, in BoundingBox2D b) => BoundingBox2D.Merge(a, b);

    /// <inheritdoc/>
    public static bool Equal(in BoundingBox2D a, in BoundingBox2D b) => a.Min == b.Min && a.Max == b.Max;

    /// <inheritdoc/>
    public static float Cost(in BoundingBox2D box)
    {
        var d = box.Max - box.Min;
        return d.X + d.Y;
    }

    /// <inheritdoc/>
    public static uint Morton(in BoundingBox2D box, in BoundingBox2D scene)
    {
        var p = (box.Center - scene.Min) / Vector2.Max(scene.Size, new Vector2(float.Epsilon));
        return BvhMorton.Encode(p.X, p.Y, 15);
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Overlap(in Node node, in BoundingBox2D box)
    {
        var mask =
            Vector128.GreaterThanOrEqual(node.UpperX, Vector128.Create(box.Min.X)) &
            Vector128.LessThanOrEqual(node.LowerX, Vector128.Create(box.Max.X)) &
            Vector128.GreaterThanOrEqual(node.UpperY, Vector128.Create(box.Min.Y)) &
            Vector128.LessThanOrEqual(node.LowerY, Vector128.Create(box.Max.Y));
        return mask.ExtractMostSignificantBits();
    }
}
