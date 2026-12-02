namespace Alco.Editor.Extensibility;

/// <summary>
/// Always-on module-level agent tool instances registered into <see cref="EditorApiHost"/>
/// alongside <see cref="EditorBaseTools"/> and document-scoped tools.
/// </summary>
public sealed class AgentToolRegistry
{
    private readonly List<object> _toolInstances = new();

    /// <summary>The registered tool instances, in registration order.</summary>
    public IReadOnlyList<object> ToolInstances => _toolInstances;

    /// <summary>Registers an instance whose <c>[AgentFunction]</c> methods are exposed by the editor API.</summary>
    /// <param name="toolInstance">The tool object instance.</param>
    public void Register(object toolInstance)
    {
        ArgumentNullException.ThrowIfNull(toolInstance);
        _toolInstances.Add(toolInstance);
    }
}
