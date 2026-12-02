namespace Alco.Editor.Extensibility;

/// <summary>
/// A template behind one entry of the asset browser's "new asset" menu: the menu
/// label, the file extension, and the initial file content.
/// </summary>
public interface IAssetTemplate
{
    /// <summary>The menu label (e.g. <c>"Particle Effect 2D (.afx)"</c>).</summary>
    string DisplayName { get; }

    /// <summary>The file extension of the created asset (e.g. <c>.afx</c>).</summary>
    string FileExtension { get; }

    /// <summary>The base file name for a new asset (e.g. <c>NewEffect2D</c>); the
    /// browser appends a numeric suffix when the name is taken.</summary>
    string BaseName { get; }

    /// <summary>Creates the initial file content for a new asset.</summary>
    /// <param name="assetName">The final asset file name without extension (suffix included).</param>
    string CreateContent(string assetName);
}

/// <summary>
/// A custom asset creator (such as a binary format with creation parameters) that opens
/// its own ImGui modal from the asset browser's "new asset" menus.
/// </summary>
public interface ICustomAssetCreator
{
    /// <summary>The menu label (e.g. <c>"Scenelet (.scenelet)..."</c>).</summary>
    string DisplayName { get; }

    /// <summary>Begins creating a new asset in <paramref name="targetDirectory"/> (asset-relative folder, empty for root).</summary>
    /// <param name="targetDirectory">Asset-relative destination folder, with <c>/</c> separators.</param>
    void RequestCreate(string targetDirectory);

    /// <summary>Draws the creation modal when active; called each frame inside the asset browser.</summary>
    void DrawModal();
}

/// <summary>
/// The asset templates and custom creators offered by the asset browser's "new asset" menu,
/// in registration order.
/// </summary>
public sealed class AssetTemplateRegistry
{
    private readonly List<IAssetTemplate> _templates = new();
    private readonly List<ICustomAssetCreator> _customCreators = new();

    /// <summary>The registered text-based templates, in registration order.</summary>
    public IReadOnlyList<IAssetTemplate> Templates => _templates;

    /// <summary>The registered custom asset creators, in registration order.</summary>
    public IReadOnlyList<ICustomAssetCreator> CustomCreators => _customCreators;

    /// <summary>Registers an asset template.</summary>
    public void Register(IAssetTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        _templates.Add(template);
    }

    /// <summary>Registers a custom asset creator.</summary>
    public void RegisterCustomCreator(ICustomAssetCreator creator)
    {
        ArgumentNullException.ThrowIfNull(creator);
        _customCreators.Add(creator);
    }
}
