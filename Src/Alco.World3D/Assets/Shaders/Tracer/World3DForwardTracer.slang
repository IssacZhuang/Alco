#language slang 2025
module World3DForwardTracer;

import Core;
import World3DSceneData;
import World3DSurface;
import World3DShadowSample;
import World3DTracerCommon;
import World3DForward;

[GPURoot]
public struct World3DForwardTracerRoot
{
    public float4 SunDirectionAndIntensity;
    public float4 SunColorAndAmbient;
    public float4 SkyHorizonAndRefrScale;
    public float4 SkyZenithAndGiScale;
    public GPUBufferView Directory;
    public GPUBufferView Views;
    public GPUBufferView DrawRefs;
    public GPUBufferView ShadowFrame;
    public GPUBufferView LocalLighting;
    public GPUTextureId DepthTex;
    public GPUTextureId ColorSnapshotTex;
    public GPUTextureId GiDiffuseTex;
    public uint FirstDraw;
    public float RoughnessScale;
    public uint Flags;
};

struct TracerForwardSunShadow : IForwardSunShadow
{
    float sample(World3DShadowFrameGpu frame, World3DView view, GPUBufferView directory,
        float3 eyeRelPos, float3 shadingNormal, float3 geometryNormal, float3 sunDir)
    {
        float cloudShadow = world3d_sample_cloud_shadow(frame, view, eyeRelPos);
        if ((frame.Flags & WORLD3D_SHADOW_FLAG_ENABLED) == 0u || (frame.Flags & WORLD3D_SHADOW_FLAG_TLAS_ACTIVE) == 0u)
            return cloudShadow;
        if (sunDir.z <= 0.002)
            return 0.0;

        float3 origin = world3d_tracer_sun_ray_origin(view, eyeRelPos, geometryNormal, sunDir);
        float tMax = max(frame.FarCascadeParams.z, 10.0);
        bool alphaMask = (frame.Flags & WORLD3D_SHADOW_FLAG_ALPHA_MASK) != 0u;
        return world3d_tracer_trace_sun_visibility_fast(directory, origin, sunDir, 0.002, tMax, TRACER_MASK_SUN_SHADOW, alphaMask)
            * cloudShadow;
    }
};

World3DForwardRoot toSharedRoot(World3DForwardTracerRoot src)
{
    World3DForwardRoot dst;
    dst.SunDirectionAndIntensity = src.SunDirectionAndIntensity;
    dst.SunColorAndAmbient = src.SunColorAndAmbient;
    dst.SkyHorizonAndRefrScale = src.SkyHorizonAndRefrScale;
    dst.SkyZenithAndGiScale = src.SkyZenithAndGiScale;
    dst.Directory = src.Directory;
    dst.Views = src.Views;
    dst.DrawRefs = src.DrawRefs;
    dst.ShadowFrame = src.ShadowFrame;
    dst.LocalLighting = src.LocalLighting;
    dst.DepthTex = src.DepthTex;
    dst.ColorSnapshotTex = src.ColorSnapshotTex;
    dst.GiDiffuseTex = src.GiDiffuseTex;
    dst.FirstDraw = src.FirstDraw;
    dst.RoughnessScale = src.RoughnessScale;
    dst.Flags = src.Flags;
    return dst;
}

[shader("vertex")]
public ForwardVaryings vsMain<T : ISurface>(uint vertexId : SV_VertexID)
{
    World3DForwardRoot root = toSharedRoot(gpu_load_root<World3DForwardTracerRoot>());
    return world3d_forward_vs<T>(root, vertexId, gpu_draw_index());
}

[shader("pixel")]
public float4 psMain<T : ISurface>(ForwardVaryings vertex, bool front : SV_IsFrontFace) : SV_Target0
{
    World3DForwardRoot root = toSharedRoot(gpu_load_root<World3DForwardTracerRoot>());
    return world3d_forward_ps<T, TracerForwardSunShadow>(root, vertex, front, TracerForwardSunShadow());
}
