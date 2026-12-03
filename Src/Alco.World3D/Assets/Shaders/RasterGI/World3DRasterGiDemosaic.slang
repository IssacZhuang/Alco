#language slang 2025
module World3DRasterGiDemosaic;

import Core;
import World3DSceneData;
import World3DVoxelCommon;

[GPURoot]
public struct RasterGiDemosaicRoot
{
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId MotionTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId RawDiffuseTex;
    public GPUTextureId RawSpecularTex;
    public GPUTextureId PrevHistoryDiffuseTex;
    public GPUTextureId PrevHistorySpecularTex;
    public GPUTextureId PrevGeometryTex;
    public GPUTextureId OutDiffuseTex;
    public GPUTextureId OutSpecularTex;
    public GPUTextureId OutGeometryTex;
    public uint TraceWidth;
    public uint TraceHeight;
    public uint FullWidth;
    public uint FullHeight;
    public uint HalfResMode;
    public uint FrameIndex;
    public float TemporalBlendAlpha;
    public GPUTextureId EmissiveTex;
    public GPUTextureId OutNormalResponseTex;
    public uint InterleavedDiffuse;
    public GPUTextureId ReceiverOffsets;
};

struct NormalFit
{
    float2 offset;
    float3 secondMoment;
    float4 lightMoment;
};

float2 lobeLuminance(float3 diffuse, float3 specular)
{
    const float3 luma = float3(0.2126, 0.7152, 0.0722);
    return float2(dot(diffuse, luma), dot(specular, luma));
}

// Fit relative diffuse and specular irradiance to the two local normal coordinates.
// Ridge regularization gives unsupported directions zero slope, including a completely flat normal map.
float4 normalResponse(NormalFit fit, float invWeight, float2 meanOffset, float2 meanLight)
{
    const float ridge = 0.0001;
    float3 covariance = fit.secondMoment * invWeight - meanOffset.xxy * meanOffset.xyy;
    covariance.xz = max(covariance.xz, 0.0) + ridge;
    float4 crossMoment = fit.lightMoment * invWeight - meanOffset.xyxy * meanLight.xxyy;
    float det = max(covariance.x * covariance.z - covariance.y * covariance.y, ridge * ridge);
    float4 slope = (covariance.zxzx * crossMoment - covariance.y * crossMoment.yxwz) / det;
    return clamp(slope / max(meanLight.xxyy, 0.001), -16.0, 16.0);
}

// In half-rate screen GI the four-ray estimates two trace cells away sample different directions.
// Reuse their diffuse light only on the same plane; specular and the normal-gradient fit stay local.
float4 reuseScreenDiffuse(RasterGiDemosaicRoot root, int2 coord, int2 pixel, float depth, float3 normal,
    Texture2D<float> depthTex, Texture2D<float4> normalTex, Texture2D<float4> raw, float4 sum, float weight)
{
    static const int2 offsets[8] = { int2(-2,-1), int2(-1,-2), int2(1,-2), int2(2,-1),
        int2(2,1), int2(1,2), int2(-1,2), int2(-2,1) };
    int2 size = int2(root.FullWidth, root.FullHeight);
    [unroll]
    for (int i = 0; i < 8; ++i)
    {
        int2 cell = coord + offsets[i];
        if (any(cell < 0) || any(cell >= int2(root.TraceWidth, root.TraceHeight)))
            continue;
        int2 p = int2(voxel_trace_receiver(uint2(cell), root.FrameIndex, 1u, uint2(size), root.ReceiverOffsets));
        float z = depthTex.Load(int3(p, 0));
        if (z <= 0.0 || !voxel_same_surface_depth(depthTex, size, pixel, p, depth, z))
            continue;
        float3 n = normalize(normalTex.Load(int3(p, 0)).xyz * 2.0 - 1.0);
        float wNormal = saturate((dot(normal, n) - 0.9) * 10.0);
        float2 gap = float2(p - pixel);
        float w = wNormal * wNormal * exp2(-0.08 * dot(gap, gap) - 60.0 * abs(z - depth) / depth);
        sum += raw.Load(int3(cell, 0)) * w;
        weight += w;
    }
    return sum / max(weight, 1e-5);
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    RasterGiDemosaicRoot root = gpu_load_root<RasterGiDemosaicRoot>();
    uint2 traceSize = uint2(root.TraceWidth, root.TraceHeight);
    uint2 fullSize = uint2(root.FullWidth, root.FullHeight);
    if (any(id.xy >= traceSize))
        return;

    uint2 centerFull = voxel_trace_receiver(id.xy, root.FrameIndex, root.HalfResMode, fullSize, root.ReceiverOffsets);
    int3 centerFullInt = int3(int2(centerFull), 0);

    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float4> rawDiffTex = gpu_texture<Texture2D<float4>>(root.RawDiffuseTex.index);
    Texture2D<float4> rawSpecTex = gpu_texture<Texture2D<float4>>(root.RawSpecularTex.index);

    RWTexture2D<float4> outDiff = gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index);
    RWTexture2D<float4> outSpec = gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index);

    float centerDepth = depthTex.Load(centerFullInt);
    if (centerDepth == 0.0)
    {
        outDiff[id.xy] = float4(0.0, 0.0, 0.0, 1.0);
        outSpec[id.xy] = float4(0.0);
        if (root.HalfResMode != 0u)
            gpu_texture<RWTexture2D<float4>>(root.OutNormalResponseTex.index)[id.xy] = float4(0.0);
        else
            gpu_texture<RWTexture2D<float4>>(root.OutGeometryTex.index)[id.xy] = float4(0.0);
        return;
    }

    float4 normalSample = normalTex.Load(centerFullInt);
    float3 centerN = normalize(normalSample.xyz * 2.0 - 1.0);
    uint axis = voxel_normal_axis(centerN);
    NormalFit fit = (NormalFit)0;
    float4 sumDiff = float4(0.0);
    float4 sumSpec = float4(0.0);
    float sumW = 0.0;

    float4 minDiff = float4(1e9);
    float4 maxDiff = float4(-1e9);
    float4 minSpec = float4(1e9);
    float4 maxSpec = float4(-1e9);

    int2 maxTrace = int2(traceSize) - 1;
    for (int dy = -1; dy <= 1; ++dy)
    {
        for (int dx = -1; dx <= 1; ++dx)
        {
            uint2 nCoord = uint2(clamp(int2(id.xy) + int2(dx, dy), int2(0), maxTrace));
            uint2 nFull = voxel_trace_receiver(nCoord, root.FrameIndex, root.HalfResMode, fullSize, root.ReceiverOffsets);
            int3 nFullInt = int3(int2(nFull), 0);

            float nDepth = depthTex.Load(nFullInt);
            if (nDepth == 0.0)
                continue;

            float3 nNormal = normalize(normalTex.Load(nFullInt).xyz * 2.0 - 1.0);
            float cosine = dot(centerN, nNormal);
            if (root.HalfResMode != 0u && (!(cosine >= 0.8)
                || !voxel_same_surface_depth(depthTex, int2(fullSize), int2(centerFull), int2(nFull), centerDepth, nDepth)))
                continue;
            float4 rD = rawDiffTex.Load(int3(int2(nCoord), 0));
            float4 rS = rawSpecTex.Load(int3(int2(nCoord), 0));
            float relDepth = abs(centerDepth - nDepth) / max(centerDepth, 1e-4);
            float wDepth = exp(-relDepth * 40.0);
            float wNormal = pow(saturate(cosine), 12.0);
            float wSpatial = (dx == 0 && dy == 0) ? 1.0 : 0.75;
            float w = wDepth * wNormal * wSpatial;
            if (root.HalfResMode != 0u)
            {
                // One- and three-pixel phase gaps must not shift the filter centroid to the nearer or farther side.
                float2 gap = max(abs(float2(nFull) - float2(centerFull)), 1.0);
                w /= gap.x * gap.y;
                float2 q = voxel_normal_coords(nNormal - centerN, axis);
                fit.offset += w * q;
                fit.secondMoment += (w * q.xxy) * q.xyy;
                fit.lightMoment += (w * q.xyxy) * lobeLuminance(rD.rgb, rS.rgb).xxyy;
            }

            sumDiff += rD * w;
            sumSpec += rS * w;
            sumW += w;

            if (root.HalfResMode == 0u && w > 0.1)
            {
                minDiff = min(minDiff, rD);
                maxDiff = max(maxDiff, rD);
                minSpec = min(minSpec, rS);
                maxSpec = max(maxSpec, rS);
            }
        }
    }

    float4 spatialDiff = sumW > 1e-5 ? sumDiff / sumW : rawDiffTex.Load(int3(int2(id.xy), 0));
    float4 spatialSpec = sumW > 1e-5 ? sumSpec / sumW : rawSpecTex.Load(int3(int2(id.xy), 0));
    if (sumW <= 1e-5)
    {
        minDiff = maxDiff = spatialDiff;
        minSpec = maxSpec = spatialSpec;
    }

    if (root.HalfResMode != 0u)
    {
        float invWeight = rcp(max(sumW, 1e-5));
        float2 meanOffset = fit.offset * invWeight;
        float4 response = normalResponse(fit, invWeight, meanOffset, lobeLuminance(spatialDiff.rgb, spatialSpec.rgb));
        if (root.InterleavedDiffuse != 0u)
            spatialDiff = reuseScreenDiffuse(root, int2(id.xy), int2(centerFull), centerDepth, centerN,
                depthTex, normalTex, rawDiffTex, sumDiff, sumW);
        // The half-rate spatial estimate is anchored at the geometry normal; only the final
        // receiver-normal radiance enters temporal history, never this phase's local fit.
        float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(centerFullInt).a;
        float3 geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
        float2 toGeometry = voxel_normal_coords(geomNormal - centerN, axis) - meanOffset;
        float2 shift = float2(dot(response.xy, toGeometry), dot(response.zw, toGeometry));
        float2 scale = rcp(max(1.0, max(-2.0 * shift, shift)));
        float2 gain = 1.0 + shift * scale;
        spatialDiff.rgb *= gain.x;
        spatialSpec.rgb *= gain.y;
        gpu_texture<RWTexture2D<float4>>(root.OutNormalResponseTex.index)[id.xy] = response * (scale / gain).xxyy;
    }
    else
    {
        float noise = root.InterleavedDiffuse != 0u ? voxel_unpack_diffuse_noise(spatialSpec) : 0.0;
        float logDepth = log2(centerDepth);
        gpu_texture<RWTexture2D<float4>>(root.OutGeometryTex.index)[id.xy] = float4(centerN, logDepth);
        VoxelHistoryTextures prev = { root.MotionTex, root.MaterialTex, root.PrevHistoryDiffuseTex, root.PrevHistorySpecularTex, root.PrevGeometryTex };
        VoxelHistorySample h;
        if (root.TemporalBlendAlpha < 0.999 && voxel_try_sample_history(prev, centerFull, fullSize, logDepth, centerN, false, 0u, h))
            voxel_blend_history(h, root.TemporalBlendAlpha, root.InterleavedDiffuse != 0u, noise, minDiff, maxDiff, minSpec, maxSpec, spatialDiff, spatialSpec);
    }

    outDiff[id.xy] = spatialDiff;
    outSpec[id.xy] = spatialSpec;
}
