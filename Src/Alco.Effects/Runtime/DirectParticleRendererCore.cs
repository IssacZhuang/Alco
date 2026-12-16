using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Rendering;

namespace Alco.Effects;

/// <summary>Resolved bindless texture IDs and capacity provided while constructing a direct particle style record.</summary>
internal readonly struct DirectParticleStyleTextures(
    uint spriteTextureId,
    uint colorGradientTextureId,
    uint sizeCurveTextureId,
    bool hasColorGradient,
    bool hasSizeCurve,
    uint particleCapacity)
{
    public readonly uint SpriteTextureId = spriteTextureId;
    public readonly uint ColorGradientTextureId = colorGradientTextureId;
    public readonly uint SizeCurveTextureId = sizeCurveTextureId;
    public readonly bool HasColorGradient = hasColorGradient;
    public readonly bool HasSizeCurve = hasSizeCurve;
    public readonly uint ParticleCapacity = particleCapacity;
}

/// <summary>Builds a dimension-specific pass data block for a single direct-particle draw batch.</summary>
internal interface IDirectPassDataBuilder<TPassData> where TPassData : unmanaged
{
    TPassData Build(GPUBufferView particles, GPUBufferView emitters, GPUBufferView instances);
}

/// <summary>
/// Shared GPU buffers, style/material caches, dirty-range upload with frame-discard reconciliation,
/// and batched indexed draw machinery backing <see cref="DirectParticleRenderer2D"/> and <see cref="DirectParticleRenderer3D"/>.
/// </summary>
internal sealed class DirectParticleRendererCore<TParticle, TParams, TPassData> : AutoDisposable
    where TParticle : unmanaged
    where TParams : unmanaged
    where TPassData : unmanaged
{
    private readonly record struct CachedMaterial(Material Material, RootField<TPassData> PassField);
    private readonly record struct DrawBatch(Material Material, RootField<TPassData> PassField, DepthStencilState DepthStencil, uint FirstInstance, uint InstanceCount);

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
    private readonly string _shaderTagPrefix;
    private readonly Alco.Graphics.Buffer _quadIndices;
    private readonly Alco.Graphics.Buffer _particlesBuffer;
    private readonly Alco.Graphics.Buffer _paramsBuffer;
    private readonly Alco.Graphics.Buffer _instanceBuffer;
    private readonly TransientBufferPool _stagingPool;

    private readonly TParticle[] _cpuParticles;
    private readonly TParams[] _cpuParams;
    private readonly GpuInstanceData[] _cpuInstances;
    private readonly StyleEntry?[] _styles;
    private readonly Stack<uint> _freeParticleSlots;

    private readonly ConcurrentDictionary<(MaterialAsset Asset, BlendState Blend), CachedMaterial> _materials = new(new MaterialKeyComparer());
    private readonly Dictionary<(Material Material, DepthStencilState Depth), List<GpuInstanceData>> _drawBuckets = new(new BatchKeyComparer());
    private readonly List<(Material Material, DepthStencilState Depth)> _activeBucketKeys = [];
    private readonly List<DrawBatch> _drawBatches = [];

    private readonly MaterialAsset _defaultAsset;
    private readonly Lock _materialLock = new();
    private readonly ParticleMaterialModules _materialModules;

    private uint _nextStyleSlot;
    private int _depthWriteStyleCount;
    private int _dirtyParamsMin = int.MaxValue;
    private int _dirtyParamsMax = -1;
    private int _inFlightParamsDirtyMin = int.MaxValue;
    private int _inFlightParamsDirtyMax = -1;
    private RenderContext? _unconfirmedContext;
    private ulong _unconfirmedFrameId;
    private ulong _unconfirmedDiscardVersion;
    private bool _hasUnconfirmedFrame;
    private int _dirtyParticleMin = int.MaxValue;
    private int _dirtyParticleMax = -1;
    private int _submittedInstanceCount;

    public int ParticleCapacity => _cpuParticles.Length;
    public int StyleCapacity => _cpuParams.Length;
    public uint StyleCount => _nextStyleSlot;
    public int DrawBatchCount => _drawBatches.Count;
    public int SubmittedInstanceCount => _submittedInstanceCount;
    public bool HasDepthWritingStyles => Volatile.Read(ref _depthWriteStyleCount) > 0;

    public unsafe DirectParticleRendererCore(
        RenderingSystem rendering,
        ShaderSystem shaders,
        string renderTemplateModule,
        string shaderTagPrefix,
        string defaultAssetName,
        int particleCapacity,
        int styleCapacity)
    {
        ArgumentNullException.ThrowIfNull(rendering);
        ArgumentNullException.ThrowIfNull(shaders);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(particleCapacity, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(styleCapacity, 0);

        _rendering = rendering;
        _shaders = shaders;
        _renderTemplateModule = renderTemplateModule;
        _shaderTagPrefix = shaderTagPrefix;
        _defaultAsset = new MaterialAsset { Name = defaultAssetName };

        AlcoEffectsShaders.EnsureBuiltInModulesLoaded(shaders);

        _materialModules = new ParticleMaterialModules(_materialLock);
        _stagingPool = new TransientBufferPool(rendering);
        _quadIndices = rendering.CreateBuffer<ushort>([0, 1, 2, 0, 2, 3]);
        _particlesBuffer = rendering.CreateBuffer((ulong)particleCapacity * (ulong)sizeof(TParticle));
        _paramsBuffer = rendering.CreateBuffer((ulong)styleCapacity * (ulong)sizeof(TParams));
        _instanceBuffer = rendering.CreateBuffer((ulong)particleCapacity * (ulong)sizeof(GpuInstanceData));

        _cpuParticles = new TParticle[particleCapacity];
        _cpuParams = new TParams[styleCapacity];
        _cpuInstances = new GpuInstanceData[particleCapacity];
        _styles = new StyleEntry?[styleCapacity];
        _freeParticleSlots = new Stack<uint>(particleCapacity);
        for (int i = particleCapacity - 1; i >= 0; i--)
        {
            _freeParticleSlots.Push((uint)i);
        }
    }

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

    public void RefreshMaterialModules()
    {
        using Lock.Scope _ = _materialLock.EnterScope();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        foreach (KeyValuePair<(MaterialAsset Asset, BlendState Blend), CachedMaterial> entry in _materials)
        {
            _materialModules.Apply(entry.Value.Material);
        }
    }

    public bool TryAllocateStyle(
        MaterialAsset? material,
        Texture? spriteTexture,
        BlendState blend,
        DepthStencilState depth,
        IReadOnlyList<ParticleColorKey>? colorGradientKeys,
        IReadOnlyList<ParticleScalarKey>? sizeCurveKeys,
        out uint styleSlot,
        out DirectParticleStyleTextures textures)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_nextStyleSlot >= (uint)_cpuParams.Length)
        {
            styleSlot = 0;
            textures = default;
            return false;
        }

        CachedMaterial cachedMat = GetOrCreateMaterial(material, blend, depth);
        Texture sprite = spriteTexture
            ?? (material != null && material.Textures.TryGetValue(ParticleShaderKeys.TextureSlot, out Image? matSprite)
                ? matSprite.Texture
                : null)
            ?? _rendering.TextureWhite;

        Texture colorGradient = _rendering.TextureWhite;
        Texture? ownedGradient = null;
        Texture sizeCurve = _rendering.TextureWhite;
        Texture? ownedSizeCurve = null;

        try
        {
            if (colorGradientKeys is { Count: > 0 })
            {
                byte[] pixels = new byte[ParticleOverLifeBake.TextureWidth * 4];
                ParticleOverLifeBake.BakeGradient(colorGradientKeys, pixels);
                ownedGradient = _rendering.CreateTexture(new TextureDesc
                {
                    Extent = new Extent3D((uint)ParticleOverLifeBake.TextureWidth, 1, 1),
                    Format = Format.Rgba8Unorm,
                    Usage = TextureUsage.Sampled | TextureUsage.TransferDestination,
                });
                _rendering.UploadTexture(ownedGradient, pixels);
                colorGradient = ownedGradient;
            }

            if (sizeCurveKeys is { Count: > 0 })
            {
                Half[] texels = new Half[ParticleOverLifeBake.TextureWidth];
                ParticleOverLifeBake.BakeCurve(sizeCurveKeys, texels);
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

        styleSlot = _nextStyleSlot++;
        _styles[styleSlot] = new StyleEntry
        {
            CachedMat = cachedMat,
            DepthStencil = depth,
            OwnedGradient = ownedGradient,
            OwnedSizeCurve = ownedSizeCurve,
        };
        if (depth.DepthWrite)
        {
            Volatile.Write(ref _depthWriteStyleCount, _depthWriteStyleCount + 1);
        }

        textures = new DirectParticleStyleTextures(
            sprite.SampledIndex,
            colorGradient.SampledIndex,
            sizeCurve.SampledIndex,
            ownedGradient != null,
            ownedSizeCurve != null,
            (uint)_cpuParticles.Length);
        return true;
    }

    public void SetStyleParams(uint styleSlot, in TParams parameters)
    {
        _cpuParams[styleSlot] = parameters;
        MarkParamsDirty((int)styleSlot);
    }

    public ref TParams ParamsRef(uint styleSlot) => ref _cpuParams[styleSlot];

    public void MarkParamsDirty(int slot)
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
        Volatile.Write(ref _depthWriteStyleCount, 0);
        _dirtyParamsMin = int.MaxValue;
        _dirtyParamsMax = -1;
        _inFlightParamsDirtyMin = int.MaxValue;
        _inFlightParamsDirtyMax = -1;
        _unconfirmedContext = null;
        _hasUnconfirmedFrame = false;
        _drawBatches.Clear();
    }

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

    public void FreeParticleSlot(uint slot)
    {
        if (slot < (uint)_cpuParticles.Length)
        {
            _freeParticleSlots.Push(slot);
        }
    }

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

    public void SubmitParticle(uint styleSlot, uint particleSlot, in TParticle particle)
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

    public unsafe void Upload(RenderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        ReconcileFrame(context);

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
            ulong elemSize = (ulong)sizeof(TParams);
            ulong byteOffset = (ulong)_dirtyParamsMin * elemSize;
            ulong byteSize = (ulong)count * elemSize;
            Alco.Graphics.Buffer staging = _stagingPool.Acquire(context, byteSize);
            staging.SetData(_cpuParams.AsSpan(_dirtyParamsMin, count));
            context.CopyBuffer(staging.Slice(0, byteSize), _paramsBuffer.Slice(byteOffset, byteSize));

            _inFlightParamsDirtyMin = Math.Min(_inFlightParamsDirtyMin, _dirtyParamsMin);
            _inFlightParamsDirtyMax = Math.Max(_inFlightParamsDirtyMax, _dirtyParamsMax);
            _unconfirmedContext = context;
            _unconfirmedFrameId = context.CurrentFrameId;
            _unconfirmedDiscardVersion = context.DiscardVersion;
            _hasUnconfirmedFrame = true;

            _dirtyParamsMin = int.MaxValue;
            _dirtyParamsMax = -1;
        }

        if (_dirtyParticleMax >= _dirtyParticleMin)
        {
            int count = _dirtyParticleMax - _dirtyParticleMin + 1;
            ulong elemSize = (ulong)sizeof(TParticle);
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

    public unsafe void Render<TBuilder>(RenderContext context, in RenderContext.RenderScope render, in TBuilder builder)
        where TBuilder : struct, IDirectPassDataBuilder<TPassData>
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
            TPassData passData = builder.Build(
                particlesView,
                paramsView,
                instanceBaseView.OffsetBy(batch.FirstInstance * (uint)sizeof(GpuInstanceData)));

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

    private void ReconcileFrame(RenderContext context)
    {
        if (!_hasUnconfirmedFrame)
        {
            return;
        }

        RenderContext? unconfirmed = _unconfirmedContext;
        if (unconfirmed != null && unconfirmed.DiscardVersion != _unconfirmedDiscardVersion)
        {
            if (_inFlightParamsDirtyMax >= _inFlightParamsDirtyMin)
            {
                _dirtyParamsMin = Math.Min(_dirtyParamsMin, _inFlightParamsDirtyMin);
                _dirtyParamsMax = Math.Max(_dirtyParamsMax, _inFlightParamsDirtyMax);
            }
            _inFlightParamsDirtyMin = int.MaxValue;
            _inFlightParamsDirtyMax = -1;
            _unconfirmedContext = null;
            _hasUnconfirmedFrame = false;
            return;
        }

        if (!ReferenceEquals(unconfirmed, context) || _unconfirmedFrameId != context.CurrentFrameId)
        {
            _inFlightParamsDirtyMin = int.MaxValue;
            _inFlightParamsDirtyMax = -1;
            _unconfirmedContext = null;
            _hasUnconfirmedFrame = false;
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

        Shader shader = _shaders.Compose(_renderTemplateModule, surfaceModule, ShaderKind.Graphics, $"{_shaderTagPrefix}:{surfaceModule}");
        Material material = ReferenceEquals(asset, _defaultAsset)
            ? shader.CreateMaterial($"{_shaderTagPrefix}:{asset.Name}")
            : asset.CreateMaterial(shader, $"{_shaderTagPrefix}:{asset.Name}", ParticleShaderKeys.Material + ".");
        material.Blend = blend;
        material.DepthStencilState = depth;
        material.Rasterization = RasterizationState.CullNone;

        if (!material.TryGetRootField(ParticleShaderKeys.Pass, out RootField<TPassData> passField))
        {
            throw new InvalidDataException(
                $"Render template '{_renderTemplateModule}' does not declare expected '{ParticleShaderKeys.Pass}' block ({sizeof(TPassData)}B).");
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

        Volatile.Write(ref _depthWriteStyleCount, 0);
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
