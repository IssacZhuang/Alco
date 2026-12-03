#language slang 2025
module World3DRasterGiResolve;

import Core;
import SharedSampler;
import World3DAtmosphere;
import World3DSceneData;
import World3DShadowSample;
import World3DVoxelCommon;

[GPURoot]
public struct RasterGiResolveRoot
{
    public GPUBufferView Frame;
    public GPUBufferView Views;
    public GPUBufferView ShadowFrame;
    public GPUBufferView MissResults;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId ReceiverOffsets;
    public GPUTextureId CellFlagsTex;
    public GPUTextureId Vol0;
    public GPUTextureId Vol1;
    public GPUTextureId Vol2;
    public GPUTextureId Vol3;
    public GPUTextureId OutDiffuseTex;
    public GPUTextureId OutSpecularTex;
    public uint MaxRaysPerCell;
    public uint Reserved0;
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
public void csMain(uint3 id : SV_DispatchThreadID, uint lane : SV_GroupIndex)
{
    RasterGiResolveRoot root = gpu_load_root<RasterGiResolveRoot>();
    World3DVoxelFrameGpu frame = gpu_load<World3DVoxelFrameGpu>(root.Frame, 0u);
    uint2 traceSize = uint2(frame.TraceWidth, frame.TraceHeight);
    bool inBounds = all(id.xy < traceSize);

    uint2 fullSize = uint2(frame.FullWidth, frame.FullHeight);
    uint frameIdx = uint(frame.SkyZenithAndFrameIndex.w);
    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);

    uint cellFlags = inBounds ? gpu_texture<Texture2D<uint>>(root.CellFlagsTex.index).Load(int3(id.xy, 0)) : WORLD3D_GI_CELL_SKY;
    bool activeCell = inBounds && (cellFlags & (WORLD3D_GI_CELL_SKY | WORLD3D_GI_CELL_LEGACY_VOXEL)) == 0u;

    uint2 fullPixel = 0u;
    float depth = 0.0;
    if (activeCell)
    {
        fullPixel = voxel_trace_receiver(id.xy, frameIdx, frame.HalfResMode, fullSize, root.ReceiverOffsets);
        depth = depthTex.Load(int3(fullPixel, 0));
    }

    int3 fullCoord = int3(int2(fullPixel), 0);
    float3 eyeRelPos = float3(0.0);
    float3 anchorRelPos = float3(0.0);
    float3 shadingNormal = float3(0.0);
    float3 geomNormal = float3(0.0);
    float2 bn = float2(0.0);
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
        bn = gpu_texture<Texture2D<float4>>(frame.BlueNoiseTex.index).Load(int3(int2(id.xy & 63u), 0)).xy;
    }

    float voxelSize0 = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, 0u).OriginVoxelSize.w;
    float3 rsmBounce = float3(0.0);
    World3DShadowFrameGpu shadowFrame = gpu_load<World3DShadowFrameGpu>(root.ShadowFrame, 0u);
    if (frame.HasRsm != 0u && shadowFrame.RsmFluxTex.index != 0u && shadowFrame.RsmNormalTex.index != 0u && frame.RsmDepthTex.index != 0u)
    {
        if (depth != 0.0)
        {
            float2 samplePhase = frac(bn + float(frameIdx & 63u) * float2(0.7548776662, 0.5698402909));
            rsmBounce = voxel_evaluate_rsm_near_bounce(frame, view, shadowFrame, anchorRelPos, shadingNormal, samplePhase, voxelSize0);
        }
        if (frame.HalfResMode != 0u)
            rsmBounce = filterHalfRateRsm(lane, anchorRelPos, shadingNormal, geomNormal, rsmBounce,
                min(voxelSize0, shadowFrame.RsmParams.x * shadowFrame.RsmParams.y));
    }

    if (depth == 0.0)
        return;

    uint maxRays = max(2u, min(root.MaxRaysPerCell, 8u));
    uint lobeCount = min(maxRays, voxel_decode_lobe_count(cellFlags, maxRays));
    float weight = rcp(float(lobeCount));

    float3 n = shadingNormal;
    float3 tangent = n.z > -0.9999 ? float3(1.0 - n.x * n.x / (1.0 + n.z), -n.x * n.y / (1.0 + n.z), -n.x)
        : normalize(cross(float3(0.0, 1.0, 0.0), n));
    float3 bitangent = cross(shadingNormal, tangent);
    float2 screenPhase = voxel_diffuse_screen_phase(id.xy, frameIdx, bn);

    float3 diffAccum = float3(0.0);
    float3 sampledSky = float3(0.0);
    float3 visibleSky = float3(0.0);
    float2 secondMoment = float2(0.0);
    const float3 luma = float3(0.2126, 0.7152, 0.0722);
    float visAccum = 0.0;

    uint baseSlot = (id.y * traceSize.x + id.x) * maxRays;
    for (uint i = 0u; i < lobeCount; ++i)
    {
        uint2 res = gpu_load<uint2>(root.MissResults, baseSlot + i);
        float3 tapRgb = voxel_rgb9e5_decode(res.x);
        float tapA = float(res.y & 0xFFFFu) / 65535.0;

        float3 dir = voxel_sample_diffuse_pair(i, lobeCount, screenPhase, shadingNormal, tangent, bitangent);
        float3 env = voxel_evaluate_sky_fallback(dir, frame.SkyHorizonAndAmbientFloor.rgb,
            frame.SkyZenithAndFrameIndex.rgb, frame.SkyHorizonAndAmbientFloor.a);

        float2 evidence = float2(dot(tapRgb, luma), tapA);
        secondMoment += evidence * evidence * weight;
        sampledSky += env * weight;
        visibleSky += env * (tapA * weight);
        diffAccum += tapRgb * weight;
        visAccum += tapA * weight;
    }

    float3 sky = world3d_diffuse_environment(shadingNormal.z, frame.SkyHorizonAndAmbientFloor.rgb,
        frame.SkyZenithAndFrameIndex.rgb, frame.SkyHorizonAndAmbientFloor.a);
    float2 meanEvidence = float2(dot(diffAccum, luma), visAccum);
    float skyLuma = dot(sky, luma);
    float variance = dot(max(0.0, secondMoment - meanEvidence * meanEvidence), float2(1.0, skyLuma * skyLuma));
    diffAccum += sky * saturate(visibleSky / max(sampledSky, 1e-6));
    float mean = max(dot(diffAccum, luma), 0.005);
    float diffuseNoise = saturate(4.0 * variance / (float(lobeCount) * mean * mean));

    RWTexture2D<float4> outDiff = gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index);
    RWTexture2D<float4> outSpec = gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index);
    float coverage = saturate(outSpec[id.xy].r);
    diffAccum += rsmBounce * (1.0 - coverage);

    float3 viewDir = -normalize(eyeRelPos);
    float3 biasNormal = dot(geomNormal, viewDir) >= 0.0 ? geomNormal : -geomNormal;
    World3DVoxelCascadeGpu cLast = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, WORLD3D_VOXEL_CASCADE_COUNT - 1u);
    float localVoxelSize = voxel_compute_local_voxel_size(frame, anchorRelPos);
    float maxTraceDist = cLast.OriginVoxelSize.w * float(cLast.BricksPerAxis * WORLD3D_VOXEL_BRICK_SIZE) * 0.5;
    float3 originBiasPerVoxel = biasNormal * 1.45 + shadingNormal * 0.45;
    float3 diffuseOrigin = anchorRelPos + originBiasPerVoxel * voxelSize0;
    float3 extraOriginBias = originBiasPerVoxel * (localVoxelSize - voxelSize0);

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

    outDiff[id.xy] = float4(diffAccum, diffuseSkyVis);
    outSpec[id.xy] = float4(specRadiance, 1.0 + diffuseNoise);
}
