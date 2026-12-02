#language slang 2025
module World3DVoxelDemosaic;

import Core;
import World3DSceneData;

[GPURoot]
public struct VoxelDemosaicRoot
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
    public GPUTextureId OutHistoryDiffuseTex;
    public GPUTextureId OutHistorySpecularTex;
    public GPUTextureId OutGeometryTex;
    public uint TraceWidth;
    public uint TraceHeight;
    public uint FullWidth;
    public uint FullHeight;
    public uint HalfResMode;
    public uint FrameIndex;
    public float TemporalBlendAlpha;
};

float lightingHistoryConfidence(float3 history, float3 current, float3 neighborhoodMin, float3 neighborhoodMax)
{
    // Only radiance outside the current surface's neighborhood is evidence of a lighting change.
    float3 excess = abs(history - clamp(history, neighborhoodMin, neighborhoodMax));
    float3 peak = max(current, history);
    float relativeChange = max(excess.r, max(excess.g, excess.b)) / max(0.08, max(peak.r, max(peak.g, peak.b)));
    return 1.0 - smoothstep(0.12, 0.60, relativeChange);
}

bool trySampleHistory(VoxelDemosaicRoot root, uint2 centerFull, float logDepth, float3 normal,
    out float4 diffuse, out float4 specular, out float roughness)
{
    diffuse = specular = float4(0.0);
    roughness = 1.0;
    if (root.TemporalBlendAlpha >= 0.999)
        return false;

    int3 receiver = int3(centerFull, 0);
    float4 material = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(receiver);
    roughness = material.g;
    float expectedLogDepth;
    if (!world3d_try_previous_log_depth(material.a, logDepth, expectedLogDepth))
        return false;

    float2 motion = gpu_texture<Texture2D<float2>>(root.MotionTex.index).Load(receiver);
    uint2 fullSize = uint2(root.FullWidth, root.FullHeight);
    float2 prevPixel = float2(centerFull) + motion * float2(fullSize);
    if (!(all(prevPixel >= -0.5) && all(prevPixel < float2(fullSize) - 0.5)))
        return false;

    int2 maxTrace = int2(root.TraceWidth, root.TraceHeight) - 1;
    int2 base;
    float2 fraction;
    voxel_trace_footprint(prevPixel, root.FrameIndex - 1u, root.HalfResMode, fullSize, maxTrace, base, fraction);
    float weightSum = 0.0;
    [unroll]
    for (int y = 0; y < 2; ++y)
    {
        [unroll]
        for (int x = 0; x < 2; ++x)
        {
            float weight = (x == 0 ? 1.0 - fraction.x : fraction.x) * (y == 0 ? 1.0 - fraction.y : fraction.y);
            if (weight <= 0.0)
                continue;
            int3 tap = int3(clamp(base + int2(x, y), int2(0), maxTrace), 0);
            float4 geometry = gpu_texture<Texture2D<float4>>(root.PrevGeometryTex.index).Load(tap);
            // Allow two depth-ratio code steps (about 2% in depth), including FP16 history quantization.
            if (!(abs(geometry.w - expectedLogDepth) <= 0.03125 && dot(geometry.xyz, normal) >= 0.9))
                continue;
            diffuse += gpu_texture<Texture2D<float4>>(root.PrevHistoryDiffuseTex.index).Load(tap) * weight;
            specular += gpu_texture<Texture2D<float4>>(root.PrevHistorySpecularTex.index).Load(tap) * weight;
            weightSum += weight;
        }
    }
    if (weightSum < 0.25)
        return false;
    diffuse /= weightSum;
    specular /= weightSum;
    return true;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    VoxelDemosaicRoot root = gpu_load_root<VoxelDemosaicRoot>();
    uint2 traceSize = uint2(root.TraceWidth, root.TraceHeight);
    uint2 fullSize = uint2(root.FullWidth, root.FullHeight);
    if (any(id.xy >= traceSize))
        return;

    uint2 centerFull = voxel_trace_coord_to_full_pixel(id.xy, root.FrameIndex, root.HalfResMode, fullSize);
    int3 centerFullInt = int3(int2(centerFull), 0);

    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float4> rawDiffTex = gpu_texture<Texture2D<float4>>(root.RawDiffuseTex.index);
    Texture2D<float4> rawSpecTex = gpu_texture<Texture2D<float4>>(root.RawSpecularTex.index);

    RWTexture2D<float4> outHistDiff = gpu_texture<RWTexture2D<float4>>(root.OutHistoryDiffuseTex.index);
    RWTexture2D<float4> outHistSpec = gpu_texture<RWTexture2D<float4>>(root.OutHistorySpecularTex.index);
    RWTexture2D<float4> outGeometry = gpu_texture<RWTexture2D<float4>>(root.OutGeometryTex.index);

    float centerDepth = depthTex.Load(centerFullInt);
    if (centerDepth == 0.0)
    {
        float4 skyD = float4(0.0, 0.0, 0.0, 1.0);
        float4 skyS = float4(0.0, 0.0, 0.0, 0.0);
        outHistDiff[id.xy] = skyD;
        outHistSpec[id.xy] = skyS;
        outGeometry[id.xy] = float4(0.0);
        return;
    }

    float3 centerN = normalize(normalTex.Load(centerFullInt).xyz * 2.0 - 1.0);
    float logDepth = log2(centerDepth);
    outGeometry[id.xy] = float4(centerN, logDepth);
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
            uint2 nFull = voxel_trace_coord_to_full_pixel(nCoord, root.FrameIndex, root.HalfResMode, fullSize);
            int3 nFullInt = int3(int2(nFull), 0);

            float nDepth = depthTex.Load(nFullInt);
            float4 rD = rawDiffTex.Load(int3(int2(nCoord), 0));
            float4 rS = rawSpecTex.Load(int3(int2(nCoord), 0));
            if (nDepth == 0.0)
                continue;

            float3 nNormal = normalize(normalTex.Load(nFullInt).xyz * 2.0 - 1.0);
            float relDepth = abs(centerDepth - nDepth) / max(centerDepth, 1e-4);
            float wDepth = exp(-relDepth * 40.0);
            float wNormal = pow(saturate(dot(centerN, nNormal)), 12.0);
            float wSpatial = (dx == 0 && dy == 0) ? 1.0 : 0.75;
            float w = wDepth * wNormal * wSpatial;

            sumDiff += rD * w;
            sumSpec += rS * w;
            sumW += w;

            if (w > 0.1)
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

    float4 finalDiff = spatialDiff;
    float4 finalSpec = spatialSpec;

    float4 hDiff, hSpec;
    float roughness;
    if (trySampleHistory(root, centerFull, logDepth, centerN, hDiff, hSpec, roughness))
    {
        float keep = 1.0 - root.TemporalBlendAlpha;
        float diffuseKeep = keep * lightingHistoryConfidence(hDiff.rgb, spatialDiff.rgb, minDiff.rgb, maxDiff.rgb);
        // Cubing exponential retention gives polished reflections three times the convergence rate at any frame interval.
        float specularKeep = lerp(keep * keep * keep, keep, smoothstep(0.12, 0.65, roughness))
            * lightingHistoryConfidence(hSpec.rgb, spatialSpec.rgb, minSpec.rgb, maxSpec.rgb);
        float4 padD = max(abs(maxDiff - minDiff) * 0.35, float4(0.015));
        float4 padS = max(abs(maxSpec - minSpec) * 0.35, float4(0.015));
        hDiff = clamp(hDiff, minDiff - padD, maxDiff + padD);
        hSpec = clamp(hSpec, minSpec - padS, maxSpec + padS);
        finalDiff.rgb = lerp(spatialDiff.rgb, hDiff.rgb, diffuseKeep);
        finalDiff.a = lerp(spatialDiff.a, hDiff.a, keep);
        finalSpec.rgb = lerp(spatialSpec.rgb, hSpec.rgb, specularKeep);
    }

    outHistDiff[id.xy] = finalDiff;
    outHistSpec[id.xy] = finalSpec;
}
