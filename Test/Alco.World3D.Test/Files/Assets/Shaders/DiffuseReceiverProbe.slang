#language slang 2025
module DiffuseReceiverProbe;

import Core;
import SharedSampler;
import World3DSceneData;

[GPURoot]
public struct ProbeRoot
{
    public GPUBufferView Results;
    public GPUTextureId Depth, Geometry, Motion, Material, Normal;
};

struct Receiver
{
    int x, y;
    float depth;
};

[shader("compute")]
[numthreads(1, 1, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    ProbeRoot root = gpu_load_root<ProbeRoot>();
    Texture2D<float> depthTex = gpu_texture<Texture2D<float>>(root.Depth.index);
    uint2 fullSize;
    depthTex.GetDimensions(fullSize.x, fullSize.y);
    World3DDiffuseReceiverHistory history = { root.Geometry, root.Motion, root.Material, root.Normal };
    float depth;
    uint2 pixel = world3d_select_diffuse_receiver(depthTex, shared_sampler_nearest_clamp(), id.xy, id.z,
        fullSize, rcp(float2(fullSize)), history, depth);
    uint2 traceSize = (fullSize + 1u) / 2u;
    Receiver result = { int(pixel.x), int(pixel.y), depth };
    gpu_store(root.Results, (id.z * traceSize.y + id.y) * traceSize.x + id.x, result);
}
