using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed partial class RasterLightingPipeline
    {
        private RGTexture _frameBounceSourceRG;
        private RGTexture _frameDirectBaseRG;
        private RGTexture _frameReceiverOffsetsRG;
        private World3DLighting? _cachedDeferredLighting;
        private DeferredLightingRoot _cachedDeferredEnvironment;

        [StructLayout(LayoutKind.Sequential, Size = 208)]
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
            public float EmissiveBoost;
            public GPUTextureId BounceSource;
            public GPUTextureId DirectBase;
            public GPUTextureId SsrtgiCoverage;
            public GPUTextureId PreviousGiGeometry;
            public GPUTextureId ReceiverOffsets;
            public uint TraceFrameIndex;
            public GPUTextureId BentCones;
            public float BentConeSpecOccScale;
        }

        private DeferredLightingRoot GetDeferredEnvironment()
        {
            World3DLighting lighting = _scene.Lighting;
            if (_cachedDeferredLighting == lighting)
                return _cachedDeferredEnvironment;

            EvaluateFilteredSkyAndSun(in lighting, out Vector3 directionToSun, out Vector3 sunColor,
                out float sunIntensity, out Vector3 horizon, out Vector3 zenith);
            _cachedDeferredLighting = lighting;
            _cachedDeferredEnvironment = new DeferredLightingRoot
            {
                SunDirectionAndIntensity = new Vector4(directionToSun, sunIntensity),
                SunColorAndDiscCosRadius = new Vector4(sunColor, Math.Clamp(lighting.SunDiscCosRadius, 0.0f, 0.9999999f)),
                Atmosphere = new Vector4(lighting.RayleighScale, lighting.MieScale,
                    Math.Clamp(lighting.MieAnisotropy, -0.99f, 0.99f), lighting.SkyExposure),
                Sky = new Vector4(lighting.StarIntensity, lighting.NightFloor, lighting.SunRadianceScale, lighting.AmbientFloor),
                SkyHorizonAndDiscBrightness = new Vector4(horizon, lighting.SunDiscBrightness),
                SkyZenith = new Vector4(zenith, 0.0f),
            };
            return _cachedDeferredEnvironment;
        }

        private sealed class DeferredLightingNode(RasterLightingPipeline pipeline, RenderChain chain, Shader shader, bool directStage = false) : IRenderGraphNode
        {
            private const uint GroupSize = 8;
            private RGTexture _hdr;
            private RGTexture _previousGiDiffuse;
            private RGTexture _previousGiGeometry;

            void IRenderGraphNode.Setup(RenderGraphBuilder builder)
            {
                if (directStage)
                {
                    pipeline._frameBounceSourceRG = default;
                    pipeline._frameDirectBaseRG = default;
                    pipeline._frameReceiverOffsetsRG = default;
                    if (!pipeline._recordedSsrtgi.Enabled)
                        return;
                }

                World3DScene scene = pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                BufferSlice views = scene._frameViews;
                if (!builder.HasOutput || !gbuffer.Depth.IsValid || views.IsEmpty)
                    return;

                Extent3D extent = builder.GetExtent(gbuffer.Depth);
                _hdr = builder.CreateTexture(new RGTextureDesc
                {
                    Name = directStage ? "World3D.DirectBase" : "World3D.HDR", Extent = extent, Format = Format.Rgba16Float,
                });
                RenderGraphPassBuilder pass = builder.AddPass(directStage ? "World3D.DeferredDirect" : "World3D.DeferredLighting");
                pass.Write(_hdr, RGUsage.ComputeWrite);
                pass.Read(builder.ImportBuffer(views.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                if (!pipeline._frameShadowData.IsEmpty)
                    pass.Read(builder.ImportBuffer(pipeline._frameShadowData.Buffer!, "World3D.ShadowFrame"), RGUsage.ComputeRead);
                pass.Read(gbuffer.Albedo, RGUsage.ComputeRead);
                pass.Read(gbuffer.Normal, RGUsage.ComputeRead);
                pass.Read(gbuffer.Material, RGUsage.ComputeRead);
                pass.Read(gbuffer.Depth, RGUsage.ComputeRead);

                if (pipeline._frameDirectBaseRG.IsValid)
                    pass.Read(pipeline._frameDirectBaseRG, RGUsage.ComputeRead);
                else
                {
                    pass.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                    if (pipeline._frameShadowArrayRG.IsValid)
                        pass.Read(pipeline._frameShadowArrayRG, RGUsage.ComputeRead);
                    if (pipeline._frameShadowMinMaxRG.IsValid)
                        pass.Read(pipeline._frameShadowMinMaxRG, RGUsage.ComputeRead);
                    if (pipeline._frameFarHeightRG.IsValid)
                        pass.Read(pipeline._frameFarHeightRG, RGUsage.ComputeRead);
                    if (scene._frameCloudShadowRG.IsValid)
                        pass.Read(scene._frameCloudShadowRG, RGUsage.ComputeRead);
                    pipeline.ReadClusteredLocalLighting(builder, pass, RGUsage.ComputeRead);
                }

                if (directStage)
                {
                    pipeline._frameDirectBaseRG = _hdr;
                    uint bounceMips = (pipeline._recordedSsrtgi.Enabled && pipeline._recordedSsrtgi.BounceMipEnabled)
                        ? Math.Min(5u, ComputeMipCount(new Extent2D(extent.X, extent.Y))) : 1u;
                    pipeline._recordedBounceMipCount = bounceMips;
                    pipeline._frameBounceSourceRG = builder.CreateTexture(new RGTextureDesc
                    {
                        Name = "World3D.BounceSource", Extent = extent, Format = Format.Rgba16Float, MipLevels = bounceMips,
                    });
                    pass.Write(pipeline._frameBounceSourceRG, RGUsage.ComputeWrite);
                    if (pipeline._recordedVoxelHalfRes)
                    {
                        pipeline._frameReceiverOffsetsRG = builder.CreateTexture(new RGTextureDesc
                        {
                            Name = "World3D.Ssrtgi.ReceiverOffsets", Extent = pipeline._giRawDiffuse!.Extent, Format = Format.R8Uint,
                        });
                        pass.Write(pipeline._frameReceiverOffsetsRG, RGUsage.ComputeWrite);
                    }
                    if (pipeline._recordedGiHistoryCompatible)
                    {
                        pipeline.ImportPreviousGiDiffuse(builder, out _previousGiDiffuse, out _previousGiGeometry);
                        pass.Read(_previousGiDiffuse, RGUsage.ComputeRead);
                        pass.Read(_previousGiGeometry, RGUsage.ComputeRead);
                        pass.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
                    }
                    return;
                }

                chain.Reset(_hdr);
                if (pipeline._frameRsmFluxRG.IsValid)
                    pass.Read(pipeline._frameRsmFluxRG, RGUsage.ComputeRead);
                if (scene._frameCurrHiZ.IsValid)
                    pass.Read(scene._frameCurrHiZ, RGUsage.ComputeRead);
                if (pipeline._frameGiOutputDiffuseRG.IsValid)
                    pass.Read(pipeline._frameGiOutputDiffuseRG, RGUsage.ComputeRead);
                if (!pipeline._recordedSsrtgi.Only && pipeline._frameGiOutputSpecularRG.IsValid)
                    pass.Read(pipeline._frameGiOutputSpecularRG, RGUsage.ComputeRead);
                if (pipeline._frameGiRawDiffuseRG.IsValid)
                    pass.Read(pipeline._frameGiRawDiffuseRG, RGUsage.ComputeRead);
                if (pipeline._frameSsrtgiCoverageRG.IsValid)
                    pass.Read(pipeline._frameSsrtgiCoverageRG, RGUsage.ComputeRead);
                if (pipeline._frameBentConesRG.IsValid)
                    pass.Read(pipeline._frameBentConesRG, RGUsage.ComputeRead);
                if (scene.LightingDebugView == World3DLightingDebugView.MotionVectors)
                    pass.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
            }

            void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
            {
                World3DScene scene = pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                DeferredLightingRoot root = pipeline.GetDeferredEnvironment();
                root.Views = scene._frameViews.View;
                root.ShadowFrame = pipeline._frameShadowData.View;
                root.Albedo = context.GetTexture(gbuffer.Albedo).SampledId;
                root.Normal = context.GetTexture(gbuffer.Normal).SampledId;
                root.Material = context.GetTexture(gbuffer.Material).SampledId;
                root.Depth = context.GetTexture(gbuffer.Depth).SampledId;
                root.Hdr = context.GetTexture(_hdr).StorageId;
                root.ReceiverOffsets = directStage && pipeline._frameReceiverOffsetsRG.IsValid
                    ? context.GetTexture(pipeline._frameReceiverOffsetsRG).StorageId : GPUTextureId.Invalid;
                if (!directStage && pipeline._frameDirectBaseRG.IsValid)
                    root.DirectBase = context.GetTexture(pipeline._frameDirectBaseRG).SampledId;
                else
                {
                    root.Emissive = context.GetTexture(gbuffer.Emissive).SampledId;
                    root.LocalLighting = pipeline.GetLocalLightingFrameView(in context);
                }

                if (directStage)
                {
                    root.BounceSource = context.GetTexture(pipeline._frameBounceSourceRG).GetStorageId(0);
                    root.EmissiveBoost = MathF.Max(0f, pipeline.RasterGi.EmissiveBoost);
                    root.TraceFrameIndex = pipeline.VoxelFrameIndex;
                    if (pipeline._recordedGiHistoryCompatible)
                    {
                        root.GiDiffuse = context.GetTexture(_previousGiDiffuse).SampledId;
                        root.PreviousGiGeometry = context.GetTexture(_previousGiGeometry).SampledId;
                        root.MotionVectors = context.GetTexture(gbuffer.MotionVectors).SampledId;
                        root.GiFlags = pipeline._giSubmittedHalfRes ? 2u : 0u;
                        if (pipeline._giSubmittedHalfRes && pipeline._recordedVoxelTemporalAlpha < 0.999f)
                            root.GiFlags |= 4u;
                    }
                }
                else
                {
                    if (scene.LightingDebugView == World3DLightingDebugView.MotionVectors)
                        root.MotionVectors = context.GetTexture(gbuffer.MotionVectors).SampledId;
                    if (pipeline._frameSsrtgiCoverageRG.IsValid)
                        root.SsrtgiCoverage = context.GetTexture(pipeline._frameSsrtgiCoverageRG).SampledId;
                    if (pipeline._frameBentConesRG.IsValid)
                    {
                        root.BentCones = context.GetTexture(pipeline._frameBentConesRG).SampledId;
                        root.BentConeSpecOccScale = Math.Clamp(pipeline.RasterGi.BentConeSpecularOcclusion, 0f, 1f);
                    }
                    if (pipeline._recordedRasterGiEnabled && pipeline._frameGiOutputDiffuseRG.IsValid)
                    {
                        root.GiFlags = 1u;
                        root.GiDiffuse = context.GetTexture(pipeline._frameGiOutputDiffuseRG).SampledId;
                        root.GiDiffuseScale = MathF.Max(0f, pipeline.RasterGi.IndirectDiffuseIntensity);
                        if (!pipeline._recordedSsrtgi.Only && pipeline._frameGiOutputSpecularRG.IsValid)
                        {
                            root.GiSpecular = context.GetTexture(pipeline._frameGiOutputSpecularRG).SampledId;
                            root.GiSpecularScale = pipeline.Ssr.Enabled && pipeline.Ssr.DisableRasterGiSpecularFallback
                                ? 0f : MathF.Max(0f, pipeline.RasterGi.IndirectSpecularIntensity);
                        }
                        if (pipeline._frameGiRawDiffuseRG.IsValid)
                            root.GiRawDiffuse = context.GetTexture(pipeline._frameGiRawDiffuseRG).SampledId;
                    }
                }

                Extent3D extent = context.GetExtent(_hdr);
                Extent3D groups = new((extent.X + GroupSize - 1) / GroupSize, (extent.Y + GroupSize - 1) / GroupSize, 1);
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(shader, in root, groups);
            }
        }
    }
}
