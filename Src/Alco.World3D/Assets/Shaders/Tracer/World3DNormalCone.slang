#language slang 2025
module World3DNormalCone;

import Core;
import World3DSceneData;

[GPURoot]
public struct NormalConeRoot
{
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId SrcConeTex;
    public GPUTextureId DstConeTex;
    public uint SrcWidth;
    public uint SrcHeight;
    public uint DstWidth;
    public uint DstHeight;
    public uint Mode;    // 0 = FirstPass (8x8 GBuffer reduction), 1 = MergePass (2x2 pyramid merge)
    public uint SrcMip;
    public uint Reserved0;
};

static const float CONE_MERGE_BIAS = 0.0381097;
static const float CONE_HALF_PI = 1.57079637;
static const float CONE_INV_HALF_PI = 0.63661977;
static const float CONE_PI = 3.14159274;

groupshared float3 sSumAxis[64];
groupshared uint sValid[64];
groupshared float sMinDot[64];
groupshared float3 sSharedAxis;

float decodeHalfAngle(float w)
{
    return CONE_HALF_PI * (w + 1.0);
}

float encodeHalfAngle(float theta)
{
    return CONE_INV_HALF_PI * theta - 1.0;
}

float acosApprox(float d)
{
    float ad = abs(clamp(d, -1.0, 1.0));
    float x = sqrt(max(1.0 - ad, 0.0));
    float p = x * (((ad * -0.0187293 + 0.074261) * ad - 0.2121144) * ad + 1.5707288);
    return max((d < 0.0) ? CONE_PI - p : p, 0.0);
}

public bool world3d_normal_cone_is_backfacing(float4 cone, float3 dirToLight, float angularRadiusPad)
{
    if (!any(cone.xyz != 0.0))
        return false;
    float theta = decodeHalfAngle(cone.w) + angularRadiusPad + 0.015;
    if (theta >= CONE_HALF_PI)
        return false;
    float3 axis = normalize(cone.xyz);
    return dot(axis, dirToLight) <= -sin(theta);
}

struct ConeData
{
    float3 Axis;
    float Theta;
    bool Valid;
};

ConeData loadCone(Texture2D<float4> srcTex, uint2 coord, uint2 srcDims, uint srcMip)
{
    ConeData c;
    if (coord.x >= srcDims.x || coord.y >= srcDims.y)
    {
        c.Axis = 0.0;
        c.Theta = CONE_PI;
        c.Valid = false;
        return c;
    }
    float4 r = srcTex.Load(int3(int2(coord), int(srcMip)));
    c.Valid = any(r.xyz != 0.0);
    c.Axis = c.Valid ? normalize(r.xyz) : float3(0.0);
    c.Theta = decodeHalfAngle(r.w);
    return c;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID, uint lane : SV_GroupIndex)
{
    NormalConeRoot root = gpu_load_root<NormalConeRoot>();
    RWTexture2D<float4> dstTex = gpu_texture<RWTexture2D<float4>>(root.DstConeTex.index);

    if (root.Mode == 0u)
    {
        uint2 pixel = gid.xy * 8u + tid.xy;
        bool inBounds = pixel.x < root.SrcWidth && pixel.y < root.SrcHeight;
        float depth = inBounds ? gpu_texture<Texture2D<float>>(root.DepthTex.index).Load(int3(int2(pixel), 0)) : 0.0;
        bool valid = inBounds && depth > 0.0;

        float3 nShade = float3(0.0);
        float3 nGeom = float3(0.0);
        float3 nMid = float3(0.0);
        if (valid)
        {
            float4 normSample = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(int3(int2(pixel), 0));
            float4 emisSample = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(int3(int2(pixel), 0));
            nShade = normSample.xyz * 2.0 - 1.0;
            float shadeLenSq = dot(nShade, nShade);
            nShade = shadeLenSq > 1e-8 ? nShade * rsqrt(shadeLenSq) : float3(0.0, 0.0, 1.0);
            nGeom = decodeGeometryNormal(float2(normSample.a, emisSample.a));
            float3 sumN = nShade + nGeom;
            float sumLenSq = dot(sumN, sumN);
            nMid = sumLenSq > 1e-8 ? sumN * rsqrt(sumLenSq) : nGeom;
        }

        sSumAxis[lane] = valid ? nMid : float3(0.0);
        sValid[lane] = valid ? 1u : 0u;
        GroupMemoryBarrierWithGroupSync();

        for (uint stride = 32u; stride > 0u; stride >>= 1u)
        {
            if (lane < stride)
            {
                sSumAxis[lane] += sSumAxis[lane + stride];
                sValid[lane] += sValid[lane + stride];
            }
            GroupMemoryBarrierWithGroupSync();
        }

        if (lane == 0u)
        {
            float3 total = sSumAxis[0];
            float lenSq = dot(total, total);
            sSharedAxis = (sValid[0] > 0u && lenSq > 1e-8) ? total * rsqrt(lenSq) : float3(0.0);
        }
        GroupMemoryBarrierWithGroupSync();

        float3 axis = sSharedAxis;
        bool hasAxis = any(axis != 0.0);
        sMinDot[lane] = (valid && hasAxis) ? min(dot(axis, nShade), dot(axis, nGeom)) : 1.0;
        GroupMemoryBarrierWithGroupSync();

        for (uint stride = 32u; stride > 0u; stride >>= 1u)
        {
            if (lane < stride)
                sMinDot[lane] = min(sMinDot[lane], sMinDot[lane + stride]);
            GroupMemoryBarrierWithGroupSync();
        }

        if (lane == 0u && gid.x < root.DstWidth && gid.y < root.DstHeight)
        {
            if (sValid[0] == 0u)
                dstTex[gid.xy] = float4(0.0, 0.0, 0.0, 1.0);
            else if (!hasAxis)
                dstTex[gid.xy] = float4(0.0, 0.0, 1.0, 1.0);
            else
                dstTex[gid.xy] = float4(axis, encodeHalfAngle(acosApprox(sMinDot[0])));
        }
        return;
    }

    uint2 dstCoord = gid.xy * 8u + tid.xy;
    if (dstCoord.x >= root.DstWidth || dstCoord.y >= root.DstHeight)
        return;

    Texture2D<float4> srcTex = gpu_texture<Texture2D<float4>>(root.SrcConeTex.index);
    uint2 srcDims = uint2(root.SrcWidth, root.SrcHeight);
    uint2 baseCoord = dstCoord * 2u;

    ConeData cc[4];
    cc[0] = loadCone(srcTex, baseCoord + uint2(0u, 0u), srcDims, root.SrcMip);
    cc[1] = loadCone(srcTex, baseCoord + uint2(1u, 0u), srcDims, root.SrcMip);
    cc[2] = loadCone(srcTex, baseCoord + uint2(0u, 1u), srcDims, root.SrcMip);
    cc[3] = loadCone(srcTex, baseCoord + uint2(1u, 1u), srcDims, root.SrcMip);

    uint seed = 4u;
    [unroll]
    for (uint i = 0u; i < 4u; ++i)
    {
        if (cc[i].Valid)
        {
            seed = i;
            break;
        }
    }

    if (seed == 4u)
    {
        dstTex[dstCoord] = float4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    ConeData merged = cc[seed];
    for (uint i = seed + 1u; i < 4u; ++i)
    {
        if (!cc[i].Valid)
            continue;

        float ang = acosApprox(dot(merged.Axis, cc[i].Axis));
        float3 combined = merged.Axis + cc[i].Axis;
        float lenSq = dot(combined, combined);
        if (lenSq <= 1e-8)
        {
            dstTex[dstCoord] = float4(0.0, 0.0, 1.0, 1.0);
            return;
        }
        merged.Axis = combined * rsqrt(lenSq);
        merged.Theta = min(CONE_PI, max(merged.Theta, cc[i].Theta) + 0.5 * ang);
    }

    dstTex[dstCoord] = float4(merged.Axis, min(1.0, encodeHalfAngle(merged.Theta) + CONE_MERGE_BIAS));
}
