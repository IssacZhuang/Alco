using Alco.Graphics;
using Alco.IO;

namespace Alco.Rendering;

/// <summary>
/// Asset loader for Adobe/Iridas <c>.cube</c> 3D LUT files producing GPU <see cref="ColorLut3D"/> assets.
/// </summary>
public sealed class AssetLoaderColorLut3D : BaseAssetLoader<ColorLut3D>
{
    private static readonly string[] Extensions = [FileExt.LutCube];

    private readonly RenderingSystem _renderingSystem;

    /// <inheritdoc />
    public override string Name => "AssetLoader.ColorLut3D";

    /// <inheritdoc />
    public override IReadOnlyList<string> FileExtensions => Extensions;

    /// <summary>Creates a 3D LUT asset loader bound to <paramref name="renderingSystem"/>.</summary>
    /// <param name="renderingSystem">The rendering system used to allocate and upload 3D LUT textures.</param>
    public AssetLoaderColorLut3D(RenderingSystem renderingSystem)
    {
        ArgumentNullException.ThrowIfNull(renderingSystem);
        _renderingSystem = renderingSystem;
    }

    /// <inheritdoc />
    public override object CreateAsset(in AssetLoadContext context)
    {
        return ColorLut3D.CreateFromCube(_renderingSystem, context.GetData());
    }
}
