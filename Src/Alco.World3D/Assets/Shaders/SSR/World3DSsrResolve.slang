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

void accumulateSsrTap(
    int2 traceCoord,
    int2 off,
    int2 traceDims,
    SsrTraceGrid grid,
    float nearPlane,
    float centerLinearZ,
    float3 centerNormal,
    float depthTol,
    float normExp,
    float invSigma2,
    Texture2D<float4> rawTex,
    Texture2D<float4> normalTex,
    Texture2D<float> depthTex,
    inout float confSum,
    inout float confWeightSum,
    inout float cMom1,
    inout float cMom2,
    inout float3 colorSumTm,
    inout float colorWeightSum,
    inout float3 rgbMom1,
    inout float3 rgbMom2)
{
    int2 tc = traceCoord + off;
    if (tc.x < 0 || tc.x >= traceDims.x || tc.y < 0 || tc.y >= traceDims.y)
        return;

    int2 nbFull = grid.receiver(tc);
    float nbDepth = depthTex.Load(int3(nbFull, 0));
    if (nbDepth <= 0.0)
        return;

    float nbLinearZ = nearPlane / max(nbDepth, 1e-6);
    float3 nbNormal = normalize(normalTex.Load(int3(nbFull, 0)).xyz * 2.0 - 1.0);
    float depthW = exp(-abs(nbLinearZ - centerLinearZ) / depthTol);
    float normW = pow(saturate(dot(centerNormal, nbNormal)), normExp);
    float geomW = exp(-float(off.x * off.x + off.y * off.y) * invSigma2) * depthW * normW;

    float4 s = rawTex.Load(int3(tc, 0));
    confSum += s.a * geomW;
    confWeightSum += geomW;
    cMom1 += s.a * geomW;
    cMom2 += s.a * s.a * geomW;

    if (s.a > 0.001)
    {
        float3 tm = ssrToTonemap(s.rgb);
        float cw = geomW * s.a;
        colorSumTm += tm * cw;
        colorWeightSum += cw;
        rgbMom1 += tm * cw;
        rgbMom2 += (tm * tm) * cw;
    }
}

struct SsrHistorySample
{
    float3 normal;
    float4 color;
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
    return true;
}

float3 ssrEyePosition(World3DView view, float2 uv, float depth)
{
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 pos = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    return pos.xyz / pos.w;
}

bool ssrTryHistory(SsrResolveRoot root, World3DView view, int2 dims, int2 receiver, float2 uv,
    float depth, float4 material, float3 normal, float4 hit, out float2 previousUv, out float4 color)
{
    Texture2D<float2> motion = gpu_texture<Texture2D<float2>>(root.MotionTex.index);
    previousUv = uv + motion.Load(int3(receiver, 0));
    color = float4(0.0);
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

    float expectedDistance = 0.0;
    if (material.g < 0.30)
    {
        if (!ssrTryGather(root, dims, fullDims, previousUv, receiverLogZ, normal, false, 0.0, sample))
            return false;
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
    return true;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    SsrResolveRoot root = gpu_load_root<SsrResolveRoot>();
    if (id.x >= root.TraceWidth || id.y >= root.TraceHeight)
        return;

    RWTexture2D<float4> historyOut = gpu_texture<RWTexture2D<float4>>(root.HistoryOutTex.index);
    RWTexture2D<float4> geometryOut = gpu_texture<RWTexture2D<float4>>(root.GeometryOutTex.index);
    Texture2D<float4> rawTex = gpu_texture<Texture2D<float4>>(root.RawColorTex.index);
    Texture2D<float4> metaTex = gpu_texture<Texture2D<float4>>(root.MetaTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float4> matTex = gpu_texture<Texture2D<float4>>(root.MaterialTex.index);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);

    World3DView currView = gpu_load<World3DView>(root.Views, 0u);
    int2 traceDims = int2(int(root.TraceWidth), int(root.TraceHeight));
    int2 fullDims = max(int2(currView.ViewportSizeInvSize.xy), int2(1, 1));
    SsrTraceGrid grid = ssr_trace_grid(fullDims, traceDims);
    int2 centerFull = grid.receiver(int2(id.xy));
    float2 uv = (float2(centerFull) + 0.5) * currView.ViewportSizeInvSize.zw;
    float centerDepth = depthTex.Load(int3(centerFull, 0));
    if (centerDepth <= 0.0)
    {
        historyOut[id.xy] = float4(0.0);
        geometryOut[id.xy] = float4(0.0, 0.0, 1.0, 0.0); // Valid log2(reverse-Z) is never positive.
        return;
    }

    float nearPlane = max(currView.EyeLocalNear.w, 1e-6);
    float centerLinearZ = nearPlane / max(centerDepth, 1e-6);
    float3 centerNormal = normalize(normalTex.Load(int3(centerFull, 0)).xyz * 2.0 - 1.0);
    float4 material = matTex.Load(int3(centerFull, 0));
    float roughness = clamp(material.g, 0.02, 1.0);

    float4 centerRaw = rawTex.Load(int3(id.xy, 0));
    float4 centerMeta = metaTex.Load(int3(id.xy, 0));
    geometryOut[id.xy] = float4(encodeGeometryNormal(centerNormal), log2(centerDepth), centerRaw.a > 0.001 ? centerMeta.z : 0.0);

    float roughT = saturate(roughness * 1.8);
    float normExp = lerp(14.0, 2.5, roughT);
    float invSigma2 = lerp(0.55, 0.18, roughT);
    float depthTol = max(centerLinearZ * 0.06, 0.15);

    float confSum = centerRaw.a;
    float confWeightSum = 1.0;
    float cMom1 = centerRaw.a;
    float cMom2 = centerRaw.a * centerRaw.a;

    float3 colorSumTm = float3(0.0);
    float colorWeightSum = 0.0;
    float3 rgbMom1 = float3(0.0);
    float3 rgbMom2 = float3(0.0);

    if (centerRaw.a > 0.001)
    {
        float3 tm0 = ssrToTonemap(centerRaw.rgb);
        float cw0 = centerRaw.a;
        colorSumTm = tm0 * cw0;
        colorWeightSum = cw0;
        rgbMom1 = tm0 * cw0;
        rgbMom2 = (tm0 * tm0) * cw0;
    }

    static const int2 innerOffsets[8] = {
        int2(-1, -1), int2(0, -1), int2(1, -1),
        int2(-1,  0),              int2(1,  0),
        int2(-1,  1), int2(0,  1), int2(1,  1)
    };
    static const int2 outerOffsets[8] = {
        int2(-2,  0), int2(2,  0), int2(0, -2), int2(0,  2),
        int2(-2, -2), int2(2, -2), int2(-2,  2), int2(2,  2)
    };

    int2 traceCoord = int2(id.xy);
    [unroll]
    for (uint i = 0u; i < 8u; ++i)
    {
        accumulateSsrTap(
            traceCoord, innerOffsets[i], traceDims, grid, nearPlane, centerLinearZ, centerNormal,
            depthTol, normExp, invSigma2, rawTex, normalTex, depthTex,
            confSum, confWeightSum, cMom1, cMom2, colorSumTm, colorWeightSum, rgbMom1, rgbMom2);
    }

    if (roughness >= 0.10)
    {
        [unroll]
        for (uint j = 0u; j < 8u; ++j)
        {
            accumulateSsrTap(
                traceCoord, outerOffsets[j], traceDims, grid, nearPlane, centerLinearZ, centerNormal,
                depthTol, normExp, invSigma2, rawTex, normalTex, depthTex,
                confSum, confWeightSum, cMom1, cMom2, colorSumTm, colorWeightSum, rgbMom1, rgbMom2);
        }
    }

    float spatialConf = saturate(confSum / max(confWeightSum, 1e-4));
    float3 spatialTm = colorWeightSum > 1e-5 ? (colorSumTm / colorWeightSum) : float3(0.0);
    float2 prevUv;
    float4 prevRaw;
    if (root.HistoryValid == 0u || root.TemporalBlend <= 0.0 || centerRaw.a <= 0.001 ||
        !ssrTryHistory(root, currView, traceDims, centerFull, uv, centerDepth, material, centerNormal, centerMeta, prevUv, prevRaw))
    {
        historyOut[id.xy] = float4(ssrFromTonemap(spatialTm), spatialConf);
        return;
    }

    float3 prevTm = ssrToTonemap(prevRaw.rgb);

    float gamma = lerp(1.5, 2.5, roughT);
    float meanConf = cMom1 / max(confWeightSum, 1e-4);
    float stdConf = sqrt(max(cMom2 / max(confWeightSum, 1e-4) - meanConf * meanConf, 0.0));
    float clampedPrevConf = clamp(prevRaw.a, meanConf - stdConf * gamma, meanConf + stdConf * gamma);

    float3 meanRgb = rgbMom1 / colorWeightSum;
    float3 stdRgb = sqrt(max(rgbMom2 / colorWeightSum - meanRgb * meanRgb, float3(0.0)));
    float3 clampedPrevTm = clamp(prevTm, meanRgb - stdRgb * gamma, meanRgb + stdRgb * gamma);

    float uvDeltaPx = length((prevUv - uv) * float2(traceDims));
    float motionFactor = lerp(1.0, 0.72, saturate(uvDeltaPx * 0.08));
    float confJumpFactor = lerp(1.0, 0.65, saturate(abs(prevRaw.a - spatialConf) * 2.5));
    float blend = saturate(root.TemporalBlend * motionFactor * confJumpFactor);

    float3 finalTm = lerp(spatialTm, clampedPrevTm, blend);
    float finalConf = lerp(spatialConf, clampedPrevConf, blend);
    historyOut[id.xy] = float4(ssrFromTonemap(finalTm), saturate(finalConf));
}
