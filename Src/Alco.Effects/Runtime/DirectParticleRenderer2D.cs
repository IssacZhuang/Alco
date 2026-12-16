using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Rendering;

namespace Alco.Effects;

/// <summary>
/// Style definition for a registered direct-submitted 2D particle bucket in <see cref="DirectParticleRenderer2D"/>.
/// </summary>
public readonly struct DirectParticleStyleDesc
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

    /// <summary>Initializes a style description with premultiplied alpha blending and depth reading.</summary>
    public DirectParticleStyleDesc()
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
    private readonly record struct CachedMaterial(Material Material, RootField<GpuParticleSystem2D.ParticlePassData2D> PassField);
    private readonly record struct DrawBatch(Material Material, RootField<GpuParticleSystem2D.ParticlePassData2D> PassField, DepthStencilState DepthStencil, uint FirstInstance, uint InstanceCount);

    private sealed class StyleEntry
    {
        public required CachedMaterial CachedMat;
        public required DepthStencilState DepthStencil;
        public Texture? OwnedGradient;
        public Texture? OwnedSizeCurve;
    }

    private sealed class MaterialKeyComparer : IEqualityComparer<(MaterialAsset Asset, BlendState Blend)>
    {
        public bool Equals((MaterialAsset Asset, BlendState Blend) x, (MaterialAsset Asset, BlendState Blend) y)
            => ReferenceEquals(x.Asset, y.Asset) && x.Blend == y.Blend;

        public int GetHashCode((MaterialAsset Asset, BlendState Blend) key)
            => HashCode.Combine(RuntimeHelpers.GetHashCode(key.Asset), key.Blend);
    }

    private sealed class BatchKeyComparer : IEqualityComparer<(Material Material, DepthStencilState Depth)>
    {
        public bool Equals((Material Material, DepthStencilState Depth) x, (Material Material, DepthStencilState Depth) y)
            => ReferenceEquals(x.Material, y.Material) && x.Depth == y.Depth;

        public int GetHashCode((Material Material, DepthStencilState Depth) key)
            => HashCode.Combine(RuntimeHelpers.GetHashCode(key.Material), key.Depth);
    }

    private readonly RenderingSystem _rendering;
    private readonly ShaderSystem _shaders;
    private readonly string _renderTemplateModule;
    private readonly Alco.Graphics.Buffer _quadIndices;
    private readonly Alco.Graphics.Buffer _particlesBuffer;
    private readonly Alco.Graphics.Buffer _paramsBuffer;
    private readonly Alco.Graphics.Buffer _instanceBuffer;
    private readonly TransientBufferPool _stagingPool;

    private readonly GpuParticle2D[] _cpuParticles;
    private readonly EmitterParams2D[] _cpuParams;
    private readonly GpuInstanceData[] _cpuInstances;
    private readonly StyleEntry?[] _styles;
    private readonly Stack<uint> _freeParticleSlots;

    private readonly ConcurrentDictionary<(MaterialAsset Asset, BlendState Blend), CachedMaterial> _materials = new(new MaterialKeyComparer());
    private readonly Dictionary<(Material Material, DepthStencilState Depth), List<GpuInstanceData>> _drawBuckets = new(new BatchKeyComparer());
    private readonly List<(Material Material, DepthStencilState Depth)> _activeBucketKeys = [];
    private readonly List<DrawBatch> _drawBatches = [];

    private readonly MaterialAsset _defaultAsset = new() { Name = "direct-particles2d-default" };
    private readonly Lock _materialLock = new();
    private readonly ParticleMaterialModules _materialModules;

    private uint _nextStyleSlot;
    private int _dirtyParamsMin = int.MaxValue;
    private int _dirtyParamsMax = -1;
    private int _dirtyParticleMin = int.MaxValue;
    private int _dirtyParticleMax = -1;
    private int _submittedInstanceCount;

    /// <summary>Gets the maximum number of simultaneously addressable stable particle slots.</summary>
    public int ParticleCapacity => _cpuParticles.Length;

    /// <summary>Gets the maximum number of registered particle styles.</summary>
    public int StyleCapacity => _cpuParams.Length;

    /// <summary>Gets the number of draw batches prepared for the current frame.</summary>
    public int DrawBatchCount => _drawBatches.Count;

    /// <summary>Gets the number of instances queued in the current frame.</summary>
    public int SubmittedInstanceCount => _submittedInstanceCount;

    /// <summary>Creates a direct 2D particle renderer using <paramref name="rendering"/>'s default shader system.</summary>
    /// <param name="rendering">The owning rendering system.</param>
    /// <param name="particleCapacity">Fixed particle slot pool size.</param>
    /// <param name="styleCapacity">Maximum number of registered visual styles.</param>
    /// <param name="renderTemplate">Optional map-specific particle pass template module name.</param>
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
    /// <param name="renderTemplate">Optional map-specific particle pass template module name.</param>
    public unsafe DirectParticleRenderer2D(
        RenderingSystem rendering,
        ShaderSystem shaders,
        int particleCapacity = 2048,
        int styleCapacity = 64,
        string? renderTemplate = null)
    {
        ArgumentNullException.ThrowIfNull(rendering);
        ArgumentNullException.ThrowIfNull(shaders);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(particleCapacity, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(styleCapacity, 0);

        _rendering = rendering;
        _shaders = shaders;
        _renderTemplateModule = string.IsNullOrWhiteSpace(renderTemplate)
            ? ParticleAssetPipeline.RenderModule2D
            : renderTemplate.Trim();

        AlcoEffectsShaders.EnsureBuiltInModulesLoaded(shaders);

        _materialModules = new ParticleMaterialModules(_materialLock);
        _stagingPool = new TransientBufferPool(rendering);
        _quadIndices = rendering.CreateBuffer<ushort>([0, 1, 2, 0, 2, 3]);
        _particlesBuffer = rendering.CreateBuffer((ulong)particleCapacity * (ulong)sizeof(GpuParticle2D));
        _paramsBuffer = rendering.CreateBuffer((ulong)styleCapacity * (ulong)sizeof(EmitterParams2D));
        _instanceBuffer = rendering.CreateBuffer((ulong)particleCapacity * (ulong)sizeof(GpuInstanceData));

        _cpuParticles = new GpuParticle2D[particleCapacity];
        _cpuParams = new EmitterParams2D[styleCapacity];
        _cpuInstances = new GpuInstanceData[particleCapacity];
        _styles = new StyleEntry?[styleCapacity];
        _freeParticleSlots = new Stack<uint>(particleCapacity);
        for (int i = particleCapacity - 1; i >= 0; i--)
        {
            _freeParticleSlots.Push((uint)i);
        }
    }

    /// <summary>Registers a shared <see cref="IParticleMaterialModule"/> applied to all cached and future materials.</summary>
    /// <param name="module">The material module to register.</param>
    /// <returns>A disposable registration handle.</returns>
    public IDisposable AddMaterialModule(IParticleMaterialModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        using Lock.Scope _ = _materialLock.EnterScope();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        IDisposable registration = _materialModules.Add(module);
        foreach (KeyValuePair<(MaterialAsset Asset, BlendState Blend), CachedMaterial> entry in _materials)
        {
            module.ConfigureMaterial(entry.Value.Material);
        }
        return registration;
    }

    /// <summary>Re-applies all registered material modules onto cached materials.</summary>
    public void RefreshMaterialModules()
    {
        using Lock.Scope _ = _materialLock.EnterScope();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        foreach (KeyValuePair<(MaterialAsset Asset, BlendState Blend), CachedMaterial> entry in _materials)
        {
            _materialModules.Apply(entry.Value.Material);
        }
    }

    /// <summary>Attempts to register a particle style and returns its emitter slot index.</summary>
    /// <param name="desc">The style description.</param>
    /// <param name="styleSlot">Receives the assigned style slot on success.</param>
    /// <returns>True if registered; false if style capacity is exhausted.</returns>
    public bool TryRegisterStyle(in DirectParticleStyleDesc desc, out uint styleSlot)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_nextStyleSlot >= (uint)_cpuParams.Length)
        {
            styleSlot = 0;
            return false;
        }

        CachedMaterial cachedMat = GetOrCreateMaterial(desc.Material, desc.Blend, desc.Depth);
        Texture sprite = desc.SpriteTexture
            ?? (desc.Material != null && desc.Material.Textures.TryGetValue(ParticleShaderKeys.TextureSlot, out Image? matSprite)
                ? matSprite.Texture
                : null)
            ?? _rendering.TextureWhite;

        Texture colorGradient = _rendering.TextureWhite;
        Texture? ownedGradient = null;
        Texture sizeCurve = _rendering.TextureWhite;
        Texture? ownedSizeCurve = null;

        try
        {
            if (desc.ColorGradient is { Count: > 0 } gradientKeys)
            {
                byte[] pixels = new byte[ParticleOverLifeBake.TextureWidth * 4];
                ParticleOverLifeBake.BakeGradient(gradientKeys, pixels);
                ownedGradient = _rendering.CreateTexture(new TextureDesc
                {
                    Extent = new Extent3D((uint)ParticleOverLifeBake.TextureWidth, 1, 1),
                    Format = Format.Rgba8Unorm,
                    Usage = TextureUsage.Sampled | TextureUsage.TransferDestination,
                });
                _rendering.UploadTexture(ownedGradient, pixels);
                colorGradient = ownedGradient;
            }

            if (desc.SizeCurve is { Count: > 0 } curveKeys)
            {
                Half[] texels = new Half[ParticleOverLifeBake.TextureWidth];
                ParticleOverLifeBake.BakeCurve(curveKeys, texels);
                ownedSizeCurve = _rendering.CreateTexture(new TextureDesc
                {
                    Extent = new Extent3D((uint)ParticleOverLifeBake.TextureWidth, 1, 1),
                    Format = Format.R16Float,
                    Usage = TextureUsage.Sampled | TextureUsage.TransferDestination,
                });
                _rendering.UploadTexture(ownedSizeCurve, MemoryMarshal.AsBytes<Half>(texels));
                sizeCurve = ownedSizeCurve;
            }
        }
        catch
        {
            ownedGradient?.Dispose();
            ownedSizeCurve?.Dispose();
            throw;
        }

        EmitterParams2D parameters = desc.BaseParams;
        parameters.WorldMatrix = Matrix4x4.Identity;
        parameters.SliceOffset = 0u;
        parameters.Capacity = (uint)_cpuParticles.Length;
        parameters.SpriteTextureId = sprite.SampledIndex;
        parameters.ColorGradientTextureId = colorGradient.SampledIndex;
        parameters.SizeCurveTextureId = sizeCurve.SampledIndex;
        parameters.Flags |= EmitterParams2D.FlagWorldSpace;
        if (ownedGradient != null)
        {
            parameters.Flags |= EmitterParams2D.FlagColorGradient;
        }
        if (ownedSizeCurve != null)
        {
            parameters.Flags |= EmitterParams2D.FlagSizeCurve;
        }
        if (desc.Depth != DepthStencilState.None)
        {
            parameters.Flags |= EmitterParams2D.FlagDepthBase;
        }

        styleSlot = _nextStyleSlot++;
        _cpuParams[styleSlot] = parameters;
        _styles[styleSlot] = new StyleEntry
        {
            CachedMat = cachedMat,
            DepthStencil = desc.Depth,
            OwnedGradient = ownedGradient,
            OwnedSizeCurve = ownedSizeCurve,
        };

        MarkParamsDirty((int)styleSlot);
        return true;
    }

    /// <summary>Updates a registered style's custom data channel.</summary>
    /// <param name="styleSlot">The registered style slot index.</param>
    /// <param name="customData">The custom scalar surfaced to surface shaders.</param>
    public void SetStyleCustomData(uint styleSlot, float customData)
    {
        if (styleSlot >= _nextStyleSlot)
        {
            return;
        }

        if (_cpuParams[styleSlot].CustomData == customData)
        {
            return;
        }

        _cpuParams[styleSlot].CustomData = customData;
        MarkParamsDirty((int)styleSlot);
    }

    /// <summary>Clears all registered styles and disposes their baked lookup textures.</summary>
    public void ResetStyles()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        for (int i = 0; i < _nextStyleSlot; i++)
        {
            StyleEntry? style = _styles[i];
            if (style == null)
            {
                continue;
            }
            style.OwnedGradient?.Dispose();
            style.OwnedSizeCurve?.Dispose();
            _styles[i] = null;
        }
        _nextStyleSlot = 0;
        _dirtyParamsMin = int.MaxValue;
        _dirtyParamsMax = -1;
        _drawBatches.Clear();
    }

    /// <summary>Attempts to allocate a stable particle slot index from the pool.</summary>
    /// <param name="slot">Receives the allocated slot index on success.</param>
    /// <returns>True when a slot was available; otherwise false.</returns>
    public bool TryAllocateParticleSlot(out uint slot)
    {
        if (_freeParticleSlots.Count == 0)
        {
            slot = 0;
            return false;
        }

        slot = _freeParticleSlots.Pop();
        return true;
    }

    /// <summary>Returns a previously allocated particle slot index to the pool.</summary>
    /// <param name="slot">The slot index to recycle.</param>
    public void FreeParticleSlot(uint slot)
    {
        if (slot < (uint)_cpuParticles.Length)
        {
            _freeParticleSlots.Push(slot);
        }
    }

    /// <summary>Clears per-frame instance submissions before recording the next frame's particles.</summary>
    public void BeginFrame()
    {
        for (int i = 0; i < _activeBucketKeys.Count; i++)
        {
            _drawBuckets[_activeBucketKeys[i]].Clear();
        }
        _activeBucketKeys.Clear();
        _dirtyParticleMin = int.MaxValue;
        _dirtyParticleMax = -1;
        _submittedInstanceCount = 0;
    }

    /// <summary>Writes a particle record into its stable slot and queues it for rendering in the current frame.</summary>
    /// <param name="styleSlot">The registered style slot index.</param>
    /// <param name="particleSlot">The stable particle slot index.</param>
    /// <param name="particle">The particle data to render.</param>
    public void SubmitParticle(uint styleSlot, uint particleSlot, in GpuParticle2D particle)
    {
        if (styleSlot >= _nextStyleSlot || particleSlot >= (uint)_cpuParticles.Length || _submittedInstanceCount >= _cpuInstances.Length)
        {
            return;
        }

        StyleEntry? style = _styles[styleSlot];
        if (style == null)
        {
            return;
        }

        _cpuParticles[particleSlot] = particle;
        if ((int)particleSlot < _dirtyParticleMin)
        {
            _dirtyParticleMin = (int)particleSlot;
        }
        if ((int)particleSlot > _dirtyParticleMax)
        {
            _dirtyParticleMax = (int)particleSlot;
        }

        var key = (style.CachedMat.Material, style.DepthStencil);
        if (!_drawBuckets.TryGetValue(key, out List<GpuInstanceData>? bucket))
        {
            bucket = [];
            _drawBuckets[key] = bucket;
        }
        if (bucket.Count == 0)
        {
            _activeBucketKeys.Add(key);
        }

        bucket.Add(new GpuInstanceData
        {
            EmitterSlot = styleSlot,
            ParticleIndex = particleSlot,
        });
        _submittedInstanceCount++;
    }

    /// <summary>Uploads dirty emitter styles, particle records, and draw batches onto <paramref name="context"/>.</summary>
    /// <param name="context">The active render context (outside any render/compute scope).</param>
    public unsafe void Upload(RenderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        _drawBatches.Clear();
        if (_submittedInstanceCount == 0)
        {
            return;
        }

        context.Barrier(
            Stage.Vertex, Access.ShaderRead,
            Stage.Transfer, Access.TransferWrite);

        if (_dirtyParamsMax >= _dirtyParamsMin)
        {
            int count = _dirtyParamsMax - _dirtyParamsMin + 1;
            ulong elemSize = (ulong)sizeof(EmitterParams2D);
            ulong byteOffset = (ulong)_dirtyParamsMin * elemSize;
            ulong byteSize = (ulong)count * elemSize;
            Alco.Graphics.Buffer staging = _stagingPool.Acquire(context, byteSize);
            staging.SetData(_cpuParams.AsSpan(_dirtyParamsMin, count));
            context.CopyBuffer(staging.Slice(0, byteSize), _paramsBuffer.Slice(byteOffset, byteSize));
            _dirtyParamsMin = int.MaxValue;
            _dirtyParamsMax = -1;
        }

        if (_dirtyParticleMax >= _dirtyParticleMin)
        {
            int count = _dirtyParticleMax - _dirtyParticleMin + 1;
            ulong elemSize = (ulong)sizeof(GpuParticle2D);
            ulong byteOffset = (ulong)_dirtyParticleMin * elemSize;
            ulong byteSize = (ulong)count * elemSize;
            Alco.Graphics.Buffer staging = _stagingPool.Acquire(context, byteSize);
            staging.SetData(_cpuParticles.AsSpan(_dirtyParticleMin, count));
            context.CopyBuffer(staging.Slice(0, byteSize), _particlesBuffer.Slice(byteOffset, byteSize));
        }

        uint instanceCursor = 0;
        for (int b = 0; b < _activeBucketKeys.Count; b++)
        {
            (Material material, DepthStencilState depth) = _activeBucketKeys[b];
            List<GpuInstanceData> bucket = _drawBuckets[(material, depth)];
            if (bucket.Count == 0)
            {
                continue;
            }

            uint firstInstance = instanceCursor;
            CollectionsMarshal.AsSpan(bucket).CopyTo(_cpuInstances.AsSpan((int)firstInstance));
            instanceCursor += (uint)bucket.Count;

            StyleEntry style = _styles[bucket[0].EmitterSlot]!;
            _drawBatches.Add(new DrawBatch(material, style.CachedMat.PassField, depth, firstInstance, (uint)bucket.Count));
        }

        if (instanceCursor > 0)
        {
            ulong byteSize = (ulong)instanceCursor * (ulong)sizeof(GpuInstanceData);
            Alco.Graphics.Buffer staging = _stagingPool.Acquire(context, byteSize);
            staging.SetData(_cpuInstances.AsSpan(0, (int)instanceCursor));
            context.CopyBuffer(staging.Slice(0, byteSize), _instanceBuffer.Slice(0, byteSize));
        }

        context.Barrier(
            Stage.Transfer, Access.TransferWrite,
            Stage.Vertex, Access.ShaderRead);
    }

    /// <summary>Records batched indexed draws for all submitted direct particles in the current frame.</summary>
    /// <param name="context">The active render context.</param>
    /// <param name="render">The active transparent render pass scope.</param>
    /// <param name="viewProjection">The camera view-projection matrix.</param>
    public unsafe void Render(RenderContext context, in RenderContext.RenderScope render, in Matrix4x4 viewProjection)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (_drawBatches.Count == 0)
        {
            return;
        }

        GPUBufferView particlesView = _particlesBuffer.View;
        GPUBufferView paramsView = _paramsBuffer.View;
        GPUBufferView instanceBaseView = _instanceBuffer.View;
        BufferSlice quadIndices = _quadIndices.Slice();

        for (int i = 0; i < _drawBatches.Count; i++)
        {
            DrawBatch batch = _drawBatches[i];
            var passData = new GpuParticleSystem2D.ParticlePassData2D
            {
                ViewProjection = viewProjection,
                Particles = particlesView,
                Emitters = paramsView,
                InstanceData = instanceBaseView.OffsetBy(batch.FirstInstance * (uint)sizeof(GpuInstanceData)),
            };

            render.DrawIndexed(
                batch.Material,
                batch.PassField,
                in passData,
                batch.DepthStencil,
                quadIndices,
                IndexType.UInt16,
                indexCount: 6u,
                instanceCount: batch.InstanceCount);
        }
    }

    private void MarkParamsDirty(int slot)
    {
        if (slot < _dirtyParamsMin)
        {
            _dirtyParamsMin = slot;
        }
        if (slot > _dirtyParamsMax)
        {
            _dirtyParamsMax = slot;
        }
    }

    private unsafe CachedMaterial GetOrCreateMaterial(MaterialAsset? materialAsset, BlendState blend, DepthStencilState depth)
    {
        MaterialAsset asset = materialAsset ?? _defaultAsset;
        var key = (asset, blend);

        if (_materials.TryGetValue(key, out CachedMaterial cached))
        {
            return cached;
        }

        string surfaceModule = string.IsNullOrWhiteSpace(asset.Surface)
            ? ParticleAssetPipeline.DefaultSurface
            : asset.Surface.Trim().Replace('-', '_');

        Shader shader = _shaders.Compose(_renderTemplateModule, surfaceModule, ShaderKind.Graphics, $"directparticles2d:{surfaceModule}");
        Material material = ReferenceEquals(asset, _defaultAsset)
            ? shader.CreateMaterial($"directparticles2d:{asset.Name}")
            : asset.CreateMaterial(shader, $"directparticles2d:{asset.Name}", ParticleShaderKeys.Material + ".");
        material.Blend = blend;
        material.DepthStencilState = depth;
        material.Rasterization = RasterizationState.CullNone;

        if (!material.TryGetRootField(ParticleShaderKeys.Pass, out RootField<GpuParticleSystem2D.ParticlePassData2D> passField))
        {
            throw new InvalidDataException(
                $"Render template '{_renderTemplateModule}' does not declare expected '{ParticleShaderKeys.Pass}' block ({sizeof(GpuParticleSystem2D.ParticlePassData2D)}B).");
        }

        var created = new CachedMaterial(material, passField);
        using Lock.Scope _ = _materialLock.EnterScope();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_materials.TryGetValue(key, out CachedMaterial raceWinner))
        {
            return raceWinner;
        }

        _materials.TryAdd(key, created);
        _materialModules.Apply(material);
        return created;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        for (int i = 0; i < _nextStyleSlot; i++)
        {
            StyleEntry? style = _styles[i];
            if (style == null)
            {
                continue;
            }
            style.OwnedGradient?.Dispose();
            style.OwnedSizeCurve?.Dispose();
            _styles[i] = null;
        }

        _drawBatches.Clear();
        _drawBuckets.Clear();
        _activeBucketKeys.Clear();

        _quadIndices.Dispose();
        _particlesBuffer.Dispose();
        _paramsBuffer.Dispose();
        _instanceBuffer.Dispose();
        _stagingPool.Dispose();

        using (_materialLock.EnterScope())
        {
            _materials.Clear();
            _materialModules.Clear();
        }
    }
}
