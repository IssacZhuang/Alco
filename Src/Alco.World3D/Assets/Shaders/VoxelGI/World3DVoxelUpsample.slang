#language slang 2025
module World3DVoxelUpsample;

import Core;
import World3DSceneData;

[GPURoot]
public struct VoxelUpsampleRoot
{
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId HalfDiffuseTex;
    public GPUTextureId HalfSpecularTex;
    public GPUTextureId OutDiffuseTex;
    public GPUTextureId OutSpecularTex;
    public uint FullWidth;
    public uint FullHeight;
    public uint HalfWidth;
    public uint HalfHeight;
    public uint FrameIndex;
    public uint Reserved0;
};

bool agreesWithDepth(Texture2D<float> depthTex, int2 p, int2 fullSize, float expected, float tolerance)
{
    if (expected <= 0.0 || any(p < 0) || any(p >= fullSize))
        return false;
    float depth = depthTex.Load(int3(p, 0));
    return depth > 0.0 && abs(depth - expected) <= tolerance;
}

// Rasterized reverse-Z is affine over a triangle in screen space. For a large depth change,
// require another on-screen depth on the same line; widening the depth tolerance at an edge leaks light.
bool followsDepthSlope(Texture2D<float> depthTex, int2 fullSize, int2 center, int2 tap,
    float centerDepth, float tapDepth, float tolerance)
{
    int2 delta = tap - center;
    int2 extent = abs(delta);
    int span = max(extent.x, extent.y);
    float dz = tapDepth - centerDepth;
    if (span > 1 && (extent.x == 0 || extent.y == 0 || extent.x == extent.y))
    {
        float t = rcp(float(span));
        return agreesWithDepth(depthTex, center + clamp(delta, int2(-1), int2(1)), fullSize,
            centerDepth + dz * t, tolerance * t);
    }
    // No interior integer center: either end can corroborate the slope, including at silhouettes.
    if (agreesWithDepth(depthTex, center - delta, fullSize, centerDepth - dz, tolerance))
        return true;
    return agreesWithDepth(depthTex, tap + delta, fullSize, tapDepth + dz, tolerance);
}

float surfaceWeight(Texture2D<float> depthTex, Texture2D<float4> normalTex, int2 fullSize,
    int2 center, float centerDepth, float3 centerNormal, int2 tap)
{
    float tapDepth = depthTex.Load(int3(tap, 0));
    if (!(tapDepth > 0.0))
        return 0.0;
    float3 tapNormal = normalize(normalTex.Load(int3(tap, 0)).xyz * 2.0 - 1.0);
    float cosine = dot(centerNormal, tapNormal);
    if (!(cosine >= 0.8))
        return 0.0;

    float tolerance = min(centerDepth, tapDepth) * 0.01;
    if (abs(tapDepth - centerDepth) > tolerance)
    {
        if (!followsDepthSlope(depthTex, fullSize, center, tap, centerDepth, tapDepth, tolerance))
            return 0.0;
    }

    float n2 = saturate(cosine) * saturate(cosine);
    float n4 = n2 * n2;
    return n4 * n4;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    VoxelUpsampleRoot root = gpu_load_root<VoxelUpsampleRoot>();
    uint2 fullSize = uint2(root.FullWidth, root.FullHeight);
    uint2 halfSize = uint2(root.HalfWidth, root.HalfHeight);
    if (any(id.xy >= fullSize))
        return;

    int3 fullInt = int3(int2(id.xy), 0);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float4> halfDiff = gpu_texture<Texture2D<float4>>(root.HalfDiffuseTex.index);
    Texture2D<float4> halfSpec = gpu_texture<Texture2D<float4>>(root.HalfSpecularTex.index);
    RWTexture2D<float4> outDiff = gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index);
    RWTexture2D<float4> outSpec = gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index);

    float depth = depthTex.Load(fullInt);
    if (!(depth > 0.0))
    {
        outDiff[id.xy] = float4(0.0, 0.0, 0.0, 1.0);
        outSpec[id.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    uint2 block = id.xy >> 1u;
    if (all(voxel_trace_coord_to_full_pixel(block, root.FrameIndex, 1u, fullSize) == id.xy))
    {
        outDiff[id.xy] = halfDiff.Load(int3(block, 0));
        outSpec[id.xy] = halfSpec.Load(int3(block, 0));
        return;
    }

    float3 normal = normalize(normalTex.Load(fullInt).xyz * 2.0 - 1.0);
    int2 maxH = int2(halfSize) - 1;
    int2 base;
    float2 fraction;
    voxel_trace_footprint(float2(id.xy), root.FrameIndex, 1u, fullSize, maxH, base, fraction);

    float4 accumDiff = float4(0.0);
    float4 accumSpec = float4(0.0);
    float weightSum = 0.0;
    [unroll]
    for (int y = 0; y < 2; ++y)
    {
        [unroll]
        for (int x = 0; x < 2; ++x)
        {
            float spatial = (x == 0 ? 1.0 - fraction.x : fraction.x) * (y == 0 ? 1.0 - fraction.y : fraction.y);
            if (spatial <= 0.0)
                continue;
            int2 h = min(base + int2(x, y), maxH);
            int2 tap = int2(voxel_trace_coord_to_full_pixel(uint2(h), root.FrameIndex, 1u, fullSize));
            float w = spatial * surfaceWeight(depthTex, normalTex, int2(fullSize), int2(id.xy), depth, normal, tap);
            if (w <= 0.0)
                continue;
            accumDiff += halfDiff.Load(int3(h, 0)) * w;
            accumSpec += halfSpec.Load(int3(h, 0)) * w;
            weightSum += w;
        }
    }

    if (weightSum > 0.0)
    {
        // Diffuse alpha is visibility, not a filter weight. Reconstruct both RGBA signals on the same support.
        outDiff[id.xy] = accumDiff / weightSum;
        outSpec[id.xy] = accumSpec / weightSum;
        return;
    }

    // A thin or oblique surface can miss the bracketing taps. Only on failure, try the four blocks
    // sharing an edge with the receiver's block, loading radiance only for the best verified match.
    static const int2 neighbors[4] = { int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
    int2 rejectedLo = min(base + int2(fraction.x == 1.0 ? 1 : 0, fraction.y == 1.0 ? 1 : 0), maxH);
    int2 rejectedHi = min(base + int2(fraction.x > 0.0 ? 1 : 0, fraction.y > 0.0 ? 1 : 0), maxH);
    int2 best = int2(0);
    float bestScore = 0.0;
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        int2 h = int2(block) + neighbors[i];
        if (any(h < 0) || any(h > maxH) || all(h >= rejectedLo && h <= rejectedHi))
            continue;
        int2 tap = int2(voxel_trace_coord_to_full_pixel(uint2(h), root.FrameIndex, 1u, fullSize));
        float2 offset = float2(tap - int2(id.xy));
        float score = surfaceWeight(depthTex, normalTex, int2(fullSize), int2(id.xy), depth, normal, tap)
            / (1.0 + dot(offset, offset));
        if (score > bestScore)
        {
            bestScore = score;
            best = h;
        }
    }

    if (bestScore > 0.0)
    {
        outDiff[id.xy] = halfDiff.Load(int3(best, 0));
        outSpec[id.xy] = halfSpec.Load(int3(best, 0));
        return;
    }
    // No evidence for indirect light, sky visibility, or a valid specular sample on this receiver.
    outDiff[id.xy] = float4(0.0);
    outSpec[id.xy] = float4(0.0);
}
