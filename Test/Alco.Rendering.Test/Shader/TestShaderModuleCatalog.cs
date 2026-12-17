using System.Text.Json;
using Alco.Graphics;
using Alco.IO;
using NUnit.Framework;

namespace Alco.Rendering.Test;

/// <summary>
/// Unit tests for <see cref="ShaderModuleCatalog"/>, <see cref="AssetLoaderShaderModule"/>,
/// and <see cref="JsonConverterShaderModule"/>.
/// </summary>
[TestFixture]
public sealed class TestShaderModuleCatalog
{
    private sealed class AssetHost : IAssetSystemHost, IDisposable
    {
        public event Action? OnDispose;
        public void PostToMainThread(Action action) => action();
        public void LogInfo(ReadOnlySpan<char> message) { }
        public void LogWarning(ReadOnlySpan<char> message) { }
        public void LogError(ReadOnlySpan<char> message) { }
        public void LogSuccess(ReadOnlySpan<char> message) { }
        public void Dispose() => OnDispose?.Invoke();
    }

    /// <summary>Verifies catalog resolves built-ins and assets, with project assets shadowing built-ins of the same name.</summary>
    [Test]
    public void Catalog_ResolvesBuiltInsAndAssets_WithProjectShadowingBuiltIn()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"alco_shader_catalog_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "Shaders", "Surfaces"));
        try
        {
            const string customSource = "module Custom_Effect;";
            const string overrideSource = "module SpriteSceneSurfaceStandard; // project override";
            File.WriteAllText(Path.Combine(tempDir, "Shaders", "Surfaces", "Custom_Effect.slang"), customSource);
            File.WriteAllText(Path.Combine(tempDir, "Shaders", "Surfaces", "SpriteSceneSurfaceStandard.slang"), overrideSource);

            using AssetHost host = new();
            AssetSystem assets = new(host);
            assets.RegisterAssetLoader(new AssetLoaderShaderModule(assets));
            ShaderModuleCatalog catalog = new(assets);

            // Before adding file source: built-in resolves, project custom asset does not.
            Assert.That(catalog.TryResolve("Custom_Effect", out _), Is.False);
            Assert.That(catalog.Resolve("SpriteSceneSurfaceStandard"), Is.SameAs(AlcoSprite2DShaders.SpriteSceneSurfaceStandard));

            // Adding file source bumps AssetSystem.Version and refreshes catalog lazily.
            assets.AddFileSource(new DirectoryFileSource(tempDir));

            ShaderModule custom = catalog.Resolve("Custom_Effect");
            ShaderModule customByPath = catalog.Resolve("Shaders/Surfaces/Custom_Effect.slang");
            ShaderModule customByHyphen = catalog.Resolve("Custom-Effect");
            ShaderModule shadowed = catalog.Resolve("SpriteSceneSurfaceStandard");
            ShaderModule builtIn = catalog.Resolve("Sprite2DDefault");

            Assert.Multiple(() =>
            {
                Assert.That(custom.Name, Is.EqualTo("Custom_Effect"));
                Assert.That(custom.SourceKind, Is.EqualTo(ShaderModuleSourceKind.Asset));
                Assert.That(customByPath, Is.SameAs(custom));
                Assert.That(customByHyphen, Is.SameAs(custom));
                Assert.That(custom.TryGetSourceText(out string readCustom) && readCustom == customSource, Is.True);

                Assert.That(shadowed.SourceKind, Is.EqualTo(ShaderModuleSourceKind.Asset));
                Assert.That(shadowed, Is.Not.SameAs(AlcoSprite2DShaders.SpriteSceneSurfaceStandard));
                Assert.That(shadowed.TryGetSourceText(out string readShadow) && readShadow == overrideSource, Is.True);

                Assert.That(builtIn, Is.SameAs(AlcoSprite2DShaders.Sprite2DDefault));
                Assert.That(builtIn.SourceKind, Is.EqualTo(ShaderModuleSourceKind.Embedded));

                IReadOnlyList<ShaderModule> all = catalog.AllModules;
                Assert.That(all.Count(m => m.Name == "SpriteSceneSurfaceStandard"), Is.EqualTo(1));
                Assert.That(all.Single(m => m.Name == "SpriteSceneSurfaceStandard").SourceKind, Is.EqualTo(ShaderModuleSourceKind.Asset));
                Assert.That(all.Any(m => m.Name == "Custom_Effect"), Is.True);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>Verifies <see cref="AssetLoaderShaderModule"/> loads <c>.slang</c> assets lazily without triggering compilation.</summary>
    [Test]
    public void AssetLoaderShaderModule_LoadsWithoutCompiling()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"alco_shader_loader_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "Shaders"));
        try
        {
            const string uncompilable = "this is intentionally not valid shader code @@@";
            File.WriteAllText(Path.Combine(tempDir, "Shaders", "LazyUncompiled.slang"), uncompilable);

            using AssetHost host = new();
            AssetSystem assets = new(host);
            assets.RegisterAssetLoader(new AssetLoaderShaderModule(assets));
            assets.AddFileSource(new DirectoryFileSource(tempDir));

            ShaderModule loaded = assets.Load<ShaderModule>("Shaders/LazyUncompiled.slang");
            Assert.Multiple(() =>
            {
                Assert.That(loaded.Name, Is.EqualTo("LazyUncompiled"));
                Assert.That(loaded.SourceKind, Is.EqualTo(ShaderModuleSourceKind.Asset));
                Assert.That(loaded.TryGetSourceText(out string text) && text == uncompilable, Is.True);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>Verifies <see cref="JsonConverterShaderModule"/> round-trips names, validates against catalog, and falls back without catalog.</summary>
    [Test]
    public void JsonConverterShaderModule_ValidatesWithCatalogAndFallsBackWithoutCatalog()
    {
        using AssetHost host = new();
        AssetSystem assets = new(host);
        ShaderModuleCatalog catalog = new(assets);

        JsonSerializerOptions strictOptions = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonConverterShaderModule(catalog) },
        };
        JsonSerializerOptions relaxedOptions = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonConverterShaderModule() },
        };

        ShaderModule? resolved = JsonSerializer.Deserialize<ShaderModule>("\"Sprite2DDefault\"", strictOptions);
        Assert.That(resolved, Is.SameAs(AlcoSprite2DShaders.Sprite2DDefault));
        Assert.That(JsonSerializer.Serialize(resolved, strictOptions), Is.EqualTo("\"Sprite2DDefault\""));

        Assert.That(JsonSerializer.Deserialize<ShaderModule>("\"   \"", strictOptions), Is.Null);
        Assert.That(JsonSerializer.Deserialize<ShaderModule>("null", strictOptions), Is.Null);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ShaderModule>("\"UnknownMissingModule\"", strictOptions));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ShaderModule>("123", strictOptions));

        ShaderModule? external = JsonSerializer.Deserialize<ShaderModule>("\"External-Module.slang\"", relaxedOptions);
        Assert.That(external, Is.Not.Null);
        Assert.That(external!.Name, Is.EqualTo("External_Module"));
        Assert.That(external.SourceKind, Is.EqualTo(ShaderModuleSourceKind.External));
        Assert.That(JsonSerializer.Serialize(external, relaxedOptions), Is.EqualTo("\"External_Module\""));
    }
}
