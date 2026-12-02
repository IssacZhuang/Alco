using Alco.Graphics;

namespace Alco.Rendering;

/// <summary>Defines the scene motion-vector format shared by renderers and temporal consumers.</summary>
public static class MotionVectorUtility
{
    /// <summary>The render-size format for unjittered previous-minus-current UV displacement, with +X right and +Y down.</summary>
    public const Format TargetFormat = Format.Rg16Float;

    /// <summary>Registers the shared <c>AlcoRendering_MotionVectors</c> Slang projection functions.</summary>
    public static void RegisterShaderModule(ShaderCompiler compiler)
    {
        const string module = "AlcoRendering_MotionVectors";
        const string path = module + ".slang";
        compiler.RegisterVirtualModule(module, path, AlcoMesh3DShaders.LoadEmbeddedSource(path));
    }
}
