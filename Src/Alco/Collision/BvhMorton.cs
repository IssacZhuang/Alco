using System;
using System.Runtime.CompilerServices;

namespace Alco;

/// <summary>Shared Morton encoding and stable radix sort for compiled and live trees.</summary>
internal static unsafe class BvhMorton
{
    private const int RadixBits = 10;
    private const int RadixBuckets = 1 << RadixBits;

    /// <summary>Sorts index pairs by the 20- or 30-bit key in their high word using caller-owned scratch.</summary>
    public static ulong* Sort(ulong* src, ulong* dst, int n, int passCount)
    {
        int* counts = stackalloc int[RadixBuckets];
        for (int pass = 0; pass < passCount; pass++)
        {
            int shift = 32 + pass * RadixBits;
            for (int i = 0; i < RadixBuckets; i++)
            {
                counts[i] = 0;
            }
            for (int i = 0; i < n; i++)
            {
                counts[(int)((src[i] >> shift) & (RadixBuckets - 1))]++;
            }
            int sum = 0;
            for (int i = 0; i < RadixBuckets; i++)
            {
                int c = counts[i];
                counts[i] = sum;
                sum += c;
            }
            for (int i = 0; i < n; i++)
            {
                ulong pair = src[i];
                dst[counts[(int)((pair >> shift) & (RadixBuckets - 1))]++] = pair;
            }
            ulong* tmp = src;
            src = dst;
            dst = tmp;
        }
        return src;
    }

    /// <summary>Interleaves normalized 2D coordinates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Encode(float x, float y, int bitsPerAxis)
    {
        float scale = (1 << bitsPerAxis) - 1;
        uint xi = (uint)Math.Min(Math.Max(x * scale, 0f), scale);
        uint yi = (uint)Math.Min(Math.Max(y * scale, 0f), scale);
        return (Part1By1(xi) << 1) | Part1By1(yi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Part1By1(uint v)
    {
        v &= 0xFFFFu;
        v = (v | (v << 8)) & 0x00FF00FFu;
        v = (v | (v << 4)) & 0x0F0F0F0Fu;
        v = (v | (v << 2)) & 0x33333333u;
        v = (v | (v << 1)) & 0x55555555u;
        return v;
    }

    /// <summary>Interleaves normalized 3D coordinates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Encode(float x, float y, float z)
    {
        const float scale = (1 << 10) - 1;
        uint xi = (uint)Math.Min(Math.Max(x * scale, 0f), scale);
        uint yi = (uint)Math.Min(Math.Max(y * scale, 0f), scale);
        uint zi = (uint)Math.Min(Math.Max(z * scale, 0f), scale);
        return (Part1By2(xi) << 2) | (Part1By2(yi) << 1) | Part1By2(zi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Part1By2(uint v)
    {
        v = (v | (v << 16)) & 0x030000FFu;
        v = (v | (v << 8)) & 0x0300F00Fu;
        v = (v | (v << 4)) & 0x030C30C3u;
        v = (v | (v << 2)) & 0x09249249u;
        return v;
    }
}
