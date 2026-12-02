using System.Diagnostics.CodeAnalysis;

namespace Alco.Editor.Extensibility;

/// <summary>
/// A top-level editor workspace mode shown as a card on the editor home screen and switchable
/// via the shell menu bar (e.g. Asset Editor, Weapon Attachment Editor, Weapon Stat Editor).
/// </summary>
public interface IEditorMode
{
    /// <summary>Stable unique mode identifier used for switching, CLI selection, and ImGui IDs.</summary>
    string Id { get; }

    /// <summary>Display title shown on the home card and mode switcher.</summary>
    string Title { get; }

    /// <summary>Short summary shown on the home card.</summary>
    string Description { get; }

    /// <summary>Optional category badge displayed on the home card.</summary>
    string Category => string.Empty;

    /// <summary>Ascending sort order on the home screen (lower appears first).</summary>
    int Order => 0;

    /// <summary>Whether this mode currently holds unsaved changes.</summary>
    bool HasUnsavedChanges => false;

    /// <summary>Called when the user enters this mode.</summary>
    /// <param name="context">Shared editor context.</param>
    void OnEnter(EditorContext context)
    {
    }

    /// <summary>Called when the user leaves this mode (returning home or switching modes).</summary>
    /// <param name="context">Shared editor context.</param>
    void OnExit(EditorContext context)
    {
    }

    /// <summary>Draws this mode's ImGui workspace below the shell main menu bar.</summary>
    /// <param name="context">Shared editor context.</param>
    /// <param name="delta">Frame delta time in seconds.</param>
    void Draw(EditorContext context, float delta);

    /// <summary>Saves all unsaved changes owned by this mode.</summary>
    /// <param name="error">Failure message when returning false; empty on success.</param>
    /// <returns>True when all unsaved changes were saved cleanly.</returns>
    bool TrySaveAll(out string error)
    {
        error = string.Empty;
        return true;
    }

    /// <summary>Discards any unsaved changes and resets in-memory edits (used on project switch/discard exit).</summary>
    void DiscardUnsavedChanges()
    {
    }

    /// <summary>Optional module-level agent tools exposed through the editor HTTP API.</summary>
    IEnumerable<object> CreateAgentTools() => Array.Empty<object>();
}

/// <summary>
/// Top-level editor workspace modes contributed by <see cref="IEditorModule"/>s.
/// </summary>
public sealed class EditorModeRegistry
{
    private readonly List<IEditorMode> _modes = new();

    /// <summary>Registered modes in registration order.</summary>
    public IReadOnlyList<IEditorMode> Modes => _modes;

    /// <summary>Registers a workspace mode. IDs must be nonempty and unique.</summary>
    /// <param name="mode">Mode instance owned for the editor lifetime.</param>
    public void Register(IEditorMode mode)
    {
        ArgumentNullException.ThrowIfNull(mode);
        ArgumentException.ThrowIfNullOrWhiteSpace(mode.Id);
        if (_modes.Any(existing => string.Equals(existing.Id, mode.Id, StringComparison.Ordinal)))
        {
            throw new ArgumentException($"An editor mode with ID '{mode.Id}' is already registered.", nameof(mode));
        }

        _modes.Add(mode);
    }

    /// <summary>Looks up a registered mode by stable identifier.</summary>
    /// <param name="id">Mode identifier.</param>
    /// <param name="mode">Resolved mode when found; otherwise null.</param>
    /// <returns>True when a matching mode exists.</returns>
    public bool TryGet(string id, [NotNullWhen(true)] out IEditorMode? mode)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            mode = null;
            return false;
        }

        for (int i = 0; i < _modes.Count; i++)
        {
            if (string.Equals(_modes[i].Id, id, StringComparison.Ordinal))
            {
                mode = _modes[i];
                return true;
            }
        }

        mode = null;
        return false;
    }
}
