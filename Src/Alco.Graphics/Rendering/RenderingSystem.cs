// Example-level rendering owner: shared buffer/texture storage, bindless descriptor heaps, and wrapper retirement behind submissions.

using System.Diagnostics;
using Alco.Graphics.LowLevel;

namespace Alco.Graphics;

/// <summary>Policy applied when a material draw encounters an uncached graphics or mesh pipeline.</summary>
public enum PipelineMissPolicy : byte
{
    /// <summary>Compile and cache the pipeline automatically on demand.</summary>
    Create,

    /// <summary>Compile and cache the pipeline on demand and report a nonfatal diagnostic.</summary>
    CreateAndWarn,

    /// <summary>Throw an <see cref="InvalidOperationException"/> without compiling a pipeline.</summary>
    Throw,
}

/// <summary>Snapshot of live GPU resources and backing heap pool usage in a <see cref="RenderingSystem"/>.</summary>
public readonly record struct RenderingMemoryStats(
    uint LiveBuffers,
    uint LiveTextures,
    uint LiveSamplers,
    HeapPoolStatistics CpuBufferPool,
    HeapPoolStatistics GpuBufferPool,
    HeapPoolStatistics TexturePool,
    uint LiveAccelerationStructures = 0);

/// <summary>Owns shared GPU storage and descriptor heaps. Independent resources may be created and reclaimed concurrently.</summary>
/// <remarks>Initialize and destroy with exclusive access; keep the device alive until destruction.</remarks>
public sealed partial class RenderingSystem : IDisposable
{
    private const ulong DefaultUploadStagingByteCount = 16 * 1024 * 1024;

    private readonly GPUDevice _device;
    private readonly HeapPoolDesc _bufferPoolDesc;
    private readonly GPUHeapPool _bufferPool;
    private GPUHeapPool? _gpuBufferPool;
    private GPUHeapPool? _readbackBufferPool;
    private readonly TextureHeapPool _texturePool;
    private GPUTextureDescriptorHeap _textureDescriptors;
    private volatile GPUTextureDescriptorHeap? _boundTextureDescriptors;
    private readonly IStreamingTextureHeap? _streamingHeap;
    private List<GPUTextureDescriptorHeap>? _recordingHeaps;
    private GPUTextureDescriptorHeap? _spareTextureHeap;
    private uint _pendingStreams;
    private readonly GPUSamplerDescriptorHeap _samplerDescriptors;
    private readonly DescriptorSlotAllocator _textureSlots;
    private readonly DescriptorSlotAllocator _samplerSlots;
    private readonly Texture _textureWhite;
    private Texture? _streamingPlaceholder;
    private readonly SharedSamplers _samplers;
    private readonly UploadQueue _uploadQueue;
    private readonly TimelinePoint _uploadTimeline;
    private readonly GPUTimelineSemaphore _frameTimeline;
    private GPUCommandBuffer[] _submitCommands = new GPUCommandBuffer[1];
    private ulong _frameValue;
    private readonly Lock _bufferLock = new();
    private readonly Lock _textureLock = new();
    private readonly Lock _samplerLock = new();
    private readonly Lock _releaseLock = new();
    private readonly Lock _initializationLock = new();
    private readonly Lock _uploadLock = new();
    private readonly Lock _queueZeroSubmitLock = new();
    private readonly Lock _shaderLock = new();
    private readonly ShaderCompilerOptions? _shaderOptions;
    private ShaderSystem? _shaders;
    private readonly List<PendingRelease> _pendingReleases = [];
    private readonly List<PendingCallback> _pendingCallbacks = [];
    private readonly List<Submission> _submissions = [];
    private readonly List<Texture.InitializationState> _initializations = [];
    private readonly List<PendingTextureRelease> _textureReleases = [];
    private readonly List<ActiveRecording> _activeRecordings = [];
    private List<PendingRelease>? _postedReleases;
    private List<UnresolvedRelease>? _unresolvedReleases;
    private List<PendingCallback>? _postedCallbacks;
    private List<UnresolvedCallback>? _unresolvedCallbacks;
    private ulong _submissionValue;
    private ulong _epoch;
    private int _ticking;
    private uint _liveBuffers;
    private uint _liveTextures;
    private uint _liveSamplers;
    private uint _liveAccelerationStructures;
    private byte _pipelineMissPolicy;
    private readonly object _warmupSync = new();
    private readonly Dictionary<WarmUpKey, Task> _pendingWarmups = [];
    private bool _warmupClosed;
    private bool _destroyed;

    /// <summary>Creates growable buffer and texture storage without a total byte budget, and the device's standard bindless descriptor heaps.</summary>
    /// <param name="device">The device; it must outlive this system.</param>
    /// <param name="textureHeapByteCount">The initial texture heap size in bytes; storage grows without moving live textures.</param>
    /// <param name="bufferHeapByteCount">The initial buffer heap size, a positive multiple of 16 bytes; live buffers never move.</param>
    /// <param name="bufferCapacity">The initial buffer allocation metadata capacity, not a live allocation limit.</param>
    /// <param name="uploadStagingByteCount">The upload staging ring capacity in bytes, aligned up to 16 bytes.</param>
    /// <param name="shaderOptions">Optional compiler configuration for <see cref="Shaders"/>; defaults to <see cref="ShaderCompilerOptions.Default"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="uploadStagingByteCount"/> is smaller than the minimum staging alignment.</exception>
    /// <exception cref="GPUException">A system-owned GPU resource could not be created.</exception>
    public RenderingSystem(GPUDevice device, ulong textureHeapByteCount,
        ulong bufferHeapByteCount = 64 * 1024 * 1024, uint bufferCapacity = 1024,
        ulong uploadStagingByteCount = DefaultUploadStagingByteCount,
        ShaderCompilerOptions? shaderOptions = null)
        : this(device, new HeapPoolDesc
        {
            InitialHeapSize = bufferHeapByteCount,
            MaxHeapSize = Math.Max(bufferHeapByteCount, 256UL * 1024 * 1024),
            InitialAllocationCapacity = bufferCapacity,
        }, new HeapPoolDesc
        {
            InitialHeapSize = textureHeapByteCount,
            MaxHeapSize = Math.Max(textureHeapByteCount, 256UL * 1024 * 1024),
        }, uploadStagingByteCount, shaderOptions)
    {
    }

    /// <summary>Creates growable CPU-visible buffer and texture pools with independent budgets and the device's standard bindless descriptor heaps.</summary>
    /// <param name="device">The device; it must outlive this system.</param>
    /// <param name="bufferPool">The buffer storage growth policy and byte budget.</param>
    /// <param name="texturePool">The texture storage growth policy and byte budget, including the default white texture.</param>
    /// <param name="uploadStagingByteCount">The upload staging ring capacity in bytes, aligned up to 16 bytes.</param>
    /// <param name="shaderOptions">Optional compiler configuration for <see cref="Shaders"/>; defaults to <see cref="ShaderCompilerOptions.Default"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="uploadStagingByteCount"/> is smaller than the minimum staging alignment.</exception>
    /// <exception cref="InvalidOperationException">The texture pool budget cannot accommodate the default white texture.</exception>
    /// <exception cref="GPUException">A system-owned GPU resource could not be created.</exception>
    public RenderingSystem(GPUDevice device, in HeapPoolDesc bufferPool, in HeapPoolDesc texturePool,
        ulong uploadStagingByteCount = DefaultUploadStagingByteCount,
        ShaderCompilerOptions? shaderOptions = null)
    {
        Debug.Assert(device != null);
        _shaderOptions = shaderOptions;
        if (uploadStagingByteCount < UploadQueue.Alignment || uploadStagingByteCount > ulong.MaxValue - (UploadQueue.Alignment - 1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(uploadStagingByteCount),
                uploadStagingByteCount,
                $"Upload staging capacity must be at least {UploadQueue.Alignment} bytes.");
        }
        ulong alignedUploadStaging = (uploadStagingByteCount + (UploadQueue.Alignment - 1)) & ~(UploadQueue.Alignment - 1);

        TextureHeapPool textures = new(device, texturePool);
        GPUHeapPool? buffers = null;
        GPUTextureDescriptorHeap? textureDescriptors = null;
        GPUSamplerDescriptorHeap? samplerDescriptors = null;
        UploadQueue? uploadQueue = null;
        Texture? textureWhite = null;
        SharedSamplers? samplers = null;
        try
        {
            buffers = _bufferPool = new GPUHeapPool(device, bufferPool);
            _bufferPoolDesc = bufferPool;
            textureDescriptors = _textureDescriptors = device.CreateTextureDescriptorHeap();
            samplerDescriptors = _samplerDescriptors = device.CreateSamplerDescriptorHeap();

            _device = device;
            _texturePool = textures;
            _streamingHeap = textureDescriptors as IStreamingTextureHeap;
            _textureSlots = new DescriptorSlotAllocator(textureDescriptors.Capacity);
            _samplerSlots = new DescriptorSlotAllocator(samplerDescriptors.Capacity, SharedSamplers.Count);

            unsafe
            {
                uploadQueue = _uploadQueue = new UploadQueue(device, alignedUploadStaging);
                _uploadQueue.SetSubmitCallback(SubmitUploadBatch);
            }
            _uploadTimeline = _uploadQueue.Flush();

            // Descriptor slot 0 retains the default white texture and linear-repeat sampler.
            textureWhite = _textureWhite = CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(1, 1, 1),
                Format = Format.Rgba8Unorm,
                Usage = TextureUsage.Sampled | TextureUsage.TransferDestination,
            });
            UploadTexture(textureWhite, [0xff, 0xff, 0xff, 0xff]);
            samplers = _samplers = new SharedSamplers(this);
            _frameTimeline = device.CreateTimelineSemaphore();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            samplers?.Destroy();
            textureWhite?.DestroyImmediate();
            uploadQueue?.Wait();
            ReclaimTextures();
            uploadQueue?.Destroy();
            samplerDescriptors?.Destroy();
            textureDescriptors?.Destroy();
            buffers?.Destroy();
            textures.Destroy();
            throw;
        }
    }

    internal GPUDevice Device => _device;

    /// <summary>The active hardware backend driving this rendering system.</summary>
    public GraphicsBackend ActiveBackend => _device.ActiveBackend;

    /// <summary>Immutable capabilities reported by the active graphics device.</summary>
    public DeviceCaps Caps => _device.Caps;

    /// <summary>Total bindless texture descriptor heap slot capacity.</summary>
    public uint TextureDescriptorCapacity => _textureDescriptors.Capacity;

    /// <summary>Total bindless sampler descriptor heap slot capacity.</summary>
    public uint SamplerDescriptorCapacity => _samplerDescriptors.Capacity;

    /// <summary>The capacity of the system-owned upload staging ring in bytes.</summary>
    public ulong UploadStagingByteCount => _uploadQueue.Stats.Capacity;

    internal GPUTextureDescriptorHeap TextureDescriptorHeap
    {
        get
        {
            GPUTextureDescriptorHeap? bound = _boundTextureDescriptors;
            if (bound != null)
                return bound;
            lock (_textureLock)
                return _boundTextureDescriptors = _textureDescriptors;
        }
    }

    internal GPUSamplerDescriptorHeap SamplerDescriptorHeap => _samplerDescriptors;

    /// <summary>Whether this rendering system has been disposed.</summary>
    public bool IsDisposed => _destroyed;

    /// <summary>Captures current live GPU resource counts and backing heap pool statistics.</summary>
    /// <returns>A snapshot of active buffers, textures, samplers, and heap pools.</returns>
    public RenderingMemoryStats GetMemoryStats()
    {
        ObjectDisposedException.ThrowIf(_destroyed, this);
        uint liveBuffers;
        HeapPoolStatistics cpuBufferPool;
        HeapPoolStatistics gpuBufferPool;
        lock (_bufferLock)
        {
            liveBuffers = _liveBuffers;
            cpuBufferPool = _bufferPool.GetStatistics();
            gpuBufferPool = _gpuBufferPool?.GetStatistics() ?? default;
        }
        uint liveTextures;
        HeapPoolStatistics texturePool;
        lock (_textureLock)
        {
            liveTextures = _liveTextures;
            texturePool = _texturePool.GetStatistics();
        }
        uint liveSamplers;
        lock (_samplerLock)
            liveSamplers = _liveSamplers;
        return new RenderingMemoryStats(liveBuffers, liveTextures, liveSamplers, cpuBufferPool, gpuBufferPool, texturePool,
            Volatile.Read(ref _liveAccelerationStructures));
    }

    /// <summary>Reports whether <paramref name="texture"/> is non-null, undisposed, and owned by this system.</summary>
    /// <param name="texture">The texture to test.</param>
    /// <returns><see langword="true"/> when the texture belongs to this live rendering system.</returns>
    public bool OwnsTexture(Texture texture) =>
        !_destroyed && texture != null && !texture.IsDisposed && ReferenceEquals(texture.System, this);

    /// <summary>Reports whether <paramref name="format"/> supports <paramref name="usage"/> on this device.</summary>
    /// <param name="format">The pixel format.</param>
    /// <param name="usage">The intended texture usage flags.</param>
    /// <returns><see langword="true"/> when supported.</returns>
    public bool SupportsTextureFormat(Format format, TextureUsage usage) => _device.SupportsTextureFormat(format, usage);

    /// <summary>Blocks until all submitted GPU work finishes, then reclaims completed deferred disposals.</summary>
    public void WaitIdle()
    {
        ObjectDisposedException.ThrowIf(_destroyed, this);
        _device.WaitIdle();
        Tick();
    }

    /// <summary>The default white 1x1 texture; its contents are prepared with the system's automatic initialization.</summary>
    public Texture TextureWhite
    {
        get
        {
            Debug.Assert(!_destroyed);
            return _textureWhite;
        }
    }

    /// <summary>The system-owned linear-repeat sampler bound to unbound material sampler fields; do not destroy it.</summary>
    public Sampler SamplerDefault
    {
        get
        {
            Debug.Assert(!_destroyed);
            return _samplers.LinearRepeat;
        }
    }

    /// <summary>The system-owned shared sampler bank in fixed slots of <see cref="SamplerDescriptorHeap"/>.</summary>
    public SharedSamplers Samplers
    {
        get
        {
            Debug.Assert(!_destroyed);
            return _samplers;
        }
    }

    /// <summary>The lazily initialized primary shader system owning a <see cref="ShaderCompiler"/> and interned shaders.</summary>
    public ShaderSystem Shaders
    {
        get
        {
            Debug.Assert(!_destroyed);
            ShaderSystem? existing = Volatile.Read(ref _shaders);
            if (existing != null)
                return existing;
            lock (_shaderLock)
            {
                _shaders ??= new ShaderSystem(this, _shaderOptions);
                return _shaders;
            }
        }
    }

    /// <summary>Controls how <see cref="RenderContext"/> handles uncached graphics or mesh pipelines during draw recording.</summary>
    public PipelineMissPolicy PipelineMissPolicy
    {
        get => (PipelineMissPolicy)Volatile.Read(ref _pipelineMissPolicy);
        set => Volatile.Write(ref _pipelineMissPolicy, (byte)value);
    }

    /// <summary>Creates an isolated shader system with custom compiler options for scoped tests or tools; normal rendering uses <see cref="Shaders"/>.</summary>
    /// <param name="options">Optional compiler search paths, defines, virtual file resolver, and cache settings.</param>
    /// <returns>A caller-owned <see cref="ShaderSystem"/>; dispose it before destroying this rendering system.</returns>
    public ShaderSystem CreateShaderSystem(ShaderCompilerOptions? options = null)
    {
        Debug.Assert(!_destroyed);
        return new ShaderSystem(this, options);
    }

    /// <summary>Copies CPU pixel data into system-owned staging and queues its texture upload on queue zero.</summary>
    /// <param name="texture">The destination texture created with <see cref="TextureUsage.TransferDestination"/>.</param>
    /// <param name="source">The region data including pitch padding; copied before this method returns.</param>
    /// <param name="copy">The destination mip, slices, region, and source memory pitches; default writes full mip zero.</param>
    /// <param name="moreDataPending">Keep deferred sampling active until the last strip of the last mip is queued.</param>
    public void UploadTexture(Texture texture, ReadOnlySpan<byte> source, in TextureCopyDesc copy = default, bool moreDataPending = false)
    {
        ArgumentNullException.ThrowIfNull(texture);
        ObjectDisposedException.ThrowIf(_destroyed, this);
        ObjectDisposedException.ThrowIf(texture.IsDisposed, texture);
        if (texture.System != this)
            throw new ArgumentException("The texture does not belong to this rendering system.", nameof(texture));
        if ((texture.Desc.Usage & TextureUsage.TransferDestination) == 0)
            throw new InvalidOperationException("Texture must be created with TextureUsage.TransferDestination to receive uploads.");
        if (source.IsEmpty)
            return;

        lock (_uploadLock)
        {
            TimelinePoint previousCompletion;
            bool needsInit;
            lock (_initializationLock)
            {
                previousCompletion = texture.Initialization.Completion;
                needsInit = texture.Initialization.Index >= 0;
                if (needsInit)
                    RemoveInitialization(texture.Initialization);
                // Guard against ReleaseTexture freeing the backing allocation while TextureUpload tiles or waits.
                texture.Initialization.Completion = new TimelinePoint
                {
                    Semaphore = _uploadTimeline.Semaphore,
                    Value = ulong.MaxValue,
                };
            }

            UploadQueueStats before = _uploadQueue.Stats;
            try
            {
                if (needsInit)
                    _uploadQueue.InitializeTexture(texture.LowLevelTexture);
                TextureUpload.UploadTexture(_uploadQueue, texture.LowLevelTexture, texture.Desc, source, copy);
                if (texture.Initialization.SamplingDeferred && !moreDataPending)
                {
                    if (_streamingHeap != null)
                        _streamingHeap.Publish(_uploadQueue, texture.SampledIndex);
                    else
                        PublishCpuDescriptor(texture);
                    texture.Initialization.SamplingDeferred = false;
                }
            }
            finally
            {
                UploadQueueStats after = _uploadQueue.Stats;
                TimelinePoint completion = after.Submissions != before.Submissions || after.PendingOperations != before.PendingOperations
                    ? new TimelinePoint
                    {
                        Semaphore = _uploadTimeline.Semaphore,
                        Value = after.PendingOperations > 0 ? after.Submissions + 1 : after.Submissions,
                    }
                    : previousCompletion;
                lock (_initializationLock)
                {
                    texture.Initialization.Completion = completion;
                }
            }
        }
    }

    /// <summary>Synchronously reads a texture region into tightly packed CPU memory on queue zero.</summary>
    /// <param name="texture">The source texture created with <see cref="TextureUsage.TransferSource"/>.</param>
    /// <param name="destination">The CPU destination buffer large enough for the tightly packed region bytes.</param>
    /// <param name="copy">The source region to read back; defaults to full mip zero.</param>
    public unsafe void ReadTexture(Texture texture, Span<byte> destination, in TextureCopyDesc copy = default)
    {
        ArgumentNullException.ThrowIfNull(texture);
        ObjectDisposedException.ThrowIf(_destroyed, this);
        ObjectDisposedException.ThrowIf(texture.IsDisposed, texture);
        if (texture.System != this)
            throw new ArgumentException("The texture does not belong to this rendering system.", nameof(texture));
        if ((texture.Desc.Usage & TextureUsage.TransferSource) == 0)
            throw new InvalidOperationException("Texture must be created with TextureUsage.TransferSource to be read back.");

        TextureDesc desc = texture.Desc;
        if (copy.MipLevel >= desc.MipLevels)
            throw new ArgumentOutOfRangeException(nameof(copy), copy.MipLevel, "Mip level exceeds the texture mip count.");

        TextureFormatInfo format = Gpu.GetTextureFormatInfo(desc.Format);
        Extent3D blocks = TextureUpload.GetRegionBlocks(desc, copy, format, out TextureCopyDesc region);
        ulong byteCount = (ulong)blocks.X * blocks.Y * blocks.Z * format.BytesPerBlock;
        if (byteCount == 0)
            return;
        if ((ulong)destination.Length < byteCount)
            throw new ArgumentException(
                $"Destination buffer ({destination.Length} bytes) is smaller than the texture region ({byteCount} bytes).",
                nameof(destination));

        FlushUploads();

        GPUHeap readback = default;
        GPUCommandPool? pool = null;
        GPUTimelineSemaphore? timeline = null;
        try
        {
            readback = _device.CreateGPUHeap(byteCount, MemoryType.Readback);
            pool = _device.CreateCommandPool(0);
            timeline = _device.CreateTimelineSemaphore();
            GPUCommandBuffer commands = pool.BeginCommands();
            commands.Barrier(
                Stage.AllCommands,
                Access.ShaderRead | Access.ShaderWrite | Access.ColorWrite | Access.DepthStencilWrite | Access.TransferWrite,
                Stage.Transfer,
                Access.TransferRead);
            commands.CopyTextureToMemory(texture.LowLevelTexture, readback.Range.GPURange, region);
            commands.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
            commands.EndCommands();
            TimelinePoint completion = new() { Semaphore = timeline, Value = 1 };
            lock (_queueZeroSubmitLock)
            {
                _device.Submit(new SubmitDesc { Commands = [commands], Completion = completion });
            }
            completion.Wait();

            new ReadOnlySpan<byte>(readback.Range.Cpu, checked((int)byteCount)).CopyTo(destination);
        }
        finally
        {
            timeline?.Destroy();
            pool?.Destroy();
            readback.Destroy();
        }
    }

    /// <summary>Synchronously reads a buffer range into CPU memory on queue zero.</summary>
    /// <param name="buffer">The source buffer belonging to this rendering system.</param>
    /// <param name="destination">The CPU destination span; its length selects the byte count copied.</param>
    /// <param name="byteOffset">The source byte offset within <paramref name="buffer"/>.</param>
    public unsafe void ReadBuffer(Buffer buffer, Span<byte> destination, ulong byteOffset = 0)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ObjectDisposedException.ThrowIf(_destroyed, this);
        ObjectDisposedException.ThrowIf(buffer.IsDisposed, buffer);
        if (buffer.System != this)
            throw new ArgumentException("The buffer does not belong to this rendering system.", nameof(buffer));
        if (byteOffset > buffer.SizeBytes)
            throw new ArgumentOutOfRangeException(nameof(byteOffset), byteOffset, "Byte offset exceeds buffer capacity.");
        ulong byteCount = (ulong)destination.Length;
        if (byteCount > buffer.SizeBytes - byteOffset)
            throw new ArgumentException(
                $"Requested read ({byteCount} bytes at offset {byteOffset}) exceeds buffer size ({buffer.SizeBytes} bytes).",
                nameof(destination));
        if (byteCount == 0)
            return;

        GPUHeap readback = default;
        GPUCommandPool? pool = null;
        GPUTimelineSemaphore? timeline = null;
        try
        {
            readback = _device.CreateGPUHeap(byteCount, MemoryType.Readback);
            pool = _device.CreateCommandPool(0);
            timeline = _device.CreateTimelineSemaphore();
            GPUCommandBuffer commands = pool.BeginCommands();
            commands.Barrier(
                Stage.AllCommands,
                Access.ShaderWrite | Access.TransferWrite,
                Stage.Transfer,
                Access.TransferRead);
            commands.CopyMemory(buffer.LowLevelRange.Slice(byteOffset, byteCount), readback.Range.GPURange);
            commands.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
            commands.EndCommands();
            TimelinePoint completion = new() { Semaphore = timeline, Value = 1 };
            lock (_queueZeroSubmitLock)
            {
                _device.Submit(new SubmitDesc { Commands = [commands], Completion = completion });
            }
            completion.Wait();

            new ReadOnlySpan<byte>(readback.Range.Cpu, checked((int)byteCount)).CopyTo(destination);
        }
        finally
        {
            timeline?.Destroy();
            pool?.Destroy();
            readback.Destroy();
        }
    }

    /// <summary>Submits pending texture initializations and system-queued uploads on queue zero; serialize this with other submissions to that queue.</summary>
    /// <exception cref="GPUException">Upload command recording could not begin.</exception>
    public void FlushUploads() => FlushUploadsInternal();

    /// <summary>Submits pending texture initializations and system-queued uploads on queue zero; serialize this with other submissions to that queue.</summary>
    /// <exception cref="GPUException">Initialization command recording could not begin.</exception>
    public void FlushInitializations() => FlushUploadsInternal();

    internal TimelinePoint FlushUploadsInternal()
    {
        Debug.Assert(!_destroyed);
        lock (_uploadLock)
        {
            DrainInitializationsLocked();
            _uploadQueue.Reclaim();
            return _uploadQueue.Flush();
        }
    }

    /// <summary>Ends and submits active frames in the given order without presenting or waiting for GPU completion.</summary>
    /// <param name="contexts">A nonempty list of distinct contexts from this system, each recording with no open scope.</param>
    /// <remarks>Serialize access to the contexts and with other submissions on queue zero.</remarks>
    /// <exception cref="GPUException">Initialization command recording could not begin.</exception>
    public void Submit(scoped ReadOnlySpan<RenderContext> contexts)
    {
        Debug.Assert(!contexts.IsEmpty);
        SubmitPrepared(contexts, null, default, PrepareSubmission());
    }

    internal TimelinePoint SubmitInternal(scoped ReadOnlySpan<RenderContext> contexts, scoped ReadOnlySpan<TimelinePoint> waits = default)
    {
        Debug.Assert(!contexts.IsEmpty);
        return SubmitPrepared(contexts, null, waits, PrepareSubmission());
    }

    internal TimelinePoint SubmitAndPresentInternal(scoped ReadOnlySpan<RenderContext> contexts, GPUSwapchain swapchain,
        scoped ReadOnlySpan<TimelinePoint> waits = default)
    {
        Debug.Assert(!contexts.IsEmpty && swapchain != null);
        return SubmitPrepared(contexts, swapchain, waits, PrepareSubmission());
    }

    // Complete fallible texture initialization and queued uploads before associating a readback with the next signal.
    internal TimelinePoint PrepareSubmission()
    {
        FlushUploadsInternal();
        return new TimelinePoint { Semaphore = _frameTimeline, Value = _frameValue + 1 };
    }

    internal TimelinePoint SubmitPrepared(scoped ReadOnlySpan<RenderContext> contexts, GPUSwapchain? swapchain,
        scoped ReadOnlySpan<TimelinePoint> waits, TimelinePoint completion)
    {
        Debug.Assert(!_destroyed && !contexts.IsEmpty && completion.Semaphore == _frameTimeline && completion.Value == _frameValue + 1);
        if (_submitCommands.Length < contexts.Length)
            _submitCommands = new GPUCommandBuffer[contexts.Length];
        Span<GPUCommandBuffer> commands = _submitCommands.AsSpan(0, contexts.Length);
        try
        {
            for (int index = 0; index < contexts.Length; ++index)
            {
                RenderContext context = contexts[index];
                Debug.Assert(context != null && context.System == this);
                commands[index] = context.EndRecording();
            }
            SubmitDesc desc = new() { Commands = commands, Waits = waits, Completion = completion };
            lock (_queueZeroSubmitLock)
            {
                if (swapchain == null)
                    _device.Submit(desc);
                else
                    _device.SubmitAndPresent(desc, swapchain);
            }
        }
        finally
        {
            commands.Clear();
        }

        _frameValue = completion.Value;
        ulong submissionValue = OnSubmitted(completion, contexts);
        foreach (RenderContext context in contexts)
            context.RegisterSubmission(completion, submissionValue);
        return completion;
    }

    private unsafe void SubmitUploadBatch(void* context, GPUDevice device, GPUCommandBuffer commands, TimelinePoint completion, uint queueIndex)
    {
        lock (_queueZeroSubmitLock)
            device.Submit(new SubmitDesc { Commands = [commands], Completion = completion }, queueIndex);
    }

    private void DrainInitializationsLocked()
    {
        while (true)
        {
            Texture.InitializationState? state;
            TimelinePoint previousCompletion;
            lock (_initializationLock)
            {
                if (_initializations.Count == 0)
                    return;
                state = _initializations[^1];
                previousCompletion = state.Completion;
                RemoveInitialization(state);
                state.Completion = new TimelinePoint
                {
                    Semaphore = _uploadTimeline.Semaphore,
                    Value = ulong.MaxValue,
                };
            }

            UploadQueueStats before = _uploadQueue.Stats;
            try
            {
                _uploadQueue.InitializeTexture(state.Texture);
            }
            finally
            {
                UploadQueueStats after = _uploadQueue.Stats;
                TimelinePoint completion = after.Submissions != before.Submissions || after.PendingOperations != before.PendingOperations
                    ? new TimelinePoint
                    {
                        Semaphore = _uploadTimeline.Semaphore,
                        Value = after.PendingOperations > 0 ? after.Submissions + 1 : after.Submissions,
                    }
                    : previousCompletion;
                lock (_initializationLock)
                {
                    state.Completion = completion;
                }
            }
        }
    }

    private void RemoveInitialization(Texture.InitializationState state)
    {
        int index = state.Index;
        Texture.InitializationState last = _initializations[^1];
        _initializations[index] = last;
        last.Index = index;
        _initializations.RemoveAt(_initializations.Count - 1);
        state.Index = -1;
    }

    /// <summary>Allocates nonmoving CPU-visible buffer storage; its contents are initially undefined.</summary>
    /// <param name="byteCount">The positive capacity in bytes.</param>
    /// <returns>The buffer; destroy it after its final GPU use, or let collection reclaim it through <see cref="Tick"/>.</returns>
    /// <exception cref="InvalidOperationException">The buffer pool budget is exhausted.</exception>
    /// <exception cref="GPUException">A backing heap could not be created.</exception>
    public Buffer CreateBuffer(ulong byteCount) => CreateBuffer(byteCount, MemoryType.CpuVisible);

    /// <summary>Allocates nonmoving buffer storage of the requested memory visibility; its contents are initially undefined.</summary>
    /// <param name="byteCount">The positive capacity in bytes.</param>
    /// <param name="memory">The memory type (<see cref="MemoryType.CpuVisible"/>, <see cref="MemoryType.GpuOnly"/>, or <see cref="MemoryType.Readback"/>).</param>
    /// <returns>The buffer; destroy it after its final GPU use, or let collection reclaim it through <see cref="Tick"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="memory"/> is not supported for pooled buffers.</exception>
    /// <exception cref="InvalidOperationException">The buffer pool budget is exhausted.</exception>
    /// <exception cref="GPUException">A backing heap could not be created.</exception>
    public Buffer CreateBuffer(ulong byteCount, MemoryType memory)
    {
        Debug.Assert(!_destroyed && byteCount != 0);
        if (memory is not (MemoryType.CpuVisible or MemoryType.GpuOnly or MemoryType.Readback))
            throw new ArgumentOutOfRangeException(nameof(memory), memory, "Only CpuVisible, GpuOnly, and Readback buffers are supported.");

        bool retried = false;
        while (true)
        {
            lock (_bufferLock)
            {
                GPUHeapPool pool = memory switch
                {
                    MemoryType.GpuOnly => _gpuBufferPool ??= new GPUHeapPool(_device, _bufferPoolDesc, MemoryType.GpuOnly),
                    MemoryType.Readback => _readbackBufferPool ??= new GPUHeapPool(_device, _bufferPoolDesc, MemoryType.Readback),
                    _ => _bufferPool,
                };
                HeapAllocation<byte> allocation = pool.Allocate(byteCount);
                if (allocation.Range.SizeBytes != 0)
                {
                    ++_liveBuffers;
                    return new Buffer(this, allocation, memory);
                }
            }
            if (retried)
                throw new InvalidOperationException("The rendering system's buffer pool budget is exhausted.");
            retried = true;
            Tick();
        }
    }

    /// <summary>Allocates nonmoving buffer storage and immediately copies the source into it.</summary>
    /// <typeparam name="T">The unmanaged source element type.</typeparam>
    /// <param name="source">The nonempty initial contents; the source may be released when this method returns.</param>
    /// <returns>The initialized buffer.</returns>
    /// <exception cref="InvalidOperationException">The buffer pool budget is exhausted.</exception>
    /// <exception cref="GPUException">A backing heap could not be created.</exception>
    public unsafe Buffer CreateBuffer<T>(ReadOnlySpan<T> source) where T : unmanaged
    {
        Debug.Assert(!source.IsEmpty);
        Buffer buffer = CreateBuffer((ulong)source.Length * (ulong)sizeof(T));
        buffer.SetData(source);
        return buffer;
    }

    private void WriteNewDescriptor(uint index, GPUTexture texture, TextureDescriptorType type, TextureDescriptorDesc desc,
        uint placeholder = Texture.NoIndex)
    {
        if (placeholder != Texture.NoIndex && _streamingHeap == null)
            _textureDescriptors.CopyTextureDescriptors(placeholder, _textureDescriptors, index, 1);
        else
        {
            _textureDescriptors.WriteTextureDescriptor(index, texture, type, desc);
            if (placeholder != Texture.NoIndex)
                _streamingHeap!.SetPlaceholder(index, placeholder);
        }

        // An open pass may still use an older heap and acquire a newly created texture.
        if (_recordingHeaps != null)
            foreach (GPUTextureDescriptorHeap heap in _recordingHeaps)
                _textureDescriptors.CopyTextureDescriptors(index, heap, index, 1);
    }

    private void PublishCpuDescriptor(Texture texture)
    {
        lock (_textureLock)
        {
            if (_boundTextureDescriptors != null)
                PrepareWritableHeap(texture.BirthEpoch);
            _textureDescriptors.WriteTextureDescriptor(texture.SampledIndex, texture.LowLevelTexture,
                TextureDescriptorType.Sampled, new TextureDescriptorDesc());
            EndCpuStream();
        }
    }

    // CPU-only heaps cannot overwrite a slot referenced by an earlier frame. All publications
    // until the next bind share one writable version, including across upload queue flushes.
    private void PrepareWritableHeap(ulong birthEpoch)
    {
        lock (_releaseLock)
        {
            if (_activeRecordings.Count == 0)
            {
                // Older submissions cannot reference a slot created since the last recording.
                if (birthEpoch == _epoch)
                    return;
                PruneCompletedSubmissionsLocked();
                if (_submissions.Count == 0)
                {
                    _boundTextureDescriptors = null;
                    return;
                }
            }
        }

        ForkTextureHeap();
    }

    private void ForkTextureHeap()
    {
        GPUTextureDescriptorHeap previous = _textureDescriptors;
        GPUTextureDescriptorHeap next = _spareTextureHeap ?? _device.CreateTextureDescriptorHeap();
        _spareTextureHeap = null;
        previous.CopyTextureDescriptors(0, next, 0, _textureSlots.HighWaterMark);
        _textureDescriptors = next;
        lock (_releaseLock)
        {
            _boundTextureDescriptors = null;
            if (_activeRecordings.Count != 0)
                (_recordingHeaps ??= []).Add(previous);
        }
        Defer(() => RecycleTextureHeap(previous));
    }

    private void RecycleTextureHeap(GPUTextureDescriptorHeap heap)
    {
        lock (_textureLock)
        {
            _recordingHeaps?.Remove(heap);
            if (_pendingStreams != 0 && _spareTextureHeap == null)
                _spareTextureHeap = heap;
            else
                heap.Destroy();
        }
    }

    private void EndCpuStream()
    {
        if (--_pendingStreams == 0)
        {
            _spareTextureHeap?.Destroy();
            _spareTextureHeap = null;
        }
    }

    private Texture GetStreamingPlaceholder()
    {
        Texture? existing = Volatile.Read(ref _streamingPlaceholder);
        if (existing != null)
            return existing;

        lock (_uploadLock)
        {
            if (_streamingPlaceholder != null)
                return _streamingPlaceholder;

            Texture texture = CreateTexture(new TextureDesc { Usage = TextureUsage.Sampled | TextureUsage.TransferDestination });
            try
            {
                UploadTexture(texture, [0, 0, 0, 0]);
                Volatile.Write(ref _streamingPlaceholder, texture);
                return texture;
            }
            catch
            {
                texture.Dispose();
                throw;
            }
        }
    }

    /// <summary>Places a texture with full-chain sampled and per-mip storage descriptors; context frames submit its initialization automatically.</summary>
    /// <param name="desc">The texture description; Sampled allocates one slot and Storage allocates one slot per mip.</param>
    /// <param name="deferSampling">Sample transparent black at the default sampled slot of a streamed 2D image until its final <see cref="UploadTexture"/>.</param>
    /// <returns>The texture wrapper; dispose it after use or let collection reclaim it through <see cref="Tick"/>.</returns>
    /// <exception cref="InvalidOperationException">The texture pool budget or descriptor heap is exhausted, or texture requirements are unsupported.
    /// </exception>
    /// <exception cref="GPUException">The texture or a backing heap could not be created.</exception>
    public Texture CreateTexture(in TextureDesc desc, bool deferSampling = false)
    {
        Debug.Assert(!_destroyed);
        bool deferred = deferSampling && (desc.Usage & TextureUsage.Sampled) != 0 && ActiveBackend != GraphicsBackend.NoGPU;
        uint placeholderIndex = deferred ? GetStreamingPlaceholder().SampledIndex : Texture.NoIndex;
        bool retried = false;
        while (true)
        {
            PlacedTexture allocation = default;
            uint sampledIndex = Texture.NoIndex;
            uint storageIndex = Texture.NoIndex;
            uint[]? storageMipIndices = null;
            string? exhaustionError = null;
            lock (_textureLock)
            {
                bool sampled = (desc.Usage & TextureUsage.Sampled) != 0;
                bool storage = (desc.Usage & TextureUsage.Storage) != 0;
                uint[]? storageMips = storage && desc.MipLevels > 1 ? new uint[(int)desc.MipLevels - 1] : null;
                Span<uint> storageMipSlots = storageMips;
                int allocatedStorageMipCount = 0;
                try
                {
                    if (sampled)
                    {
                        sampledIndex = _textureSlots.Allocate();
                        if (sampledIndex == Texture.NoIndex)
                            exhaustionError = "The rendering system's texture descriptor heap is exhausted.";
                    }
                    if (exhaustionError == null && storage)
                    {
                        storageIndex = _textureSlots.Allocate();
                        if (storageIndex == Texture.NoIndex)
                            exhaustionError = "The rendering system's texture descriptor heap is exhausted.";
                        while (exhaustionError == null && allocatedStorageMipCount < storageMipSlots.Length)
                        {
                            uint mipSlot = _textureSlots.Allocate();
                            if (mipSlot == Texture.NoIndex)
                            {
                                exhaustionError = "The rendering system's texture descriptor heap is exhausted.";
                                break;
                            }
                            storageMipSlots[allocatedStorageMipCount++] = mipSlot;
                        }
                    }
                    if (exhaustionError == null)
                    {
                        allocation = _texturePool.Allocate(desc);
                        if (allocation.Texture == null)
                            exhaustionError = "The rendering system's texture pool budget is exhausted or the texture requirements are unsupported.";
                    }

                    if (exhaustionError != null)
                    {
                        if (sampledIndex != Texture.NoIndex)
                            _textureSlots.Free(sampledIndex);
                        if (storageIndex != Texture.NoIndex)
                            _textureSlots.Free(storageIndex);
                        for (int index = 0; index < allocatedStorageMipCount; ++index)
                            _textureSlots.Free(storageMipSlots[index]);
                    }
                    else
                    {
                        if (sampled)
                            WriteNewDescriptor(sampledIndex, allocation.Texture!, TextureDescriptorType.Sampled, new TextureDescriptorDesc(), placeholderIndex);
                        if (storage)
                        {
                            TextureDescriptorDesc descriptor = new() { MipCount = 1 };
                            WriteNewDescriptor(storageIndex, allocation.Texture!, TextureDescriptorType.Storage, descriptor);
                            for (int index = 0; index < storageMipSlots.Length; ++index)
                            {
                                descriptor = new TextureDescriptorDesc { BaseMip = (uint)index + 1, MipCount = 1 };
                                WriteNewDescriptor(storageMipSlots[index], allocation.Texture!, TextureDescriptorType.Storage, descriptor);
                            }
                        }

                        if (deferred && _streamingHeap == null)
                            ++_pendingStreams;
                        storageMipIndices = storageMips;
                        ++_liveTextures;
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    if (sampledIndex != Texture.NoIndex)
                        _textureSlots.Free(sampledIndex);
                    if (storageIndex != Texture.NoIndex)
                        _textureSlots.Free(storageIndex);
                    for (int index = 0; index < allocatedStorageMipCount; ++index)
                        _textureSlots.Free(storageMipSlots[index]);
                    _texturePool.Free(ref allocation);
                    throw;
                }
            }
            if (exhaustionError == null)
            {
                Texture texture = new(this, desc, allocation, sampledIndex, storageIndex, storageMipIndices);
                texture.Initialization.SamplingDeferred = deferred;
                lock (_initializationLock)
                {
                    texture.Initialization.Index = _initializations.Count;
                    _initializations.Add(texture.Initialization);
                }
                return texture;
            }
            if (retried)
                throw new InvalidOperationException(exhaustionError);
            retried = true;
            Tick();
        }
    }

    /// <summary>Writes a sampler descriptor and returns its heap-backed wrapper.</summary>
    /// <param name="desc">The sampler description.</param>
    /// <returns>The sampler wrapper; dispose it after use or let collection reclaim it through <see cref="Tick"/>.</returns>
    /// <exception cref="InvalidOperationException">The sampler descriptor heap is exhausted.</exception>
    public Sampler CreateSampler(in SamplerDesc desc)
    {
        Debug.Assert(!_destroyed);
        bool retried = false;
        while (true)
        {
            lock (_samplerLock)
            {
                uint index = _samplerSlots.Allocate();
                if (index != Texture.NoIndex)
                {
                    try
                    {
                        return CreateSampler(index, desc);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        _samplerSlots.Free(index);
                        throw;
                    }
                }
            }
            if (retried)
                throw new InvalidOperationException("The rendering system's sampler descriptor heap is exhausted.");
            retried = true;
            Tick();
        }
    }

    internal Sampler CreateSampler(uint index, in SamplerDesc desc)
    {
        _samplerDescriptors.WriteSamplerDescriptor(index, desc);
        ++_liveSamplers;
        return new Sampler(this, desc, index);
    }

    /// <summary>Reclaims disposed and finalized wrappers after their registered uses and overlapping recordings complete; also called by <see cref="RenderContext.BeginFrame"/>.</summary>
    /// <remarks>Disposed resources alive during an active <see cref="RenderContext"/> recording retire automatically after that frame completes or is discarded.</remarks>
    public void Tick()
    {
        Debug.Assert(!_destroyed);
        if (Interlocked.CompareExchange(ref _ticking, 1, 0) != 0)
            return;
        try
        {
            if (_uploadLock.TryEnter())
            {
                try
                {
                    _uploadQueue.Reclaim();
                }
                finally
                {
                    _uploadLock.Exit();
                }
            }
            ReclaimTextures();
            ulong completedValue;
            lock (_releaseLock)
            {
                DrainUnresolvedLocked();
                DrainPostedLocked();
                completedValue = _submissionValue;
                int pending = 0;
                for (int index = 0; index < _submissions.Count; ++index)
                {
                    Submission entry = _submissions[index];
                    bool completed = Completed(entry.Point);
                    if (!completed)
                    {
                        completedValue = Math.Min(completedValue, entry.Value - 1);
                        _submissions[pending++] = entry;
                    }
                }
                _submissions.RemoveRange(pending, _submissions.Count - pending);
            }
            int keep = 0;
            for (int index = 0; index < _pendingReleases.Count; ++index)
            {
                PendingRelease entry = _pendingReleases[index];
                if (entry.RetireValue <= completedValue)
                    entry.Target.Reclaim();
                else
                    _pendingReleases[keep++] = entry;
            }
            _pendingReleases.RemoveRange(keep, _pendingReleases.Count - keep);

            int keepCallbacks = 0;
            for (int index = 0; index < _pendingCallbacks.Count; ++index)
            {
                PendingCallback entry = _pendingCallbacks[index];
                if (entry.RetireValue <= completedValue)
                    entry.Callback();
                else
                    _pendingCallbacks[keepCallbacks++] = entry;
            }
            _pendingCallbacks.RemoveRange(keepCallbacks, _pendingCallbacks.Count - keepCallbacks);
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    /// <summary>Schedules <paramref name="action"/> to execute after all currently recording or submitted GPU work completes.</summary>
    /// <param name="action">The callback to invoke once the GPU reaches a safe retirement point.</param>
    public void Defer(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(_destroyed, this);

        bool runNow = false;
        lock (_releaseLock)
        {
            PruneCompletedSubmissionsLocked();
            if (!_destroyed && _submissions.Count == 0 && _activeRecordings.Count == 0)
            {
                runNow = true;
            }
            else if (_activeRecordings.Count > 0)
            {
                _unresolvedCallbacks ??= [];
                _unresolvedCallbacks.Add(new UnresolvedCallback
                {
                    DeathEpoch = Volatile.Read(ref _epoch),
                    RetireValue = _submissionValue,
                    Callback = action,
                });
            }
            else
            {
                _postedCallbacks ??= [];
                _postedCallbacks.Add(new PendingCallback { RetireValue = _submissionValue, Callback = action });
            }
        }
        if (runNow)
            action();
    }

    /// <summary>Schedules <paramref name="resource"/> to be disposed after all currently recording or submitted GPU work completes.</summary>
    /// <param name="resource">The resource to dispose, or null for no operation.</param>
    public void DeferDispose(IDisposable? resource)
    {
        if (resource == null)
            return;
        if (resource is RenderingResource renderingResource)
        {
            renderingResource.Dispose();
            return;
        }
        Defer(resource.Dispose);
    }

    /// <summary>Reclaims all deferred resources and callbacks after draining warmups and destroys owned heaps and descriptor storage.</summary>
    public void Dispose()
    {
        if (_destroyed)
            return;
        DrainWarmUps();
        _shaders?.Dispose();
        _shaders = null;
        // The device is idle here: reclaim every finalized/disposed wrapper and callback without waiting on the timeline.
        ReclaimAllPostedReleases();
        lock (_releaseLock)
            _submissions.Clear();
        _samplers.Destroy();
        _streamingPlaceholder?.DestroyImmediate();
        _textureWhite.DestroyImmediate();
        ReclaimAllPostedReleases();
        for (int pass = 0; pass < 2 && (_liveBuffers != 0 || _liveTextures != 0 || _liveSamplers != 0 || _liveAccelerationStructures != 0); ++pass)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            ReclaimAllPostedReleases();
        }
        _frameTimeline.Destroy();
        _uploadQueue.Destroy();
        Debug.Assert(
            _liveBuffers == 0 && _liveTextures == 0 && _liveSamplers == 0 && _liveAccelerationStructures == 0,
            $"Leaked GPU resources on RenderingSystem.Dispose: buffers={_liveBuffers}, textures={_liveTextures}, samplers={_liveSamplers}, accelerationStructures={_liveAccelerationStructures}");
        _samplerDescriptors.Destroy();
        _textureDescriptors.Destroy();
        _texturePool.Destroy();
        _readbackBufferPool?.Destroy();
        _gpuBufferPool?.Destroy();
        _bufferPool.Destroy();
        _destroyed = true;
    }

    /// <summary>Legacy alias for <see cref="Dispose"/>.</summary>
    [Obsolete("Use Dispose() instead.")]
    public void Destroy() => Dispose();

    private void ReclaimAllPostedReleases()
    {
        while (true)
        {
            int releaseCount;
            int callbackCount;
            lock (_releaseLock)
            {
                if (_unresolvedReleases != null)
                {
                    foreach (UnresolvedRelease entry in _unresolvedReleases)
                        _pendingReleases.Add(new PendingRelease { RetireValue = entry.RetireValue, Target = entry.Target });
                    _unresolvedReleases.Clear();
                }
                if (_postedReleases != null)
                {
                    foreach (PendingRelease entry in _postedReleases)
                        _pendingReleases.Add(entry);
                    _postedReleases.Clear();
                }
                if (_unresolvedCallbacks != null)
                {
                    foreach (UnresolvedCallback entry in _unresolvedCallbacks)
                        _pendingCallbacks.Add(new PendingCallback { RetireValue = entry.RetireValue, Callback = entry.Callback });
                    _unresolvedCallbacks.Clear();
                }
                if (_postedCallbacks != null)
                {
                    foreach (PendingCallback entry in _postedCallbacks)
                        _pendingCallbacks.Add(entry);
                    _postedCallbacks.Clear();
                }
                _activeRecordings.Clear();
                releaseCount = _pendingReleases.Count;
                callbackCount = _pendingCallbacks.Count;
            }
            if (releaseCount == 0 && callbackCount == 0)
                break;

            if (releaseCount > 0)
            {
                for (int index = 0; index < releaseCount; ++index)
                    _pendingReleases[index].Target.Reclaim();
                _pendingReleases.RemoveRange(0, releaseCount);
            }
            if (callbackCount > 0)
            {
                for (int index = 0; index < callbackCount; ++index)
                    _pendingCallbacks[index].Callback();
                _pendingCallbacks.RemoveRange(0, callbackCount);
            }
        }
        _uploadQueue.Wait();
        ReclaimTextures();
    }

    private void DrainUnresolvedLocked()
    {
        if (_unresolvedReleases != null && _unresolvedReleases.Count > 0)
        {
            int unresolvedKeep = 0;
            for (int index = 0; index < _unresolvedReleases.Count; ++index)
            {
                UnresolvedRelease entry = _unresolvedReleases[index];
                if (!HasOverlappingActiveRecordingLocked(entry.BirthEpoch, entry.DeathEpoch))
                    _pendingReleases.Add(new PendingRelease { RetireValue = entry.RetireValue, Target = entry.Target });
                else
                    _unresolvedReleases[unresolvedKeep++] = entry;
            }
            _unresolvedReleases.RemoveRange(unresolvedKeep, _unresolvedReleases.Count - unresolvedKeep);
        }
        if (_unresolvedCallbacks != null && _unresolvedCallbacks.Count > 0)
        {
            int unresolvedKeep = 0;
            for (int index = 0; index < _unresolvedCallbacks.Count; ++index)
            {
                UnresolvedCallback entry = _unresolvedCallbacks[index];
                if (!HasOverlappingActiveRecordingLocked(0, entry.DeathEpoch))
                    _pendingCallbacks.Add(new PendingCallback { RetireValue = entry.RetireValue, Callback = entry.Callback });
                else
                    _unresolvedCallbacks[unresolvedKeep++] = entry;
            }
            _unresolvedCallbacks.RemoveRange(unresolvedKeep, _unresolvedCallbacks.Count - unresolvedKeep);
        }
    }

    private void DrainPostedLocked()
    {
        if (_postedReleases != null && _postedReleases.Count > 0)
        {
            foreach (PendingRelease entry in _postedReleases)
                _pendingReleases.Add(entry);
            _postedReleases.Clear();
        }
        if (_postedCallbacks != null && _postedCallbacks.Count > 0)
        {
            foreach (PendingCallback entry in _postedCallbacks)
                _pendingCallbacks.Add(entry);
            _postedCallbacks.Clear();
        }
    }

    private void PruneCompletedSubmissionsLocked()
    {
        int pending = 0;
        for (int index = 0; index < _submissions.Count; ++index)
        {
            Submission entry = _submissions[index];
            if (!Completed(entry.Point))
                _submissions[pending++] = entry;
        }
        if (pending < _submissions.Count)
            _submissions.RemoveRange(pending, _submissions.Count - pending);
    }

    internal ulong ReadEpoch() => Volatile.Read(ref _epoch);

    internal ulong OnBeginRecording()
    {
        lock (_releaseLock)
        {
            ulong beginEpoch = Interlocked.Increment(ref _epoch);
            _activeRecordings.Add(new ActiveRecording
            {
                Id = beginEpoch,
                BeginEpoch = beginEpoch,
                EndEpoch = ulong.MaxValue,
            });
            return beginEpoch;
        }
    }

    internal void OnEndRecording(ulong recordingId)
    {
        if (recordingId == 0)
            return;
        lock (_releaseLock)
        {
            ulong endEpoch = Interlocked.Increment(ref _epoch);
            for (int index = 0; index < _activeRecordings.Count; ++index)
            {
                ActiveRecording entry = _activeRecordings[index];
                if (entry.Id != recordingId)
                    continue;
                entry.EndEpoch = endEpoch;
                _activeRecordings[index] = entry;
                return;
            }
        }
    }

    internal void OnDiscardRecording(ulong recordingId)
    {
        if (recordingId == 0)
            return;
        lock (_releaseLock)
        {
            RemoveActiveRecordingLocked(recordingId, out _);
        }
    }

    internal void RetireResource(RenderingResource resource)
    {
        bool releaseNow = false;
        lock (_releaseLock)
        {
            if (resource is RenderContext abandoned)
            {
                ulong recordingId = abandoned.DetachActiveRecording();
                if (recordingId != 0)
                    RemoveActiveRecordingLocked(recordingId, out _);
            }
            PruneCompletedSubmissionsLocked();
            ulong deathEpoch = Volatile.Read(ref _epoch);
            ulong birthEpoch = resource.BirthEpoch;
            bool overlapsRecording = HasOverlappingActiveRecordingLocked(birthEpoch, deathEpoch);
            if (!_destroyed && _submissions.Count == 0 && !overlapsRecording)
            {
                releaseNow = true;
            }
            else if (overlapsRecording)
            {
                _unresolvedReleases ??= [];
                _unresolvedReleases.Add(new UnresolvedRelease
                {
                    BirthEpoch = birthEpoch,
                    DeathEpoch = deathEpoch,
                    RetireValue = _submissionValue,
                    Target = resource,
                });
            }
            else
            {
                _postedReleases ??= [];
                _postedReleases.Add(new PendingRelease { RetireValue = _submissionValue, Target = resource });
            }
        }
        if (releaseNow)
            resource.Reclaim();
    }

    internal void PostReleaseFromFinalizer(RenderingResource resource)
    {
        lock (_releaseLock)
        {
            // Detach an abandoned recording context before testing overlap so it cannot block its own retirement.
            if (resource is RenderContext abandoned)
            {
                ulong recordingId = abandoned.DetachActiveRecording();
                if (recordingId != 0)
                    RemoveActiveRecordingLocked(recordingId, out _);
            }
            ulong deathEpoch = Volatile.Read(ref _epoch);
            ulong birthEpoch = resource.BirthEpoch;
            if (HasOverlappingActiveRecordingLocked(birthEpoch, deathEpoch))
            {
                _unresolvedReleases ??= [];
                _unresolvedReleases.Add(new UnresolvedRelease
                {
                    BirthEpoch = birthEpoch,
                    DeathEpoch = deathEpoch,
                    RetireValue = _submissionValue,
                    Target = resource,
                });
                return;
            }
            _postedReleases ??= [];
            _postedReleases.Add(new PendingRelease { RetireValue = _submissionValue, Target = resource });
        }
    }

    internal ulong OnSubmitted(TimelinePoint completion, ulong recordingId)
    {
        lock (_releaseLock)
        {
            ulong value = ++_submissionValue;
            _submissions.Add(new Submission { Value = value, Point = completion });
            if (recordingId != 0 && RemoveActiveRecordingLocked(recordingId, out ActiveRecording recording))
                ApplySubmissionToUnresolvedLocked(in recording, value);
            return value;
        }
    }

    private ulong OnSubmitted(TimelinePoint completion, scoped ReadOnlySpan<RenderContext> contexts)
    {
        lock (_releaseLock)
        {
            ulong value = ++_submissionValue;
            _submissions.Add(new Submission { Value = value, Point = completion });
            for (int index = 0; index < contexts.Length; ++index)
            {
                ulong recordingId = contexts[index].DetachActiveRecording();
                if (recordingId != 0 && RemoveActiveRecordingLocked(recordingId, out ActiveRecording recording))
                    ApplySubmissionToUnresolvedLocked(in recording, value);
            }
            return value;
        }
    }

    private static bool Overlaps(in ActiveRecording recording, ulong birthEpoch, ulong deathEpoch) =>
        recording.BeginEpoch <= deathEpoch && birthEpoch < recording.EndEpoch;

    private bool HasOverlappingActiveRecordingLocked(ulong birthEpoch, ulong deathEpoch)
    {
        for (int index = 0; index < _activeRecordings.Count; ++index)
        {
            ActiveRecording recording = _activeRecordings[index];
            if (Overlaps(in recording, birthEpoch, deathEpoch))
                return true;
        }
        return false;
    }

    private bool RemoveActiveRecordingLocked(ulong recordingId, out ActiveRecording removed)
    {
        for (int index = 0; index < _activeRecordings.Count; ++index)
        {
            ActiveRecording entry = _activeRecordings[index];
            if (entry.Id != recordingId)
                continue;
            removed = entry;
            _activeRecordings[index] = _activeRecordings[^1];
            _activeRecordings.RemoveAt(_activeRecordings.Count - 1);
            return true;
        }
        removed = default;
        return false;
    }

    private void ApplySubmissionToUnresolvedLocked(in ActiveRecording recording, ulong submissionValue)
    {
        if (_unresolvedReleases != null)
        {
            for (int index = 0; index < _unresolvedReleases.Count; ++index)
            {
                UnresolvedRelease entry = _unresolvedReleases[index];
                if (Overlaps(in recording, entry.BirthEpoch, entry.DeathEpoch) && entry.RetireValue < submissionValue)
                {
                    entry.RetireValue = submissionValue;
                    _unresolvedReleases[index] = entry;
                }
            }
        }
        if (_unresolvedCallbacks != null)
        {
            for (int index = 0; index < _unresolvedCallbacks.Count; ++index)
            {
                UnresolvedCallback entry = _unresolvedCallbacks[index];
                if (Overlaps(in recording, 0, entry.DeathEpoch) && entry.RetireValue < submissionValue)
                {
                    entry.RetireValue = submissionValue;
                    _unresolvedCallbacks[index] = entry;
                }
            }
        }
    }

    internal void OnCompleted(ulong value)
    {
        if (value == 0)
            return;
        lock (_releaseLock)
        {
            for (int index = 0; index < _submissions.Count; ++index)
            {
                Submission entry = _submissions[index];
                if (entry.Value != value)
                    continue;
                _submissions[index] = _submissions[^1];
                _submissions.RemoveAt(_submissions.Count - 1);
                return;
            }
        }
    }

    internal void ReleaseBuffer(HeapAllocation<byte> allocation, MemoryType memory)
    {
        lock (_bufferLock)
        {
            Debug.Assert(!_destroyed && _liveBuffers != 0);
            GPUHeapPool pool = memory switch
            {
                MemoryType.GpuOnly => _gpuBufferPool!,
                MemoryType.Readback => _readbackBufferPool!,
                _ => _bufferPool,
            };
            pool.Free(allocation);
            --_liveBuffers;
        }
    }

    internal uint GetOrCreateAlternateSampledIndex(Texture texture, Format viewFormat)
    {
        if ((texture.Desc.Usage & TextureUsage.Sampled) == 0)
            throw new InvalidOperationException("Texture must be created with TextureUsage.Sampled.");
        if (!texture.Desc.MutableFormat)
            throw new InvalidOperationException("Alternate texture view formats require TextureDesc.MutableFormat.");

        bool retried = false;
        while (true)
        {
            lock (_textureLock)
            {
                Debug.Assert(!_destroyed && !texture.IsDisposed);
                if (texture.AlternateSampledViews != null)
                {
                    for (int index = 0; index < texture.AlternateSampledViews.Count; ++index)
                    {
                        if (texture.AlternateSampledViews[index].Format == viewFormat)
                            return texture.AlternateSampledViews[index].Slot;
                    }
                }

                uint slot = _textureSlots.Allocate();
                if (slot != Texture.NoIndex)
                {
                    try
                    {
                        WriteNewDescriptor(
                            slot,
                            texture.LowLevelTexture,
                            TextureDescriptorType.Sampled,
                            new TextureDescriptorDesc { Format = viewFormat });
                        texture.AlternateSampledViews ??= [];
                        texture.AlternateSampledViews.Add((viewFormat, slot));
                        return slot;
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        _textureSlots.Free(slot);
                        throw;
                    }
                }
            }
            if (retried)
                throw new InvalidOperationException("The rendering system's texture descriptor heap is exhausted.");
            retried = true;
            Tick();
        }
    }

    internal void ReleaseTexture(ref PlacedTexture allocation, uint sampledIndex, uint storageIndex, uint[]? storageMipIndices,
        uint[]? alternateSampledIndices, Texture.InitializationState initialization)
    {
        lock (_initializationLock)
        {
            if (initialization.Index >= 0)
                RemoveInitialization(initialization);
            if (!Completed(initialization.Completion))
            {
                _textureReleases.Add(new PendingTextureRelease
                {
                    Allocation = allocation,
                    SampledIndex = sampledIndex,
                    StorageIndex = storageIndex,
                    StorageMipIndices = storageMipIndices,
                    AlternateSampledIndices = alternateSampledIndices,
                    Initialization = initialization,
                });
                allocation = default;
                return;
            }
        }
        FreeTexture(ref allocation, sampledIndex, storageIndex, storageMipIndices, alternateSampledIndices, initialization);
    }

    private void ReclaimTextures()
    {
        lock (_initializationLock)
        {
            int keep = 0;
            for (int index = 0; index < _textureReleases.Count; ++index)
            {
                PendingTextureRelease entry = _textureReleases[index];
                if (Completed(entry.Initialization.Completion))
                    FreeTexture(ref entry.Allocation, entry.SampledIndex, entry.StorageIndex, entry.StorageMipIndices, entry.AlternateSampledIndices, entry.Initialization);
                else
                    _textureReleases[keep++] = entry;
            }
            _textureReleases.RemoveRange(keep, _textureReleases.Count - keep);
        }
    }

    private void FreeTexture(ref PlacedTexture allocation, uint sampledIndex, uint storageIndex, ReadOnlySpan<uint> storageMipIndices,
        ReadOnlySpan<uint> alternateSampledIndices, Texture.InitializationState initialization)
    {
        lock (_textureLock)
        {
            Debug.Assert(!_destroyed && _liveTextures != 0 && allocation.Texture != null);
            if (initialization.SamplingDeferred && _streamingHeap == null)
                EndCpuStream();
            if (sampledIndex != Texture.NoIndex)
                _textureSlots.Free(sampledIndex);
            if (storageIndex != Texture.NoIndex)
                _textureSlots.Free(storageIndex);
            foreach (uint index in storageMipIndices)
                _textureSlots.Free(index);
            foreach (uint index in alternateSampledIndices)
                _textureSlots.Free(index);
            _texturePool.Free(ref allocation);
            --_liveTextures;
        }
    }

    internal void ReleaseSampler(uint index)
    {
        lock (_samplerLock)
        {
            Debug.Assert(!_destroyed && _liveSamplers != 0);
            if (index >= SharedSamplers.Count)
                _samplerSlots.Free(index);
            --_liveSamplers;
        }
    }

    private static bool Completed(TimelinePoint point)
    {
        return point.Semaphore == null || point.Semaphore.CompletedValue >= point.Value;
    }

    private struct Submission
    {
        internal ulong Value;
        internal TimelinePoint Point;
    }

    private struct PendingTextureRelease
    {
        internal PlacedTexture Allocation;
        internal uint SampledIndex;
        internal uint StorageIndex;
        internal uint[]? StorageMipIndices;
        internal uint[]? AlternateSampledIndices;
        internal Texture.InitializationState Initialization;
    }

    private struct PendingRelease
    {
        public ulong RetireValue;
        public RenderingResource Target;
    }

    private struct ActiveRecording
    {
        internal ulong Id;
        internal ulong BeginEpoch;
        internal ulong EndEpoch;
    }

    private struct UnresolvedRelease
    {
        internal ulong BirthEpoch;
        internal ulong DeathEpoch;
        internal ulong RetireValue;
        internal RenderingResource Target;
    }

    private struct PendingCallback
    {
        public ulong RetireValue;
        public Action Callback;
    }

    private struct UnresolvedCallback
    {
        internal ulong DeathEpoch;
        internal ulong RetireValue;
        internal Action Callback;
    }

    // LIFO free list over a monotonically growing range: slots are recycled only after the wrapper is destroyed.
    private sealed class DescriptorSlotAllocator
    {
        private readonly uint[] _freeIndices;
        private uint _freeCount;
        private uint _nextIndex;

        internal uint HighWaterMark => _nextIndex;

        internal DescriptorSlotAllocator(uint capacity, uint firstIndex = 0)
        {
            Debug.Assert(firstIndex <= capacity);
            _freeIndices = new uint[(int)capacity];
            _nextIndex = firstIndex;
        }

        internal uint Allocate()
        {
            if (_freeCount != 0)
                return _freeIndices[--_freeCount];
            if (_nextIndex == (uint)_freeIndices.Length)
                return Texture.NoIndex;
            return _nextIndex++;
        }

        internal void Free(uint index)
        {
            Debug.Assert(index < _nextIndex && _freeCount < (uint)_freeIndices.Length);
            _freeIndices[_freeCount++] = index;
        }
    }

    internal Task EnqueueShaderWarmUp(Shader shader, ShaderVariant? variant, string[]? normalizedSpecializations,
        in PipelineState state, in PipelineStateKey stateKey, in RenderPassSignature pass, in DepthStencilState depthStencil)
    {
        if (shader.Kind == ShaderKind.Compute)
            throw new InvalidOperationException($"Compute shader '{shader.Name}' has no raster pipeline.");
        if (shader.IsDisposed || Volatile.Read(ref _warmupClosed))
            return Task.CompletedTask;

        ulong depthStencilKey = _device.ActiveBackend == GraphicsBackend.Dx12
            ? D3D12Pso.DepthStencilKey(in depthStencil, pass.DepthFormat != Format.Undefined, pass.StencilFormat != Format.Undefined)
            : 0;
        if (IsPipelineWarmed(variant, in pass, in stateKey, depthStencilKey))
            return Task.CompletedTask;

        WarmUpKey key = new(shader, variant?.Specializations ?? normalizedSpecializations!, stateKey, pass, depthStencilKey);
        lock (_warmupSync)
        {
            if (_warmupClosed || shader.IsDisposed)
                return Task.CompletedTask;
            if (_pendingWarmups.TryGetValue(key, out Task? pending))
                return pending;
            if (IsPipelineWarmed(variant, in pass, in stateKey, depthStencilKey))
                return Task.CompletedTask;

            TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            WarmUpWorkItem item = new(this, key, variant, normalizedSpecializations, in state, in depthStencil, completion);
            _pendingWarmups.Add(key, completion.Task);
            try
            {
                ThreadPool.UnsafeQueueUserWorkItem(item, preferLocal: false);
            }
            catch
            {
                _pendingWarmups.Remove(key);
                throw;
            }
            return completion.Task;
        }
    }

    private static bool IsPipelineWarmed(ShaderVariant? variant, in RenderPassSignature pass, in PipelineStateKey stateKey, ulong depthStencilKey)
    {
        GPUPipeline? pipeline = variant?.TryGetCachedPipeline(in pass, in stateKey);
        return pipeline != null && (depthStencilKey == 0 || pipeline is D3D12Pso d3d12 && d3d12.HasDepthStencilVariants(depthStencilKey));
    }

    private void CompleteWarmUp(WarmUpKey key, TaskCompletionSource completion, Exception? failure)
    {
        lock (_warmupSync)
        {
            _pendingWarmups.Remove(key);
            if (failure != null)
                completion.SetException(failure);
            else
                completion.SetResult();
            if (_pendingWarmups.Count == 0)
                Monitor.PulseAll(_warmupSync);
        }
    }

    private void DrainWarmUps()
    {
        lock (_warmupSync)
        {
            Volatile.Write(ref _warmupClosed, true);
            while (_pendingWarmups.Count > 0)
                Monitor.Wait(_warmupSync);
        }
    }

    private readonly record struct WarmUpKey(Shader Shader, IReadOnlyList<string> Specializations,
        PipelineStateKey StateKey, RenderPassSignature Pass, ulong DepthStencilKey)
    {
        /// <inheritdoc />
        public bool Equals(WarmUpKey other)
        {
            if (Shader != other.Shader || !StateKey.Equals(other.StateKey) || !Pass.Equals(other.Pass) ||
                DepthStencilKey != other.DepthStencilKey || Specializations.Count != other.Specializations.Count)
                return false;
            for (int index = 0; index < Specializations.Count; ++index)
            {
                if (Specializations[index] != other.Specializations[index])
                    return false;
            }
            return true;
        }

        /// <inheritdoc />
        public override int GetHashCode()
        {
            HashCode hash = new();
            hash.Add(Shader);
            hash.Add(StateKey);
            hash.Add(Pass);
            hash.Add(DepthStencilKey);
            for (int index = 0; index < Specializations.Count; ++index)
                hash.Add(Specializations[index]);
            return hash.ToHashCode();
        }
    }

    private sealed class WarmUpWorkItem : IThreadPoolWorkItem
    {
        private readonly RenderingSystem _system;
        private readonly WarmUpKey _key;
        private readonly ShaderVariant? _variant;
        private readonly string[]? _specializations;
        private readonly PipelineState _state;
        private readonly DepthStencilState _depthStencil;
        private readonly TaskCompletionSource _completion;

        public WarmUpWorkItem(RenderingSystem system, WarmUpKey key, ShaderVariant? variant, string[]? specializations,
            in PipelineState state, in DepthStencilState depthStencil, TaskCompletionSource completion)
        {
            _system = system;
            _key = key;
            _variant = variant;
            _specializations = specializations;
            _state = state;
            _depthStencil = depthStencil;
            _completion = completion;
        }

        /// <inheritdoc />
        public void Execute()
        {
            Exception? failure = null;
            try
            {
                if (Volatile.Read(ref _system._warmupClosed))
                    return;
                ShaderVariant? variant = _variant ?? _key.Shader.TryGetOrCompileVariant(_specializations!);
                variant?.WarmUpPipelineCore(in _state, _key.StateKey, _key.Pass, _depthStencil, _key.DepthStencilKey != 0);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                _system.CompleteWarmUp(_key, _completion, failure);
            }
        }
    }
}
