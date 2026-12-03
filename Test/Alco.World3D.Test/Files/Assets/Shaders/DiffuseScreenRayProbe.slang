#language slang 2025
module DiffuseScreenRayProbe;

import Core;
import SharedSampler;
import World3DSceneData;
import World3DScreenTrace;

[GPURoot]
public struct ProbeRoot
{
    public GPUBufferView View, Rays, Results;
    public GPUTextureId Depth, HiZ, Normal, Emissive, Source, OutSource;
};

struct ProbeRay
{
    float3 origin; float range;
    float3 direction; uint budget;
};

// Read back named fields rather than depending on the common sample's internal layout.
struct ProbeResult
{
    uint kind, reason; float confidence, axialClearDistance;
    float2 uv; int2 pixel;
    float3 eyeRelative; float linearDepth;
    float3 direction; float resolved;
    float3 radiance; float residualWeight;
    uint cellAdvances, depthLoads, hiZLoads, skyProofs;
};

[shader("compute")]
[numthreads(1, 1, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    ProbeRoot root = gpu_load_root<ProbeRoot>();
    World3DView view = gpu_load<World3DView>(root.View);
    uint2 dims = uint2(view.ViewportSizeInvSize.xy);
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.Depth.index);
    if (root.Rays.Index == 0u)
    {
        // Run the same producer once per full pixel, including the real RGBA16F store before ray sampling.
        int3 pixel = int3(id.xy, 0);
        float depth = depthTex.Load(pixel);
        float4 source = 0.0;
        if (depth > 0.0)
        {
            source = gpu_texture<Texture2D<float4>>(root.Source.index).Load(pixel);
            source.a = world3d_diffuse_source_alpha(depthTex, shared_sampler_nearest_clamp(), pixel.xy,
                int2(dims), view.ViewportSizeInvSize.zw, depth, source.a);
        }
        gpu_texture<RWTexture2D<float4>>(root.OutSource.index)[id.xy] = source;
        return;
    }
    ProbeRay ray = gpu_load<ProbeRay>(root.Rays, id.x);
    float4 clip = mul(float4(ray.origin, 1.0), view.CameraVP);
    int2 receiver = int2((clip.xy / clip.w * float2(0.5, -0.5) + 0.5) * float2(dims));
    World3DScreenMarch march = {view.EyeLocalNear.w, 0.05, ray.budget, 1};
    World3DDiffuseScreenWork work = (World3DDiffuseScreenWork)0;
    World3DDiffuseScreenSample s = world3d_trace_diffuse_screen_ray<true>(clip, ray.direction, float3(0, 1, 0),
        ray.range, dims, march, view, depthTex, root.HiZ,
        root.Normal, root.Emissive, root.Source, receiver, work);
    float axialClearDistance;
    float residualWeight = s.continuationWeight(axialClearDistance);
    ProbeResult result = {s.kind, s.reason, s.hit.confidence, axialClearDistance, s.hit.uv, s.hit.pixel,
        s.hit.eyeRelative, s.hit.linearDepth, s.direction, s.resolved, s.radiance, residualWeight,
        work.cellAdvances, work.depthLoads, work.hiZLoads, work.skyProofs};
    gpu_store(root.Results, id.x, result);
}
