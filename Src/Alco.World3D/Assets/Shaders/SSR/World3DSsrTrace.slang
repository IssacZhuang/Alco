#language slang 2025
module World3DSsrTrace;

import Core;
import SharedSampler;
import World3DSceneData;
import World3DScreenTrace;
import World3DAtmosphere;

[GPURoot]
public struct SsrTraceRoot
{
    public float4 SsrParams;            // x = maxDistance, y = thickness, z = maxRoughness, w = edgeFade
    public float4 ScreenAndStepParams;  // x = traceWidth, y = traceHeight, z = hizMipCount, w = maxSteps
    public GPUBufferView Views;
    public GPUTextureId HdrInTex;
    public GPUTextureId ColorPyramidTex;
    public GPUTextureId NormalTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId DepthTex;
    public GPUTextureId HiZTex;
    public GPUTextureId BlueNoiseTex;
    public GPUTextureId OutRawColorTex;
    public GPUTextureId OutMetaTex;
    public uint FrameIndex;
    public uint HiZActive;
    public uint RejectBackface;
    public uint ColorPyramidMipCount;
    public uint Reserved0;
};

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    SsrTraceRoot root = gpu_load_root<SsrTraceRoot>();
    uint traceW = uint(root.ScreenAndStepParams.x);
    uint traceH = uint(root.ScreenAndStepParams.y);
    if (id.x >= traceW || id.y >= traceH)
        return;

    RWTexture2D<float4> outColor = gpu_texture<RWTexture2D<float4>>(root.OutRawColorTex.index);
    RWTexture2D<float4> outMeta = gpu_texture<RWTexture2D<float4>>(root.OutMetaTex.index);

    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    uint2 fullDims = max(uint2(view.ViewportSizeInvSize.xy), uint2(1u));

    SsrTraceGrid grid = ssr_trace_grid(int2(fullDims), int2(traceW, traceH));
    int2 fullCoord = grid.receiver(int2(id.xy));
    float2 uv = (float2(fullCoord) + 0.5) * view.ViewportSizeInvSize.zw;

    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.DepthTex.index);
    float depth = depthTex.Load(int3(fullCoord, 0));
    if (depth <= 0.0)
    {
        outColor[id.xy] = float4(0.0);
        outMeta[id.xy] = float4(0.0);
        return;
    }

    Texture2D<float4> matTex = gpu_texture<Texture2D<float4>>(root.MaterialTex.index);
    float3 mat = matTex.Load(int3(fullCoord, 0)).rgb;
    float roughness = clamp(mat.y, 0.02, 1.0);
    float maxRoughness = root.SsrParams.z;
    if (roughness >= maxRoughness)
    {
        outColor[id.xy] = float4(0.0);
        outMeta[id.xy] = float4(uv, 0.0, roughness);
        return;
    }

    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 eyeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    float3 eyeRelPos = eyeH.xyz / max(eyeH.w, 1e-6);
    float viewDist = length(eyeRelPos);
    float3 v = -eyeRelPos / max(viewDist, 1e-6);

    Texture2D<float4> normalTex = gpu_texture<Texture2D<float4>>(root.NormalTex.index);
    float3 n = normalize(normalTex.Load(int3(fullCoord, 0)).xyz * 2.0 - 1.0);
    float ndotV = dot(n, v);
    if (ndotV < -0.15)
    {
        outColor[id.xy] = float4(0.0);
        outMeta[id.xy] = float4(uv, 0.0, roughness);
        return;
    }
    if (ndotV < 0.02)
        n = normalize(n + v * (0.02 - ndotV));

    float3 reflDir = reflect(-v, n);
    float facingWeight = 1.0 - smoothstep(0.25, 0.75, dot(reflDir, v));
    if (facingWeight <= 0.001)
    {
        outColor[id.xy] = float4(0.0);
        outMeta[id.xy] = float4(uv, 0.0, roughness);
        return;
    }

    float maxDist = max(root.SsrParams.x, 1.0);
    float nearPlane = max(view.EyeLocalNear.w, 0.05);
    float originBias = clamp(viewDist * 0.005, 0.02, 0.15);
    float3 rayOrigin = eyeRelPos + n * originBias;
    float4 c0 = mul(float4(rayOrigin, 1.0), view.CameraVP);
    float4 c1 = mul(float4(rayOrigin + reflDir * maxDist, 1.0), view.CameraVP);
    World3DScreenRay ray;
    if (!world3d_project_screen_ray(c0, c1, nearPlane, fullDims, ray))
    {
        outColor[id.xy] = float4(0.0);
        outMeta[id.xy] = float4(uv, 0.0, roughness);
        return;
    }

    // Static spatial-only blue noise eliminates frame-to-frame shimmer on stationary cameras.
    Texture2D<float4> blueNoiseTex = gpu_texture<Texture2D<float4>>(root.BlueNoiseTex.index);
    float4 bn = blueNoiseTex.Load(int3(id.xy & 127u, 0));
    World3DScreenMarch march = { nearPlane, root.SsrParams.y, clamp(uint(root.ScreenAndStepParams.w), 8u, 128u),
        root.HiZActive != 0u ? int(root.ScreenAndStepParams.z) : 0 };
    float startT = min((1.5 + bn.x) / max(ray.pixelLength, 1.0), 0.04);
    World3DScreenHit hit;
    if (!world3d_trace_screen_ray(ray, march, view, depthTex, root.HiZTex, startT, hit))
    {
        outColor[id.xy] = float4(0.0);
        outMeta[id.xy] = float4(uv, 0.0, roughness);
        return;
    }

    float2 hitUv = hit.uv;
    int2 hitPx = hit.pixel;
    float finalSceneLinZ = hit.linearDepth;
    float hitWorldDist = length(hit.eyeRelative - eyeRelPos);
    if (hitWorldDist < originBias * 1.25 || hitWorldDist > maxDist * 1.05)
    {
        outColor[id.xy] = float4(0.0);
        outMeta[id.xy] = float4(uv, 0.0, roughness);
        return;
    }

    if (root.RejectBackface != 0u)
    {
        float3 hitNormal = normalize(normalTex.Load(int3(hitPx, 0)).xyz * 2.0 - 1.0);
        if (dot(reflDir, hitNormal) > 0.15)
        {
            outColor[id.xy] = float4(0.0);
            outMeta[id.xy] = float4(uv, 0.0, roughness);
            return;
        }
    }

    Texture2D<float4> hdrIn = gpu_texture<Texture2D<float4>>(root.HdrInTex.index);
    float3 cCenter = hdrIn.SampleLevel(shared_sampler_linear_clamp(), hitUv, 0.0).rgb;

    float projScaleY = length(float3(view.CameraVP[0].y, view.CameraVP[1].y, view.CameraVP[2].y));
    float coneTanHalf = roughness * roughness * 1.25;
    float coneRadiusPx = hitWorldDist * coneTanHalf * (0.5 * float(fullDims.y) * projScaleY) / max(finalSceneLinZ, 0.25);
    float minRoughLod = roughness * roughness * 3.5;
    float targetLod = max(log2(max(coneRadiusPx, 1.0)), minRoughLod);
    float maxTotalLod = float(root.ColorPyramidMipCount);
    float clampedLod = clamp(targetLod, 0.0, maxTotalLod);

    float3 hitColor = cCenter;
    if (root.ColorPyramidMipCount > 0u && root.ColorPyramidTex.index != 0u && clampedLod > 0.01)
    {
        Texture2D<float4> colorPyr = gpu_texture<Texture2D<float4>>(root.ColorPyramidTex.index);
        SamplerState clampSampler = shared_sampler_linear_clamp();
        if (clampedLod < 1.0)
        {
            float3 mip0Color = colorPyr.SampleLevel(clampSampler, hitUv, 0.0).rgb;
            hitColor = lerp(cCenter, mip0Color, clampedLod);
        }
        else
        {
            float pyrLod = min(clampedLod - 1.0, max(maxTotalLod - 1.0, 0.0));
            float3 pyrCenter = colorPyr.SampleLevel(clampSampler, hitUv, pyrLod).rgb;
            hitColor = pyrCenter;

            float overflow = targetLod - maxTotalLod;
            if (overflow > 0.15)
            {
                static const float2 diskOffsets[4] = {
                    float2( 0.85,  0.25),
                    float2(-0.25,  0.85),
                    float2(-0.85, -0.25),
                    float2( 0.25, -0.85)
                };
                float2 mipTexelUv = float2(float(1u << min(root.ColorPyramidMipCount, 12u))) * view.ViewportSizeInvSize.zw;
                float2 tapRadiusUv = mipTexelUv * clamp(exp2(min(overflow, 2.0)) - 1.0, 0.0, 2.5);
                float3 accum = pyrCenter;
                [unroll]
                for (uint ti = 0u; ti < 4u; ++ti)
                {
                    float2 rotOff = float2(
                        diskOffsets[ti].x * bn.z - diskOffsets[ti].y * bn.w,
                        diskOffsets[ti].x * bn.w + diskOffsets[ti].y * bn.z);
                    float2 tapUv = clamp(hitUv + rotOff * tapRadiusUv, float2(0.002), float2(0.998));
                    accum += colorPyr.SampleLevel(clampSampler, tapUv, pyrLod).rgb;
                }
                hitColor = accum * 0.2;
            }
        }
    }

    float edgeFade = max(root.SsrParams.w, 0.01);
    float edgeDist = min(min(hitUv.x, 1.0 - hitUv.x), min(hitUv.y, 1.0 - hitUv.y));
    float borderWeight = smoothstep(0.0, edgeFade, edgeDist);
    float distWeight = 1.0 - smoothstep(0.75, 1.0, saturate(hitWorldDist / maxDist));
    float confidence = saturate(borderWeight * distWeight * facingWeight);

    outColor[id.xy] = float4(hitColor, confidence);
    outMeta[id.xy] = float4(hitUv, max(hitWorldDist, 0.01), roughness);
}
