using System.Numerics;
using Alco.Editor.Extensibility;
using Alco.ImGUI;
using Alco.IO;

namespace Alco.Editor;

/// <summary>
/// The dockable asset browser content: a directory tree over every file the asset system serves, marked read-only for referenced assets.
/// Double-click opens a file as a document tab, files drag onto <see cref="EditorDragDrop.AssetPayload"/> targets, and the tree rebuilds when the asset version changes or on refresh.
/// </summary>
public sealed class AssetBrowserPanel
{
    private const string RenamePopupId = "Rename Asset";
    private const string DeletePopupId = "Delete Asset";

    private readonly EditorContext _context;
    private readonly DocumentManager _documents;
    private readonly AssetTemplateRegistry _templates;

    private int _lastAssetVersion = -1;
    private Node _root = new Node();
    private string _filter = string.Empty;
    private string? _selectedPath;
    private string? _renameAssetPath;
    private string _renameBuffer = string.Empty;
    private string _renameError = string.Empty;
    private bool _openRenamePopup;
    private string? _deleteAssetPath;
    private string _deleteError = string.Empty;
    private bool _openDeletePopup;

    /// <summary>Creates the panel.</summary>
    public AssetBrowserPanel(EditorContext context, DocumentManager documents, AssetTemplateRegistry templates)
    {
        _context = context;
        _documents = documents;
        _templates = templates;
    }

    /// <summary>Draws the panel content inside its selected workspace tab.</summary>
    public void DrawContent()
    {
        DrawToolbar();
        ImGui.Separator();

        if (ImGui.BeginChild("##asset_tree"))
        {
            if (_filter.Length > 0)
            {
                DrawFilteredList();
            }
            else
            {
                EnsureTree();
                foreach (KeyValuePair<string, Node> child in _root.Directories)
                {
                    DrawNode(child.Value, depth: 0, parentDir: string.Empty);
                }
                foreach (string file in _root.Files)
                {
                    DrawFile(file);
                }

                if (_context.Project.GetAbsoluteAssetRoots().Count > 0 &&
                    ImGui.BeginPopupContextWindow("##asset_root_ctx", ImGuiPopupFlags.MouseButtonRight | ImGuiPopupFlags.NoOpenOverItems))
                {
                    if (ImGui.BeginMenu("New"))
                    {
                        DrawNewAssetMenuItems(string.Empty);
                        ImGui.EndMenu();
                    }
                    ImGui.EndPopup();
                }
            }
        }
        ImGui.EndChild();

        DrawRenamePopup();
        DrawDeletePopup();

        IReadOnlyList<ICustomAssetCreator> customCreators = _templates.CustomCreators;
        for (int i = 0; i < customCreators.Count; i++)
        {
            customCreators[i].DrawModal();
        }
    }

    private void DrawToolbar()
    {
        // New-asset creation (owned projects only: referenced roots are read-only).
        bool canCreate = _context.Project.GetAbsoluteAssetRoots().Count > 0;
        ImGui.BeginDisabled(!canCreate);
        if (ImGui.SmallButton("+##new_asset"))
        {
            ImGui.OpenPopup("##new_asset_popup");
        }
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Create a new asset");
        }
        if (ImGui.BeginPopup("##new_asset_popup"))
        {
            DrawNewAssetMenuItems(GetSelectedOwnedDirectory());
            ImGui.EndPopup();
        }
        ImGui.SameLine();

        ImGui.SetNextItemWidth(-1f);
        if (ImGui.InputTextWithHint("##filter", "Filter assets...", ref _filter, 256))
        {
            // applied next frame through DrawFilteredList
        }
    }

    private string GetSelectedOwnedDirectory()
    {
        if (_selectedPath is { } selected && _context.Project.IsOwnedAsset(selected))
        {
            return (Path.GetDirectoryName(selected) ?? string.Empty).Replace('\\', '/');
        }
        return string.Empty;
    }

    private void DrawNewAssetMenuItems(string targetDirectory)
    {
        IReadOnlyList<IAssetTemplate> templates = _templates.Templates;
        for (int i = 0; i < templates.Count; i++)
        {
            IAssetTemplate template = templates[i];
            if (ImGui.Selectable(template.DisplayName))
            {
                CreateFromTemplate(template, targetDirectory);
            }
        }

        IReadOnlyList<ICustomAssetCreator> customCreators = _templates.CustomCreators;
        if (templates.Count > 0 && customCreators.Count > 0)
        {
            ImGui.Separator();
        }
        for (int i = 0; i < customCreators.Count; i++)
        {
            ICustomAssetCreator creator = customCreators[i];
            if (ImGui.Selectable(creator.DisplayName))
            {
                creator.RequestCreate(targetDirectory);
            }
        }
    }

    /// <summary>
    /// Writes a new asset from a template into <paramref name="directory"/>
    /// (under the first owned root) using a unique name and opens it in its document.
    /// </summary>
    private void CreateFromTemplate(IAssetTemplate template, string directory)
    {
        string relativePath = ParticleEffectTemplates.GetUniqueAssetPath(_context, directory, template.BaseName, template.FileExtension);
        string absolutePath = Path.Combine(
            _context.Project.GetAbsoluteAssetRoots()[0],
            relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
        File.WriteAllText(absolutePath, template.CreateContent(Path.GetFileNameWithoutExtension(relativePath)));

        RefreshAssetEntries();
        _selectedPath = relativePath;
        _documents.Open(relativePath);
    }

    private void EnsureTree()
    {
        int version = _context.AssetSystem.Version;
        if (version == _lastAssetVersion)
        {
            return;
        }
        _lastAssetVersion = version;
        RebuildTree();
    }

    private void RebuildTree()
    {
        _root = new Node();
        foreach (string assetPath in _context.AssetSystem.AllAssetNames)
        {
            // .meta sidecars belong to their main asset and are not listed separately
            if (assetPath.EndsWith(FileExt.Meta, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] segments = assetPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                continue;
            }

            Node node = _root;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                if (!node.Directories.TryGetValue(segments[i], out Node? child))
                {
                    child = new Node { Name = segments[i] };
                    node.Directories.Add(segments[i], child);
                }
                node = child;
            }
            node.Files.Add(assetPath);
        }
        _root.SortFiles();
    }

    private void DrawNode(Node node, int depth, string parentDir)
    {
        string folderDir = string.IsNullOrEmpty(parentDir) ? node.Name : $"{parentDir}/{node.Name}";
        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (depth == 0)
        {
            ImGui.SetNextItemOpen(true, ImGuiCond.Once);
        }

        bool open = ImGui.TreeNodeEx(node.Name + "##" + folderDir, flags);
        if (_context.Project.GetAbsoluteAssetRoots().Count > 0 &&
            ImGui.BeginPopupContextItem("##dir_ctx_" + folderDir))
        {
            if (ImGui.BeginMenu("New"))
            {
                DrawNewAssetMenuItems(folderDir);
                ImGui.EndMenu();
            }
            ImGui.EndPopup();
        }

        if (open)
        {
            foreach (KeyValuePair<string, Node> child in node.Directories)
            {
                DrawNode(child.Value, depth + 1, folderDir);
            }
            foreach (string file in node.Files)
            {
                DrawFile(file);
            }
            ImGui.TreePop();
        }
    }

    private void DrawFile(string assetPath)
    {
        string fileName = Path.GetFileName(assetPath);
        bool selected = string.Equals(_selectedPath, assetPath, StringComparison.OrdinalIgnoreCase);
        bool readOnly = !_context.Project.IsOwnedAsset(assetPath);

        if (readOnly)
        {
            // matches ImGui's default TextDisabled color
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.5f, 0.5f, 0.5f, 1f));
        }

        if (ImGui.Selectable(fileName + "##" + assetPath, selected))
        {
            _selectedPath = assetPath;
        }

        if (readOnly)
        {
            ImGui.PopStyleColor();
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("Referenced asset (read-only)");
            }
        }

        if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            _documents.Open(assetPath);
        }

        if (ImGui.BeginPopupContextItem("##file_ctx_" + assetPath))
        {
            _selectedPath = assetPath;
            if (ImGui.MenuItem("Open"))
            {
                _documents.Open(assetPath);
            }

            if (!readOnly)
            {
                ImGui.Separator();
                if (ImGui.MenuItem("Duplicate"))
                {
                    DuplicateAsset(assetPath);
                }
                if (ImGui.MenuItem("Rename..."))
                {
                    _renameAssetPath = assetPath;
                    _renameBuffer = Path.GetFileNameWithoutExtension(assetPath);
                    _renameError = string.Empty;
                    _openRenamePopup = true;
                }
                if (ImGui.MenuItem("Delete..."))
                {
                    _deleteAssetPath = assetPath;
                    _deleteError = string.Empty;
                    _openDeletePopup = true;
                }
            }
            ImGui.EndPopup();
        }

        EditorDragDrop.SetAsset(assetPath);
    }

    private void DrawFilteredList()
    {
        foreach (string assetPath in _context.AssetSystem.AllAssetNames)
        {
            if (assetPath.EndsWith(FileExt.Meta, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!assetPath.Contains(_filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            DrawFile(assetPath);
        }
    }

    private void DrawRenamePopup()
    {
        if (_openRenamePopup)
        {
            _openRenamePopup = false;
            ImGui.OpenPopup(RenamePopupId);
        }

        bool open = true;
        if (!ImGui.BeginPopupModal(RenamePopupId, ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (!open)
            {
                _renameAssetPath = null;
            }
            return;
        }

        string? assetPath = _renameAssetPath;
        if (assetPath == null)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        AssetDocument? openDoc = _documents.FindOpen(assetPath);
        bool blockedByDirty = openDoc is { IsDirty: true };

        ImGui.TextUnformatted($"Rename '{assetPath}':");
        ImGui.SetNextItemWidth(320f);
        bool submitted = ImGui.InputText("##rename_name", ref _renameBuffer, 128, ImGuiInputTextFlags.EnterReturnsTrue);

        if (blockedByDirty)
        {
            ImGui.TextColored(new Vector4(1f, 0.7f, 0.3f, 1f), "Save or close the unsaved document first.");
        }
        else if (_renameError.Length > 0)
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), _renameError);
        }

        ImGui.Separator();
        ImGui.BeginDisabled(blockedByDirty);
        if ((ImGui.Button("Rename", new Vector2(100f, 0f)) || submitted) && !blockedByDirty)
        {
            if (TryRenameAsset(assetPath, _renameBuffer, out string error))
            {
                _renameAssetPath = null;
                ImGui.CloseCurrentPopup();
            }
            else
            {
                _renameError = error;
            }
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(100f, 0f)))
        {
            _renameAssetPath = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawDeletePopup()
    {
        if (_openDeletePopup)
        {
            _openDeletePopup = false;
            ImGui.OpenPopup(DeletePopupId);
        }

        bool open = true;
        if (!ImGui.BeginPopupModal(DeletePopupId, ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (!open)
            {
                _deleteAssetPath = null;
            }
            return;
        }

        string? assetPath = _deleteAssetPath;
        if (assetPath == null)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextUnformatted($"Delete '{assetPath}' from disk? This cannot be undone.");
        if (_deleteError.Length > 0)
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), _deleteError);
        }

        ImGui.Separator();
        if (ImGui.Button("Delete", new Vector2(100f, 0f)))
        {
            if (TryDeleteAsset(assetPath, out string error))
            {
                _deleteAssetPath = null;
                ImGui.CloseCurrentPopup();
            }
            else
            {
                _deleteError = error;
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(100f, 0f)))
        {
            _deleteAssetPath = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DuplicateAsset(string assetPath)
    {
        if (!_context.Project.TryGetOwnedAbsolutePath(assetPath, out string sourceAbs))
        {
            return;
        }

        string directory = (Path.GetDirectoryName(assetPath) ?? string.Empty).Replace('\\', '/');
        string baseName = Path.GetFileNameWithoutExtension(assetPath) + "_Copy";
        string extension = Path.GetExtension(assetPath);
        string destRelative = ParticleEffectTemplates.GetUniqueAssetPath(_context, directory, baseName, extension);
        string root = _context.Project.GetAbsoluteAssetRoots()[0];
        string destAbs = Path.Combine(root, destRelative.Replace('/', Path.DirectorySeparatorChar));

        Directory.CreateDirectory(Path.GetDirectoryName(destAbs)!);
        File.Copy(sourceAbs, destAbs, overwrite: false);

        string sourceMeta = sourceAbs + FileExt.Meta;
        if (File.Exists(sourceMeta))
        {
            File.Copy(sourceMeta, destAbs + FileExt.Meta, overwrite: false);
        }

        RefreshAssetEntries();
        _selectedPath = destRelative;
        _documents.Open(destRelative);
    }

    private bool TryRenameAsset(string assetPath, string newBaseName, out string error)
    {
        string trimmed = newBaseName.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "Invalid file name.";
            return false;
        }

        if (!_context.Project.TryGetOwnedAbsolutePath(assetPath, out string sourceAbs))
        {
            error = "Asset file was not found under an owned root.";
            return false;
        }

        string directory = (Path.GetDirectoryName(assetPath) ?? string.Empty).Replace('\\', '/');
        string extension = Path.GetExtension(assetPath);
        string newRelative = string.IsNullOrEmpty(directory)
            ? trimmed + extension
            : $"{directory}/{trimmed}{extension}";

        if (string.Equals(newRelative, assetPath, StringComparison.OrdinalIgnoreCase))
        {
            error = string.Empty;
            return true;
        }

        string sourceDir = Path.GetDirectoryName(sourceAbs)!;
        string destAbs = Path.Combine(sourceDir, trimmed + extension);
        if (File.Exists(destAbs))
        {
            error = $"'{newRelative}' already exists.";
            return false;
        }

        AssetDocument? existing = _documents.FindOpen(assetPath);
        if (existing is { IsDirty: true })
        {
            error = "Save or close the unsaved document first.";
            return false;
        }

        bool reopen = existing != null;
        if (reopen)
        {
            _documents.Close(assetPath);
        }

        try
        {
            File.Move(sourceAbs, destAbs);
            string sourceMeta = sourceAbs + FileExt.Meta;
            if (File.Exists(sourceMeta))
            {
                File.Move(sourceMeta, destAbs + FileExt.Meta);
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        RefreshAssetEntries();
        _selectedPath = newRelative;
        if (reopen)
        {
            _documents.Open(newRelative);
        }

        error = string.Empty;
        return true;
    }

    private bool TryDeleteAsset(string assetPath, out string error)
    {
        if (!_context.Project.TryGetOwnedAbsolutePath(assetPath, out string sourceAbs))
        {
            error = "Asset file was not found under an owned root.";
            return false;
        }

        _documents.Close(assetPath);
        try
        {
            File.Delete(sourceAbs);
            string metaPath = sourceAbs + FileExt.Meta;
            if (File.Exists(metaPath))
            {
                File.Delete(metaPath);
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        RefreshAssetEntries();
        if (string.Equals(_selectedPath, assetPath, StringComparison.OrdinalIgnoreCase))
        {
            _selectedPath = null;
        }

        error = string.Empty;
        return true;
    }

    private void RefreshAssetEntries()
    {
        _context.AssetSystem.MarkEntriesDirty();
        _context.AssetSystem.TryRefreshEntries();
        _lastAssetVersion = -1;
    }

    /// <summary>One directory of the in-memory asset tree.</summary>
    private sealed class Node
    {
        public string Name = string.Empty;
        public readonly SortedDictionary<string, Node> Directories = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Files = new();

        public void SortFiles()
        {
            Files.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, Node> child in Directories)
            {
                child.Value.SortFiles();
            }
        }
    }
}
