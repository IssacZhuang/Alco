using Alco.Graphics;

namespace Alco.GUI;

public partial class Canvas
{
    /// <summary>Standard premultiplied alpha blend state matching <c>AlcoGUI_Pass</c> shader output.</summary>
    public static BlendState PremultiplyBlend => UIBatchRenderer.PremultiplyBlend;

    /// <summary>Composes a custom <c>IUISurface</c> shader module and configures premultiplied alpha blending.</summary>
    /// <param name="surface">Shader module exporting an <c>IUISurface</c> implementation.</param>
    /// <param name="name">Optional diagnostic material name.</param>
    /// <returns>A newly created <see cref="Material"/> ready to assign to <see cref="UIImage"/>, <see cref="UIText"/>, or <see cref="UIGeometryIcon"/>.</returns>
    public Material CreateCustomSurfaceMaterial(ShaderModule surface, string name = "")
    {
        ArgumentNullException.ThrowIfNull(surface);
        Shader shader = AlcoGUIShaders.ComposeSurface(_shaders, surface, name);
        Material material = shader.CreateMaterial(string.IsNullOrEmpty(name) ? surface.Name : name);
        material.Blend = PremultiplyBlend;
        material.Rasterization = new RasterizationState { Cull = CullMode.None };
        return material;
    }
}
