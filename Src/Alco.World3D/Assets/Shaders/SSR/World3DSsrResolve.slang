#language slang 2025
module World3DSsrResolve;

import Core;
import World3DSceneData;

[GPURoot]
public struct SsrResolveRoot
{
    public GPUBufferView Views;
    public GPUTextureId RawColorTex;
    public GPUTextureId MetaTex;
    public GPUTextureId NormalTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId DepthTex;
    public GPUTextureId MotionTex;
    public GPUTextureId GeometryInTex;
    public GPUTextureId GeometryOutTex;
    public GPUTextureId HistoryInTex;
    public GPUTextureId HistoryOutTex;
    public uint TraceWidth;
    public uint TraceHeight;
    public float TemporalBlend;
    public uint HistoryValid;
};

float ssrLuma(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

float3 ssrToTonemap(float3 c)
{
    float3 clamped = max(c, float3(0.0));
    return clamped / (1.0 + ssrLuma(clamped));
}

float3 ssrFromTonemap(float3 c)
{
    return c / max(1.0 - ssrLuma(c), 1e-3);
}

static const int SSR_GROUP = 8;
static const int SSR_HALO = 2;
static const int SSR_TILE = SSR_GROUP + 2 * SSR_HALO;
groupshared float4 sGeometry[SSR_TILE * SSR_TILE]; // World normal, reverse-Z.
groupshared float4 sSignal[SSR_TILE * SSR_TILE];   // Tonemapped radiance, hit confidence.
groupshared uint sHasHit;

void ssrLoadTile(SsrResolveRoot root, SsrTraceGrid grid, int2 dims, int2 origin, uint lane)
{
    Texture2D<float4> raw = gpu_texture<Texture2D<float4>>(root.RawColorTex.index);
    Texture2D<float4> normals = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float> depths = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    if (lane == 0u)
        sHasHit = 0u;
    bool hasHit = false;
    for (uint i = lane; i < SSR_TILE * SSR_TILE; i += SSR_GROUP * SSR_GROUP)
    {
        int2 tc = origin + int2(i % SSR_TILE, i / SSR_TILE) - SSR_HALO;
        float4 geometry = 0.0, signal = 0.0;
        if (all(tc >= 0) && all(tc < dims))
        {
            int3 full = int3(grid.receiver(tc), 0);
            float depth = depths.Load(full);
            if (depth > 0.0)
            {
                geometry = float4(normalize(normals.Load(full).xyz * 2.0 - 1.0), depth);
                float4 hit = raw.Load(int3(tc, 0));
                signal = float4(hit.a > 0.001 ? ssrToTonemap(hit.rgb) : float3(0.0), hit.a);
                hasHit = hasHit || hit.a > 0.0;
            }
        }
        sGeometry[i] = geometry;
        sSignal[i] = signal;
    }
    GroupMemoryBarrierWithGroupSync();
    if (hasHit)
        InterlockedOr(sHasHit, 1u);
    GroupMemoryBarrierWithGroupSync();
}

struct SsrMoments
{
    float4 first;
    float4 second;
    float colorWeight;
    float geometryWeight;

    [mutating]
    void add(float4 signal, float weight)
    {
        float cw = signal.a > 0.001 ? signal.a * weight : 0.0;
        float4 weighted = signal * float4(cw.xxx, weight);
        first += weighted;
        second += weighted * signal;
        colorWeight += cw;
        geometryWeight += weight;
    }

    float4 invWeights()
    {
        float colorInv = colorWeight > 1e-5 ? rcp(colorWeight) : 0.0;
        return float4(colorInv.xxx, rcp(geometryWeight));
    }
};

void ssrAddTap(inout SsrMoments moments, int tap, float spatialWeight, float3 normal, float linearZ,
    float nearPlane, float invDepthTol, float normExp)
{
    float4 g = sGeometry[tap];
    if (g.w <= 0.0)
        return;
    float depthWeight = exp(-abs(nearPlane / max(g.w, 1e-6) - linearZ) * invDepthTol);
    float normalWeight = pow(saturate(dot(normal, g.xyz)), normExp);
    moments.add(sSignal[tap], spatialWeight * depthWeight * normalWeight);
}

bool ssrCrossAgrees(SsrMoments cross, float4 previous)
{
    float4 inv = cross.invWeights();
    float4 mean = cross.first * inv;
    float4 variance = cross.second * inv - mean * mean;
    // The test is per channel: an equal-luminance color change is still a reflection change.
    float4 tolerance = float4(0.025 + 0.05 * mean.rgb, 0.07);
    return all(variance <= tolerance * tolerance) && all(abs(previous - mean) <= tolerance);
}

struct SsrHistorySample
{
    float3 normal;
    float4 color;
    float support;
};

bool ssrTryGather(SsrResolveRoot root, int2 dims, int2 fullDims, float2 uv, float expectedLogDepth, float3 normal,
    bool readColor, float expectedHitDistance, out SsrHistorySample sample)
{
    sample = (SsrHistorySample)0;
    if (!(all(uv >= 0.0) && all(uv < 1.0)))
        return false;

    Texture2D<float4> geometry = gpu_texture<Texture2D<float4>>(root.GeometryInTex.index);
    SsrTraceGrid grid = ssr_trace_grid(fullDims, dims);
    float2 p = grid.tracePosition(uv * float2(fullDims) - 0.5);
    int2 base = int2(floor(p));
    float2 f = frac(p);
    float sum = 0.0;
    [unroll]
    for (int y = 0; y < 2; ++y)
    {
        [unroll]
        for (int x = 0; x < 2; ++x)
        {
            float w = (x == 0 ? 1.0 - f.x : f.x) * (y == 0 ? 1.0 - f.y : f.y);
            if (w <= 0.0)
                continue;
            int3 tap = int3(clamp(base + int2(x, y), int2(0), dims - 1), 0);
            float4 g = geometry.Load(tap);
            float3 n = decodeGeometryNormal(g.xy);
            if (g.z > 0.0 || !world3d_history_geometry_matches(g.z, expectedLogDepth, n, normal))
                continue;
            if (readColor)
            {
                if (g.w <= 0.0 || (expectedHitDistance > 0.0 &&
                    abs(g.w - expectedHitDistance) > max(0.1, expectedHitDistance * 0.05)))
                    continue;
                sample.color += gpu_texture<Texture2D<float4>>(root.HistoryInTex.index).Load(tap) * w;
            }
            sample.normal += n * w;
            sum += w;
        }
    }
    if (sum < 0.25)
        return false;
    sample.normal = normalize(sample.normal);
    sample.color /= sum;
    sample.support = sum;
    return true;
}

float3 ssrEyePosition(World3DView view, float2 uv, float depth)
{
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 pos = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    return pos.xyz / pos.w;
}

bool ssrTryHistory(SsrResolveRoot root, World3DView view, int2 dims, int2 receiver, float2 uv,
    float depth, float4 material, float3 normal, float4 hit, out float2 previousUv, out float4 color, out float support)
{
    Texture2D<float2> motion = gpu_texture<Texture2D<float2>>(root.MotionTex.index);
    previousUv = uv + motion.Load(int3(receiver, 0));
    color = float4(0.0);
    support = 0.0;
    float receiverLogZ;
    if (!world3d_try_previous_log_depth(material.a, log2(depth), receiverLogZ) ||
        !(all(previousUv >= 0.0) && all(previousUv < 1.0)))
        return false;

    int2 fullDims = int2(view.ViewportSizeInvSize.xy);
    int3 hitPixel = int3(clamp(int2(hit.xy * float2(fullDims)), int2(0), fullDims - 1), 0);
    float hitDepth = gpu_texture<Texture2D<float>>(root.DepthTex.index).Load(hitPixel);
    float hitDepthCode = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(hitPixel).a;
    float hitLogZ;
    if (!(hitDepth > 0.0) || !world3d_try_previous_log_depth(hitDepthCode, log2(hitDepth), hitLogZ))
        return false;
    float2 previousHitUv = hit.xy + motion.Load(hitPixel);
    float3 hitNormal = normalize(gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(hitPixel).xyz * 2.0 - 1.0);
    SsrHistorySample sample;
    if (!ssrTryGather(root, dims, fullDims, previousHitUv, hitLogZ, hitNormal, false, 0.0, sample))
        return false;
    support = sample.support;

    float expectedDistance = 0.0;
    if (material.g < 0.30)
    {
        if (!ssrTryGather(root, dims, fullDims, previousUv, receiverLogZ, normal, false, 0.0, sample))
            return false;
        support = min(support, sample.support);
        float3 previousNormal = dot(sample.normal, normal) > 0.99999 ? normal : sample.normal;
        World3DView previousView = gpu_load<World3DView>(root.Views, 1u);
        float3 r = ssrEyePosition(view, uv, depth);
        float3 h = ssrEyePosition(view, hit.xy, hitDepth);
        float3 prevR = ssrEyePosition(previousView, previousUv, exp2(receiverLogZ));
        float3 prevH = ssrEyePosition(previousView, previousHitUv, exp2(hitLogZ));

        // Anchor the virtual image on the incident view ray: a biased SSR hit must not move a stationary reflection.
        float3 virtualOffsetChange = reflect(prevH - prevR, previousNormal) - reflect(h - r, normal);
        float3 virtualImage = prevR + normalize(r) * hit.z + virtualOffsetChange;
        float4 clip = mul(float4(virtualImage, 1.0), previousView.CameraVP);
        if (!(clip.w > 0.0))
            return false;
        previousUv = (clip.xy / clip.w) * float2(0.5, -0.5) + 0.5;

        // The history texel contains the mirror surface, not the virtual image behind it.
        float t = dot(previousNormal, prevR) / dot(previousNormal, virtualImage);
        if (!(t > 0.0 && t <= 1.0 && clip.w * t >= clip.z))
            return false;
        receiverLogZ = log2(clip.z / (clip.w * t));
        expectedDistance = length(prevH - virtualImage * t);
        normal = previousNormal;
    }

    if (!ssrTryGather(root, dims, fullDims, previousUv, receiverLogZ, normal, true, expectedDistance, sample))
        return false;
    color = sample.color;
    support = min(support, sample.support);
    return true;
}

[shader("compute")]
[numthreads(SSR_GROUP, SSR_GROUP, 1)]
public void csMain(uint3 id : SV_DispatchThreadID, uint3 group : SV_GroupID, uint lane : SV_GroupIndex)
{
    SsrResolveRoot root = gpu_load_root<SsrResolveRoot>();
    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    int2 dims = int2(root.TraceWidth, root.TraceHeight);
    SsrTraceGrid grid = ssr_trace_grid(int2(view.ViewportSizeInvSize.xy), dims);
    int2 origin = int2(group.xy) * SSR_GROUP;
    // Partial edge groups must stage their halo and reach both barriers before any lane exits.
    ssrLoadTile(root, grid, dims, origin, lane);
    if (any(int2(id.xy) >= dims))
        return;

    RWTexture2D<float4> historyOut = gpu_texture<RWTexture2D<float4>>(root.HistoryOutTex.index);
    RWTexture2D<float4> geometryOut = gpu_texture<RWTexture2D<float4>>(root.GeometryOutTex.index);
    int2 local = int2(id.xy) - origin + SSR_HALO;
    int center = local.y * SSR_TILE + local.x;
    float4 geometry = sGeometry[center];
    if (geometry.w <= 0.0)
    {
        historyOut[id.xy] = 0.0;
        geometryOut[id.xy] = float4(0.0, 0.0, 1.0, 0.0); // Valid log2(reverse-Z) is never positive.
        return;
    }

    float4 signal = sSignal[center];
    float4 hit = signal.a > 0.001 ? gpu_texture<Texture2D<float4>>(root.MetaTex.index).Load(int3(id.xy, 0)) : 0.0;
    geometryOut[id.xy] = float4(encodeGeometryNormal(geometry.xyz), log2(geometry.w), hit.z);
    if (sHasHit == 0u)
    {
        historyOut[id.xy] = 0.0;
        return;
    }

    int2 receiver = grid.receiver(int2(id.xy));
    float2 uv = (float2(receiver) + 0.5) * view.ViewportSizeInvSize.zw;
    float4 material = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(int3(receiver, 0));
    float2 prevUv = uv;
    float4 prevRaw = 0.0;
    float support = 0.0;
    bool hasHistory = root.HistoryValid != 0u && root.TemporalBlend > 0.0 && signal.a > 0.001 &&
        ssrTryHistory(root, view, dims, receiver, uv, geometry.w, material, geometry.xyz, hit, prevUv, prevRaw, support);
    float4 previous = float4(ssrToTonemap(prevRaw.rgb), prevRaw.a);
    float motionPx = length((prevUv - uv) * float2(dims));

    float roughness = clamp(material.g, 0.02, 1.0);
    float roughT = saturate(roughness * 1.8);
    float normExp = lerp(14.0, 2.5, roughT);
    float axisWeight = exp(-lerp(0.55, 0.18, roughT));
    float nearPlane = max(view.EyeLocalNear.w, 1e-6);
    float linearZ = nearPlane / max(geometry.w, 1e-6);
    float invDepthTol = rcp(max(linearZ * 0.06, 0.15));
    static const int axis[4] = {-1, 1, -SSR_TILE, SSR_TILE};
    static const int diagonal[4] = {-SSR_TILE-1, -SSR_TILE+1, SSR_TILE-1, SSR_TILE+1};
    SsrMoments moments = (SsrMoments)0;
    moments.add(signal, 1.0);
    [unroll]
    for (int i = 0; i < 4; ++i)
        ssrAddTap(moments, center + axis[i], axisWeight, geometry.xyz, linearZ, nearPlane, invDepthTol, normExp);

    // A partially matching footprint may contribute history without being reliable enough to drop spatial taps.
    bool useCross = hasHistory && root.TemporalBlend >= 0.5 && support >= 0.75 && motionPx <= 2.0 &&
        min(signal.a, previous.a) >= 0.65 && moments.geometryWeight >= 1.0 + 3.25 * axisWeight &&
        ssrCrossAgrees(moments, previous);
    [branch]
    if (!useCross)
    {
        float diagonalWeight = axisWeight * axisWeight;
        [unroll]
        for (int i = 0; i < 4; ++i)
            ssrAddTap(moments, center + diagonal[i], diagonalWeight, geometry.xyz, linearZ, nearPlane, invDepthTol, normExp);
        if (roughness >= 0.10)
        {
            float outerWeight = diagonalWeight * diagonalWeight;
            [unroll]
            for (int i = 0; i < 4; ++i)
            {
                ssrAddTap(moments, center + 2 * axis[i], outerWeight, geometry.xyz, linearZ, nearPlane, invDepthTol, normExp);
                ssrAddTap(moments, center + 2 * diagonal[i], outerWeight * outerWeight, geometry.xyz, linearZ, nearPlane, invDepthTol, normExp);
            }
        }
    }

    float4 inv = moments.invWeights();
    float4 mean = moments.first * inv;
    float4 result = mean;
    if (hasHistory)
    {
        float4 sigma = sqrt(max(moments.second * inv - mean * mean, 0.0));
        float4 radius = lerp(1.5, 2.5, roughT) * sigma;
        float motionFactor = lerp(1.0, 0.72, saturate(motionPx * 0.08));
        float confJumpFactor = lerp(1.0, 0.65, saturate(abs(previous.a - mean.a) * 2.5));
        float blend = saturate(root.TemporalBlend * motionFactor * confJumpFactor);
        result = lerp(mean, clamp(previous, mean - radius, mean + radius), blend);
    }
    historyOut[id.xy] = float4(ssrFromTonemap(result.rgb), saturate(result.a));
}
