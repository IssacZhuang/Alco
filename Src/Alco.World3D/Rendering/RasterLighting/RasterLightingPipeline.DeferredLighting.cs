using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed partial class RasterLightingPipeline
    {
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
                    pipeline._sharedGi.ResetDeferredDirect();
                    if (!pipeline._sharedGi.Ssrtgi.Enabled)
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

                if (pipeline._sharedGi.FrameDirectBaseRG.IsValid)
                    pass.Read(pipeline._sharedGi.FrameDirectBaseRG, RGUsage.ComputeRead);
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
                    pipeline._sharedGi.SetupDeferredDirect(builder, pass, _hdr, out _previousGiDiffuse, out _previousGiGeometry);
                    return;
                }

                chain.Reset(_hdr);
                if (pipeline._frameRsmFluxRG.IsValid)
                    pass.Read(pipeline._frameRsmFluxRG, RGUsage.ComputeRead);
                if (scene._frameCurrHiZ.IsValid)
                    pass.Read(scene._frameCurrHiZ, RGUsage.ComputeRead);
                pipeline._sharedGi.SetupDeferredCompositeReads(pass);
                if (scene.LightingDebugView == World3DLightingDebugView.MotionVectors)
                    pass.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
            }

            void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
            {
                World3DScene scene = pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                DeferredLightingRoot root = scene.GetDeferredEnvironment();
                root.Views = scene._frameViews.View;
                root.ShadowFrame = pipeline._frameShadowData.View;
                root.Albedo = context.GetTexture(gbuffer.Albedo).SampledId;
                root.Normal = context.GetTexture(gbuffer.Normal).SampledId;
                root.Material = context.GetTexture(gbuffer.Material).SampledId;
                root.Depth = context.GetTexture(gbuffer.Depth).SampledId;
                root.Hdr = context.GetTexture(_hdr).StorageId;
                if (!directStage && pipeline._sharedGi.FrameDirectBaseRG.IsValid)
                    root.DirectBase = context.GetTexture(pipeline._sharedGi.FrameDirectBaseRG).SampledId;
                else
                {
                    root.Emissive = context.GetTexture(gbuffer.Emissive).SampledId;
                    root.LocalLighting = pipeline.GetLocalLightingFrameView(in context);
                }

                if (directStage)
                    pipeline._sharedGi.ApplyDeferredDirectRoot(in context, ref root, _previousGiDiffuse, _previousGiGeometry);
                else
                {
                    if (scene.LightingDebugView == World3DLightingDebugView.MotionVectors)
                        root.MotionVectors = context.GetTexture(gbuffer.MotionVectors).SampledId;
                    float specularScale = pipeline.Ssr.Enabled && pipeline.Ssr.DisableRasterGiSpecularFallback
                        ? 0f : MathF.Max(0f, pipeline.RasterGi.IndirectSpecularIntensity);
                    pipeline._sharedGi.ApplyDeferredCompositeRoot(in context, ref root, specularScale);
                }

                Extent3D extent = context.GetExtent(_hdr);
                Extent3D groups = new((extent.X + GroupSize - 1) / GroupSize, (extent.Y + GroupSize - 1) / GroupSize, 1);
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
                compute.Dispatch(shader, in root, groups);
            }
        }
    }
}
