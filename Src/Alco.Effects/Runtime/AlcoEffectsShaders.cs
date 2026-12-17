using System.Reflection;
using Alco.Graphics;

namespace Alco.Effects;

/// <summary>Built-in embedded <c>Alco.Effects</c> particle and trail shader modules.</summary>
public static class AlcoEffectsShaders
{
    private static readonly Assembly ShaderAssembly = typeof(AlcoEffectsShaders).Assembly;

    /// <summary>2D particle simulation core library module.</summary>
    public static readonly ShaderModule ParticleCore2D =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoParticles_Core2D.slang");

    /// <summary>3D particle simulation core library module.</summary>
    public static readonly ShaderModule ParticleCore3D =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoParticles_Core3D.slang", imports: [ParticleCore2D]);

    /// <summary>Default 2D particle simulation behavior module.</summary>
    public static readonly ShaderModule DefaultBehavior2D =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoParticles_Default2D.slang", imports: [ParticleCore2D]);

    /// <summary>Default 3D particle simulation behavior module.</summary>
    public static readonly ShaderModule DefaultBehavior3D =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoParticles_Default3D.slang", imports: [ParticleCore3D]);

    /// <summary>Particle surface contract library module.</summary>
    public static readonly ShaderModule ParticleSurfaceContract =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoParticles_Surface.slang");

    /// <summary>Default particle surface module (sprite texture × color).</summary>
    public static readonly ShaderModule ParticleSurfaceDefault =
        ShaderModule.FromEmbedded(ShaderAssembly, "ParticleSurfaceDefault.slang", imports: [ParticleSurfaceContract]);

    /// <summary>Compute shader module resetting per-batch particle draw arguments.</summary>
    public static readonly ShaderModule ParticleResetArgs =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuParticleResetArgs.slang", imports: [ParticleCore2D]);

    /// <summary>Compute shader module initializing recycled 2D particle slices.</summary>
    public static readonly ShaderModule ParticleInit2D =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuParticleInit2D.slang", imports: [ParticleCore2D]);

    /// <summary>Compute shader module initializing recycled 3D particle slices.</summary>
    public static readonly ShaderModule ParticleInit3D =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuParticleInit3D.slang", imports: [ParticleCore3D]);

    /// <summary>2D particle emit compute pass template module.</summary>
    public static readonly ShaderModule ParticleEmit2D =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuParticleEmit2D.slang", imports: [ParticleCore2D]);

    /// <summary>3D particle emit compute pass template module.</summary>
    public static readonly ShaderModule ParticleEmit3D =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuParticleEmit3D.slang", imports: [ParticleCore3D]);

    /// <summary>2D particle simulation compute pass template module.</summary>
    public static readonly ShaderModule ParticleSimulate2D =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuParticleSimulate2D.slang", imports: [ParticleCore2D]);

    /// <summary>3D particle simulation compute pass template module.</summary>
    public static readonly ShaderModule ParticleSimulate3D =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuParticleSimulate3D.slang", imports: [ParticleCore3D]);

    /// <summary>Built-in 2D particle render pass template module.</summary>
    public static readonly ShaderModule ParticleRender2D =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuParticle2D.slang", imports: [ParticleCore2D, ParticleSurfaceContract]);

    /// <summary>Built-in 3D particle render pass template module.</summary>
    public static readonly ShaderModule ParticleRender3D =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuParticle3D.slang", imports: [ParticleCore3D, ParticleSurfaceContract]);

    /// <summary>Shared procedural trail noise library module.</summary>
    public static readonly ShaderModule TrailNoise =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoRendering_TrailNoise.slang");

    /// <summary>2D trail core library module.</summary>
    public static readonly ShaderModule Trails2D =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoRendering_Trails2D.slang");

    /// <summary>3D trail core library module.</summary>
    public static readonly ShaderModule Trails3D =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoRendering_Trails3D.slang", imports: [Trails2D]);

    /// <summary>Trail surface contract library module.</summary>
    public static readonly ShaderModule TrailSurfaceContract =
        ShaderModule.FromEmbedded(ShaderAssembly, "AlcoRendering_TrailSurface.slang");

    /// <summary>Default trail surface module.</summary>
    public static readonly ShaderModule TrailSurfaceDefault =
        ShaderModule.FromEmbedded(ShaderAssembly, "TrailSurfaceDefault.slang", imports: [TrailSurfaceContract]);

    /// <summary>Built-in animated smoke trail surface module.</summary>
    public static readonly ShaderModule TrailSurfaceSmoke =
        ShaderModule.FromEmbedded(ShaderAssembly, "TrailSurfaceSmoke.slang", imports: [TrailNoise, TrailSurfaceContract]);

    /// <summary>Built-in 2D trail render pass template module.</summary>
    public static readonly ShaderModule TrailRender2D =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuTrail2D.slang", imports: [Trails2D, TrailSurfaceContract]);

    /// <summary>Built-in 3D trail render pass template module.</summary>
    public static readonly ShaderModule TrailRender3D =
        ShaderModule.FromEmbedded(ShaderAssembly, "GpuTrail3D.slang", imports: [Trails3D, TrailSurfaceContract]);

    /// <summary>All built-in embedded particle and trail shader modules.</summary>
    public static readonly IReadOnlyList<ShaderModule> BuiltInModules =
    [
        ParticleCore2D,
        ParticleCore3D,
        DefaultBehavior2D,
        DefaultBehavior3D,
        ParticleSurfaceContract,
        ParticleSurfaceDefault,
        ParticleResetArgs,
        ParticleInit2D,
        ParticleInit3D,
        ParticleEmit2D,
        ParticleEmit3D,
        ParticleSimulate2D,
        ParticleSimulate3D,
        ParticleRender2D,
        ParticleRender3D,
        TrailNoise,
        Trails2D,
        Trails3D,
        TrailSurfaceContract,
        TrailSurfaceDefault,
        TrailSurfaceSmoke,
        TrailRender2D,
        TrailRender3D,
    ];
}
