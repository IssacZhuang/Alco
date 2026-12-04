using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Editor.Extensibility;
using Alco.Engine;
using Alco.ImGUI;
using Alco.IO;

namespace Alco.Editor;

/// <summary>
/// The editor shell: hosts the card-based home hub (when multiple modes are registered) and switches
/// between registered <see cref="IEditorMode"/> workspaces; untitled projects show the startup screen.
/// ImGui content is emitted only from <see cref="DoUI"/>; this system's own update never emits ImGui calls.
/// </summary>
public sealed class EditorSystem : BaseEngineSystem
{
    /// <summary>The built-in asset editor mode's stable registration ID.</summary>
    public const string AssetEditorModeId = "alco.asset-editor";

    /// <summary>The built-in document window's stable registration ID.</summary>
    public const string AssetDocumentWindowId = "alco.asset-document";

    /// <summary>The built-in browser window's stable registration ID.</summary>
    public const string AssetBrowserWindowId = "alco.asset-browser";

    /// <summary>The built-in inspector window's stable registration ID.</summary>
    public const string InspectorWindowId = "alco.inspector";

    /// <summary>Editor window title pattern; takes the project name ({0}).</summary>
    public const string WindowTitleFormat = "Alco Editor - {0}";

    /// <summary>
    /// The title of the main menu bar's panel menu; floating panels registered in the
    /// <see cref="PanelRegistry"/> get their toggle items appended to its end.
    /// </summary>
    public const string WindowMenuTitle = "Window";

    private const string PreferenceApplication = "Alco.Editor";
    private const string RecentProjectsKey = "recent-projects";

    private readonly GameEngine _engine;
    private readonly EditorContext _context;
    private readonly EditorRegistry _registry;
    private readonly AssetBrowserPanel _assetBrowser;
    private readonly DocumentManager _documents;
    private readonly ProjectOpener _projectOpener;
    private readonly RecentProjects _recentProjects;
    private readonly StartupScreenPanel _startupScreen;
    private readonly EditorHomePanel _homePanel;
    private readonly List<IEditorMode> _sortedModes = new();

    private IEditorMode? _activeMode;
    private IntPtr _iniFilename;
    private bool _disposed;
    private bool _openProjectDialogRequested;
    private bool _openProjectConfirm;
    private string _pendingProjectPath = string.Empty;
    private string _projectOpenError = string.Empty;
    private bool _exitConfirmRequested;
    private string _exitError = string.Empty;

    /// <summary>
    /// Creates the editor system. Requires <see cref="ImGUISystem"/> to be registered
    /// first (the ImGui context must exist).
    /// </summary>
    /// <param name="engine">The editor engine.</param>
    /// <param name="project">The project to edit.</param>
    /// <param name="modules">Editor modules registered after the built-in defaults;
    /// a later module can override an earlier registration.</param>
    /// <param name="initialModeId">Optional mode ID to activate immediately when a project is open.</param>
    public EditorSystem(
        GameEngine engine,
        AlcoProject project,
        IReadOnlyList<IEditorModule>? modules = null,
        string? initialModeId = null)
    {
        _engine = engine;
        _context = new EditorContext(engine, project);

        if (!project.IsUntitled)
        {
            SetIniFilename(Path.Combine(project.ProjectDirectory, "imgui.ini"));
        }
        BuiltInImGUIStyle.ApplyAlcoStyle();

        _registry = new EditorRegistry(_context);
        _registry.Services.Register<EditorSystem>(this);
        new BuiltInEditorModule().Register(_registry);
        if (modules != null)
        {
            foreach (IEditorModule module in modules)
            {
                module.Register(_registry);
            }
        }

        _sortedModes.AddRange(_registry.Modes.Modes);
        _sortedModes.Sort(static (a, b) => a.Order.CompareTo(b.Order));

        engine.AssetSystem.RegisterAssetHotReloader(new MetaHotReloader(_registry.MetaTypes));

        _documents = new DocumentManager(_context, _registry.Documents);
        _assetBrowser = new AssetBrowserPanel(_context, _documents, _registry.AssetTemplates);
        Inspector = new InspectorPanel(_documents);
        Workspace = new EditorWorkspace(_context, _registry.Windows);
        _registry.Services.Register(Workspace);
        _documents.DocumentActivated += OnDocumentActivated;

        _context.ProjectChanged += OnProjectChanged;
        _projectOpener = new ProjectOpener(_context, _documents, PrepareModesForProjectSwitch);

        _recentProjects = engine.LoadPreference<RecentProjects>(PreferenceApplication, RecentProjectsKey);
        _startupScreen = new StartupScreenPanel(_recentProjects, RequestOpenProjectDialog,
            path => TryOpenProject(path, discardUnsaved: false, out _));
        _homePanel = new EditorHomePanel(RequestOpenProjectDialog, modeId => TryEnterMode(modeId, out _));
        RecordProjectOpened(project);

        if (!project.IsUntitled)
        {
            InitializeInitialMode(initialModeId);
        }
    }

    /// <summary>The project open in the editor.</summary>
    public AlcoProject Project => _context.Project;

    /// <summary>Shared editor services (project, engine).</summary>
    public EditorContext Context => _context;

    /// <summary>The manager owning the open asset documents.</summary>
    public DocumentManager Documents => _documents;

    /// <summary>The module extensibility registries assembled by this editor system.</summary>
    public EditorRegistry Registry => _registry;

    /// <summary>The tabbed window workspace and its placement commands.</summary>
    public EditorWorkspace Workspace { get; }

    /// <summary>The browser content hosted by the built-in Asset Browser window.</summary>
    public AssetBrowserPanel AssetBrowser => _assetBrowser;

    /// <summary>The inspector content hosted by the built-in Inspector window.</summary>
    public InspectorPanel Inspector { get; }

    /// <summary>The card-based home hub shown when no mode is selected.</summary>
    public EditorHomePanel HomePanel => _homePanel;

    /// <summary>All registered modes sorted by <see cref="IEditorMode.Order"/>.</summary>
    public IReadOnlyList<IEditorMode> Modes => _sortedModes;

    /// <summary>Currently active workspace mode, or null when showing the home hub.</summary>
    public IEditorMode? ActiveMode => _activeMode;

    /// <summary>Optional label provider for the menu bar Home button.</summary>
    public Func<string>? HomeButtonLabelProvider { get; set; }

    /// <summary>Optional label provider for the menu bar mode-switcher menu.</summary>
    public Func<string>? SwitchModeMenuLabelProvider { get; set; }

    /// <summary>Restores default window placements, visibility and region proportions.</summary>
    public void RequestResetLayout() => Workspace.ResetLayout();

    /// <summary>Whether the Asset Browser window is currently visible.</summary>
    public bool AssetBrowserOpen
    {
        get => Workspace.Layout.TryGetWindow(AssetBrowserWindowId, out EditorWindowPlacement placement)
            && placement.IsOpen
            && !(placement.Region == Extensibility.EditorDockRegion.Left && Workspace.Layout.IsLeftCollapsed);
        set => Workspace.TrySetOpen(AssetBrowserWindowId, value);
    }

    /// <summary>Switches to the mode identified by <paramref name="modeId"/> without discarding other modes' state.</summary>
    /// <param name="modeId">Target mode ID.</param>
    /// <param name="error">Failure message on error; empty on success.</param>
    /// <returns>True when the mode is now active.</returns>
    public bool TryEnterMode(string modeId, out string error)
    {
        if (_context.Project.IsUntitled)
        {
            error = "No project is currently open.";
            return false;
        }

        if (!TryFindMode(modeId, out IEditorMode? next))
        {
            error = $"Unknown editor mode: {modeId}";
            return false;
        }

        if (ReferenceEquals(_activeMode, next))
        {
            error = string.Empty;
            return true;
        }

        _activeMode?.OnExit(_context);
        _activeMode = next;
        _activeMode.OnEnter(_context);
        error = string.Empty;
        return true;
    }

    /// <summary>Returns to the card-based home hub while preserving open mode state in memory.</summary>
    public void ReturnToHome()
    {
        if (_activeMode == null)
        {
            return;
        }

        _activeMode.OnExit(_context);
        _activeMode = null;
    }

    /// <summary>
    /// Requests exiting the editor; prompts to save or discard when any mode has unsaved changes.
    /// </summary>
    public void RequestExit()
    {
        if (!HasAnyUnsavedChanges())
        {
            _engine.Stop();
            return;
        }

        _exitError = string.Empty;
        _exitConfirmRequested = true;
    }

    /// <summary>
    /// Opens another <c>.alco</c> project in this editor session: checks unsaved changes across all modes,
    /// swaps the mounted asset sources and retargets the UI. Used by both the File menu and the agent API.
    /// </summary>
    /// <param name="path">Path of the <c>.alco</c> project file.</param>
    /// <param name="discardUnsaved">Whether to discard unsaved document/mode changes.</param>
    /// <param name="error">Failure description; empty on success.</param>
    /// <returns>True when the requested project is now open.</returns>
    public bool TryOpenProject(string path, bool discardUnsaved, out string error)
    {
        return _projectOpener.TryOpen(path, discardUnsaved, out error);
    }

    /// <summary>Schedules the platform file picker for choosing a project to open.</summary>
    public void RequestOpenProjectDialog() => _openProjectDialogRequested = true;

    /// <summary>
    /// Emits all editor ImGui content for the current frame. Call from the game update
    /// phase only (see the class remarks).
    /// </summary>
    public void DoUI(float delta)
    {
        DrawMainMenuBar();

        if (_openProjectDialogRequested)
        {
            _openProjectDialogRequested = false;
            OpenProjectDialog();
        }
        DrawOpenProjectModal();
        DrawExitConfirmModal();

        if (_context.Project.IsUntitled)
        {
            _startupScreen.DrawContent();
            return;
        }

        if (_activeMode == null)
        {
            _homePanel.DrawContent(_context, _sortedModes);
            return;
        }

        _activeMode.Draw(_context, delta);
    }

    /// <inheritdoc />
    public override unsafe void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _activeMode?.OnExit(_context);
        _activeMode = null;
        _context.ProjectChanged -= OnProjectChanged;
        _documents.DocumentActivated -= OnDocumentActivated;
        for (int i = 0; i < _sortedModes.Count; i++)
        {
            if (_sortedModes[i] is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        Workspace.Dispose();
        _documents.CloseAll(force: true);
        ImGui.GetIO().NativePtr->IniFilename = null;
        Marshal.FreeHGlobal(_iniFilename);
        _iniFilename = IntPtr.Zero;
    }

    private void InitializeInitialMode(string? initialModeId)
    {
        if (!string.IsNullOrWhiteSpace(initialModeId) && TryEnterMode(initialModeId, out _))
        {
            return;
        }

        // Preserve single-mode startup behavior (e.g. Alco.Editor.App) while landing on the
        // card hub whenever multiple workspace modes are registered (e.g. Game.Editor).
        if (_sortedModes.Count == 1)
        {
            TryEnterMode(_sortedModes[0].Id, out _);
        }
    }

    private bool TryFindMode(string modeId, [NotNullWhen(true)] out IEditorMode? mode)
    {
        for (int i = 0; i < _sortedModes.Count; i++)
        {
            if (string.Equals(_sortedModes[i].Id, modeId, StringComparison.Ordinal))
            {
                mode = _sortedModes[i];
                return true;
            }
        }
        mode = null;
        return false;
    }

    private void OnDocumentActivated(AssetDocument document)
    {
        Workspace.TryShow(AssetDocumentWindowId);
        if (!_context.Project.IsUntitled && _activeMode?.Id != AssetEditorModeId)
        {
            TryEnterMode(AssetEditorModeId, out _);
        }
    }

    private void OnProjectChanged(AlcoProject project)
    {
        _activeMode?.OnExit(_context);
        _activeMode = null;
        if (!project.IsUntitled)
        {
            SetIniFilename(Path.Combine(project.ProjectDirectory, "imgui.ini"));
            if (_sortedModes.Count == 1)
            {
                TryEnterMode(_sortedModes[0].Id, out _);
            }
        }
        RecordProjectOpened(project);
        _engine.MainView.Title = string.Format(WindowTitleFormat, project.Name);
    }

    private string? PrepareModesForProjectSwitch(bool discardUnsaved)
    {
        var dirtyModes = new List<string>();
        for (int i = 0; i < _sortedModes.Count; i++)
        {
            IEditorMode mode = _sortedModes[i];
            if (!mode.HasUnsavedChanges)
            {
                continue;
            }

            if (discardUnsaved)
            {
                mode.DiscardUnsavedChanges();
            }
            else
            {
                dirtyModes.Add(mode.Title);
            }
        }

        return dirtyModes.Count > 0
            ? "Unsaved changes in: " + string.Join(", ", dirtyModes)
            : null;
    }

    private void RecordProjectOpened(AlcoProject project)
    {
        if (project.IsUntitled)
        {
            return;
        }
        _recentProjects.OnProjectOpened(project.FilePath!);
        _engine.SavePreference(PreferenceApplication, RecentProjectsKey, _recentProjects);
    }

    private void DrawMainMenuBar()
    {
        if (!ImGui.BeginMainMenuBar())
        {
            return;
        }

        if (!_context.Project.IsUntitled && _sortedModes.Count > 1)
        {
            if (_activeMode != null)
            {
                string homeLabel = HomeButtonLabelProvider?.Invoke() ?? "Home";
                if (ImGui.MenuItem(homeLabel))
                {
                    ReturnToHome();
                }
            }

            string switcherTitle = _activeMode?.Title ?? (SwitchModeMenuLabelProvider?.Invoke() ?? "Workspaces");
            if (ImGui.BeginMenu($"{switcherTitle}###mode_switcher"))
            {
                for (int i = 0; i < _sortedModes.Count; i++)
                {
                    IEditorMode mode = _sortedModes[i];
                    bool isCurrent = ReferenceEquals(_activeMode, mode);
                    string label = mode.HasUnsavedChanges ? $"{mode.Title} *" : mode.Title;
                    if (ImGui.MenuItem($"{label}###switch_{mode.Id}", string.Empty, isCurrent))
                    {
                        TryEnterMode(mode.Id, out _);
                    }
                }
                ImGui.EndMenu();
            }
            ImGui.Separator();
        }

        IReadOnlyList<EditorMenu> menus = _registry.Menus.Menus;
        for (int i = 0; i < menus.Count; i++)
        {
            EditorMenu menu = menus[i];
            if (menu.Title == WindowMenuTitle && _activeMode?.Id != AssetEditorModeId)
            {
                continue;
            }

            if (!ImGui.BeginMenu(menu.Title))
            {
                continue;
            }

            DrawMenuEntries(menu.Entries);

            if (menu.Title == WindowMenuTitle)
            {
                ImGui.Separator();
                Workspace.DrawWindowMenu();
                IReadOnlyList<IEditorPanel> panels = _registry.Panels.Panels;
                for (int j = 0; j < panels.Count; j++)
                {
                    IEditorPanel panel = panels[j];
                    bool open = panel.IsOpen;
                    if (ImGui.MenuItem(panel.Title, string.Empty, open))
                    {
                        panel.IsOpen = !open;
                    }
                }
            }
            ImGui.EndMenu();
        }

        ImGui.EndMainMenuBar();
    }

    private static void DrawMenuEntries(IReadOnlyList<EditorMenuEntry> entries)
    {
        bool pendingSeparator = false;
        bool drewAnyItem = false;
        for (int j = 0; j < entries.Count; j++)
        {
            EditorMenuEntry entry = entries[j];
            if (entry.IsSeparator)
            {
                if (drewAnyItem)
                {
                    pendingSeparator = true;
                }
                continue;
            }

            EditorMenuItem item = entry.Item!;
            if (item.IsVisible != null && !item.IsVisible())
            {
                continue;
            }

            if (pendingSeparator)
            {
                ImGui.Separator();
                pendingSeparator = false;
            }

            drewAnyItem = true;
            if (ImGui.MenuItem(entry.Label, item.Shortcut,
                    item.IsChecked?.Invoke() ?? false, item.IsEnabled?.Invoke() ?? true))
            {
                item.Execute();
            }
        }
    }

    private unsafe void SetIniFilename(string path)
    {
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(path + '\0');
        IntPtr ptr = Marshal.AllocHGlobal(utf8.Length);
        Marshal.Copy(utf8, 0, ptr, utf8.Length);
        ImGui.GetIO().NativePtr->IniFilename = (byte*)ptr;
        Marshal.FreeHGlobal(_iniFilename);
        _iniFilename = ptr;
    }

    private async void OpenProjectDialog()
    {
        string[] files = await _engine.MainView.OpenFilePickerAsync(
            _context.Project.ProjectDirectory,
            allowMultiple: false,
            new DialogFileFilter("Alco Project", "alco"));
        if (files.Length == 0)
        {
            return;
        }

        if (TryOpenProject(files[0], discardUnsaved: false, out string error))
        {
            return;
        }
        _pendingProjectPath = files[0];
        _projectOpenError = error;
        _openProjectConfirm = true;
    }

    private void DrawOpenProjectModal()
    {
        if (_openProjectConfirm)
        {
            _openProjectConfirm = false;
            ImGui.OpenPopup("Open Project");
        }

        bool open = true;
        if (!ImGui.BeginPopupModal("Open Project", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            return;
        }

        ImGui.TextUnformatted(_projectOpenError);
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        bool hasDirty = HasAnyUnsavedChanges();
        if (hasDirty)
        {
            if (ImGui.Button("Discard and Switch", new Vector2(140f, 0f)))
            {
                TryOpenProject(_pendingProjectPath, discardUnsaved: true, out _);
                _pendingProjectPath = string.Empty;
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
        }
        if (ImGui.Button(hasDirty ? "Cancel" : "OK", new Vector2(140f, 0f)))
        {
            _pendingProjectPath = string.Empty;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawExitConfirmModal()
    {
        if (_exitConfirmRequested)
        {
            _exitConfirmRequested = false;
            ImGui.OpenPopup("Unsaved Changes###ExitEditorConfirm");
        }

        bool open = true;
        if (!ImGui.BeginPopupModal("Unsaved Changes###ExitEditorConfirm", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            return;
        }

        ImGui.TextUnformatted("Save unsaved changes before exiting?");
        for (int i = 0; i < _sortedModes.Count; i++)
        {
            if (_sortedModes[i].HasUnsavedChanges)
            {
                ImGui.BulletText(_sortedModes[i].Title);
            }
        }
        if (!string.IsNullOrEmpty(_exitError))
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), _exitError);
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (ImGui.Button("Save All & Exit", new Vector2(130f, 0f)))
        {
            if (TrySaveAllModes(out string saveError))
            {
                ImGui.CloseCurrentPopup();
                _engine.Stop();
            }
            else
            {
                _exitError = saveError;
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Discard & Exit", new Vector2(120f, 0f)))
        {
            for (int i = 0; i < _sortedModes.Count; i++)
            {
                _sortedModes[i].DiscardUnsavedChanges();
            }
            ImGui.CloseCurrentPopup();
            _engine.Stop();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(90f, 0f)))
        {
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private bool HasAnyUnsavedChanges()
    {
        for (int i = 0; i < _sortedModes.Count; i++)
        {
            if (_sortedModes[i].HasUnsavedChanges)
            {
                return true;
            }
        }
        return false;
    }

    private bool TrySaveAllModes(out string error)
    {
        for (int i = 0; i < _sortedModes.Count; i++)
        {
            if (_sortedModes[i].HasUnsavedChanges && !_sortedModes[i].TrySaveAll(out error))
            {
                return false;
            }
        }
        error = string.Empty;
        return true;
    }
}
