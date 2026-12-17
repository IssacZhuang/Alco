using Alco.Graphics;
using Alco.IO;
using Alco.Rendering;

namespace Alco.Engine;

/// <summary>
/// Provides the engine's built-in shaders, fonts, and textures.
/// </summary>
public partial class BuiltInAssets
{
    private readonly AssetSystem _assets;
    private readonly ShaderSystem _shaderSystem;
    private readonly ShaderModuleCatalog? _shaderModules;

    /// <summary>Initializes a new instance of <see cref="BuiltInAssets"/>.</summary>
    /// <param name="assets">Asset system used to load built-in assets.</param>
    /// <param name="shaderSystem">Shader system used to obtain built-in shaders.</param>
    /// <param name="shaderModules">Optional shader module catalog used to resolve built-in shader modules.</param>
    public BuiltInAssets(AssetSystem assets, ShaderSystem shaderSystem, ShaderModuleCatalog? shaderModules = null)
    {
        _assets = assets;
        _shaderSystem = shaderSystem;
        _shaderModules = shaderModules;
    }

    private Shader GetShader(string moduleName)
    {
        ShaderModule module = _shaderModules != null && _shaderModules.TryResolve(moduleName, out ShaderModule? resolved)
            ? resolved
            : ShaderModule.FromExternal(moduleName);
        return _shaderSystem.GetShader(module);
    }

    private Font GetFont(string path)
    {
        return _assets.Load<Font>(path);
    }

    // the rest parts is auto generated 
}
