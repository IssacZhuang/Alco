#language slang 2025
module World3DVolumetricLightMarchTracer;

import Core;
import World3DSceneData;
import World3DShadowSample;
import World3DTracerCommon;
import World3DVolumetricLightMarch;

[GPURoot]
public struct VolumetricLightMarchTracerRoot
{
    public float4 FogParams;
    public float4 LightParams;
    public float4 AmbientAndAlt;
    public float4 AtmosphereParams;
    public GPUBufferView Views;
    public GPUBufferView ShadowFrame;
    public GPUTextureId DepthTex;
    public GPUTextureId OutScatterTex;
    public uint TraceWidth;
    public uint TraceHeight;
    public uint StepCount;
    public uint FrameIndex;
    public GPUBufferView Directory;
};

struct TracerVolLightSunShadow : IVolLightSunShadow
{
    float sample(World3DShadowFrameGpu frame, World3DView view, GPUBufferView directory, float3 eyeRelPos, float3 sunDir)
    {
        float cloudShadow = world3d_sample_cloud_shadow(frame, view, eyeRelPos);
        if ((frame.Flags & WORLD3D_SHADOW_FLAG_ENABLED) == 0u || (frame.Flags & WORLD3D_SHADOW_FLAG_TLAS_ACTIVE) == 0u)
            return cloudShadow;
        if (sunDir.z <= 0.002)
            return 0.0;

        float3 origin = world3d_tracer_anchor_relative_pos(view, eyeRelPos);
        float tMax = max(frame.FarCascadeParams.z, 10.0);
        bool alphaMask = (frame.Flags & WORLD3D_SHADOW_FLAG_ALPHA_MASK) != 0u;
        return world3d_tracer_trace_sun_visibility_fast(directory, origin, sunDir, 0.002, tMax, TRACER_MASK_SUN_SHADOW, alphaMask)
            * cloudShadow;
    }
};

VolumetricLightMarchRoot toSharedRoot(VolumetricLightMarchTracerRoot src)
{
    VolumetricLightMarchRoot dst;
    dst.FogParams = src.FogParams;
    dst.LightParams = src.LightParams;
    dst.AmbientAndAlt = src.AmbientAndAlt;
    dst.AtmosphereParams = src.AtmosphereParams;
    dst.Views = src.Views;
    dst.ShadowFrame = src.ShadowFrame;
    dst.DepthTex = src.DepthTex;
    dst.OutScatterTex = src.OutScatterTex;
    dst.TraceWidth = src.TraceWidth;
    dst.TraceHeight = src.TraceHeight;
    dst.StepCount = src.StepCount;
    dst.FrameIndex = src.FrameIndex;
    dst.Directory = src.Directory;
    return dst;
}

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    VolumetricLightMarchRoot root = toSharedRoot(gpu_load_root<VolumetricLightMarchTracerRoot>());
    world3d_volumetric_light_march(id, root, TracerVolLightSunShadow());
}
