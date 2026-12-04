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

static const float2 REBLUR_POISSON_8[8] =
{
    float2( 0.250,  0.000),
    float2(-0.254,  0.244),
    float2( 0.036, -0.456),
    float2( 0.434,  0.340),
    float2(-0.625, -0.214),
    float2( 0.141,  0.742),
    float2( 0.569, -0.642),
    float2(-0.916,  0.399),
};

static const float2 REBLUR_POISSON_12[12] =
{
    float2( 0.204,  0.000),
    float2(-0.261,  0.239),
    float2( 0.039, -0.455),
    float2( 0.371,  0.393),
    float2(-0.611, -0.044),
    float2( 0.542, -0.405),
    float2(-0.184,  0.713),
    float2(-0.377, -0.695),
    float2( 0.808,  0.236),
    float2(-0.831,  0.317),
    float2( 0.427, -0.830),
    float2( 0.219,  0.954),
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
    float relVar = centerMom.w / max(centerMom.x * centerMom.x, 4e-6);
    bool reblurMode = (root.Reserved0 & 1u) != 0u;
    if (reblurMode)
    {
        float darkGuard = 1.0 - smoothstep(0.01, 0.12, centerMom.x);
        if (root.PassIndex > 0u && root.PassIndex < 3u && histLen >= 36.0 && relVar < 0.00003 && darkGuard < 0.05)
        {
            dstTex[id.xy] = centerDiff;
            return;
        }
    }
    else if (root.PassIndex > 0u && histLen >= 24.0 && relVar < 0.0001)
    {
        dstTex[id.xy] = centerDiff;
        return;
    }

    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float4> emissiveTex = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index);
    float4 normalSample = normalTex.Load(p3);
    float3 centerNormal = normalize(normalSample.xyz * 2.0 - 1.0);
    float geomY = emissiveTex.Load(p3).a;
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
                if (reblurMode)
                {
                    float vNormA = normalTex.Load(int3(vp, 0)).a;
                    float vGeomY = emissiveTex.Load(int3(vp, 0)).a;
                    float3 vgn = decodeGeometryNormal(float2(vNormA, vGeomY));
                    if (dot(centerGeomNormal, vgn) < 0.85)
                        continue;
                }
                else
                {
                    float3 vn = normalize(normalTex.Load(int3(vp, 0)).xyz * 2.0 - 1.0);
                    if (dot(centerNormal, vn) < 0.8)
                        continue;
                }
                float kw = kVarW[vy + 1] * kVarW[vx + 1];
                vSum += max(momentsTex.Load(int3(vp, 0)).w, 0.0) * kw;
                vWeight += kw;
            }
        }
        variance = vWeight > 1e-4 ? vSum / vWeight : variance;
    }

    if (reblurMode)
    {
        uint frameIdx = (root.Reserved0 >> 8u) & 1023u;
        float lowHistBoost = lerp(2.4, 1.0, saturate((histLen - 1.0) / 7.0));
        float passScale = root.PassIndex == 0u ? 1.0 : rcp(sqrt(float(1u << min(root.PassIndex - 1u, 3u))));
        float3 centerYCoCg = gi_rgb_to_ycocg(gi_tonemap_rgb(centerDiff.rgb));
        float sigmaY = max(0.012 + 0.025 * centerYCoCg.x, 3.6 * sqrt(max(variance, 1e-6)) * passScale * lowHistBoost);

        float disoccT = 1.0 - saturate((histLen - 1.0) / 14.0);
        float varT = saturate(sqrt(relVar) * 2.5);
        float ign = frac(52.9829189 * frac(dot(float2(p), float2(0.06711056, 0.00583715))));
        float angle = (ign + frac(float(frameIdx & 63u) * 0.6180339887) + float(root.PassIndex) * 0.35) * 6.2831853;
        float cosA = cos(angle);
        float sinA = sin(angle);

        if (root.PassIndex == 0u)
        {
            float4 accum = centerDiff * 0.25;
            float weightSum = 0.25;
            float4 isoAccum = float4(0.0);
            float isoWeight = 0.0;

            if (histLen < 6.0)
            {
                float fixRadius = lerp(16.0, 2.0, saturate((histLen - 1.0) / 5.0));
                accum = centerDiff * 0.20;
                weightSum = 0.20;

                [unroll]
                for (uint i = 0u; i < 8u; ++i)
                {
                    float2 o = REBLUR_POISSON_8[i];
                    int2 offset = int2(round(float2(o.x * cosA - o.y * sinA, o.x * sinA + o.y * cosA) * fixRadius));
                    if (all(offset == int2(0)))
                        continue;
                    int2 q = p + offset;
                    if (any(q < 0) || any(q >= size))
                        continue;

                    int3 q3 = int3(q, 0);
                    float tapDepth = depthTex.Load(q3);
                    if (!(tapDepth > 0.0))
                        continue;

                    float relDepth = abs(tapDepth - centerDepth) / max(min(tapDepth, centerDepth), 1e-6);
                    if (relDepth > 0.05)
                        continue;

                    float4 tNorm = normalTex.Load(q3);
                    float tGeomY = emissiveTex.Load(q3).a;
                    float3 tapGeomN = decodeGeometryNormal(float2(tNorm.a, tGeomY));
                    float cosG = dot(centerGeomNormal, tapGeomN);
                    float kW = exp(-1.5 * dot(o, o));

                    float4 tapDiff = float4(0.0);
                    bool loadedTap = false;
                    if (relDepth <= 0.015 && cosG > -0.1)
                    {
                        tapDiff = srcTex.Load(q3);
                        loadedTap = true;
                        float isoW = kW * saturate(1.0 - relDepth / 0.015) * (0.2 + 0.8 * saturate(cosG));
                        isoAccum += tapDiff * isoW;
                        isoWeight += isoW;
                    }

                    if (cosG < 0.85)
                        continue;

                    float maxTapPlaneErr = max(0.04, 1.5 * meterPerPx * max(length(float2(offset)), 1.0));
                    float3 tapPos = reconstructEyeRelative(float2(q) + 0.5, tapDepth, view);
                    float planeErr = abs(dot(tapPos - centerPos, centerGeomNormal));
                    if (planeErr > maxTapPlaneErr)
                        continue;

                    if (!loadedTap)
                        tapDiff = srcTex.Load(q3);
                    float3 tapYCoCg = gi_rgb_to_ycocg(gi_tonemap_rgb(tapDiff.rgb));
                    float dY = abs(tapYCoCg.x - centerYCoCg.x);
                    float dC = length(tapYCoCg.yz - centerYCoCg.yz);
                    float tapHist = momentsTex.Load(q3).z;
                    float histTrust = 1.0 + 0.20 * min(tapHist, 16.0);

                    float nW = pow(saturate(cosG), 16.0);
                    float dW = exp(-relDepth * 40.0);
                    float pW = saturate(1.0 - planeErr / maxTapPlaneErr);
                    float lW = exp(-dY / (sigmaY * 2.0) - dC / (sigmaY * 5.0));

                    float w = kW * nW * dW * pW * lW * histTrust;
                    accum += tapDiff * w;
                    weightSum += w;
                }
            }
            else
            {
                static const float kernel1D[3] = { 0.25, 0.5, 0.25 };
                float maxPlaneErr0 = max(0.04, 1.5 * meterPerPx);
                [unroll]
                for (int dy = -1; dy <= 1; ++dy)
                {
                    [unroll]
                    for (int dx = -1; dx <= 1; ++dx)
                    {
                        if (dx == 0 && dy == 0)
                            continue;
                        int2 q = p + int2(dx, dy);
                        if (any(q < 0) || any(q >= size))
                            continue;

                        int3 q3 = int3(q, 0);
                        float tapDepth = depthTex.Load(q3);
                        if (!(tapDepth > 0.0))
                            continue;

                        float relDepth = abs(tapDepth - centerDepth) / max(min(tapDepth, centerDepth), 1e-6);
                        if (relDepth > 0.05)
                            continue;

                        float4 tNorm = normalTex.Load(q3);
                        float tGeomY = emissiveTex.Load(q3).a;
                        float3 tapGeomN = decodeGeometryNormal(float2(tNorm.a, tGeomY));
                        float cosG = dot(centerGeomNormal, tapGeomN);
                        float kW = kernel1D[dy + 1] * kernel1D[dx + 1];

                        float4 tapDiff = float4(0.0);
                        bool loadedTap = false;
                        if (relDepth <= 0.015 && cosG > -0.1)
                        {
                            tapDiff = srcTex.Load(q3);
                            loadedTap = true;
                            float isoW = kW * saturate(1.0 - relDepth / 0.015) * (0.2 + 0.8 * saturate(cosG));
                            isoAccum += tapDiff * isoW;
                            isoWeight += isoW;
                        }

                        if (cosG < 0.85)
                            continue;

                        float3 tapPos = reconstructEyeRelative(float2(q) + 0.5, tapDepth, view);
                        float planeErr = abs(dot(tapPos - centerPos, centerGeomNormal));
                        if (planeErr > maxPlaneErr0)
                            continue;

                        if (!loadedTap)
                            tapDiff = srcTex.Load(q3);
                        float3 tapYCoCg = gi_rgb_to_ycocg(gi_tonemap_rgb(tapDiff.rgb));
                        float dY = abs(tapYCoCg.x - centerYCoCg.x);
                        float dC = length(tapYCoCg.yz - centerYCoCg.yz);

                        float nW = pow(saturate(cosG), 16.0);
                        float dW = exp(-relDepth * 40.0);
                        float pW = saturate(1.0 - planeErr / maxPlaneErr0);
                        float lW = exp(-dY / sigmaY - dC / (sigmaY * 3.0));

                        float w = kW * nW * dW * pW * lW;
                        accum += tapDiff * w;
                        weightSum += w;
                    }
                }
            }

            float4 result = weightSum > 1e-5 ? accum / weightSum : centerDiff;
            if (weightSum < 0.52 && isoWeight > 1e-4)
            {
                float4 isoAvg = isoAccum / isoWeight;
                float isoFactor = saturate((0.52 - weightSum) / 0.22);
                result.rgb = gi_luma(result.rgb) > gi_luma(isoAvg.rgb)
                    ? lerp(result.rgb, isoAvg.rgb, 0.75 * isoFactor)
                    : lerp(result.rgb, isoAvg.rgb, 0.35 * isoFactor);
                result.a = result.a > isoAvg.a
                    ? lerp(result.a, isoAvg.a, 0.80 * isoFactor)
                    : lerp(result.a, isoAvg.a, 0.35 * isoFactor);
            }
            dstTex[id.xy] = result;
            return;
        }

        float darkFactor = 1.0 - smoothstep(0.01, 0.12, centerYCoCg.x);
        float strength = max(max(disoccT, varT * 0.85), darkFactor * 0.72);
        float blurRadius = root.PassIndex == 1u
            ? lerp(10.0, 32.0, strength)
            : (root.PassIndex == 2u ? lerp(5.5, 18.0, strength) : lerp(2.5, 6.0, max(disoccT, darkFactor * 0.45)));
        float sigmaScaleY = root.PassIndex == 1u ? 1.0 : (root.PassIndex == 2u ? 0.85 : 1.15);
        float sigmaScaleC = root.PassIndex == 1u ? 3.2 : (root.PassIndex == 2u ? 2.8 : 3.0);
        float sigmaC = max(sigmaY * sigmaScaleC, (0.045 + 0.09 * darkFactor) * passScale);
        float centerW = root.PassIndex == 1u ? 0.20 : (root.PassIndex == 2u ? 0.25 : 0.35);
        float centerWC = centerW * 0.5;

        float accumY = centerYCoCg.x * centerW;
        float accumA = centerDiff.a * centerW;
        float weightSumY = centerW;
        float accumY_c = centerYCoCg.x * centerWC;
        float2 accumC = centerYCoCg.yz * centerWC;

        [unroll]
        for (uint i = 0u; i < 12u; ++i)
        {
            if (root.PassIndex >= 3u && i >= 8u)
                break;
            float2 o = root.PassIndex < 3u ? REBLUR_POISSON_12[i] : REBLUR_POISSON_8[min(i, 7u)];
            int2 offset = int2(round(float2(o.x * cosA - o.y * sinA, o.x * sinA + o.y * cosA) * blurRadius));
            if (all(offset == int2(0)))
                continue;
            int2 q = p + offset;
            if (any(q < 0) || any(q >= size))
                continue;

            int3 q3 = int3(q, 0);
            float tapDepth = depthTex.Load(q3);
            if (!(tapDepth > 0.0))
                continue;

            float relDepth = abs(tapDepth - centerDepth) / max(min(tapDepth, centerDepth), 1e-6);
            if (relDepth > 0.05)
                continue;

            float4 tNorm = normalTex.Load(q3);
            float tGeomY = emissiveTex.Load(q3).a;
            float3 tapGeomN = decodeGeometryNormal(float2(tNorm.a, tGeomY));
            float cosG = dot(centerGeomNormal, tapGeomN);
            if (cosG < 0.85)
                continue;

            float maxTapPlaneErr = max(0.025, 0.9 * meterPerPx * max(length(float2(offset)), 1.0));
            float3 tapPos = reconstructEyeRelative(float2(q) + 0.5, tapDepth, view);
            float planeErr = abs(dot(tapPos - centerPos, centerGeomNormal));
            if (planeErr > maxTapPlaneErr)
                continue;

            float4 tapDiff = srcTex.Load(q3);
            float3 tapYCoCg = gi_rgb_to_ycocg(gi_tonemap_rgb(tapDiff.rgb));
            float dY = abs(tapYCoCg.x - centerYCoCg.x);
            float dC = length(tapYCoCg.yz - centerYCoCg.yz);

            float kW = exp(-1.5 * dot(o, o));
            float nW = pow(saturate(cosG), 16.0);
            float dW = exp(-relDepth * 55.0);
            float pW = saturate(1.0 - planeErr / maxTapPlaneErr);
            float wGeo = kW * nW * dW * pW;
            float wY = wGeo * exp(-dY / (sigmaY * sigmaScaleY) - dC / (sigmaY * sigmaScaleC));
            float wC = wGeo * exp(-dY / (sigmaY * sigmaScaleY * 2.5) - dC / sigmaC);

            accumY += tapYCoCg.x * wY;
            accumA += tapDiff.a * wY;
            weightSumY += wY;
            accumY_c += tapYCoCg.x * wC;
            accumC += tapYCoCg.yz * wC;
        }
        float finalY = weightSumY > 1e-5 ? (accumY / weightSumY) : centerYCoCg.x;
        float finalA = weightSumY > 1e-5 ? (accumA / weightSumY) : centerDiff.a;
        float2 finalCoCg = accumY_c > 1e-6 ? ((accumC / accumY_c) * finalY) : centerYCoCg.yz;
        float3 finalRgb = min(gi_untonemap_rgb(gi_ycocg_to_rgb(float3(finalY, finalCoCg))), float3(256.0));
        dstTex[id.xy] = float4(all(isfinite(finalRgb)) ? max(finalRgb, float3(0.0)) : centerDiff.rgb, finalA);
        return;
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
    float4 isoAccum = float4(0.0);
    float isoWeight = 0.0;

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
            float kW = kernel1D[dy + 1] * kernel1D[dx + 1];

            float4 tapDiff = float4(0.0);
            bool loadedTap = false;
            if (root.PassIndex == 0u && relDepth <= 0.015 && cosN > -0.1)
            {
                tapDiff = srcTex.Load(q3);
                loadedTap = true;
                float isoW = kW * saturate(1.0 - relDepth / 0.015) * (0.2 + 0.8 * saturate(cosN));
                isoAccum += tapDiff * isoW;
                isoWeight += isoW;
            }

            if (cosN < 0.8)
                continue;

            float3 tapPos = reconstructEyeRelative(float2(q) + 0.5, tapDepth, view);
            float planeErr = abs(dot(tapPos - centerPos, centerGeomNormal));
            if (planeErr > maxPlaneErr)
                continue;

            if (!loadedTap)
                tapDiff = srcTex.Load(q3);
            float tapLum = gi_tonemap_luma(gi_luma(tapDiff.rgb));

            float nW = pow(saturate(cosN), 32.0);
            float dW = exp(-relDepth * 40.0);
            float pW = saturate(1.0 - planeErr / maxPlaneErr);
            float lW = exp(-abs(tapLum - centerLum) / sigmaL);

            float w = kW * nW * dW * pW * lW;
            accum += tapDiff * w;
            weightSum += w;
        }
    }

    float4 result = weightSum > 1e-5 ? accum / weightSum : centerDiff;
    if (root.PassIndex == 0u && weightSum < 0.52 && isoWeight > 1e-4)
    {
        float4 isoAvg = isoAccum / isoWeight;
        float isoFactor = saturate((0.52 - weightSum) / 0.22);
        result.rgb = gi_luma(result.rgb) > gi_luma(isoAvg.rgb)
            ? lerp(result.rgb, isoAvg.rgb, 0.75 * isoFactor)
            : lerp(result.rgb, isoAvg.rgb, 0.35 * isoFactor);
        result.a = result.a > isoAvg.a
            ? lerp(result.a, isoAvg.a, 0.80 * isoFactor)
            : lerp(result.a, isoAvg.a, 0.35 * isoFactor);
    }
    dstTex[id.xy] = result;
}
