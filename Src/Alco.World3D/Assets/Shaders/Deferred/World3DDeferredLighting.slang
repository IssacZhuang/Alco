#language slang 2025
module World3DDeferredLighting;

import Core;
import SharedSampler;
import World3DSceneData;
import World3DAtmosphere;
import World3DShadowSample;
import World3DLightClusterCommon;
import World3DPointShadowSample;

[GPURoot]
public struct DeferredLightingRoot
{
    public GPUBufferView Views;
    public GPUBufferView ShadowFrame;
    public GPUTextureId Albedo;
    public GPUTextureId Normal;
    public GPUTextureId Material;
    public GPUTextureId Emissive;
    public GPUTextureId Depth;
    public GPUTextureId Hdr;
    public GPUTextureId GiDiffuse; // Resolved irradiance: previous submitted frame in DeferredDirect, current in composite.
    public GPUTextureId GiSpecular;
    public float4 SunDirectionAndIntensity;
    public float4 SunColorAndDiscCosRadius;
    public float4 Atmosphere;
    public float4 Sky;
    public float4 SkyHorizonAndDiscBrightness;
    public float4 SkyZenith;
    public GPUBufferView LocalLighting;
    public GPUTextureId GiRawDiffuse;
    public GPUTextureId MotionVectors;
    public uint GiFlags; // bit 0: composite RasterGI; bit 1: packed transport history; bit 2: usable receiver history.
    public float GiDiffuseScale;
    public float GiSpecularScale;
    public float EmissiveBoost;
    public GPUTextureId BounceSource;   // UAV in the pre-trace direct pass only.
    public GPUTextureId DirectBase;     // SRV in the post-trace composite only.
    public GPUTextureId SsrtgiCoverage; // Optional raw weight on the trace grid.
    public GPUTextureId PreviousGiGeometry; // Nonzero only for compatible submitted diffuse history.
    public GPUTextureId ReceiverOffsets; // UAV only in half-rate DeferredDirect; otherwise 0xffffffff.
    public uint TraceFrameIndex;
    public GPUTextureId BentCones;
    public float BentConeSpecOccScale;
};

// The RGBA8 UNORM albedo attachment is manually sRGB-encoded by the GBuffer pass.
float3 decodeAlbedo(float3 color)
{
    float3 linear = color / 12.92;
    float3 nonlinear = pow((color + 0.055) / 1.055, 2.4);
    return lerp(nonlinear, linear, step(color, float3(0.04045)));
}

float geometrySchlickGGX(float cosine, float k)
{
    return cosine / (cosine * (1.0 - k) + k + 1e-6);
}

// Cook-Torrance GGX, Schlick Fresnel, and energy-weighted Lambert diffuse.
float3 evaluateDirectBrdf(float3 n, float3 v, float3 l, float3 albedo, float metallic, float roughness,
    out float3 diffuseResponse)
{
    diffuseResponse = 0.0;
    float ndotL = saturate(dot(n, l));
    if (ndotL <= 0.0)
        return 0.0;

    float3 halfVector = v + l;
    float3 h = halfVector * rsqrt(max(dot(halfVector, halfVector), 1e-8));
    float ndotV = saturate(dot(n, v));
    float ndotH = saturate(dot(n, h));
    float vdotH = saturate(dot(v, h));

    float3 f0 = lerp(float3(0.04), albedo, metallic);
    float3 fresnel = f0 + (1.0 - f0) * pow(1.0 - vdotH, 5.0);
    float a = roughness * roughness;
    float a2 = a * a;
    float d = ndotH * ndotH * (a2 - 1.0) + 1.0;
    float distribution = a2 / (WORLD3D_PI * d * d + 1e-6);
    float r = roughness + 1.0;
    float k = r * r / 8.0;
    float visibility = geometrySchlickGGX(ndotL, k) * geometrySchlickGGX(ndotV, k);

    float3 specular = distribution * visibility * fresnel / (4.0 * ndotL * ndotV + 1e-6);
    float3 diffuse = (1.0 - fresnel) * (1.0 - metallic) * albedo / WORLD3D_PI;
    diffuseResponse = diffuse * ndotL;
    return (diffuse + specular) * ndotL;
}

float3 envSpecularBrdfApprox(float3 f0, float roughness, float ndotV)
{
    const float4 c0 = float4(-1.0, -0.0275, -0.572, 0.022);
    const float4 c1 = float4(1.0, 0.0425, 1.04, -0.04);
    float4 r = roughness * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28 * ndotV)) * r.x + r.y;
    float2 ab = float2(-1.04, 1.04) * a004 + r.zw;
    return f0 * ab.x + ab.y;
}

// Inline the root-bearing helper at each call site; the fused path has no bounce accumulator or per-light GI flag test.
[ForceInline]
float3 evaluateDirect<let collectBounce : bool>(DeferredLightingRoot root, float sunVisibility, uint2 pixel,
    float viewDepth, float3 eyeRelPos, float3 n, float3 geometryNormal, float3 v, float3 albedo, float2 mr,
    out float3 bounce)
{
    float3 diffuse;
    float3 sun = evaluateDirectBrdf(n, v, root.SunDirectionAndIntensity.xyz, albedo, mr.x, mr.y, diffuse)
        * root.SunColorAndDiscCosRadius.xyz * root.SunDirectionAndIntensity.w * sunVisibility;
    bounce = collectBounce ? diffuse * root.SunColorAndDiscCosRadius.xyz * root.SunDirectionAndIntensity.w * sunVisibility : 0.0;
    if (root.LocalLighting.Index == 0u)
        return sun;

    World3DLocalLightingFrameGpu localLighting = gpu_load<World3DLocalLightingFrameGpu>(root.LocalLighting);
    float3 sum = 0.0;
    World3DLightClusterIterator iterator = world3d_begin_local_lights(localLighting.Clusters, pixel, viewDepth);
    World3DClusterLightGpu light;
    while (world3d_try_next_local_light(localLighting.Clusters, iterator, light))
    {
        float3 delta = light.EyeRelativePositionAndRadius.xyz - eyeRelPos;
        float distSq = dot(delta, delta);
        float radius = light.EyeRelativePositionAndRadius.w;
        float radiusSq = radius * radius;
        if (distSq >= radiusSq)
            continue;

        float3 l = delta * rsqrt(max(distSq, 1e-6));
        if (dot(n, l) <= 0.0)
            continue;

        float visibility = world3d_point_shadow_visibility(localLighting.PointShadows, light.ShadowIndexPlusOne, -delta,
            geometryNormal, light.SourceRadius);
        float win = saturate(1.0 - distSq / radiusSq);
        win *= win;
        float atten = win / (distSq + 0.1);
        float3 radiance = light.ColorAndIntensity.rgb * light.ColorAndIntensity.w * atten * visibility;
        sum += evaluateDirectBrdf(n, v, l, albedo, mr.x, mr.y, diffuse) * radiance;
        if (collectBounce && light.AffectsGI != 0u)
            bounce += diffuse * radiance;
    }
    return sun + sum;
}

float4 loadGBuffer(GPUTextureId id, int3 pixel)
{
    Texture2D<float4> texture = gpu_texture<Texture2D<float4>>(id.index);
    return texture.Load(pixel);
}

// History stores the cosine-weighted incoming diffuse signal (irradiance / pi), not shaded scene color.
[ForceInline]
float3 reflectedDiffuseHistory(DeferredLightingRoot root, uint2 pixel, uint2 size, float depth, float3 normal,
    float3 albedo, float4 material)
{
    // Cosine-averaged Schlick transmission for dielectric F0 = 0.04. Even white diffuse returns less than one.
    const float diffuseRetention = (1.0 - 0.04) * (20.0 / 21.0);
    float3 reflectance = diffuseRetention * saturate(albedo) * (1.0 - material.x) * material.z;
    if (root.PreviousGiGeometry.index == 0u || !any(reflectance > 0.0))
        return 0.0;

    float2 previousPixel;
    float expectedLogDepth;
    if (!world3d_try_gi_history_position(root.MotionVectors, pixel, size, material.a, log2(depth), previousPixel, expectedLogDepth))
        return 0.0;
    // One validated point tap of the resolved signal; never filter across an edge or feed a carried hole back into transport.
    int3 tap = int3(floor(previousPixel + 0.5), 0);
    float4 geometry = loadGBuffer(root.PreviousGiGeometry, tap);
    uint carriedFrames;
    if (!world3d_gi_history_geometry_matches(geometry, (root.GiFlags & 2u) != 0u, expectedLogDepth, normal, 0u, carriedFrames))
        return 0.0;
    float3 incoming = loadGBuffer(root.GiDiffuse, tap).rgb;
    return all(isfinite(incoming)) ? max(incoming, 0.0) * reflectance : float3(0.0);
}

float3 cascadeDebugColor(int cascadeIndex)
{
    if (cascadeIndex == 0) return float3(0.15, 0.85, 0.25);
    if (cascadeIndex == 1) return float3(0.95, 0.85, 0.15);
    if (cascadeIndex == 2) return float3(0.95, 0.45, 0.10);
    if (cascadeIndex == 3) return float3(0.90, 0.15, 0.20);
    if (cascadeIndex == 4) return float3(0.80, 0.20, 0.90);
    return float3(0.20, 0.70, 0.95);
}

// Views 1..4 must use the exact shadow evaluation that lit the surface, including in split mode.
float3 shadowDebugColor(uint debugView, World3DShadowEval shadow)
{
    if (debugView == 1u)
        return cascadeDebugColor(shadow.CascadeIndex) * (0.35 + 0.65 * shadow.Visibility);
    if (debugView == 2u)
        return shadow.Visibility;
    if (debugView == 3u)
    {
        float3 color = shadow.MinMaxState == 1u ? float3(0.15, 0.85, 0.25)
            : (shadow.MinMaxState == 2u ? float3(0.90, 0.15, 0.15)
            : (shadow.MinMaxState == 3u ? float3(0.95, 0.85, 0.15) : float3(0.25, 0.35, 0.65)));
        return color * (0.4 + 0.6 * shadow.Visibility);
    }
    return lerp(float3(0.15, 0.70, 0.30), float3(0.90, 0.30, 0.85), shadow.FarBlendWeight)
        * (0.4 + 0.6 * shadow.Visibility);
}

float3 synthesizeSpecularFallback(float3 reflDir, float3 geomNormal, float3 diffAccum, float diffuseSkyVis,
    float roughness, float3 skyHorizon, float3 skyZenith, float ambientFloor)
{
    float skyHorizonW = smoothstep(-0.08 - roughness * 0.25, 0.18 + roughness * 0.65, reflDir.z);
    float3 skyCol = lerp(skyHorizon * 0.65, skyZenith, pow(saturate(reflDir.z), 0.55)) * skyHorizonW;
    float3 groundBounce = lerp(float3(0.04, 0.036, 0.032), float3(0.08, 0.095, 0.12), saturate(reflDir.z * 0.5 + 0.5));
    float skyOcc = saturate(diffuseSkyVis * 1.15);
    skyOcc *= skyOcc;
    float roughSkyAtten = lerp(0.55, 0.18, saturate(roughness));
    float3 skySpec = skyCol * (skyOcc * roughSkyAtten) + ambientFloor * groundBounce * diffuseSkyVis;
    float3 specRadiance = lerp(skySpec, diffAccum, smoothstep(0.35, 0.90, roughness) * 0.85);
    float h = saturate(1.0 + 1.3 * dot(reflDir, geomNormal));
    return specRadiance * (h * h);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void MainCS(uint3 id : SV_DispatchThreadID)
{
    DeferredLightingRoot root = gpu_load_root<DeferredLightingRoot>();
    World3DView view = gpu_load<World3DView>(root.Views, 0);
    uint2 fullSize = uint2(view.ViewportSizeInvSize.xy);
    if (any(id.xy >= fullSize))
        return;

    int3 pixel = int3(id.xy, 0);
    Texture2D<float> depthTexture = gpu_texture<Texture2D<float>>(root.Depth.index);
    if (root.ReceiverOffsets.index != 0xffffffffu && all((id.xy & 1u) == 0u))
    {
        // The even corner owns the block, even when that corner is sky or the last row/column is clipped.
        World3DDiffuseReceiverHistory history = { root.PreviousGiGeometry, root.MotionVectors, root.Material, root.Normal };
        if ((root.GiFlags & 4u) == 0u)
            history.geometry.index = 0xffffffffu;
        float selectedDepth;
        uint2 p = world3d_select_diffuse_receiver(depthTexture, shared_sampler_nearest_clamp(), id.xy >> 1u,
            root.TraceFrameIndex, fullSize, view.ViewportSizeInvSize.zw, history, selectedDepth);
        gpu_texture<RWTexture2D<uint>>(root.ReceiverOffsets.index)[id.xy >> 1u] = world3d_receiver_offset(p);
    }
    float depth = depthTexture.Load(pixel);
    RWTexture2D<float4> hdr = gpu_texture<RWTexture2D<float4>>(root.Hdr.index);
    bool directStage = root.BounceSource.index != 0u;
    if (!directStage && root.MotionVectors.index != 0u)
    {
        Texture2D<float2> motion = gpu_texture<Texture2D<float2>>(root.MotionVectors.index);
        float2 pixels = motion.Load(pixel) * view.ViewportSizeInvSize.xy;
        float2 color = saturate(0.5 + pixels / 8.0);
        hdr[id.xy] = depth > 0.0 ? float4(color, 0.5, 1.0) : float4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    bool useDirectBase = root.DirectBase.index != 0u;
    World3DShadowFrameGpu shadowFrame = gpu_load<World3DShadowFrameGpu>(root.ShadowFrame, 0);
    // Trace always consumes physical radiance, never a diagnostic color.
    uint debugView = directStage ? 0u : shadowFrame.DebugView;
    bool shadowDebug = shadowFrame.DebugView >= 1u && shadowFrame.DebugView <= 4u;
    if (debugView == 15u)
    {
        float weight = 0.0;
        if (depth > 0.0 && root.SsrtgiCoverage.index != 0u)
        {
            Texture2D<float> coverage = gpu_texture<Texture2D<float>>(root.SsrtgiCoverage.index);
            uint2 traceSize;
            coverage.GetDimensions(traceSize.x, traceSize.y);
            uint2 tracePixel = all(traceSize == fullSize) ? id.xy : id.xy / 2u;
            weight = saturate(coverage.Load(int3(tracePixel, 0)));
        }
        hdr[id.xy] = float4(weight.xxx, 1.0);
        return;
    }
    if (debugView == 16u)
    {
        float3 col = float3(0.0);
        if (depth > 0.0 && root.BentCones.index != 0u && root.BentCones.index != 0xffffffffu)
        {
            float4 bc = loadGBuffer(root.BentCones, pixel);
            col = bc.rgb * bc.a;
        }
        hdr[id.xy] = float4(col, 1.0);
        return;
    }

    float2 uv = (float2(id.xy) + 0.5) * view.ViewportSizeInvSize.zw;
    if (debugView == 5u && (shadowFrame.Flags & WORLD3D_SHADOW_FLAG_HIZ_ACTIVE) != 0u && shadowFrame.HiZTex.index != 0u)
    {
        Texture2D<float2> hizTex = gpu_texture<Texture2D<float2>>(shadowFrame.HiZTex.index);
        float2 hz = hizTex.SampleLevel(shared_sampler_nearest_clamp(), uv, 0.0);
        hdr[id.xy] = float4(saturate(hz.r * 16.0), saturate(hz.g * 16.0), depth > 0.0 ? 0.15 : 0.0, 1.0);
        return;
    }

    if (debugView == 6u && (shadowFrame.Flags & WORLD3D_SHADOW_FLAG_RSM_ACTIVE) != 0u && shadowFrame.RsmFluxTex.index != 0u)
    {
        Texture2D<float4> rsmTex = gpu_texture<Texture2D<float4>>(shadowFrame.RsmFluxTex.index);
        hdr[id.xy] = float4(rsmTex.SampleLevel(shared_sampler_linear_clamp(), uv, 0.0).rgb, 1.0);
        return;
    }

    if (depth == 0.0 && (debugView == 7u || debugView == 8u || debugView == 10u))
    {
        hdr[id.xy] = float4(0.0, 0.0, 0.0, 1.0);
        return;
    }
    if (useDirectBase && (depth == 0.0 || shadowDebug))
    {
        hdr[id.xy] = loadGBuffer(root.DirectBase, pixel);
        return;
    }

    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    float3 ray = normalize(eyeRelativeH.xyz);
    if (depth == 0.0)
    {
        if (directStage)
            gpu_texture<RWTexture2D<float4>>(root.BounceSource.index)[id.xy] = 0.0;
        float3 sky = world3d_sky_color(ray, root.SunDirectionAndIntensity.xyz, root.Atmosphere, root.Sky,
            root.SunColorAndDiscCosRadius.xyz, root.SunColorAndDiscCosRadius.w, root.SkyHorizonAndDiscBrightness.w);
        hdr[id.xy] = float4(sky, 1.0);
        return;
    }

    bool giActive = (root.GiFlags & 1u) != 0u && root.GiDiffuse.index != 0u;
    float4 giDiff = float4(0.0, 0.0, 0.0, 1.0);
    float4 giSpec = float4(0.0);
    if (giActive && !shadowDebug)
    {
        giDiff = loadGBuffer(root.GiDiffuse, pixel);
        if ((root.GiFlags & 8u) != 0u)
        {
            float4 nSamp = loadGBuffer(root.Normal, pixel);
            float3 nSpec = normalize(nSamp.xyz * 2.0 - 1.0);
            float gY = loadGBuffer(root.Emissive, pixel).a;
            float3 gNorm = decodeGeometryNormal(float2(nSamp.a, gY));
            float rough = clamp(loadGBuffer(root.Material, pixel).y, 0.02, 1.0);
            float3 rDir = reflect(ray, nSpec);
            if (dot(rDir, gNorm) < 0.0)
                rDir = normalize(rDir - gNorm * dot(rDir, gNorm) + gNorm * 0.05);
            giSpec = float4(synthesizeSpecularFallback(rDir, gNorm, giDiff.rgb, giDiff.a, rough,
                root.SkyHorizonAndDiscBrightness.xyz, root.SkyZenith.xyz, root.Sky.w), 1.0);
        }
        else if (root.GiSpecular.index != 0u)
        {
            giSpec = loadGBuffer(root.GiSpecular, pixel);
        }
    }

    if (debugView == 7u)
    {
        hdr[id.xy] = float4(giActive ? giDiff.rgb * root.GiDiffuseScale : float3(0.0), 1.0);
        return;
    }
    if (debugView == 8u)
    {
        hdr[id.xy] = float4(giActive ? giSpec.rgb * root.GiSpecularScale : float3(0.0), 1.0);
        return;
    }
    if (debugView == 9u)
    {
        hdr[id.xy] = float4(float3(giActive ? giDiff.a : 1.0), 1.0);
        return;
    }
    if (debugView == 10u)
    {
        float3 rawDiff = (giActive && root.GiRawDiffuse.index != 0u)
            ? gpu_texture<Texture2D<float4>>(root.GiRawDiffuse.index).SampleLevel(shared_sampler_linear_clamp(), uv, 0.0).rgb
            : float3(0.0);
        hdr[id.xy] = float4(rawDiff * root.GiDiffuseScale, 1.0);
        return;
    }

    float4 normalSample = loadGBuffer(root.Normal, pixel);
    float4 albedoSample = loadGBuffer(root.Albedo, pixel);
    float3 albedo = decodeAlbedo(albedoSample.rgb);
    float3 n = normalize(normalSample.xyz * 2.0 - 1.0);
    float4 material = loadGBuffer(root.Material, pixel);
    float3 v = -ray;
    float3 direct;
    float3 emissive = 0.0;
    if (useDirectBase)
    {
        direct = loadGBuffer(root.DirectBase, pixel).rgb; // Already includes the visible emissive term.
    }
    else
    {
        float4 emissiveSample = loadGBuffer(root.Emissive, pixel);
        emissive = emissiveSample.rgb;
        float3 geometryNormal = decodeGeometryNormal(float2(normalSample.a, emissiveSample.a));
        float3 eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);
        World3DShadowEval shadow;
        if ((shadowFrame.Flags & WORLD3D_SHADOW_FLAG_RT_SUN_SHADOW) != 0u)
        {
            shadow.CascadeIndex = 0;
            shadow.MinMaxState = 0u;
            shadow.FarBlendWeight = 0.0;
            float cloudShadow = world3d_sample_cloud_shadow(shadowFrame, view, eyeRelPos);
            if ((shadowFrame.Flags & WORLD3D_SHADOW_FLAG_ENABLED) != 0u
                && shadowFrame.RtSunShadowTex.index != 0u && shadowFrame.RtSunShadowTex.index != 0xffffffffu)
            {
                shadow.Visibility = gpu_texture<Texture2D<float>>(shadowFrame.RtSunShadowTex.index).Load(pixel) * cloudShadow;
            }
            else
            {
                shadow.Visibility = cloudShadow;
            }
        }
        else
        {
            shadow = world3d_evaluate_sun_shadow(shadowFrame, view, eyeRelPos, geometryNormal);
        }
        float3 bounce;
        if (directStage)
        {
            direct = evaluateDirect<true>(root, shadow.Visibility, id.xy, view.EyeLocalNear.w / depth,
                eyeRelPos, n, geometryNormal, v, albedo, material.xy, bounce);
            float4 source = 0.0;
            if (albedoSample.a > 0.5)
            {
                bounce += reflectedDiffuseHistory(root, id.xy, fullSize, depth, n, albedo, material);
                source = float4(bounce + emissive * root.EmissiveBoost, 1.0);
            }
            source.a = world3d_diffuse_source_alpha(depthTexture, shared_sampler_nearest_clamp(), pixel.xy,
                int2(fullSize), view.ViewportSizeInvSize.zw, depth, source.a);
            gpu_texture<RWTexture2D<float4>>(root.BounceSource.index)[id.xy] = source;
            // Only the display base can carry a shadow diagnostic; the trace source above stays physical.
            hdr[id.xy] = float4(shadowDebug ? shadowDebugColor(shadowFrame.DebugView, shadow) : direct + emissive, 1.0);
            return;
        }
        if (shadowDebug)
        {
            hdr[id.xy] = float4(shadowDebugColor(debugView, shadow), 1.0);
            return;
        }
        direct = evaluateDirect<false>(root, shadow.Visibility, id.xy, view.EyeLocalNear.w / depth,
            eyeRelPos, n, geometryNormal, v, albedo, material.xy, bounce);
    }

    float3 indirect;
    if (giActive)
    {
        float roughness = clamp(material.y, 0.02, 1.0);
        float ndotV = saturate(dot(n, v));
        float3 f0 = lerp(float3(0.04), albedo, material.x);
        float3 envBrdf = envSpecularBrdfApprox(f0, roughness, ndotV);
        float3 kD = (1.0 - saturate(envBrdf)) * (1.0 - material.x);
        float3 giDiffuseTerm = giDiff.rgb * root.GiDiffuseScale * albedo * kD * material.z;
        float specOcc = 1.0;
        if (root.BentConeSpecOccScale > 0.0 && root.BentCones.index != 0u && root.BentCones.index != 0xffffffffu)
        {
            float4 bc = loadGBuffer(root.BentCones, pixel);
            float3 bentNormal = normalize(bc.rgb * 2.0 - 1.0);
            specOcc = world3d_bent_specular_occlusion(reflect(-v, n), bentNormal, bc.a, roughness, root.BentConeSpecOccScale);
        }
        float3 giSpecularTerm = giSpec.rgb * root.GiSpecularScale * envBrdf * material.z * specOcc;
        indirect = giDiffuseTerm + giSpecularTerm;
    }
    else
    {
        indirect = world3d_diffuse_environment(n.z, root.SkyHorizonAndDiscBrightness.xyz, root.SkyZenith.xyz, root.Sky.w)
            * albedo * (1.0 - material.x) * material.z;
    }
    hdr[id.xy] = float4(direct + indirect + emissive, 1.0);
}
