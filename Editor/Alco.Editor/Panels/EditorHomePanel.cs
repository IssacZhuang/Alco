using System.Numerics;
using Alco.Editor.Extensibility;
using Alco.ImGUI;

namespace Alco.Editor;

/// <summary>
/// Card-based home hub drawn when a project is open and no specific workspace mode is active.
/// Presents each registered <see cref="IEditorMode"/> as an interactive card entry.
/// </summary>
public sealed class EditorHomePanel
{
    private const float MaxContainerWidth = 1080f;
    private const float CardWidth = 320f;
    private const float CardHeight = 166f;
    private const float CardGap = 20f;
    private const float CardRounding = 8f;
    private const float CardPadding = 16f;

    private readonly Action _openProjectDialog;
    private readonly Action<string> _selectMode;

    /// <summary>Creates the home hub panel.</summary>
    /// <param name="openProjectDialog">Callback to open the project picker.</param>
    /// <param name="selectMode">Callback invoked with the chosen mode ID when a card is clicked.</param>
    public EditorHomePanel(Action openProjectDialog, Action<string> selectMode)
    {
        _openProjectDialog = openProjectDialog ?? throw new ArgumentNullException(nameof(openProjectDialog));
        _selectMode = selectMode ?? throw new ArgumentNullException(nameof(selectMode));
    }

    /// <summary>Optional localized header title provider.</summary>
    public Func<string>? HeaderTitleProvider { get; set; }

    /// <summary>Optional localized section title provider.</summary>
    public Func<string>? SectionTitleProvider { get; set; }

    /// <summary>Optional localized switch-project button label provider.</summary>
    public Func<string>? SwitchProjectLabelProvider { get; set; }

    /// <summary>Optional localized open-action hint provider shown at the bottom of each card.</summary>
    public Func<string>? OpenHintLabelProvider { get; set; }

    /// <summary>Optional localized unsaved-badge label provider.</summary>
    public Func<string>? UnsavedBadgeLabelProvider { get; set; }

    /// <summary>Draws the card-based home hub over the full main viewport work area.</summary>
    /// <param name="context">Active editor context.</param>
    /// <param name="modes">Registered editor modes sorted for display.</param>
    public void DrawContent(EditorContext context, IReadOnlyList<IEditorMode> modes)
    {
        ImGuiViewportPtr viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.WorkPos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(viewport.WorkSize, ImGuiCond.Always);

        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
            | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoBringToFrontOnFocus
            | ImGuiWindowFlags.NoNavFocus | ImGuiWindowFlags.NoDocking;

        if (!ImGui.Begin("##editor_home", flags))
        {
            ImGui.End();
            return;
        }

        Vector2 avail = ImGui.GetContentRegionAvail();
        float contentWidth = MathF.Min(MaxContainerWidth, MathF.Max(CardWidth, avail.X - 64f));
        float horizontalMargin = MathF.Max(24f, (avail.X - contentWidth) * 0.5f);

        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 28f);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + horizontalMargin);

        if (ImGui.BeginChild("##home_container", new Vector2(contentWidth, MathF.Max(120f, avail.Y - 40f)),
                ImGuiChildFlags.None, ImGuiWindowFlags.NoBackground))
        {
            DrawHeader(context, contentWidth);
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
            ImGui.Spacing();

            string sectionTitle = SectionTitleProvider?.Invoke() ?? "Editor Workspaces";
            ImGui.TextDisabled(sectionTitle);
            ImGui.Spacing();

            DrawCardGrid(modes, contentWidth);
        }
        ImGui.EndChild();

        ImGui.End();
    }

    private void DrawHeader(EditorContext context, float contentWidth)
    {
        string title = HeaderTitleProvider?.Invoke() ?? "Alco Editor";
        string switchLabel = SwitchProjectLabelProvider?.Invoke() ?? "Switch Project...";
        Vector2 switchSize = new(MathF.Max(130f, ImGui.CalcTextSize(switchLabel).X + 24f), 32f);

        ImGui.SetWindowFontScale(1.6f);
        ImGui.TextUnformatted(title);
        ImGui.SetWindowFontScale(1f);

        ImGui.SameLine(MathF.Max(0f, contentWidth - switchSize.X));
        if (ImGui.Button(switchLabel, switchSize))
        {
            _openProjectDialog();
        }

        string projectDir = context.Project.FilePath ?? context.Project.ProjectDirectory;
        ImGui.TextDisabled($"{context.Project.Name}  —  {projectDir}");
    }

    private void DrawCardGrid(IReadOnlyList<IEditorMode> modes, float contentWidth)
    {
        int columns = Math.Max(1, (int)((contentWidth + CardGap) / (CardWidth + CardGap)));
        float cardWidth = columns == 1
            ? MathF.Min(CardWidth * 1.35f, contentWidth)
            : MathF.Min(CardWidth, (contentWidth - CardGap * (columns - 1)) / columns);

        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        ImFontPtr font = ImGui.GetFont();
        float baseFontSize = ImGui.GetFontSize();

        for (int i = 0; i < modes.Count; i++)
        {
            if (i % columns != 0)
            {
                ImGui.SameLine(0f, CardGap);
            }
            else if (i > 0)
            {
                ImGui.Dummy(new Vector2(0f, CardGap * 0.5f));
            }

            DrawCard(modes[i], new Vector2(cardWidth, CardHeight), drawList, font, baseFontSize);
        }
    }

    private void DrawCard(IEditorMode mode, Vector2 size, ImDrawListPtr drawList, ImFontPtr font, float baseFontSize)
    {
        ImGui.PushID(mode.Id);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = min + size;

        if (ImGui.InvisibleButton("##mode_card", size))
        {
            _selectMode(mode.Id);
        }

        bool hovered = ImGui.IsItemHovered();
        bool active = ImGui.IsItemActive();
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        uint bgColor = ImGui.GetColorU32(active ? ImGuiCol.FrameBgActive : hovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg);
        uint borderColor = ImGui.GetColorU32(hovered ? ImGuiCol.CheckMark : ImGuiCol.Border);
        uint accentColor = ImGui.GetColorU32(ImGuiCol.CheckMark);
        uint textColor = ImGui.GetColorU32(ImGuiCol.Text);
        uint mutedColor = ImGui.GetColorU32(ImGuiCol.TextDisabled);

        drawList.AddRectFilled(min, max, bgColor, CardRounding);
        drawList.AddRect(min, max, borderColor, CardRounding, ImDrawFlags.None, hovered ? 1.8f : 1f);
        drawList.AddRectFilled(
            min + new Vector2(0f, 10f),
            new Vector2(min.X + 4f, max.Y - 10f),
            accentColor,
            2f);

        float textLeft = min.X + CardPadding + 4f;
        float textRight = max.X - CardPadding;
        float wrapWidth = MathF.Max(40f, textRight - textLeft);
        float y = min.Y + CardPadding;

        if (!string.IsNullOrEmpty(mode.Category))
        {
            float smallSize = baseFontSize * 0.85f;
            drawList.AddText(font, smallSize, new Vector2(textLeft, y), accentColor, mode.Category);
        }

        if (mode.HasUnsavedChanges)
        {
            string badge = UnsavedBadgeLabelProvider?.Invoke() ?? "* Unsaved";
            float smallSize = baseFontSize * 0.85f;
            Vector2 badgeSize = ImGui.CalcTextSize(badge) * (smallSize / baseFontSize);
            uint warnColor = ImGui.GetColorU32(new Vector4(0.95f, 0.65f, 0.25f, 1f));
            drawList.AddText(font, smallSize, new Vector2(textRight - badgeSize.X, y), warnColor, badge);
        }

        y += baseFontSize * 1.15f;
        float titleSize = baseFontSize * 1.28f;
        drawList.AddText(font, titleSize, new Vector2(textLeft, y), textColor, mode.Title);
        y += titleSize + 8f;

        if (!string.IsNullOrEmpty(mode.Description))
        {
            drawList.PushClipRect(new Vector2(textLeft, y), new Vector2(textRight, max.Y - CardPadding - baseFontSize - 6f), true);
            drawList.AddText(font, baseFontSize * 0.95f, new Vector2(textLeft, y), mutedColor, mode.Description, wrapWidth);
            drawList.PopClipRect();
        }

        string openHint = OpenHintLabelProvider?.Invoke() ?? "Open ->";
        float hintY = max.Y - CardPadding - baseFontSize;
        drawList.AddText(font, baseFontSize * 0.92f, new Vector2(textLeft, hintY), hovered ? accentColor : mutedColor, openHint);

        ImGui.PopID();
    }
}
