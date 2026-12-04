#language slang 2025
module World3DGiUpsample;

import Core;
import SharedSampler;
import World3DSceneData;
import World3DGiCommon;

[GPURoot]
public struct SharedGiUpsampleRoot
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
    public GPUTextureId ReceiverOffsets;
    public GPUTextureId PrevMomentsTex;
    public GPUTextureId OutMomentsTex;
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

float surfaceWeightReblur(Texture2D<float> depthTex, Texture2D<float4> normalTex, Texture2D<float4> emissiveTex,
    int2 fullSize, int2 center, float centerDepth, float3 centerGeomN, int2 tap, out float3 tapGeomN)
{
    tapGeomN = centerGeomN;
    float tapDepth = depthTex.Load(int3(tap, 0));
    if (!(tapDepth > 0.0))
        return 0.0;
    float normA = normalTex.Load(int3(tap, 0)).a;
    float geomY = emissiveTex.Load(int3(tap, 0)).a;
    tapGeomN = decodeGeometryNormal(float2(normA, geomY));
    float cosine = dot(centerGeomN, tapGeomN);
    if (!(cosine >= 0.82))
        return 0.0;
    if (!voxel_same_surface_depth(depthTex, fullSize, center, tap, centerDepth, tapDepth))
        return 0.0;
    float n2 = saturate(cosine) * saturate(cosine);
    float n4 = n2 * n2;
    return n4 * n4;
}

// Match the full-rate resolve's one-pixel radius. Filter the horizon itself: the horizon of an
// averaged normal is not the average reflected visibility across a bevel.
float4 filterReceiver(SharedGiUpsampleRoot root, int2 p, int2 size, float depth, float3 normal, float3 geomNormal)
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
    float4 sum = float4(normal, gi_specular_horizon(reflect(normalize(ray), normal), geomNormal));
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
                sum += w * float4(n, gi_specular_horizon(reflect(incident, n), g));
                weight += w;
            }
        }
    }
    return sum / weight;
}

void loadForNormal(SharedGiUpsampleRoot root, int2 coord, float3 tapNormal, float3 perturbation,
    out float4 diffuse, out float4 specular)
{
    int3 texel = int3(coord, 0);
    diffuse = gpu_texture<Texture2D<float4>>(root.HalfDiffuseTex.index).Load(texel);
    specular = gpu_texture<Texture2D<float4>>(root.HalfSpecularTex.index).Load(texel);
    if ((root.InterleavedDiffuse & 2u) != 0u)
        return;
    float4 response = gpu_texture<Texture2D<float4>>(root.NormalResponseTex.index).Load(texel);
    float2 delta = voxel_normal_coords(perturbation, voxel_normal_axis(tapNormal));
    float2 gain = voxel_normal_gain(response, delta);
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
    float variance;
    bool isolated;
};

SpatialEstimate singleTap(SharedGiUpsampleRoot root, int2 h, float3 normal, float3 perturbation)
{
    SpatialEstimate s;
    loadForNormal(root, h, normal, perturbation, s.diffuse, s.specular);
    s.minD = s.maxD = s.diffuse;
    s.minS = s.maxS = s.specular;
    s.variance = 0.001;
    s.isolated = false;
    return s;
}

int2 receiverPixel(SharedGiUpsampleRoot root, int2 h)
{
    return int2(voxel_trace_receiver(uint2(h), root.FrameIndex, 1u, uint2(root.FullWidth, root.FullHeight), root.ReceiverOffsets));
}

struct ReceiverFootprint
{
    int2 base;
    int2 taps[4]; // Full pixels, in trace row-major order.
    float4 weights;
};

float segmentFraction(float p, float lo, float hi)
{
    // A collapsed row or column has only its first tap.
    return hi > lo ? saturate((p - lo) / (hi - lo)) : 0.0;
}

ReceiverFootprint receiverFootprint(SharedGiUpsampleRoot root, int2 pixel, int2 block, int2 ownTap, int2 maxH)
{
    ReceiverFootprint f;
    f.base = max(block - int2(pixel.x < ownTap.x ? 1 : 0, pixel.y < ownTap.y ? 1 : 0), int2(0));
    int2 hi = min(f.base + 1, maxH);
    float tx0, tx1, ty;
    if (root.ReceiverOffsets.index == WORLD3D_GI_INVALID_INDEX)
    {
        // The nominal lattice is separable; two corners determine all four receivers.
        uint2 size = uint2(root.FullWidth, root.FullHeight);
        f.taps[0] = int2(voxel_trace_coord_to_full_pixel(uint2(f.base), root.FrameIndex, 1u, size));
        f.taps[3] = int2(voxel_trace_coord_to_full_pixel(uint2(hi), root.FrameIndex, 1u, size));
        f.taps[1] = int2(f.taps[3].x, f.taps[0].y);
        f.taps[2] = int2(f.taps[0].x, f.taps[3].y);
        tx0 = tx1 = segmentFraction(pixel.x, f.taps[0].x, f.taps[3].x);
        ty = segmentFraction(pixel.y, f.taps[0].y, f.taps[3].y);
    }
    else
    {
        Texture2D<uint> offsets = gpu_texture<Texture2D<uint>>(root.ReceiverOffsets.index);
        float2 uv = (float2(f.base) + 1.0) / float2(root.HalfWidth, root.HalfHeight);
        uint4 codes = offsets.GatherRed(shared_sampler_nearest_clamp(), uv).wzxy;
        [unroll]
        for (int i = 0; i < 4; ++i)
        {
            int2 h = min(f.base + int2(i & 1, i >> 1), hi);
            f.taps[i] = int2(world3d_receiver_pixel(uint2(h), codes[i]));
        }

        // Each row can have different X spacing and can slope in Y. Bracket Y at the query's X.
        tx0 = segmentFraction(pixel.x, f.taps[0].x, f.taps[1].x);
        tx1 = segmentFraction(pixel.x, f.taps[2].x, f.taps[3].x);
        ty = segmentFraction(pixel.y, lerp(float(f.taps[0].y), float(f.taps[1].y), tx0),
            lerp(float(f.taps[2].y), float(f.taps[3].y), tx1));
    }
    f.weights = float4((1.0 - tx0) * (1.0 - ty), tx0 * (1.0 - ty), (1.0 - tx1) * ty, tx1 * ty);
    return f;
}

bool reconstruct(SharedGiUpsampleRoot root, uint2 pixel, float depth, float3 normal, float3 perturbation,
    bool gatherSingleTapStats, out SpatialEstimate s, out float rejectedWeight, out float4 preMoments)
{
    rejectedWeight = 0.0;
    preMoments = float4(0.0);
    bool reblurMode = (root.InterleavedDiffuse & 2u) != 0u;
    uint2 fullSize = uint2(root.FullWidth, root.FullHeight);
    uint2 halfSize = uint2(root.HalfWidth, root.HalfHeight);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float4> emissiveTex = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index);
    Texture2D<float4> preMomentsTex = gpu_texture<Texture2D<float4>>(root.NormalResponseTex.index);
    int2 block = int2(pixel >> 1u);
    int2 ownTap = receiverPixel(root, block);
    if (all(ownTap == int2(pixel)))
    {
        s = singleTap(root, block, normal, perturbation);
        if (reblurMode)
            preMoments = preMomentsTex.Load(int3(block, 0));
        if (gatherSingleTapStats)
        {
            int2 maxH = int2(halfSize) - 1;
            float wSum = 1.0;
            float4 pmSum = preMoments;
            float lum0 = gi_tonemap_luma(gi_luma(s.diffuse.rgb));
            float lumSum = lum0;
            float lumSqSum = lum0 * lum0;
            static const int2 crossOffs[4] = { int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
            [unroll]
            for (int i = 0; i < 4; ++i)
            {
                int2 nh = block + crossOffs[i];
                if (any(nh < 0) || any(nh > maxH))
                    continue;
                int2 nTap = receiverPixel(root, nh);
                float3 tapNormal;
                float sw = reblurMode
                    ? surfaceWeightReblur(depthTex, normalTex, emissiveTex, int2(fullSize), int2(pixel), depth, normal, nTap, tapNormal)
                    : surfaceWeight(depthTex, normalTex, int2(fullSize), int2(pixel), depth, normal, nTap, tapNormal);
                if (sw <= 0.0)
                    continue;
                float4 nd, ns;
                loadForNormal(root, nh, tapNormal, perturbation, nd, ns);
                if (reblurMode)
                    pmSum += preMomentsTex.Load(int3(nh, 0)) * sw;
                float nl = gi_tonemap_luma(gi_luma(nd.rgb));
                lumSum += nl * sw;
                lumSqSum += nl * nl * sw;
                wSum += sw;
                s.minD = min(s.minD, nd);
                s.maxD = max(s.maxD, nd);
                s.minS = min(s.minS, ns);
                s.maxS = max(s.maxS, ns);
            }
            float meanLum = lumSum / wSum;
            s.variance = max(0.0, (lumSqSum / wSum) - meanLum * meanLum);
            s.isolated = wSum <= 1.05;
            if (reblurMode)
                preMoments = pmSum / wSum;
        }
        return true;
    }

    int2 maxH = int2(halfSize) - 1;
    ReceiverFootprint f = receiverFootprint(root, int2(pixel), block, ownTap, maxH);

    s = (SpatialEstimate)0;
    s.minD = s.minS = float4(1e9);
    s.maxD = s.maxS = float4(-1e9);
    float weightSum = 0.0;
    float lumSum = 0.0;
    float lumSqSum = 0.0;
    float4 pmSum = float4(0.0);
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        float spatial = f.weights[i];
        if (spatial <= 0.0)
            continue;
        float3 tapNormal;
        float sw = reblurMode
            ? surfaceWeightReblur(depthTex, normalTex, emissiveTex, int2(fullSize), int2(pixel), depth, normal, f.taps[i], tapNormal)
            : surfaceWeight(depthTex, normalTex, int2(fullSize), int2(pixel), depth, normal, f.taps[i], tapNormal);
        float w = spatial * sw;
        if (w <= 0.0)
        {
            rejectedWeight += spatial;
            continue;
        }
        int2 coord = f.base + int2(i & 1, i >> 1);
        float4 diffuse, specular;
        loadForNormal(root, coord, tapNormal, perturbation, diffuse, specular);
        if (reblurMode)
            pmSum += preMomentsTex.Load(int3(coord, 0)) * w;
        float lum = gi_tonemap_luma(gi_luma(diffuse.rgb));
        lumSum += lum * w;
        lumSqSum += lum * lum * w;
        s.diffuse += diffuse * w;
        s.specular += specular * w;
        s.minD = min(s.minD, diffuse);
        s.maxD = max(s.maxD, diffuse);
        s.minS = min(s.minS, specular);
        s.maxS = max(s.maxS, specular);
        weightSum += w;
    }

    if (weightSum > 0.0)
    {
        // Diffuse alpha is visibility, not a filter weight. Reconstruct both RGBA signals on the same support.
        s.diffuse /= weightSum;
        s.specular /= weightSum;
        float meanLum = lumSum / weightSum;
        s.variance = max(0.0, (lumSqSum / weightSum) - meanLum * meanLum);
        if (reblurMode)
            preMoments = pmSum / weightSum;
        return true;
    }

    // Rescue a thin surface from the receiver's block or an edge neighbor, loading only the winner's radiance.
    rejectedWeight = 1.0;
    static const int2 neighbors[5] = { int2(0), int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
    int2 best = int2(0);
    float3 bestNormal = normal;
    float bestScore = 0.0;
    [unroll]
    for (int i = 0; i < 5; ++i)
    {
        int2 h = block + neighbors[i];
        if (any(h < 0) || any(h > maxH))
            continue;
        int2 cell = h - f.base;
        int2 tap;
        if (all(cell >= 0 && cell <= 1))
        {
            int j = cell.x + 2 * cell.y;
            if (f.weights[j] > 0.0) // Only positive-weight cells have already failed the surface gate.
                continue;
            tap = f.taps[j];
        }
        else
            tap = receiverPixel(root, h);
        float2 offset = float2(tap - int2(pixel));
        float3 tapNormal;
        float sw = reblurMode
            ? surfaceWeightReblur(depthTex, normalTex, emissiveTex, int2(fullSize), int2(pixel), depth, normal, tap, tapNormal)
            : surfaceWeight(depthTex, normalTex, int2(fullSize), int2(pixel), depth, normal, tap, tapNormal);
        float score = sw / (1.0 + dot(offset, offset));
        if (score > bestScore)
        {
            bestScore = score;
            best = h;
            bestNormal = tapNormal;
        }
    }

    if (bestScore <= 0.0)
    {
        if (root.InterleavedDiffuse == 0u)
            return false;

        int2 depthBest = int2(0);
        float3 depthBestNormal = normal;
        float depthBestScore = 0.0;
        [unroll]
        for (int i = 0; i < 5; ++i)
        {
            int2 h = block + neighbors[i];
            if (any(h < 0) || any(h > maxH))
                continue;
            int2 cell = h - f.base;
            int2 tap = all(cell >= 0 && cell <= 1) ? f.taps[cell.x + 2 * cell.y] : receiverPixel(root, h);
            float tapDepth = depthTex.Load(int3(tap, 0));
            if (!(tapDepth > 0.0) || abs(tapDepth - depth) > 0.015 * depth)
                continue;

            float2 offset = float2(tap - int2(pixel));
            float depthErr = abs(tapDepth - depth) / max(0.015 * depth, 1e-6);
            float score = (1.0 - depthErr) / (1.0 + dot(offset, offset));
            if (score > depthBestScore)
            {
                depthBestScore = score;
                depthBest = h;
                if (reblurMode)
                {
                    float normA = normalTex.Load(int3(tap, 0)).a;
                    float geomY = emissiveTex.Load(int3(tap, 0)).a;
                    depthBestNormal = decodeGeometryNormal(float2(normA, geomY));
                }
                else
                {
                    depthBestNormal = normalize(normalTex.Load(int3(tap, 0)).xyz * 2.0 - 1.0);
                }
            }
        }
        if (depthBestScore <= 0.0)
            return false;

        rejectedWeight = 0.75;
        s = singleTap(root, depthBest, depthBestNormal, perturbation);
        if (reblurMode)
            preMoments = preMomentsTex.Load(int3(depthBest, 0));
        return true;
    }
    s = singleTap(root, best, bestNormal, perturbation);
    if (reblurMode)
        preMoments = preMomentsTex.Load(int3(best, 0));
    return true;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    SharedGiUpsampleRoot root = gpu_load_root<SharedGiUpsampleRoot>();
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
    bool hasOutMoments = root.OutMomentsTex.index != WORLD3D_GI_INVALID_INDEX && root.OutMomentsTex.index != 0u;
    float depth = depthTex.Load(p);
    if (!(depth > 0.0))
    {
        outD[pixel] = float4(0.0, 0.0, 0.0, 1.0);
        outS[pixel] = float4(0.0);
        outGeometry[pixel] = float4(0.0);
        if (hasOutMoments)
            gpu_texture<RWTexture2D<float4>>(root.OutMomentsTex.index)[pixel] = float4(0.0);
        return;
    }

    bool reblurMode = (root.InterleavedDiffuse & 2u) != 0u;
    float4 normalSample = normalTex.Load(p);
    float3 normal = normalize(normalSample.xyz * 2.0 - 1.0);
    float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(p).a;
    float3 geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
    float4 receiver = filterReceiver(root, int2(pixel), int2(size), depth, normal, geomNormal);
    float logDepth = log2(depth);
    SpatialEstimate s;
    float rejectedWeight;
    float4 preMoments;
    bool supported = reconstruct(root, pixel, depth, reblurMode ? geomNormal : normal, receiver.xyz - geomNormal,
        root.InterleavedDiffuse != 0u && hasOutMoments, s, rejectedWeight, preMoments);
    float noise = root.InterleavedDiffuse != 0u ? gi_unpack_diffuse_noise(s.specular) : 0.0;
    if (reblurMode)
        noise = max(noise, preMoments.w);
    else
    {
        s.specular.rgb *= receiver.w;
        s.minS.rgb *= receiver.w;
        s.maxS.rgb *= receiver.w;
    }

    float spatialLum = gi_tonemap_luma(gi_luma(s.diffuse.rgb));
    float preSpatialVar = reblurMode ? (max(preMoments.y, 0.0) + max(preMoments.z, 0.0) * 1.5) : 0.0;
    float rawVarFloor = root.InterleavedDiffuse != 0u ? (noise * (0.04 * spatialLum * spatialLum + 0.002)) : 0.0;
    float outM1 = spatialLum;
    float outM2 = spatialLum * spatialLum;
    float outHistLen = 1.0;
    float outVar = supported ? max(max(s.variance, preSpatialVar), rawVarFloor) : 0.002;

    bool partialFootprint = !supported || rejectedWeight > 0.0;
    uint age = 0u;
    bool usedHistory = false;
    if (root.TemporalBlendAlpha < 0.999)
    {
        GiHistoryTextures prev = { root.MotionTex, root.MaterialTex, root.PrevHistoryDiffuseTex, root.PrevHistorySpecularTex, root.PrevGeometryTex };
        GiHistorySample h;
        GiHistoryMomentsSample prevMom;
        if (reblurMode)
        {
            if (gi_try_sample_history_reblur(prev, root.PrevMomentsTex, pixel, size, logDepth, geomNormal, true, partialFootprint ? 2u : 3u, h, prevMom))
            {
                usedHistory = true;
                float coverage = supported ? (partialFootprint ? max(saturate(1.0 - rejectedWeight), 0.25) : 1.0) : 0.0;
                float slowAlphaFloor = root.TemporalBlendAlpha < 0.15 ? min(root.TemporalBlendAlpha * 0.5, 1.0 / 32.0) : root.TemporalBlendAlpha;
                float maxSlow = min(48.0, rcp(max(slowAlphaFloor, 1.0 / 48.0)));

                float fastLen = min(prevMom.histLen + coverage, 6.0);
                float fastAlpha = max(1.0 / 6.0, rcp(max(fastLen, 1.0)));
                float4 fastDiff = lerp(h.specular, s.diffuse, coverage * fastAlpha);

                float fastLum = gi_tonemap_luma(gi_luma(fastDiff.rgb));
                float slowLum = gi_tonemap_luma(gi_luma(h.diffuse.rgb));
                float lumDelta = abs(fastLum - slowLum) / max(0.06, max(fastLum, slowLum));
                float colDelta = length(fastDiff.rgb - h.diffuse.rgb) / max(0.08, max(length(fastDiff.rgb), length(h.diffuse.rgb)));
                float changeSignal = smoothstep(0.22, 0.70, max(lumDelta, colDelta * 0.85)) * saturate((prevMom.histLen - 2.0) / 4.0);

                float effPrevLen = lerp(min(prevMom.histLen, maxSlow), min(prevMom.histLen, 3.0), changeSignal);
                float histLen = coverage > 0.0 ? min(effPrevLen + coverage, maxSlow) : max(1.0, effPrevLen);
                float alphaSlow = max(lerp(slowAlphaFloor, root.TemporalBlendAlpha, changeSignal), rcp(max(histLen, 1.0)));

                float3 currRgb = s.diffuse.rgb;
                if (histLen >= 4.0 && changeSignal < 0.25)
                {
                    float slowL = gi_luma(h.diffuse.rgb);
                    float currL = gi_luma(currRgb);
                    float maxAllowedL = max(slowL * 5.0 + 0.08, 0.15);
                    if (currL > maxAllowedL)
                        currRgb *= maxAllowedL / currL;
                }
                s.diffuse = lerp(h.diffuse, float4(currRgb, s.diffuse.a), coverage * alphaSlow);
                s.specular = fastDiff;
                age = supported ? 0u : (h.carriedFrames + 1u);
                supported = true;

                float momAlpha = coverage * max(0.2, rcp(max(histLen, 1.0)));
                outM1 = lerp(prevMom.moments.x, spatialLum, momAlpha);
                outM2 = lerp(prevMom.moments.y, spatialLum * spatialLum, momAlpha);
                float tempVar = max(0.0, outM2 - outM1 * outM1);
                outHistLen = histLen;
                float lowHist = saturate(1.0 - (histLen - 1.0) / 5.0);
                float chromaVarFloor = max(preMoments.z, 0.0) * 1.25;
                float steadyVar = max(tempVar, chromaVarFloor);
                float spatialVarEst = max(s.variance, preSpatialVar);
                outVar = lerp(steadyVar, max(spatialVarEst, steadyVar), lowHist);
                outVar = max(outVar, rawVarFloor * max(lowHist, 0.15));
            }
        }
        else if (gi_try_sample_history_with_moments(prev, root.PrevMomentsTex, pixel, size, logDepth, normal, true, partialFootprint ? 2u : 3u, h, prevMom))
        {
            if (partialFootprint)
            {
                bool stochasticEdge = supported && root.InterleavedDiffuse != 0u;
                float coverage = supported ? (stochasticEdge ? max(saturate(1.0 - rejectedWeight), 0.25) : saturate(1.0 - rejectedWeight)) : 0.0;
                float histLen = coverage > 0.0 ? min(prevMom.histLen + coverage, 32.0) : max(1.0, prevMom.histLen);
                float alphaD = hasOutMoments ? max(root.TemporalBlendAlpha, rcp(histLen)) : root.TemporalBlendAlpha;
                float alphaS = 1.0 - gi_specular_retention(1.0 - alphaD, h.roughness);
                s.diffuse = lerp(h.diffuse, s.diffuse, coverage * alphaD);
                s.specular.rgb = lerp(h.specular.rgb, s.specular.rgb, coverage * alphaS);
                s.specular.a = coverage > 0.0 ? s.specular.a : h.specular.a;
                age = stochasticEdge ? 0u : (h.carriedFrames + 1u);
                supported = true;

                float momAlpha = coverage * max(0.2, rcp(histLen));
                outM1 = lerp(prevMom.moments.x, spatialLum, momAlpha);
                outM2 = lerp(prevMom.moments.y, spatialLum * spatialLum, momAlpha);
                float tempVar = max(0.0, outM2 - outM1 * outM1);
                outHistLen = histLen;
                outVar = histLen < 4.0 ? lerp(s.variance, tempVar, saturate((histLen - 1.0) / 3.0)) : tempVar;
                if (histLen < 4.0)
                    outVar = max(outVar, rawVarFloor * saturate(1.0 - (histLen - 1.0) / 3.0));
            }
            else
            {
                float histLen = min(prevMom.histLen + 1.0, 32.0);
                float alphaD = hasOutMoments ? max(root.TemporalBlendAlpha, rcp(histLen)) : root.TemporalBlendAlpha;
                if (s.isolated && root.InterleavedDiffuse != 0u)
                {
                    float alphaIso = min(alphaD, max(root.TemporalBlendAlpha, 0.08));
                    float alphaS = 1.0 - gi_specular_retention(1.0 - alphaIso, h.roughness);
                    s.diffuse = lerp(h.diffuse, s.diffuse, alphaIso);
                    s.specular.rgb = lerp(h.specular.rgb, s.specular.rgb, alphaS);
                }
                else
                {
                    gi_blend_history(h, alphaD, root.InterleavedDiffuse != 0u, noise, s.minD, s.maxD, s.minS, s.maxS, s.diffuse, s.specular);
                }
                float momAlpha = max(0.2, rcp(histLen));
                outM1 = lerp(prevMom.moments.x, spatialLum, momAlpha);
                outM2 = lerp(prevMom.moments.y, spatialLum * spatialLum, momAlpha);
                float tempVar = max(0.0, outM2 - outM1 * outM1);
                outHistLen = histLen;
                outVar = histLen < 4.0 ? lerp(s.variance, tempVar, saturate((histLen - 1.0) / 3.0)) : tempVar;
                if (histLen < 4.0)
                    outVar = max(outVar, rawVarFloor * saturate(1.0 - (histLen - 1.0) / 3.0));
            }
        }
    }
    if (reblurMode && !usedHistory)
        s.specular = s.diffuse;
    if (hasOutMoments)
        gpu_texture<RWTexture2D<float4>>(root.OutMomentsTex.index)[pixel] = float4(outM1, outM2, outHistLen, outVar);
    outGeometry[pixel] = supported ? gi_pack_receiver(reblurMode ? geomNormal : normal, logDepth, age) : float4(0.0);
    outD[pixel] = s.diffuse;
    outS[pixel] = s.specular;
}
