#language slang 2025
module World3DRtSunShadow;

import Core;
import World3DSceneData;
import World3DTracerCommon;
import World3DNormalCone;

[GPURoot]
public struct RtSunShadowRoot
{
    public GPUBufferView Directory;
    public GPUBufferView Views;
    public GPUBufferView Counters;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId NormalConeTex;
    public GPUTextureId RawShadowTex;
    public GPUTextureId TileMetaTex;
    public float4 SunDirAndTanRadius;
    public uint Width;
    public uint Height;
    public uint TileWidth;
    public uint TileHeight;
    public uint Mode;               // 0 = Pass 1 (Coarse Probe), 1 = Pass 2 (Penumbra Refine)
    public uint SampleCount;
    public uint SampleOffset;
    public uint Flags;              // bit 0 = HasTlas, bit 1 = EnableAlphaMask, bit 2 = EnableNormalConeCull, bit 3 = ShadowsEnabled
    public uint FrameIndex;
    public float MaxDistance;
    public float SunAngularRadiusRad;
    public uint TotalSamples;
};

static const uint TILE_SKIP = 0u;
static const uint TILE_UNIFORM_LIT = 1u;
static const uint TILE_UNIFORM_SHADOW = 2u;
static const uint TILE_MIXED = 3u;

groupshared uint sHasLit;
groupshared uint sHasShadow;
groupshared uint sNeedsRefine;

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID, uint lane : SV_GroupIndex)
{
    RtSunShadowRoot root = gpu_load_root<RtSunShadowRoot>();
    uint2 pixel = gid.xy * 8u + tid.xy;
    bool inBounds = pixel.x < root.Width && pixel.y < root.Height;

    RWTexture2D<float2> rawTex = gpu_texture<RWTexture2D<float2>>(root.RawShadowTex.index);

    bool shadowsEnabled = (root.Flags & 8u) != 0u;
    bool hasTlas = (root.Flags & 1u) != 0u;
    bool alphaMask = (root.Flags & 2u) != 0u;
    bool normalConeCull = (root.Flags & 4u) != 0u;
    float3 sunDir = normalize(root.SunDirAndTanRadius.xyz);

    if (root.Mode == 0u)
    {
        RWTexture2D<uint> tileMetaOut = gpu_texture<RWTexture2D<uint>>(root.TileMetaTex.index);
        if (lane == 0u)
        {
            sHasLit = 0u;
            sHasShadow = 0u;
            sNeedsRefine = 1u;

            if (!shadowsEnabled || !hasTlas || sunDir.z <= 0.002)
            {
                sNeedsRefine = 0u;
                if (gid.x < root.TileWidth && gid.y < root.TileHeight)
                    tileMetaOut[gid.xy] = TILE_SKIP;
            }
            else if (normalConeCull && gid.x < root.TileWidth && gid.y < root.TileHeight)
            {
                float4 cone = gpu_texture<Texture2D<float4>>(root.NormalConeTex.index).Load(int3(int2(gid.xy), 0));
                if (!any(cone.xyz != 0.0) || world3d_normal_cone_is_backfacing(cone, sunDir, root.SunAngularRadiusRad))
                {
                    sNeedsRefine = 0u;
                    tileMetaOut[gid.xy] = TILE_SKIP;
                }
            }
        }
        GroupMemoryBarrierWithGroupSync();

        if (sNeedsRefine == 0u)
        {
            if (inBounds)
            {
                float fallbackVis = (!shadowsEnabled || !hasTlas) ? 1.0 : 0.0;
                rawTex[pixel] = float2(fallbackVis, 0.0);
            }
            return;
        }

        float depth = inBounds ? gpu_texture<Texture2D<float>>(root.DepthTex.index).Load(int3(int2(pixel), 0)) : 0.0;
        if (inBounds && depth > 0.0)
        {
            World3DView view = gpu_load<World3DView>(root.Views, 0u);
            float2 uv = (float2(pixel) + 0.5) * view.ViewportSizeInvSize.zw;
            float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
            float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
            float3 eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);

            float4 normSample = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(int3(int2(pixel), 0));
            float4 emisSample = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(int3(int2(pixel), 0));
            float3 nShade = normalize(normSample.xyz * 2.0 - 1.0);
            float3 nGeom = decodeGeometryNormal(float2(normSample.a, emisSample.a));

            if (dot(nGeom, sunDir) <= 0.0 && dot(nShade, sunDir) <= 0.0)
            {
                rawTex[pixel] = float2(0.0, 0.0);
                InterlockedOr(sHasShadow, 1u);
            }
            else
            {
                float3 anchorPos = world3d_tracer_anchor_relative_pos(view, eyeRelPos);
                float viewDist = max(length(eyeRelPos), 1.0);
                float selfMaxT = max(0.10, viewDist * 0.010);
                float selfPlaneEps = max(0.002, viewDist * 0.0003);
                float3 origin = world3d_tracer_sun_ray_origin(view, eyeRelPos, nGeom, sunDir);
                float tanR = root.SunDirAndTanRadius.w;
                float tMax = max(root.MaxDistance, 1.0);
                uint rayMask = TRACER_MASK_SUN_SHADOW;

                float visSum = 0.0;
                float minBlocker = 1e20;
                uint samples = max(root.SampleCount, 1u);
                for (uint s = 0u; s < samples; ++s)
                {
                    float3 rayDir = world3d_tracer_sun_disc_dir(
                        sunDir, tanR, pixel, root.FrameIndex, root.SampleOffset + s, max(root.TotalSamples, samples));
                    float hitT;
                    if (world3d_tracer_trace_sun_closest(
                            root.Directory, origin, rayDir, 0.001, tMax, rayMask, alphaMask,
                            anchorPos, selfMaxT, selfPlaneEps, hitT))
                    {
                        minBlocker = min(minBlocker, hitT);
                    }
                    else
                    {
                        visSum += 1.0;
                    }
                }

                float vis = visSum / float(samples);
                float blockerOut = minBlocker < 1e19 ? minBlocker : 0.0;
                rawTex[pixel] = float2(vis, blockerOut);

                if (vis > 0.01)
                    InterlockedOr(sHasLit, 1u);
                if (vis < 0.99)
                    InterlockedOr(sHasShadow, 1u);
            }
        }
        else if (inBounds)
        {
            rawTex[pixel] = float2(1.0, 0.0);
        }

        GroupMemoryBarrierWithGroupSync();
        if (lane == 0u && gid.x < root.TileWidth && gid.y < root.TileHeight)
        {
            uint meta = TILE_SKIP;
            if (sHasLit != 0u && sHasShadow != 0u)
                meta = TILE_MIXED;
            else if (sHasShadow != 0u)
                meta = TILE_UNIFORM_SHADOW;
            else if (sHasLit != 0u)
                meta = TILE_UNIFORM_LIT;
            tileMetaOut[gid.xy] = meta;
        }
        return;
    }

    // Mode 1: Pass 2 penumbra refinement on mixed or neighbor-transition tiles.
    if (root.SampleCount == 0u || !shadowsEnabled || !hasTlas || sunDir.z <= 0.002)
        return;

    if (lane == 0u)
    {
        sNeedsRefine = 0u;
        if (gid.x < root.TileWidth && gid.y < root.TileHeight)
        {
            Texture2D<uint> tileMetaIn = gpu_texture<Texture2D<uint>>(root.TileMetaTex.index);
            uint center = tileMetaIn.Load(int3(int2(gid.xy), 0));
            if (center == TILE_MIXED)
            {
                sNeedsRefine = 1u;
            }
            else if (center != TILE_SKIP)
            {
                bool seenLit = (center == TILE_UNIFORM_LIT);
                bool seenShadow = (center == TILE_UNIFORM_SHADOW);
                [unroll]
                for (int dy = -1; dy <= 1; ++dy)
                {
                    [unroll]
                    for (int dx = -1; dx <= 1; ++dx)
                    {
                        int2 tc = int2(gid.xy) + int2(dx, dy);
                        if (tc.x < 0 || tc.y < 0 || tc.x >= int(root.TileWidth) || tc.y >= int(root.TileHeight))
                            continue;
                        uint m = tileMetaIn.Load(int3(tc, 0));
                        if (m == TILE_UNIFORM_LIT || m == TILE_MIXED) seenLit = true;
                        if (m == TILE_UNIFORM_SHADOW || m == TILE_MIXED) seenShadow = true;
                    }
                }
                if (seenLit && seenShadow)
                    sNeedsRefine = 1u;
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();

    if (sNeedsRefine == 0u || !inBounds)
        return;

    float depth = gpu_texture<Texture2D<float>>(root.DepthTex.index).Load(int3(int2(pixel), 0));
    if (depth <= 0.0)
        return;

    float4 normSample = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(int3(int2(pixel), 0));
    float4 emisSample = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(int3(int2(pixel), 0));
    float3 nShade = normalize(normSample.xyz * 2.0 - 1.0);
    float3 nGeom = decodeGeometryNormal(float2(normSample.a, emisSample.a));
    if (dot(nGeom, sunDir) <= 0.0 && dot(nShade, sunDir) <= 0.0)
        return;

    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    float2 uv = (float2(pixel) + 0.5) * view.ViewportSizeInvSize.zw;
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    float3 eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);

    float3 anchorPos = world3d_tracer_anchor_relative_pos(view, eyeRelPos);
    float viewDist = max(length(eyeRelPos), 1.0);
    float selfMaxT = max(0.10, viewDist * 0.010);
    float selfPlaneEps = max(0.002, viewDist * 0.0003);
    float3 origin = world3d_tracer_sun_ray_origin(view, eyeRelPos, nGeom, sunDir);
    float tanR = root.SunDirAndTanRadius.w;
    float tMax = max(root.MaxDistance, 1.0);
    uint rayMask = TRACER_MASK_SUN_SHADOW;

    float2 prevRaw = rawTex[pixel];
    float prevCount = float(max(root.SampleOffset, 1u));
    float visSum = prevRaw.x * prevCount;
    float minBlocker = prevRaw.y > 0.0 ? prevRaw.y : 1e20;

    uint extra = root.SampleCount;
    for (uint s = 0u; s < extra; ++s)
    {
        float3 rayDir = world3d_tracer_sun_disc_dir(
            sunDir, tanR, pixel, root.FrameIndex, root.SampleOffset + s, max(root.TotalSamples, root.SampleOffset + extra));
        float hitT;
        if (world3d_tracer_trace_sun_closest(
                root.Directory, origin, rayDir, 0.001, tMax, rayMask, alphaMask,
                anchorPos, selfMaxT, selfPlaneEps, hitT))
            minBlocker = min(minBlocker, hitT);
        else
            visSum += 1.0;
    }

    float mergedVis = visSum / (prevCount + float(extra));
    float blockerOut = minBlocker < 1e19 ? minBlocker : 0.0;
    rawTex[pixel] = float2(mergedVis, blockerOut);
}
