#language slang 2025
module World3DTracerGiBvhFallback;

import Core;
import World3DSceneData;
import World3DAtmosphere;
import World3DGiCommon;
import World3DTracerCommon;
import World3DTracerRadianceCache;

[GPURoot]
public struct TracerGiBvhFallbackRoot
{
    public GPUBufferView SharedFrame;
    public GPUBufferView TracerFrame;
    public GPUBufferView Views;
    public GPUBufferView Directory;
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
    public GPUTextureId OutDiffuseTex;
    public GPUTextureId OutSpecularTex;
    public GPUTextureId OutCoverage;
    public float SsrtgiMaxDistance;
    public uint MaxRaysPerCell;
    public uint Mode; // 0 = Octant binned misses, 1 = Legacy compacted cells, 2 = Full direct BVH RTGI
    public uint OctantIndex;
};

static const float DIFFUSE_RETENTION = (1.0 - 0.04) * (20.0 / 21.0);

float3 evaluateHitDirectAndEmissive(
    TracerGiBvhFallbackRoot root,
    World3DSharedGiFrameGpu sharedFrame,
    World3DTracerGiFrameGpu tf,
    World3DView view,
    World3DTracerHit hit,
    bool hasTlas,
    bool enableAlphaMask)
{
    if (hit.IsBackFace != 0u)
        return float3(0.0);

    float3 diffReflectance = DIFFUSE_RETENTION * saturate(hit.Albedo) * (1.0 - hit.Metallic);
    float3 radiance = hit.Emissive * sharedFrame.EmissiveBoost;

    float sunIntensity = tf.SunDirAndIntensity.w;
    if (sunIntensity > 0.0)
    {
        float3 sunDir = tf.SunDirAndIntensity.xyz;
        float ndotL = saturate(dot(hit.ShadingNormal, sunDir));
        if (ndotL > 0.0 && dot(hit.GeomNormal, sunDir) > 0.0)
        {
            float sunVis = 1.0;
            if (hasTlas)
            {
                float sunBias = max(0.006, hit.HitT * 0.0005);
                sunVis = world3d_tracer_trace_sun_visibility_fast(
                    root.Directory,
                    hit.Position + hit.GeomNormal * sunBias,
                    sunDir,
                    0.002,
                    tf.SunColorAndMaxDistance.w,
                    TRACER_MASK_SUN_SHADOW,
                    enableAlphaMask);
            }
            radiance += (diffReflectance / WORLD3D_PI) * tf.SunColorAndMaxDistance.rgb * sunIntensity * ndotL * sunVis;
        }
    }

    uint lightCount = min(tf.PointLightCount, 64u);
    uint shadowTested = 0u;
    for (uint li = 0u; li < lightCount; ++li)
    {
        World3DPointLightGpu light = gpu_load<World3DPointLightGpu>(tf.PointLights, li);
        float3 lightAnchorPos = float3(light.Cell.xyz - view.OriginAnchorCell.xyz) * WORLD3D_CELL_SIZE
            + light.LocalPositionAndRadius.xyz;
        float3 delta = lightAnchorPos - hit.Position;
        float distSq = dot(delta, delta);
        float radius = light.LocalPositionAndRadius.w;
        float radiusSq = radius * radius;
        if (distSq >= radiusSq)
            continue;

        float dist = sqrt(max(distSq, 1e-6));
        float3 l = delta / dist;
        float ndotL = saturate(dot(hit.ShadingNormal, l));
        if (ndotL <= 0.0 || dot(hit.GeomNormal, l) <= 0.0)
            continue;

        float vis = 1.0;
        if (hasTlas && shadowTested < 4u && dist > 0.03)
        {
            vis = world3d_tracer_trace_sun_visibility_fast(
                root.Directory,
                hit.Position + hit.GeomNormal * 0.006,
                l,
                0.002,
                max(0.003, dist - 0.025),
                TRACER_MASK_SUN_SHADOW,
                enableAlphaMask);
            ++shadowTested;
        }
        if (vis <= 0.0)
            continue;

        float win = saturate(1.0 - distSq / radiusSq);
        win *= win;
        float atten = win / (distSq + 0.1);
        radiance += (diffReflectance / WORLD3D_PI) * light.ColorAndIntensity.rgb * light.ColorAndIntensity.w * atten * vis * ndotL;
    }

    return radiance;
}

float3 shadeGiHit(
    TracerGiBvhFallbackRoot root,
    World3DSharedGiFrameGpu sharedFrame,
    World3DTracerGiFrameGpu tf,
    World3DView view,
    World3DTracerHit hit,
    float3 anchorEyePos,
    uint frameIdx,
    uint raySeed,
    bool hasTlas,
    bool enableAlphaMask)
{
    if (hit.IsBackFace != 0u)
        return float3(0.0);

    float3 L1 = evaluateHitDirectAndEmissive(root, sharedFrame, tf, view, hit, hasTlas, enableAlphaMask);
    bool useCache = (tf.Flags & TRACER_RADCACHE_FLAG_ENABLED) != 0u;
    if (!useCache)
        return L1;

    bool collectCounters = (tf.Flags & TRACER_RADCACHE_FLAG_COLLECT_COUNTERS) != 0u;
    float hitCamDist = length(hit.Position - anchorEyePos);
    float3 cachedIrr = float3(0.0);
    float sampleCount = 0.0;
    bool cacheHit = tracer_radcache_lookup(tf, view.OriginAnchorCell.xyz, hit.Position, hit.GeomNormal,
        hitCamDist, collectCounters, cachedIrr, sampleCount);

    uint h = raySeed * 0x9e3779b9u ^ frameIdx * 0x85ebca6bu
        ^ asuint(hit.Position.x) * 0xc2b2ae35u ^ asuint(hit.Position.y) * 0x27d4eb2fu;
    h ^= h >> 15u;
    h *= 0x2c1b3c6du;
    h ^= h >> 12u;
    bool refresh = (h & 7u) == 0u;

    float3 incomingH1 = cacheHit ? cachedIrr : float3(0.0);
    if ((tf.Flags & TRACER_RADCACHE_FLAG_SECONDARY_BOUNCE) != 0u && hasTlas && (!cacheHit || sampleCount < 2.0 || refresh))
    {
        float2 u = float2(float((h >> 8u) & 0xFFFFu), float((h >> 24u) | ((h & 0xFFu) << 8u))) * (1.0 / 65536.0);
        float phi2 = u.x * (2.0 * WORLD3D_PI);
        float r2 = sqrt(saturate(u.y));
        float z2 = sqrt(max(0.0, 1.0 - r2 * r2));
        float3 sn = hit.ShadingNormal;
        float3 upVec = abs(sn.z) < 0.99 ? float3(0.0, 0.0, 1.0) : float3(1.0, 0.0, 0.0);
        float3 t2 = normalize(cross(upVec, sn));
        float3 b2 = cross(sn, t2);
        float3 dir2 = normalize(t2 * (cos(phi2) * r2) + b2 * (sin(phi2) * r2) + sn * z2);
        if (dot(dir2, hit.GeomNormal) <= 0.02)
            dir2 = normalize(dir2 + hit.GeomNormal * (0.05 - dot(dir2, hit.GeomNormal)));

        float bias2 = max(0.008, hitCamDist * 0.0005);
        World3DTracerHit h2;
        if (collectCounters)
            tracer_radcache_count(tf, TRACER_RADCACHE_COUNTER_SECONDARY_RAYS, 1u);

        float3 L2;
        if (world3d_tracer_trace_closest_gi(root.Directory, hit.Position + hit.GeomNormal * bias2, dir2,
                0.002, tf.SunColorAndMaxDistance.w, 0.5, enableAlphaMask, h2))
        {
            if (h2.IsBackFace != 0u)
            {
                L2 = float3(0.0);
            }
            else
            {
                L2 = evaluateHitDirectAndEmissive(root, sharedFrame, tf, view, h2, hasTlas, enableAlphaMask);
                float3 irr2 = float3(0.0);
                float cnt2 = 0.0;
                float camDist2 = length(h2.Position - anchorEyePos);
                if (tracer_radcache_lookup(tf, view.OriginAnchorCell.xyz, h2.Position, h2.GeomNormal, camDist2, collectCounters, irr2, cnt2))
                {
                    float3 diffR2 = DIFFUSE_RETENTION * saturate(h2.Albedo) * (1.0 - h2.Metallic);
                    L2 += diffR2 * irr2 * tf.MultiBounceIntensity;
                }
            }
        }
        else
        {
            L2 = gi_evaluate_sky_fallback(dir2, sharedFrame.SkyHorizonAndAmbientFloor.rgb,
                sharedFrame.SkyZenithAndFrameIndex.rgb, sharedFrame.SkyHorizonAndAmbientFloor.a);
        }

        uint primaryCascade = tracer_radcache_select_cascade(hitCamDist);
        tracer_radcache_inject(tf, view.OriginAnchorCell.xyz, hit.Position, hit.GeomNormal, primaryCascade, L2, collectCounters);
        incomingH1 = cacheHit ? lerp(cachedIrr, L2, 0.25) : L2;
    }

    float3 diffReflectance = DIFFUSE_RETENTION * saturate(hit.Albedo) * (1.0 - hit.Metallic);
    L1 += diffReflectance * incomingH1 * tf.MultiBounceIntensity;
    return L1;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain<let collectWork : bool>(uint3 id : SV_DispatchThreadID, uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    TracerGiBvhFallbackRoot root = gpu_load_root<TracerGiBvhFallbackRoot>();
    World3DSharedGiFrameGpu sharedFrame = gpu_load<World3DSharedGiFrameGpu>(root.SharedFrame, 0u);
    World3DTracerGiFrameGpu tf = gpu_load<World3DTracerGiFrameGpu>(root.TracerFrame, 0u);
    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);

    uint2 traceSize = uint2(sharedFrame.TraceWidth, sharedFrame.TraceHeight);
    uint2 fullSize = uint2(sharedFrame.FullWidth, sharedFrame.FullHeight);
    uint frameIdx = uint(sharedFrame.SkyZenithAndFrameIndex.w);
    bool hasTlas = (tf.Flags & TRACER_RADCACHE_FLAG_HAS_TLAS) != 0u;
    bool enableAlphaMask = (tf.Flags & TRACER_RADCACHE_FLAG_ALPHA_MASK) != 0u;
    float maxTraceDist = max(tf.SunColorAndMaxDistance.w, 1.0);
    float3 anchorEyePos = world3d_tracer_anchor_relative_pos(view, float3(0.0));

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
        uint2 cell = uint2(cellIdx % traceSize.x, cellIdx / traceSize.x);
        uint2 fullPixel = voxel_trace_receiver(cell, frameIdx, sharedFrame.HalfResMode, fullSize, root.ReceiverOffsets);
        float depth = depthTex.Load(int3(fullPixel, 0));
        if (depth == 0.0)
            return;

        int3 fullCoord = int3(int2(fullPixel), 0);
        float2 uv = (float2(fullPixel) + 0.5) * view.ViewportSizeInvSize.zw;
        float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
        float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
        float3 eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);
        float3 anchorRelPos = world3d_tracer_anchor_relative_pos(view, eyeRelPos);

        float4 normalSample = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(fullCoord);
        float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(fullCoord).a;
        float3 geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
        float3 viewDir = -normalize(eyeRelPos);
        float3 biasNormal = dot(geomNormal, viewDir) >= 0.0 ? geomNormal : -geomNormal;

        uint2 req = gpu_load<uint2>(root.MissRequests, slot);
        float3 dir = gi_oct_unpack_u16(req.x);
        float clearNorm = float(req.y & 0xFFFFu) / 65535.0;
        float residualWeight = float((req.y >> 16u) & 0x7FFFu) / 32767.0;
        bool isClear = (req.y & 0x80000000u) != 0u;

        float originBias = max(0.008, max(length(eyeRelPos), 1.0) * 0.0005);
        float3 origin = anchorRelPos + biasNormal * originBias;
        float clearDist = isClear ? (clearNorm * root.SsrtgiMaxDistance) : 0.0;
        float tMin = isClear ? max(0.002, min(clearDist * 0.85 - 0.05, root.SsrtgiMaxDistance)) : 0.002;

        float3 hitRgb = float3(0.0);
        float hitSkyVis = 1.0;
        if (hasTlas && tMin < maxTraceDist)
        {
            World3DTracerHit hit;
            if (world3d_tracer_trace_closest_gi(root.Directory, origin, dir, tMin, maxTraceDist, 0.35, enableAlphaMask, hit))
            {
                hitRgb = shadeGiHit(root, sharedFrame, tf, view, hit, anchorEyePos, frameIdx, slot, hasTlas, enableAlphaMask);
                hitSkyVis = 0.0;
            }
        }

        uint2 prev = gpu_load<uint2>(root.MissResults, slot);
        float3 prevRgb = gi_rgb9e5_decode(prev.x);
        float prevA = float(prev.y & 0xFFFFu) / 65535.0;
        float3 totalRgb = prevRgb + hitRgb * residualWeight;
        float totalA = saturate(prevA + hitSkyVis * residualWeight);
        gpu_store<uint2>(root.MissResults, slot, uint2(gi_rgb9e5_encode(totalRgb), uint(round(totalA * 65535.0))));

        if (collectWork)
            gi_count_work(root.WorkCounters, SsrtgiCounter.ScreenFallbackCones, 1u);
        return;
    }

    // Mode 1 (compacted legacy cells) and Mode 2 (full direct BVH RTGI).
    bool isLegacyMode = root.Mode == 1u;
    uint2 cell = id.xy;
    if (isLegacyMode)
    {
        uint linearIdx = groupId.x * 64u + lane;
        uint legacyCount = gpu_load<uint>(root.BinMeta, 24u);
        if (linearIdx >= legacyCount)
            return;
        uint cellIdx = gpu_load<uint>(root.LegacyCells, linearIdx);
        cell = uint2(cellIdx % traceSize.x, cellIdx / traceSize.x);
    }
    else if (any(cell >= traceSize))
    {
        return;
    }

    uint2 fullPixel = voxel_trace_receiver(cell, frameIdx, sharedFrame.HalfResMode, fullSize, root.ReceiverOffsets);
    float depth = depthTex.Load(int3(fullPixel, 0));

    RWTexture2D<float4> outDiff = gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index);
    RWTexture2D<float4> outSpec = gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index);

    if (depth == 0.0)
    {
        outDiff[cell] = float4(0.0, 0.0, 0.0, 1.0);
        outSpec[cell] = float4(0.0);
        if (root.OutCoverage.index != WORLD3D_GI_INVALID_INDEX)
            gpu_texture<RWTexture2D<float>>(root.OutCoverage.index)[cell] = -1.0;
        return;
    }

    int3 fullCoord = int3(int2(fullPixel), 0);
    float2 uv = (float2(fullPixel) + 0.5) * view.ViewportSizeInvSize.zw;
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    float3 eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);
    float3 anchorRelPos = world3d_tracer_anchor_relative_pos(view, eyeRelPos);

    float4 normalSample = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(fullCoord);
    float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(fullCoord).a;
    float3 shadingNormal = normalize(normalSample.xyz * 2.0 - 1.0);
    float3 geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
    float2 bn = gpu_texture<Texture2D<float4>>(sharedFrame.BlueNoiseTex.index).Load(int3(int2(cell & 63u), 0)).xy;

    float3 viewDir = -normalize(eyeRelPos);
    float3 biasNormal = dot(geomNormal, viewDir) >= 0.0 ? geomNormal : -geomNormal;
    float originBias = max(0.008, max(length(eyeRelPos), 1.0) * 0.0005);
    float3 origin = anchorRelPos + biasNormal * originBias;

    float3 n = shadingNormal;
    float3 tangent = n.z > -0.9999 ? float3(1.0 - n.x * n.x / (1.0 + n.z), -n.x * n.y / (1.0 + n.z), -n.x)
        : normalize(cross(float3(0.0, 1.0, 0.0), n));
    float3 bitangent = cross(shadingNormal, tangent);
    float2 screenPhase = gi_diffuse_screen_phase(cell, frameIdx, bn);

    uint lobeCount = max(2u, min(root.MaxRaysPerCell, 8u));
    float weight = rcp(float(lobeCount));
    const float3 luma = float3(0.2126, 0.7152, 0.0722);

    float3 diffAccum = float3(0.0);
    float3 sampledSky = float3(0.0);
    float3 visibleSky = float3(0.0);
    float2 secondMoment = float2(0.0);
    float visAccum = 0.0;

    uint baseCellSeed = (cell.y * traceSize.x + cell.x) * lobeCount;
    for (uint i = 0u; i < lobeCount; ++i)
    {
        float3 dir = gi_sample_diffuse_pair(i, lobeCount, screenPhase, shadingNormal, tangent, bitangent);
        float3 env = gi_evaluate_sky_fallback(dir, sharedFrame.SkyHorizonAndAmbientFloor.rgb,
            sharedFrame.SkyZenithAndFrameIndex.rgb, sharedFrame.SkyHorizonAndAmbientFloor.a);

        float3 tapRgb = float3(0.0);
        float tapA = 0.0;
        if (dot(dir, biasNormal) > 0.0)
        {
            if (hasTlas)
            {
                World3DTracerHit hit;
                if (world3d_tracer_trace_closest_gi(root.Directory, origin, dir, 0.002, maxTraceDist, 0.35, enableAlphaMask, hit))
                    tapRgb = shadeGiHit(root, sharedFrame, tf, view, hit, anchorEyePos, frameIdx, baseCellSeed + i, hasTlas, enableAlphaMask);
                else
                    tapA = 1.0;
            }
            else
            {
                tapA = 1.0;
            }
        }

        float2 evidence = float2(dot(tapRgb, luma), tapA);
        secondMoment += evidence * evidence * weight;
        sampledSky += env * weight;
        visibleSky += env * (tapA * weight);
        diffAccum += tapRgb * weight;
        visAccum += tapA * weight;
    }

    if (root.OutCoverage.index != WORLD3D_GI_INVALID_INDEX)
        gpu_texture<RWTexture2D<float>>(root.OutCoverage.index)[cell] = 0.0;

    if (collectWork)
    {
        gi_count_work(root.WorkCounters, SsrtgiCounter.Receivers, 1u);
        gi_count_work(root.WorkCounters, SsrtgiCounter.DirectVoxelCones, lobeCount);
    }

    float3 sky = world3d_diffuse_environment(shadingNormal.z, sharedFrame.SkyHorizonAndAmbientFloor.rgb,
        sharedFrame.SkyZenithAndFrameIndex.rgb, sharedFrame.SkyHorizonAndAmbientFloor.a);
    float2 meanEvidence = float2(dot(diffAccum, luma), visAccum);
    float skyLuma = dot(sky, luma);
    float variance = dot(max(0.0, secondMoment - meanEvidence * meanEvidence), float2(1.0, skyLuma * skyLuma));
    diffAccum += sky * saturate(visibleSky / max(sampledSky, 1e-6));
    float mean = max(dot(diffAccum, luma), 0.005);
    float diffuseNoise = saturate(4.0 * variance / (float(lobeCount) * mean * mean));
    float diffuseSkyVis = saturate(visAccum);

    float3 material = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(fullCoord).xyz;
    float3 rawReflDir = reflect(-viewDir, shadingNormal);
    float3 reflDir = rawReflDir;
    if (dot(reflDir, geomNormal) < 0.0)
        reflDir = normalize(reflDir - geomNormal * dot(reflDir, geomNormal) + geomNormal * 0.05);
    float roughness = clamp(material.y, 0.02, 1.0);
    float3 specRadiance = gi_approximate_specular_fallback(reflDir, geomNormal, diffAccum, diffuseSkyVis, roughness,
        sharedFrame.SkyHorizonAndAmbientFloor.rgb, sharedFrame.SkyZenithAndFrameIndex.rgb, sharedFrame.SkyHorizonAndAmbientFloor.a,
        sharedFrame.HalfResMode == 0u);

    outDiff[cell] = float4(diffAccum, diffuseSkyVis);
    outSpec[cell] = float4(specRadiance, 1.0 + diffuseNoise);
}
