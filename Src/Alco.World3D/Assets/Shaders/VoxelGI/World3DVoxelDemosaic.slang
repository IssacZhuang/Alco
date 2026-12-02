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
    public GPUTextureId OutResolvedDiffuseTex;
    public GPUTextureId OutResolvedSpecularTex;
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

uint2 traceCoordToFullPixel(uint2 traceCoord, uint frameIndex, uint halfRes, uint2 fullSize)
{
    if (halfRes == 0u)
        return min(traceCoord, fullSize - 1u);
    return min(traceCoord * 2u + uint2((traceCoord.x ^ frameIndex) & 1u, (traceCoord.y ^ (frameIndex >> 1)) & 1u), fullSize - 1u);
}

void historyFootprint(VoxelDemosaicRoot root, float2 pixel, int2 maxTrace, out int2 base, out float2 fraction)
{
    if (root.HalfResMode == 0u)
    {
        base = int2(floor(pixel));
        fraction = frac(pixel);
        return;
    }

    // The XOR phase makes adjacent trace samples one or three full pixels apart, not always two.
    uint2 fullSize = uint2(root.FullWidth, root.FullHeight);
    uint phase = root.FrameIndex - 1u;
    int2 block = min(int2((pixel + 0.5) * 0.5), maxTrace);
    float2 samplePixel = float2(traceCoordToFullPixel(uint2(block), phase, 1u, fullSize));
    base = max(block - int2(pixel.x < samplePixel.x ? 1 : 0, pixel.y < samplePixel.y ? 1 : 0), int2(0));
    float2 lo = float2(traceCoordToFullPixel(uint2(base), phase, 1u, fullSize));
    float2 hi = float2(traceCoordToFullPixel(uint2(min(base + 1, maxTrace)), phase, 1u, fullSize));
    fraction = saturate((pixel - lo) / max(hi - lo, 1.0));
}

bool trySampleHistory(VoxelDemosaicRoot root, uint2 centerFull, float logDepth, float3 normal,
    out float4 diffuse, out float4 specular)
{
    diffuse = specular = float4(0.0);
    if (root.TemporalBlendAlpha >= 0.999)
        return false;

    int3 receiver = int3(centerFull, 0);
    float encoded = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(receiver).a;
    float expectedLogDepth;
    if (!world3d_try_previous_log_depth(encoded, logDepth, expectedLogDepth))
        return false;

    float2 motion = gpu_texture<Texture2D<float2>>(root.MotionTex.index).Load(receiver);
    float2 fullSize = float2(root.FullWidth, root.FullHeight);
    float2 prevPixel = float2(centerFull) + motion * fullSize;
    if (!(all(prevPixel >= -0.5) && all(prevPixel < fullSize - 0.5)))
        return false;

    int2 maxTrace = int2(root.TraceWidth, root.TraceHeight) - 1;
    int2 base;
    float2 fraction;
    historyFootprint(root, prevPixel, maxTrace, base, fraction);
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

    uint2 centerFull = traceCoordToFullPixel(id.xy, root.FrameIndex, root.HalfResMode, fullSize);
    int3 centerFullInt = int3(int2(centerFull), 0);

    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float4> rawDiffTex = gpu_texture<Texture2D<float4>>(root.RawDiffuseTex.index);
    Texture2D<float4> rawSpecTex = gpu_texture<Texture2D<float4>>(root.RawSpecularTex.index);

    RWTexture2D<float4> outDiff = gpu_texture<RWTexture2D<float4>>(root.OutResolvedDiffuseTex.index);
    RWTexture2D<float4> outSpec = gpu_texture<RWTexture2D<float4>>(root.OutResolvedSpecularTex.index);
    RWTexture2D<float4> outHistDiff = gpu_texture<RWTexture2D<float4>>(root.OutHistoryDiffuseTex.index);
    RWTexture2D<float4> outHistSpec = gpu_texture<RWTexture2D<float4>>(root.OutHistorySpecularTex.index);
    RWTexture2D<float4> outGeometry = gpu_texture<RWTexture2D<float4>>(root.OutGeometryTex.index);

    float centerDepth = depthTex.Load(centerFullInt);
    if (centerDepth == 0.0)
    {
        float4 skyD = float4(0.0, 0.0, 0.0, 1.0);
        float4 skyS = float4(0.0, 0.0, 0.0, 0.0);
        outDiff[id.xy] = skyD;
        outSpec[id.xy] = skyS;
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
            uint2 nFull = traceCoordToFullPixel(nCoord, root.FrameIndex, root.HalfResMode, fullSize);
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
    if (trySampleHistory(root, centerFull, logDepth, centerN, hDiff, hSpec))
    {
        float4 padD = max(abs(maxDiff - minDiff) * 0.35, float4(0.015));
        float4 padS = max(abs(maxSpec - minSpec) * 0.35, float4(0.015));
        hDiff = clamp(hDiff, minDiff - padD, maxDiff + padD);
        hSpec = clamp(hSpec, minSpec - padS, maxSpec + padS);
        finalDiff = lerp(hDiff, spatialDiff, root.TemporalBlendAlpha);
        finalSpec = lerp(hSpec, spatialSpec, root.TemporalBlendAlpha);
    }

    outDiff[id.xy] = finalDiff;
    outSpec[id.xy] = finalSpec;
    outHistDiff[id.xy] = finalDiff;
    outHistSpec[id.xy] = finalSpec;
}
