#language slang 2025
module World3DRtSunShadowDenoise;

import Core;
import World3DSceneData;

[GPURoot]
public struct RtSunShadowDenoiseRoot
{
    public GPUBufferView Views;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId MotionTex;
    public GPUTextureId RawShadowTex;
    public GPUTextureId PrevHistoryTex;
    public GPUTextureId PrevGeoTex;
    public GPUTextureId OutHistoryTex;
    public GPUTextureId OutGeoTex;
    public GPUTextureId OutShadowTex;
    public uint Width;
    public uint Height;
    public uint Mode;               // 0 = Temporal (sqrt domain), 1 = Spatial Contact-Hardening
    public uint Flags;              // bit 0 = HistoryValid, bit 1 = EnableTemporal, bit 2 = EnableSpatial
    public uint FrameIndex;
    public float MaxHistory;
    public float PenumbraProjScale;
    public float MaxFilterRadiusPx;
    public uint Reserved0;
};

static const float2 kPoisson12[12] = {
    float2(-0.326212, -0.405810),
    float2(-0.840144, -0.073580),
    float2(-0.695914,  0.457137),
    float2(-0.203345,  0.620716),
    float2( 0.962340, -0.194983),
    float2( 0.473434, -0.480026),
    float2( 0.519456,  0.767022),
    float2( 0.185461, -0.893124),
    float2( 0.507431,  0.064425),
    float2( 0.896420,  0.412458),
    float2(-0.321940, -0.932615),
    float2(-0.791559, -0.597710),
};

float3 loadGeomNormal(Texture2D<float4> normTex, Texture2D<float4> emisTex, int2 p)
{
    float4 n = normTex.Load(int3(p, 0));
    float4 e = emisTex.Load(int3(p, 0));
    return decodeGeometryNormal(float2(n.a, e.a));
}

float3 reconstructEyeRel(World3DView view, int2 pixel, float depth)
{
    float2 uv = (float2(pixel) + 0.5) * view.ViewportSizeInvSize.zw;
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 h = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    return h.xyz / max(h.w, 1e-6);
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    RtSunShadowDenoiseRoot root = gpu_load_root<RtSunShadowDenoiseRoot>();
    if (id.x >= root.Width || id.y >= root.Height)
        return;

    int2 pixel = int2(id.xy);
    int2 size = int2(int(root.Width), int(root.Height));
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    float depth = depthTex.Load(int3(pixel, 0));

    if (root.Mode == 0u)
    {
        RWTexture2D<float4> outHist = gpu_texture<RWTexture2D<float4>>(root.OutHistoryTex.index);
        RWTexture2D<float4> outGeo = gpu_texture<RWTexture2D<float4>>(root.OutGeoTex.index);
        if (depth <= 0.0)
        {
            outHist[id.xy] = float4(1.0, 0.0, 1.0, 0.0);
            outGeo[id.xy] = float4(0.0);
            return;
        }

        Texture2D<float4> normTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
        Texture2D<float4> emisTex = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index);
        Texture2D<float2> rawTex = gpu_texture<Texture2D<float2>>(root.RawShadowTex.index);

        float3 centerN = loadGeomNormal(normTex, emisTex, pixel);
        float centerLogDepth = log2(depth);
        float2 centerRaw = rawTex.Load(int3(pixel, 0));
        float centerSqrt = sqrt(saturate(centerRaw.x));
        float centerBlocker = centerRaw.y;

        float m1 = 0.0;
        float m2 = 0.0;
        float wSum = 0.0;
        float minBlocker = centerBlocker > 0.0 ? centerBlocker : 1e20;
        [unroll]
        for (int dy = -1; dy <= 1; ++dy)
        {
            [unroll]
            for (int dx = -1; dx <= 1; ++dx)
            {
                int2 q = pixel + int2(dx, dy);
                if (q.x < 0 || q.y < 0 || q.x >= size.x || q.y >= size.y)
                    continue;
                float qDepth = depthTex.Load(int3(q, 0));
                if (qDepth <= 0.0)
                    continue;
                float relD = abs(qDepth - depth) / max(depth, 1e-5);
                if (relD > 0.05)
                    continue;
                float3 qN = loadGeomNormal(normTex, emisTex, q);
                float nd = dot(centerN, qN);
                if (nd < 0.8)
                    continue;

                float2 qRaw = rawTex.Load(int3(q, 0));
                float qSqrt = sqrt(saturate(qRaw.x));
                float w = (dx == 0 && dy == 0) ? 1.5 : pow(max(nd, 0.0), 8.0);
                m1 += qSqrt * w;
                m2 += qSqrt * qSqrt * w;
                wSum += w;
                if (qRaw.y > 0.0)
                    minBlocker = min(minBlocker, qRaw.y);
            }
        }

        float invW = rcp(max(wSum, 1e-6));
        m1 *= invW;
        m2 *= invW;
        float variance = max(m2 - m1 * m1, 0.0);
        float sigma = sqrt(variance);
        float filteredBlocker = minBlocker < 1e19 ? minBlocker : 0.0;

        float accumSqrt = centerSqrt;
        float accumBlocker = filteredBlocker;
        float histLen = 1.0;

        bool historyValid = (root.Flags & 1u) != 0u && (root.Flags & 2u) != 0u
            && root.PrevHistoryTex.index != 0u && root.PrevHistoryTex.index != 0xffffffffu
            && root.PrevGeoTex.index != 0u && root.PrevGeoTex.index != 0xffffffffu;
        if (historyValid)
        {
            float depthCode = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(int3(pixel, 0)).a;
            float2 prevPixel;
            float expectedLogDepth;
            if (world3d_try_gi_history_position(root.MotionTex, id.xy, uint2(size), depthCode, centerLogDepth, prevPixel, expectedLogDepth))
            {
                Texture2D<float4> prevHistTex = gpu_texture<Texture2D<float4>>(root.PrevHistoryTex.index);
                Texture2D<float4> prevGeoTex = gpu_texture<Texture2D<float4>>(root.PrevGeoTex.index);
                int2 p0 = int2(floor(prevPixel));
                float2 f = prevPixel - float2(p0);
                float2 bWeights[4] = {
                    float2((1.0 - f.x) * (1.0 - f.y), 0.0),
                    float2(f.x * (1.0 - f.y), 0.0),
                    float2((1.0 - f.x) * f.y, 0.0),
                    float2(f.x * f.y, 0.0)
                };
                int2 offs[4] = { int2(0, 0), int2(1, 0), int2(0, 1), int2(1, 1) };

                float histSqrtSum = 0.0;
                float histBlockSum = 0.0;
                float histLenSum = 0.0;
                float histW = 0.0;
                [unroll]
                for (uint i = 0u; i < 4u; ++i)
                {
                    int2 tp = p0 + offs[i];
                    if (tp.x < 0 || tp.y < 0 || tp.x >= size.x || tp.y >= size.y)
                        continue;
                    float4 pGeo = prevGeoTex.Load(int3(tp, 0));
                    if (!world3d_history_geometry_matches(pGeo.w, expectedLogDepth, pGeo.xyz, centerN))
                        continue;
                    float4 ph = prevHistTex.Load(int3(tp, 0));
                    if (!all(isfinite(ph)))
                        continue;
                    float bw = bWeights[i].x;
                    histSqrtSum += ph.r * bw;
                    histBlockSum += ph.g * bw;
                    histLenSum += ph.b * bw;
                    histW += bw;
                }

                if (histW > 0.05)
                {
                    float prevSqrt = histSqrtSum / histW;
                    float prevBlock = histBlockSum / histW;
                    float prevLen = histLenSum / histW;

                    float support = saturate((wSum - 1.5) / 4.0);
                    float minBand = lerp(0.85, 0.05, support);
                    float clampBand = max(2.0 * sigma, minBand);
                    float clampedHist = clamp(prevSqrt, m1 - clampBand, m1 + clampBand);
                    histLen = min(root.MaxHistory, prevLen + 1.0);
                    float alpha = max(rcp(max(root.MaxHistory, 1.0)), rcp(histLen));

                    accumSqrt = lerp(clampedHist, centerSqrt, alpha);
                    if (filteredBlocker > 0.0 && prevBlock > 0.0)
                        accumBlocker = lerp(prevBlock, filteredBlocker, alpha);
                    else
                        accumBlocker = max(filteredBlocker, prevBlock);
                }
            }
        }

        outHist[id.xy] = float4(accumSqrt, accumBlocker, histLen, variance);
        outGeo[id.xy] = float4(centerN, centerLogDepth);
        return;
    }

    // Mode 1: Blocker-distance contact-hardening spatial bilateral filter.
    RWTexture2D<float> outShadow = gpu_texture<RWTexture2D<float>>(root.OutShadowTex.index);
    if (depth <= 0.0)
    {
        outShadow[id.xy] = 1.0;
        return;
    }

    Texture2D<float4> histTex = gpu_texture<Texture2D<float4>>(root.PrevHistoryTex.index);
    float4 centerHist = histTex.Load(int3(pixel, 0));
    float centerSqrt = saturate(centerHist.r);
    float blockerDist = centerHist.g;

    if ((root.Flags & 4u) == 0u)
    {
        outShadow[id.xy] = saturate(centerSqrt * centerSqrt);
        return;
    }

    Texture2D<float4> normTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    Texture2D<float4> emisTex = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index);
    float3 centerN = loadGeomNormal(normTex, emisTex, pixel);

    // Extend blocker distance slightly into immediate penumbra fringe when center had 0 hits.
    if (blockerDist <= 0.0)
    {
        const int2 probeOffs[4] = { int2(2, 0), int2(-2, 0), int2(0, 2), int2(0, -2) };
        [unroll]
        for (uint i = 0u; i < 4u; ++i)
        {
            int2 q = clamp(pixel + probeOffs[i], int2(0), size - 1);
            float4 qh = histTex.Load(int3(q, 0));
            if (qh.g > 0.0 && qh.r < 0.999)
                blockerDist = blockerDist > 0.0 ? min(blockerDist, qh.g) : qh.g;
        }
    }

    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    float3 centerPos = reconstructEyeRel(view, pixel, depth);
    float viewDist = max(length(centerPos), 0.1);
    float radiusPx = clamp(blockerDist * root.PenumbraProjScale / viewDist, 0.0, root.MaxFilterRadiusPx);
    if (radiusPx < 0.35)
    {
        outShadow[id.xy] = saturate(centerSqrt * centerSqrt);
        return;
    }

    float ign = frac(52.9829189 * frac(0.06711056 * float(pixel.x) + 0.00583715 * float(pixel.y)));
    float angle = ign * 6.2831853;
    float s = sin(angle);
    float c = cos(angle);

    float accum = centerSqrt;
    float weightSum = 1.0;
    float planeScale = rcp(max(viewDist * 0.02, 0.02));

    [unroll]
    for (uint i = 0u; i < 12u; ++i)
    {
        float2 off = kPoisson12[i];
        float2 rotOff = float2(off.x * c - off.y * s, off.x * s + off.y * c) * radiusPx;
        int2 tp = int2(round(float2(pixel) + rotOff));
        if (tp.x < 0 || tp.y < 0 || tp.x >= size.x || tp.y >= size.y)
            continue;

        float tDepth = depthTex.Load(int3(tp, 0));
        if (tDepth <= 0.0)
            continue;

        float3 tN = loadGeomNormal(normTex, emisTex, tp);
        float nd = saturate(dot(centerN, tN));
        float nw = pow(nd, 32.0);
        if (nw < 1e-4)
            continue;

        float3 tPos = reconstructEyeRel(view, tp, tDepth);
        float planeErr = abs(dot(tPos - centerPos, centerN)) * planeScale;
        float dw = exp(-planeErr * planeErr);

        float tSqrt = saturate(histTex.Load(int3(tp, 0)).r);
        float w = nw * dw;
        accum += tSqrt * w;
        weightSum += w;
    }

    float filteredSqrt = accum / weightSum;
    outShadow[id.xy] = saturate(filteredSqrt * filteredSqrt);
}
