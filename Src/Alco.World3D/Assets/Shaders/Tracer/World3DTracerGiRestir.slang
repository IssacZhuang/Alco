#language slang 2025
module World3DTracerGiRestir;

import Core;
import World3DSceneData;
import World3DAtmosphere;
import World3DGiCommon;
import World3DTracerCommon;
import World3DTracerRadianceCache;

[GPURoot]
public struct TracerGiRestirRoot
{
    public GPUBufferView SharedFrame;
    public GPUBufferView TracerFrame;
    public GPUBufferView Views;
    public GPUBufferView InitReservoirs;
    public GPUBufferView PrevTemporalReservoirs;
    public GPUBufferView CurrTemporalReservoirs;
    public float4 PrevToCurrAnchorOffset;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId MotionTex;
    public GPUTextureId ReceiverOffsets;
    public GPUTextureId PrevGeoTex;
    public GPUTextureId CurrGeoTex;
    public GPUTextureId OutDiffuseTex;
    public GPUTextureId OutSpecularTex;
    public uint Mode; // 0 = Temporal reuse, 1 = Spatial reuse & resolve
    public uint HistoryValid;
    public float TemporalBlendSpeed;
    public uint Reserved0;
    public uint Reserved1;
    public uint Reserved2;
};

static const float2 RESTIR_SPATIAL_OFFSETS[3] =
{
    float2( 1.000,  0.000) * 0.42,
    float2(-0.500,  0.866) * 0.72,
    float2(-0.500, -0.866) * 1.00,
};

uint pcgNext(inout uint state)
{
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float randFloat(inout uint state)
{
    return float(pcgNext(state) >> 8u) * (1.0 / 16777216.0);
}

bool evalSampleAtReceiver(
    World3DTracerGiReservoirGpu s,
    bool isSky,
    float3 hitPosCurrAnchor,
    float3 anchorPos,
    float3 shadingN,
    float3 biasN,
    out float pHat,
    out float cosS,
    out float gCurr,
    out float jacobian)
{
    pHat = 0.0;
    cosS = 0.0;
    gCurr = 0.0;
    jacobian = 1.0;

    float3 lumVec = gi_rgb9e5_decode(s.RadianceRgb9E5);
    float lum = gi_luma(lumVec);
    if (lum <= 1e-6 || s.WeightW <= 0.0 || !all(isfinite(hitPosCurrAnchor)))
        return false;

    if (isSky)
    {
        float lenSq = dot(hitPosCurrAnchor, hitPosCurrAnchor);
        if (lenSq < 1e-6)
            return false;
        float3 dir = hitPosCurrAnchor * rsqrt(lenSq);
        cosS = dot(shadingN, dir);
        if (cosS <= 0.01 || dot(biasN, dir) <= 0.01)
            return false;
        gCurr = 0.0;
        jacobian = 1.0;
        pHat = lum * cosS;
        return true;
    }

    float3 delta = hitPosCurrAnchor - anchorPos;
    float distSq = dot(delta, delta);
    if (distSq <= 0.0004)
        return false;

    float3 dir = delta * rsqrt(distSq);
    cosS = dot(shadingN, dir);
    if (cosS <= 0.01 || dot(biasN, dir) <= 0.01)
        return false;

    float3 hitN = gi_oct_unpack_u16(s.HitNormalOct);
    float cosH = dot(hitN, -dir);
    if (cosH <= 0.01 || s.SampleCosDistSq <= 1e-6)
        return false;

    gCurr = cosH / max(distSq, 1e-4);
    float j = gCurr / s.SampleCosDistSq;
    if (!isfinite(j) || j <= 0.0)
        return false;

    jacobian = min(j, 2.0);
    pHat = lum * cosS;
    return true;
}

void reconstructReceiver(
    TracerGiRestirRoot root,
    World3DSharedGiFrameGpu sharedFrame,
    World3DView view,
    uint2 cell,
    uint2 traceSize,
    uint2 fullSize,
    uint frameIdx,
    float depth,
    out uint2 fullPixel,
    out int3 fullCoord,
    out float3 anchorPos,
    out float3 eyeRelPos,
    out float logDepth,
    out float3 shadingNormal,
    out float3 geomNormal,
    out float3 viewDir,
    out float3 biasNormal)
{
    fullPixel = voxel_trace_receiver(cell, frameIdx, sharedFrame.HalfResMode, fullSize, root.ReceiverOffsets);
    fullCoord = int3(int2(fullPixel), 0);
    float2 uv = (float2(fullPixel) + 0.5) * view.ViewportSizeInvSize.zw;
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);
    anchorPos = world3d_tracer_anchor_relative_pos(view, eyeRelPos);
    logDepth = log2(depth);

    float4 normalSample = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(fullCoord);
    float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(fullCoord).a;
    shadingNormal = normalize(normalSample.xyz * 2.0 - 1.0);
    geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
    viewDir = -normalize(eyeRelPos);
    biasNormal = dot(geomNormal, viewDir) >= 0.0 ? geomNormal : -geomNormal;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    TracerGiRestirRoot root = gpu_load_root<TracerGiRestirRoot>();
    World3DSharedGiFrameGpu sharedFrame = gpu_load<World3DSharedGiFrameGpu>(root.SharedFrame, 0u);
    World3DTracerGiFrameGpu tf = gpu_load<World3DTracerGiFrameGpu>(root.TracerFrame, 0u);
    World3DView view = gpu_load<World3DView>(root.Views, 0u);

    uint2 traceSize = uint2(sharedFrame.TraceWidth, sharedFrame.TraceHeight);
    if (any(id.xy >= traceSize))
        return;

    uint2 cell = id.xy;
    uint2 fullSize = uint2(sharedFrame.FullWidth, sharedFrame.FullHeight);
    uint frameIdx = uint(sharedFrame.SkyZenithAndFrameIndex.w);
    uint cellIdx = cell.y * traceSize.x + cell.x;

    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    uint2 fullPixelPre = voxel_trace_receiver(cell, frameIdx, sharedFrame.HalfResMode, fullSize, root.ReceiverOffsets);
    float depth = depthTex.Load(int3(int2(fullPixelPre), 0));

    if (root.Mode == 0u)
    {
        RWTexture2D<float4> currGeoTex = gpu_texture<RWTexture2D<float4>>(root.CurrGeoTex.index);
        if (depth == 0.0)
        {
            World3DTracerGiReservoirGpu zeroRes = (World3DTracerGiReservoirGpu)0;
            gpu_store<World3DTracerGiReservoirGpu>(root.CurrTemporalReservoirs, cellIdx, zeroRes);
            currGeoTex[cell] = float4(0.0);
            return;
        }

        uint2 fullPixel;
        int3 fullCoord;
        float3 anchorPos;
        float3 eyeRelPos;
        float logDepth;
        float3 shadingNormal;
        float3 geomNormal;
        float3 viewDir;
        float3 biasNormal;
        reconstructReceiver(root, sharedFrame, view, cell, traceSize, fullSize, frameIdx, depth,
            fullPixel, fullCoord, anchorPos, eyeRelPos, logDepth, shadingNormal, geomNormal, viewDir, biasNormal);

        currGeoTex[cell] = float4(geomNormal, logDepth);

        World3DTracerGiReservoirGpu currRes = gpu_load<World3DTracerGiReservoirGpu>(root.InitReservoirs, cellIdx);
        uint currM;
        float currSkyVis;
        bool currIsSky;
        bool currValid;
        tracer_reservoir_unpack_meta(currRes.PackedMeta, currM, currSkyVis, currIsSky, currValid);
        currM = currValid ? max(1u, currM) : 1u;
        if (!currValid)
        {
            currRes = (World3DTracerGiReservoirGpu)0;
            currSkyVis = 0.0;
            currIsSky = false;
        }

        float pCurr;
        float cosSCurr;
        float gCurr;
        float jacCurr;
        bool currUsable = evalSampleAtReceiver(currRes, currIsSky, currRes.HitPos, anchorPos, shadingNormal, biasNormal,
            pCurr, cosSCurr, gCurr, jacCurr);

        float wSum = currUsable ? (pCurr * currRes.WeightW * float(currM)) : 0.0;
        uint totalM = currM;
        float skyVisAccum = currSkyVis * float(currM);

        World3DTracerGiReservoirGpu sel = currRes;
        float3 selHitPos = currRes.HitPos;
        bool selIsSky = currIsSky;
        float selPHat = pCurr;
        float selGCurr = currIsSky ? 0.0 : (currUsable ? gCurr : currRes.SampleCosDistSq);

        uint rng = (cell.x * 0x9e3779b9u) ^ (cell.y * 0x85ebca6bu) ^ (frameIdx * 0xc2b2ae35u) ^ 0x27d4eb2fu;
        if (root.HistoryValid != 0u)
        {
            float encodedPrevDepth = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(fullCoord).a;
            float2 prevFullPixel;
            float expectedLogDepth;
            if (world3d_try_gi_history_position(root.MotionTex, fullPixel, fullSize, encodedPrevDepth, logDepth,
                    prevFullPixel, expectedLogDepth))
            {
                int2 prevCellI = sharedFrame.HalfResMode != 0u
                    ? int2(floor((prevFullPixel + 0.5) * 0.5))
                    : int2(floor(prevFullPixel + 0.5));
                prevCellI = clamp(prevCellI, int2(0), int2(traceSize) - 1);
                float4 prevGeo = gpu_texture<Texture2D<float4>>(root.PrevGeoTex.index).Load(int3(prevCellI, 0));
                bool matched = dot(prevGeo.xyz, prevGeo.xyz) > 0.5
                    && abs(prevGeo.w - expectedLogDepth) <= 0.08
                    && dot(prevGeo.xyz, geomNormal) >= 0.86;
                if (!matched && sharedFrame.HalfResMode != 0u)
                {
                    const int2 neighborOffs[8] = {
                        int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1),
                        int2(-1, -1), int2(1, -1), int2(-1, 1), int2(1, 1)
                    };
                    float bestDepthErr = 1e9;
                    [unroll]
                    for (uint ni = 0u; ni < 8u; ++ni)
                    {
                        int2 candCell = clamp(prevCellI + neighborOffs[ni], int2(0), int2(traceSize) - 1);
                        float4 candGeo = gpu_texture<Texture2D<float4>>(root.PrevGeoTex.index).Load(int3(candCell, 0));
                        float depthErr = abs(candGeo.w - expectedLogDepth);
                        if (dot(candGeo.xyz, candGeo.xyz) > 0.5
                            && depthErr <= 0.10
                            && dot(candGeo.xyz, geomNormal) >= 0.85
                            && depthErr < bestDepthErr)
                        {
                            bestDepthErr = depthErr;
                            prevCellI = candCell;
                            prevGeo = candGeo;
                            matched = true;
                        }
                    }
                }
                uint2 prevCell = uint2(prevCellI);
                if (matched)
                {
                    uint prevIdx = prevCell.y * traceSize.x + prevCell.x;
                    World3DTracerGiReservoirGpu prevRes = gpu_load<World3DTracerGiReservoirGpu>(root.PrevTemporalReservoirs, prevIdx);
                    uint prevM;
                    float prevSkyVis;
                    bool prevIsSky;
                    bool prevValid;
                    tracer_reservoir_unpack_meta(prevRes.PackedMeta, prevM, prevSkyVis, prevIsSky, prevValid);
                    uint maxTemporalM = root.TemporalBlendSpeed >= 30.0
                        ? 0u
                        : clamp(uint(round(18.0 / max(root.TemporalBlendSpeed, 0.5))), 1u, 6u);
                    if (prevValid && prevM > 0u && maxTemporalM > 0u)
                    {
                        uint clampedPrevM = min(prevM, maxTemporalM);
                        totalM += clampedPrevM;
                        skyVisAccum += prevSkyVis * float(clampedPrevM);

                        float3 shiftedHitPos = prevIsSky ? prevRes.HitPos : (prevRes.HitPos + root.PrevToCurrAnchorOffset.xyz);
                        float pPrev;
                        float cosSPrev;
                        float gPrevCurr;
                        float jacPrev;
                        if (evalSampleAtReceiver(prevRes, prevIsSky, shiftedHitPos, anchorPos, shadingNormal, biasNormal,
                                pPrev, cosSPrev, gPrevCurr, jacPrev))
                        {
                            float wPrev = pPrev * prevRes.WeightW * jacPrev * float(clampedPrevM);
                            if (wPrev > 0.0 && isfinite(wPrev))
                            {
                                wSum += wPrev;
                                if (randFloat(rng) * wSum < wPrev)
                                {
                                    sel = prevRes;
                                    selHitPos = shiftedHitPos;
                                    selIsSky = prevIsSky;
                                    selPHat = pPrev;
                                    selGCurr = selIsSky ? 0.0 : gPrevCurr;
                                }
                            }
                        }
                    }
                }
            }
        }

        float finalW = (selPHat > 1e-7 && totalM > 0u) ? min(wSum / (float(totalM) * selPHat), 8.0) : 0.0;
        float finalSkyVis = saturate(skyVisAccum / float(max(totalM, 1u)));

        World3DTracerGiReservoirGpu outRes = sel;
        outRes.HitPos = selHitPos;
        outRes.WeightW = finalW;
        outRes.SampleCosDistSq = selIsSky ? 0.0 : selGCurr;
        outRes.PackedMeta = tracer_reservoir_pack_meta(min(totalM, 64u), finalSkyVis, selIsSky, true);
        gpu_store<World3DTracerGiReservoirGpu>(root.CurrTemporalReservoirs, cellIdx, outRes);
        return;
    }

    // Mode 1: Spatial Reuse + Visibility Validation + Output Resolve
    RWTexture2D<float4> outDiff = gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index);
    RWTexture2D<float4> outSpec = gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index);
    if (depth == 0.0)
    {
        outDiff[cell] = float4(0.0, 0.0, 0.0, 1.0);
        outSpec[cell] = float4(0.0);
        return;
    }

    uint2 fullPixel;
    int3 fullCoord;
    float3 anchorPos;
    float3 eyeRelPos;
    float logDepth;
    float3 shadingNormal;
    float3 geomNormal;
    float3 viewDir;
    float3 biasNormal;
    reconstructReceiver(root, sharedFrame, view, cell, traceSize, fullSize, frameIdx, depth,
        fullPixel, fullCoord, anchorPos, eyeRelPos, logDepth, shadingNormal, geomNormal, viewDir, biasNormal);

    Texture2D<float4> currGeoTex = gpu_texture<Texture2D<float4>>(root.CurrGeoTex.index);
    float2 bn = gpu_texture<Texture2D<float4>>(sharedFrame.BlueNoiseTex.index).Load(int3(int2(cell & 63u), 0)).xy;

    World3DTracerGiReservoirGpu centerRes = gpu_load<World3DTracerGiReservoirGpu>(root.CurrTemporalReservoirs, cellIdx);
    uint centerM;
    float centerSkyVis;
    bool centerIsSky;
    bool centerValid;
    tracer_reservoir_unpack_meta(centerRes.PackedMeta, centerM, centerSkyVis, centerIsSky, centerValid);
    centerM = centerValid ? max(1u, centerM) : 1u;
    if (!centerValid)
    {
        centerRes = (World3DTracerGiReservoirGpu)0;
        centerSkyVis = 0.0;
        centerIsSky = false;
    }

    float pCenter;
    float cosSCenter;
    float gCenter;
    float jacCenter;
    bool centerUsable = evalSampleAtReceiver(centerRes, centerIsSky, centerRes.HitPos, anchorPos, shadingNormal, biasNormal,
        pCenter, cosSCenter, gCenter, jacCenter);

    uint totalM = centerValid ? min(centerM, 16u) : 0u;
    float centerTapW = centerValid ? sqrt(float(totalM)) : 0.0;
    float weightSum = centerTapW;
    float skyVisAccum = centerValid ? (centerSkyVis * float(totalM)) : 0.0;

    float3 centerContrib = float3(0.0);
    if (centerValid && centerUsable)
    {
        float effW = min(centerRes.WeightW, 8.0);
        centerContrib = gi_rgb9e5_decode(centerRes.RadianceRgb9E5) * (cosSCenter * effW);
        if (!all(isfinite(centerContrib)))
            centerContrib = float3(0.0);
        centerContrib = clamp(centerContrib, float3(0.0), float3(256.0));
    }

    float3 tapRgb[4];
    float tapWeights[4];
    uint tapCount = 0u;
    if (centerValid && centerTapW > 0.0)
    {
        tapRgb[0] = centerContrib;
        tapWeights[0] = centerTapW;
        tapCount = 1u;
    }

    float angle = (bn.x + frac(float(frameIdx & 255u) * 0.6180339887)) * 6.2831853;
    float cosA = cos(angle);
    float sinA = sin(angle);
    float radius = (sharedFrame.HalfResMode != 0u ? 6.5 : 12.0) * lerp(0.65, 1.25, bn.y);
    float viewDist = max(length(eyeRelPos), 1.0);
    float maxPlaneErr = max(0.03, viewDist * 0.012);
    bool hasTlas = (tf.Flags & TRACER_RADCACHE_FLAG_HAS_TLAS) != 0u;
    float maxTraceDist = max(tf.SunColorAndMaxDistance.w, 1.0);
    float3 giRayOrigin = world3d_tracer_gi_ray_origin(anchorPos, eyeRelPos, biasNormal, viewDir);

    [unroll]
    for (uint k = 0u; k < 3u; ++k)
    {
        float2 o = RESTIR_SPATIAL_OFFSETS[k];
        float2 rotated = float2(o.x * cosA - o.y * sinA, o.x * sinA + o.y * cosA) * radius;
        int2 nCell = int2(cell) + int2(round(rotated));
        if (any(nCell < int2(0)) || any(nCell >= int2(traceSize)) || all(nCell == int2(cell)))
            continue;

        float4 nGeo = currGeoTex.Load(int3(nCell, 0));
        if (dot(nGeo.xyz, nGeo.xyz) <= 0.5 || dot(nGeo.xyz, geomNormal) < 0.90 || abs(nGeo.w - logDepth) > 0.35)
            continue;

        uint2 nFullPixel = voxel_trace_receiver(uint2(nCell), frameIdx, sharedFrame.HalfResMode, fullSize, root.ReceiverOffsets);
        float nDepth = depthTex.Load(int3(int2(nFullPixel), 0));
        if (!(nDepth > 0.0))
            continue;

        float2 nUv = (float2(nFullPixel) + 0.5) * view.ViewportSizeInvSize.zw;
        float2 nNdc = nUv * float2(2.0, -2.0) + float2(-1.0, 1.0);
        float4 nEyeRelH = mul(float4(nNdc, nDepth, 1.0), view.CameraInvVP);
        float3 nEyeRelPos = nEyeRelH.xyz / max(nEyeRelH.w, 1e-6);
        if (abs(dot(nEyeRelPos - eyeRelPos, geomNormal)) > maxPlaneErr)
            continue;

        uint nIdx = uint(nCell.y) * traceSize.x + uint(nCell.x);
        World3DTracerGiReservoirGpu nRes = gpu_load<World3DTracerGiReservoirGpu>(root.CurrTemporalReservoirs, nIdx);
        uint nM;
        float nSkyVis;
        bool nIsSky;
        bool nValid;
        tracer_reservoir_unpack_meta(nRes.PackedMeta, nM, nSkyVis, nIsSky, nValid);
        if (!nValid || nM == 0u)
            continue;

        uint cappedNM = min(nM, 16u);
        float tapW = sqrt(float(cappedNM));
        totalM += cappedNM;
        skyVisAccum += nSkyVis * float(cappedNM);
        weightSum += tapW;

        float pN;
        float cosSN;
        float gN;
        float jacN;
        bool nUsable = evalSampleAtReceiver(nRes, nIsSky, nRes.HitPos, anchorPos, shadingNormal, biasNormal,
            pN, cosSN, gN, jacN);

        float3 nContrib = float3(0.0);
        if (nUsable)
        {
            float effW = min(nRes.WeightW * jacN, 8.0);
            float3 candidateContrib = gi_rgb9e5_decode(nRes.RadianceRgb9E5) * (cosSN * effW);
            if (!all(isfinite(candidateContrib)))
                candidateContrib = float3(0.0);
            else
                candidateContrib = clamp(candidateContrib, float3(0.0), float3(256.0));

            if (gi_luma(candidateContrib) > 1e-4)
            {
                bool visible = true;
                bool skipSameSky = nIsSky && centerValid && centerIsSky
                    && dot(normalize(nRes.HitPos), normalize(centerRes.HitPos)) > 0.985;
                if (hasTlas && !skipSameSky)
                {
                    float3 visDir;
                    float visTMax;
                    if (nIsSky)
                    {
                        visDir = normalize(nRes.HitPos);
                        visTMax = maxTraceDist;
                    }
                    else
                    {
                        float3 delta = nRes.HitPos - giRayOrigin;
                        float dist = length(delta);
                        visDir = delta / max(dist, 1e-6);
                        visTMax = max(0.001, dist - max(0.02, dist * 0.015));
                    }

                    if (visTMax > 0.001)
                    {
                        float vis = world3d_tracer_trace_sun_visibility_opaque(giRayOrigin, visDir, 0.001, visTMax, TRACER_MASK_GI);
                        visible = vis >= 0.5;
                    }
                }

                if (visible)
                    nContrib = candidateContrib;
            }
        }

        if (tapCount < 4u)
        {
            tapRgb[tapCount] = nContrib;
            tapWeights[tapCount] = tapW;
            ++tapCount;
        }
    }

    if (tapCount >= 2u)
    {
        float tapLums[4] = { 0.0, 0.0, 0.0, 0.0 };
        float totalLumW = 0.0;
        float totalW = 0.0;
        [unroll]
        for (uint ti = 0u; ti < 4u; ++ti)
        {
            if (ti >= tapCount)
                break;
            float lum = gi_luma(tapRgb[ti]);
            tapLums[ti] = lum;
            totalLumW += lum * tapWeights[ti];
            totalW += tapWeights[ti];
        }
        [unroll]
        for (uint ti = 0u; ti < 4u; ++ti)
        {
            if (ti >= tapCount)
                break;
            float otherW = max(totalW - tapWeights[ti], 1e-5);
            float otherMeanLum = max(0.0, (totalLumW - tapLums[ti] * tapWeights[ti]) / otherW);
            float knee = max(6.0 * otherMeanLum, 1.5);
            if (tapLums[ti] > knee)
            {
                float excess = tapLums[ti] - knee;
                float compressed = knee + excess / (1.0 + excess / knee);
                tapRgb[ti] *= compressed / tapLums[ti];
            }
        }
    }

    float3 radSum = float3(0.0);
    float3 radSqSum = float3(0.0);
    float lumaSum = 0.0;
    float lumaSqSum = 0.0;
    [unroll]
    for (uint ti = 0u; ti < 4u; ++ti)
    {
        if (ti >= tapCount)
            break;
        float w = tapWeights[ti];
        float3 c = tapRgb[ti];
        radSum += c * w;
        radSqSum += (c * c) * w;
        float l = gi_luma(c);
        lumaSum += l * w;
        lumaSqSum += (l * l) * w;
    }

    float3 meanRad = weightSum > 0.0 ? (radSum / weightSum) : float3(0.0);
    float3 varRad = weightSum > 0.0 ? max(float3(0.0), radSqSum / weightSum - meanRad * meanRad) : float3(0.0);
    float3 diffAccum = all(isfinite(meanRad)) ? clamp(meanRad, float3(0.0), float3(256.0)) : float3(0.0);

    if ((tf.Flags & TRACER_RADCACHE_FLAG_ENABLED) != 0u && root.TemporalBlendSpeed < 12.0 && centerM <= 3u)
    {
        float3 cacheIrr = float3(0.0);
        float cacheCount = 0.0;
        if (tracer_radcache_lookup(tf, view.OriginAnchorCell.xyz, anchorPos, geomNormal, viewDist, false, cacheIrr, cacheCount)
            && cacheCount >= 4.0 && all(isfinite(cacheIrr)))
        {
            float mWeight = centerM <= 1u ? 0.65 : (centerM == 2u ? 0.40 : 0.20);
            float cacheBlend = mWeight * saturate((cacheCount - 3.0) / 8.0);
            diffAccum = lerp(diffAccum, clamp(cacheIrr, float3(0.0), float3(256.0)), cacheBlend);
        }
    }

    float diffuseSkyVis = saturate(skyVisAccum / float(max(totalM, 1u)));
    float meanL = weightSum > 0.0 ? (lumaSum / weightSum) : 0.0;
    float varL = weightSum > 0.0 ? max(0.0, lumaSqSum / weightSum - meanL * meanL) : 0.0;
    float rgbVar = max(varL, varRad.r * 0.35 + varRad.g * 0.45 + varRad.b * 0.20);
    float speedAtten = saturate((24.0 - root.TemporalBlendSpeed) / 12.0);
    float diffuseNoise = saturate(rgbVar / max(meanL * meanL, 1e-6)) * speedAtten;

    float3 material = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(fullCoord).xyz;
    float3 rawReflDir = reflect(-viewDir, shadingNormal);
    float3 reflDir = rawReflDir;
    if (dot(reflDir, geomNormal) < 0.0)
        reflDir = normalize(reflDir - geomNormal * dot(reflDir, geomNormal) + geomNormal * 0.05);
    float roughness = clamp(material.y, 0.02, 1.0);
    float3 specRadiance = gi_approximate_specular_fallback(
        reflDir,
        geomNormal,
        diffAccum,
        diffuseSkyVis,
        roughness,
        sharedFrame.SkyHorizonAndAmbientFloor.rgb,
        sharedFrame.SkyZenithAndFrameIndex.rgb,
        sharedFrame.SkyHorizonAndAmbientFloor.a,
        sharedFrame.HalfResMode == 0u);

    outDiff[cell] = float4(diffAccum, diffuseSkyVis);
    outSpec[cell] = float4(specRadiance, 1.0 + diffuseNoise);
}
