#language slang 2025
module World3DRasterGiTrace;

import Core;
import SharedSampler;
import World3DAtmosphere;
import World3DSceneData;
import World3DScreenTrace;
import World3DShadowSample;
import World3DVoxelCommon;

[GPURoot]
public struct RasterGiTraceRoot
{
    public GPUBufferView Frame;
    public GPUBufferView Views;
    public GPUBufferView ShadowFrame;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId Vol0;
    public GPUTextureId Vol1;
    public GPUTextureId Vol2;
    public GPUTextureId Vol3;
    public GPUTextureId OutDiffuseTex;
    public GPUTextureId OutSpecularTex;
    public GPUTextureId BounceSource; // Full-resolution RGB radiance, A = bounce eligible.
    public GPUTextureId HiZ;
    public GPUTextureId OutCoverage; // Optional trace-sized R32F; -1 = no receiver.
    public uint SsrtgiFlags; // bit 0: enabled; bit 1: screen only; bit 2: eight-direction reference.
    public float SsrtgiMaxDistance; // Meters.
    public uint HiZMipCount;
    public GPUBufferView WorkCounters;
    public GPUTextureId ReceiverOffsets;
};

float3 evaluateSkyFallback(float3 dir, float3 horizon, float3 zenith, float ambientFloor)
{
    float skyWeight = smoothstep(-0.12, 0.08, dir.z);
    float3 skyDir = lerp(horizon, zenith, pow(saturate(dir.z), 0.65)) * skyWeight;
    float3 groundBounce = lerp(float3(0.05, 0.045, 0.04), float3(0.10, 0.12, 0.15), saturate(dir.z * 0.5 + 0.5));
    return skyDir + ambientFloor * groundBounce;
}

float4 sampleCascadeVolume(GPUTextureId vol0, GPUTextureId vol1, GPUTextureId vol2, GPUTextureId vol3, uint c, float3 uvw, float mip)
{
    SamplerState s = shared_sampler_linear_repeat();
    if (c == 0u) return gpu_texture<Texture3D<float4>>(vol0.index).SampleLevel(s, uvw, mip);
    if (c == 1u) return gpu_texture<Texture3D<float4>>(vol1.index).SampleLevel(s, uvw, mip);
    if (c == 2u) return gpu_texture<Texture3D<float4>>(vol2.index).SampleLevel(s, uvw, mip);
    return gpu_texture<Texture3D<float4>>(vol3.index).SampleLevel(s, uvw, mip);
}

float computeLocalVoxelSize(World3DVoxelFrameGpu frame, float3 posAnchorRel)
{
    for (uint c = 0u; c < WORLD3D_VOXEL_CASCADE_COUNT; ++c)
    {
        World3DVoxelCascadeGpu cGpu = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, c);
        float res = float(cGpu.BricksPerAxis * WORLD3D_VOXEL_BRICK_SIZE);
        float3 localV = (posAnchorRel - cGpu.OriginVoxelSize.xyz) / cGpu.OriginVoxelSize.w;
        float margin = 1.5;
        if (any(localV < margin || localV > (res - margin)))
            continue;

        float vSize = cGpu.OriginVoxelSize.w;
        if (c + 1u < WORLD3D_VOXEL_CASCADE_COUNT)
        {
            float3 normD = abs((localV / res) * 2.0 - 1.0);
            float edge = max(normD.x, max(normD.y, normD.z));
            float blend = smoothstep(0.82, 0.97, edge);
            if (blend > 0.001)
            {
                World3DVoxelCascadeGpu nGpu = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, c + 1u);
                float nRes = float(nGpu.BricksPerAxis * WORLD3D_VOXEL_BRICK_SIZE);
                float3 nLocalV = (posAnchorRel - nGpu.OriginVoxelSize.xyz) / nGpu.OriginVoxelSize.w;
                if (all(nLocalV >= margin && nLocalV <= (nRes - margin)))
                    vSize = lerp(vSize, nGpu.OriginVoxelSize.w, blend);
            }
        }
        return vSize;
    }

    World3DVoxelCascadeGpu cLast = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, WORLD3D_VOXEL_CASCADE_COUNT - 1u);
    return cLast.OriginVoxelSize.w;
}

bool trySampleClipmap(
    World3DVoxelFrameGpu frame,
    GPUTextureId vol0,
    GPUTextureId vol1,
    GPUTextureId vol2,
    GPUTextureId vol3,
    float3 posAnchorRel,
    float coneDiam,
    out float4 result,
    out float sampledVoxelSize)
{
    for (uint c = 0u; c < WORLD3D_VOXEL_CASCADE_COUNT; ++c)
    {
        World3DVoxelCascadeGpu cGpu = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, c);
        float res = float(cGpu.BricksPerAxis * WORLD3D_VOXEL_BRICK_SIZE);
        float3 localV = (posAnchorRel - cGpu.OriginVoxelSize.xyz) / cGpu.OriginVoxelSize.w;
        float margin = 1.5;
        if (any(localV < margin || localV > (res - margin)))
            continue;

        float vSize = cGpu.OriginVoxelSize.w;
        float mip = clamp(log2(max(coneDiam / vSize, 1.0)), 0.0, 5.0);
        float3 toroidalV = localV + float3(cGpu.ToroidalOriginX, cGpu.ToroidalOriginY, cGpu.ToroidalOriginZ) * float(WORLD3D_VOXEL_BRICK_SIZE);
        float4 tap = sampleCascadeVolume(vol0, vol1, vol2, vol3, c, toroidalV / res, mip);

        if (c + 1u < WORLD3D_VOXEL_CASCADE_COUNT)
        {
            float3 normD = abs((localV / res) * 2.0 - 1.0);
            float edge = max(normD.x, max(normD.y, normD.z));
            float blend = smoothstep(0.82, 0.97, edge);
            if (blend > 0.001)
            {
                World3DVoxelCascadeGpu nGpu = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, c + 1u);
                float nRes = float(nGpu.BricksPerAxis * WORLD3D_VOXEL_BRICK_SIZE);
                float3 nLocalV = (posAnchorRel - nGpu.OriginVoxelSize.xyz) / nGpu.OriginVoxelSize.w;
                if (all(nLocalV >= margin && nLocalV <= (nRes - margin)))
                {
                    float nMip = clamp(log2(max(coneDiam / nGpu.OriginVoxelSize.w, 1.0)), 0.0, 5.0);
                    float3 nTor = nLocalV + float3(nGpu.ToroidalOriginX, nGpu.ToroidalOriginY, nGpu.ToroidalOriginZ) * float(WORLD3D_VOXEL_BRICK_SIZE);
                    float4 nTap = sampleCascadeVolume(vol0, vol1, vol2, vol3, c + 1u, nTor / nRes, nMip);
                    tap = lerp(tap, nTap, blend);
                    vSize = lerp(vSize, nGpu.OriginVoxelSize.w, blend);
                }
            }
        }

        result = tap;
        sampledVoxelSize = vSize;
        return true;
    }

    result = float4(0.0);
    sampledVoxelSize = 0.0;
    return false;
}

float4 traceCone(
    World3DVoxelFrameGpu frame,
    GPUTextureId vol0,
    GPUTextureId vol1,
    GPUTextureId vol2,
    GPUTextureId vol3,
    float3 originAnchorRel,
    float3 dir,
    float tanHalfAngle,
    float voxelSize0,
    float minDistance,
    float maxDistance,
    uint maxSteps)
{
    float3 accumRgb = float3(0.0);
    float accumA = 0.0;
    float t = voxelSize0 * 1.25;

    for (uint i = 0u; i < maxSteps && t < maxDistance && accumA < 0.96; ++i)
    {
        float diam = max(voxelSize0, 2.0 * tanHalfAngle * t);
        float stepDist = max(diam * 0.68, voxelSize0 * 0.90);
        float clearanceWeight = saturate((t + stepDist - minDistance) / stepDist);
        if (clearanceWeight > 0.0)
        {
            float4 tap;
            float sampledVoxelSize;
            float3 samplePos = originAnchorRel + dir * t;
            if (!trySampleClipmap(frame, vol0, vol1, vol2, vol3, samplePos, diam, tap, sampledVoxelSize))
                break;

            float stepCoverage = stepDist / max(stepDist, sampledVoxelSize * 0.90);
            float w = (1.0 - accumA) * clearanceWeight * stepCoverage;
            accumRgb += tap.rgb * w;
            accumA += tap.a * w;
        }
        t += stepDist;
    }

    return float4(accumRgb, saturate(1.0 - accumA));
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
    // A sub-footprint neighborhood cannot resolve useful detail. Hybrid keeps its original five cones there.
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
    // Fold the 10-bit frame index into a nibble. Each aligned block of 16 frames or 16 stride-four
    // revisits varies all four bits; shifting by the receiver phase alone would lose that property.
    uint folded = frameIndex ^ (frameIndex >> 4u) ^ (frameIndex >> 8u);
    uint angle = folded ^ (folded >> 2u);
    uint ring = angle ^ (folded >> 1u); // Low two bits of (angle, ring) permute all 16 joint strata.

    // Each 2x2 tile still spans all four quarters in each dimension on every frame.
    uint lane = ((cell.x & 1u) << 1u) | (cell.y & 1u);
    uint2 tile = cell >> 1u;
    uint seed = tile.x * 0x9e3779b9u + tile.y * 0x85ebca6bu;
    uint2 strata = (uint2(lane + angle, lane * 3u + ring) + uint2(seed >> 24u, seed >> 28u)) & 3u;
    float2 jitter = frac(noise + float(frameIndex) * float2(0.7548776662, 0.5698402909));
    return (float2(strata) + clamp(jitter, 0.00001, 0.99999)) * 0.25; // Exclude the disk center and rim.
}

/// Samples opposite azimuths together in equal-area annuli on the projected cosine disk.
public float3 sampleDiffusePair(uint i, uint count, float2 phase, float3 normal, float3 tangent, float3 bitangent)
{
    uint pair = i >> 1u;
    // Mirrored offsets keep mean radius squared at 1/2 on every frame without biasing either annulus.
    float offset = (pair & 1u) == 0u ? phase.y : 1.0 - phase.y;
    float radiusSq = (float(pair) + offset) * (2.0 / float(count));
    float phi = (phase.x + float(pair) * 0.5 + float(pair >> 1u) * 0.25) * 3.14159265;
    float2 disk = float2(cos(phi), sin(phi)) * sqrt(radiusSq);
    disk = (i & 1u) == 0u ? disk : -disk;
    return tangent * disk.x + bitangent * disk.y + normal * sqrt(1.0 - radiusSq);
}

// Word indices in the optional World3DSsrtgiWork readback.
enum SsrtgiCounter : uint
{
    Receivers, ScreenReceivers, HemisphereRejected, MarchedRays, FullSurfaceHits, PartialSurfaceHits,
    IneligibleSurfaceHits, FrustumExits, BudgetExits, SkyProofs, SkyHits, HiZLoads, DepthLoads, PlaneTests,
    ScreenFallbackCones, DirectVoxelCones, ClearRays, InvalidRays, OccludedRays, CellAdvances
};

void countWork(GPUBufferView counters, SsrtgiCounter counter, uint count)
{
    if (count != 0u)
        gpu_atomic_add_u32(gpu_offset_bytes(counters, uint(counter) * 4u), count);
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
        countWork(counters, SsrtgiCounter.FrustumExits, 1u);
        outcome = SsrtgiCounter.ClearRays;
        break;
    case WORLD3D_SCREEN_END_RANGE: outcome = SsrtgiCounter.ClearRays; break;
    case WORLD3D_SCREEN_END_OCCLUDED: outcome = SsrtgiCounter.OccludedRays; break;
    case WORLD3D_SCREEN_END_BUDGET: outcome = SsrtgiCounter.BudgetExits; break;
    }
    countWork(counters, outcome, 1u);
}

float4 traceSpecularCone(
    World3DVoxelFrameGpu frame,
    GPUTextureId vol0,
    GPUTextureId vol1,
    GPUTextureId vol2,
    GPUTextureId vol3,
    float3 originAnchorRel,
    float3 extraOriginBias,
    float3 dir,
    float roughness,
    float tanHalfAngle,
    float localVoxelSize,
    float maxDistance,
    float diffuseSkyVis,
    uint maxSteps)
{
    float3 accumRgb = float3(0.0);
    float accumA = 0.0;
    float coneOffset = max(0.0, dot(extraOriginBias, dir));
    float t = localVoxelSize * 1.15;

    for (uint i = 0u; i < maxSteps && t < maxDistance && accumA < 0.96; ++i)
    {
        float diam = max(localVoxelSize, 2.0 * tanHalfAngle * (t + coneOffset));
        float3 samplePos = originAnchorRel + dir * t;

        float4 tap;
        float stepVoxel;
        if (!trySampleClipmap(frame, vol0, vol1, vol2, vol3, samplePos, diam, tap, stepVoxel))
            break;

        float stepDist = max(max(diam, stepVoxel) * 0.65, max(stepVoxel * 0.85, t * 0.35));
        float tapA = saturate(tap.a);
        float3 surfaceRad = tapA > 1e-4 ? (tap.rgb / tapA) : float3(0.0);
        float stepAlpha = saturate(tapA * clamp(stepDist / max(stepVoxel, 1e-3), 1.0, 2.0));
        float w = 1.0 - accumA;
        accumRgb += surfaceRad * (stepAlpha * w);
        accumA += stepAlpha * w;
        t += stepDist;
    }

    float visibility = saturate(1.0 - accumA);
    if (visibility > 0.001)
    {
        float skyHorizonW = smoothstep(-0.08 - roughness * 0.25, 0.18 + roughness * 0.65, dir.z);
        float3 skyCol = lerp(
            frame.SkyHorizonAndAmbientFloor.rgb * 0.65,
            frame.SkyZenithAndFrameIndex.rgb,
            pow(saturate(dir.z), 0.55)) * skyHorizonW;
        float3 groundBounce = lerp(float3(0.04, 0.036, 0.032), float3(0.08, 0.095, 0.12), saturate(dir.z * 0.5 + 0.5));
        float skyOcc = saturate(diffuseSkyVis * 1.15);
        skyOcc *= skyOcc;
        float roughSkyAtten = lerp(0.55, 0.18, saturate(roughness));
        accumRgb += (skyCol * (skyOcc * roughSkyAtten) + frame.SkyHorizonAndAmbientFloor.a * groundBounce * diffuseSkyVis) * visibility;
    }

    return float4(accumRgb, visibility);
}

float3 evaluateRsmNearBounce(
    World3DVoxelFrameGpu frame,
    World3DView view,
    World3DShadowFrameGpu shadowFrame,
    float3 receiverAnchorRel,
    float3 receiverNormal,
    float2 samplePhase,
    float voxelSize0)
{
    float rsmExtent = max(shadowFrame.RsmParams.x, 1.0);
    float maxRadiusMeters = clamp(voxelSize0 * 10.0, 1.75, 3.5);
    float searchUvRadius = maxRadiusMeters / rsmExtent;

    float3 originToRsm = float3(view.OriginAnchorCell.xyz - frame.RsmCascade.CascadeCell.xyz) * WORLD3D_CELL_SIZE
        - frame.RsmCascade.CascadeLocal.xyz;
    float3 relRsm = originToRsm + receiverAnchorRel;
    float4 clip = mul(float4(relRsm, 1.0), frame.RsmCascade.LightViewProj);
    float invW = rcp(max(abs(clip.w), 1e-6));
    float2 centerUv = clip.xy * invW * float2(0.5, -0.5) + float2(0.5, 0.5);
    if (any(centerUv <= 0.01 || centerUv >= 0.99))
        return float3(0.0);

    Texture2D<float4> fluxTex = gpu_texture<Texture2D<float4>>(shadowFrame.RsmFluxTex.index);
    Texture2D<float4> normTex = gpu_texture<Texture2D<float4>>(shadowFrame.RsmNormalTex.index);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(frame.RsmDepthTex.index);
    SamplerState s = shared_sampler_linear_clamp();
    SamplerState sDepth = shared_sampler_nearest_clamp();

    float baseAngle = samplePhase.x * 6.2831853;
    float3 accum = float3(0.0);
    [unroll]
    for (uint ti = 0u; ti < 4u; ++ti)
    {
        float u = (float(ti) + samplePhase.y) * 0.25;
        float radiusFraction = u * u;
        float r = radiusFraction * searchUvRadius;
        float ang = baseAngle + float(ti) * 2.3999632;
        float2 uv = centerUv + float2(cos(ang), sin(ang)) * r;
        if (any(uv <= 0.005 || uv >= 0.995))
            continue;

        float d = depthTex.SampleLevel(sDepth, uv, 0.0).r;
        if (d <= 0.0 || d >= 0.9999)
            continue;

        float2 sampleNdc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
        float4 rsmRelH = mul(float4(sampleNdc, d, 1.0), frame.InvRsmLightViewProj);
        float3 sampleAnchorRel = rsmRelH.xyz / max(abs(rsmRelH.w), 1e-6) - originToRsm;

        float3 delta = sampleAnchorRel - receiverAnchorRel;
        float distSq = dot(delta, delta);
        if (distSq < 1e-4 || distSq > maxRadiusMeters * maxRadiusMeters)
            continue;

        float dist = sqrt(distSq);
        float3 dir = delta / dist;
        float recCos = saturate(dot(receiverNormal, dir));
        if (recCos <= 0.0)
            continue;

        float3 emitterN = normalize(normTex.SampleLevel(s, uv, 0.0).xyz * 2.0 - 1.0);
        float emCos = saturate(dot(emitterN, -dir));
        float nearWindow = 1.0 - smoothstep(0.6, maxRadiusMeters, dist);
        float3 flux = fluxTex.SampleLevel(s, uv, 0.0).rgb;
        float weight = recCos * emCos * nearWindow / (distSq + 0.35);
        // For r/R = u², the disk-area Jacobian is 4u³ and each stratum spans 1/4.
        float areaWeight = (maxRadiusMeters * maxRadiusMeters) * (radiusFraction * u);
        accum += flux * (weight * areaWeight);
    }
    return accum;
}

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

    // Immediate neighbors already meet in demosaic. Two-texel strides give it disjoint sets of RSM samples.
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
public void csMain<let collectWork : bool>(uint3 id : SV_DispatchThreadID, uint lane : SV_GroupIndex)
{
    RasterGiTraceRoot root = gpu_load_root<RasterGiTraceRoot>();
    World3DVoxelFrameGpu frame = gpu_load<World3DVoxelFrameGpu>(root.Frame, 0u);
    uint2 traceSize = uint2(frame.TraceWidth, frame.TraceHeight);
    bool inBounds = all(id.xy < traceSize);

    uint2 fullSize = uint2(frame.FullWidth, frame.FullHeight);
    uint frameIdx = uint(frame.SkyZenithAndFrameIndex.w);
    uint2 fullPixel = 0u;
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    float depth = 0.0;
    if (inBounds)
    {
        fullPixel = voxel_trace_receiver(id.xy, frameIdx, frame.HalfResMode, fullSize, root.ReceiverOffsets);
        depth = depthTex.Load(int3(fullPixel, 0));
    }
    int3 fullCoord = int3(int2(fullPixel), 0);
    bool screenOnly = (root.SsrtgiFlags & 3u) == 3u;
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

    float voxelSize0 = 0.0;
    float3 rsmBounce = float3(0.0);
    if (!screenOnly)
    {
        voxelSize0 = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, 0u).OriginVoxelSize.w;
        World3DShadowFrameGpu shadowFrame = gpu_load<World3DShadowFrameGpu>(root.ShadowFrame, 0u);
        if (frame.HasRsm != 0u && shadowFrame.RsmFluxTex.index != 0u && shadowFrame.RsmNormalTex.index != 0u && frame.RsmDepthTex.index != 0u)
        {
            if (depth != 0.0)
            {
                float2 samplePhase = frac(bn + float(frameIdx & 63u) * float2(0.7548776662, 0.5698402909));
                rsmBounce = evaluateRsmNearBounce(frame, view, shadowFrame, anchorRelPos, shadingNormal, samplePhase, voxelSize0);
            }
            // All enclosing conditions are dispatch-uniform; sky and padding lanes also reach the barrier.
            if (frame.HalfResMode != 0u)
                rsmBounce = filterHalfRateRsm(lane, anchorRelPos, shadingNormal, geomNormal, rsmBounce,
                    min(voxelSize0, shadowFrame.RsmParams.x * shadowFrame.RsmParams.y));
        }
    }
    if (!inBounds)
        return;
    RWTexture2D<float4> outDiff = gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index);
    RWTexture2D<float4> outSpec = gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index);
    if (depth == 0.0)
    {
        outDiff[id.xy] = float4(0.0, 0.0, 0.0, 1.0);
        outSpec[id.xy] = float4(0.0);
        if (root.OutCoverage.index != WORLD3D_VOXEL_INVALID_INDEX)
            gpu_texture<RWTexture2D<float>>(root.OutCoverage.index)[id.xy] = -1.0;
        return;
    }

    float3 viewDir = -normalize(eyeRelPos);
    float3 biasNormal = dot(geomNormal, viewDir) >= 0.0 ? geomNormal : -geomNormal;
    DiffuseScreenReceiver screen;
    bool useScreen = prepareDiffuseScreen(root, view, depth, fullSize, screenOnly, eyeRelPos, biasNormal, screen);
    float localVoxelSize = 0.0;
    float maxTraceDist = 0.0;
    float3 diffuseOrigin = float3(0.0);
    float diffuseClearance = 0.0;
    float3 extraOriginBias = float3(0.0);
    if (!screenOnly)
    {
        World3DVoxelCascadeGpu cLast = gpu_load<World3DVoxelCascadeGpu>(frame.Cascades, WORLD3D_VOXEL_CASCADE_COUNT - 1u);
        localVoxelSize = computeLocalVoxelSize(frame, anchorRelPos);
        maxTraceDist = cLast.OriginVoxelSize.w * float(cLast.BricksPerAxis * WORLD3D_VOXEL_BRICK_SIZE) * 0.5;
        float3 originBiasPerVoxel = biasNormal * 1.45 + shadingNormal * 0.45;
        float3 diffuseBias = originBiasPerVoxel * voxelSize0;
        diffuseOrigin = anchorRelPos + diffuseBias;
        // Keep the original voxel ray origin and clearance, even after a partial screen-space hit.
        diffuseClearance = max(0.0, 1.5 * localVoxelSize - max(1.5 * voxelSize0, dot(diffuseBias, biasNormal)));
        extraOriginBias = originBiasPerVoxel * (localVoxelSize - voxelSize0);
    }

    float angleJitter = frac(bn.x + 0.61803399 * float(frameIdx & 63u)) * 6.2831853;
    float2 screenPhase = float2(0.0);
    float3 tangent;
    if (useScreen)
    {
        screenPhase = diffuseScreenPhase(id.xy, frameIdx, bn);
        float3 n = shadingNormal;
        tangent = n.z > -0.9999 ? float3(1.0 - n.x * n.x / (1.0 + n.z), -n.x * n.y / (1.0 + n.z), -n.x)
            : normalize(cross(float3(0.0, 1.0, 0.0), n));
    }
    else
    {
        float3 upVec = abs(shadingNormal.z) < 0.99 ? float3(0.0, 0.0, 1.0) : float3(1.0, 0.0, 0.0);
        tangent = normalize(cross(upVec, shadingNormal));
    }
    float3 bitangent = cross(shadingNormal, tangent);

    float3 diffAccum = float3(0.0);
    float3 sampledSky = 0.0;
    float3 visibleSky = 0.0;
    float2 secondMoment = 0.0;
    const float3 luma = float3(0.2126, 0.7152, 0.0722);
    float visAccum = 0.0;
    float coverage = 0.0;
    const float coneTilt = 0.81915204; // sin(55 deg)
    const float coneUp = 0.57357644;   // cos(55 deg)
    const float tanHalfDiffuse = 0.57735027;

    World3DDiffuseScreenWork work = (World3DDiffuseScreenWork)0;
    uint diffuseCones = 0u;
    uint lobeCount = useScreen ? ((root.SsrtgiFlags & 4u) != 0u ? 8u : 4u) : (screenOnly ? 0u : 5u);
    for (uint i = 0u; i < lobeCount; ++i)
    {
        float weight = useScreen ? rcp(float(lobeCount)) : (i == 0u ? 0.28 : 0.18);
        float3 dir = shadingNormal;
        World3DDiffuseScreenSample sample = (World3DDiffuseScreenSample)0;
        float4 tap = float4(0.0);
        if (useScreen)
        {
            dir = sampleDiffusePair(i, lobeCount, screenPhase, shadingNormal, tangent, bitangent);
            sample = world3d_trace_diffuse_screen_ray<collectWork>(screen.clipOrigin, dir, geomNormal,
                root.SsrtgiMaxDistance, fullSize, screen.march, view, depthTex, root.HiZ, root.NormalTex,
                root.EmissiveTex, root.BounceSource, int2(fullPixel), work);
            if (collectWork) countScreenResult(root.WorkCounters, sample);
            tap.rgb = sample.radiance * sample.resolved;
            if (sample.kind == WORLD3D_SCREEN_SKY)
                tap.a = sample.resolved;
            else if (screenOnly && sample.kind == WORLD3D_SCREEN_CLEAR)
                tap.a = smoothstep(screen.bias, screen.bias * 8.0, sample.hit.clearDistance);
            else if (screenOnly && sample.kind == WORLD3D_SCREEN_OPEN_HINT)
                tap.a = sample.hit.confidence;
        }
        else if (i != 0u)
        {
            float phi = angleJitter + float(i - 1u) * 1.5707963;
            float3 localDir = float3(cos(phi) * coneTilt, sin(phi) * coneTilt, coneUp);
            dir = tangent * localDir.x + bitangent * localDir.y + shadingNormal * localDir.z;
        }

        float axialClearDistance;
        float residualWeight = sample.continuationWeight(axialClearDistance);
        [branch]
        if (!screenOnly && residualWeight > 0.0)
        {
            if (collectWork) ++diffuseCones;
            float minDist = diffuseClearance / max(0.25, dot(dir, biasNormal));
            // Partial intervals keep the original cone start. Even a complete CLEAR needs one cone radius of overlap.
            if (sample.kind == WORLD3D_SCREEN_CLEAR)
            {
                float start = axialClearDistance * (1.0 - tanHalfDiffuse) - dot(diffuseOrigin - anchorRelPos, dir);
                minDist = max(minDist, start - voxelSize0);
            }
            float4 voxel = traceCone(frame, root.Vol0, root.Vol1, root.Vol2, root.Vol3,
                diffuseOrigin, dir, tanHalfDiffuse, voxelSize0, minDist, maxTraceDist, i == 0u ? 14u : 12u);
            tap += voxel * residualWeight;
        }
        if (useScreen || tap.a > 0.001)
        {
            float3 environment = evaluateSkyFallback(dir, frame.SkyHorizonAndAmbientFloor.rgb,
                frame.SkyZenithAndFrameIndex.rgb, frame.SkyHorizonAndAmbientFloor.a);
            if (useScreen)
            {
                float2 evidence = float2(dot(tap.rgb, luma), tap.a);
                secondMoment += evidence * evidence * weight;
                sampledSky += environment * weight;
                visibleSky += environment * (tap.a * weight);
            }
            else
                tap.rgb += environment * tap.a;
        }
        diffAccum += tap.rgb * weight;
        visAccum += tap.a * weight;
        coverage += sample.resolved * weight;
    }
    float diffuseNoise = 0.0;
    if (useScreen)
    {
        // Estimate only the directional fraction of environment that survives. Fully open receivers get
        // the analytic diffuse sky, independent of quadrature phase; an opaque black hit adds no light.
        float3 sky = world3d_diffuse_environment(shadingNormal.z, frame.SkyHorizonAndAmbientFloor.rgb,
            frame.SkyZenithAndFrameIndex.rgb, frame.SkyHorizonAndAmbientFloor.a);
        float2 meanEvidence = float2(dot(diffAccum, luma), visAccum);
        float skyLuma = dot(sky, luma);
        float variance = dot(max(0.0, secondMoment - meanEvidence * meanEvidence), float2(1.0, skyLuma * skyLuma));
        diffAccum += sky * saturate(visibleSky / max(sampledSky, 1e-6));
        float mean = max(dot(diffAccum, luma), 0.005);
        // Relative variance of the mean: identical lobes need no extra filtering, even on a bright emitter.
        diffuseNoise = saturate(4.0 * variance / (float(lobeCount) * mean * mean));
    }

    if (collectWork)
    {
        countWork(root.WorkCounters, SsrtgiCounter.Receivers, 1u);
        countWork(root.WorkCounters, SsrtgiCounter.ScreenReceivers, uint(useScreen));
        countWork(root.WorkCounters, SsrtgiCounter.MarchedRays, work.marchedRays);
        countWork(root.WorkCounters, SsrtgiCounter.SkyProofs, work.skyProofs);
        countWork(root.WorkCounters, SsrtgiCounter.HiZLoads, work.hiZLoads);
        countWork(root.WorkCounters, SsrtgiCounter.DepthLoads, work.depthLoads);
        countWork(root.WorkCounters, SsrtgiCounter.PlaneTests, work.planeTests);
        countWork(root.WorkCounters, SsrtgiCounter.CellAdvances, work.cellAdvances);
        countWork(root.WorkCounters, useScreen ? SsrtgiCounter.ScreenFallbackCones : SsrtgiCounter.DirectVoxelCones, diffuseCones);
    }
    coverage = saturate(coverage);
    if (root.OutCoverage.index != WORLD3D_VOXEL_INVALID_INDEX)
        gpu_texture<RWTexture2D<float>>(root.OutCoverage.index)[id.xy] = coverage;
    if (screenOnly)
    {
        outDiff[id.xy] = float4(diffAccum, saturate(visAccum));
        outSpec[id.xy] = float4(0.0, 0.0, 0.0, -diffuseNoise);
        return;
    }
    // Modulate the filtered RSM at this receiver, never a neighbor's coverage in the shared tile.
    diffAccum += rsmBounce * (1.0 - coverage);

    float3 material = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(fullCoord).xyz;
    float3 rawReflDir = reflect(-viewDir, shadingNormal);
    float3 reflDir = rawReflDir;
    if (dot(reflDir, geomNormal) < 0.0)
        reflDir = normalize(reflDir - geomNormal * dot(reflDir, geomNormal) + geomNormal * 0.05);
    float roughness = clamp(material.y, 0.02, 1.0);
    float specTan = clamp(roughness * roughness * 1.4, 0.055, 0.75);
    float diffuseSkyVis = saturate(visAccum);
    float4 specCone = traceSpecularCone(frame, root.Vol0, root.Vol1, root.Vol2, root.Vol3,
        diffuseOrigin + extraOriginBias, extraOriginBias, reflDir, roughness, specTan, localVoxelSize, maxTraceDist, diffuseSkyVis, 14u);

    float3 specRadiance = lerp(specCone.rgb, diffAccum, smoothstep(0.35, 0.90, roughness) * 0.85);
    // Half-rate reconstruction applies the horizon at the actual receiver, not on the sparse trace lattice.
    if (frame.HalfResMode == 0u)
        specRadiance *= voxel_specular_horizon(rawReflDir, geomNormal);
    outDiff[id.xy] = float4(diffAccum, diffuseSkyVis);
    outSpec[id.xy] = float4(specRadiance, 1.0 + diffuseNoise);
}
