#language slang 2025
module World3DGiResolve;

import Core;
import World3DSceneData;
import World3DGiCommon;

[GPURoot]
public struct GiResolveRoot
{
    public GPUBufferView Frame;
    public GPUBufferView Views;
    public GPUBufferView MissResults;
    public GPUTextureId DepthTex;
    public GPUTextureId NormalTex;
    public GPUTextureId EmissiveTex;
    public GPUTextureId MaterialTex;
    public GPUTextureId ReceiverOffsets;
    public GPUTextureId CellFlagsTex;
    public GPUTextureId OutDiffuseTex;
    public GPUTextureId OutSpecularTex;
    public uint MaxRaysPerCell;
    public uint Reserved0;
};

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID)
{
    GiResolveRoot root = gpu_load_root<GiResolveRoot>();
    World3DSharedGiFrameGpu frame = gpu_load<World3DSharedGiFrameGpu>(root.Frame, 0u);
    uint2 traceSize = uint2(frame.TraceWidth, frame.TraceHeight);
    if (any(id.xy >= traceSize))
        return;

    uint cellFlags = gpu_texture<Texture2D<uint>>(root.CellFlagsTex.index).Load(int3(id.xy, 0));
    if ((cellFlags & (WORLD3D_GI_CELL_SKY | WORLD3D_GI_CELL_FALLBACK_DIRECT)) != 0u)
        return;

    uint2 fullSize = uint2(frame.FullWidth, frame.FullHeight);
    uint frameIdx = uint(frame.SkyZenithAndFrameIndex.w);
    uint2 fullPixel = voxel_trace_receiver(id.xy, frameIdx, frame.HalfResMode, fullSize, root.ReceiverOffsets);
    float depth = gpu_texture<Texture2D<float>>(root.DepthTex.index).Load(int3(int2(fullPixel), 0));
    if (depth == 0.0)
        return;

    World3DView view = gpu_load<World3DView>(root.Views, 0u);
    int3 fullCoord = int3(int2(fullPixel), 0);
    float2 uv = (float2(fullPixel) + 0.5) * view.ViewportSizeInvSize.zw;
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 eyeRelativeH = mul(float4(ndc, depth, 1.0), view.CameraInvVP);
    float3 eyeRelPos = eyeRelativeH.xyz / max(eyeRelativeH.w, 1e-6);

    float4 normalSample = gpu_texture<Texture2D<float4>>(root.NormalTex.index).Load(fullCoord);
    float geomY = gpu_texture<Texture2D<float4>>(root.EmissiveTex.index).Load(fullCoord).a;
    float3 shadingNormal = normalize(normalSample.xyz * 2.0 - 1.0);
    float3 geomNormal = decodeGeometryNormal(float2(normalSample.a, geomY));
    float2 bn = gpu_texture<Texture2D<float4>>(frame.BlueNoiseTex.index).Load(int3(int2(id.xy & 63u), 0)).xy;

    uint maxRays = max(2u, min(root.MaxRaysPerCell, 8u));
    uint lobeCount = min(maxRays, gi_decode_lobe_count(cellFlags, maxRays));
    float2 screenPhase = gi_diffuse_screen_phase(id.xy, frameIdx, bn);
    uint baseSlot = (id.y * traceSize.x + id.x) * maxRays;

    float3 diffAccum;
    float diffuseSkyVis;
    float diffuseNoise;
    gi_resolve_diffuse_lobes(root.MissResults, baseSlot, lobeCount, screenPhase, shadingNormal,
        frame.SkyHorizonAndAmbientFloor.rgb, frame.SkyZenithAndFrameIndex.rgb, frame.SkyHorizonAndAmbientFloor.a,
        diffAccum, diffuseSkyVis, diffuseNoise);

    float3 viewDir = -normalize(eyeRelPos);
    float3 material = gpu_texture<Texture2D<float4>>(root.MaterialTex.index).Load(fullCoord).xyz;
    float3 rawReflDir = reflect(-viewDir, shadingNormal);
    float3 reflDir = rawReflDir;
    if (dot(reflDir, geomNormal) < 0.0)
        reflDir = normalize(reflDir - geomNormal * dot(reflDir, geomNormal) + geomNormal * 0.05);
    float roughness = clamp(material.y, 0.02, 1.0);
    float3 specRadiance = gi_approximate_specular_fallback(reflDir, geomNormal, diffAccum, diffuseSkyVis, roughness,
        frame.SkyHorizonAndAmbientFloor.rgb, frame.SkyZenithAndFrameIndex.rgb, frame.SkyHorizonAndAmbientFloor.a,
        frame.HalfResMode == 0u);

    gpu_texture<RWTexture2D<float4>>(root.OutDiffuseTex.index)[id.xy] = float4(diffAccum, diffuseSkyVis);
    gpu_texture<RWTexture2D<float4>>(root.OutSpecularTex.index)[id.xy] = float4(specRadiance, 1.0 + diffuseNoise);
}
