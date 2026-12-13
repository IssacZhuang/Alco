using System.Text;
using Alco.IO;

namespace Alco.Rendering;

/// <summary>Asset loader for Scalable Vector Graphics (<c>.svg</c>) files producing immutable CPU <see cref="SvgIcon"/> assets.</summary>
public class AssetLoaderSvg : BaseAssetLoader<SvgIcon>
{
    private static readonly string[] Extensions = [FileExt.ImageSVG];

    /// <inheritdoc/>
    public override string Name => "AssetLoader.Svg";

    /// <inheritdoc/>
    public override IReadOnlyList<string> FileExtensions => Extensions;

    /// <inheritdoc/>
    public override object CreateAsset(in AssetLoadContext context)
    {
        string svg = Encoding.UTF8.GetString(context.GetData());
        if (svg.Length > 0 && svg[0] == '\uFEFF')
            svg = svg[1..];
        return new SvgIcon(svg);
    }
}
