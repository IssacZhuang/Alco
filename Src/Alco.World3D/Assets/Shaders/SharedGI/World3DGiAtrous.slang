#language slang 2025
module World3DGiAtrous;

import Core;
import World3DSceneData;
import World3DGiCommon;

[GPURoot]
public struct GiAtrousRoot
{
    public GPUBufferView Views;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId MomentsTex;
    public GPUTextureId SrcDiffuseTex;
    public GPUTextureId DstDiffuseTex;
    public uint Width;
    public uint Height;
    public uint StepSize;
    public uint PassIndex;
    public uint Reserved0;
};

float3 reconstructEyeRelative(float2 pixelCenter, float depth, World3DView view)
{
    float2 uv = pixelCenter * view.ViewportSizeInvSize.zw;
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 h = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    return h.xyz / max(h.w, 1e-6);
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    GiAtrousRoot root = gpu_load_root<GiAtrousRoot>();
    int2 size = int2(root.Width, root.Height);
    int2 p = int2(id.xy);
    if (any(p >= size))
        return;

    int3 p3 = int3(p, 0);
    Texture2D<float4> srcTex = gpu_texture<Texture2D<float4>>(root.SrcDiffuseTex.index);
    RWTexture2D<float4> dstTex = gpu_texture<RWTexture2D<float4>>(root.DstDiffuseTex.index);
    float4 centerDiff = srcTex.Load(p3);

    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    float centerDepth = depthTex.Load(p3);
    if (!(centerDepth > 0.0))
    {
        dstTex[id.xy] = centerDiff;
        return;
    }

    Texture2D<float4> momentsTex = gpu_texture<Texture2D<float4>>(root.MomentsTex.index);
    float4 centerMom = momentsTex.Load(p3);
    float histLen = centerMom.z;
    float relVar = centerMom.w / max(centerMom.x * centerMom.x, 1e-4);
    if (histLen >= 24.0 && relVar < 0.0001)
    {
        dstTex[id.xy] = centerDiff;
        return;
    }

    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    float4 normalSample = normalTex.Load(p3);
    float3 centerNormal = normalize(normalSample.xyz * 2.0 - 1.0);
    float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(p3).a;
    float3 centerGeomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));

    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    float nearPlane = max(view.EyeLocalNear.w, 1e-4);
    float centerLinZ = nearPlane / centerDepth;
    float projScaleY = length(float3(view.CameraVP[0].y, view.CameraVP[1].y, view.CameraVP[2].y));
    float meterPerPx = centerLinZ / max(0.5 * float(size.y) * projScaleY, 1e-5);
    float3 centerPos = reconstructEyeRelative(float2(p) + 0.5, centerDepth, view);

    // Prefilter variance on pass 0 over matching geometry to prevent single-pixel variance dropouts.
    float variance = max(centerMom.w, 0.0);
    if (root.PassIndex == 0u)
    {
        static const float kVarW[3] = { 0.5, 1.0, 0.5 };
        float vSum = 0.0;
        float vWeight = 0.0;
        [unroll]
        for (int vy = -1; vy <= 1; ++vy)
        {
            [unroll]
            for (int vx = -1; vx <= 1; ++vx)
            {
                int2 vp = clamp(p + int2(vx, vy), int2(0), size - 1);
                float vd = depthTex.Load(int3(vp, 0));
                if (!(vd > 0.0) || abs(vd - centerDepth) > 0.05 * min(centerDepth, vd))
                    continue;
                float3 vn = normalize(normalTex.Load(int3(vp, 0)).xyz * 2.0 - 1.0);
                if (dot(centerNormal, vn) < 0.8)
                    continue;
                float kw = kVarW[vy + 1] * kVarW[vx + 1];
                vSum += max(momentsTex.Load(int3(vp, 0)).w, 0.0) * kw;
                vWeight += kw;
            }
        }
        variance = vWeight > 1e-4 ? vSum / vWeight : variance;
    }

    float lowHistBoost = lerp(2.2, 1.0, saturate((histLen - 1.0) / 7.0));
    float passScale = rcp(sqrt(float(1u << min(root.PassIndex, 3u))));
    float sigmaL = max(0.04, 4.0 * sqrt(max(variance, 1e-6)) * passScale * lowHistBoost);
    float centerLum = gi_tonemap_luma(gi_luma(centerDiff.rgb));

    int step = max(1, int(root.StepSize));
    float maxPlaneErr = max(0.04, 1.5 * meterPerPx * float(step));

    static const float kernel1D[3] = { 0.25, 0.5, 0.25 };
    float4 accum = centerDiff * 0.25;
    float weightSum = 0.25;

    [unroll]
    for (int dy = -1; dy <= 1; ++dy)
    {
        [unroll]
        for (int dx = -1; dx <= 1; ++dx)
        {
            if (dx == 0 && dy == 0)
                continue;

            int2 q = p + int2(dx, dy) * step;
            if (any(q < 0) || any(q >= size))
                continue;

            int3 q3 = int3(q, 0);
            float tapDepth = depthTex.Load(q3);
            if (!(tapDepth > 0.0))
                continue;

            // Strict relative depth cutoff avoids any 1px foreground bleed onto newly revealed strips.
            float relDepth = abs(tapDepth - centerDepth) / max(min(tapDepth, centerDepth), 1e-6);
            if (relDepth > 0.05)
                continue;

            float3 tapNormal = normalize(normalTex.Load(q3).xyz * 2.0 - 1.0);
            float cosN = dot(centerNormal, tapNormal);
            if (cosN < 0.8)
                continue;

            float3 tapPos = reconstructEyeRelative(float2(q) + 0.5, tapDepth, view);
            float planeErr = abs(dot(tapPos - centerPos, centerGeomNormal));
            if (planeErr > maxPlaneErr)
                continue;

            float4 tapDiff = srcTex.Load(q3);
            float tapLum = gi_tonemap_luma(gi_luma(tapDiff.rgb));

            float kW = kernel1D[dy + 1] * kernel1D[dx + 1];
            float nW = pow(saturate(cosN), 32.0);
            float dW = exp(-relDepth * 40.0);
            float pW = saturate(1.0 - planeErr / maxPlaneErr);
            float lW = exp(-abs(tapLum - centerLum) / sigmaL);

            float w = kW * nW * dW * pW * lW;
            accum += tapDiff * w;
            weightSum += w;
        }
    }

    dstTex[id.xy] = weightSum > 1e-5 ? accum / weightSum : centerDiff;
}
