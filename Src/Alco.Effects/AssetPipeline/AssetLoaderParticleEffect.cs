using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Alco.Graphics;
using Alco.IO;
using Alco.Rendering;

namespace Alco.Effects;

/// <summary>
/// Loads particle effect asset files (<c>.afx</c>) directly into <see cref="ParticleEffect"/>s.
/// Image, material, and optional behavior-module references validate at load time.
/// </summary>
public class AssetLoaderParticleEffect : BaseAssetLoader<ParticleEffect>
{
    private readonly JsonSerializerOptions _options;
    private readonly ShaderSystem? _shaderSystem;

    /// <summary>Creates the loader without eager shader-module validation.</summary>
    public AssetLoaderParticleEffect(AssetSystem assetSystem, IJsonTypeInfoResolver? typeInfoResolver = null)
        : this(assetSystem, shaderSystem: null, shaderModules: null, typeInfoResolver)
    {
    }

    /// <summary>Creates the loader with serializer options from <see cref="CreateJsonOptions"/> and optional behavior validation.</summary>
    public AssetLoaderParticleEffect(AssetSystem assetSystem, ShaderSystem? shaderSystem, IJsonTypeInfoResolver? typeInfoResolver = null)
        : this(assetSystem, shaderSystem, shaderModules: null, typeInfoResolver)
    {
    }

    /// <summary>Creates the loader with shader module catalog resolution and optional behavior validation.</summary>
    public AssetLoaderParticleEffect(
        AssetSystem assetSystem,
        ShaderSystem? shaderSystem,
        ShaderModuleCatalog? shaderModules,
        IJsonTypeInfoResolver? typeInfoResolver = null)
    {
        ArgumentNullException.ThrowIfNull(assetSystem);
        _shaderSystem = shaderSystem;
        _options = CreateJsonOptions(assetSystem, shaderModules, typeInfoResolver);
    }

    /// <inheritdoc />
    public override string Name => "ParticleEffect(.afx)";

    /// <inheritdoc />
    public override IReadOnlyList<string> FileExtensions => [ParticleAssetPipeline.EffectExtension];

    /// <inheritdoc />
    public override bool CanHandleType(Type type) => type.IsAssignableTo(typeof(ParticleEffect));

    /// <summary>
    /// Creates the serializer options particle effect files parse with: camelCase, comments and trailing commas,
    /// disallowed unmapped members, and polymorphic dispatch over <see cref="ParticleEffect"/>.
    /// </summary>
    public static JsonSerializerOptions CreateJsonOptions(AssetSystem assetSystem, IJsonTypeInfoResolver? typeInfoResolver = null)
        => CreateJsonOptions(assetSystem, shaderModules: null, typeInfoResolver);

    /// <summary>
    /// Creates the serializer options particle effect files parse with: camelCase, comments and trailing commas,
    /// disallowed unmapped members, shader module resolution, and polymorphic dispatch over <see cref="ParticleEffect"/>.
    /// </summary>
    public static JsonSerializerOptions CreateJsonOptions(
        AssetSystem assetSystem,
        ShaderModuleCatalog? shaderModules,
        IJsonTypeInfoResolver? typeInfoResolver = null)
    {
        ArgumentNullException.ThrowIfNull(assetSystem);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            TypeInfoResolver = new PolymorphicJsonTypeResolver([typeof(ParticleEffect)], typeInfoResolver),
        };
        options.Converters.Add(new JsonConverterMaterialVector3());
        options.Converters.Add(new JsonConverterMaterialVector4());
        options.Converters.Add(new JsonConverterParticleVector2());
        options.Converters.Add(new JsonConverterParticleRange());
        options.Converters.Add(new JsonConverterParticleColor());
        options.Converters.Add(new JsonConverterShaderModule(shaderModules));
        options.Converters.Add(new JsonConverterImage(assetSystem));
        options.Converters.Add(new JsonConverterMaterialAsset(assetSystem));
        options.Converters.Add(new JsonConverterBlendState());
        options.Converters.Add(new JsonConverterDepthStencilState());
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly();
        return options;
    }

    /// <inheritdoc />
    public override object CreateAsset(in AssetLoadContext context)
    {
        ParticleEffect asset;
        try
        {
            ReadOnlySpan<byte> data = context.GetData();
            if (data.StartsWith([(byte)0xEF, (byte)0xBB, (byte)0xBF]))
                data = data[3..];
            asset = JsonSerializer.Deserialize<ParticleEffect>(data, _options)
                ?? throw new InvalidDataException("The file is empty.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            throw new InvalidDataException(
                $"Particle effect asset '{context.Filename}' is invalid: {exception.Message}", exception);
        }

        AssetJson.ValidateVersion(asset.Version, ParticleEffect.FormatVersion, "Particle effect asset", context.Filename);

        if (!context.AssetType.IsInstanceOfType(asset))
        {
            throw new InvalidDataException(
                $"Particle effect asset '{context.Filename}' is a {asset.GetType().Name} and cannot be loaded as {context.AssetType.Name}.");
        }

        int groupCount = asset switch
        {
            ParticleEffect2D e2 => e2.Groups.Count,
            ParticleEffect3D e3 => e3.Groups.Count,
            _ => 0,
        };
        if (groupCount == 0)
        {
            throw new InvalidDataException(
                $"Particle effect asset '{context.Filename}' has no groups.");
        }

        if (_shaderSystem != null)
            ValidateBehaviors(asset, context.Filename, _shaderSystem);

        asset.Name = string.IsNullOrWhiteSpace(asset.Name)
            ? Path.GetFileNameWithoutExtension(context.Filename)
            : asset.Name.Trim();
        return asset;
    }

    private static void ValidateBehaviors(ParticleEffect effect, string filename, ShaderSystem shaders)
    {
        IEnumerable<ParticleGroup> groups = effect switch
        {
            ParticleEffect2D e2 => e2.Groups,
            ParticleEffect3D e3 => e3.Groups,
            _ => [],
        };

        foreach (ParticleGroup group in groups)
        {
            if (group.Behavior == null)
                continue;
            try
            {
                shaders.Compiler.RegisterModule(AlcoEffectsShaders.ParticleCore2D);
                shaders.Compiler.RegisterModule(AlcoEffectsShaders.ParticleCore3D);
                shaders.Compiler.LoadModule(group.Behavior);
            }
            catch (Exception exception)
            {
                throw new InvalidDataException(
                    $"Particle effect asset '{filename}' references unknown behavior module '{group.Behavior.Name}': {exception.Message}",
                    exception);
            }
        }
    }
}
