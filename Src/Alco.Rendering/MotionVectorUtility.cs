using Alco.Graphics;

namespace Alco.Rendering;

/// <summary>Defines the scene motion-vector format shared by renderers and temporal consumers.</summary>
public static class MotionVectorUtility
{
    /// <summary>The render-size format for unjittered previous-minus-current UV displacement, with +X right and +Y down.</summary>
    public const Format TargetFormat = Format.Rg16Float;

    /// <summary>Shared embedded shader module providing motion-vector projection utilities.</summary>
    public static readonly ShaderModule ShaderModule =
        ShaderModule.FromEmbedded(typeof(MotionVectorUtility).Assembly, "AlcoRendering_MotionVectors.slang");
}
