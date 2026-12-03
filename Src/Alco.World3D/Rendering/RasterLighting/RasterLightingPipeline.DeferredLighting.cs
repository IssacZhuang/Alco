using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed partial class RasterLightingPipeline
    {
        [StructLayout(LayoutKind.Sequential, Size = 176)]
        private struct DeferredLightingRoot
        {
            public GPUBufferView Views;
            public GPUBufferView ShadowFrame;
            public GPUTextureId Albedo;
            public GPUTextureId Normal;
            public GPUTextureId Material;
            public GPUTextureId Emissive;
            public GPUTextureId Depth;
            public GPUTextureId Hdr;
            public GPUTextureId GiDiffuse;
            public GPUTextureId GiSpecular;
            public Vector4 SunDirectionAndIntensity;
            public Vector4 SunColorAndDiscCosRadius;
            public Vector4 Atmosphere;
            public Vector4 Sky;
            public Vector4 SkyHorizonAndDiscBrightness;
            public Vector4 SkyZenith;
            public GPUBufferView LocalLighting;
            public GPUTextureId GiRawDiffuse;
            public GPUTextureId MotionVectors;
            public uint GiFlags;
            public float GiDiffuseScale;
            public float GiSpecularScale;
            public uint Reserved1;
        }

        private sealed class DeferredLightingNode(RasterLightingPipeline pipeline, RenderChain chain, Shader shader) : IRenderGraphNode
        {
            private const uint GroupSize = 8;

            private readonly RasterLightingPipeline _pipeline = pipeline;
            private readonly RenderChain _chain = chain;
            private readonly Shader _shader = shader;
            private RGTexture _hdr;
            private World3DLighting? _cachedLighting;
            private DeferredLightingRoot _cachedEnvironment;

            void IRenderGraphNode.Setup(RenderGraphBuilder builder)
            {
                World3DScene scene = _pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                BufferSlice views = scene._frameViews;
                bool active = builder.HasOutput && gbuffer.Depth.IsValid && !views.IsEmpty;
                if (!active)
                    return;

                _hdr = builder.CreateTexture(new RGTextureDesc
                {
                    Name = "World3D.HDR",
                    Extent = builder.GetExtent(gbuffer.Depth),
                    Format = Format.Rgba16Float,
                });
                _chain.Reset(_hdr);

                RenderGraphPassBuilder pass = builder.AddPass("World3D.DeferredLighting");
                pass.Read(builder.ImportBuffer(views.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                if (!_pipeline._frameShadowData.IsEmpty)
                    pass.Read(builder.ImportBuffer(_pipeline._frameShadowData.Buffer!, "World3D.ShadowFrame"), RGUsage.ComputeRead);
                if (_pipeline._frameShadowArrayRG.IsValid)
                    pass.Read(_pipeline._frameShadowArrayRG, RGUsage.ComputeRead);
                if (_pipeline._frameShadowMinMaxRG.IsValid)
                    pass.Read(_pipeline._frameShadowMinMaxRG, RGUsage.ComputeRead);
                if (_pipeline._frameFarHeightRG.IsValid)
                    pass.Read(_pipeline._frameFarHeightRG, RGUsage.ComputeRead);
                if (scene._frameCloudShadowRG.IsValid)
                    pass.Read(scene._frameCloudShadowRG, RGUsage.ComputeRead);
                if (_pipeline._frameRsmFluxRG.IsValid)
                    pass.Read(_pipeline._frameRsmFluxRG, RGUsage.ComputeRead);
                if (scene._frameCurrHiZ.IsValid)
                    pass.Read(scene._frameCurrHiZ, RGUsage.ComputeRead);
                if (_pipeline._frameGiOutputDiffuseRG.IsValid)
                    pass.Read(_pipeline._frameGiOutputDiffuseRG, RGUsage.ComputeRead);
                if (_pipeline._frameGiOutputSpecularRG.IsValid)
                    pass.Read(_pipeline._frameGiOutputSpecularRG, RGUsage.ComputeRead);
                if (_pipeline._frameGiRawDiffuseRG.IsValid)
                    pass.Read(_pipeline._frameGiRawDiffuseRG, RGUsage.ComputeRead);
                pass.Read(gbuffer.Albedo, RGUsage.ComputeRead);
                pass.Read(gbuffer.Normal, RGUsage.ComputeRead);
                pass.Read(gbuffer.Material, RGUsage.ComputeRead);
                pass.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                pass.Read(gbuffer.Depth, RGUsage.ComputeRead);
                if (scene.LightingDebugView == World3DLightingDebugView.MotionVectors)
                    pass.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
                _pipeline.ReadClusteredLocalLighting(builder, pass, RGUsage.ComputeRead);
                pass.Write(_hdr, RGUsage.ComputeWrite);
            }

            void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
            {
                World3DScene scene = _pipeline._scene;
                World3DLighting lighting = scene.Lighting;
                if (_cachedLighting != lighting)
                {
                    _cachedEnvironment = EvaluateEnvironment(in lighting);
                    _cachedLighting = lighting;
                }

                GBufferTargets gbuffer = scene._gbufferTargets;
                DeferredLightingRoot root = _cachedEnvironment;
                root.Views = scene._frameViews.View;
                root.ShadowFrame = _pipeline._frameShadowData.View;
                root.Albedo = GPUTextureId.FromSampled(context.GetTexture(gbuffer.Albedo));
                root.Normal = GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal));
                root.Material = GPUTextureId.FromSampled(context.GetTexture(gbuffer.Material));
                root.Emissive = GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive));
                root.Depth = GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth));
                if (scene.LightingDebugView == World3DLightingDebugView.MotionVectors)
                    root.MotionVectors = GPUTextureId.FromSampled(context.GetTexture(gbuffer.MotionVectors));
                root.Hdr = GPUTextureId.FromStorage(context.GetTexture(_hdr));
                root.LocalLighting = _pipeline.GetLocalLightingFrameView(in context);

                if (_pipeline._recordedRasterGiEnabled && _pipeline._frameGiOutputDiffuseRG.IsValid && _pipeline._frameGiOutputSpecularRG.IsValid)
                {
                    root.GiFlags = 1u;
                    root.GiDiffuse = GPUTextureId.FromSampled(context.GetTexture(_pipeline._frameGiOutputDiffuseRG));
                    root.GiSpecular = GPUTextureId.FromSampled(context.GetTexture(_pipeline._frameGiOutputSpecularRG));
                    root.GiRawDiffuse = _pipeline._frameGiRawDiffuseRG.IsValid
                        ? GPUTextureId.FromSampled(context.GetTexture(_pipeline._frameGiRawDiffuseRG))
                        : GPUTextureId.Invalid;
                    root.GiDiffuseScale = MathF.Max(0f, _pipeline.RasterGi.IndirectDiffuseIntensity);
                    root.GiSpecularScale = _pipeline.Ssr.Enabled && _pipeline.Ssr.DisableRasterGiSpecularFallback
                        ? 0f
                        : MathF.Max(0f, _pipeline.RasterGi.IndirectSpecularIntensity);
                }
                else
                {
                    root.GiFlags = 0u;
                    root.GiDiffuse = GPUTextureId.Invalid;
                    root.GiSpecular = GPUTextureId.Invalid;
                    root.GiRawDiffuse = GPUTextureId.Invalid;
                    root.GiDiffuseScale = 0f;
                    root.GiSpecularScale = 0f;
                }

                Extent3D extent = context.GetExtent(_hdr);
                Extent3D groups = new((extent.X + GroupSize - 1) / GroupSize, (extent.Y + GroupSize - 1) / GroupSize, 1);
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(_shader, in root, groups);
            }

            private static DeferredLightingRoot EvaluateEnvironment(in World3DLighting lighting)
            {
                EvaluateFilteredSkyAndSun(in lighting, out Vector3 directionToSun, out Vector3 sunColor,
                    out float sunIntensity, out Vector3 horizon, out Vector3 zenith);

                return new DeferredLightingRoot
                {
                    SunDirectionAndIntensity = new Vector4(directionToSun, sunIntensity),
                    SunColorAndDiscCosRadius = new Vector4(sunColor, Math.Clamp(lighting.SunDiscCosRadius, 0.0f, 0.9999999f)),
                    Atmosphere = new Vector4(lighting.RayleighScale, lighting.MieScale,
                        Math.Clamp(lighting.MieAnisotropy, -0.99f, 0.99f), lighting.SkyExposure),
                    Sky = new Vector4(lighting.StarIntensity, lighting.NightFloor, lighting.SunRadianceScale, lighting.AmbientFloor),
                    SkyHorizonAndDiscBrightness = new Vector4(horizon, lighting.SunDiscBrightness),
                    SkyZenith = new Vector4(zenith, 0.0f),
                };
            }
        }
    }
}
