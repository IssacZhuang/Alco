#language slang 2025
module World3DTracerRadianceCache;

import Core;
import World3DSceneData;
import World3DGiCommon;

public static const uint TRACER_RADCACHE_SET_COUNT = 65536u;
public static const uint TRACER_RADCACHE_WAYS = 8u;
public static const uint TRACER_RADCACHE_SLOT_COUNT = TRACER_RADCACHE_SET_COUNT * TRACER_RADCACHE_WAYS;
public static const uint TRACER_RADCACHE_CASCADE_COUNT = 4u;
public static const uint TRACER_RADCACHE_MAX_PROBES = 8192u;
public static const float TRACER_RADCACHE_FP_SCALE = 1024.0;

public static const uint TRACER_RADCACHE_FLAG_ENABLED = 1u;
public static const uint TRACER_RADCACHE_FLAG_ALPHA_MASK = 2u;
public static const uint TRACER_RADCACHE_FLAG_COLLECT_COUNTERS = 4u;
public static const uint TRACER_RADCACHE_FLAG_SECONDARY_BOUNCE = 8u;
public static const uint TRACER_RADCACHE_FLAG_HAS_TLAS = 16u;

public static const uint TRACER_RADCACHE_COUNTER_ACTIVE_SLOTS = 0u;
public static const uint TRACER_RADCACHE_COUNTER_EVICTED = 1u;
public static const uint TRACER_RADCACHE_COUNTER_INJECTED_SAMPLES = 2u;
public static const uint TRACER_RADCACHE_COUNTER_LOOKUP_HITS = 3u;
public static const uint TRACER_RADCACHE_COUNTER_LOOKUP_MISSES = 4u;
public static const uint TRACER_RADCACHE_COUNTER_INSERT_OVERFLOWS = 5u;
public static const uint TRACER_RADCACHE_COUNTER_SECONDARY_RAYS = 6u;
public static const uint TRACER_RADCACHE_COUNTER_RESERVED = 7u;

public struct World3DTracerGiFrameGpu
{
    public float4 SunColorAndMaxDistance; // xyz: filtered sun color, w: max trace distance (m)
    public float4 SunDirAndIntensity;     // xyz: direction to sun, w: sun intensity
    public GPUBufferView CacheKeysAndState; // 524,288 x uint4 (fp32, lastUsedFrame, emaRgb9E5, asuint(sampleCount))
    public GPUBufferView CacheAccum;        // 524,288 x uint4 (fixed-point RGB * 1024, sampleCount)
    public GPUBufferView CacheCounters;     // World3DTracerRadianceCacheCountersGpu
    public GPUBufferView PointLights;       // World3DPointLightGpu[]
    public GPUBufferView ProbeQueue;        // World3DTracerRadCacheProbeGpu[8192]
    public GPUBufferView ProbeCounter;      // uint[1 + 8192]: [0] = queue count, [1..] = lastEnqueuedFrame
    public uint PointLightCount;
    public uint CacheFrameIndex;
    public uint CacheMaxIdleFrames;
    public uint Flags;
    public float CacheEmaMaxSamples;
    public float CacheMinAlpha;
    public float MultiBounceIntensity;
    public uint Reserved0;
};

public struct World3DTracerRadCacheProbeGpu
{
    public float3 Position; // anchor-relative position
    public uint Cascade;
    public float3 Normal;
    public uint Seed;
};

public struct World3DTracerGiReservoirGpu
{
    public float3 HitPos;          // anchor-relative hit position, or unit dir when isSky == true
    public uint RadianceRgb9E5;    // sample radiance L_o (RGB9E5)
    public uint HitNormalOct;      // gi_oct_pack_u16(hit.GeomNormal) (or -dir for sky)
    public float WeightW;          // unbiased contribution weight W
    public float SampleCosDistSq;  // hit: cosTheta_hit / max(hitDistSq, 1e-4); sky: 0.0
    public uint PackedMeta;        // [0..15] M (u16), [16..29] skyVis14 (0..16383), [30] isSky, [31] valid
};

[ForceInline]
public uint tracer_reservoir_pack_meta(uint m, float skyVis, bool isSky, bool valid)
{
    uint clampedM = min(m, 0xFFFFu);
    uint vis14 = uint(round(saturate(skyVis) * 16383.0)) & 0x3FFFu;
    return clampedM | (vis14 << 16u) | (isSky ? (1u << 30u) : 0u) | (valid ? (1u << 31u) : 0u);
}

[ForceInline]
public void tracer_reservoir_unpack_meta(uint meta, out uint m, out float skyVis, out bool isSky, out bool valid)
{
    m = meta & 0xFFFFu;
    skyVis = float((meta >> 16u) & 0x3FFFu) * (1.0 / 16383.0);
    isSky = (meta & (1u << 30u)) != 0u;
    valid = (meta & (1u << 31u)) != 0u;
}

public struct World3DTracerRadianceCacheCountersGpu
{
    public uint ActiveSlots;
    public uint EvictedThisFrame;
    public uint InjectedSamples;
    public uint LookupHits;
    public uint LookupMisses;
    public uint InsertOverflows;
    public uint SecondaryRays;
    public uint Reserved0;
};

[GPURoot]
public struct TracerRadianceCacheRoot
{
    public GPUBufferView SharedFrame;
    public GPUBufferView TracerFrame;
    public GPUBufferView Views;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId GiDiffuseTex;
    public GPUTextureId AlbedoTex;
    public uint Mode; // 0 = Clear, 1 = Maintain, 2 = InjectScreen
    public uint Width;
    public uint Height;
    public uint FrameIndex;
    public uint Reserved0;
};

[ForceInline]
public void tracer_radcache_count(World3DTracerGiFrameGpu tf, uint counterIndex, uint count)
{
    if (count != 0u && tf.CacheCounters.Index != 0u)
        gpu_atomic_add_u32(gpu_offset_bytes(tf.CacheCounters, counterIndex * 4u), count);
}

[ForceInline]
float radcacheCellSize(uint cascade)
{
    if (cascade == 0u) return 0.5;
    if (cascade == 1u) return 2.0;
    if (cascade == 2u) return 8.0;
    return 32.0;
}

[ForceInline]
uint radcacheSubcellsPerAnchor(uint cascade)
{
    if (cascade == 0u) return 1024u;
    if (cascade == 1u) return 256u;
    if (cascade == 2u) return 64u;
    return 16u;
}

[ForceInline]
public uint tracer_radcache_select_cascade(float cameraDist)
{
    if (cameraDist < 24.0) return 0u;
    if (cameraDist < 96.0) return 1u;
    if (cameraDist < 384.0) return 2u;
    return 3u;
}

[ForceInline]
uint radcacheHashMix(uint h, uint k, uint c1, uint c2, uint rot)
{
    k *= c1;
    k = (k << rot) | (k >> (32u - rot));
    k *= c2;
    h ^= k;
    h = (h << 13u) | (h >> 19u);
    return h * 5u + 0xe6546b64u;
}

public void tracer_radcache_key(int3 anchorCell, float3 anchorRelPos, float3 geomNormal, uint cascade, out uint setIdx, out uint fp32)
{
    uint c = min(cascade, TRACER_RADCACHE_CASCADE_COUNT - 1u);
    float cellSize = radcacheCellSize(c);
    uint subcells = radcacheSubcellsPerAnchor(c);
    int3 localCell = int3(floor(anchorRelPos / cellSize));
    uint3 worldCell = uint3(asuint(anchorCell.x), asuint(anchorCell.y), asuint(anchorCell.z)) * subcells
        + uint3(asuint(localCell.x), asuint(localCell.y), asuint(localCell.z));

    uint2 nb = min(uint2(floor(saturate(encodeGeometryNormal(geomNormal)) * 4.0)), uint2(3u));
    uint normalBin = nb.x | (nb.y << 2u);
    uint tag = normalBin | (c << 4u);

    uint h1 = 0x9e3779b9u;
    h1 = radcacheHashMix(h1, worldCell.x, 0xcc9e2d51u, 0x1b873593u, 15u);
    h1 = radcacheHashMix(h1, worldCell.y, 0xcc9e2d51u, 0x1b873593u, 15u);
    h1 = radcacheHashMix(h1, worldCell.z, 0xcc9e2d51u, 0x1b873593u, 15u);
    h1 = radcacheHashMix(h1, tag, 0xcc9e2d51u, 0x1b873593u, 15u);
    h1 ^= h1 >> 16u;
    h1 *= 0x85ebca6bu;
    h1 ^= h1 >> 13u;
    h1 *= 0xc2b2ae35u;
    h1 ^= h1 >> 16u;
    setIdx = h1 & (TRACER_RADCACHE_SET_COUNT - 1u);

    uint h2 = 0x517cc1b7u;
    h2 = radcacheHashMix(h2, worldCell.z ^ 0x243f6a88u, 0x85ebca77u, 0xc2b2ae3du, 13u);
    h2 = radcacheHashMix(h2, worldCell.x ^ 0x85a308d3u, 0x85ebca77u, 0xc2b2ae3du, 13u);
    h2 = radcacheHashMix(h2, worldCell.y ^ 0x13198a2eu, 0x85ebca77u, 0xc2b2ae3du, 13u);
    h2 = radcacheHashMix(h2, (normalBin << 8u) | c | 0xa5a50000u, 0x85ebca77u, 0xc2b2ae3du, 13u);
    h2 ^= h2 >> 15u;
    h2 *= 0x2c1b3c6du;
    h2 ^= h2 >> 12u;
    h2 *= 0x297a2d39u;
    h2 ^= h2 >> 15u;
    fp32 = h2 == 0u ? 1u : h2;
}

bool radcacheTryLookupCascade(World3DTracerGiFrameGpu tf, int3 anchorCell, float3 anchorRelPos, float3 geomNormal,
    uint cascade, out float3 irradiance, out float sampleCount)
{
    irradiance = float3(0.0);
    sampleCount = 0.0;
    if (tf.CacheKeysAndState.Index == 0u)
        return false;

    uint setIdx;
    uint fp32;
    tracer_radcache_key(anchorCell, anchorRelPos, geomNormal, cascade, setIdx, fp32);
    uint baseSlot = setIdx * TRACER_RADCACHE_WAYS;

    [unroll]
    for (uint way = 0u; way < TRACER_RADCACHE_WAYS; ++way)
    {
        uint slot = baseSlot + way;
        uint4 state = gpu_load<uint4>(tf.CacheKeysAndState, slot);
        if (state.x == 0u)
            continue;
        if (state.x == fp32)
        {
            float count = asfloat(state.w);
            if (count < 0.5)
                return false;
            if (tf.CacheFrameIndex > state.y)
                gpu_atomic_max_u32(gpu_offset_bytes(tf.CacheKeysAndState, slot * 16u + 4u), tf.CacheFrameIndex);
            irradiance = gi_rgb9e5_decode(state.z);
            sampleCount = count;
            return true;
        }
    }
    return false;
}

public bool tracer_radcache_lookup(World3DTracerGiFrameGpu tf, int3 anchorCell, float3 anchorRelPos, float3 geomNormal,
    float cameraDist, bool countStats, out float3 irradiance, out float sampleCount)
{
    irradiance = float3(0.0);
    sampleCount = 0.0;
    if ((tf.Flags & TRACER_RADCACHE_FLAG_ENABLED) == 0u || tf.CacheKeysAndState.Index == 0u)
        return false;

    uint cascade = tracer_radcache_select_cascade(cameraDist);
    bool hit = radcacheTryLookupCascade(tf, anchorCell, anchorRelPos, geomNormal, cascade, irradiance, sampleCount);
    if (!hit && cascade + 1u < TRACER_RADCACHE_CASCADE_COUNT)
        hit = radcacheTryLookupCascade(tf, anchorCell, anchorRelPos, geomNormal, cascade + 1u, irradiance, sampleCount);

    if (countStats)
        tracer_radcache_count(tf, hit ? TRACER_RADCACHE_COUNTER_LOOKUP_HITS : TRACER_RADCACHE_COUNTER_LOOKUP_MISSES, 1u);
    return hit;
}

public void tracer_radcache_inject(World3DTracerGiFrameGpu tf, int3 anchorCell, float3 anchorRelPos, float3 geomNormal,
    uint cascade, float3 irradiance, bool countStats)
{
    if ((tf.Flags & TRACER_RADCACHE_FLAG_ENABLED) == 0u || tf.CacheKeysAndState.Index == 0u || tf.CacheAccum.Index == 0u)
        return;
    if (!all(isfinite(irradiance)))
        return;

    uint setIdx;
    uint fp32;
    tracer_radcache_key(anchorCell, anchorRelPos, geomNormal, cascade, setIdx, fp32);
    uint baseSlot = setIdx * TRACER_RADCACHE_WAYS;

    uint matchedSlot = WORLD3D_GI_INVALID_INDEX;
    uint lastUsed = 0u;
    uint emptyMask = 0u;
    [unroll]
    for (uint way = 0u; way < TRACER_RADCACHE_WAYS; ++way)
    {
        uint slot = baseSlot + way;
        uint4 state = gpu_load<uint4>(tf.CacheKeysAndState, slot);
        if (state.x == fp32)
        {
            matchedSlot = slot;
            lastUsed = state.y;
            break;
        }
        if (state.x == 0u)
            emptyMask |= (1u << way);
    }

    if (matchedSlot == WORLD3D_GI_INVALID_INDEX && emptyMask != 0u)
    {
        [unroll]
        for (uint way = 0u; way < TRACER_RADCACHE_WAYS; ++way)
        {
            if ((emptyMask & (1u << way)) == 0u)
                continue;
            uint slot = baseSlot + way;
            uint prev = gpu_atomic_cas_u32(gpu_offset_bytes(tf.CacheKeysAndState, slot * 16u), 0u, fp32);
            if (prev == 0u || prev == fp32)
            {
                matchedSlot = slot;
                lastUsed = 0u;
                break;
            }
        }
    }

    if (matchedSlot == WORLD3D_GI_INVALID_INDEX)
    {
        if (countStats)
            tracer_radcache_count(tf, TRACER_RADCACHE_COUNTER_INSERT_OVERFLOWS, 1u);
        return;
    }

    if (lastUsed < tf.CacheFrameIndex)
        gpu_atomic_max_u32(gpu_offset_bytes(tf.CacheKeysAndState, matchedSlot * 16u + 4u), tf.CacheFrameIndex);

    uint accumByteOffset = matchedSlot * 16u;
    uint existingCount = gpu_load<uint>(gpu_offset_bytes(tf.CacheAccum, accumByteOffset + 12u));
    if (existingCount >= 16384u)
        return;

    uint3 fpRgb = uint3(round(clamp(max(irradiance, float3(0.0)), float3(0.0), float3(32.0)) * TRACER_RADCACHE_FP_SCALE));
    if (fpRgb.x != 0u) gpu_atomic_add_u32(gpu_offset_bytes(tf.CacheAccum, accumByteOffset + 0u), fpRgb.x);
    if (fpRgb.y != 0u) gpu_atomic_add_u32(gpu_offset_bytes(tf.CacheAccum, accumByteOffset + 4u), fpRgb.y);
    if (fpRgb.z != 0u) gpu_atomic_add_u32(gpu_offset_bytes(tf.CacheAccum, accumByteOffset + 8u), fpRgb.z);
    gpu_atomic_add_u32(gpu_offset_bytes(tf.CacheAccum, accumByteOffset + 12u), 1u);
}

public void tracer_radcache_try_enqueue_probe(World3DTracerGiFrameGpu tf, int3 anchorCell, float3 anchorRelPos,
    float3 geomNormal, uint cascade, uint seed)
{
    if ((tf.Flags & TRACER_RADCACHE_FLAG_ENABLED) == 0u || tf.ProbeQueue.Index == 0u || tf.ProbeCounter.Index == 0u)
        return;

    uint approxCount = gpu_load<uint>(tf.ProbeCounter, 0u);
    if (approxCount >= TRACER_RADCACHE_MAX_PROBES)
        return;

    uint setIdx;
    uint fp32;
    tracer_radcache_key(anchorCell, anchorRelPos, geomNormal, cascade, setIdx, fp32);

    uint dedupSlot = 1u + ((setIdx ^ fp32) & (TRACER_RADCACHE_MAX_PROBES - 1u));
    uint prevFrame = gpu_atomic_max_u32(gpu_offset_bytes(tf.ProbeCounter, dedupSlot * 4u), tf.CacheFrameIndex);
    if (prevFrame >= tf.CacheFrameIndex)
        return;

    uint idx = gpu_atomic_add_u32(tf.ProbeCounter, 1u);
    if (idx >= TRACER_RADCACHE_MAX_PROBES)
        return;

    World3DTracerRadCacheProbeGpu probe;
    probe.Position = anchorRelPos;
    probe.Cascade = cascade;
    probe.Normal = geomNormal;
    probe.Seed = seed;
    gpu_store<World3DTracerRadCacheProbeGpu>(tf.ProbeQueue, idx, probe);
}

[shader("compute")]
[numthreads(64, 1, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    TracerRadianceCacheRoot root = gpu_load_root<TracerRadianceCacheRoot>();
    World3DTracerGiFrameGpu tf = gpu_load<World3DTracerGiFrameGpu>(root.TracerFrame, 0u);
    bool collectCounters = (tf.Flags & TRACER_RADCACHE_FLAG_COLLECT_COUNTERS) != 0u;

    if (root.Mode == 0u)
    {
        if (tf.ProbeCounter.Index != 0u && id.x < 1u + TRACER_RADCACHE_MAX_PROBES)
            gpu_store<uint>(tf.ProbeCounter, id.x, 0u);
        if (id.x >= TRACER_RADCACHE_SLOT_COUNT)
            return;
        uint4 zero = uint4(0u, 0u, 0u, 0u);
        gpu_store<uint4>(tf.CacheKeysAndState, id.x, zero);
        gpu_store<uint4>(tf.CacheAccum, id.x, zero);
        return;
    }

    if (root.Mode == 1u)
    {
        if (id.x >= TRACER_RADCACHE_SLOT_COUNT)
            return;

        uint4 state = gpu_load<uint4>(tf.CacheKeysAndState, id.x);
        if (state.x == 0u)
            return;

        uint4 accum = gpu_load<uint4>(tf.CacheAccum, id.x);
        if (accum.w > 0u)
        {
            uint4 zero = uint4(0u, 0u, 0u, 0u);
            gpu_store<uint4>(tf.CacheAccum, id.x, zero);

            float3 newRad = float3(accum.xyz) / (TRACER_RADCACHE_FP_SCALE * float(accum.w));
            float prevCount = asfloat(state.w);
            float3 prevRad = prevCount >= 0.5 ? gi_rgb9e5_decode(state.z) : newRad;
            float3 blended = newRad;
            float sampleWeight = min(float(accum.w), 4.0);
            float nextCount = min(max(tf.CacheEmaMaxSamples, 1.0), sampleWeight);
            if (prevCount >= 0.5)
            {
                float prevLum = gi_luma(prevRad);
                float newLum = gi_luma(newRad);
                float relDiff = abs(newLum - prevLum) / max(0.05, max(prevLum, newLum));
                float colorDiff = length(newRad - prevRad) / max(0.05, max(length(prevRad), length(newRad)));
                float rawShock = smoothstep(0.12, 0.40, max(relDiff, colorDiff));
                float support = newLum < prevLum ? 1.0 : saturate(float(accum.w) / 3.0);
                float shock = rawShock * support;
                float effectiveCount = lerp(prevCount, 0.25, shock);
                nextCount = min(max(tf.CacheEmaMaxSamples, 1.0), effectiveCount + sampleWeight);
                float alpha = max(clamp(tf.CacheMinAlpha, 0.01, 1.0), sampleWeight / nextCount);
                blended = lerp(prevRad, newRad, alpha);
            }
            uint4 nextState = uint4(state.x, tf.CacheFrameIndex, gi_rgb9e5_encode(blended), asuint(nextCount));
            gpu_store<uint4>(tf.CacheKeysAndState, id.x, nextState);

            if (collectCounters)
            {
                tracer_radcache_count(tf, TRACER_RADCACHE_COUNTER_ACTIVE_SLOTS, 1u);
                tracer_radcache_count(tf, TRACER_RADCACHE_COUNTER_INJECTED_SAMPLES, accum.w);
            }
            return;
        }

        uint age = tf.CacheFrameIndex >= state.y ? (tf.CacheFrameIndex - state.y) : 0u;
        if (age > tf.CacheMaxIdleFrames)
        {
            uint4 zero = uint4(0u, 0u, 0u, 0u);
            gpu_store<uint4>(tf.CacheKeysAndState, id.x, zero);
            gpu_store<uint4>(tf.CacheAccum, id.x, zero);
            if (collectCounters)
                tracer_radcache_count(tf, TRACER_RADCACHE_COUNTER_EVICTED, 1u);
            return;
        }

        if (collectCounters)
            tracer_radcache_count(tf, TRACER_RADCACHE_COUNTER_ACTIVE_SLOTS, 1u);
        return;
    }

    if (root.Mode != 2u || (tf.Flags & TRACER_RADCACHE_FLAG_ENABLED) == 0u)
        return;
    if (root.Width == 0u || root.Height == 0u)
        return;

    uint halfW = (root.Width + 1u) >> 1u;
    uint halfH = (root.Height + 1u) >> 1u;
    uint total = halfW * halfH;
    if (id.x >= total)
        return;

    uint gx = id.x % halfW;
    uint gy = id.x / halfW;
    uint phase = root.FrameIndex & 3u;
    uint2 pixel = min(uint2(gx * 2u + (phase & 1u), gy * 2u + ((phase >> 1u) & 1u)),
        uint2(root.Width - 1u, root.Height - 1u));
    int3 coord = int3(pixel, 0);

    float depth = gpu_texture<Texture2D<float>>(root.DepthTex.index).Load(coord);
    if (depth == 0.0)
        return;
    if (root.AlbedoTex.index != WORLD3D_GI_INVALID_INDEX)
    {
        float albedoA = gpu_texture<Texture2D<float4>>(root.AlbedoTex.index).Load(coord).a;
        if (albedoA <= 0.5)
            return;
    }

    float3 incomingIrr = gpu_texture<Texture2D<float4>>(root.GiDiffuseTex.index).Load(coord).rgb;
    if (!all(isfinite(incomingIrr)))
        return;

    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    float2 uv = (float2(pixel) + 0.5) * view.ViewportSizeInvSize.zw;
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    float3 eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);
    float3 anchorRelPos = float3(view.EyeCell.xyz - view.OriginAnchorCell.xyz) * WORLD3D_CELL_SIZE
        + (view.EyeLocalNear.xyz + eyeRelPos);

    float normA = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(coord).a;
    float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(coord).a;
    float3 geomNormal = decodeGeometryNormal(float2(normA, geomY));
    uint cascade = tracer_radcache_select_cascade(length(eyeRelPos));
    tracer_radcache_inject(tf, view.OriginAnchorCell.xyz, anchorRelPos, geomNormal, cascade, incomingIrr, collectCounters);
}
