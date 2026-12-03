#language slang 2025
module World3DRasterGiBounceMip;

import Core;

[GPURoot]
public struct RasterGiBounceMipRoot
{
    public GPUTextureId SrcTex;
    public GPUTextureId DstTex;
    public uint SrcWidth;
    public uint SrcHeight;
    public uint DstWidth;
    public uint DstHeight;
    public uint SrcMip;
    public uint Reserved0;
};

float3 sanitizeBounceRgb(float3 c)
{
    return all(isfinite(c)) ? max(c, float3(0.0)) : float3(0.0);
}

/// Builds an eligibility-weighted prefiltered mip chain from BounceSource (mip >= 1 only).
[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    RasterGiBounceMipRoot root = gpu_load_root<RasterGiBounceMipRoot>();
    if (id.x >= root.DstWidth || id.y >= root.DstHeight)
        return;

    Texture2D<float4> src = gpu_texture<Texture2D<float4>>(root.SrcTex.index);
    RWTexture2D<float4> dst = gpu_texture<RWTexture2D<float4>>(root.DstTex.index);

    int2 maxSrc = int2(max(int(root.SrcWidth) - 1, 0), max(int(root.SrcHeight) - 1, 0));
    int2 base = int2(id.xy) * 2;
    int mip = int(root.SrcMip);

    float4 s00 = src.Load(int3(min(base + int2(0, 0), maxSrc), mip));
    float4 s10 = src.Load(int3(min(base + int2(1, 0), maxSrc), mip));
    float4 s01 = src.Load(int3(min(base + int2(0, 1), maxSrc), mip));
    float4 s11 = src.Load(int3(min(base + int2(1, 1), maxSrc), mip));

    float w00 = saturate(s00.a);
    float w10 = saturate(s10.a);
    float w01 = saturate(s01.a);
    float w11 = saturate(s11.a);
    float wSum = w00 + w10 + w01 + w11;

    float3 rgb = wSum > 1e-4
        ? (sanitizeBounceRgb(s00.rgb) * w00
            + sanitizeBounceRgb(s10.rgb) * w10
            + sanitizeBounceRgb(s01.rgb) * w01
            + sanitizeBounceRgb(s11.rgb) * w11) * rcp(wSum)
        : float3(0.0);

    dst[id.xy] = float4(rgb, 0.25 * wSum);
}
