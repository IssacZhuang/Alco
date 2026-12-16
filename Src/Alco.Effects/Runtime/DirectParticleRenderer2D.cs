using System.Numerics;
using Alco.Graphics;
using Alco.Rendering;

namespace Alco.Effects;

/// <summary>
/// Style definition for a registered direct-submitted 2D particle bucket in <see cref="DirectParticleRenderer2D"/>.
/// </summary>
public readonly struct DirectParticleStyleDesc2D
{
    /// <summary>Optional material asset supplying the particle surface shader and parameters.</summary>
    public MaterialAsset? Material { get; init; }

    /// <summary>Optional sprite texture override bound via bindless descriptor index.</summary>
    public Texture? SpriteTexture { get; init; }

    /// <summary>Blend state used when drawing particles of this style.</summary>
    public BlendState Blend { get; init; }

    /// <summary>Depth-stencil state used when drawing particles of this style.</summary>
    public DepthStencilState Depth { get; init; }

    /// <summary>Optional color-over-life gradient keys baked into a 256x1 lookup texture.</summary>
    public IReadOnlyList<ParticleColorKey>? ColorGradient { get; init; }

    /// <summary>Optional size-over-life curve keys baked into a 256x1 lookup texture.</summary>
    public IReadOnlyList<ParticleScalarKey>? SizeCurve { get; init; }

    /// <summary>Base emitter parameters (flipbook, velocity stretch, fade fractions, tint, depth base, custom data).</summary>
    public EmitterParams2D BaseParams { get; init; }

    /// <summary>Initializes a 2D style description with premultiplied alpha blending and depth reading.</summary>
    public DirectParticleStyleDesc2D()
    {
        Blend = BlendState.PremultipliedAlpha;
        Depth = DepthStencilState.Read;
    }
}

/// <summary>
/// Renders CPU-simulated 2D particles through the shared <see cref="GpuParticle2D"/> / <see cref="EmitterParams2D"/>
/// vertex-pulling pipeline without compute simulation passes, keeping stable particle slots so shader-side
/// <c>particleSeed</c> hashes remain flicker-free across each particle's lifetime.
/// </summary>
public sealed class DirectParticleRenderer2D : AutoDisposable
{
    private readonly struct PassDataBuilder2D(in Matrix4x4 viewProjection)
        : IDirectPassDataBuilder<GpuParticleSystem2D.ParticlePassData2D>
    {
        private readonly Matrix4x4 _viewProjection = viewProjection;

        public GpuParticleSystem2D.ParticlePassData2D Build(
            GPUBufferView particles,
            GPUBufferView emitters,
            GPUBufferView instances) => new()
        {
            ViewProjection = _viewProjection,
            Particles = particles,
            Emitters = emitters,
            InstanceData = instances,
        };
    }

    private readonly DirectParticleRendererCore<GpuParticle2D, EmitterParams2D, GpuParticleSystem2D.ParticlePassData2D> _core;

    /// <summary>Gets the maximum number of simultaneously addressable stable particle slots.</summary>
    public int ParticleCapacity => _core.ParticleCapacity;

    /// <summary>Gets the maximum number of registered particle styles.</summary>
    public int StyleCapacity => _core.StyleCapacity;

    /// <summary>Gets the number of draw batches prepared for the current frame.</summary>
    public int DrawBatchCount => _core.DrawBatchCount;

    /// <summary>Gets the number of instances queued in the current frame.</summary>
    public int SubmittedInstanceCount => _core.SubmittedInstanceCount;

    /// <summary>Gets whether any registered style writes to the depth buffer.</summary>
    public bool HasDepthWritingStyles => _core.HasDepthWritingStyles;

    /// <summary>Creates a direct 2D particle renderer using <paramref name="rendering"/>'s default shader system.</summary>
    /// <param name="rendering">The owning rendering system.</param>
    /// <param name="particleCapacity">Fixed particle slot pool size.</param>
    /// <param name="styleCapacity">Maximum number of registered visual styles.</param>
    /// <param name="renderTemplate">Optional custom particle pass template module name.</param>
    public DirectParticleRenderer2D(
        RenderingSystem rendering,
        int particleCapacity = 2048,
        int styleCapacity = 64,
        string? renderTemplate = null)
        : this(rendering, (rendering ?? throw new ArgumentNullException(nameof(rendering))).Shaders, particleCapacity, styleCapacity, renderTemplate)
    {
    }

    /// <summary>Creates a direct 2D particle renderer using an explicit <see cref="ShaderSystem"/>.</summary>
    /// <param name="rendering">The owning rendering system.</param>
    /// <param name="shaders">The shader system used to compose particle surface shaders.</param>
    /// <param name="particleCapacity">Fixed particle slot pool size.</param>
    /// <param name="styleCapacity">Maximum number of registered visual styles.</param>
    /// <param name="renderTemplate">Optional custom particle pass template module name.</param>
    public DirectParticleRenderer2D(
        RenderingSystem rendering,
        ShaderSystem shaders,
        int particleCapacity = 2048,
        int styleCapacity = 64,
        string? renderTemplate = null)
    {
        string templateModule = string.IsNullOrWhiteSpace(renderTemplate)
            ? ParticleAssetPipeline.RenderModule2D
            : renderTemplate.Trim();

        _core = new DirectParticleRendererCore<GpuParticle2D, EmitterParams2D, GpuParticleSystem2D.ParticlePassData2D>(
            rendering,
            shaders,
            templateModule,
            shaderTagPrefix: "directparticles2d",
            defaultAssetName: "direct-particles2d-default",
            particleCapacity,
            styleCapacity);
    }

    /// <summary>Registers a shared <see cref="IParticleMaterialModule"/> applied to all cached and future materials.</summary>
    /// <param name="module">The material module to register.</param>
    /// <returns>A disposable registration handle.</returns>
    public IDisposable AddMaterialModule(IParticleMaterialModule module) => _core.AddMaterialModule(module);

    /// <summary>Re-applies all registered material modules onto cached materials.</summary>
    public void RefreshMaterialModules() => _core.RefreshMaterialModules();

    /// <summary>Attempts to register a particle style and returns its emitter slot index.</summary>
    /// <param name="desc">The 2D style description.</param>
    /// <param name="styleSlot">Receives the assigned style slot on success.</param>
    /// <returns>True if registered; false if style capacity is exhausted.</returns>
    public bool TryRegisterStyle(in DirectParticleStyleDesc2D desc, out uint styleSlot)
    {
        if (!_core.TryAllocateStyle(
            desc.Material,
            desc.SpriteTexture,
            desc.Blend,
            desc.Depth,
            desc.ColorGradient,
            desc.SizeCurve,
            out styleSlot,
            out DirectParticleStyleTextures textures))
        {
            return false;
        }

        EmitterParams2D parameters = desc.BaseParams;
        parameters.WorldMatrix = Matrix4x4.Identity;
        parameters.SliceOffset = 0u;
        parameters.Capacity = textures.ParticleCapacity;
        parameters.SpriteTextureId = textures.SpriteTextureId;
        parameters.ColorGradientTextureId = textures.ColorGradientTextureId;
        parameters.SizeCurveTextureId = textures.SizeCurveTextureId;
        parameters.Flags = (parameters.Flags & ~(EmitterParams2D.FlagColorGradient | EmitterParams2D.FlagSizeCurve))
            | EmitterParams2D.FlagWorldSpace;
        if (textures.HasColorGradient)
        {
            parameters.Flags |= EmitterParams2D.FlagColorGradient;
        }
        if (textures.HasSizeCurve)
        {
            parameters.Flags |= EmitterParams2D.FlagSizeCurve;
        }
        if (desc.Depth != DepthStencilState.None)
        {
            parameters.Flags |= EmitterParams2D.FlagDepthBase;
        }

        _core.SetStyleParams(styleSlot, in parameters);
        return true;
    }

    /// <summary>Updates a registered style's custom data channel.</summary>
    /// <param name="styleSlot">The registered style slot index.</param>
    /// <param name="customData">The custom scalar surfaced to surface shaders.</param>
    public void SetStyleCustomData(uint styleSlot, float customData)
    {
        if (styleSlot >= _core.StyleCount)
        {
            return;
        }

        ref EmitterParams2D parameters = ref _core.ParamsRef(styleSlot);
        if (parameters.CustomData == customData)
        {
            return;
        }

        parameters.CustomData = customData;
        _core.MarkParamsDirty((int)styleSlot);
    }

    /// <summary>Clears all registered styles and disposes their baked lookup textures.</summary>
    public void ResetStyles() => _core.ResetStyles();

    /// <summary>Attempts to allocate a stable particle slot index from the pool.</summary>
    /// <param name="slot">Receives the allocated slot index on success.</param>
    /// <returns>True when a slot was available; otherwise false.</returns>
    public bool TryAllocateParticleSlot(out uint slot) => _core.TryAllocateParticleSlot(out slot);

    /// <summary>Returns a previously allocated particle slot index to the pool.</summary>
    /// <param name="slot">The slot index to recycle.</param>
    public void FreeParticleSlot(uint slot) => _core.FreeParticleSlot(slot);

    /// <summary>Clears per-frame instance submissions before recording the next frame's particles.</summary>
    public void BeginFrame() => _core.BeginFrame();

    /// <summary>Writes a particle record into its stable slot and queues it for rendering in the current frame.</summary>
    /// <param name="styleSlot">The registered style slot index.</param>
    /// <param name="particleSlot">The stable particle slot index.</param>
    /// <param name="particle">The 2D particle data to render.</param>
    public void SubmitParticle(uint styleSlot, uint particleSlot, in GpuParticle2D particle)
        => _core.SubmitParticle(styleSlot, particleSlot, in particle);

    /// <summary>Uploads dirty emitter styles, particle records, and draw batches onto <paramref name="context"/>.</summary>
    /// <param name="context">The active render context (outside any render/compute scope).</param>
    public void Upload(RenderContext context) => _core.Upload(context);

    /// <summary>Records batched indexed draws for all submitted direct particles using <paramref name="camera"/>.</summary>
    /// <param name="context">The active render context.</param>
    /// <param name="render">The active render pass scope.</param>
    /// <param name="camera">The camera supplying the view-projection matrix.</param>
    public void Render(RenderContext context, in RenderContext.RenderScope render, ICamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        Matrix4x4 viewProjection = camera.ViewProjectionMatrix;
        Render(context, in render, in viewProjection);
    }

    /// <summary>Records batched indexed draws for all submitted direct particles in the current frame.</summary>
    /// <param name="context">The active render context.</param>
    /// <param name="render">The active render pass scope.</param>
    /// <param name="viewProjection">The camera view-projection matrix.</param>
    public void Render(RenderContext context, in RenderContext.RenderScope render, in Matrix4x4 viewProjection)
    {
        var builder = new PassDataBuilder2D(in viewProjection);
        _core.Render(context, in render, in builder);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _core.Dispose();
        }
    }
}
