#language slang 2025
module World3DBentCones;

import Core;
import World3DSceneData;

[GPURoot]
public struct BentConesRoot
{
    public GPUBufferView Views;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId HiZ;
    public GPUTextureId SrcBentConesTex;
    public GPUTextureId OutBentConesTex;
    public uint Width;
    public uint Height;
    public uint HiZMipCount;
    public uint FrameIndex;
    public uint Mode; // 0 = GTAO 2x4x2 horizon search, 1 = 3x3 bilateral spatial cleanup
    public float RadiusMeters;
};

float3 reconstructEyePos(float2 pixelCenter, float depth, World3DView view)
{
    float2 uv = pixelCenter * view.ViewportSizeInvSize.zw;
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 h = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    return h.xyz / max(h.w, 1e-6);
}

void gtaoIntegrateSide(float a, float g, out float vis, out float wV, out float wT)
{
    float sinG = sin(g);
    float cosG = cos(g);
    vis = 0.25 * (-cos(2.0 * a - g) + cosG + 2.0 * a * sinG);
    wV = (cosG - cos(3.0 * a - g)) / 12.0 + (cosG - cos(a + g)) * 0.25;
    wT = 0.5 * (sin(a - g) + sinG) - (sin(3.0 * a - g) + sinG) / 12.0 - 0.25 * (sin(a + g) - sinG);
}

float loadHorizonDepth(BentConesRoot root, Texture2D<float> depthTex, int2 tapPx, int2 size, float stepPx)
{
    if (root.HiZ.index != 0u && root.HiZ.index != 0xffffffffu && root.HiZMipCount > 0u && stepPx >= 6.0)
    {
        Texture2D<float2> hiZTex = gpu_texture<Texture2D<float2>>(root.HiZ.index);
        uint mip = min(uint(max(1, int(floor(log2(stepPx * 0.25))))), min(root.HiZMipCount, 3u));
        int2 mipDims = max(int2(1), size >> int(mip));
        int2 cell = clamp(tapPx >> int(mip), int2(0), mipDims - 1);
        return hiZTex.Load(int3(cell, int(mip) - 1)).y;
    }
    return depthTex.Load(int3(clamp(tapPx, int2(0), size - 1), 0));
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    BentConesRoot root = gpu_load_root<BentConesRoot>();
    int2 size = int2(root.Width, root.Height);
    int2 p = int2(id.xy);
    if (any(p >= size))
        return;

    int3 p3 = int3(p, 0);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    RWTexture2D<float4> outTex = gpu_texture<RWTexture2D<float4>>(root.OutBentConesTex.index);

    float centerDepth = depthTex.Load(p3);
    if (!(centerDepth > 0.0))
    {
        outTex[id.xy] = float4(0.5, 0.5, 1.0, 1.0);
        return;
    }

    float3 centerNormal = normalize(normalTex.Load(p3).xyz * 2.0 - 1.0);

    if (root.Mode == 1u)
    {
        Texture2D<float4> srcTex = gpu_texture<Texture2D<float4>>(root.SrcBentConesTex.index);
        float4 centerBc = srcTex.Load(p3);
        float3 bentSum = normalize(centerBc.rgb * 2.0 - 1.0);
        float aoSum = centerBc.a;
        float wSum = 1.0;

        static const float kW[3] = { 0.75, 1.0, 0.75 };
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
                float3 tapNormal = normalize(normalTex.Load(q3).xyz * 2.0 - 1.0);
                float cosN = dot(centerNormal, tapNormal);
                if (cosN < 0.8)
                    continue;
                float w = kW[dy + 1] * kW[dx + 1] * pow(saturate(cosN), 16.0) * exp(-relDepth * 40.0);
                float4 tapBc = srcTex.Load(q3);
                bentSum += normalize(tapBc.rgb * 2.0 - 1.0) * w;
                aoSum += tapBc.a * w;
                wSum += w;
            }
        }
        float lenB = length(bentSum);
        float3 bentOut = lenB > 1e-4 ? (bentSum / lenB) : centerNormal;
        outTex[id.xy] = float4(bentOut * 0.5 + 0.5, saturate(aoSum / max(wSum, 1e-4)));
        return;
    }

    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    float3 centerPos = reconstructEyePos(float2(p) + 0.5, centerDepth, view);
    float3 viewDir = -normalize(centerPos);
    float nearPlane = max(view.EyeLocalNear.w, 1e-4);
    float centerLinZ = nearPlane / centerDepth;
    float projScaleY = length(float3(view.CameraVP[0].y, view.CameraVP[1].y, view.CameraVP[2].y));
    float metersPerPixel = centerLinZ / max(0.5 * float(size.y) * projScaleY, 1e-5);
    float radiusMeters = max(root.RadiusMeters, 0.05);
    float pixelRadius = clamp(radiusMeters / max(metersPerPixel, 1e-5), 2.0, 64.0);
    float3 originPos = centerPos + centerNormal * max(metersPerPixel * 0.5, 0.002);

    float3 eyeRayCenter = reconstructEyePos(float2(p) + 0.5, 1.0, view);
    float ign = frac(52.9829189 * frac(dot(float2(p), float2(0.06711056, 0.00583715))));
    float temporal = frac(ign + 0.61803399 * float(root.FrameIndex & 63u));
    float stepJitter = frac(ign * 7.13 + 0.38196601 * float(root.FrameIndex & 63u));

    float visTotal = 0.0;
    float openVisTotal = 0.0;
    float3 bentAccum = float3(0.0);

    [unroll]
    for (uint slice = 0u; slice < 2u; ++slice)
    {
        float phi = (float(slice) + temporal) * 1.5707963;
        float2 dirPx = float2(cos(phi), sin(phi));
        float3 stepEyeRay = reconstructEyePos(float2(p) + 0.5 + dirPx, 1.0, view) - eyeRayCenter;
        float3 tangentOrtho = stepEyeRay - viewDir * dot(stepEyeRay, viewDir);
        float tangLen = length(tangentOrtho);
        if (tangLen <= 1e-6)
            continue;
        float3 projSliceDir = tangentOrtho / tangLen;
        float3 slicePlaneN = normalize(cross(viewDir, projSliceDir));

        float3 projN = centerNormal - slicePlaneN * dot(centerNormal, slicePlaneN);
        float projNLen = max(length(projN), 1e-4);
        float cosGamma = clamp(dot(projN, viewDir) / projNLen, -1.0, 1.0);
        float gamma = (dot(projN, projSliceDir) >= 0.0 ? 1.0 : -1.0) * acos(cosGamma);

        float hOpenPos = min(gamma + 1.5707963, 3.14159265);
        float hOpenNeg = max(gamma - 1.5707963, -3.14159265);
        float maxCosPos = cos(hOpenPos);
        float maxCosNeg = cos(-hOpenNeg);

        [unroll]
        for (uint k = 0u; k < 4u; ++k)
        {
            float fracStep = (float(k) + 0.15 + 0.7 * stepJitter) * 0.25;
            float stepPx = max(1.0, (fracStep * fracStep) * pixelRadius);

            // +side
            int2 tapPosPx = int2(floor(float2(p) + 0.5 + dirPx * stepPx));
            if (all(tapPosPx >= 0) && all(tapPosPx < size))
            {
                float dPos = loadHorizonDepth(root, depthTex, tapPosPx, size, stepPx);
                if (dPos > 0.0)
                {
                    float3 delta = reconstructEyePos(float2(tapPosPx) + 0.5, dPos, view) - originPos;
                    float dist = length(delta);
                    if (dist > 1e-4)
                    {
                        float cosElev = dot(delta / dist, viewDir);
                        float normD = dist / radiusMeters;
                        float falloff = 1.0 - tanh(normD * normD);
                        float weightedCos = lerp(maxCosPos, max(cosElev, maxCosPos), falloff);
                        maxCosPos = max(maxCosPos, weightedCos);
                    }
                }
            }

            // -side
            int2 tapNegPx = int2(floor(float2(p) + 0.5 - dirPx * stepPx));
            if (all(tapNegPx >= 0) && all(tapNegPx < size))
            {
                float dNeg = loadHorizonDepth(root, depthTex, tapNegPx, size, stepPx);
                if (dNeg > 0.0)
                {
                    float3 delta = reconstructEyePos(float2(tapNegPx) + 0.5, dNeg, view) - originPos;
                    float dist = length(delta);
                    if (dist > 1e-4)
                    {
                        float cosElev = dot(delta / dist, viewDir);
                        float normD = dist / radiusMeters;
                        float falloff = 1.0 - tanh(normD * normD);
                        float weightedCos = lerp(maxCosNeg, max(cosElev, maxCosNeg), falloff);
                        maxCosNeg = max(maxCosNeg, weightedCos);
                    }
                }
            }
        }

        float h1 = min(acos(clamp(maxCosPos, -1.0, 1.0)), hOpenPos);
        float h2 = max(-acos(clamp(maxCosNeg, -1.0, 1.0)), hOpenNeg);
        h1 = max(h1, h2);

        float vis1, wV1, wT1;
        float vis2, wV2, wT2;
        float openVis1, openVis2, unusedA, unusedB;
        gtaoIntegrateSide(h1, gamma, vis1, wV1, wT1);
        gtaoIntegrateSide(-h2, -gamma, vis2, wV2, wT2);
        gtaoIntegrateSide(hOpenPos, gamma, openVis1, unusedA, unusedB);
        gtaoIntegrateSide(-hOpenNeg, -gamma, openVis2, unusedA, unusedB);

        visTotal += (vis1 + vis2) * projNLen;
        openVisTotal += (openVis1 + openVis2) * projNLen;
        bentAccum += ((wV1 + wV2) * viewDir + (wT1 - wT2) * projSliceDir) * projNLen;
    }

    float ao = saturate(visTotal / max(openVisTotal, 1e-4));
    float bentLen = length(bentAccum);
    float3 bentNormal = bentLen > 1e-4 ? (bentAccum / bentLen) : centerNormal;
    outTex[id.xy] = float4(bentNormal * 0.5 + 0.5, ao);
}
