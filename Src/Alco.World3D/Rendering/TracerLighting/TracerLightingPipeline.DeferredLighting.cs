using Alco.Graphics;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed partial class TracerLightingPipeline
    {
        private sealed class TracerDeferredLightingNode(
            TracerLightingPipeline pipeline,
            RenderChain chain,
            Shader shader,
            bool directStage = false)
            : IRenderGraphNode
        {
            private const uint GroupSize = 8;
            private RGTexture _hdr;
            private RGTexture _previousGiDiffuse;
            private RGTexture _previousGiGeometry;

            void IRenderGraphNode.Setup(RenderGraphBuilder builder)
            {
                _hdr = default;
                _previousGiDiffuse = default;
                _previousGiGeometry = default;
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
                    Name = directStage ? "World3D.DirectBase" : "World3D.HDR",
                    Extent = extent,
                    Format = Format.Rgba16Float,
                });

                RenderGraphPassBuilder pass = builder.AddPass(directStage ? "World3D.Tracer.DeferredDirect" : "World3D.Tracer.DeferredLighting");
                pass.Write(_hdr, RGUsage.ComputeWrite);
                pass.Read(builder.ImportBuffer(views.Buffer!, "World3D.Views"), RGUsage.ComputeRead);
                if (!pipeline._frameShadowData.IsEmpty)
                    pass.Read(builder.ImportBuffer(pipeline._frameShadowData.Buffer!, "World3D.ShadowFrame"), RGUsage.ComputeRead);

                pass.Read(gbuffer.Albedo, RGUsage.ComputeRead);
                pass.Read(gbuffer.Normal, RGUsage.ComputeRead);
                pass.Read(gbuffer.Material, RGUsage.ComputeRead);
                pass.Read(gbuffer.Depth, RGUsage.ComputeRead);

                if (!directStage && pipeline._sharedGi.FrameDirectBaseRG.IsValid)
                {
                    pass.Read(pipeline._sharedGi.FrameDirectBaseRG, RGUsage.ComputeRead);
                    if (pipeline._sharedGi.Enabled && !pipeline._sharedGi.Ssrtgi.Only)
                        pass.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                }
                else
                {
                    pass.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                    if (pipeline._frameRtSunShadowRG.IsValid)
                        pass.Read(pipeline._frameRtSunShadowRG, RGUsage.ComputeRead);
                    if (scene._frameCloudShadowRG.IsValid)
                        pass.Read(scene._frameCloudShadowRG, RGUsage.ComputeRead);
                }

                if (directStage)
                {
                    pipeline._sharedGi.SetupDeferredDirect(builder, pass, _hdr, out _previousGiDiffuse, out _previousGiGeometry);
                    return;
                }

                chain.Reset(_hdr);
                if (scene._frameCurrHiZ.IsValid)
                    pass.Read(scene._frameCurrHiZ, RGUsage.ComputeRead);
                pipeline._sharedGi.SetupDeferredCompositeReads(pass);
                if (scene.LightingDebugView == World3DLightingDebugView.MotionVectors)
                    pass.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
            }

            void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
            {
                _ = passId;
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
                    root.Emissive = context.GetTexture(gbuffer.Emissive).SampledId;

                if (directStage)
                {
                    pipeline._sharedGi.ApplyDeferredDirectRoot(in context, ref root, _previousGiDiffuse, _previousGiGeometry);
                }
                else
                {
                    if (scene.LightingDebugView == World3DLightingDebugView.MotionVectors)
                        root.MotionVectors = context.GetTexture(gbuffer.MotionVectors).SampledId;
                    float specularScale = MathF.Max(0f, scene.Tracer.Gi.IndirectSpecularIntensity);
                    pipeline._sharedGi.ApplyDeferredCompositeRoot(in context, ref root, specularScale);
                    if ((root.GiFlags & 1u) != 0u && !pipeline._sharedGi.Ssrtgi.Only)
                    {
                        root.Emissive = context.GetTexture(gbuffer.Emissive).SampledId;
                        root.GiFlags |= 8u;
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
