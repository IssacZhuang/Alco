#language slang 2025
module World3DVoxelCommon;

import Core;
import SharedSampler;
import World3DSceneData;
import World3DShadowSample;
__exported import World3DGiCommon;

public static const uint WORLD3D_VOXEL_CASCADE_COUNT = 4u;
public static const uint WORLD3D_VOXEL_BRICK_SIZE = 8u;
public static const uint WORLD3D_VOXEL_BRICK_VOXELS = 512u;
public static const uint WORLD3D_VOXEL_BRICK_UINT4_STRIDE = 512u;
public static const uint WORLD3D_VOXEL_BRICK_UNCHECKED = 0xFFFFFFFFu;
public static const uint WORLD3D_VOXEL_BRICK_EMPTY = 0xFFFFFFFEu;
public static const uint WORLD3D_VOXEL_INVALID_INDEX = 0xFFFFFFFFu;

public struct World3DVoxelCascadeGpu
{
    public float4 OriginVoxelSize; // xyz = anchor-relative origin corner, w = voxel size (meters)
    public uint ToroidalOriginX;
    public uint ToroidalOriginY;
    public uint ToroidalOriginZ;
    public uint BricksPerAxis;
};

public struct World3DVoxelEvictBoxGpu
{
    public int MinLocalX;
    public int MinLocalY;
    public int MinLocalZ;
    public int CascadeIndex;
    public int MaxLocalExclX;
    public int MaxLocalExclY;
    public int MaxLocalExclZ;
    public int ResetFlag;
};

public struct World3DVoxelCandidateGpu
{
    public uint InstanceSlot;
    public uint CascadeIndex;
    public uint Lod;
    public uint TriangleCount;
};

public struct World3DVoxelChunkGpu
{
    public uint CandidateIndex;
    public uint StartTriangle;
};

// Matches World3DRasterGiGpuCounters (40 bytes / 10 uints).
public struct World3DVoxelCountersGpu
{
    public uint StaticUsedBricks;
    public uint StaticAllocatedThisFrame;
    public uint StaticReclaimedThisFrame;
    public uint StaticFallbackBricks;
    public uint StaticDirtyQueued;
    public uint StaticDirtyDispatched;
    public uint DynamicUsedBricks;
    public uint DynamicFallbackBricks;
    public uint ChunkCandidateInstances;
    public uint BrickDispatchChunks;
};

public struct World3DVoxelFrameGpu
{
    public World3DCascadeGpu RsmCascade;
    public row_major float4x4 InvRsmLightViewProj;
    public float4 SunColor;
    public float4 SunDirIntensity;
    public float4 SkyHorizonAndAmbientFloor;
    public float4 SkyZenithAndFrameIndex;
    public uint Budget0;
    public uint Budget1;
    public uint Budget2;
    public uint Budget3;
    public GPUBufferView Cascades;
    public GPUBufferView EvictBoxes;
    public GPUBufferView PoolState;
    public GPUBufferView StaticFreeList;
    public GPUBufferView StaticPageTable;
    public GPUBufferView StaticReverseTable;
    public GPUBufferView StaticDirtyMask;
    public GPUBufferView DirtyQueue;
    public GPUBufferView ActiveDirtyList;
    public GPUBufferView DynamicDesiredMask;
    public GPUBufferView DynamicPageTable;
    public GPUBufferView DynamicReverseTable;
    public GPUBufferView DynamicActiveList;
    public GPUBufferView StaticBrickPool;
    public GPUBufferView DynamicBrickPool;
    public GPUBufferView Counters;
    public GPUBufferView PointLights;
    public GPUBufferView ReservedView0;
    public GPUTextureId BlueNoiseTex;
    public GPUTextureId RsmDepthTex;
    public GPUTextureId Vol0;
    public GPUTextureId Vol1;
    public GPUTextureId Vol2;
    public GPUTextureId Vol3;
    public uint BricksPerAxis;
    public uint StaticCapacity;
    public uint DynamicCapacity;
    public uint DynamicLevelCount;
    public uint EvictBoxCount;
    public uint StaticMaskWords;
    public uint DynamicMaskWords;
    public uint TotalStaticSlots;
    public uint TotalDynamicSlots;
    public uint PointLightCount;
    public float RsmDepthRange;
    public float EmissiveBoost;
    public float IndirectDiffuseIntensity;
    public float IndirectSpecularIntensity;
    public uint HasRsm;
    public uint HalfResMode;
    public uint TraceWidth;
    public uint TraceHeight;
    public uint FullWidth;
    public uint FullHeight;
    public uint Reserved0;
    public uint Reserved1;
};

public struct VoxelHistoryTextures
{
    public GPUTextureId Motion;
    public GPUTextureId Material;
    public GPUTextureId Diffuse;
    public GPUTextureId Specular;
    public GPUTextureId Geometry;
};

public struct VoxelHistorySample
{
    public float4 diffuse;
    public float4 specular;
    public float roughness;
    public uint carriedFrames;
};

[ForceInline]
public float voxel_luma(float3 rgb) { return gi_luma(rgb); }

[ForceInline]
public float voxel_tonemap_luma(float lum) { return gi_tonemap_luma(lum); }

[ForceInline]
public float3 voxel_tonemap_rgb(float3 rgb) { return gi_tonemap_rgb(rgb); }

[ForceInline]
public float3 voxel_untonemap_rgb(float3 tm) { return gi_untonemap_rgb(tm); }

[ForceInline]
public float voxel_specular_horizon(float3 reflection, float3 geometryNormal) { return gi_specular_horizon(reflection, geometryNormal); }

[ForceInline]
public float voxel_specular_retention(float keep, float roughness) { return gi_specular_retention(keep, roughness); }

[ForceInline]
public float voxel_unpack_diffuse_noise(inout float4 specular) { return gi_unpack_diffuse_noise(specular); }

[ForceInline]
public float4 voxel_pack_receiver(float3 normal, float logDepth, uint carriedFrames) { return gi_pack_receiver(normal, logDepth, carriedFrames); }

// PoolState byte/uint layout (12 uints = 48 bytes):
// [0] StaticFreeTop
// [1] StaticFreeTopSnapshot
// [2] DynamicAllocCursor
// [3] Reserved0
// [4..7] CascadeAllocated[0..3]
// [8..11] CascadeBudget[0..3]
public static const uint VOXEL_STATE_FREE_TOP = 0u;
public static const uint VOXEL_STATE_FREE_TOP_SNAP = 1u;
public static const uint VOXEL_STATE_DYNAMIC_CURSOR = 2u;
public static const uint VOXEL_STATE_CASCADE_ALLOC_BASE = 4u;
public static const uint VOXEL_STATE_CASCADE_BUDGET_BASE = 8u;

public static const uint VOXEL_COUNTER_STATIC_USED = 0u;
public static const uint VOXEL_COUNTER_STATIC_ALLOCATED = 1u;
public static const uint VOXEL_COUNTER_STATIC_RECLAIMED = 2u;
public static const uint VOXEL_COUNTER_STATIC_FALLBACK = 3u;
public static const uint VOXEL_COUNTER_STATIC_DIRTY_QUEUED = 4u;
public static const uint VOXEL_COUNTER_STATIC_DIRTY_DISPATCHED = 5u;
public static const uint VOXEL_COUNTER_DYNAMIC_USED = 6u;
public static const uint VOXEL_COUNTER_DYNAMIC_FALLBACK = 7u;
public static const uint VOXEL_COUNTER_CANDIDATE_INSTANCES = 8u;
public static const uint VOXEL_COUNTER_DISPATCH_CHUNKS = 9u;

[ForceInline]
public uint3 voxel_local_to_toroidal(uint3 localBrick, World3DVoxelCascadeGpu c)
{
    uint mask = c.BricksPerAxis - 1u;
    return uint3(
        (c.ToroidalOriginX + localBrick.x) & mask,
        (c.ToroidalOriginY + localBrick.y) & mask,
        (c.ToroidalOriginZ + localBrick.z) & mask);
}

[ForceInline]
public uint3 voxel_toroidal_to_local(uint3 toroidalBrick, World3DVoxelCascadeGpu c)
{
    uint mask = c.BricksPerAxis - 1u;
    return uint3(
        (toroidalBrick.x - c.ToroidalOriginX) & mask,
        (toroidalBrick.y - c.ToroidalOriginY) & mask,
        (toroidalBrick.z - c.ToroidalOriginZ) & mask);
}

[ForceInline]
public uint voxel_linear_slot(uint cascade, uint3 brick, uint bpa)
{
    return ((cascade * bpa + brick.z) * bpa + brick.y) * bpa + brick.x;
}

[ForceInline]
public uint3 voxel_decode_slot(uint slot, uint bpa, out uint cascade)
{
    uint perCascade = bpa * bpa * bpa;
    cascade = slot / perCascade;
    uint rem = slot - cascade * perCascade;
    uint x = rem % bpa;
    uint y = (rem / bpa) % bpa;
    uint z = rem / (bpa * bpa);
    return uint3(x, y, z);
}

[ForceInline]
public void voxel_mask_address(uint cascade, uint3 localBrick, uint bpa, out uint wordIndex, out uint bitMask)
{
    uint bitIndex = voxel_linear_slot(cascade, localBrick, bpa);
    wordIndex = bitIndex >> 5;
    bitMask = 1u << (bitIndex & 31u);
}

[ForceInline]
public bool voxel_test_local_row(GPUBufferView maskView, uint cascade, int minX, int maxX, uint y, uint z, uint bpa)
{
    uint bitStart = (((cascade * bpa + z) * bpa + y) * bpa) + uint(minX);
    uint wordIdx = bitStart >> 5;
    uint shift = bitStart & 31u;
    uint width = uint(maxX - minX) + 1u;
    uint rowMask = (width >= 32u ? 0xFFFFFFFFu : ((1u << width) - 1u)) << shift;
    return (gpu_load<uint>(maskView, wordIdx) & rowMask) != 0u;
}

[ForceInline]
public void voxel_or_local_row(GPUBufferView maskView, uint cascade, int minX, int maxX, uint y, uint z, uint bpa)
{
    uint bitStart = (((cascade * bpa + z) * bpa + y) * bpa) + uint(minX);
    uint wordIdx = bitStart >> 5;
    uint shift = bitStart & 31u;
    uint width = uint(maxX - minX) + 1u;
    uint rowMask = (width >= 32u ? 0xFFFFFFFFu : ((1u << width) - 1u)) << shift;
    gpu_atomic_or_u32(gpu_offset_bytes(maskView, wordIdx * 4u), rowMask);
}

[ForceInline]
public uint voxel_rgb9e5_encode(float3 rgb) { return gi_rgb9e5_encode(rgb); }

[ForceInline]
public float3 voxel_rgb9e5_decode(uint packed) { return gi_rgb9e5_decode(packed); }

[ForceInline]
public bool voxel_decode_accum(
    uint4 packed,
    out float3 albedo,
    out float3 normalWS,
    out float3 premultipliedEmissive,
    out float opacity)
{
    uint rawCount = packed.w & 0xFFFFu;
    if (rawCount == 0u)
    {
        albedo = float3(0.0);
        normalWS = float3(0.0);
        premultipliedEmissive = float3(0.0);
        opacity = 0.0;
        return false;
    }

    float nColor = float(min(rawCount, 31u));
    float invN = rcp(nColor);

    float3 aSum = float3(packed.x & 0x3FFu, (packed.x >> 10) & 0x3FFu, (packed.x >> 20) & 0x3FFu);
    albedo = saturate(aSum * (invN / 31.0));

    float3 nSum = float3(packed.y & 0x3FFu, (packed.y >> 10) & 0x3FFu, (packed.y >> 20) & 0x3FFu);
    float3 nVec = nSum * (invN / 31.0) * 2.0 - 1.0;
    float nLenSq = dot(nVec, nVec);
    normalWS = nLenSq > 1e-4 ? nVec * rsqrt(nLenSq) : float3(0.0);

    premultipliedEmissive = voxel_rgb9e5_decode(packed.z);

    uint opSum = packed.w >> 16;
    opacity = saturate(float(opSum) * (invN / 15.0));
    return true;
}

[ForceInline]
public uint3 voxel_texel_coord(uint3 toroidalBrick, uint localVoxelLinear)
{
    uint vx = localVoxelLinear & 7u;
    uint vy = (localVoxelLinear >> 3) & 7u;
    uint vz = localVoxelLinear >> 6;
    return toroidalBrick * WORLD3D_VOXEL_BRICK_SIZE + uint3(vx, vy, vz);
}

public static const uint WORLD3D_GI_CELL_LEGACY_VOXEL = WORLD3D_GI_CELL_FALLBACK_DIRECT;

[ForceInline]
public uint voxel_encode_lobe_bits(uint lobeCount) { return gi_encode_lobe_bits(lobeCount); }

[ForceInline]
public uint voxel_decode_lobe_count(uint cellCode, uint defaultLobes) { return gi_decode_lobe_count(cellCode, defaultLobes); }

[ForceInline]
public uint voxel_oct_pack_u16(float3 dir) { return gi_oct_pack_u16(dir); }

[ForceInline]
public float3 voxel_oct_unpack_u16(uint packed) { return gi_oct_unpack_u16(packed); }

[ForceInline]
public uint voxel_octant_bin(float3 dir) { return gi_octant_bin(dir); }

[ForceInline]
public float2 voxel_diffuse_screen_phase(uint2 cell, uint frameIndex, float2 noise) { return gi_diffuse_screen_phase(cell, frameIndex, noise); }

[ForceInline]
public float3 voxel_sample_diffuse_pair(uint i, uint count, float2 phase, float3 normal, float3 tangent, float3 bitangent)
{
    return gi_sample_diffuse_pair(i, count, phase, normal, tangent, bitangent);
}

[ForceInline]
public uint voxel_pack_clear_residual(float minDistNorm, float residualWeight) { return gi_pack_clear_residual(minDistNorm, residualWeight); }

[ForceInline]
public void voxel_unpack_clear_residual(uint packed, out float minDistNorm, out float residualWeight)
{
    gi_unpack_clear_residual(packed, minDistNorm, residualWeight);
}

[ForceInline]
public void voxel_count_work(GPUBufferView counters, SsrtgiCounter counter, uint count) { gi_count_work(counters, counter, count); }

[ForceInline]
public float3 voxel_evaluate_sky_fallback(float3 dir, float3 horizon, float3 zenith, float ambientFloor)
{
    return gi_evaluate_sky_fallback(dir, horizon, zenith, ambientFloor);
}

public float4 voxel_sample_cascade_volume(GPUTextureId vol0, GPUTextureId vol1, GPUTextureId vol2, GPUTextureId vol3, uint c, float3 uvw, float mip)
{
    SamplerState s = shared_sampler_linear_repeat();
    if (c == 0u) return gpu_texture<Texture3D<float4>>(vol0.index).SampleLevel(s, uvw, mip);
    if (c == 1u) return gpu_texture<Texture3D<float4>>(vol1.index).SampleLevel(s, uvw, mip);
    if (c == 2u) return gpu_texture<Texture3D<float4>>(vol2.index).SampleLevel(s, uvw, mip);
    return gpu_texture<Texture3D<float4>>(vol3.index).SampleLevel(s, uvw, mip);
}

public float voxel_compute_local_voxel_size(World3DVoxelFrameGpu frame, float3 posAnchorRel)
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

public bool voxel_try_sample_clipmap(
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
        float4 tap = voxel_sample_cascade_volume(vol0, vol1, vol2, vol3, c, toroidalV / res, mip);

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
                    float4 nTap = voxel_sample_cascade_volume(vol0, vol1, vol2, vol3, c + 1u, nTor / nRes, nMip);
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

public float4 voxel_trace_cone(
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
            if (!voxel_try_sample_clipmap(frame, vol0, vol1, vol2, vol3, samplePos, diam, tap, sampledVoxelSize))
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

public float4 voxel_trace_specular_cone(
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
        if (!voxel_try_sample_clipmap(frame, vol0, vol1, vol2, vol3, samplePos, diam, tap, stepVoxel))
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

public float3 voxel_evaluate_rsm_near_bounce(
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
        float areaWeight = (maxRadiusMeters * maxRadiusMeters) * (radiusFraction * u);
        accum += flux * (weight * areaWeight);
    }
    return accum;
}
