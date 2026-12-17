using Alco.Graphics;
using Alco.IO;

namespace Alco.Rendering;

/// <summary>
/// Asset loader that materializes <c>.slang</c> files in <see cref="AssetSystem"/> as lightweight,
/// compiler-independent <see cref="ShaderModule"/> references without invoking shader compilation.
/// </summary>
public sealed class AssetLoaderShaderModule : BaseAssetLoader<ShaderModule>
{
    private readonly AssetSystem _assetSystem;

    /// <summary>Creates a shader module asset loader backed by <paramref name="assetSystem"/>.</summary>
    /// <param name="assetSystem">The asset system providing shader source streams.</param>
    public AssetLoaderShaderModule(AssetSystem assetSystem)
    {
        _assetSystem = assetSystem ?? throw new ArgumentNullException(nameof(assetSystem));
    }

    /// <inheritdoc />
    public override string Name => "ShaderModule(.slang)";

    /// <inheritdoc />
    public override IReadOnlyList<string> FileExtensions => [FileExt.ShaderSlang];

    /// <inheritdoc />
    public override object CreateAsset(in AssetLoadContext context)
    {
        string assetPath = context.Filename;
        string moduleName = ShaderModule.NormalizeName(Path.GetFileNameWithoutExtension(assetPath));
        return ShaderModule.FromProvider(
            moduleName,
            assetPath,
            () => ShaderModuleCatalog.ReadAssetBytes(_assetSystem, assetPath),
            ShaderModuleSourceKind.Asset);
    }
}
