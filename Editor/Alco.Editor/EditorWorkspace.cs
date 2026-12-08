using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Alco.Editor.Extensibility;
using Alco.ImGUI;

namespace Alco.Editor;

/// <summary>
/// Hosts registered windows in four resizable tabbed regions with a VS Code-style collapsible left sidebar.
/// Window lifetime and document lifetime are independent of tab visibility and placement.
/// </summary>
public sealed class EditorWorkspace : IDisposable
{
    private const float SplitterThickness = 6f;
    private const float ActivityBarWidth = 38f;
    private const float ActivityItemHeight = 40f;
    private const float DropEdgeThickness = 36f;
    private const float MinSideWidth = 180f;
    private const float MinCenterWidth = 240f;
    private const float MinVerticalHeight = 120f;
    private const string PreferenceApplication = "Alco.Editor";
    private const string WindowPayload = "ALCO_EDITOR_WINDOW";
    private readonly EditorContext _context;
    private readonly WindowRegistry _registry;
    private readonly HashSet<EditorDockRegion> _selectionRequests = new();
    private string _preferenceKey;
    private string? _pendingMove;
    private EditorDockRegion _pendingRegion;
    private string? _pendingClose;
    private double _saveAt = double.PositiveInfinity;
    private bool _disposed;

    /// <summary>Creates a workspace and restores the current project's saved layout.</summary>
    public EditorWorkspace(EditorContext context, WindowRegistry registry)
    {
        _context = context;
        _registry = registry;
        _preferenceKey = GetPreferenceKey(context.Project);
        Layout = LoadLayout();
        RequestSelections();
        _context.ProjectChanged += OnProjectChanged;
    }

    /// <summary>The current placements, selections and splitter proportions.</summary>
    public EditorWorkspaceLayout Layout { get; private set; }

    /// <summary>Returns whether any registered window is currently placed in <paramref name="region"/>.</summary>
    public bool HasRegionWindows(EditorDockRegion region)
    {
        for (int i = 0; i < Layout.Windows.Count; i++)
        {
            if (Layout.Windows[i].Region == region)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Shows and selects a registered window without recreating its content.</summary>
    public bool TryShow(string id) => TrySetOpen(id, true);

    /// <summary>Changes visibility without disposing the window or its documents.</summary>
    public bool TrySetOpen(string id, bool open)
    {
        if (!Layout.TrySetOpen(id, open))
        {
            return false;
        }
        RequestSelections();
        ScheduleSave();
        return true;
    }

    /// <summary>Moves a window into a region, making it visible and selected.</summary>
    public bool TryMove(string id, EditorDockRegion region)
    {
        if (!Layout.TryMove(id, region))
        {
            return false;
        }
        RequestSelections();
        ScheduleSave();
        return true;
    }

    /// <summary>Toggles the left sidebar drawer between expanded and collapsed states.</summary>
    public bool ToggleLeftSidebar()
    {
        if (!Layout.ToggleLeftCollapsed())
        {
            return false;
        }
        RequestSelections();
        ScheduleSave();
        return true;
    }

    /// <summary>Restores default window placements, visibility and splitter sizes.</summary>
    public void ResetLayout()
    {
        Layout.Reset(_registry);
        RequestSelections();
        ScheduleSave();
    }

    /// <summary>Draws the workspace inside the current ImGui host window.</summary>
    public void Draw()
    {
        if (Layout.Windows.Count != _registry.Windows.Count)
        {
            Layout.Reconcile(_registry);
            RequestSelections();
        }

        ImGuiIOPtr io = ImGui.GetIO();
        if (!io.WantTextInput && io.KeyCtrl && !io.KeyShift && !io.KeyAlt && ImGui.IsKeyPressed(ImGuiKey.B, false))
        {
            ToggleLeftSidebar();
        }

        Vector2 origin = ImGui.GetCursorScreenPos();
        Vector2 size = Vector2.Max(ImGui.GetContentRegionAvail(), new Vector2(32f));

        bool showActivityBar = HasRegionWindows(EditorDockRegion.Left);
        bool showLeft = !Layout.IsLeftCollapsed && HasOpenWindows(EditorDockRegion.Left);
        bool showRight = HasOpenWindows(EditorDockRegion.Right);
        bool showTop = HasOpenWindows(EditorDockRegion.Top);
        bool showBottom = HasOpenWindows(EditorDockRegion.Bottom);

        float activityWidth = showActivityBar ? ActivityBarWidth : 0f;
        Vector2 workOrigin = origin + new Vector2(activityWidth, 0f);
        float workWidth = Math.Max(32f, size.X - activityWidth);

        if (showActivityBar)
        {
            DrawActivityBar(origin, size.Y);
        }

        int verticalSplitters = (showLeft ? 1 : 0) + (showRight ? 1 : 0);
        float availableWidth = Math.Max(2f, workWidth - verticalSplitters * SplitterThickness);
        float effectiveMinSide = Math.Min(MinSideWidth, availableWidth * 0.35f);
        float effectiveMinCenter = Math.Min(MinCenterWidth, availableWidth * 0.4f);

        float leftWidth = showLeft ? ClampExtent(availableWidth * Layout.LeftWidthRatio, availableWidth, effectiveMinSide) : 0f;
        float rightWidth = showRight ? ClampExtent(availableWidth * Layout.RightWidthRatio, availableWidth, effectiveMinSide) : 0f;
        ClampSidePair(availableWidth, effectiveMinSide, effectiveMinCenter, ref leftWidth, ref rightWidth);
        float centerWidth = Math.Max(2f, availableWidth - leftWidth - rightWidth);

        float centerX = workOrigin.X + (showLeft ? leftWidth + SplitterThickness : 0f);
        float rightX = centerX + centerWidth + (showRight ? SplitterThickness : 0f);

        if (showLeft)
        {
            DrawRegion(EditorDockRegion.Left, workOrigin, new Vector2(leftWidth, size.Y));
            float maxLeft = Math.Max(effectiveMinSide, availableWidth - rightWidth - effectiveMinCenter);
            DrawHorizontalResizeSplitter("##workspace_left_splitter", workOrigin + new Vector2(leftWidth, 0f),
                size.Y, availableWidth, leftWidth, effectiveMinSide, maxLeft, isRightSide: false);
        }

        DrawCenterColumn(new Vector2(centerX, origin.Y), new Vector2(centerWidth, size.Y), showTop, showBottom);

        if (showRight)
        {
            float maxRight = Math.Max(effectiveMinSide, availableWidth - leftWidth - effectiveMinCenter);
            DrawHorizontalResizeSplitter("##workspace_right_splitter", new Vector2(centerX + centerWidth, origin.Y),
                size.Y, availableWidth, rightWidth, effectiveMinSide, maxRight, isRightSide: true);
            DrawRegion(EditorDockRegion.Right, new Vector2(rightX, origin.Y), new Vector2(rightWidth, size.Y));
        }

        if (IsDraggingWorkspaceWindow())
        {
            DrawHiddenDropZones(workOrigin, new Vector2(workWidth, size.Y), centerX, centerWidth,
                showLeft, showRight, showTop, showBottom);
        }

        if (_pendingMove != null)
        {
            TryMove(_pendingMove, _pendingRegion);
            _pendingMove = null;
        }
        if (_pendingClose != null)
        {
            TrySetOpen(_pendingClose, false);
            _pendingClose = null;
        }
        if (ImGui.GetTime() >= _saveAt)
        {
            SaveLayout();
        }
    }

    /// <summary>Draws visibility and placement commands inside the shell's Window menu.</summary>
    public void DrawWindowMenu()
    {
        for (int i = 0; i < _registry.Windows.Count; i++)
        {
            IEditorWindow window = _registry.Windows[i];
            if (!Layout.TryGetWindow(window.Id, out EditorWindowPlacement placement))
            {
                continue;
            }
            bool isCollapsedLeft = placement.Region == EditorDockRegion.Left && Layout.IsLeftCollapsed;
            bool isVisible = placement.IsOpen && !isCollapsedLeft;
            ImGui.PushID(window.Id);
            if (ImGui.MenuItem(window.Title, string.Empty, isVisible))
            {
                TrySetOpen(window.Id, !isVisible);
            }
            ImGui.PopID();
        }
        if (!ImGui.BeginMenu("Move Window"))
        {
            return;
        }
        for (int i = 0; i < _registry.Windows.Count; i++)
        {
            IEditorWindow window = _registry.Windows[i];
            ImGui.PushID(window.Id);
            if (ImGui.BeginMenu(window.Title))
            {
                DrawMoveMenu(window.Id, false);
                ImGui.EndMenu();
            }
            ImGui.PopID();
        }
        ImGui.EndMenu();
    }

    /// <summary>Saves the layout and releases resources owned by contributed windows.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _context.ProjectChanged -= OnProjectChanged;
        SaveLayout();
        foreach (IEditorWindow window in _registry.Windows)
        {
            if (window is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    private bool HasOpenWindows(EditorDockRegion region)
    {
        for (int i = 0; i < Layout.Windows.Count; i++)
        {
            EditorWindowPlacement placement = Layout.Windows[i];
            if (placement.Region == region && placement.IsOpen)
            {
                return true;
            }
        }
        return false;
    }

    private void DrawCenterColumn(Vector2 position, Vector2 size, bool showTop, bool showBottom)
    {
        if (showTop && showBottom)
        {
            float availableHeight = Math.Max(2f, size.Y - SplitterThickness);
            float bottomHeight = ClampExtent(availableHeight * Layout.BottomHeightRatio, availableHeight, MinVerticalHeight);
            float topHeight = availableHeight - bottomHeight;
            DrawRegion(EditorDockRegion.Top, position, new Vector2(size.X, topHeight));
            DrawVerticalResizeSplitter("##workspace_horizontal", position + new Vector2(0f, topHeight),
                size.X, availableHeight, bottomHeight);
            DrawRegion(EditorDockRegion.Bottom, position + new Vector2(0f, topHeight + SplitterThickness),
                new Vector2(size.X, bottomHeight));
            return;
        }

        if (showTop)
        {
            DrawRegion(EditorDockRegion.Top, position, size);
            return;
        }

        if (showBottom)
        {
            DrawRegion(EditorDockRegion.Bottom, position, size);
            return;
        }

        DrawRegion(EditorDockRegion.Top, position, size);
    }

    private void DrawActivityBar(Vector2 origin, float height)
    {
        ImGuiStylePtr style = ImGui.GetStyle();
        ImGui.SetCursorScreenPos(origin);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, style.Colors[(int)ImGuiCol.WindowBg]);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);

        if (ImGui.BeginChild("##workspace_activity_bar", new Vector2(ActivityBarWidth, height), ImGuiChildFlags.None,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            ImDrawListPtr drawList = ImGui.GetWindowDrawList();
            drawList.AddLine(
                new Vector2(origin.X + ActivityBarWidth - 1f, origin.Y),
                new Vector2(origin.X + ActivityBarWidth - 1f, origin.Y + height),
                ImGui.GetColorU32(style.Colors[(int)ImGuiCol.Separator]),
                1f);

            float slotY = 4f;
            for (int i = 0; i < _registry.Windows.Count; i++)
            {
                IEditorWindow window = _registry.Windows[i];
                if (!Layout.TryGetWindow(window.Id, out EditorWindowPlacement placement)
                    || placement.Region != EditorDockRegion.Left)
                {
                    continue;
                }

                bool isActive = !Layout.IsLeftCollapsed && placement.IsOpen && placement.IsSelected;
                Vector2 itemPos = origin + new Vector2(0f, slotY);
                ImGui.SetCursorScreenPos(itemPos);
                ImGui.PushID(window.Id);
                bool clicked = ImGui.InvisibleButton("##activity_item", new Vector2(ActivityBarWidth, ActivityItemHeight));
                bool hovered = ImGui.IsItemHovered();
                SetDragSource(window);
                if (ImGui.BeginPopupContextItem($"##activity_menu:{window.Id}"))
                {
                    DrawMoveMenu(window.Id, true);
                    ImGui.Separator();
                    if (ImGui.MenuItem("Hide Window"))
                    {
                        _pendingClose = window.Id;
                    }
                    ImGui.EndPopup();
                }

                if (clicked)
                {
                    if (isActive)
                    {
                        Layout.IsLeftCollapsed = true;
                        ScheduleSave();
                    }
                    else
                    {
                        TrySetOpen(window.Id, true);
                    }
                }

                DrawActivityItemVisuals(drawList, style, window, itemPos, isActive, hovered);
                if (hovered)
                {
                    ImGui.SetTooltip($"{window.Title} (Ctrl+B)");
                }
                ImGui.PopID();
                slotY += ActivityItemHeight;
            }

            if (height >= slotY + ActivityItemHeight)
            {
                Vector2 togglePos = origin + new Vector2(0f, height - ActivityItemHeight - 4f);
                ImGui.SetCursorScreenPos(togglePos);
                if (ImGui.InvisibleButton("##activity_toggle", new Vector2(ActivityBarWidth, ActivityItemHeight)))
                {
                    ToggleLeftSidebar();
                }
                bool toggleHovered = ImGui.IsItemHovered();
                if (toggleHovered)
                {
                    Vector4 hoverColor = style.Colors[(int)ImGuiCol.HeaderHovered] with { W = 0.35f };
                    drawList.AddRectFilled(togglePos + new Vector2(4f, 4f),
                        togglePos + new Vector2(ActivityBarWidth - 4f, ActivityItemHeight - 4f),
                        ImGui.GetColorU32(hoverColor), 4f);
                    ImGui.SetTooltip(Layout.IsLeftCollapsed
                        ? "Expand Left Sidebar (Ctrl+B)"
                        : "Collapse Left Sidebar (Ctrl+B)");
                }

                uint chevronColor = ImGui.GetColorU32(toggleHovered
                    ? style.Colors[(int)ImGuiCol.Text]
                    : style.Colors[(int)ImGuiCol.TextDisabled]);
                DrawChevronGlyph(drawList, togglePos + new Vector2(ActivityBarWidth * 0.5f, ActivityItemHeight * 0.5f),
                    pointRight: Layout.IsLeftCollapsed, chevronColor);
            }
        }
        ImGui.EndChild();
        AcceptDrop(EditorDockRegion.Left);

        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor();
    }

    private static void DrawActivityItemVisuals(
        ImDrawListPtr drawList,
        ImGuiStylePtr style,
        IEditorWindow window,
        Vector2 itemPos,
        bool isActive,
        bool hovered)
    {
        if (hovered && !isActive)
        {
            Vector4 hoverBg = style.Colors[(int)ImGuiCol.HeaderHovered] with { W = 0.28f };
            drawList.AddRectFilled(itemPos + new Vector2(4f, 3f),
                itemPos + new Vector2(ActivityBarWidth - 4f, ActivityItemHeight - 3f),
                ImGui.GetColorU32(hoverBg), 4f);
        }

        if (isActive)
        {
            Vector4 activeBg = style.Colors[(int)ImGuiCol.FrameBg] with { W = 0.55f };
            drawList.AddRectFilled(itemPos + new Vector2(4f, 3f),
                itemPos + new Vector2(ActivityBarWidth - 4f, ActivityItemHeight - 3f),
                ImGui.GetColorU32(activeBg), 4f);
            drawList.AddRectFilled(
                itemPos + new Vector2(0f, 7f),
                itemPos + new Vector2(3f, ActivityItemHeight - 7f),
                ImGui.GetColorU32(style.Colors[(int)ImGuiCol.CheckMark]));
        }

        uint iconColor = ImGui.GetColorU32(isActive || hovered
            ? style.Colors[(int)ImGuiCol.Text]
            : style.Colors[(int)ImGuiCol.TextDisabled]);
        Vector2 center = itemPos + new Vector2(ActivityBarWidth * 0.5f, ActivityItemHeight * 0.5f);

        if (window.Id == EditorSystem.AssetBrowserWindowId)
        {
            DrawFilesGlyph(drawList, center, iconColor);
            return;
        }
        DrawGenericWindowGlyph(drawList, center, window.Title, iconColor);
    }

    private static void DrawFilesGlyph(ImDrawListPtr drawList, Vector2 center, uint color)
    {
        // Overlapping document sheets representing the explorer tree.
        Vector2 backMin = center + new Vector2(-7f, -8f);
        Vector2 backMax = center + new Vector2(3f, 5f);
        drawList.AddRect(backMin, backMax, color, 1.5f, ImDrawFlags.None, 1.4f);

        Vector2 frontMin = center + new Vector2(-3f, -4f);
        Vector2 frontMax = center + new Vector2(7f, 9f);
        drawList.AddRectFilled(frontMin, frontMax, ImGui.GetColorU32(ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg]), 1.5f);
        drawList.AddRect(frontMin, frontMax, color, 1.5f, ImDrawFlags.None, 1.5f);
        drawList.AddLine(center + new Vector2(-1f, 0f), center + new Vector2(5f, 0f), color, 1.2f);
        drawList.AddLine(center + new Vector2(-1f, 4f), center + new Vector2(4f, 4f), color, 1.2f);
    }

    private static void DrawGenericWindowGlyph(ImDrawListPtr drawList, Vector2 center, string title, uint color)
    {
        Vector2 min = center + new Vector2(-8f, -8f);
        Vector2 max = center + new Vector2(8f, 8f);
        drawList.AddRect(min, max, color, 2f, ImDrawFlags.None, 1.4f);
        string initial = string.IsNullOrWhiteSpace(title) ? "?" : title[..1].ToUpperInvariant();
        Vector2 textSize = ImGui.CalcTextSize(initial);
        drawList.AddText(center - textSize * 0.5f, color, initial);
    }

    private static void DrawChevronGlyph(ImDrawListPtr drawList, Vector2 center, bool pointRight, uint color)
    {
        float dir = pointRight ? 1f : -1f;
        for (int i = 0; i < 2; i++)
        {
            float offsetX = (i - 0.5f) * 4.5f;
            Vector2 tip = center + new Vector2(offsetX + dir * 2.5f, 0f);
            Vector2 top = center + new Vector2(offsetX - dir * 2.5f, -4.5f);
            Vector2 bottom = center + new Vector2(offsetX - dir * 2.5f, 4.5f);
            drawList.AddLine(top, tip, color, 1.5f);
            drawList.AddLine(tip, bottom, color, 1.5f);
        }
    }

    private void DrawRegion(EditorDockRegion region, Vector2 position, Vector2 size)
    {
        ImGui.SetCursorScreenPos(position);
        ImGui.PushID((int)region);
        if (ImGui.BeginChild("##workspace_region", size, ImGuiChildFlags.Borders,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (TryGetSingleDocumentWindow(region, out IEditorWindow? docWindow, out EditorWindowPlacement? docPlacement))
            {
                _selectionRequests.Remove(region);
                if (!docPlacement!.IsSelected)
                {
                    Layout.TrySelect(docWindow!.Id);
                    ScheduleSave();
                }
                DrawWindowContent(docWindow!);
            }
            else
            {
                DrawTabbedRegion(region);
            }
        }
        ImGui.EndChild();
        AcceptDrop(region);
        ImGui.PopID();
    }

    private bool TryGetSingleDocumentWindow(
        EditorDockRegion region,
        out IEditorWindow? documentWindow,
        out EditorWindowPlacement? documentPlacement)
    {
        documentWindow = null;
        documentPlacement = null;
        if (region != EditorDockRegion.Top)
        {
            return false;
        }

        int openCount = 0;
        for (int i = 0; i < _registry.Windows.Count; i++)
        {
            IEditorWindow window = _registry.Windows[i];
            if (!Layout.TryGetWindow(window.Id, out EditorWindowPlacement placement)
                || placement.Region != region || !placement.IsOpen)
            {
                continue;
            }
            openCount++;
            documentWindow = window;
            documentPlacement = placement;
        }

        return openCount == 1 && documentWindow?.Id == EditorSystem.AssetDocumentWindowId;
    }

    private void DrawTabbedRegion(EditorDockRegion region)
    {
        bool hasWindows = false;
        string? requestedId = _selectionRequests.Contains(region)
            ? Layout.Windows.Find(window => window.Region == region && window.IsSelected)?.Id
            : null;
        if (ImGui.BeginTabBar("##workspace_tabs", ImGuiTabBarFlags.FittingPolicyScroll))
        {
            for (int i = 0; i < _registry.Windows.Count; i++)
            {
                IEditorWindow window = _registry.Windows[i];
                if (!Layout.TryGetWindow(window.Id, out EditorWindowPlacement placement)
                    || placement.Region != region || !placement.IsOpen)
                {
                    continue;
                }
                hasWindows = true;
                bool open = true;
                ImGuiTabItemFlags flags = requestedId == window.Id
                    ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
                bool visible = ImGui.BeginTabItem($"{window.Title}###workspace:{window.Id}", ref open, flags);
                SetDragSource(window);
                if (ImGui.BeginPopupContextItem($"##window_menu:{window.Id}"))
                {
                    DrawMoveMenu(window.Id, true);
                    ImGui.Separator();
                    if (ImGui.MenuItem("Hide Window"))
                    {
                        _pendingClose = window.Id;
                    }
                    ImGui.EndPopup();
                }
                if (!open)
                {
                    _pendingClose = window.Id;
                }
                if (!visible)
                {
                    continue;
                }
                if (requestedId == window.Id)
                {
                    _selectionRequests.Remove(region);
                }
                if (requestedId == null && !placement.IsSelected)
                {
                    Layout.TrySelect(window.Id);
                    ScheduleSave();
                }
                DrawWindowContent(window);
                ImGui.EndTabItem();
            }

            if (region == EditorDockRegion.Left && hasWindows)
            {
                if (ImGui.TabItemButton("<<##collapse_left", ImGuiTabItemFlags.Trailing | ImGuiTabItemFlags.NoTooltip))
                {
                    Layout.IsLeftCollapsed = true;
                    ScheduleSave();
                }
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip("Collapse Left Sidebar (Ctrl+B)");
                }
            }

            ImGui.EndTabBar();
        }
        if (!hasWindows)
        {
            ImGui.TextDisabled($"{region} region");
            ImGui.TextWrapped("Drop a window tab here, or open a window from the Window menu.");
        }
    }

    private void DrawWindowContent(IEditorWindow window)
    {
        ImGui.PushID(window.Id);
        if (ImGui.BeginChild("##window_content", Vector2.Zero))
        {
            window.Draw(_context);
        }
        ImGui.EndChild();
        ImGui.PopID();
    }

    private void DrawMoveMenu(string id, bool defer)
    {
        if (!Layout.TryGetWindow(id, out EditorWindowPlacement placement))
        {
            return;
        }
        DrawRegionItem(EditorDockRegion.Left);
        DrawRegionItem(EditorDockRegion.Top);
        DrawRegionItem(EditorDockRegion.Bottom);
        DrawRegionItem(EditorDockRegion.Right);

        void DrawRegionItem(EditorDockRegion region)
        {
            if (!ImGui.MenuItem($"Move to {region}", string.Empty, placement.Region == region))
            {
                return;
            }
            if (defer)
            {
                _pendingMove = id;
                _pendingRegion = region;
                return;
            }
            TryMove(id, region);
        }
    }

    private static unsafe bool IsDraggingWorkspaceWindow()
    {
        ImGuiPayloadPtr payload = ImGui.GetDragDropPayload();
        return payload.NativePtr != null && payload.IsDataType(WindowPayload);
    }

    private void DrawHiddenDropZones(
        Vector2 workOrigin,
        Vector2 workSize,
        float centerX,
        float centerWidth,
        bool showLeft,
        bool showRight,
        bool showTop,
        bool showBottom)
    {
        if (!showLeft)
        {
            DrawDropZone("##drop_left", EditorDockRegion.Left, workOrigin,
                new Vector2(Math.Min(DropEdgeThickness, workSize.X * 0.25f), workSize.Y), "Left");
        }
        if (!showRight)
        {
            float w = Math.Min(DropEdgeThickness, workSize.X * 0.25f);
            DrawDropZone("##drop_right", EditorDockRegion.Right,
                new Vector2(workOrigin.X + workSize.X - w, workOrigin.Y), new Vector2(w, workSize.Y), "Right");
        }
        if (!showBottom && centerWidth > 48f)
        {
            float h = Math.Min(DropEdgeThickness, workSize.Y * 0.25f);
            DrawDropZone("##drop_bottom", EditorDockRegion.Bottom,
                new Vector2(centerX, workOrigin.Y + workSize.Y - h), new Vector2(centerWidth, h), "Bottom");
        }
        if (!showTop && centerWidth > 48f)
        {
            float h = Math.Min(DropEdgeThickness, workSize.Y * 0.25f);
            DrawDropZone("##drop_top", EditorDockRegion.Top,
                new Vector2(centerX, workOrigin.Y), new Vector2(centerWidth, h), "Top");
        }
    }

    private void DrawDropZone(string id, EditorDockRegion region, Vector2 position, Vector2 size, string label)
    {
        if (size.X < 4f || size.Y < 4f)
        {
            return;
        }
        ImGui.SetCursorScreenPos(position);
        ImGui.InvisibleButton(id, size);
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        AcceptDrop(region);

        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        ImGuiStylePtr style = ImGui.GetStyle();
        Vector4 fill = style.Colors[(int)ImGuiCol.DockingPreview];
        if (!hovered)
        {
            fill.W *= 0.45f;
        }
        drawList.AddRectFilled(position, position + size, ImGui.GetColorU32(fill), 4f);
        drawList.AddRect(position, position + size, ImGui.GetColorU32(style.Colors[(int)ImGuiCol.CheckMark]), 4f);
        Vector2 textSize = ImGui.CalcTextSize(label);
        if (textSize.X <= size.X - 4f && textSize.Y <= size.Y - 4f)
        {
            drawList.AddText(position + (size - textSize) * 0.5f,
                ImGui.GetColorU32(style.Colors[(int)ImGuiCol.Text]), label);
        }
    }

    private static unsafe void SetDragSource(IEditorWindow window)
    {
        if (!ImGui.BeginDragDropSource(ImGuiDragDropFlags.SourceNoDisableHover))
        {
            return;
        }
        int byteCount = Encoding.UTF8.GetByteCount(window.Id);
        Span<byte> bytes = byteCount <= 512 ? stackalloc byte[byteCount] : new byte[byteCount];
        Encoding.UTF8.GetBytes(window.Id, bytes);
        fixed (byte* data = bytes)
        {
            ImGui.SetDragDropPayload(WindowPayload, (IntPtr)data, (uint)byteCount);
        }
        ImGui.TextUnformatted(window.Title);
        ImGui.TextDisabled("Drop in Left, Top, Bottom or Right");
        ImGui.EndDragDropSource();
    }

    private unsafe void AcceptDrop(EditorDockRegion region)
    {
        if (!ImGui.BeginDragDropTarget())
        {
            return;
        }
        ImGuiPayloadPtr payload = ImGui.AcceptDragDropPayload(WindowPayload);
        if (payload.NativePtr != null && payload.IsDelivery() && payload.DataSize > 0)
        {
            _pendingMove = Encoding.UTF8.GetString((byte*)payload.Data, payload.DataSize);
            _pendingRegion = region;
        }
        ImGui.EndDragDropTarget();
    }

    private void DrawHorizontalResizeSplitter(
        string id,
        Vector2 position,
        float height,
        float availableWidth,
        float extent,
        float minSide,
        float maxSide,
        bool isRightSide)
    {
        DrawSplitterBar(id, position, new Vector2(SplitterThickness, height), vertical: true, delta =>
        {
            float minBound = Math.Min(maxSide, Math.Max(minSide, availableWidth * EditorWorkspaceLayout.MinimumRegionRatio));
            float maxBound = Math.Max(minBound, Math.Min(maxSide, availableWidth * EditorWorkspaceLayout.MaximumRegionRatio));
            float next = Math.Clamp(isRightSide ? extent - delta : extent + delta, minBound, maxBound);
            float ratio = next / availableWidth;
            if (isRightSide)
            {
                Layout.RightWidthRatio = ratio;
            }
            else
            {
                Layout.LeftWidthRatio = ratio;
            }
            ScheduleSave();
        });
    }

    private void DrawVerticalResizeSplitter(string id, Vector2 position, float width, float availableHeight, float extent)
    {
        DrawSplitterBar(id, position, new Vector2(width, SplitterThickness), vertical: false, delta =>
        {
            Layout.BottomHeightRatio = ClampExtent(extent - delta, availableHeight, MinVerticalHeight) / availableHeight;
            ScheduleSave();
        });
    }

    private static void DrawSplitterBar(string id, Vector2 position, Vector2 size, bool vertical, Action<float> onDrag)
    {
        ImGui.SetCursorScreenPos(position);
        ImGui.InvisibleButton(id, size);
        bool hovered = ImGui.IsItemHovered();
        bool active = ImGui.IsItemActive();
        if (active)
        {
            float delta = vertical ? ImGui.GetIO().MouseDelta.X : ImGui.GetIO().MouseDelta.Y;
            if (delta != 0f)
            {
                onDrag(delta);
            }
        }
        if (hovered || active)
        {
            ImGui.SetMouseCursor(vertical ? ImGuiMouseCursor.ResizeEW : ImGuiMouseCursor.ResizeNS);
        }
        uint color = ImGui.GetColorU32(active ? ImGuiCol.SeparatorActive : hovered ? ImGuiCol.SeparatorHovered : ImGuiCol.Border);
        Vector2 start = position + (vertical ? new Vector2(SplitterThickness / 2f, 0f) : new Vector2(0f, SplitterThickness / 2f));
        Vector2 end = start + (vertical ? new Vector2(0f, size.Y) : new Vector2(size.X, 0f));
        ImGui.GetWindowDrawList().AddLine(start, end, color, active ? 2f : 1f);
    }

    private static void ClampSidePair(
        float availableWidth,
        float minSide,
        float minCenter,
        ref float leftWidth,
        ref float rightWidth)
    {
        float maxTotalSide = Math.Max(0f, availableWidth - minCenter);
        if (leftWidth + rightWidth <= maxTotalSide)
        {
            return;
        }
        if (leftWidth > 0f && rightWidth > 0f)
        {
            float scale = maxTotalSide / (leftWidth + rightWidth);
            leftWidth = Math.Max(minSide, leftWidth * scale);
            rightWidth = Math.Max(0f, maxTotalSide - leftWidth);
            return;
        }
        if (leftWidth > 0f)
        {
            leftWidth = maxTotalSide;
        }
        else if (rightWidth > 0f)
        {
            rightWidth = maxTotalSide;
        }
    }

    private static float ClampExtent(float extent, float available, float minimum)
    {
        float effectiveMinimum = Math.Min(minimum, available * 0.35f);
        float minExtent = Math.Max(effectiveMinimum, available * EditorWorkspaceLayout.MinimumRegionRatio);
        float maxExtent = Math.Min(available - effectiveMinimum, available * EditorWorkspaceLayout.MaximumRegionRatio);
        return Math.Clamp(extent, minExtent, maxExtent);
    }

    private void OnProjectChanged(AlcoProject project)
    {
        SaveLayout();
        _preferenceKey = GetPreferenceKey(project);
        Layout = LoadLayout();
        RequestSelections();
    }

    private EditorWorkspaceLayout LoadLayout()
    {
        EditorWorkspaceLayout layout = _context.Engine.LoadPreference<EditorWorkspaceLayout>(PreferenceApplication, _preferenceKey);
        layout.Reconcile(_registry);
        return layout;
    }

    private void RequestSelections()
    {
        foreach (EditorDockRegion region in Enum.GetValues<EditorDockRegion>())
        {
            _selectionRequests.Add(region);
        }
    }

    private void ScheduleSave() => _saveAt = ImGui.GetTime() + 0.5;

    private void SaveLayout()
    {
        _context.Engine.SavePreference(PreferenceApplication, _preferenceKey, Layout);
        _saveAt = double.PositiveInfinity;
    }

    private static string GetPreferenceKey(AlcoProject project)
    {
        string identity = Path.GetFullPath(project.FilePath ?? project.ProjectDirectory);
        if (OperatingSystem.IsWindows())
        {
            identity = identity.ToUpperInvariant();
        }
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return $"workspace-v2-{hash[..16]}";
    }
}
