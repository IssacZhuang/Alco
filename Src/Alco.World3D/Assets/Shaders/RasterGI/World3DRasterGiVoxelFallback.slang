#language slang 2025
module World3DRasterGiVoxelFallback;

import Core;
import SharedSampler;
import World3DAtmosphere;
import World3DSceneData;
import World3DShadowSample;
import World3DVoxelCommon;

[GPURoot]
public struct RasterGiVoxelFallbackRoot
{
    public GPUBufferView Frame;
    public GPUBufferView Views;
    public GPUBufferView ShadowFrame;
    public GPUBufferView WorkCounters;
    public GPUBufferView BinMeta;
    public GPUBufferView SortedMissSlots;
    public GPUBufferView LegacyCells;
    public GPUBufferView MissRequests;
    public GPUBufferView MissResults;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId ReceiverOffsets;
    public GPUTextureId Vol0;
    public GPUTextureId Vol1;
    public GPUTextureId Vol2;
    public GPUTextureId Vol3;
    public GPUTextureId OutDiffuseTex;
    public GPUTextureId OutSpecularTex;
    public GPUTextureId OutCoverage;
    public float SsrtgiMaxDistance;
    public uint MaxRaysPerCell;
    public uint Mode; // 0 = Binned octant misses, 1 = Compacted legacy cells, 2 = Direct 5-cone voxel path
    public uint OctantIndex;
};

struct RsmReceiverSample
{
    float3 position;
    float3 normal;
    float3 bounce;
};

groupshared RsmReceiverSample sRsmTile[8 * 8];

float3 filterHalfRateRsm(uint lane, float3 position, float3 normal, float3 geomNormal, float3 bounce, float footprint)
{
    RsmReceiverSample receiver = { position, normal, bounce };
    sRsmTile[lane] = receiver;
    GroupMemoryBarrierWithGroupSync();
    if (all(normal == 0.0))
        return float3(0.0);

    static const uint offsets[3] = { 2u, 2u * 8u, 2u + 2u * 8u };
    float invFootprint = rcp(max(footprint, 1e-4));
    float sumW = 1.0;
    [unroll]
    for (uint i = 0u; i < 3u; ++i)
    {
        RsmReceiverSample tap = sRsmTile[lane ^ offsets[i]];
        float3 offset = (tap.position - position) * invFootprint;
        float wDistance = saturate(1.0 - dot(offset, offset));
        float wPlane = saturate(1.0 - 16.0 * abs(dot(offset, geomNormal)));
        float wNormal = saturate((dot(normal, tap.normal) - 0.95) * 20.0);
        float w = wDistance * wPlane * wNormal;
        bounce += tap.bounce * w;
        sumW += w;
    }
    return bounce / sumW;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain<let collectWork : bool>(uint3 id : SV_DispatchThreadID, uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    RasterGiVoxelFallbackRoot root = gpu_load_root<RasterGiVoxelFallbackRoot>();
    World3DVoxelFrameGpu frame = gpu_load<World3DVoxelFrameGpu>(root.Frame, 0u);
    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);

    uint2 traceSize = uint2(frame.TraceWidth, frame.TraceHeight);
    uint2 fullSize = uint2(frame.FullWidth, frame.FullHeight);
    uint frameIdx = uint(frame.SkyZenithAndFrameIndex.w);
    float voxelSize0 = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, 0u).OriginVoxelSize.w;
    World3DVoxelCascadeGpu cLast = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, WORLD3D_VOXEL_CASCADE_COUNT - 1u);
    float maxTraceDist = cLast.OriginVoxelSize.w * float(cLast.BricksPerAxis * WORLD3D_VOXEL_BRICK_SIZE) * 0.5;

    if (root.Mode == 0u)
    {
        uint linearIdx = groupId.x * 64u + lane;
        uint oct = min(root.OctantIndex, 7u);
        uint count = gpu_load<uint>(root.BinMeta, oct);
        if (linearIdx >= count)
            return;
        uint offset = gpu_load<uint>(root.BinMeta, 8u + oct);
        uint slot = gpu_load<uint>(root.SortedMissSlots, offset + linearIdx);
        uint maxRays = max(2u, min(root.MaxRaysPerCell, 8u));
        uint cellIdx = slot / maxRays;
        uint rayIdx = slot - cellIdx * maxRays;
        uint2 cell = uint2(cellIdx % traceSize.x, cellIdx / traceSize.x);
        uint2 fullPixel = voxel_trace_receiver(cell, frameIdx, frame.HalfResMode, fullSize, root.ReceiverOffsets);
        float depth = depthTex.Load(int3(fullPixel, 0));
        if (depth == 0.0)
            return;

        int3 fullCoord = int3(int2(fullPixel), 0);
        float2 uv = (float2(fullPixel) + 0.5) * view.ViewportSizeInvSize.zw;
        float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
        float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
        float3 eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);
        float3 anchorRelPos = eyeRelPos + float3(view.EyeCell.xyz - view.OriginAnchorCell.xyz) * WORLD3D_CELL_SIZE + view.EyeLocalNear.xyz;
        float4 normalSample = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(fullCoord);
        float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(fullCoord).a;
        float3 shadingNormal = normalize(normalSample.xyz * 2.0 - 1.0);
        float3 geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
        float3 viewDir = -normalize(eyeRelPos);
        float3 biasNormal = dot(geomNormal, viewDir) >= 0.0 ? geomNormal : -geomNormal;

        float localVoxelSize = voxel_compute_local_voxel_size(frame, anchorRelPos);
        float3 originBiasPerVoxel = biasNormal * 1.45 + shadingNormal * 0.45;
        float3 diffuseBias = originBiasPerVoxel * voxelSize0;
        float3 diffuseOrigin = anchorRelPos + diffuseBias;
        float diffuseClearance = max(0.0, 1.5 * localVoxelSize - max(1.5 * voxelSize0, dot(diffuseBias, biasNormal)));

        uint2 req = gpu_load<uint2>(root.MissRequests, slot);
        float3 dir = voxel_oct_unpack_u16(req.x);
        float clearNorm = float(req.y & 0xFFFFu) / 65535.0;
        float residualWeight = float((req.y >> 16u) & 0x7FFFu) / 32767.0;
        bool isClear = (req.y & 0x80000000u) != 0u;

        const float tanHalfDiffuse = 0.57735027;
        float minDist = diffuseClearance / max(0.25, dot(dir, biasNormal));
        if (isClear)
        {
            float axialClearDistance = clearNorm * root.SsrtgiMaxDistance;
            float start = axialClearDistance * (1.0 - tanHalfDiffuse) - dot(diffuseOrigin - anchorRelPos, dir);
            minDist = max(minDist, start - voxelSize0);
        }

        float4 voxel = voxel_trace_cone(frame, root.Vol0, root.Vol1, root.Vol2, root.Vol3,
            diffuseOrigin, dir, tanHalfDiffuse, voxelSize0, minDist, maxTraceDist, rayIdx == 0u ? 14u : 12u);

        uint2 prev = gpu_load<uint2>(root.MissResults, slot);
        float3 prevRgb = voxel_rgb9e5_decode(prev.x);
        float prevA = float(prev.y & 0xFFFFu) / 65535.0;
        float3 totalRgb = prevRgb + voxel.rgb * residualWeight;
        float totalA = saturate(prevA + voxel.a * residualWeight);
        gpu_store<uint2>(root.MissResults, slot, uint2(voxel_rgb9e5_encode(totalRgb), uint(round(totalA * 65535.0))));

        if (collectWork)
            voxel_count_work(root.WorkCounters, SsrtgiCounter.ScreenFallbackCones, 1u);
        return;
    }

    // Converge Mode 1 (compacted legacy cells) and Mode 2 (full direct 5-cone voxel path).
    bool isLegacyMode = root.Mode == 1u;
    bool inBounds = false;
    uint2 cell = id.xy;
    if (isLegacyMode)
    {
        uint linearIdx = groupId.x * 64u + lane;
        uint legacyCount = gpu_load<uint>(root.BinMeta, 24u);
        if (linearIdx >= legacyCount)
            return;
        uint cellIdx = gpu_load<uint>(root.LegacyCells, linearIdx);
        cell = uint2(cellIdx % traceSize.x, cellIdx / traceSize.x);
        inBounds = true;
    }
    else
    {
        inBounds = all(cell < traceSize);
    }

    uint2 fullPixel = 0u;
    float depth = 0.0;
    if (inBounds)
    {
        fullPixel = voxel_trace_receiver(cell, frameIdx, frame.HalfResMode, fullSize, root.ReceiverOffsets);
        depth = depthTex.Load(int3(fullPixel, 0));
    }

    float3 eyeRelPos = float3(0.0);
    float3 anchorRelPos = float3(0.0);
    float3 shadingNormal = float3(0.0);
    float3 geomNormal = float3(0.0);
    float2 bn = float2(0.0);
    int3 fullCoord = int3(int2(fullPixel), 0);
    if (depth != 0.0)
    {
        float2 uv = (float2(fullPixel) + 0.5) * view.ViewportSizeInvSize.zw;
        float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
        float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
        eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);
        anchorRelPos = eyeRelPos + float3(view.EyeCell.xyz - view.OriginAnchorCell.xyz) * WORLD3D_CELL_SIZE + view.EyeLocalNear.xyz;
        float4 normalSample = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(fullCoord);
        float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(fullCoord).a;
        shadingNormal = normalize(normalSample.xyz * 2.0 - 1.0);
        geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
        bn = gpu_texture<Texture2D<float4>>(frame.BlueNoiseTex.index).Load(int3(int2(cell & 63u), 0)).xy;
    }

    float3 rsmBounce = float3(0.0);
    World3DShadowFrameGpu shadowFrame = gpu_load<World3DShadowFrameGpu>(root.ShadowFrame, 0u);
    if (frame.HasRsm != 0u && shadowFrame.RsmFluxTex.index != 0u && shadowFrame.RsmNormalTex.index != 0u && frame.RsmDepthTex.index != 0u)
    {
        if (depth != 0.0)
        {
            float2 samplePhase = frac(bn + float(frameIdx & 63u) * float2(0.7548776662, 0.5698402909));
            rsmBounce = voxel_evaluate_rsm_near_bounce(frame, view, shadowFrame, anchorRelPos, shadingNormal, samplePhase, voxelSize0);
        }
        if (!isLegacyMode && frame.HalfResMode != 0u)
            rsmBounce = filterHalfRateRsm(lane, anchorRelPos, shadingNormal, geomNormal, rsmBounce,
                min(voxelSize0, shadowFrame.RsmParams.x * shadowFrame.RsmParams.y));
    }

    if (!inBounds)
        return;

    RWTexture2D<float4> outDiff = gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index);
    RWTexture2D<float4> outSpec = gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index);

    if (depth == 0.0)
    {
        outDiff[cell] = float4(0.0, 0.0, 0.0, 1.0);
        outSpec[cell] = float4(0.0);
        if (root.OutCoverage.index != WORLD3D_VOXEL_INVALID_INDEX)
            gpu_texture<RWTexture2D<float>>(root.OutCoverage.index)[cell] = -1.0;
        return;
    }

    float3 viewDir = -normalize(eyeRelPos);
    float3 biasNormal = dot(geomNormal, viewDir) >= 0.0 ? geomNormal : -geomNormal;
    float localVoxelSize = voxel_compute_local_voxel_size(frame, anchorRelPos);
    float3 originBiasPerVoxel = biasNormal * 1.45 + shadingNormal * 0.45;
    float3 diffuseBias = originBiasPerVoxel * voxelSize0;
    float3 diffuseOrigin = anchorRelPos + diffuseBias;
    float diffuseClearance = max(0.0, 1.5 * localVoxelSize - max(1.5 * voxelSize0, dot(diffuseBias, biasNormal)));
    float3 extraOriginBias = originBiasPerVoxel * (localVoxelSize - voxelSize0);

    float angleJitter = frac(bn.x + 0.61803399 * float(frameIdx & 63u)) * 6.2831853;
    float3 upVec = abs(shadingNormal.z) < 0.99 ? float3(0.0, 0.0, 1.0) : float3(1.0, 0.0, 0.0);
    float3 tangent = normalize(cross(upVec, shadingNormal));
    float3 bitangent = cross(shadingNormal, tangent);

    float3 diffAccum = float3(0.0);
    float visAccum = 0.0;
    const float coneTilt = 0.81915204;
    const float coneUp = 0.57357644;
    const float tanHalfDiffuse = 0.57735027;

    for (uint i = 0u; i < 5u; ++i)
    {
        float weight = i == 0u ? 0.28 : 0.18;
        float3 dir = shadingNormal;
        if (i != 0u)
        {
            float phi = angleJitter + float(i - 1u) * 1.5707963;
            float3 localDir = float3(cos(phi) * coneTilt, sin(phi) * coneTilt, coneUp);
            dir = tangent * localDir.x + bitangent * localDir.y + shadingNormal * localDir.z;
        }
        float minDist = diffuseClearance / max(0.25, dot(dir, biasNormal));
        float4 tap = voxel_trace_cone(frame, root.Vol0, root.Vol1, root.Vol2, root.Vol3,
            diffuseOrigin, dir, tanHalfDiffuse, voxelSize0, minDist, maxTraceDist, i == 0u ? 14u : 12u);
        if (tap.a > 0.001)
            tap.rgb += voxel_evaluate_sky_fallback(dir, frame.SkyHorizonAndAmbientFloor.rgb,
                frame.SkyZenithAndFrameIndex.rgb, frame.SkyHorizonAndAmbientFloor.a) * tap.a;
        diffAccum += tap.rgb * weight;
        visAccum += tap.a * weight;
    }

    if (root.OutCoverage.index != WORLD3D_VOXEL_INVALID_INDEX)
        gpu_texture<RWTexture2D<float>>(root.OutCoverage.index)[cell] = 0.0;

    if (collectWork)
    {
        voxel_count_work(root.WorkCounters, SsrtgiCounter.Receivers, 1u);
        voxel_count_work(root.WorkCounters, SsrtgiCounter.DirectVoxelCones, 5u);
    }

    diffAccum += rsmBounce;

    float3 material = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(fullCoord).xyz;
    float3 rawReflDir = reflect(-viewDir, shadingNormal);
    float3 reflDir = rawReflDir;
    if (dot(reflDir, geomNormal) < 0.0)
        reflDir = normalize(reflDir - geomNormal * dot(reflDir, geomNormal) + geomNormal * 0.05);
    float roughness = clamp(material.y, 0.02, 1.0);
    float specTan = clamp(roughness * roughness * 1.4, 0.055, 0.75);
    float diffuseSkyVis = saturate(visAccum);
    float4 specCone = voxel_trace_specular_cone(frame, root.Vol0, root.Vol1, root.Vol2, root.Vol3,
        diffuseOrigin + extraOriginBias, extraOriginBias, reflDir, roughness, specTan, localVoxelSize, maxTraceDist, diffuseSkyVis, 14u);

    float3 specRadiance = lerp(specCone.rgb, diffAccum, smoothstep(0.35, 0.90, roughness) * 0.85);
    if (frame.HalfResMode == 0u)
        specRadiance *= voxel_specular_horizon(rawReflDir, geomNormal);
    outDiff[cell] = float4(diffAccum, diffuseSkyVis);
    outSpec[cell] = float4(specRadiance, 1.0);
}
