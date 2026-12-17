using System.Reflection;
using Alco.Graphics;

namespace Alco.Rendering;

/// <summary>
/// Built-in 3D instanced scene shader modules and composition helpers for <c>IMeshScene3DSurface</c> shaders.
/// </summary>
public static class AlcoMesh3DShaders
{
    private static readonly Assembly ShaderAssembly = typeof(AlcoMesh3DShaders).Assembly;

    /// <summary>Surface interface and struct module imported by <c>IMeshScene3DSurface</c> and custom 3D scene shaders.</summary>
    public static readonly ShaderModule MeshScene3DContract =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoRendering_MeshScene3D.slang");

    /// <summary>Compute shader module that resets per-bucket indexed indirect draw arguments.</summary>
    public static readonly ShaderModule MeshScene3DResetArgs =
        ShaderModule.FromEmbedded(ShaderAssembly, "MeshScene3DResetArgs.slang", imports: [MeshScene3DContract]);

    /// <summary>Compute shader module that performs 3D frustum culling and compacts visible slots per bucket.</summary>
    public static readonly ShaderModule MeshScene3DCull =
        ShaderModule.FromEmbedded(ShaderAssembly, "MeshScene3DCull.slang", imports: [MeshScene3DContract]);

    /// <summary>Pass template module used by <see cref="ComposeMeshScene3DSurface"/>.</summary>
    public static readonly ShaderModule MeshScene3DPassTemplate =
        ShaderModule.FromEmbedded(ShaderAssembly, "MeshScene3DPass.slang", imports: [MeshScene3DContract]);

    /// <summary>Built-in generic textured 3D mesh surface module.</summary>
    public static readonly ShaderModule MeshScene3DSurfaceStandard =
        ShaderModule.FromEmbedded(ShaderAssembly, "MeshScene3DSurfaceStandard.slang", imports: [MeshScene3DContract]);

    /// <summary>All built-in embedded 3D scene shader modules.</summary>
    public static readonly IReadOnlyList<ShaderModule> BuiltInModules =
    [
        MeshScene3DContract,
        MeshScene3DResetArgs,
        MeshScene3DCull,
        MeshScene3DPassTemplate,
        MeshScene3DSurfaceStandard,
    ];

    /// <summary>Composes a custom <c>IMeshScene3DSurface</c> module with <see cref="MeshScene3DPassTemplate"/>.</summary>
    /// <param name="shaders">The target shader system.</param>
    /// <param name="surface">The surface shader module exporting an <c>IMeshScene3DSurface</c> implementation.</param>
    /// <param name="name">Optional diagnostic shader name.</param>
    /// <returns>The composed interned shader; pass <c>alphaTest</c> (<see cref="bool"/>) to <see cref="Shader.CreateMaterial"/>.</returns>
    public static Shader ComposeMeshScene3DSurface(ShaderSystem shaders, ShaderModule surface, string name = "")
    {
        ArgumentNullException.ThrowIfNull(shaders);
        ArgumentNullException.ThrowIfNull(surface);
        return shaders.Compose(MeshScene3DPassTemplate, surface, ShaderKind.Graphics, name);
    }
}
