#language slang 2025
module World3DTracerRadCacheUpdate;

import Core;
import World3DSceneData;
import World3DAtmosphere;
import World3DGiCommon;
import World3DTracerCommon;
import World3DTracerRadianceCache;

static const float RAD_CACHE_DIFFUSE_RETENTION = (1.0 - 0.04) * (20.0 / 21.0);

[GPURoot]
public struct TracerRadCacheUpdateRoot
{
    public GPUBufferView SharedFrame;
    public GPUBufferView TracerFrame;
    public GPUBufferView Views;
    public GPUBufferView Directory;
    public float MaxTraceDistance;
    public uint FrameIndex;
    public uint Reserved0;
    public uint Reserved1;
};

float2 probeHash2(uint seed, uint frameIdx, uint probeIdx)
{
    uint h0 = seed ^ (frameIdx * 0x9e3779b9u) ^ (probeIdx * 0x85ebca6bu);
    h0 ^= h0 >> 16u;
    h0 *= 0x7feb352du;
    h0 ^= h0 >> 15u;
    uint h1 = (seed * 0x2c1b3c6du) ^ (frameIdx * 0xc2b2ae35u) ^ (probeIdx * 0x27d4eb2fu);
    h1 ^= h1 >> 16u;
    h1 *= 0x846ca68bu;
    h1 ^= h1 >> 15u;
    return float2((h0 & 0xFFFFu) + 0.5, (h1 & 0xFFFFu) + 0.5) * (1.0 / 65536.0);
}

[shader("compute")]
[numthreads(64, 1, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    TracerRadCacheUpdateRoot root = gpu_load_root<TracerRadCacheUpdateRoot>();
    World3DTracerGiFrameGpu tf = gpu_load<World3DTracerGiFrameGpu>(root.TracerFrame, 0u);
    if ((tf.Flags & TRACER_RADCACHE_FLAG_ENABLED) == 0u
        || (tf.Flags & TRACER_RADCACHE_FLAG_SECONDARY_BOUNCE) == 0u
        || (tf.Flags & TRACER_RADCACHE_FLAG_HAS_TLAS) == 0u
        || tf.ProbeQueue.Index == 0u
        || tf.ProbeCounter.Index == 0u)
    {
        return;
    }

    uint probeCount = min(gpu_load<uint>(tf.ProbeCounter, 0u), TRACER_RADCACHE_MAX_PROBES);
    if (id.x >= probeCount)
        return;

    World3DTracerRadCacheProbeGpu probe = gpu_load<World3DTracerRadCacheProbeGpu>(tf.ProbeQueue, id.x);
    float nLenSq = dot(probe.Normal, probe.Normal);
    if (nLenSq < 1e-6 || !all(isfinite(probe.Position)))
        return;

    float3 normal = probe.Normal * rsqrt(nLenSq);
    float3 upVec = abs(normal.z) < 0.99 ? float3(0.0, 0.0, 1.0) : float3(1.0, 0.0, 0.0);
    float3 tangent = normalize(cross(upVec, normal));
    float3 bitangent = cross(normal, tangent);

    World3DSharedGiFrameGpu sharedFrame = gpu_load<World3DSharedGiFrameGpu>(root.SharedFrame, 0u);
    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    float3 anchorEyePos = float3(view.EyeCell.xyz - view.OriginAnchorCell.xyz) * WORLD3D_CELL_SIZE
        + view.EyeLocalNear.xyz;

    bool collectCounters = (tf.Flags & TRACER_RADCACHE_FLAG_COLLECT_COUNTERS) != 0u;
    bool enableAlphaMask = (tf.Flags & TRACER_RADCACHE_FLAG_ALPHA_MASK) != 0u;
    uint rayCount = probeCount > 4096u ? 1u : 2u;
    float2 phase = probeHash2(probe.Seed, root.FrameIndex, id.x);
    float3 origin = probe.Position + normal * 0.02;
    float traceDist = min(max(root.MaxTraceDistance, 8.0), 64.0);

    float3 irrAccum = float3(0.0);
    for (uint r = 0u; r < rayCount; ++r)
    {
        float3 dir = gi_sample_diffuse_pair(r, rayCount, phase, normal, tangent, bitangent);
        if (collectCounters)
            tracer_radcache_count(tf, TRACER_RADCACHE_COUNTER_SECONDARY_RAYS, 1u);

        World3DTracerHit hit;
        if (world3d_tracer_trace_closest_gi(root.Directory, origin, dir, 0.004, traceDist, 0.15, enableAlphaMask, hit))
        {
            if (hit.IsBackFace == 0u)
            {
                float3 diffR = RAD_CACHE_DIFFUSE_RETENTION * saturate(hit.Albedo) * (1.0 - hit.Metallic);
                float3 L2 = hit.Emissive * sharedFrame.EmissiveBoost;

                float sunIntensity = tf.SunDirAndIntensity.w;
                if (sunIntensity > 0.0)
                {
                    float3 sunDir = tf.SunDirAndIntensity.xyz;
                    bool isThinFoliage = (hit.Flags & WORLD3D_MATERIAL_DOUBLE_SIDED) != 0u
                        && (hit.Flags & WORLD3D_MATERIAL_ALPHA_MODE_MASK) == 1u;
                    float geomNdotL = dot(hit.GeomNormal, sunDir);
                    float shadeNdotL = saturate(dot(hit.ShadingNormal, sunDir));
                    float sunTerm = 0.0;
                    float3 sunBiasDir = hit.GeomNormal;
                    if (geomNdotL > 0.0)
                    {
                        sunTerm = isThinFoliage ? max(shadeNdotL, geomNdotL * 0.75) : shadeNdotL;
                    }
                    else if (isThinFoliage && geomNdotL < 0.0)
                    {
                        sunTerm = (-geomNdotL) * 0.45;
                        sunBiasDir = -hit.GeomNormal;
                    }

                    if (sunTerm > 0.0)
                    {
                        float sunBias = max(0.008, hit.HitT * 0.0005);
                        float3 sunOrigin = hit.Position + sunBiasDir * sunBias;
                        float sunVis = (enableAlphaMask && isThinFoliage)
                            ? world3d_tracer_trace_gi_visibility_fast(
                                root.Directory,
                                sunOrigin,
                                sunDir,
                                0.002,
                                tf.SunColorAndMaxDistance.w,
                                TRACER_MASK_SUN_SHADOW,
                                true)
                            : world3d_tracer_trace_sun_visibility_opaque(
                                sunOrigin,
                                sunDir,
                                0.002,
                                tf.SunColorAndMaxDistance.w,
                                TRACER_MASK_SUN_SHADOW);
                        L2 += (diffR / WORLD3D_PI) * tf.SunColorAndMaxDistance.rgb * sunIntensity * sunTerm * sunVis;
                    }
                }

                uint lightCount = min(tf.PointLightCount, 16u);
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

                    float win = saturate(1.0 - distSq / radiusSq);
                    win *= win;
                    float atten = win / (distSq + 0.1);
                    L2 += (diffR / WORLD3D_PI) * light.ColorAndIntensity.rgb * light.ColorAndIntensity.w * atten * ndotL;
                }

                float3 cached2 = float3(0.0);
                float cnt2 = 0.0;
                float camDist2 = length(hit.Position - anchorEyePos);
                if (tracer_radcache_lookup(tf, view.OriginAnchorCell.xyz, hit.Position, hit.GeomNormal, camDist2, false, cached2, cnt2))
                    L2 += diffR * cached2 * tf.MultiBounceIntensity;

                irrAccum += L2;
            }
        }
        else
        {
            irrAccum += gi_evaluate_sky_fallback(
                dir,
                sharedFrame.SkyHorizonAndAmbientFloor.rgb,
                sharedFrame.SkyZenithAndFrameIndex.rgb,
                sharedFrame.SkyHorizonAndAmbientFloor.a);
        }
    }

    float3 meanIrr = irrAccum / float(rayCount);
    uint cascade = min(probe.Cascade, TRACER_RADCACHE_CASCADE_COUNT - 1u);
    tracer_radcache_inject(tf, view.OriginAnchorCell.xyz, probe.Position, normal, cascade, meanIrr, collectCounters);
}
