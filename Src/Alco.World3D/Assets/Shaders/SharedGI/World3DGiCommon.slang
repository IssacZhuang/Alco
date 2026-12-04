#language slang 2025
module World3DGiCommon;

import Core;
import World3DSceneData;
import World3DAtmosphere;

public static const uint WORLD3D_GI_INVALID_INDEX = 0xFFFFFFFFu;
public static const uint WORLD3D_GI_CELL_OFFSET_MASK = 3u;
public static const uint WORLD3D_GI_CELL_SKY = 4u;
public static const uint WORLD3D_GI_CELL_FALLBACK_DIRECT = 8u;
public static const uint WORLD3D_GI_CELL_LOBE_SHIFT = 4u;

public struct World3DSharedGiFrameGpu
{
    public float4 SkyHorizonAndAmbientFloor;
    public float4 SkyZenithAndFrameIndex;
    public GPUTextureId BlueNoiseTex;
    public uint HalfResMode;
    public uint TraceWidth;
    public uint TraceHeight;
    public uint FullWidth;
    public uint FullHeight;
    public float EmissiveBoost;
    public uint Flags;
};

public struct GiHistoryTextures
{
    public GPUTextureId Motion;
    public GPUTextureId Material;
    public GPUTextureId Diffuse;
    public GPUTextureId Specular;
    public GPUTextureId Geometry;
};

public struct GiHistorySample
{
    public float4 diffuse;
    public float4 specular;
    public float roughness;
    public uint carriedFrames;
};

public struct GiHistoryMomentsSample
{
    public float2 moments;
    public float histLen;
};

// Word indices in the optional World3DSsrtgiWork readback.
public enum SsrtgiCounter : uint
{
    Receivers, ScreenReceivers, HemisphereRejected, MarchedRays, FullSurfaceHits, PartialSurfaceHits,
    IneligibleSurfaceHits, FrustumExits, BudgetExits, SkyProofs, SkyHits, HiZLoads, DepthLoads, PlaneTests,
    ScreenFallbackCones, DirectVoxelCones, ClearRays, InvalidRays, OccludedRays, CellAdvances
};

[ForceInline]
public void gi_count_work(GPUBufferView counters, SsrtgiCounter counter, uint count)
{
    if (count != 0u)
        gpu_atomic_add_u32(gpu_offset_bytes(counters, uint(counter) * 4u), count);
}

// RGBA8 receiver history: octahedral shading normal, 14-bit log depth at 1/128 stop,
// and the number of consecutive phases carried on incomplete support. Depth code zero is never reusable.
public float4 gi_pack_receiver(float3 normal, float logDepth, uint carriedFrames)
{
    uint code = uint(round(max(0.0, -logDepth) * 128.0)) + 1u;
    if (code > 0x3fffu)
        return float4(0.0);
    return float4(encodeGeometryNormal(normal), float2(code & 255u, (code >> 8u) | (carriedFrames << 6u)) / 255.0);
}

public bool gi_try_sample_history(GiHistoryTextures tex, uint2 receiver, uint2 size, float logDepth,
    float3 normal, bool packedGeometry, uint maxCarried, out GiHistorySample history)
{
    history = (GiHistorySample)0;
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

/// Reprojects previous GI diffuse/specular alongside SVGF moments (m1, m2, histLen).
public bool gi_try_sample_history_with_moments(GiHistoryTextures tex, GPUTextureId prevMomentsTex,
    uint2 receiver, uint2 size, float logDepth, float3 normal, bool packedGeometry, uint maxCarried,
    out GiHistorySample history, out GiHistoryMomentsSample momentsSample)
{
    history = (GiHistorySample)0;
    momentsSample = (GiHistoryMomentsSample)0;
    int3 p = int3(receiver, 0);
    float4 material = gpu_texture<Texture2D<float4>>(tex.Material.index).Load(p);
    history.roughness = material.g;
    float2 pixel;
    float expected;
    if (!world3d_try_gi_history_position(tex.Motion, receiver, size, material.a, logDepth, pixel, expected))
        return false;
    bool hasMoments = prevMomentsTex.index != WORLD3D_GI_INVALID_INDEX && prevMomentsTex.index != 0u;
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

/// Reprojects previous GI history + moments using geometry normals with a relaxed bilinear slope fallback.
public bool gi_try_sample_history_reblur(GiHistoryTextures tex, GPUTextureId prevMomentsTex,
    uint2 receiver, uint2 size, float logDepth, float3 geomNormal, bool packedGeometry, uint maxCarried,
    out GiHistorySample history, out GiHistoryMomentsSample momentsSample)
{
    history = (GiHistorySample)0;
    momentsSample = (GiHistoryMomentsSample)0;
    int3 p = int3(receiver, 0);
    float4 material = gpu_texture<Texture2D<float4>>(tex.Material.index).Load(p);
    history.roughness = material.g;
    float2 pixel;
    float expected;
    if (!world3d_try_gi_history_position(tex.Motion, receiver, size, material.a, logDepth, pixel, expected))
        return false;
    bool hasMoments = prevMomentsTex.index != WORLD3D_GI_INVALID_INDEX && prevMomentsTex.index != 0u;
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
            if (!world3d_gi_history_geometry_matches(geometry, packedGeometry, expected, geomNormal, maxCarried, age))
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
    {
        history.diffuse = float4(0.0);
        history.specular = float4(0.0);
        history.carriedFrames = 0u;
        momentsSample = (GiHistoryMomentsSample)0;
        sum = 0.0;
        momentsSumWeight = 0.0;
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
                float prevLogDepth;
                float3 prevNormal;
                uint age = 0u;
                bool validGeo;
                if (!packedGeometry)
                {
                    prevLogDepth = geometry.w;
                    prevNormal = geometry.xyz;
                    validGeo = dot(prevNormal, prevNormal) > 0.5;
                }
                else
                {
                    uint2 bytes = uint2(round(geometry.zw * 255.0));
                    uint code = bytes.x | ((bytes.y & 63u) << 8u);
                    age = bytes.y >> 6u;
                    prevLogDepth = -float(code - 1u) / 128.0;
                    prevNormal = decodeGeometryNormal(geometry.xy);
                    validGeo = code > 0u;
                }
                if (!validGeo || age > maxCarried || abs(prevLogDepth - expected) > 0.065 || dot(prevNormal, geomNormal) < 0.82)
                    continue;
                float wTap = w * 0.5;
                history.diffuse += gpu_texture<Texture2D<float4>>(tex.Diffuse.index).Load(tap) * wTap;
                history.specular += gpu_texture<Texture2D<float4>>(tex.Specular.index).Load(tap) * wTap;
                history.carriedFrames = max(history.carriedFrames, age);
                if (hasMoments)
                {
                    float4 momTap = gpu_texture<Texture2D<float4>>(prevMomentsTex.index).Load(tap);
                    momentsSample.moments += momTap.xy * wTap;
                    momentsSample.histLen += momTap.z * wTap;
                    momentsSumWeight += wTap;
                }
                sum += wTap;
            }
        }
        if (sum < 0.125)
            return false;
    }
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
public float3 gi_rgb_to_ycocg(float3 rgb)
{
    float co = rgb.r - rgb.b;
    float t = rgb.b + co * 0.5;
    float cg = rgb.g - t;
    float y = t + cg * 0.5;
    return float3(y, co, cg);
}

[ForceInline]
public float3 gi_ycocg_to_rgb(float3 ycocg)
{
    float t = ycocg.x - ycocg.z * 0.5;
    float g = ycocg.z + t;
    float b = t - ycocg.y * 0.5;
    float r = b + ycocg.y;
    return max(float3(r, g, b), float3(0.0));
}

[ForceInline]
public float gi_luma(float3 rgb)
{
    return dot(max(rgb, float3(0.0)), float3(0.2126, 0.7152, 0.0722));
}

[ForceInline]
public float gi_tonemap_luma(float lum)
{
    float x = max(lum, 0.0);
    return x * rcp(1.0 + x);
}

[ForceInline]
public float3 gi_tonemap_rgb(float3 rgb)
{
    float3 c = max(rgb, float3(0.0));
    float lum = gi_luma(c);
    return c * rcp(1.0 + lum);
}

[ForceInline]
public float3 gi_untonemap_rgb(float3 tm)
{
    float3 c = max(tm, float3(0.0));
    float lum = gi_luma(c);
    return c * rcp(max(1e-3, 1.0 - lum));
}

float giLightingHistoryConfidence(float3 history, float3 current, float3 neighborhoodMin, float3 neighborhoodMax)
{
    // Only radiance outside the current surface's neighborhood is evidence of a lighting change.
    float3 excess = abs(history - clamp(history, neighborhoodMin, neighborhoodMax));
    float3 peak = max(current, history);
    float relativeChange = max(excess.r, max(excess.g, excess.b)) / max(0.08, max(peak.r, max(peak.g, peak.b)));
    return 1.0 - smoothstep(0.12, 0.60, relativeChange);
}

public float gi_specular_horizon(float3 reflection, float3 geometryNormal)
{
    float h = saturate(1.0 + 1.3 * dot(reflection, geometryNormal));
    return h * h;
}

public float gi_specular_retention(float keep, float roughness)
{
    // Cubing retention gives polished reflections three times the convergence rate at any frame interval.
    return lerp(keep * keep * keep, keep, smoothstep(0.12, 0.65, roughness));
}

// The spatial specular alpha is 0 for Only and 1 for Hybrid on every solid tap of a frame.
// Its signed excess carries diffuse sampling noise on exactly the same footprint, never into history.
public float gi_unpack_diffuse_noise(inout float4 specular)
{
    float alpha = saturate(specular.a);
    float noise = saturate(abs(specular.a - alpha));
    specular.a = alpha;
    return noise;
}

public void gi_blend_history(GiHistorySample h, float alpha, bool interleavedDiffuse, float noise,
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
    float diffuseKeep = stableKeep * giLightingHistoryConfidence(h.diffuse.rgb, diffuse.rgb, minD.rgb, maxD.rgb);
    float specularKeep = gi_specular_retention(keep, h.roughness)
        * giLightingHistoryConfidence(h.specular.rgb, specular.rgb, minS.rgb, maxS.rgb);
    float3 padS = max(abs(maxS.rgb - minS.rgb) * 0.35, float3(0.015));
    float4 d = clamp(h.diffuse, minD - padD, maxD + padD);
    float3 s = clamp(h.specular.rgb, minS.rgb - padS, maxS.rgb + padS);
    diffuse = lerp(diffuse, d, float4(float3(diffuseKeep), stableKeep));
    specular.rgb = lerp(specular.rgb, s, specularKeep);
}

[ForceInline]
public uint gi_rgb9e5_encode(float3 rgb)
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
public float3 gi_rgb9e5_decode(uint packed)
{
    if (packed == 0u)
        return float3(0.0);
    int expShared = int((packed >> 27) & 0x1Fu) - 15 - 9;
    float scale = exp2(float(expShared));
    return float3(packed & 0x1FFu, (packed >> 9) & 0x1FFu, (packed >> 18) & 0x1FFu) * scale;
}

[ForceInline]
public uint gi_encode_lobe_bits(uint lobeCount)
{
    if (lobeCount <= 2u) return 1u << WORLD3D_GI_CELL_LOBE_SHIFT;
    if (lobeCount <= 4u) return 2u << WORLD3D_GI_CELL_LOBE_SHIFT;
    return 3u << WORLD3D_GI_CELL_LOBE_SHIFT;
}

[ForceInline]
public uint gi_decode_lobe_count(uint cellCode, uint defaultLobes)
{
    uint code = (cellCode >> WORLD3D_GI_CELL_LOBE_SHIFT) & 3u;
    if (code == 1u) return 2u;
    if (code == 2u) return 4u;
    if (code == 3u) return 8u;
    return defaultLobes;
}

[ForceInline]
public uint gi_oct_pack_u16(float3 dir)
{
    float2 oct = encodeGeometryNormal(normalize(dir));
    uint x = uint(round(saturate(oct.x) * 65535.0));
    uint y = uint(round(saturate(oct.y) * 65535.0));
    return x | (y << 16u);
}

[ForceInline]
public float3 gi_oct_unpack_u16(uint packed)
{
    float2 oct = float2(packed & 0xFFFFu, packed >> 16u) / 65535.0;
    return decodeGeometryNormal(oct);
}

[ForceInline]
public uint gi_octant_bin(float3 dir)
{
    return (dir.x >= 0.0 ? 1u : 0u) | (dir.y >= 0.0 ? 2u : 0u) | (dir.z >= 0.0 ? 4u : 0u);
}

/// Returns the rotation and equal-area radial offset for a trace cell on the submitted frame.
[ForceInline]
public float2 gi_diffuse_screen_phase(uint2 cell, uint frameIndex, float2 noise)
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
[ForceInline]
public float3 gi_sample_diffuse_pair(uint i, uint count, float2 phase, float3 normal, float3 tangent, float3 bitangent)
{
    if (count <= 1u)
    {
        float radiusSq = saturate(phase.y);
        float phi = phase.x * 6.2831853;
        float2 disk = float2(cos(phi), sin(phi)) * sqrt(radiusSq);
        return tangent * disk.x + bitangent * disk.y + normal * sqrt(max(0.0, 1.0 - radiusSq));
    }
    uint pair = i >> 1u;
    float offset = (pair & 1u) == 0u ? phase.y : 1.0 - phase.y;
    float radiusSq = (float(pair) + offset) * (2.0 / float(count));
    float phi = (phase.x + float(pair) * 0.5 + float(pair >> 1u) * 0.25) * 3.14159265;
    float2 disk = float2(cos(phi), sin(phi)) * sqrt(radiusSq);
    disk = (i & 1u) == 0u ? disk : -disk;
    return tangent * disk.x + bitangent * disk.y + normal * sqrt(1.0 - radiusSq);
}

[ForceInline]
public uint gi_pack_clear_residual(float minDistNorm, float residualWeight)
{
    uint m16 = uint(round(saturate(minDistNorm) * 65535.0));
    uint w16 = residualWeight > 0.0 ? max(1u, uint(round(saturate(residualWeight) * 65535.0))) : 0u;
    return m16 | (w16 << 16u);
}

[ForceInline]
public void gi_unpack_clear_residual(uint packed, out float minDistNorm, out float residualWeight)
{
    minDistNorm = float(packed & 0xFFFFu) / 65535.0;
    residualWeight = float(packed >> 16u) / 65535.0;
}

[ForceInline]
public float3 gi_evaluate_sky_fallback(float3 dir, float3 horizon, float3 zenith, float ambientFloor)
{
    float skyWeight = smoothstep(-0.12, 0.08, dir.z);
    float3 skyDir = lerp(horizon, zenith, pow(saturate(dir.z), 0.65)) * skyWeight;
    float3 groundBounce = lerp(float3(0.05, 0.045, 0.04), float3(0.10, 0.12, 0.15), saturate(dir.z * 0.5 + 0.5));
    return skyDir + ambientFloor * groundBounce;
}

/// Aggregates packed per-lobe bounce and visibility results with analytical sky integration and variance estimate.
[ForceInline]
public void gi_resolve_diffuse_lobes(
    GPUBufferView missResults,
    uint baseSlot,
    uint lobeCount,
    float2 screenPhase,
    float3 shadingNormal,
    float3 skyHorizon,
    float3 skyZenith,
    float ambientFloor,
    out float3 diffAccum,
    out float diffuseSkyVis,
    out float diffuseNoise)
{
    float weight = rcp(float(lobeCount));
    float3 n = shadingNormal;
    float3 tangent = n.z > -0.9999 ? float3(1.0 - n.x * n.x / (1.0 + n.z), -n.x * n.y / (1.0 + n.z), -n.x)
        : normalize(cross(float3(0.0, 1.0, 0.0), n));
    float3 bitangent = cross(shadingNormal, tangent);

    diffAccum = float3(0.0);
    float3 sampledSky = float3(0.0);
    float3 visibleSky = float3(0.0);
    float2 secondMoment = float2(0.0);
    const float3 luma = float3(0.2126, 0.7152, 0.0722);
    float visAccum = 0.0;

    for (uint i = 0u; i < lobeCount; ++i)
    {
        uint2 res = gpu_load<uint2>(missResults, baseSlot + i);
        float3 tapRgb = gi_rgb9e5_decode(res.x);
        float tapA = float(res.y & 0xFFFFu) / 65535.0;

        float3 dir = gi_sample_diffuse_pair(i, lobeCount, screenPhase, shadingNormal, tangent, bitangent);
        float3 env = gi_evaluate_sky_fallback(dir, skyHorizon, skyZenith, ambientFloor);

        float2 evidence = float2(dot(tapRgb, luma), tapA);
        secondMoment += evidence * evidence * weight;
        sampledSky += env * weight;
        visibleSky += env * (tapA * weight);
        diffAccum += tapRgb * weight;
        visAccum += tapA * weight;
    }

    float3 sky = world3d_diffuse_environment(shadingNormal.z, skyHorizon, skyZenith, ambientFloor);
    float2 meanEvidence = float2(dot(diffAccum, luma), visAccum);
    float skyLuma = dot(sky, luma);
    float variance = dot(max(0.0, secondMoment - meanEvidence * meanEvidence), float2(1.0, skyLuma * skyLuma));
    diffAccum += sky * saturate(visibleSky / max(sampledSky, 1e-6));
    float mean = max(dot(diffAccum, luma), 0.005);
    diffuseNoise = saturate(4.0 * variance / (float(lobeCount) * mean * mean));
    diffuseSkyVis = saturate(visAccum);
}

/// Roughness-aware indirect specular sky and diffuse approximation used when no dedicated specular tracer ran.
public float3 gi_approximate_specular_fallback(
    float3 reflDir,
    float3 geomNormal,
    float3 diffAccum,
    float diffuseSkyVis,
    float roughness,
    float3 skyHorizon,
    float3 skyZenith,
    float ambientFloor,
    bool applyHorizon)
{
    float skyHorizonW = smoothstep(-0.08 - roughness * 0.25, 0.18 + roughness * 0.65, reflDir.z);
    float3 skyCol = lerp(skyHorizon * 0.65, skyZenith, pow(saturate(reflDir.z), 0.55)) * skyHorizonW;
    float3 groundBounce = lerp(float3(0.04, 0.036, 0.032), float3(0.08, 0.095, 0.12), saturate(reflDir.z * 0.5 + 0.5));
    float skyOcc = saturate(diffuseSkyVis * 1.15);
    skyOcc *= skyOcc;
    float roughSkyAtten = lerp(0.55, 0.18, saturate(roughness));
    float3 skySpec = skyCol * (skyOcc * roughSkyAtten) + ambientFloor * groundBounce * diffuseSkyVis;
    float3 specRadiance = lerp(skySpec, diffAccum, smoothstep(0.35, 0.90, roughness) * 0.85);
    if (applyHorizon)
        specRadiance *= gi_specular_horizon(reflDir, geomNormal);
    return specRadiance;
}
