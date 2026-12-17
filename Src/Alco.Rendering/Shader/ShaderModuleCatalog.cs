using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Alco.Graphics;
using Alco.IO;

namespace Alco.Rendering;

/// <summary>
/// Central, version-aware catalog resolving <see cref="ShaderModule"/> instances across
/// <see cref="AssetSystem"/> <c>.slang</c> assets and registered built-in embedded modules.
/// Project assets shadow built-in modules of the same name.
/// </summary>
public sealed class ShaderModuleCatalog
{
    private readonly AssetSystem _assetSystem;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ShaderModule> _builtInByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ShaderModule> _builtInByDashed = new(StringComparer.OrdinalIgnoreCase);
    private int _builtInVersion;
    private CatalogSnapshot? _snapshot;

    /// <summary>Creates a shader module catalog backed by <paramref name="assetSystem"/>.</summary>
    /// <param name="assetSystem">The asset system providing project and mod shader files.</param>
    /// <param name="builtInModules">Optional initial built-in shader modules.</param>
    public ShaderModuleCatalog(AssetSystem assetSystem, IEnumerable<ShaderModule>? builtInModules = null)
    {
        _assetSystem = assetSystem ?? throw new ArgumentNullException(nameof(assetSystem));
        RegisterBuiltIns(AlcoSprite2DShaders.BuiltInModules);
        RegisterBuiltIns(AlcoMesh3DShaders.BuiltInModules);
        RegisterBuiltIn(MotionVectorUtility.ShaderModule);
        RegisterBuiltIn(SvgRenderer.ShaderModule);
        if (builtInModules != null)
            RegisterBuiltIns(builtInModules);
    }

    /// <summary>Registers a built-in embedded <see cref="ShaderModule"/> and its declared imports as fallback entries.</summary>
    /// <param name="module">The built-in module to register.</param>
    public void RegisterBuiltIn(ShaderModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        lock (_lock)
        {
            if (RegisterBuiltInLocked(module))
                _builtInVersion++;
        }
    }

    /// <summary>Registers a collection of built-in <see cref="ShaderModule"/> instances and their declared imports.</summary>
    /// <param name="modules">The built-in modules to register.</param>
    public void RegisterBuiltIns(IEnumerable<ShaderModule> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        lock (_lock)
        {
            bool changed = false;
            foreach (ShaderModule module in modules)
            {
                if (module != null && RegisterBuiltInLocked(module))
                    changed = true;
            }
            if (changed)
                _builtInVersion++;
        }
    }

    /// <summary>Returns all currently discoverable shader modules (project assets plus non-shadowed built-ins).</summary>
    public IReadOnlyList<ShaderModule> AllModules => GetSnapshot().GetAllModules(this);

    /// <summary>Resolves a module name or asset path to a <see cref="ShaderModule"/>, throwing when absent.</summary>
    /// <param name="nameOrPath">A canonical module name, hyphenated name, or asset path.</param>
    /// <returns>The resolved <see cref="ShaderModule"/>.</returns>
    public ShaderModule Resolve(string nameOrPath)
    {
        if (TryResolve(nameOrPath, out ShaderModule? module))
            return module;
        throw new FileNotFoundException($"Shader module '{nameOrPath}' could not be resolved.");
    }

    /// <summary>Attempts to resolve a module name or asset path to a <see cref="ShaderModule"/>.</summary>
    /// <param name="nameOrPath">A canonical module name, hyphenated name, or asset path.</param>
    /// <param name="module">Receives the resolved module on success; otherwise null.</param>
    /// <returns><see langword="true"/> when a matching project asset or built-in module exists.</returns>
    public bool TryResolve(string? nameOrPath, [NotNullWhen(true)] out ShaderModule? module)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath))
        {
            module = null;
            return false;
        }

        string key = NormalizeKey(nameOrPath.Trim());
        string keyWithExt = key.EndsWith(FileExt.ShaderSlang, StringComparison.OrdinalIgnoreCase)
            ? key
            : key + FileExt.ShaderSlang;

        CatalogSnapshot snapshot = GetSnapshot();

        // 1) Project / mod assets take priority over built-ins.
        string? assetPath = FindIndexedPath(snapshot.ExactAssets, snapshot.DashedAssets, keyWithExt);
        if (assetPath != null)
        {
            module = LoadOrCreateAssetModule(snapshot, assetPath);
            return true;
        }

        // 2) Fallback to registered built-in modules.
        string stem = ShaderModule.NormalizeName(Path.GetFileNameWithoutExtension(keyWithExt));
        if (snapshot.BuiltInByName.TryGetValue(stem, out ShaderModule? builtIn))
        {
            module = builtIn;
            return true;
        }

        module = null;
        return false;
    }

    /// <summary>Creates a compiler file resolver and path probe backed by this catalog's unified index.</summary>
    /// <returns>The file resolver and existence probe delegates for <see cref="ShaderCompilerOptions"/>.</returns>
    public (ShaderFileResolver FileResolver, ShaderPathExists PathExists) CreateCompilerFileResolver()
    {
        string? ResolveSource(string path)
        {
            string key = NormalizeKey(path);
            CatalogSnapshot snapshot = GetSnapshot();

            string? assetPath = FindIndexedPath(snapshot.ExactAssets, snapshot.DashedAssets, key);
            if (assetPath != null && TryReadAssetText(assetPath, out string? assetText))
                return assetText;

            if (TryReadAssetText(key, out string? directText))
                return directText;

            if (FindBuiltInByProbe(snapshot.BuiltInByDashed, key) is { } builtIn &&
                builtIn.TryGetSourceText(out string builtInText))
            {
                return builtInText;
            }

            return null;
        }

        bool PathExists(string path)
        {
            string key = NormalizeKey(path);
            CatalogSnapshot snapshot = GetSnapshot();
            if (FindIndexedPath(snapshot.ExactAssets, snapshot.DashedAssets, key) != null)
                return true;
            return FindBuiltInByProbe(snapshot.BuiltInByDashed, key) != null;
        }

        return (ResolveSource, PathExists);
    }

    internal static byte[]? ReadAssetBytes(AssetSystem assets, string assetPath)
    {
        if (!assets.TryGetStream(assetPath, out Stream? stream) || stream == null)
            return null;
        using (stream)
        using (MemoryStream ms = new())
        {
            stream.CopyTo(ms);
            return ms.ToArray();
        }
    }

    private bool RegisterBuiltInLocked(ShaderModule module)
    {
        bool changed = false;
        for (int i = 0; i < module.Imports.Count; i++)
        {
            if (RegisterBuiltInLocked(module.Imports[i]))
                changed = true;
        }

        string dashedKey = module.Name.Replace('_', '-') + FileExt.ShaderSlang;
        if (!_builtInByName.TryGetValue(module.Name, out ShaderModule? existing) || !ReferenceEquals(existing, module))
        {
            _builtInByName[module.Name] = module;
            _builtInByDashed[dashedKey] = module;
            changed = true;
        }

        return changed;
    }

    private ShaderModule LoadOrCreateAssetModule(CatalogSnapshot snapshot, string assetPath)
    {
        if (_assetSystem.TryLoad<ShaderModule>(assetPath, out ShaderModule? loaded) && loaded != null)
            return loaded;

        return snapshot.AssetModules.GetOrAdd(assetPath, static (path, assets) =>
        {
            string name = ShaderModule.NormalizeName(Path.GetFileNameWithoutExtension(path));
            return ShaderModule.FromProvider(name, path, () => ReadAssetBytes(assets, path), ShaderModuleSourceKind.Asset);
        }, _assetSystem);
    }

    private bool TryReadAssetText(string assetPath, [NotNullWhen(true)] out string? text)
    {
        if (!_assetSystem.TryGetStream(assetPath, out Stream? stream) || stream == null)
        {
            text = null;
            return false;
        }

        using (stream)
        using (StreamReader reader = new(stream, Encoding.UTF8))
        {
            text = reader.ReadToEnd();
            return true;
        }
    }

    private CatalogSnapshot GetSnapshot()
    {
        int assetVersion = _assetSystem.Version;
        int builtInVersion = Volatile.Read(ref _builtInVersion);
        CatalogSnapshot? current = Volatile.Read(ref _snapshot);
        if (current != null && current.AssetVersion == assetVersion && current.BuiltInVersion == builtInVersion)
            return current;

        lock (_lock)
        {
            assetVersion = _assetSystem.Version;
            builtInVersion = _builtInVersion;
            current = _snapshot;
            if (current != null && current.AssetVersion == assetVersion && current.BuiltInVersion == builtInVersion)
                return current;

            CatalogSnapshot rebuilt = BuildSnapshotLocked(assetVersion, builtInVersion);
            Volatile.Write(ref _snapshot, rebuilt);
            return rebuilt;
        }
    }

    private CatalogSnapshot BuildSnapshotLocked(int assetVersion, int builtInVersion)
    {
        Dictionary<string, string> exactAssets = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> dashedAssets = new(StringComparer.OrdinalIgnoreCase);

        foreach (string asset in _assetSystem.AllAssetNames)
        {
            string normalized = ShaderModuleResolver.NormalizePath(asset);
            exactAssets[normalized] = asset;
            if (!asset.EndsWith(FileExt.ShaderSlang, StringComparison.OrdinalIgnoreCase))
                continue;

            string dashedFile = Path.GetFileName(asset).Replace('_', '-');
            dashedAssets[dashedFile] = asset;
        }

        Dictionary<string, ShaderModule> builtInByName = new(_builtInByName, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ShaderModule> builtInByDashed = new(_builtInByDashed, StringComparer.OrdinalIgnoreCase);
        return new CatalogSnapshot(assetVersion, builtInVersion, exactAssets, dashedAssets, builtInByName, builtInByDashed);
    }

    private static string NormalizeKey(string path)
    {
        string key = ShaderModuleResolver.NormalizePath(path);
        if (key.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
            key = key["assets/".Length..];
        return key;
    }

    private static string? FindIndexedPath(
        Dictionary<string, string> exactAssets,
        Dictionary<string, string> dashedAssets,
        string key)
    {
        if (exactAssets.TryGetValue(key, out string? exact))
            return exact;

        if (!key.EndsWith(FileExt.ShaderSlang, StringComparison.OrdinalIgnoreCase))
            return null;

        string dashed = key.Replace('/', '-').Replace('_', '-');
        if (dashedAssets.TryGetValue(dashed, out string? direct))
            return direct;

        for (int i = 0; i < dashed.Length - 1; i++)
        {
            if (dashed[i] != '-')
                continue;
            string candidate = dashed[(i + 1)..];
            if (dashedAssets.TryGetValue(candidate, out string? suffix))
                return suffix;
        }

        return null;
    }

    private static ShaderModule? FindBuiltInByProbe(Dictionary<string, ShaderModule> builtInByDashed, string key)
    {
        if (!key.EndsWith(FileExt.ShaderSlang, StringComparison.OrdinalIgnoreCase))
            return null;

        string dashed = key.Replace('/', '-').Replace('_', '-');
        if (builtInByDashed.TryGetValue(dashed, out ShaderModule? direct))
            return direct;

        for (int i = 0; i < dashed.Length - 1; i++)
        {
            if (dashed[i] != '-')
                continue;
            string candidate = dashed[(i + 1)..];
            if (builtInByDashed.TryGetValue(candidate, out ShaderModule? suffix))
                return suffix;
        }

        return null;
    }

    private sealed class CatalogSnapshot(
        int assetVersion,
        int builtInVersion,
        Dictionary<string, string> exactAssets,
        Dictionary<string, string> dashedAssets,
        Dictionary<string, ShaderModule> builtInByName,
        Dictionary<string, ShaderModule> builtInByDashed)
    {
        private ShaderModule[]? _allModules;

        public int AssetVersion { get; } = assetVersion;
        public int BuiltInVersion { get; } = builtInVersion;
        public Dictionary<string, string> ExactAssets { get; } = exactAssets;
        public Dictionary<string, string> DashedAssets { get; } = dashedAssets;
        public Dictionary<string, ShaderModule> BuiltInByName { get; } = builtInByName;
        public Dictionary<string, ShaderModule> BuiltInByDashed { get; } = builtInByDashed;
        public ConcurrentDictionary<string, ShaderModule> AssetModules { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ShaderModule[] GetAllModules(ShaderModuleCatalog owner)
        {
            ShaderModule[]? cached = Volatile.Read(ref _allModules);
            if (cached != null)
                return cached;

            Dictionary<string, ShaderModule> byName = new(StringComparer.OrdinalIgnoreCase);
            foreach (ShaderModule builtIn in BuiltInByName.Values)
                byName[builtIn.Name] = builtIn;
            foreach (string assetPath in DashedAssets.Values)
            {
                ShaderModule assetModule = owner.LoadOrCreateAssetModule(this, assetPath);
                byName[assetModule.Name] = assetModule;
            }

            ShaderModule[] sorted = [.. byName.Values];
            Array.Sort(sorted, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            Volatile.Write(ref _allModules, sorted);
            return sorted;
        }
    }
}
