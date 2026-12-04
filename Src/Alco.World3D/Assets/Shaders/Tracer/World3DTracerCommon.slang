#language slang 2025
module World3DTracerCommon;

import Core;
import World3DSceneData;
import World3DAtmosphere;

public static const uint TRACER_MASK_OPAQUE_STATIC = 0x01u;
public static const uint TRACER_MASK_ALPHA_MASK = 0x02u;
public static const uint TRACER_MASK_DYNAMIC = 0x04u;
public static const uint TRACER_MASK_FAR_PROXY = 0x08u;
public static const uint TRACER_MASK_GI = 0x10u;
public static const uint TRACER_MASK_SUN_SHADOW = 0x0Fu;

public struct World3DTracerHit
{
    public float3 Position;
    public float HitT;
    public float3 ShadingNormal;
    public float Metallic;
    public float3 GeomNormal;
    public float Roughness;
    public float3 Albedo;
    public uint Flags;
    public float3 Emissive;
    public uint IsBackFace;
};

[ForceInline]
public float3 world3d_tracer_anchor_relative_pos(World3DView view, float3 eyeRelPos)
{
    return float3(view.EyeCell.xyz - view.OriginAnchorCell.xyz) * WORLD3D_CELL_SIZE
        + (view.EyeLocalNear.xyz + eyeRelPos);
}

[ForceInline]
public float3 world3d_tracer_sun_ray_origin(World3DView view, float3 eyeRelPos, float3 geometryNormal, float3 sunDir)
{
    float3 anchorPos = world3d_tracer_anchor_relative_pos(view, eyeRelPos);
    float rawViewDist = length(eyeRelPos);
    float viewDist = max(rawViewDist, 1.0);
    float3 viewDir = rawViewDist > 1e-4 ? (-eyeRelPos / rawViewDist) : geometryNormal;
    float normalBias = max(0.001, viewDist * 0.00025);
    float viewBias = max(0.0015, viewDist * 0.0003);
    return anchorPos + geometryNormal * normalBias + viewDir * viewBias + sunDir * (normalBias * 0.25);
}

[ForceInline]
public float3 world3d_tracer_gi_ray_origin(float3 anchorRelPos, float3 eyeRelPos, float3 biasNormal, float3 viewDir)
{
    float viewDist = max(length(eyeRelPos), 1.0);
    float normalBias = max(0.0008, viewDist * 0.00015);
    float viewBias = max(0.0012, viewDist * 0.00025);
    return anchorRelPos + biasNormal * normalBias + viewDir * viewBias;
}

public bool world3d_tracer_alpha_mask_passes(GPUBufferView directory, uint packedInstanceId, uint primitiveIndex, float2 bary)
{
    uint instanceSlot = packedInstanceId & 0x3FFFFu;
    uint blasLod = (packedInstanceId >> 18u) & 3u;

    World3DInstanceGpu instance = world3d_load_instance(directory, instanceSlot);
    World3DMaterialGpu material = world3d_load_material(directory, instance.MaterialSlot);
    World3DGeometryLodGpu lod = world3d_load_geometry_lod(directory, instance.GeometrySlot, blasLod);

    GPUBufferView vertices;
    GPUBufferView indices;
    if (!world3d_try_get_geometry_views(directory, lod, vertices, indices))
        return true;
    if (primitiveIndex * 3u + 2u >= lod.IndexCount)
        return true;

    uint i0 = world3d_load_index(indices, primitiveIndex * 3u + 0u);
    uint i1 = world3d_load_index(indices, primitiveIndex * 3u + 1u);
    uint i2 = world3d_load_index(indices, primitiveIndex * 3u + 2u);
    float2 uv0 = gpu_load<float2>(gpu_offset_bytes(vertices, i0 * 48u + 24u), 0u);
    float2 uv1 = gpu_load<float2>(gpu_offset_bytes(vertices, i1 * 48u + 24u), 0u);
    float2 uv2 = gpu_load<float2>(gpu_offset_bytes(vertices, i2 * 48u + 24u), 0u);

    float w0 = 1.0 - bary.x - bary.y;
    float2 uv = uv0 * w0 + uv1 * bary.x + uv2 * bary.y;

    float texAlpha = 1.0;
    if (material.BaseColorTexture.index != 0xffffffffu && material.Sampler.index != 0xffffffffu)
    {
        Texture2D<float4> tex = gpu_texture<Texture2D<float4>>(gpu_nonuniform_index(material.BaseColorTexture.index));
        SamplerState samp = gpu_sampler(gpu_nonuniform_index(material.Sampler.index));
        texAlpha = tex.SampleLevel(samp, uv, 0.0).a;
    }
    return (material.BaseColor.a * instance.Fade * texAlpha) >= material.EmissiveAlphaCutoff.w;
}

public float3 world3d_tracer_sun_disc_dir(
    float3 sunDir,
    float tanAngularRadius,
    uint2 pixel,
    uint frameIndex,
    uint sampleIndex,
    uint totalSamples)
{
    if (tanAngularRadius <= 1e-6)
        return sunDir;

    float ign = frac(52.9829189 * frac(0.06711056 * float(pixel.x) + 0.00583715 * float(pixel.y)));
    float r2x = frac(0.7548776662 * float(pixel.x) + 0.5698402909 * float(pixel.y));
    float r2y = frac(0.5698402909 * float(pixel.x) + 0.7548776662 * float(pixel.y));
    float framePhi0 = frac(float(frameIndex & 255u) * 0.6180339887);
    float framePhi1 = frac(float(frameIndex & 255u) * 0.3819660113);

    float u0 = frac(r2x + framePhi0 + (float(sampleIndex) + 0.5) / float(max(totalSamples, 1u)));
    float u1 = frac(r2y + framePhi1 + frac(float(sampleIndex) * 0.6180339887) + ign * 0.25);

    float2 p = float2(u0, u1) * 2.0 - 1.0;
    float r = 0.0;
    float theta = 0.0;
    if (abs(p.x) > abs(p.y))
    {
        r = p.x;
        theta = (WORLD3D_PI * 0.25) * (p.y / p.x);
    }
    else if (abs(p.y) > 0.0)
    {
        r = p.y;
        theta = (WORLD3D_PI * 0.5) - (WORLD3D_PI * 0.25) * (p.x / p.y);
    }
    else
    {
        return sunDir;
    }

    float2 disk = float2(cos(theta), sin(theta)) * r;
    float3 up = abs(sunDir.z) < 0.99 ? float3(0.0, 0.0, 1.0) : float3(1.0, 0.0, 0.0);
    float3 t = normalize(cross(up, sunDir));
    float3 b = cross(sunDir, t);
    return normalize(sunDir + (t * disk.x + b * disk.y) * tanAngularRadius);
}

public bool world3d_tracer_trace_sun_closest(
    GPUBufferView directory,
    float3 origin,
    float3 dir,
    float tMin,
    float tMax,
    uint rayMask,
    bool testAlphaMask,
    out float hitT)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = tMin;
    ray.TMax = tMax;

    RayQuery<RAY_FLAG_NONE> q;
    q.TraceRayInline(gpu_ray_query_scene, RAY_FLAG_NONE, rayMask, ray);
    while (q.Proceed())
    {
        if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            if (!testAlphaMask || world3d_tracer_alpha_mask_passes(
                    directory, q.CandidateInstanceID(), q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics()))
            {
                q.CommitNonOpaqueTriangleHit();
            }
        }
    }

    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        hitT = q.CommittedRayT();
        return true;
    }
    hitT = 0.0;
    return false;
}

public float world3d_tracer_trace_sun_visibility_fast(
    GPUBufferView directory,
    float3 origin,
    float3 dir,
    float tMin,
    float tMax,
    uint rayMask,
    bool testAlphaMask)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = tMin;
    ray.TMax = tMax;

    uint rayFlags = RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | (testAlphaMask ? RAY_FLAG_NONE : RAY_FLAG_FORCE_OPAQUE);
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    q.TraceRayInline(gpu_ray_query_scene, rayFlags, rayMask, ray);
    while (q.Proceed())
    {
        if (testAlphaMask && q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            if (world3d_tracer_alpha_mask_passes(
                    directory, q.CandidateInstanceID(), q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics()))
            {
                q.CommitNonOpaqueTriangleHit();
            }
        }
    }

    return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? 0.0 : 1.0;
}

public float world3d_tracer_trace_sun_visibility_opaque(
    float3 origin,
    float3 dir,
    float tMin,
    float tMax,
    uint rayMask)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = tMin;
    ray.TMax = tMax;

    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_FORCE_OPAQUE> q;
    q.TraceRayInline(gpu_ray_query_scene, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_FORCE_OPAQUE, rayMask, ray);
    while (q.Proceed())
    {
    }

    return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? 0.0 : 1.0;
}

float3 world3d_tracer_transform_normal(float3 normal, float3x3 linear, out bool mirrored)
{
    float3 cofactorX = cross(linear[1], linear[2]);
    float3 cofactorY = cross(linear[2], linear[0]);
    float3 cofactorZ = cross(linear[0], linear[1]);
    mirrored = dot(linear[0], cofactorX) < 0.0;
    float3 transformed = normal.x * cofactorX + normal.y * cofactorY + normal.z * cofactorZ;
    float lenSq = dot(transformed, transformed);
    if (lenSq > 0.0 && isfinite(lenSq))
    {
        float3 normalized = transformed * rsqrt(lenSq);
        return mirrored ? -normalized : normalized;
    }
    return float3(0.0, 0.0, 1.0);
}

public bool world3d_tracer_trace_closest_gi(
    GPUBufferView directory,
    float3 origin,
    float3 dir,
    float tMin,
    float tMax,
    float coneSpreadAngle,
    bool testAlphaMask,
    out World3DTracerHit hit)
{
    hit = (World3DTracerHit)0;

    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = tMin;
    ray.TMax = tMax;

    uint rayFlags = testAlphaMask ? RAY_FLAG_NONE : RAY_FLAG_FORCE_OPAQUE;
    RayQuery<RAY_FLAG_NONE> q;
    q.TraceRayInline(gpu_ray_query_scene, rayFlags, TRACER_MASK_GI, ray);
    while (q.Proceed())
    {
        if (testAlphaMask && q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            if (world3d_tracer_alpha_mask_passes(
                    directory, q.CandidateInstanceID(), q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics()))
            {
                q.CommitNonOpaqueTriangleHit();
            }
        }
    }

    if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        return false;

    float hitT = q.CommittedRayT();
    hit.HitT = hitT;
    hit.Position = origin + dir * hitT;

    uint packedInstanceId = q.CommittedInstanceID();
    uint instanceSlot = packedInstanceId & 0x3FFFFu;
    uint blasLod = (packedInstanceId >> 18u) & 3u;
    uint primitiveIndex = q.CommittedPrimitiveIndex();
    float2 bary = q.CommittedTriangleBarycentrics();
    float w0 = 1.0 - bary.x - bary.y;

    World3DInstanceGpu instance = world3d_load_instance(directory, instanceSlot);
    World3DMaterialGpu material = world3d_load_material(directory, instance.MaterialSlot);
    World3DGeometryLodGpu lod = world3d_load_geometry_lod(directory, instance.GeometrySlot, blasLod);

    float3 geomN = -dir;
    float3 shadingN = geomN;
    float2 uv = float2(0.0);

    GPUBufferView vertices;
    GPUBufferView indices;
    if (world3d_try_get_geometry_views(directory, lod, vertices, indices) && primitiveIndex * 3u + 2u < lod.IndexCount)
    {
        uint i0 = world3d_load_index(indices, primitiveIndex * 3u + 0u);
        uint i1 = world3d_load_index(indices, primitiveIndex * 3u + 1u);
        uint i2 = world3d_load_index(indices, primitiveIndex * 3u + 2u);
        float4 va0 = gpu_load<float4>(gpu_offset_bytes(vertices, i0 * 48u), 0u);
        float4 vb0 = gpu_load<float4>(gpu_offset_bytes(vertices, i0 * 48u + 16u), 0u);
        float4 va1 = gpu_load<float4>(gpu_offset_bytes(vertices, i1 * 48u), 0u);
        float4 vb1 = gpu_load<float4>(gpu_offset_bytes(vertices, i1 * 48u + 16u), 0u);
        float4 va2 = gpu_load<float4>(gpu_offset_bytes(vertices, i2 * 48u), 0u);
        float4 vb2 = gpu_load<float4>(gpu_offset_bytes(vertices, i2 * 48u + 16u), 0u);

        float3x3 linear = (float3x3)instance.Spatial.ObjectToCell;
        bool mirrored;
        float3 v0Normal = float3(va0.w, vb0.x, vb0.y);
        float3 v1Normal = float3(va1.w, vb1.x, vb1.y);
        float3 v2Normal = float3(va2.w, vb2.x, vb2.y);
        float3 localShading = v0Normal * w0 + v1Normal * bary.x + v2Normal * bary.y;
        shadingN = world3d_tracer_transform_normal(localShading, linear, mirrored);

        float3 e1W = mul(va1.xyz - va0.xyz, linear);
        float3 e2W = mul(va2.xyz - va0.xyz, linear);
        float3 rawCross = cross(e1W, e2W);
        float triArea2 = length(rawCross);
        if (triArea2 > 1e-12)
            geomN = (mirrored ? -rawCross : rawCross) * rcp(triArea2);
        else
            geomN = shadingN;

        uv = vb0.zw * w0 + vb1.zw * bary.x + vb2.zw * bary.y;
    }

    bool doubleSided = (material.Flags & WORLD3D_MATERIAL_DOUBLE_SIDED) != 0u;
    bool isBackFace = dot(dir, geomN) > 0.0;
    if (isBackFace)
    {
        if (doubleSided)
        {
            geomN = -geomN;
            shadingN = -shadingN;
            hit.IsBackFace = 0u;
        }
        else
        {
            hit.IsBackFace = 1u;
        }
    }
    else
    {
        hit.IsBackFace = 0u;
    }

    if (dot(geomN, shadingN) < 0.0)
        shadingN = normalize(shadingN - geomN * dot(geomN, shadingN) + geomN * 0.05);

    hit.GeomNormal = geomN;
    hit.ShadingNormal = shadingN;
    hit.Flags = material.Flags;

    float cosHit = max(abs(dot(dir, geomN)), 0.2);
    float mip = clamp(log2(max(hitT * coneSpreadAngle * 64.0 / cosHit, 1.0)), 1.0, 7.0);

    float3 baseColor = material.BaseColor.rgb;
    float2 mr = material.MetallicRoughness;
    float3 emissive = material.EmissiveAlphaCutoff.rgb;
    if (material.Sampler.index != 0xffffffffu)
    {
        SamplerState samp = gpu_sampler(gpu_nonuniform_index(material.Sampler.index));
        if (material.BaseColorTexture.index != 0xffffffffu)
        {
            Texture2D<float4> tex = gpu_texture<Texture2D<float4>>(gpu_nonuniform_index(material.BaseColorTexture.index));
            baseColor *= tex.SampleLevel(samp, uv, mip).rgb;
        }
        if (material.MetallicRoughnessTexture.index != 0xffffffffu && mr.x > 1e-4)
        {
            Texture2D<float4> tex = gpu_texture<Texture2D<float4>>(gpu_nonuniform_index(material.MetallicRoughnessTexture.index));
            mr *= tex.SampleLevel(samp, uv, min(mip + 1.0, 7.0)).bg;
        }
        if (material.EmissiveTexture.index != 0xffffffffu && any(material.EmissiveAlphaCutoff.rgb > 1e-6))
        {
            Texture2D<float4> tex = gpu_texture<Texture2D<float4>>(gpu_nonuniform_index(material.EmissiveTexture.index));
            emissive *= tex.SampleLevel(samp, uv, mip).rgb;
        }
    }

    hit.Albedo = baseColor;
    hit.Metallic = saturate(mr.x);
    hit.Roughness = clamp(mr.y, 0.02, 1.0);
    hit.Emissive = emissive;
    return true;
}
