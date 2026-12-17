using System.Text.Json.Serialization.Metadata;
using Alco.Graphics;
using Alco.IO;
using Alco.Rendering;

namespace Alco.Effects;

/// <summary>
/// The asset-pipeline entry point of Alco.Effects, which registers the particle
/// effect (<c>.afx</c>) asset loader with an asset system.
/// </summary>
public static class ParticleAssetPipeline
{
    /// <summary>The file extension of particle effect assets.</summary>
    public const string EffectExtension = ".afx";

    /// <summary>The compute pass module resetting per-batch draw args.</summary>
    public static ShaderModule ResetArgsModule => AlcoEffectsShaders.ParticleResetArgs;

    /// <summary>The built-in 2D particle render pass template module.</summary>
    public static ShaderModule RenderModule2D => AlcoEffectsShaders.ParticleRender2D;

    /// <summary>The built-in 3D particle render pass template module.</summary>
    public static ShaderModule RenderModule3D => AlcoEffectsShaders.ParticleRender3D;

    /// <summary>The built-in 2D emit pass template module.</summary>
    public static ShaderModule EmitModule2D => AlcoEffectsShaders.ParticleEmit2D;

    /// <summary>The built-in 3D emit pass template module.</summary>
    public static ShaderModule EmitModule3D => AlcoEffectsShaders.ParticleEmit3D;

    /// <summary>The built-in 2D simulate pass template module.</summary>
    public static ShaderModule SimulateModule2D => AlcoEffectsShaders.ParticleSimulate2D;

    /// <summary>The built-in 3D simulate pass template module.</summary>
    public static ShaderModule SimulateModule3D => AlcoEffectsShaders.ParticleSimulate3D;

    /// <summary>The built-in 2D init pass module (slice-recycle kills).</summary>
    public static ShaderModule InitModule2D => AlcoEffectsShaders.ParticleInit2D;

    /// <summary>The built-in 3D init pass module (slice-recycle kills).</summary>
    public static ShaderModule InitModule3D => AlcoEffectsShaders.ParticleInit3D;

    /// <summary>The default particle surface module (sprite texture × color).</summary>
    public static ShaderModule DefaultSurface => AlcoEffectsShaders.ParticleSurfaceDefault;

    /// <summary>The default 2D simulation behavior module.</summary>
    public static ShaderModule DefaultBehavior2D => AlcoEffectsShaders.DefaultBehavior2D;

    /// <summary>The default 3D simulation behavior module.</summary>
    public static ShaderModule DefaultBehavior3D => AlcoEffectsShaders.DefaultBehavior3D;

    /// <summary>Registers the particle effect asset loader with <paramref name="assetSystem"/>.</summary>
    /// <param name="assetSystem">The asset system to register the loader with.</param>
    /// <param name="shaderSystem">Optional shader system used to validate behavior modules at load time.</param>
    /// <param name="typeInfoResolver">Optional JSON type-info resolver for asset metadata.</param>
    /// <param name="shaderModules">Optional shader module catalog to register built-in effects modules into.</param>
    public static void RegisterLoaders(
        AssetSystem assetSystem,
        ShaderSystem? shaderSystem = null,
        IJsonTypeInfoResolver? typeInfoResolver = null,
        ShaderModuleCatalog? shaderModules = null)
    {
        ArgumentNullException.ThrowIfNull(assetSystem);
        shaderModules?.RegisterBuiltIns(AlcoEffectsShaders.BuiltInModules);
        assetSystem.RegisterAssetLoader(new AssetLoaderParticleEffect(assetSystem, shaderSystem, shaderModules, typeInfoResolver));
    }
}
