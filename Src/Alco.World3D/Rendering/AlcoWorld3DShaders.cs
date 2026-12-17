using System.Collections.Frozen;
using System.Reflection;
using Alco.Graphics;
using Alco.Rendering;

namespace Alco.World3D;

/// <summary>Built-in embedded shader modules for <c>Alco.World3D</c> deferred, forward, shadow, GI, and volumetric passes.</summary>
public static class AlcoWorld3DShaders
{
    private static readonly FrozenDictionary<string, ShaderModule> ModulesByName = DiscoverEmbeddedModules();

    /// <summary>Surface interface contract module imported by custom World3D surfaces.</summary>
    public static ShaderModule SurfaceContract { get; } = Get("World3DSurface");

    /// <summary>Default PBR surface module used when a material does not specify a custom surface.</summary>
    public static ShaderModule PbrStandard { get; } = Get("World3DPbrStandard");

    /// <summary>Core scene data layout module shared across World3D passes.</summary>
    public static ShaderModule SceneData { get; } = Get("World3DSceneData");

    /// <summary>Deferred G-Buffer pass template module.</summary>
    public static ShaderModule GBufferTemplate { get; } = Get("World3DGBuffer");

    /// <summary>Shadow depth pass template module.</summary>
    public static ShaderModule ShadowDepthTemplate { get; } = Get("World3DShadowDepth");

    /// <summary>Reflective shadow map pass template module.</summary>
    public static ShaderModule RsmTemplate { get; } = Get("World3DRsm");

    /// <summary>Base forward transparency pass template module.</summary>
    public static ShaderModule ForwardTemplate { get; } = Get("World3DForward");

    /// <summary>Ray-traced forward transparency pass template module.</summary>
    public static ShaderModule ForwardTracerTemplate { get; } = Get("World3DForwardTracer");

    /// <summary>Voxel GI voxelization compute pass template module.</summary>
    public static ShaderModule VoxelVoxelizeTemplate { get; } = Get("World3DVoxelVoxelize");

    /// <summary>All built-in embedded World3D shader modules.</summary>
    public static IReadOnlyList<ShaderModule> BuiltInModules { get; } = BuildSortedList(ModulesByName);

    /// <summary>Gets a built-in embedded World3D shader module by canonical name.</summary>
    /// <param name="moduleName">The embedded module name without extension.</param>
    /// <returns>The cached <see cref="ShaderModule"/> instance.</returns>
    public static ShaderModule Get(string moduleName)
    {
        string normalized = ShaderModule.NormalizeName(moduleName);
        if (ModulesByName.TryGetValue(normalized, out ShaderModule? module))
            return module;
        throw new FileNotFoundException($"Embedded World3D shader module '{moduleName}' was not found.");
    }

    /// <summary>Registers all embedded World3D modules and shared motion-vector utilities lazily with <paramref name="compiler"/>.</summary>
    /// <param name="compiler">The shader compiler receiving module descriptors.</param>
    public static void RegisterAll(ShaderCompiler compiler)
    {
        ArgumentNullException.ThrowIfNull(compiler);
        compiler.RegisterModule(MotionVectorUtility.ShaderModule);
        IReadOnlyList<ShaderModule> modules = BuiltInModules;
        for (int i = 0; i < modules.Count; i++)
            compiler.RegisterModule(modules[i]);
    }

    private static FrozenDictionary<string, ShaderModule> DiscoverEmbeddedModules()
    {
        Assembly assembly = typeof(AlcoWorld3DShaders).Assembly;
        Dictionary<string, ShaderModule> map = new(StringComparer.Ordinal);
        foreach (string resource in assembly.GetManifestResourceNames())
        {
            if (!resource.EndsWith(".slang", StringComparison.OrdinalIgnoreCase))
                continue;
            ShaderModule module = ShaderModule.FromEmbedded(assembly, resource);
            map[module.Name] = module;
        }
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static ShaderModule[] BuildSortedList(FrozenDictionary<string, ShaderModule> map)
    {
        ShaderModule[] list = [.. map.Values];
        Array.Sort(list, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        return list;
    }
}
