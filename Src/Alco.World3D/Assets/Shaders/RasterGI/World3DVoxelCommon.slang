#language slang 2025
module World3DVoxelCommon;

import Core;
import SharedSampler;
import World3DSceneData;
import World3DShadowSample;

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

// RGBA8 receiver history: octahedral shading normal, 14-bit log depth at 1/128 stop,
// and the number of consecutive phases carried on incomplete support. Depth code zero is never reusable.
public float4 voxel_pack_receiver(float3 normal, float logDepth, uint carriedFrames)
{
    uint code = uint(round(max(0.0, -logDepth) * 128.0)) + 1u;
    if (code > 0x3fffu)
        return float4(0.0);
    return float4(encodeGeometryNormal(normal), float2(code & 255u, (code >> 8u) | (carriedFrames << 6u)) / 255.0);
}

public bool voxel_try_sample_history(VoxelHistoryTextures tex, uint2 receiver, uint2 size, float logDepth,
    float3 normal, bool packedGeometry, uint maxCarried, out VoxelHistorySample history)
{
    history = (VoxelHistorySample)0;
    int3 p = int3(receiver, 0);
    float4 material = gpu_texture<Texture2D<float4>>(tex.Material.index).Load(p);
    history.roughness = material.g;
    float2 pixel;
    float expected;
    if (!world3d_try_gi_history_position(tex.Motion, receiver, size, material.a, logDepth, pixel, expected))
        return false;
    int2 base = int2(floor(pixel));
    float2 fraction = frac(pixel);
    float sum = 0.0;
    [unroll]
    for (int y = 0; y < 2; ++y)
    {
        [unroll]
        for (int x = 0; x < 2; ++x)
        {
            float w = (x == 0 ? 1.0 - fraction.x : fraction.x) * (y == 0 ? 1.0 - fraction.y : fraction.y);
            if (w <= 0.0)
                continue;
            int3 tap = int3(clamp(base + int2(x, y), int2(0), int2(size) - 1), 0);
            float4 geometry = gpu_texture<Texture2D<float4>>(tex.Geometry.index).Load(tap);
            uint age;
            if (!world3d_gi_history_geometry_matches(geometry, packedGeometry, expected, normal, maxCarried, age))
                continue;
            history.diffuse += gpu_texture<Texture2D<float4>>(tex.Diffuse.index).Load(tap) * w;
            history.specular += gpu_texture<Texture2D<float4>>(tex.Specular.index).Load(tap) * w;
            history.carriedFrames = max(history.carriedFrames, age);
            sum += w;
        }
    }
    if (sum < 0.25)
        return false;
    history.diffuse /= sum;
    history.specular /= sum;
    return true;
}

public struct VoxelHistoryMomentsSample
{
    public float2 moments;
    public float histLen;
};

/// Reprojects previous GI diffuse/specular alongside SVGF moments (m1, m2, histLen).
public bool voxel_try_sample_history_with_moments(VoxelHistoryTextures tex, GPUTextureId prevMomentsTex,
    uint2 receiver, uint2 size, float logDepth, float3 normal, bool packedGeometry, uint maxCarried,
    out VoxelHistorySample history, out VoxelHistoryMomentsSample momentsSample)
{
    history = (VoxelHistorySample)0;
    momentsSample = (VoxelHistoryMomentsSample)0;
    int3 p = int3(receiver, 0);
    float4 material = gpu_texture<Texture2D<float4>>(tex.Material.index).Load(p);
    history.roughness = material.g;
    float2 pixel;
    float expected;
    if (!world3d_try_gi_history_position(tex.Motion, receiver, size, material.a, logDepth, pixel, expected))
        return false;
    bool hasMoments = prevMomentsTex.index != WORLD3D_VOXEL_INVALID_INDEX && prevMomentsTex.index != 0u;
    int2 base = int2(floor(pixel));
    float2 fraction = frac(pixel);
    float sum = 0.0;
    float momentsSumWeight = 0.0;
    [unroll]
    for (int y = 0; y < 2; ++y)
    {
        [unroll]
        for (int x = 0; x < 2; ++x)
        {
            float w = (x == 0 ? 1.0 - fraction.x : fraction.x) * (y == 0 ? 1.0 - fraction.y : fraction.y);
            if (w <= 0.0)
                continue;
            int3 tap = int3(clamp(base + int2(x, y), int2(0), int2(size) - 1), 0);
            float4 geometry = gpu_texture<Texture2D<float4>>(tex.Geometry.index).Load(tap);
            uint age;
            if (!world3d_gi_history_geometry_matches(geometry, packedGeometry, expected, normal, maxCarried, age))
                continue;
            history.diffuse += gpu_texture<Texture2D<float4>>(tex.Diffuse.index).Load(tap) * w;
            history.specular += gpu_texture<Texture2D<float4>>(tex.Specular.index).Load(tap) * w;
            history.carriedFrames = max(history.carriedFrames, age);
            if (hasMoments)
            {
                float4 momTap = gpu_texture<Texture2D<float4>>(prevMomentsTex.index).Load(tap);
                momentsSample.moments += momTap.xy * w;
                momentsSample.histLen += momTap.z * w;
                momentsSumWeight += w;
            }
            sum += w;
        }
    }
    if (sum < 0.25)
        return false;
    history.diffuse /= sum;
    history.specular /= sum;
    if (momentsSumWeight > 0.0)
    {
        momentsSample.moments /= momentsSumWeight;
        momentsSample.histLen /= momentsSumWeight;
    }
    return true;
}

[ForceInline]
public float voxel_luma(float3 rgb)
{
    return dot(max(rgb, float3(0.0)), float3(0.2126, 0.7152, 0.0722));
}

[ForceInline]
public float voxel_tonemap_luma(float lum)
{
    float x = max(lum, 0.0);
    return x * rcp(1.0 + x);
}

[ForceInline]
public float3 voxel_tonemap_rgb(float3 rgb)
{
    float3 c = max(rgb, float3(0.0));
    float lum = voxel_luma(c);
    return c * rcp(1.0 + lum);
}

[ForceInline]
public float3 voxel_untonemap_rgb(float3 tm)
{
    float3 c = max(tm, float3(0.0));
    float lum = voxel_luma(c);
    return c * rcp(max(1e-3, 1.0 - lum));
}

float lightingHistoryConfidence(float3 history, float3 current, float3 neighborhoodMin, float3 neighborhoodMax)
{
    // Only radiance outside the current surface's neighborhood is evidence of a lighting change.
    float3 excess = abs(history - clamp(history, neighborhoodMin, neighborhoodMax));
    float3 peak = max(current, history);
    float relativeChange = max(excess.r, max(excess.g, excess.b)) / max(0.08, max(peak.r, max(peak.g, peak.b)));
    return 1.0 - smoothstep(0.12, 0.60, relativeChange);
}

public float voxel_specular_horizon(float3 reflection, float3 geometryNormal)
{
    float h = saturate(1.0 + 1.3 * dot(reflection, geometryNormal));
    return h * h;
}

public float voxel_specular_retention(float keep, float roughness)
{
    // Cubing retention gives polished reflections three times the convergence rate at any frame interval.
    return lerp(keep * keep * keep, keep, smoothstep(0.12, 0.65, roughness));
}

// The spatial specular alpha is 0 for Only and 1 for Hybrid on every solid tap of a frame.
// Its signed excess carries diffuse sampling noise on exactly the same footprint, never into history.
public float voxel_unpack_diffuse_noise(inout float4 specular)
{
    float alpha = saturate(specular.a);
    float noise = saturate(abs(specular.a - alpha));
    specular.a = alpha;
    return noise;
}

public void voxel_blend_history(VoxelHistorySample h, float alpha, bool interleavedDiffuse, float noise,
    float4 minD, float4 maxD, float4 minS, float4 maxS, inout float4 diffuse, inout float4 specular)
{
    float keep = 1.0 - alpha;
    float4 padD = max(abs(maxD - minD) * 0.35, float4(0.015));
    float stableKeep = keep;
    if (interleavedDiffuse)
    {
        // Disagreement among lobes is not a light switch. Scale per channel: an extinguished channel stays black.
        float amplitudeRatio = 1.6 * (1.0 + noise);
        minD.rgb /= amplitudeRatio;
        maxD.rgb *= amplitudeRatio;
        padD.rgb = min(padD.rgb, maxD.rgb);
        padD.a += 0.5 * noise;
        stableKeep = lerp(keep, sqrt(sqrt(keep)), noise);
    }
    float diffuseKeep = stableKeep * lightingHistoryConfidence(h.diffuse.rgb, diffuse.rgb, minD.rgb, maxD.rgb);
    float specularKeep = voxel_specular_retention(keep, h.roughness)
        * lightingHistoryConfidence(h.specular.rgb, specular.rgb, minS.rgb, maxS.rgb);
    float3 padS = max(abs(maxS.rgb - minS.rgb) * 0.35, float3(0.015));
    float4 d = clamp(h.diffuse, minD - padD, maxD + padD);
    float3 s = clamp(h.specular.rgb, minS.rgb - padS, maxS.rgb + padS);
    diffuse = lerp(diffuse, d, float4(float3(diffuseKeep), stableKeep));
    specular.rgb = lerp(specular.rgb, s, specularKeep);
}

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
public uint voxel_rgb9e5_encode(float3 rgb)
{
    float3 c = clamp(rgb, float3(0.0), float3(65408.0));
    float maxC = max(c.r, max(c.g, c.b));
    if (maxC < 1e-7)
        return 0u;

    int expShared = max(-15, int(floor(log2(maxC))) + 1);
    float denom = exp2(float(expShared - 9));
    if (int(floor(maxC / denom + 0.5)) >= 512)
    {
        ++expShared;
        denom *= 2.0;
    }

    uint3 m = min(uint3(floor(c / denom + 0.5)), uint3(511u));
    uint biasedExp = uint(clamp(expShared + 15, 0, 31));
    return m.r | (m.g << 9) | (m.b << 18) | (biasedExp << 27);
}

[ForceInline]
public float3 voxel_rgb9e5_decode(uint packed)
{
    if (packed == 0u)
        return float3(0.0);
    int expShared = int((packed >> 27) & 0x1Fu) - 15 - 9;
    float scale = exp2(float(expShared));
    return float3(packed & 0x1FFu, (packed >> 9) & 0x1FFu, (packed >> 18) & 0x1FFu) * scale;
}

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

public static const uint WORLD3D_GI_CELL_OFFSET_MASK = 3u;
public static const uint WORLD3D_GI_CELL_SKY = 4u;
public static const uint WORLD3D_GI_CELL_LEGACY_VOXEL = 8u;
public static const uint WORLD3D_GI_CELL_LOBE_SHIFT = 4u;

[ForceInline]
public uint voxel_encode_lobe_bits(uint lobeCount)
{
    if (lobeCount <= 2u) return 1u << WORLD3D_GI_CELL_LOBE_SHIFT;
    if (lobeCount <= 4u) return 2u << WORLD3D_GI_CELL_LOBE_SHIFT;
    return 3u << WORLD3D_GI_CELL_LOBE_SHIFT;
}

[ForceInline]
public uint voxel_decode_lobe_count(uint cellCode, uint defaultLobes)
{
    uint code = (cellCode >> WORLD3D_GI_CELL_LOBE_SHIFT) & 3u;
    if (code == 1u) return 2u;
    if (code == 2u) return 4u;
    if (code == 3u) return 8u;
    return defaultLobes;
}

[ForceInline]
public uint voxel_oct_pack_u16(float3 dir)
{
    float2 oct = encodeGeometryNormal(normalize(dir));
    uint x = uint(round(saturate(oct.x) * 65535.0));
    uint y = uint(round(saturate(oct.y) * 65535.0));
    return x | (y << 16u);
}

[ForceInline]
public float3 voxel_oct_unpack_u16(uint packed)
{
    float2 oct = float2(packed & 0xFFFFu, packed >> 16u) / 65535.0;
    return decodeGeometryNormal(oct);
}

[ForceInline]
public uint voxel_octant_bin(float3 dir)
{
    return (dir.x >= 0.0 ? 1u : 0u) | (dir.y >= 0.0 ? 2u : 0u) | (dir.z >= 0.0 ? 4u : 0u);
}

/// Returns the rotation and equal-area radial offset for a trace cell on the submitted frame.
public float2 voxel_diffuse_screen_phase(uint2 cell, uint frameIndex, float2 noise)
{
    uint folded = frameIndex ^ (frameIndex >> 4u) ^ (frameIndex >> 8u);
    uint angle = folded ^ (folded >> 2u);
    uint ring = angle ^ (folded >> 1u);

    uint lane = ((cell.x & 1u) << 1u) | (cell.y & 1u);
    uint2 tile = cell >> 1u;
    uint seed = tile.x * 0x9e3779b9u + tile.y * 0x85ebca6bu;
    uint2 strata = (uint2(lane + angle, lane * 3u + ring) + uint2(seed >> 24u, seed >> 28u)) & 3u;
    float2 jitter = frac(noise + float(frameIndex) * float2(0.7548776662, 0.5698402909));
    return (float2(strata) + clamp(jitter, 0.00001, 0.99999)) * 0.25;
}

/// Samples opposite azimuths together in equal-area annuli on the projected cosine disk.
public float3 voxel_sample_diffuse_pair(uint i, uint count, float2 phase, float3 normal, float3 tangent, float3 bitangent)
{
    uint pair = i >> 1u;
    float offset = (pair & 1u) == 0u ? phase.y : 1.0 - phase.y;
    float radiusSq = (float(pair) + offset) * (2.0 / float(count));
    float phi = (phase.x + float(pair) * 0.5 + float(pair >> 1u) * 0.25) * 3.14159265;
    float2 disk = float2(cos(phi), sin(phi)) * sqrt(radiusSq);
    disk = (i & 1u) == 0u ? disk : -disk;
    return tangent * disk.x + bitangent * disk.y + normal * sqrt(1.0 - radiusSq);
}

[ForceInline]
public uint voxel_pack_clear_residual(float minDistNorm, float residualWeight)
{
    uint m16 = uint(round(saturate(minDistNorm) * 65535.0));
    uint w16 = residualWeight > 0.0 ? max(1u, uint(round(saturate(residualWeight) * 65535.0))) : 0u;
    return m16 | (w16 << 16u);
}

[ForceInline]
public void voxel_unpack_clear_residual(uint packed, out float minDistNorm, out float residualWeight)
{
    minDistNorm = float(packed & 0xFFFFu) / 65535.0;
    residualWeight = float(packed >> 16u) / 65535.0;
}

// Word indices in the optional World3DSsrtgiWork readback.
public enum SsrtgiCounter : uint
{
    Receivers, ScreenReceivers, HemisphereRejected, MarchedRays, FullSurfaceHits, PartialSurfaceHits,
    IneligibleSurfaceHits, FrustumExits, BudgetExits, SkyProofs, SkyHits, HiZLoads, DepthLoads, PlaneTests,
    ScreenFallbackCones, DirectVoxelCones, ClearRays, InvalidRays, OccludedRays, CellAdvances
};

[ForceInline]
public void voxel_count_work(GPUBufferView counters, SsrtgiCounter counter, uint count)
{
    if (count != 0u)
        gpu_atomic_add_u32(gpu_offset_bytes(counters, uint(counter) * 4u), count);
}

public float3 voxel_evaluate_sky_fallback(float3 dir, float3 horizon, float3 zenith, float ambientFloor)
{
    float skyWeight = smoothstep(-0.12, 0.08, dir.z);
    float3 skyDir = lerp(horizon, zenith, pow(saturate(dir.z), 0.65)) * skyWeight;
    float3 groundBounce = lerp(float3(0.05, 0.045, 0.04), float3(0.10, 0.12, 0.15), saturate(dir.z * 0.5 + 0.5));
    return skyDir + ambientFloor * groundBounce;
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
