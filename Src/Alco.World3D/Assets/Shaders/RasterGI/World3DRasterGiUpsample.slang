#language slang 2025
module World3DRasterGiUpsample;

import Core;
import World3DSceneData;
import World3DVoxelCommon;

[GPURoot]
public struct RasterGiUpsampleRoot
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
    public GPUTextureId EmissiveTex;
    public GPUTextureId NormalResponseTex;
    public GPUTextureId MotionTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId PrevHistoryDiffuseTex;
    public GPUTextureId PrevHistorySpecularTex;
    public GPUTextureId PrevGeometryTex;
    public GPUTextureId OutGeometryTex;
    public float TemporalBlendAlpha;
    public GPUBufferView Views;
    public uint InterleavedDiffuse;
};

float surfaceWeight(Texture2D<float> depthTex, Texture2D<float4> normalTex, int2 fullSize,
    int2 center, float centerDepth, float3 centerNormal, int2 tap, out float3 tapNormal)
{
    tapNormal = centerNormal;
    float tapDepth = depthTex.Load(int3(tap, 0));
    if (!(tapDepth > 0.0))
        return 0.0;
    tapNormal = normalize(normalTex.Load(int3(tap, 0)).xyz * 2.0 - 1.0);
    float cosine = dot(centerNormal, tapNormal);
    if (!(cosine >= 0.8))
        return 0.0;

    if (!voxel_same_surface_depth(depthTex, fullSize, center, tap, centerDepth, tapDepth))
        return 0.0;

    float n2 = saturate(cosine) * saturate(cosine);
    float n4 = n2 * n2;
    return n4 * n4;
}

// Match the full-rate resolve's one-pixel radius. Filter the horizon itself: the horizon of an
// averaged normal is not the average reflected visibility across a bevel.
float4 filterReceiver(RasterGiUpsampleRoot root, int2 p, int2 size, float depth, float3 normal, float3 geomNormal)
{
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float4> emissiveTex = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index);
    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    float2 ndcStep = float2(2.0, -2.0) * view.ViewportSizeInvSize.zw;
    float2 ndc = (float2(p) + 0.5) * ndcStep + float2(-1.0, 1.0);
    float3 ray = mul(float4(ndc, 1.0, 1.0), view.CameraInvVP).xyz;
    float3 dx = ndcStep.x * view.CameraInvVP[0].xyz;
    float3 dy = ndcStep.y * view.CameraInvVP[1].xyz;
    float4 sum = float4(normal, voxel_specular_horizon(reflect(normalize(ray), normal), geomNormal));
    float weight = 1.0;
    [unroll]
    for (int y = -1; y <= 1; ++y)
    {
        [unroll]
        for (int x = -1; x <= 1; ++x)
        {
            if (x == 0 && y == 0)
                continue;
            int3 tap = int3(clamp(p + int2(x, y), int2(0), size - 1), 0);
            float z = depthTex.Load(tap);
            if (!(abs(z - depth) <= 0.01 * depth))
                continue;
            float4 encoded = normalTex.Load(tap);
            float3 n = normalize(encoded.xyz * 2.0 - 1.0);
            float cosine = dot(n, normal);
            if (cosine >= 0.8)
            {
                float w = 0.75 * pow(saturate(cosine), 12.0);
                float3 g = decodeGeometryNormal(float2(encoded.a, emissiveTex.Load(tap).a));
                int2 offset = tap.xy - p;
                float3 incident = normalize(ray + dx * float(offset.x) + dy * float(offset.y));
                sum += w * float4(n, voxel_specular_horizon(reflect(incident, n), g));
                weight += w;
            }
        }
    }
    return sum / weight;
}

void loadForNormal(RasterGiUpsampleRoot root, int2 coord, float3 tapNormal, float3 perturbation,
    out float4 diffuse, out float4 specular)
{
    int3 texel = int3(coord, 0);
    float4 response = gpu_texture<Texture2D<float4>>(root.NormalResponseTex.index).Load(texel);
    float2 delta = voxel_normal_coords(perturbation, voxel_normal_axis(tapNormal));
    float2 gain = voxel_normal_gain(response, delta);
    diffuse = gpu_texture<Texture2D<float4>>(root.HalfDiffuseTex.index).Load(texel);
    specular = gpu_texture<Texture2D<float4>>(root.HalfSpecularTex.index).Load(texel);
    diffuse.rgb *= gain.x;
    specular.rgb *= gain.y;
}

struct SpatialEstimate
{
    float4 diffuse;
    float4 specular;
    float4 minD;
    float4 maxD;
    float4 minS;
    float4 maxS;
};

SpatialEstimate singleTap(RasterGiUpsampleRoot root, int2 h, float3 normal, float3 perturbation)
{
    SpatialEstimate s;
    loadForNormal(root, h, normal, perturbation, s.diffuse, s.specular);
    s.minD = s.maxD = s.diffuse;
    s.minS = s.maxS = s.specular;
    return s;
}

bool reconstruct(RasterGiUpsampleRoot root, uint2 pixel, float depth, float3 normal, float3 perturbation,
    out SpatialEstimate s, out float rejectedWeight)
{
    rejectedWeight = 0.0;
    uint2 fullSize = uint2(root.FullWidth, root.FullHeight);
    uint2 halfSize = uint2(root.HalfWidth, root.HalfHeight);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    uint2 block = pixel >> 1u;
    if (all(voxel_trace_coord_to_full_pixel(block, root.FrameIndex, 1u, fullSize) == pixel))
    {
        s = singleTap(root, int2(block), normal, perturbation);
        return true;
    }

    int2 maxH = int2(halfSize) - 1;
    int2 base;
    float2 fraction;
    voxel_half_trace_footprint(float2(pixel), root.FrameIndex, fullSize, maxH, base, fraction);

    s = (SpatialEstimate)0;
    s.minD = s.minS = float4(1e9);
    s.maxD = s.maxS = float4(-1e9);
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
            float3 tapNormal;
            float w = spatial * surfaceWeight(depthTex, normalTex, int2(fullSize), int2(pixel), depth, normal, tap, tapNormal);
            if (w <= 0.0)
            {
                rejectedWeight += spatial;
                continue;
            }
            float4 diffuse, specular;
            loadForNormal(root, h, tapNormal, perturbation, diffuse, specular);
            s.diffuse += diffuse * w;
            s.specular += specular * w;
            s.minD = min(s.minD, diffuse);
            s.maxD = max(s.maxD, diffuse);
            s.minS = min(s.minS, specular);
            s.maxS = max(s.maxS, specular);
            weightSum += w;
        }
    }

    if (weightSum > 0.0)
    {
        // Diffuse alpha is visibility, not a filter weight. Reconstruct both RGBA signals on the same support.
        s.diffuse /= weightSum;
        s.specular /= weightSum;
        return true;
    }

    // A thin or oblique surface can miss the bracketing taps. Only on failure, try the four blocks
    // sharing an edge with the receiver's block, loading radiance only for the best verified match.
    rejectedWeight = 1.0;
    static const int2 neighbors[4] = { int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
    int2 rejectedLo = min(base + int2(fraction.x == 1.0 ? 1 : 0, fraction.y == 1.0 ? 1 : 0), maxH);
    int2 rejectedHi = min(base + int2(fraction.x > 0.0 ? 1 : 0, fraction.y > 0.0 ? 1 : 0), maxH);
    int2 best = int2(0);
    float3 bestNormal = normal;
    float bestScore = 0.0;
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        int2 h = int2(block) + neighbors[i];
        if (any(h < 0) || any(h > maxH) || all(h >= rejectedLo && h <= rejectedHi))
            continue;
        int2 tap = int2(voxel_trace_coord_to_full_pixel(uint2(h), root.FrameIndex, 1u, fullSize));
        float2 offset = float2(tap - int2(pixel));
        float3 tapNormal;
        float score = surfaceWeight(depthTex, normalTex, int2(fullSize), int2(pixel), depth, normal, tap, tapNormal)
            / (1.0 + dot(offset, offset));
        if (score > bestScore)
        {
            bestScore = score;
            best = h;
            bestNormal = tapNormal;
        }
    }

    if (bestScore <= 0.0)
        return false;
    s = singleTap(root, best, bestNormal, perturbation);
    return true;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    RasterGiUpsampleRoot root = gpu_load_root<RasterGiUpsampleRoot>();
    uint2 size = uint2(root.FullWidth, root.FullHeight);
    uint2 pixel = id.xy;
    if (any(pixel >= size))
        return;

    int3 p = int3(pixel, 0);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    RWTexture2D<float4> outD = gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index);
    RWTexture2D<float4> outS = gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index);
    RWTexture2D<float4> outGeometry = gpu_texture<RWTexture2D<float4>>(root.OutGeometryTex.index);
    float depth = depthTex.Load(p);
    if (!(depth > 0.0))
    {
        outD[pixel] = float4(0.0, 0.0, 0.0, 1.0);
        outS[pixel] = float4(0.0);
        outGeometry[pixel] = float4(0.0);
        return;
    }

    float4 normalSample = normalTex.Load(p);
    float3 normal = normalize(normalSample.xyz * 2.0 - 1.0);
    float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(p).a;
    float3 geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
    float4 receiver = filterReceiver(root, int2(pixel), int2(size), depth, normal, geomNormal);
    float logDepth = log2(depth);
    SpatialEstimate s;
    float rejectedWeight;
    bool supported = reconstruct(root, pixel, depth, normal, receiver.xyz - geomNormal, s, rejectedWeight);
    s.specular.rgb *= receiver.w;
    s.minS.rgb *= receiver.w;
    s.maxS.rgb *= receiver.w;
    bool partialFootprint = !supported || rejectedWeight > 0.0;
    uint age = 0u;
    if (root.TemporalBlendAlpha < 0.999)
    {
        VoxelHistoryTextures prev = { root.MotionTex, root.MaterialTex, root.PrevHistoryDiffuseTex, root.PrevHistorySpecularTex, root.PrevGeometryTex };
        VoxelHistorySample h;
        if (voxel_try_sample_history(prev, pixel, size, logDepth, normal, true, partialFootprint ? 2u : 3u, h))
        {
            if (partialFootprint)
            {
                // Renormalizing a one-sided footprint to 100% mistakes extrapolation for a lighting
                // change. Only its covered fraction supplies new evidence; a hole carries history alone.
                float coverage = supported ? saturate(1.0 - rejectedWeight) : 0.0;
                float alphaS = 1.0 - voxel_specular_retention(1.0 - root.TemporalBlendAlpha, h.roughness);
                s.diffuse = lerp(h.diffuse, s.diffuse, coverage * root.TemporalBlendAlpha);
                s.specular.rgb = lerp(h.specular.rgb, s.specular.rgb, coverage * alphaS);
                s.specular.a = coverage > 0.0 ? s.specular.a : h.specular.a;
                age = h.carriedFrames + 1u;
                supported = true;
            }
            else
            {
                voxel_blend_history(h, root.TemporalBlendAlpha, root.InterleavedDiffuse != 0u, s.minD, s.maxD, s.minS, s.maxS, s.diffuse, s.specular);
            }
        }
    }
    outGeometry[pixel] = supported ? voxel_pack_receiver(normal, logDepth, age) : float4(0.0);
    outD[pixel] = s.diffuse;
    outS[pixel] = s.specular;
}
