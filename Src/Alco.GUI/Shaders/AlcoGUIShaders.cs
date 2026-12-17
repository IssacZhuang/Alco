using System.Reflection;
using Alco.Graphics;

namespace Alco.GUI;

/// <summary>Built-in embedded <c>Alco.GUI</c> shader modules and composition helpers for <c>IUISurface</c> materials.</summary>
public static class AlcoGUIShaders
{
    private static readonly Assembly ShaderAssembly = typeof(AlcoGUIShaders).Assembly;

    /// <summary>Surface interface contract module imported by custom <c>IUISurface</c> shaders.</summary>
    public static readonly ShaderModule SurfaceContract =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoGUI_Surface.slang");

    /// <summary>Pass template module composed with custom <c>IUISurface</c> modules.</summary>
    public static readonly ShaderModule PassTemplate =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoGUI_Pass.slang", imports: [SurfaceContract]);

    /// <summary>Default UI batch graphics shader module.</summary>
    public static readonly ShaderModule Default =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoGUI_Default.slang");

    /// <summary>UI clip-mask shader module.</summary>
    public static readonly ShaderModule Mask =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoGUI_Mask.slang");

    /// <summary>UI custom mesh shader module.</summary>
    public static readonly ShaderModule Mesh =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoGUI_Mesh.slang");

    /// <summary>All built-in embedded <c>Alco.GUI</c> shader modules.</summary>
    public static readonly IReadOnlyList<ShaderModule> BuiltInModules =
    [
        SurfaceContract,
        PassTemplate,
        Default,
        Mask,
        Mesh,
    ];

    /// <summary>Composes a custom <c>IUISurface</c> module with <see cref="PassTemplate"/>.</summary>
    /// <param name="shaders">The target shader system.</param>
    /// <param name="surface">The surface shader module exporting an <c>IUISurface</c> implementation.</param>
    /// <param name="name">Optional diagnostic shader name.</param>
    /// <returns>The composed interned shader ready for <see cref="Shader.CreateMaterial"/>.</returns>
    public static Shader ComposeSurface(ShaderSystem shaders, ShaderModule surface, string name = "")
    {
        ArgumentNullException.ThrowIfNull(shaders);
        ArgumentNullException.ThrowIfNull(surface);
        return shaders.Compose(PassTemplate, surface, ShaderKind.Graphics, name);
    }
}
