using System.Numerics;
using Alco.Editor.Extensibility;
using Alco.ImGUI;

namespace Alco.Editor;

/// <summary>
/// Built-in asset editor workspace mode hosting the three-region <see cref="EditorWorkspace"/>,
/// <see cref="DocumentManager"/>, and legacy floating <see cref="IEditorPanel"/>s.
/// </summary>
public sealed class AssetEditorMode : IEditorMode
{
    /// <summary>Stable registration ID of the built-in asset editor mode.</summary>
    public const string ModeId = EditorSystem.AssetEditorModeId;

    private readonly Func<EditorSystem> _getEditorSystem;

    /// <summary>Creates the built-in asset editor mode.</summary>
    /// <param name="getEditorSystem">Lazy accessor for the owning <see cref="EditorSystem"/>.</param>
    public AssetEditorMode(Func<EditorSystem> getEditorSystem)
    {
        _getEditorSystem = getEditorSystem ?? throw new ArgumentNullException(nameof(getEditorSystem));
    }

    /// <summary>Optional dynamic title provider (for game-side localization).</summary>
    public Func<string>? TitleProvider { get; set; }

    /// <summary>Optional dynamic description provider (for game-side localization).</summary>
    public Func<string>? DescriptionProvider { get; set; }

    /// <summary>Optional dynamic category provider (for game-side localization).</summary>
    public Func<string>? CategoryProvider { get; set; }

    /// <inheritdoc />
    public string Id => ModeId;

    /// <inheritdoc />
    public string Title => TitleProvider?.Invoke() ?? "Asset Editor";

    /// <inheritdoc />
    public string Description => DescriptionProvider?.Invoke()
        ?? "Browse and edit project assets, materials, particle effects, textures, and scenelets.";

    /// <inheritdoc />
    public string Category => CategoryProvider?.Invoke() ?? "Assets";

    /// <inheritdoc />
    public int Order => 0;

    /// <inheritdoc />
    public bool HasUnsavedChanges
    {
        get
        {
            IReadOnlyList<AssetDocument> documents = _getEditorSystem().Documents.Documents;
            for (int i = 0; i < documents.Count; i++)
            {
                if (documents[i].IsDirty)
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <inheritdoc />
    public void Draw(EditorContext context, float delta)
    {
        EditorSystem editor = _getEditorSystem();
        ImGuiViewportPtr viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.WorkPos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(viewport.WorkSize, ImGuiCond.Always);

        const ImGuiWindowFlags hostFlags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
            | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoBringToFrontOnFocus
            | ImGuiWindowFlags.NoNavFocus | ImGuiWindowFlags.NoDocking
            | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;

        bool hostOpen = true;
        if (ImGui.Begin("##editor_host", ref hostOpen, hostFlags))
        {
            editor.Workspace.Draw();
            editor.Documents.Update();
        }
        ImGui.End();

        IReadOnlyList<IEditorPanel> panels = editor.Registry.Panels.Panels;
        for (int i = 0; i < panels.Count; i++)
        {
            if (panels[i].IsOpen)
            {
                panels[i].Draw(context);
            }
        }
    }

    /// <inheritdoc />
    public bool TrySaveAll(out string error)
    {
        EditorSystem editor = _getEditorSystem();
        IReadOnlyList<AssetDocument> documents = editor.Documents.Documents;
        var failed = new List<string>();
        for (int i = 0; i < documents.Count; i++)
        {
            AssetDocument doc = documents[i];
            if (!doc.IsDirty)
            {
                continue;
            }
            if (doc.IsReadOnly)
            {
                failed.Add($"{doc.AssetPath} (read-only)");
                continue;
            }

            doc.Save();
            if (doc.IsDirty)
            {
                failed.Add(doc.AssetPath);
            }
        }

        if (failed.Count > 0)
        {
            error = "Failed to save asset(s): " + string.Join(", ", failed);
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <inheritdoc />
    public void DiscardUnsavedChanges()
    {
        _getEditorSystem().Documents.CloseAll(force: true);
    }
}
