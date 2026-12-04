#language slang 2025
module World3DGiDemosaic;

import Core;
import World3DSceneData;
import World3DGiCommon;

[GPURoot]
public struct SharedGiDemosaicRoot
{
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId MotionTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId RawDiffuseTex;
    public GPUTextureId RawSpecularTex;
    public GPUTextureId PrevHistoryDiffuseTex;
    public GPUTextureId PrevHistorySpecularTex;
    public GPUTextureId PrevGeometryTex;
    public GPUTextureId OutDiffuseTex;
    public GPUTextureId OutSpecularTex;
    public GPUTextureId OutGeometryTex;
    public uint TraceWidth;
    public uint TraceHeight;
    public uint FullWidth;
    public uint FullHeight;
    public uint HalfResMode;
    public uint FrameIndex;
    public float TemporalBlendAlpha;
    public GPUTextureId EmissiveTex;
    public GPUTextureId OutNormalResponseTex;
    public uint InterleavedDiffuse;
    public GPUTextureId ReceiverOffsets;
    public GPUTextureId PrevMomentsTex;
    public GPUTextureId OutMomentsTex;
};

struct NormalFit
{
    float2 offset;
    float3 secondMoment;
    float4 lightMoment;
};

groupshared float4 sFullDiff[12 * 12];
groupshared float4 sFullSpec[12 * 12];
groupshared float4 sFullGeo[12 * 12];

float2 lobeLuminance(float3 diffuse, float3 specular)
{
    const float3 luma = float3(0.2126, 0.7152, 0.0722);
    return float2(dot(diffuse, luma), dot(specular, luma));
}

float4 normalResponse(NormalFit fit, float invWeight, float2 meanOffset, float2 meanLight)
{
    const float ridge = 0.0001;
    float3 covariance = fit.secondMoment * invWeight - meanOffset.xxy * meanOffset.xyy;
    covariance.xz = max(covariance.xz, 0.0) + ridge;
    float4 crossMoment = fit.lightMoment * invWeight - meanOffset.xyxy * meanLight.xxyy;
    float det = max(covariance.x * covariance.z - covariance.y * covariance.y, ridge * ridge);
    float4 slope = (covariance.zxzx * crossMoment - covariance.y * crossMoment.yxwz) / det;
    return clamp(slope / max(meanLight.xxyy, 0.001), -16.0, 16.0);
}

float4 reuseScreenDiffuse(SharedGiDemosaicRoot root, int2 coord, int2 pixel, float depth, float3 normal,
    Texture2D<float> depthTex, Texture2D<float4> normalTex, Texture2D<float4> raw, float4 sum, float weight)
{
    static const int2 offsets[8] = { int2(-2,-1), int2(-1,-2), int2(1,-2), int2(2,-1),
        int2(2,1), int2(1,2), int2(-1,2), int2(-2,1) };
    int2 size = int2(root.FullWidth, root.FullHeight);
    [unroll]
    for (int i = 0; i < 8; ++i)
    {
        int2 cell = coord + offsets[i];
        if (any(cell < 0) || any(cell >= int2(root.TraceWidth, root.TraceHeight)))
            continue;
        int2 p = int2(voxel_trace_receiver(uint2(cell), root.FrameIndex, 1u, uint2(size), root.ReceiverOffsets));
        float z = depthTex.Load(int3(p, 0));
        if (z <= 0.0 || !voxel_same_surface_depth(depthTex, size, pixel, p, depth, z))
            continue;
        float3 n = normalize(normalTex.Load(int3(p, 0)).xyz * 2.0 - 1.0);
        float wNormal = saturate((dot(normal, n) - 0.9) * 10.0);
        float2 gap = float2(p - pixel);
        float w = wNormal * wNormal * exp2(-0.08 * dot(gap, gap) - 60.0 * abs(z - depth) / depth);
        sum += raw.Load(int3(cell, 0)) * w;
        weight += w;
    }
    return sum / max(weight, 1e-5);
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID, uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID, uint lane : SV_GroupIndex)
{
    SharedGiDemosaicRoot root = gpu_load_root<SharedGiDemosaicRoot>();
    uint2 traceSize = uint2(root.TraceWidth, root.TraceHeight);
    uint2 fullSize = uint2(root.FullWidth, root.FullHeight);

    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float4> rawDiffTex = gpu_texture<Texture2D<float4>>(root.RawDiffuseTex.index);
    Texture2D<float4> rawSpecTex = gpu_texture<Texture2D<float4>>(root.RawSpecularTex.index);

    if (root.HalfResMode == 0u)
    {
        int2 tileOrigin = int2(groupId.xy) * 8 - 2;
        int2 maxT = max(int2(traceSize) - 1, int2(0));
        for (uint i = lane; i < 144u; i += 64u)
        {
            int2 p = clamp(tileOrigin + int2(i % 12u, i / 12u), int2(0), maxT);
            float d = depthTex.Load(int3(p, 0));
            sFullDiff[i] = rawDiffTex.Load(int3(p, 0));
            sFullSpec[i] = rawSpecTex.Load(int3(p, 0));
            float3 n = d > 0.0 ? normalize(normalTex.Load(int3(p, 0)).xyz * 2.0 - 1.0) : float3(0.0);
            sFullGeo[i] = float4(n, d);
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (any(id.xy >= traceSize))
        return;

    uint2 centerFull = voxel_trace_receiver(id.xy, root.FrameIndex, root.HalfResMode, fullSize, root.ReceiverOffsets);
    int3 centerFullInt = int3(int2(centerFull), 0);

    RWTexture2D<float4> outDiff = gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index);
    RWTexture2D<float4> outSpec = gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index);
    bool hasOutMoments = root.HalfResMode == 0u
        && root.OutMomentsTex.index != WORLD3D_GI_INVALID_INDEX && root.OutMomentsTex.index != 0u;

    uint centerLds = (localId.y + 2u) * 12u + (localId.x + 2u);
    float centerDepth = root.HalfResMode == 0u ? sFullGeo[centerLds].w : depthTex.Load(centerFullInt);
    if (centerDepth == 0.0)
    {
        outDiff[id.xy] = float4(0.0, 0.0, 0.0, 1.0);
        outSpec[id.xy] = float4(0.0);
        if (root.HalfResMode != 0u)
            gpu_texture<RWTexture2D<float4>>(root.OutNormalResponseTex.index)[id.xy] = float4(0.0);
        else
        {
            gpu_texture<RWTexture2D<float4>>(root.OutGeometryTex.index)[id.xy] = float4(0.0);
            if (hasOutMoments)
                gpu_texture<RWTexture2D<float4>>(root.OutMomentsTex.index)[id.xy] = float4(0.0);
        }
        return;
    }

    float4 normalSample = normalTex.Load(centerFullInt);
    float3 centerN = root.HalfResMode == 0u ? sFullGeo[centerLds].xyz : normalize(normalSample.xyz * 2.0 - 1.0);
    uint axis = voxel_normal_axis(centerN);
    NormalFit fit = (NormalFit)0;
    float4 sumDiff = float4(0.0);
    float4 sumSpec = float4(0.0);
    float sumW = 0.0;
    float sumLum = 0.0;
    float sumLumSq = 0.0;

    float4 minDiff = float4(1e9);
    float4 maxDiff = float4(-1e9);
    float4 minSpec = float4(1e9);
    float4 maxSpec = float4(-1e9);

    bool reblurMode = (root.InterleavedDiffuse & 2u) != 0u;
    Texture2D<float4> emissiveTex = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index);
    if (reblurMode && root.HalfResMode == 0u)
        centerN = decodeGeometryNormal(float2(normalSample.a, emissiveTex.Load(centerFullInt).a));

    if (reblurMode && root.HalfResMode != 0u)
    {
        float3 centerGeomN = decodeGeometryNormal(float2(normalSample.a, emissiveTex.Load(centerFullInt).a));
        int2 maxTrace = int2(traceSize) - 1;
        float mY = 0.0;
        float mY2 = 0.0;
        float mCo = 0.0;
        float mCg = 0.0;
        float mC2 = 0.0;
        float wStat = 0.0;
        float noiseSum = 0.0;

        float4 nearDiff[9];
        float4 nearSpec[9];
        float nearW[9];
        [unroll]
        for (int ni = 0; ni < 9; ++ni)
        {
            nearDiff[ni] = float4(0.0);
            nearSpec[ni] = float4(0.0);
            nearW[ni] = 0.0;
        }

        [unroll]
        for (int dy = -1; dy <= 1; ++dy)
        {
            [unroll]
            for (int dx = -1; dx <= 1; ++dx)
            {
                int slot = (dy + 1) * 3 + (dx + 1);
                int2 coordI = int2(id.xy) + int2(dx, dy);
                if (any(coordI < 0) || any(coordI > maxTrace))
                    continue;
                uint2 nCoord = uint2(coordI);
                uint2 nFull = voxel_trace_receiver(nCoord, root.FrameIndex, root.HalfResMode, fullSize, root.ReceiverOffsets);
                int3 nFullInt = int3(int2(nFull), 0);
                float nDepth = depthTex.Load(nFullInt);
                if (!(nDepth > 0.0))
                    continue;

                float4 nNormSample = normalTex.Load(nFullInt);
                float3 nGeomN = decodeGeometryNormal(float2(nNormSample.a, emissiveTex.Load(nFullInt).a));
                float cosineCheck = dot(centerGeomN, nGeomN);
                if (!(cosineCheck >= 0.85)
                    || !voxel_same_surface_depth(depthTex, int2(fullSize), int2(centerFull), int2(nFull), centerDepth, nDepth))
                    continue;

                float4 rD = rawDiffTex.Load(int3(coordI, 0));
                float4 rS = rawSpecTex.Load(int3(coordI, 0));
                float relDepth = abs(centerDepth - nDepth) / max(centerDepth, 1e-4);
                float w = exp(-relDepth * 40.0) * pow(saturate(cosineCheck), 8.0) * ((dx == 0 && dy == 0) ? 1.0 : 0.75);
                float tapNoise = saturate(abs(rS.a - saturate(rS.a)));
                float3 ycc = gi_rgb_to_ycocg(gi_tonemap_rgb(rD.rgb));

                mY += ycc.x * w;
                mY2 += ycc.x * ycc.x * w;
                mCo += ycc.y * w;
                mCg += ycc.z * w;
                mC2 += (ycc.y * ycc.y + ycc.z * ycc.z) * w;
                wStat += w;
                noiseSum += tapNoise * w;

                nearDiff[slot] = rD;
                nearSpec[slot] = rS;
                nearW[slot] = w;
            }
        }

        float invStat = rcp(max(wStat, 1e-5));
        float meanY = mY * invStat;
        float varY = max(0.0, mY2 * invStat - meanY * meanY);
        float stdY = sqrt(varY);
        float meanCo = mCo * invStat;
        float meanCg = mCg * invStat;
        float varC = max(0.0, mC2 * invStat - (meanCo * meanCo + meanCg * meanCg));
        float stdC = sqrt(varC);
        float avgNoise = wStat > 1e-5 ? (noiseSum * invStat) : 0.0;
        float darkFloorY = max(0.005, meanY * 0.25);
        float darkFloorC = max(0.002, meanY * 0.12);
        float maxY = meanY + 3.0 * max(stdY, darkFloorY);
        float maxCRad = 1.6 * max(stdC, darkFloorC);

        float4 preDiff = float4(0.0);
        float4 preSpec = float4(0.0);
        float preW = 0.0;
        [unroll]
        for (int si = 0; si < 9; ++si)
        {
            float w = nearW[si];
            if (w <= 0.0)
                continue;
            float4 rD = nearDiff[si];
            float3 ycc = gi_rgb_to_ycocg(gi_tonemap_rgb(rD.rgb));
            float2 dC = ycc.yz - float2(meanCo, meanCg);
            float cLen = length(dC);
            if (ycc.x > maxY || cLen > maxCRad)
            {
                ycc.x = min(ycc.x, maxY);
                if (cLen > maxCRad && cLen > 1e-6)
                    ycc.yz = float2(meanCo, meanCg) + dC * (maxCRad / cLen);
                rD.rgb = min(gi_untonemap_rgb(gi_ycocg_to_rgb(ycc)), float3(256.0));
            }
            preDiff += rD * w;
            preSpec += nearSpec[si] * w;
            preW += w;
        }

        static const float2 PREPASS_POISSON[8] =
        {
            float2( 0.98,  0.19) * 2.2,
            float2(-0.63,  0.78) * 2.5,
            float2( 0.22, -0.97) * 2.8,
            float2(-0.95, -0.31) * 3.1,
            float2( 0.76, -0.65) * 3.5,
            float2(-0.20,  0.98) * 3.8,
            float2(-0.89,  0.45) * 4.2,
            float2( 0.86,  0.51) * 4.5,
        };
        float ign = frac(52.9829189 * frac(dot(float2(id.xy), float2(0.06711056, 0.00583715))));
        float angle = (ign + frac(float(root.FrameIndex & 63u) * 0.6180339887)) * 6.2831853;
        float cosA = cos(angle);
        float sinA = sin(angle);
        [unroll]
        for (uint pi = 0u; pi < 8u; ++pi)
        {
            float2 o = PREPASS_POISSON[pi];
            int2 coordI = int2(id.xy) + int2(round(float2(o.x * cosA - o.y * sinA, o.x * sinA + o.y * cosA)));
            if (any(coordI < 0) || any(coordI > maxTrace))
                continue;
            uint2 nCoord = uint2(coordI);
            uint2 nFull = voxel_trace_receiver(nCoord, root.FrameIndex, root.HalfResMode, fullSize, root.ReceiverOffsets);
            int3 nFullInt = int3(int2(nFull), 0);
            float nDepth = depthTex.Load(nFullInt);
            if (!(nDepth > 0.0) || abs(nDepth - centerDepth) > 0.04 * centerDepth)
                continue;

            float4 nNormSample = normalTex.Load(nFullInt);
            float3 nGeomN = decodeGeometryNormal(float2(nNormSample.a, emissiveTex.Load(nFullInt).a));
            float cosineCheck = dot(centerGeomN, nGeomN);
            if (!(cosineCheck >= 0.85)
                || !voxel_same_surface_depth(depthTex, int2(fullSize), int2(centerFull), int2(nFull), centerDepth, nDepth))
                continue;

            float4 rD = rawDiffTex.Load(int3(coordI, 0));
            float4 rS = rawSpecTex.Load(int3(coordI, 0));
            float relDepth = abs(centerDepth - nDepth) / max(centerDepth, 1e-4);
            float w = exp(-relDepth * 40.0) * pow(saturate(cosineCheck), 8.0) * 0.45;
            float3 ycc = gi_rgb_to_ycocg(gi_tonemap_rgb(rD.rgb));
            float2 dC = ycc.yz - float2(meanCo, meanCg);
            float cLen = length(dC);
            if (ycc.x > maxY || cLen > maxCRad)
            {
                ycc.x = min(ycc.x, maxY);
                if (cLen > maxCRad && cLen > 1e-6)
                    ycc.yz = float2(meanCo, meanCg) + dC * (maxCRad / cLen);
                rD.rgb = min(gi_untonemap_rgb(gi_ycocg_to_rgb(ycc)), float3(256.0));
            }
            preDiff += rD * w;
            preSpec += rS * w;
            preW += w;
        }

        float4 centerRawD = rawDiffTex.Load(int3(int2(id.xy), 0));
        float4 centerRawS = rawSpecTex.Load(int3(int2(id.xy), 0));
        float4 spatialDiff = preW > 1e-5 ? (preDiff / preW) : centerRawD;
        float4 spatialSpec = preW > 1e-5 ? (preSpec / preW) : centerRawS;
        spatialSpec.a = 1.0 + avgNoise;

        gpu_texture<RWTexture2D<float4>>(root.OutNormalResponseTex.index)[id.xy] = float4(meanY, varY, varC, avgNoise);
        outDiff[id.xy] = spatialDiff;
        outSpec[id.xy] = spatialSpec;
        return;
    }

    int2 maxTrace = int2(traceSize) - 1;
    for (int dy = -1; dy <= 1; ++dy)
    {
        for (int dx = -1; dx <= 1; ++dx)
        {
            float nDepth;
            float3 nNormal;
            float4 rD;
            float4 rS;
            if (root.HalfResMode == 0u)
            {
                int ldsIdx = (int(localId.y) + 2 + dy) * 12 + (int(localId.x) + 2 + dx);
                float4 g = sFullGeo[ldsIdx];
                nDepth = g.w;
                if (nDepth == 0.0)
                    continue;
                nNormal = g.xyz;
                if (reblurMode)
                {
                    int2 candP = clamp(int2(id.xy) + int2(dx, dy), int2(0), maxTrace);
                    int3 candInt = int3(candP, 0);
                    nNormal = decodeGeometryNormal(float2(normalTex.Load(candInt).a, emissiveTex.Load(candInt).a));
                    if (dot(centerN, nNormal) < 0.85 || abs(nDepth - centerDepth) > 0.03 * centerDepth)
                        continue;
                }
                rD = sFullDiff[ldsIdx];
                rS = sFullSpec[ldsIdx];
            }
            else
            {
                uint2 nCoord = uint2(clamp(int2(id.xy) + int2(dx, dy), int2(0), maxTrace));
                uint2 nFull = voxel_trace_receiver(nCoord, root.FrameIndex, root.HalfResMode, fullSize, root.ReceiverOffsets);
                int3 nFullInt = int3(int2(nFull), 0);

                nDepth = depthTex.Load(nFullInt);
                if (nDepth == 0.0)
                    continue;

                nNormal = normalize(normalTex.Load(nFullInt).xyz * 2.0 - 1.0);
                float cosineCheck = dot(centerN, nNormal);
                if (!(cosineCheck >= 0.8)
                    || !voxel_same_surface_depth(depthTex, int2(fullSize), int2(centerFull), int2(nFull), centerDepth, nDepth))
                    continue;
                rD = rawDiffTex.Load(int3(int2(nCoord), 0));
                rS = rawSpecTex.Load(int3(int2(nCoord), 0));
            }

            float cosine = dot(centerN, nNormal);
            float relDepth = abs(centerDepth - nDepth) / max(centerDepth, 1e-4);
            float wDepth = exp(-relDepth * 40.0);
            float wNormal = pow(saturate(cosine), 12.0);
            float wSpatial = (dx == 0 && dy == 0) ? 1.0 : 0.75;
            float w = wDepth * wNormal * wSpatial;
            if (root.HalfResMode != 0u)
            {
                uint2 nCoord = uint2(clamp(int2(id.xy) + int2(dx, dy), int2(0), maxTrace));
                uint2 nFull = voxel_trace_receiver(nCoord, root.FrameIndex, root.HalfResMode, fullSize, root.ReceiverOffsets);
                float2 gap = max(abs(float2(nFull) - float2(centerFull)), 1.0);
                w /= gap.x * gap.y;
                float2 q = voxel_normal_coords(nNormal - centerN, axis);
                fit.offset += w * q;
                fit.secondMoment += (w * q.xxy) * q.xyy;
                fit.lightMoment += (w * q.xyxy) * lobeLuminance(rD.rgb, rS.rgb).xxyy;
            }
            else
            {
                float lum = gi_tonemap_luma(gi_luma(rD.rgb));
                sumLum += lum * w;
                sumLumSq += lum * lum * w;
            }

            sumDiff += rD * w;
            sumSpec += rS * w;
            sumW += w;

            if (root.HalfResMode == 0u && w > 0.1)
            {
                minDiff = min(minDiff, rD);
                maxDiff = max(maxDiff, rD);
                minSpec = min(minSpec, rS);
                maxSpec = max(maxSpec, rS);
            }
        }
    }

    float4 spatialDiff = sumW > 1e-5 ? sumDiff / sumW : (root.HalfResMode == 0u ? sFullDiff[centerLds] : rawDiffTex.Load(int3(int2(id.xy), 0)));
    float4 spatialSpec = sumW > 1e-5 ? sumSpec / sumW : (root.HalfResMode == 0u ? sFullSpec[centerLds] : rawSpecTex.Load(int3(int2(id.xy), 0)));
    if (sumW <= 1e-5)
    {
        minDiff = maxDiff = spatialDiff;
        minSpec = maxSpec = spatialSpec;
    }

    if (root.HalfResMode != 0u)
    {
        if (root.InterleavedDiffuse != 0u)
        {
            spatialDiff = reuseScreenDiffuse(root, int2(id.xy), int2(centerFull), centerDepth, centerN,
                depthTex, normalTex, rawDiffTex, sumDiff, sumW);
            gpu_texture<RWTexture2D<float4>>(root.OutNormalResponseTex.index)[id.xy] = float4(0.0);
        }
        else
        {
            float invWeight = rcp(max(sumW, 1e-5));
            float2 meanOffset = fit.offset * invWeight;
            float4 response = normalResponse(fit, invWeight, meanOffset, lobeLuminance(spatialDiff.rgb, spatialSpec.rgb));
            float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(centerFullInt).a;
            float3 geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
            float2 toGeometry = voxel_normal_coords(geomNormal - centerN, axis) - meanOffset;
            float2 shift = float2(dot(response.xy, toGeometry), dot(response.zw, toGeometry));
            float2 scale = rcp(max(1.0, max(-2.0 * shift, shift)));
            float2 gain = 1.0 + shift * scale;
            spatialDiff.rgb *= gain.x;
            spatialSpec.rgb *= gain.y;
            gpu_texture<RWTexture2D<float4>>(root.OutNormalResponseTex.index)[id.xy] = response * (scale / gain).xxyy;
        }
    }
    else
    {
        float noise = root.InterleavedDiffuse != 0u ? gi_unpack_diffuse_noise(spatialSpec) : 0.0;
        float logDepth = log2(centerDepth);
        gpu_texture<RWTexture2D<float4>>(root.OutGeometryTex.index)[id.xy] = float4(centerN, logDepth);

        float meanLum = sumW > 1e-5 ? (sumLum / sumW) : gi_tonemap_luma(gi_luma(spatialDiff.rgb));
        float spatialVar = sumW > 1e-5 ? max(0.0, (sumLumSq / sumW) - meanLum * meanLum) : 0.0;
        float spatialLum = gi_tonemap_luma(gi_luma(spatialDiff.rgb));
        float outM1 = spatialLum;
        float outM2 = spatialLum * spatialLum;
        float outHistLen = 1.0;
        float outVar = spatialVar;

        if (root.TemporalBlendAlpha < 0.999)
        {
            GiHistoryTextures prev = { root.MotionTex, root.MaterialTex, root.PrevHistoryDiffuseTex, root.PrevHistorySpecularTex, root.PrevGeometryTex };
            GiHistorySample h;
            GiHistoryMomentsSample prevMom;
            if (reblurMode)
            {
                if (gi_try_sample_history_reblur(prev, root.PrevMomentsTex, centerFull, fullSize, logDepth, centerN, false, 0u, h, prevMom))
                {
                    float slowAlphaFloor = root.TemporalBlendAlpha < 0.15 ? min(root.TemporalBlendAlpha * 0.5, 1.0 / 32.0) : root.TemporalBlendAlpha;
                    float maxSlow = min(48.0, rcp(max(slowAlphaFloor, 1.0 / 48.0)));
                    float fastLen = min(prevMom.histLen + 1.0, 6.0);
                    float fastAlpha = max(1.0 / 6.0, rcp(max(fastLen, 1.0)));
                    float4 fastDiff = lerp(h.specular, spatialDiff, fastAlpha);

                    float fastLum = gi_tonemap_luma(gi_luma(fastDiff.rgb));
                    float slowLum = gi_tonemap_luma(gi_luma(h.diffuse.rgb));
                    float lumDelta = abs(fastLum - slowLum) / max(0.06, max(fastLum, slowLum));
                    float colDelta = length(fastDiff.rgb - h.diffuse.rgb) / max(0.08, max(length(fastDiff.rgb), length(h.diffuse.rgb)));
                    float changeSignal = smoothstep(0.22, 0.70, max(lumDelta, colDelta * 0.85)) * saturate((prevMom.histLen - 2.0) / 4.0);

                    float effPrevLen = lerp(min(prevMom.histLen, maxSlow), min(prevMom.histLen, 3.0), changeSignal);
                    float histLen = min(effPrevLen + 1.0, maxSlow);
                    float alphaSlow = max(lerp(slowAlphaFloor, root.TemporalBlendAlpha, changeSignal), rcp(max(histLen, 1.0)));
                    float3 currRgb = spatialDiff.rgb;
                    if (histLen >= 4.0 && changeSignal < 0.25)
                    {
                        float slowL = gi_luma(h.diffuse.rgb);
                        float currL = gi_luma(currRgb);
                        float maxAllowedL = max(slowL * 5.0 + 0.08, 0.15);
                        if (currL > maxAllowedL)
                            currRgb *= maxAllowedL / currL;
                    }
                    spatialDiff = lerp(h.diffuse, float4(currRgb, spatialDiff.a), alphaSlow);
                    spatialSpec = fastDiff;

                    float momAlpha = max(0.2, rcp(max(histLen, 1.0)));
                    outM1 = lerp(prevMom.moments.x, spatialLum, momAlpha);
                    outM2 = lerp(prevMom.moments.y, spatialLum * spatialLum, momAlpha);
                    float tempVar = max(0.0, outM2 - outM1 * outM1);
                    outHistLen = histLen;
                    float lowHist = saturate(1.0 - (histLen - 1.0) / 5.0);
                    outVar = lerp(tempVar, max(spatialVar, tempVar), lowHist);
                    outVar = max(outVar, noise * (0.04 * spatialLum * spatialLum + 0.002) * max(lowHist, 0.15));
                }
                else
                {
                    spatialSpec = spatialDiff;
                    outVar = max(spatialVar, noise * (0.04 * spatialLum * spatialLum + 0.002));
                }
            }
            else if (gi_try_sample_history_with_moments(prev, root.PrevMomentsTex, centerFull, fullSize, logDepth, centerN, false, 0u, h, prevMom))
            {
                float histLen = min(prevMom.histLen + 1.0, 32.0);
                float alpha = hasOutMoments ? max(root.TemporalBlendAlpha, rcp(histLen)) : root.TemporalBlendAlpha;
                gi_blend_history(h, alpha, root.InterleavedDiffuse != 0u, noise, minDiff, maxDiff, minSpec, maxSpec, spatialDiff, spatialSpec);
                float momAlpha = max(0.2, rcp(histLen));
                outM1 = lerp(prevMom.moments.x, spatialLum, momAlpha);
                outM2 = lerp(prevMom.moments.y, spatialLum * spatialLum, momAlpha);
                float tempVar = max(0.0, outM2 - outM1 * outM1);
                outHistLen = histLen;
                outVar = histLen < 4.0 ? lerp(spatialVar, tempVar, saturate((histLen - 1.0) / 3.0)) : tempVar;
            }
        }
        else if (reblurMode)
        {
            spatialSpec = spatialDiff;
        }
        if (hasOutMoments)
            gpu_texture<RWTexture2D<float4>>(root.OutMomentsTex.index)[id.xy] = float4(outM1, outM2, outHistLen, outVar);
    }

    outDiff[id.xy] = spatialDiff;
    outSpec[id.xy] = spatialSpec;
}
