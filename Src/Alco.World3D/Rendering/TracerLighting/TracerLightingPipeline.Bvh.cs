using Alco.Graphics;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed partial class TracerLightingPipeline
    {
        private sealed class TracerBvhPasses(TracerLightingPipeline pipeline) : IRenderGraphNode
        {
            void IRenderGraphNode.Setup(RenderGraphBuilder builder)
            {
                pipeline._frameTlasRG = default;
                pipeline._bvh.DeclareBvhPasses(builder, this, out pipeline._frameTlasRG, out _, out _);
            }

            void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
            {
                pipeline._bvh.ExecuteBvhPass(context.RenderContext, passId);
            }
        }
    }
}
