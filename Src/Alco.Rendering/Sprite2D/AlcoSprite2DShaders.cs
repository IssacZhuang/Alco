using System.Reflection;
using Alco.Graphics;

namespace Alco.Rendering;

/// <summary>
/// Built-in 2D sprite batch and GPU-driven sprite scene shader modules,
/// plus helpers to compose custom <c>ISprite2DSurface</c> and <c>ISpriteSceneSurface</c> shaders.
/// </summary>
public static class AlcoSprite2DShaders
{
    private static readonly Assembly ShaderAssembly = typeof(AlcoSprite2DShaders).Assembly;

    /// <summary>Surface interface module imported by custom <c>ISprite2DSurface</c> modules.</summary>
    public static readonly ShaderModule Sprite2DSurfaceContract =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoRendering_Sprite2D.slang");

    /// <summary>Default immediate-mode sprite shader module.</summary>
    public static readonly ShaderModule Sprite2DDefault =
        ShaderModule.FromEmbedded(ShaderAssembly, "Sprite2DDefault.slang", imports: [Sprite2DSurfaceContract]);

    /// <summary>Pass template module used by <see cref="ComposeSprite2DSurface"/>.</summary>
    public static readonly ShaderModule Sprite2DPassTemplate =
        ShaderModule.FromEmbedded(ShaderAssembly, "Sprite2DPass.slang", imports: [Sprite2DSurfaceContract]);

    /// <summary>Generic GPU instance scatter compute shader module.</summary>
    public static readonly ShaderModule GpuInstanceScatter =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuInstanceScatter.slang");

    /// <summary>Surface interface module imported by custom <c>ISpriteSceneSurface</c> modules.</summary>
    public static readonly ShaderModule SpriteSceneSurfaceContract =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoRendering_SpriteScene.slang");

    /// <summary>Compute shader module that resets per-bucket indirect draw arguments.</summary>
    public static readonly ShaderModule SpriteSceneResetArgs =
        ShaderModule.FromEmbedded(ShaderAssembly, "SpriteSceneResetArgs.slang", imports: [SpriteSceneSurfaceContract]);

    /// <summary>Compute shader module that culls and compacts visible slots per bucket.</summary>
    public static readonly ShaderModule SpriteSceneCull =
        ShaderModule.FromEmbedded(ShaderAssembly, "SpriteSceneCull.slang", imports: [SpriteSceneSurfaceContract]);

    /// <summary>Compute shader module that prepares indirect workgroup counts for visible-slot sorting.</summary>
    public static readonly ShaderModule SpriteSceneSortPrepare =
        ShaderModule.FromEmbedded(ShaderAssembly, "SpriteSceneSortPrepare.slang", imports: [SpriteSceneSurfaceContract]);

    /// <summary>Compute shader module that performs workgroup-local bitonic sort and disperse steps.</summary>
    public static readonly ShaderModule SpriteSceneSortLocal =
        ShaderModule.FromEmbedded(ShaderAssembly, "SpriteSceneSortLocal.slang", imports: [SpriteSceneSurfaceContract]);

    /// <summary>Compute shader module that performs global bitonic merge flip and disperse steps.</summary>
    public static readonly ShaderModule SpriteSceneSortGlobal =
        ShaderModule.FromEmbedded(ShaderAssembly, "SpriteSceneSortGlobal.slang", imports: [SpriteSceneSurfaceContract]);

    /// <summary>Pass template module used by <see cref="ComposeSpriteSceneSurface"/>.</summary>
    public static readonly ShaderModule SpriteScenePassTemplate =
        ShaderModule.FromEmbedded(ShaderAssembly, "SpriteScenePass.slang", imports: [SpriteSceneSurfaceContract]);

    /// <summary>Built-in standard textured sprite scene surface module.</summary>
    public static readonly ShaderModule SpriteSceneSurfaceStandard =
        ShaderModule.FromEmbedded(ShaderAssembly, "SpriteSceneSurfaceStandard.slang", imports: [SpriteSceneSurfaceContract]);

    /// <summary>All built-in embedded 2D sprite shader modules.</summary>
    public static readonly IReadOnlyList<ShaderModule> BuiltInModules =
    [
        Sprite2DSurfaceContract,
        Sprite2DDefault,
        Sprite2DPassTemplate,
        GpuInstanceScatter,
        SpriteSceneSurfaceContract,
        SpriteSceneResetArgs,
        SpriteSceneCull,
        SpriteSceneSortPrepare,
        SpriteSceneSortLocal,
        SpriteSceneSortGlobal,
        SpriteScenePassTemplate,
        SpriteSceneSurfaceStandard,
    ];

    /// <summary>Composes a custom <c>ISprite2DSurface</c> module with <see cref="Sprite2DPassTemplate"/>.</summary>
    /// <param name="shaders">The target shader system.</param>
    /// <param name="surface">The surface shader module exporting an <c>ISprite2DSurface</c> implementation.</param>
    /// <param name="name">Optional diagnostic shader name.</param>
    /// <returns>The composed interned shader ready for <see cref="Shader.CreateMaterial"/>.</returns>
    public static Shader ComposeSprite2DSurface(ShaderSystem shaders, ShaderModule surface, string name = "")
    {
        ArgumentNullException.ThrowIfNull(shaders);
        ArgumentNullException.ThrowIfNull(surface);
        return shaders.Compose(Sprite2DPassTemplate, surface, ShaderKind.Graphics, name);
    }

    /// <summary>Composes a custom <c>ISpriteSceneSurface</c> module with <see cref="SpriteScenePassTemplate"/>.</summary>
    /// <param name="shaders">The target shader system.</param>
    /// <param name="surface">The surface shader module exporting an <c>ISpriteSceneSurface</c> implementation.</param>
    /// <param name="name">Optional diagnostic shader name.</param>
    /// <returns>The composed interned shader; pass <c>alphaTest</c> (<see cref="bool"/>) to <see cref="Shader.CreateMaterial"/>.</returns>
    public static Shader ComposeSpriteSceneSurface(ShaderSystem shaders, ShaderModule surface, string name = "")
    {
        ArgumentNullException.ThrowIfNull(shaders);
        ArgumentNullException.ThrowIfNull(surface);
        return shaders.Compose(SpriteScenePassTemplate, surface, ShaderKind.Graphics, name);
    }
}
