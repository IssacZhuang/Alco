// Shader system owning a long-lived compiler and interned multi-variant shaders keyed by ShaderModule.

namespace Alco.Graphics;

/// <summary>Owns a long-lived <see cref="ShaderCompiler"/> and caches interned <see cref="Shader"/> handles for lazy specialization and composition.</summary>
public sealed class ShaderSystem : IDisposable
{
    private readonly RenderingSystem _system;
    private readonly ShaderCompiler _compiler;
    private readonly Lock _lock = new();
    private readonly Dictionary<ShaderKey, Shader> _shaders = new();
    private bool _disposed;

    /// <summary>Creates a shader system targeting <paramref name="system"/>'s device with optional compiler configuration.</summary>
    /// <param name="system">The rendering system owning the GPU device.</param>
    /// <param name="options">Optional compiler search paths, defines, virtual file resolver, and cache settings.</param>
    internal ShaderSystem(RenderingSystem system, ShaderCompilerOptions? options = null)
    {
        _system = system ?? throw new ArgumentNullException(nameof(system));
        _compiler = new ShaderCompiler(system.Device, options);
    }

    /// <summary>The underlying shader compiler owned by this system.</summary>
    public ShaderCompiler Compiler
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _compiler;
        }
    }

    /// <summary>Gets or creates the interned multi-variant shader for <paramref name="module"/>, inferring its kind when <paramref name="kind"/> is null.</summary>
    /// <param name="module">The shader module to compile.</param>
    /// <param name="kind">Optional explicit pipeline kind; null infers Graphics, Compute, or Mesh automatically.</param>
    /// <param name="name">Optional diagnostic name; defaults to <see cref="ShaderModule.Name"/>.</param>
    /// <returns>The cached <see cref="Shader"/> handle owned by this system.</returns>
    public Shader GetShader(ShaderModule module, ShaderKind? kind = null, string name = "")
    {
        ArgumentNullException.ThrowIfNull(module);
        ShaderKey key = new(module, Surface: null, kind);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shaders.TryGetValue(key, out Shader? existing))
                return existing;
            Shader created = new(_system, _compiler, module, kind, name);
            _shaders.Add(key, created);
            return created;
        }
    }

    /// <summary>Gets or creates the interned composed shader pairing <paramref name="template"/> with <paramref name="surface"/>.</summary>
    /// <param name="template">The pass template module declaring generic entry points.</param>
    /// <param name="surface">The companion module exporting a single struct implementing the template's contract.</param>
    /// <param name="kind">Optional explicit pipeline kind; null infers automatically from the template.</param>
    /// <param name="name">Optional diagnostic name; defaults to <c>template+surface</c>.</param>
    /// <returns>The cached composed <see cref="Shader"/> handle owned by this system.</returns>
    public Shader Compose(ShaderModule template, ShaderModule surface, ShaderKind? kind = null, string name = "")
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(surface);
        ShaderKey key = new(template, surface, kind);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shaders.TryGetValue(key, out Shader? existing))
                return existing;
            Shader created = Shader.Compose(_system, _compiler, template, surface, kind, name);
            _shaders.Add(key, created);
            return created;
        }
    }

    /// <summary>Destroys all interned shaders and disposes the owned compiler.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (Shader shader in _shaders.Values)
            {
                if (!shader.IsDisposed)
                    shader.DestroyImmediate();
            }
            _shaders.Clear();
        }
        _compiler.Dispose();
    }

    private readonly record struct ShaderKey(ShaderModule Module, ShaderModule? Surface, ShaderKind? Kind);
}
