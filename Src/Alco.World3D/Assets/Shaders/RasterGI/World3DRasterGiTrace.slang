#language slang 2025
module World3DRasterGiTrace;

import Core;
import SharedSampler;
import World3DAtmosphere;
import World3DSceneData;
import World3DScreenTrace;
import World3DVoxelCommon;

[GPURoot]
public struct RasterGiTraceRoot
{
    public GPUBufferView Frame;
    public GPUBufferView Views;
    public GPUBufferView WorkCounters;
    public GPUBufferView MissRequests;
    public GPUBufferView MissResults;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId BounceSource;
    public GPUTextureId HiZ;
    public GPUTextureId ReceiverOffsets;
    public GPUTextureId PrevMomentsTex;
    public GPUTextureId OutDiffuseTex;
    public GPUTextureId OutSpecularTex;
    public GPUTextureId OutCoverage;
    public GPUTextureId OutCellFlags;
    public uint SsrtgiFlags; // bit 0: enabled; bit 1: screen only; bit 2: 8-direction reference; bit 3: adaptive 4->2.
    public float SsrtgiMaxDistance;
    public uint HiZMipCount;
    public uint BounceMipCount;
    public uint MaxRaysPerCell;
};

float3 evaluateSkyFallback(float3 dir, float3 horizon, float3 zenith, float ambientFloor)
{
    return voxel_evaluate_sky_fallback(dir, horizon, zenith, ambientFloor);
}

struct DiffuseScreenReceiver
{
    float4 clipOrigin;
    float bias;
    World3DScreenMarch march;
};

bool prepareDiffuseScreen(RasterGiTraceRoot root, World3DView view, float depth, uint2 fullSize, bool only,
    float3 eyeRelPos, float3 biasNormal, out DiffuseScreenReceiver screen)
{
    screen = (DiffuseScreenReceiver)0;
    if ((root.SsrtgiFlags & 1u) == 0u || root.BounceSource.index == WORLD3D_VOXEL_INVALID_INDEX
        || root.HiZ.index == WORLD3D_VOXEL_INVALID_INDEX || root.HiZMipCount == 0u || root.SsrtgiMaxDistance <= 0.0)
        return false;

    float nearPlane = view.EyeLocalNear.w;
    float viewZ = nearPlane / depth;
    float projScaleY = length(float3(view.CameraVP[0].y, view.CameraVP[1].y, view.CameraVP[2].y));
    float metersPerPixel = viewZ / max(0.5 * float(fullSize.y) * projScaleY, 1e-5);
    if (root.SsrtgiMaxDistance < (only ? 1.5 : 8.0) * metersPerPixel)
        return false;

    screen.bias = clamp(0.75 * metersPerPixel, 0.001, 0.025);
    screen.clipOrigin = mul(float4(eyeRelPos + biasNormal * screen.bias, 1.0), view.CameraVP);
    screen.march.nearPlane = nearPlane;
    screen.march.thickness = min(clamp(1.5 * metersPerPixel, 0.004, 0.08), 0.1 * root.SsrtgiMaxDistance);
    screen.march.maxSteps = 40u;
    screen.march.hiZMipCount = int(root.HiZMipCount);
    return screen.clipOrigin.w >= nearPlane;
}

/// Returns the rotation and equal-area radial offset for a trace cell on the submitted frame.
public float2 diffuseScreenPhase(uint2 cell, uint frameIndex, float2 noise)
{
    return voxel_diffuse_screen_phase(cell, frameIndex, noise);
}

/// Samples opposite azimuths together in equal-area annuli on the projected cosine disk.
public float3 sampleDiffusePair(uint i, uint count, float2 phase, float3 normal, float3 tangent, float3 bitangent)
{
    return voxel_sample_diffuse_pair(i, count, phase, normal, tangent, bitangent);
}

void countScreenResult(GPUBufferView counters, World3DDiffuseScreenSample sample)
{
    SsrtgiCounter outcome = SsrtgiCounter.InvalidRays;
    switch (sample.reason)
    {
    case WORLD3D_SCREEN_END_HORIZON: outcome = SsrtgiCounter.HemisphereRejected; break;
    case WORLD3D_SCREEN_END_HIT:
        outcome = sample.resolved == 1.0 ? SsrtgiCounter.FullSurfaceHits : SsrtgiCounter.PartialSurfaceHits;
        break;
    case WORLD3D_SCREEN_END_INELIGIBLE: outcome = SsrtgiCounter.IneligibleSurfaceHits; break;
    case WORLD3D_SCREEN_END_SKY: outcome = SsrtgiCounter.SkyHits; break;
    case WORLD3D_SCREEN_END_FRUSTUM:
        voxel_count_work(counters, SsrtgiCounter.FrustumExits, 1u);
        outcome = SsrtgiCounter.ClearRays;
        break;
    case WORLD3D_SCREEN_END_RANGE: outcome = SsrtgiCounter.ClearRays; break;
    case WORLD3D_SCREEN_END_OCCLUDED: outcome = SsrtgiCounter.OccludedRays; break;
    case WORLD3D_SCREEN_END_BUDGET: outcome = SsrtgiCounter.BudgetExits; break;
    }
    voxel_count_work(counters, outcome, 1u);
}

uint resolveAdaptiveLobeCount(RasterGiTraceRoot root, uint baseLobes, float nearPlane, uint2 fullPixel, uint2 fullSize)
{
    if (baseLobes != 4u || (root.SsrtgiFlags & 8u) == 0u
        || root.PrevMomentsTex.index == WORLD3D_VOXEL_INVALID_INDEX || root.PrevMomentsTex.index == 0u
        || root.HiZ.index == WORLD3D_VOXEL_INVALID_INDEX)
        return baseLobes;

    float4 moments = gpu_texture<Texture2D<float4>>(root.PrevMomentsTex.index).Load(int3(fullPixel, 0));
    float relVar = moments.w / max(moments.x * moments.x, 1e-4);
    if (moments.z < 12.0 || relVar >= 0.0025)
        return baseLobes;

    int2 hizDims = max(int2(1), int2(fullSize >> 1u));
    int2 hizCell = min(int2(fullPixel >> 1u), hizDims - 1);
    float2 z0 = gpu_texture<Texture2D<float2>>(root.HiZ.index).Load(int3(hizCell, 0));
    if (z0.x <= 0.0 || z0.y <= 0.0)
        return baseLobes;

    float nearLinZ = nearPlane / z0.y;
    float farLinZ = nearPlane / z0.x;
    if ((farLinZ - nearLinZ) / max(nearLinZ, 1e-4) >= 0.05)
        return baseLobes;

    return 2u;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain<let collectWork : bool>(uint3 id : SV_DispatchThreadID)
{
    RasterGiTraceRoot root = gpu_load_root<RasterGiTraceRoot>();
    World3DVoxelFrameGpu frame = gpu_load<World3DVoxelFrameGpu>(root.Frame, 0u);
    uint2 traceSize = uint2(frame.TraceWidth, frame.TraceHeight);
    if (any(id.xy >= traceSize))
        return;

    uint2 fullSize = uint2(frame.FullWidth, frame.FullHeight);
    uint frameIdx = uint(frame.SkyZenithAndFrameIndex.w);
    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);

    uint2 fullPixel = voxel_trace_receiver(id.xy, frameIdx, frame.HalfResMode, fullSize, root.ReceiverOffsets);
    float depth = depthTex.Load(int3(fullPixel, 0));
    bool screenOnly = (root.SsrtgiFlags & 3u) == 3u;

    RWTexture2D<float4> outDiff = gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index);
    RWTexture2D<float4> outSpec = gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index);
    bool writeCellFlags = !screenOnly && root.OutCellFlags.index != WORLD3D_VOXEL_INVALID_INDEX;

    if (depth == 0.0)
    {
        outDiff[id.xy] = float4(0.0, 0.0, 0.0, 1.0);
        outSpec[id.xy] = float4(0.0);
        if (root.OutCoverage.index != WORLD3D_VOXEL_INVALID_INDEX)
            gpu_texture<RWTexture2D<float>>(root.OutCoverage.index)[id.xy] = -1.0;
        if (writeCellFlags)
            gpu_texture<RWTexture2D<uint>>(root.OutCellFlags.index)[id.xy] = WORLD3D_GI_CELL_SKY;
        return;
    }

    int3 fullCoord = int3(int2(fullPixel), 0);
    float2 uv = (float2(fullPixel) + 0.5) * view.ViewportSizeInvSize.zw;
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    float3 eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);
    float4 normalSample = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(fullCoord);
    float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(fullCoord).a;
    float3 shadingNormal = normalize(normalSample.xyz * 2.0 - 1.0);
    float3 geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
    float2 bn = gpu_texture<Texture2D<float4>>(frame.BlueNoiseTex.index).Load(int3(int2(id.xy & 63u), 0)).xy;

    float3 viewDir = -normalize(eyeRelPos);
    float3 biasNormal = dot(geomNormal, viewDir) >= 0.0 ? geomNormal : -geomNormal;
    DiffuseScreenReceiver screen;
    bool useScreen = prepareDiffuseScreen(root, view, depth, fullSize, screenOnly, eyeRelPos, biasNormal, screen);

    if (!useScreen)
    {
        if (screenOnly)
        {
            outDiff[id.xy] = float4(0.0);
            outSpec[id.xy] = float4(0.0);
            if (root.OutCoverage.index != WORLD3D_VOXEL_INVALID_INDEX)
                gpu_texture<RWTexture2D<float>>(root.OutCoverage.index)[id.xy] = 0.0;
            if (collectWork)
                voxel_count_work(root.WorkCounters, SsrtgiCounter.Receivers, 1u);
            return;
        }
        if (writeCellFlags)
            gpu_texture<RWTexture2D<uint>>(root.OutCellFlags.index)[id.xy] = WORLD3D_GI_CELL_LEGACY_VOXEL;
        if (root.OutCoverage.index != WORLD3D_VOXEL_INVALID_INDEX)
            gpu_texture<RWTexture2D<float>>(root.OutCoverage.index)[id.xy] = 0.0;
        return;
    }

    float3 n = shadingNormal;
    float3 tangent = n.z > -0.9999 ? float3(1.0 - n.x * n.x / (1.0 + n.z), -n.x * n.y / (1.0 + n.z), -n.x)
        : normalize(cross(float3(0.0, 1.0, 0.0), n));
    float3 bitangent = cross(shadingNormal, tangent);
    float2 screenPhase = diffuseScreenPhase(id.xy, frameIdx, bn);

    uint maxRays = max(2u, min(root.MaxRaysPerCell, 8u));
    uint baseLobes = min((root.SsrtgiFlags & 4u) != 0u ? 8u : maxRays, maxRays);
    uint lobeCount = min(resolveAdaptiveLobeCount(root, baseLobes, view.EyeLocalNear.w, fullPixel, fullSize), maxRays);
    float weight = rcp(float(lobeCount));

    float3 diffAccum = float3(0.0);
    float3 sampledSky = float3(0.0);
    float3 visibleSky = float3(0.0);
    float2 secondMoment = float2(0.0);
    const float3 luma = float3(0.2126, 0.7152, 0.0722);
    float visAccum = 0.0;
    float coverage = 0.0;

    uint cellIdx = id.y * traceSize.x + id.x;
    uint baseSlot = cellIdx * maxRays;

    World3DDiffuseScreenWork work = (World3DDiffuseScreenWork)0;
    uint bounceMipCount = max(1u, root.BounceMipCount);

    for (uint i = 0u; i < lobeCount; ++i)
    {
        float3 dir = sampleDiffusePair(i, lobeCount, screenPhase, shadingNormal, tangent, bitangent);
        World3DDiffuseScreenSample sample = world3d_trace_diffuse_screen_ray<collectWork>(screen.clipOrigin, dir, geomNormal,
            root.SsrtgiMaxDistance, fullSize, screen.march, view, depthTex, root.HiZ, root.NormalTex,
            root.EmissiveTex, root.BounceSource, int2(fullPixel), work, bounceMipCount);
        if (collectWork) countScreenResult(root.WorkCounters, sample);

        float4 tap = float4(0.0);
        tap.rgb = sample.radiance * sample.resolved;
        if (sample.kind == WORLD3D_SCREEN_SKY)
            tap.a = sample.resolved;
        else if (screenOnly && sample.kind == WORLD3D_SCREEN_CLEAR)
            tap.a = smoothstep(screen.bias, screen.bias * 8.0, sample.hit.clearDistance);
        else if (screenOnly && sample.kind == WORLD3D_SCREEN_OPEN_HINT)
            tap.a = sample.hit.confidence;

        if (!screenOnly)
        {
            uint slot = baseSlot + i;
            uint vis16 = uint(round(saturate(tap.a) * 65535.0));
            gpu_store<uint2>(root.MissResults, slot, uint2(voxel_rgb9e5_encode(tap.rgb), vis16));

            float axialClearDistance;
            float residualWeight = sample.continuationWeight(axialClearDistance);
            if (residualWeight > 0.0)
            {
                float clearNorm = sample.kind == WORLD3D_SCREEN_CLEAR
                    ? saturate(axialClearDistance / max(root.SsrtgiMaxDistance, 1e-4))
                    : 0.0;
                uint clear16 = uint(round(clearNorm * 65535.0));
                uint w15 = max(1u, uint(round(saturate(residualWeight) * 32767.0)));
                uint isClearBit = sample.kind == WORLD3D_SCREEN_CLEAR ? 0x80000000u : 0u;
                gpu_store<uint2>(root.MissRequests, slot, uint2(voxel_oct_pack_u16(dir), clear16 | (w15 << 16u) | isClearBit));
            }
            else
            {
                gpu_store<uint2>(root.MissRequests, slot, uint2(0u, 0u));
            }
        }
        else
        {
            float3 environment = evaluateSkyFallback(dir, frame.SkyHorizonAndAmbientFloor.rgb,
                frame.SkyZenithAndFrameIndex.rgb, frame.SkyHorizonAndAmbientFloor.a);
            float2 evidence = float2(dot(tap.rgb, luma), tap.a);
            secondMoment += evidence * evidence * weight;
            sampledSky += environment * weight;
            visibleSky += environment * (tap.a * weight);
            diffAccum += tap.rgb * weight;
            visAccum += tap.a * weight;
        }
        coverage += sample.resolved * weight;
    }

    coverage = saturate(coverage);
    if (root.OutCoverage.index != WORLD3D_VOXEL_INVALID_INDEX)
        gpu_texture<RWTexture2D<float>>(root.OutCoverage.index)[id.xy] = coverage;

    if (collectWork)
    {
        voxel_count_work(root.WorkCounters, SsrtgiCounter.Receivers, 1u);
        voxel_count_work(root.WorkCounters, SsrtgiCounter.ScreenReceivers, 1u);
        voxel_count_work(root.WorkCounters, SsrtgiCounter.MarchedRays, work.marchedRays);
        voxel_count_work(root.WorkCounters, SsrtgiCounter.SkyProofs, work.skyProofs);
        voxel_count_work(root.WorkCounters, SsrtgiCounter.HiZLoads, work.hiZLoads);
        voxel_count_work(root.WorkCounters, SsrtgiCounter.DepthLoads, work.depthLoads);
        voxel_count_work(root.WorkCounters, SsrtgiCounter.PlaneTests, work.planeTests);
        voxel_count_work(root.WorkCounters, SsrtgiCounter.CellAdvances, work.cellAdvances);
    }

    if (screenOnly)
    {
        float3 sky = world3d_diffuse_environment(shadingNormal.z, frame.SkyHorizonAndAmbientFloor.rgb,
            frame.SkyZenithAndFrameIndex.rgb, frame.SkyHorizonAndAmbientFloor.a);
        float2 meanEvidence = float2(dot(diffAccum, luma), visAccum);
        float skyLuma = dot(sky, luma);
        float variance = dot(max(0.0, secondMoment - meanEvidence * meanEvidence), float2(1.0, skyLuma * skyLuma));
        diffAccum += sky * saturate(visibleSky / max(sampledSky, 1e-6));
        float mean = max(dot(diffAccum, luma), 0.005);
        float diffuseNoise = saturate(4.0 * variance / (float(lobeCount) * mean * mean));
        outDiff[id.xy] = float4(diffAccum, saturate(visAccum));
        outSpec[id.xy] = float4(0.0, 0.0, 0.0, -diffuseNoise);
        return;
    }

    for (uint i = lobeCount; i < maxRays; ++i)
        gpu_store<uint2>(root.MissRequests, baseSlot + i, uint2(0u, 0u));

    if (writeCellFlags)
        gpu_texture<RWTexture2D<uint>>(root.OutCellFlags.index)[id.xy] = voxel_encode_lobe_bits(lobeCount);
    outSpec[id.xy] = float4(coverage, 0.0, 0.0, 0.0);
}
