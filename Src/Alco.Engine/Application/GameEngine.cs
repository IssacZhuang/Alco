using System;
using System.Threading;
using System.Numerics;
using System.Runtime.CompilerServices;
using Alco.Graphics;
using Alco.Rendering;
using Alco.IO;
using System.Text;
using Alco.Audio;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime;
using Alco.Graphics.LowLevel;


namespace Alco.Engine;

/// <summary>
/// The entry point for the game <br/>
/// The integration of the game loop, base API, view and graphics device
/// </summary>
public partial class GameEngine :
IDisposable
{
    private readonly GameEngineSetting _setting;

    #region  Resources
    private readonly GPUDevice _graphicsDevice;
    private readonly AudioDevice _audioDevice;

    private readonly BuiltInAssets _builtInAssets;
    private readonly AssetSystem _assetSystem;
    private readonly ShaderModuleCatalog _shaderModules;

    private readonly RenderingSystem _renderingSystem;
    private readonly GlyphCache _glyphCache;
    private readonly SvgAtlasCache _svgAtlasCache;
    private readonly ImageUploadQueue _imageUploadQueue;
    private readonly PriorityList<IEngineSystem> _systems = new PriorityList<IEngineSystem>((x, y) => x.Order.CompareTo(y.Order));

    private readonly PngReadbackPipeline _captureReadback;
    private readonly RenderCaptureSystem _renderCaptureSystem;
    private readonly SwapchainCaptureSystem _swapchainCaptureSystem;

    private readonly Platform _platform;
    private readonly Input _input;
    private readonly View _mainView;
    private readonly ViewPresenter _mainPresenter;

    #endregion


    #region  Internal Controllers
    private EngineProfiler _profiler;
    private readonly GameSynchronizationContext _synchronizationContext;
    private readonly JsonSerializerOptions _preferenceSerializerOption;

    #endregion


    #region  State
    private int _mainThreadId = Environment.CurrentManagedThreadId;

    private volatile uint _disposed;


    #endregion


    #region Properties


    /// <summary>
    /// The directory of the game executable
    /// </summary>
    public static string WorkingDirectory
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => AppDomain.CurrentDomain.BaseDirectory;
    }

    /// <summary>
    /// The graphics device of the game<br/>
    /// Which provides the low-level graphics API,<br/>
    /// It is dangerous to use if you not familiar with graphics programming
    /// </summary>
    public GPUDevice GraphicsDevice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _graphicsDevice;
    }

    /// <summary>
    /// The audio device of the game
    /// </summary>
    /// <value></value>
    public AudioDevice AudioDevice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _audioDevice;
    }

    /// <summary>
    /// The platform integration hosting the engine main loop, input, and views.
    /// </summary>
    public Platform Platform
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _platform;
    }

    /// <summary>
    /// The main view singleton of the game
    /// </summary>
    public View MainView
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _mainView;
    }

    /// <summary>
    /// The presenter of the main view: owns the swapchain surface (acquire, present, resize).
    /// </summary>
    public ViewPresenter MainPresenter
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _mainPresenter;
    }

    /// <summary>
    /// The asset manager of the game<br/>
    /// Which provides the asset loading and caching
    /// </summary>
    public AssetSystem AssetSystem
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _assetSystem;
    }

    public BuiltInAssets BuiltInAssets
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _builtInAssets;
    }

    /// <summary>
    /// The input singleton of the game
    /// </summary>
    public Input Input
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _input;
    }

    /// <summary>
    /// The high-level graphics API of the game<br/>
    /// </summary>
    public RenderingSystem RenderingSystem
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _renderingSystem;
    }

    /// <summary>
    /// Gets the shared SDF glyph atlas cache owned by this engine.
    /// </summary>
    public GlyphCache GlyphCache
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _glyphCache;
    }

    /// <summary>
    /// Gets the shared dynamic SVG icon atlas cache owned by this engine.
    /// </summary>
    public SvgAtlasCache SvgAtlasCache
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _svgAtlasCache;
    }

    /// <summary>
    /// Gets the streaming image upload queue pumped each frame by this engine.
    /// </summary>
    public ImageUploadQueue ImageUploadQueue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _imageUploadQueue;
    }

    /// <summary>
    /// The shared PNG readback pipeline behind the capture systems. Pumped by the
    /// engine each update; capture owners register a completion callback when
    /// beginning a read.
    /// </summary>
    public PngReadbackPipeline CaptureReadback
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _captureReadback;
    }

    /// <summary>
    /// The engine-managed render-graph capture system (content chain of the active
    /// render pipeline, ImGui overlay excluded). The host keeps
    /// <see cref="RenderCaptureSystem.ActivePipeline"/> current.
    /// </summary>
    public RenderCaptureSystem RenderCaptureSystem
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _renderCaptureSystem;
    }

    /// <summary>
    /// The engine-managed swapchain capture system (the exact pixels about to be
    /// presented, ImGui overlay included).
    /// </summary>
    public SwapchainCaptureSystem SwapchainCapture
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _swapchainCaptureSystem;
    }

    /// <summary>
    /// Gets the average main-loop frame rate measured from wall-clock frame intervals.
    /// </summary>
    public int FrameRate
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _profiler.FPS;
    }

    /// <summary>
    /// Gets the one-percent-low frame rate calculated from recent wall-clock frame intervals.
    /// </summary>
    public int OnePercentLowFrameRate
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _profiler.OnePercentLowFPS;
    }

    /// <summary>
    /// Gets the average wall-clock duration between main-loop frames, in seconds.
    /// </summary>
    public float FrameTime
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _profiler.FrameTime;
    }

    /// <summary>
    /// Gets the 99th-percentile wall-clock frame duration from recent samples, in seconds.
    /// </summary>
    public float P99FrameTime
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _profiler.P99FrameTime;
    }

    /// <summary>Gets the catalog resolving shader modules across project assets and built-in engine modules.</summary>
    public ShaderModuleCatalog ShaderModules
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _shaderModules;
    }

    /// <summary>Registers subsystem-provided built-in shader modules into the engine's <see cref="ShaderModules"/> catalog.</summary>
    /// <param name="catalog">The shader module catalog to populate.</param>
    protected virtual void RegisterBuiltInShaderModules(ShaderModuleCatalog catalog)
    {
    }

    /// <summary>
    /// Check if the engine is disposed
    /// </summary>
    public bool IsDisposed => _disposed != 0;

    /// <summary>
    /// The setting of the game engine
    /// </summary>
    public GameEngineSetting Setting => _setting;

    /// <summary>
    /// The main thread id of the game engine
    /// </summary>
    public int MainThreadId => _mainThreadId;

    /// <summary>
    /// Check if the current thread is the main thread
    /// </summary>
    public bool IsMainThread => Environment.CurrentManagedThreadId == _mainThreadId;

    #endregion

    /// <summary>
    /// Initializes a new engine instance with the specified settings.
    /// </summary>
    /// <param name="setting">The engine configuration.</param>
    /// <param name="assetSystem">
    /// Asset system to reuse instead of creating a fresh one. Its default file sources, loaders
    /// and hot reloaders are then assumed to be registered already; load results (textures,
    /// materials) are shared with the providing engine. Used to keep config-embedded asset
    /// instances identical to the ones this engine loads.
    /// </param>
    public GameEngine(GameEngineSetting setting, AssetSystem? assetSystem = null)
    {
        _setting = setting;
        _synchronizationContext = new GameSynchronizationContext();
        bool ownsAssetSystem = assetSystem == null;
        _assetSystem = assetSystem ?? new AssetSystem(this, _setting.Assets.IsProfilingEnabled);
        _shaderModules = new ShaderModuleCatalog(_assetSystem);
        RegisterBuiltInShaderModules(_shaderModules);

        bool headless = _setting.Platform is ConsolePlatform || !_setting.HasGPU;
        _graphicsDevice = CreateGraphicsDevice(_setting.Graphics, headless);

        ulong textureHeapBytes = _setting.Graphics.TextureHeapByteCount > 0
            ? _setting.Graphics.TextureHeapByteCount
            : (_setting.HasGPU ? 64ul * 1024 * 1024 : 4ul * 1024 * 1024);
        ulong bufferHeapBytes = _setting.Graphics.BufferHeapByteCount > 0
            ? _setting.Graphics.BufferHeapByteCount
            : (_setting.HasGPU ? 64ul * 1024 * 1024 : 1ul * 1024 * 1024);
        ulong uploadStagingBytes = _setting.Graphics.UploadStagingByteCount > 0
            ? _setting.Graphics.UploadStagingByteCount
            : (_setting.HasGPU ? 16ul * 1024 * 1024 : 1ul * 1024 * 1024);
        _renderingSystem = new RenderingSystem(
            _graphicsDevice,
            textureHeapBytes,
            bufferHeapBytes,
            uploadStagingByteCount: uploadStagingBytes,
            shaderOptions: CreateShaderCompilerOptions());

        _glyphCache = new GlyphCache(_renderingSystem);
        _svgAtlasCache = new SvgAtlasCache(_renderingSystem);
        _imageUploadQueue = new ImageUploadQueue(_renderingSystem);

        _builtInAssets = new BuiltInAssets(_assetSystem, _renderingSystem.Shaders, _shaderModules);

        _audioDevice = CreateAudioDevice(_setting.Audio);

        if (ownsAssetSystem)
        {
            foreach (var fileSource in CreateDefaultFileSources())
            {
                _assetSystem.AddFileSource(fileSource);
            }

            foreach (var assetLoader in CreateDefaultAssetLoaders())
            {
                _assetSystem.RegisterAssetLoader(assetLoader);
            }

            foreach (var assetHotReloader in CreateDefaultAssetHotReloaders())
            {
                _assetSystem.RegisterAssetHotReloader(assetHotReloader);
            }
        }

        _platform = _setting.Platform ?? new Sdl3Platform();
        _platform.TargetFrameRate = _setting.TargetFrameRate;
        _input = _platform.Input;
        _platform.OnAudioDefaultDeviceChanged += () => _audioDevice.NotifyDefaultDeviceChanged();

        _profiler = new EngineProfiler();

        //main view
        _mainView = CreateView(_setting.View);
        _mainPresenter = new ViewPresenter(_mainView, _renderingSystem);

        // Engine-managed capture systems: one shared PNG readback pipeline serves both
        // offscreen render captures and swapchain captures. Headless (no swapchain)
        // swapchain captures fall back to the render-graph chain tail.
        _captureReadback = new PngReadbackPipeline(_graphicsDevice) { EncodingMode = PngEncodeMode.Fast };
        _renderCaptureSystem = new RenderCaptureSystem(this, _captureReadback);
        AddSystem(_renderCaptureSystem);
        _swapchainCaptureSystem = new SwapchainCaptureSystem(this, _captureReadback)
        {
            OffscreenFallback = () => _renderCaptureSystem.RequestCaptureAsync(),
        };
        AddSystem(_swapchainCaptureSystem);

        if (_setting.EnableDebugStats)
        {
            AddSystem(new DebugStatsSystem(this));
        }

        _preferenceSerializerOption = new JsonSerializerOptions
        {
            WriteIndented = true,
            TypeInfoResolver = Setting.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver(),
        };
        foreach (var converter in CreateDefaultJsonConverters())
        {
            _preferenceSerializerOption.Converters.Add(converter);
        }
    }


    #region  Lifecycle

    /// <summary>
    /// Start the main loop of the game
    /// </summary>
    [STAThread]
    public void Run()
    {
        InternalRun();
    }


    /// <summary>
    /// The loop with graphics, which is used for the client
    /// </summary>
    private void InternalRun()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
                Thread.CurrentThread.Priority = ThreadPriority.Highest;
            }
            catch (Exception e)
            {
                Log.Warning("[Set Process Priority Error]", e);
            }
        }


        _mainThreadId = Environment.CurrentManagedThreadId;
        Gpu.SetErrorCallback(OnGpuError);

        _platform.OnTick += ExecuteTickBody;
        _platform.OnUpdate += InternalUpdate;
        InternalStart();
        _platform.RunMainLoop(_setting.RunOnce);
        InternalStop();
    }

    /// <summary>
    /// The start point of the game, which is called before the main loop
    /// </summary>
    protected virtual void OnStart()
    {

    }


    /// <summary>
    /// The game tick, which handles the game logic
    /// </summary>
    /// <param name="delta">The time since last tick</param>
    protected virtual void OnTick(float delta)
    {

    }


    /// <summary>
    /// The frame tick, which handles the frame logic and rendering
    /// </summary>
    /// <param name="delta">The time since last frame</param>
    protected virtual void OnUpdate(float delta)
    {

    }

    /// <summary>
    /// Called when player exit the game
    /// </summary>
    protected virtual void OnStop()
    {

    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExecuteTickBody(float delta)
    {
        using var timing = EngineTimingEventSource.Instance.Begin(isTick: true);
        OnSystemTick(delta);
        try
        {
            OnTick(delta);
        }
        catch (Exception e)
        {
            Log.Error("[Tick Error]", e);
            TryErrorStop();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InternalUpdate(float delta)
    {
        using var timing = EngineTimingEventSource.Instance.Begin(isTick: false);
        _profiler.Update(Stopwatch.GetTimestamp());

        // Reclaim completed GPU uploads and pump budgeted streaming texture uploads before callbacks.
        _renderingSystem.Tick();
        _imageUploadQueue.Pump();

        // Process any callbacks queued for the main thread
        _synchronizationContext.ProcessCallbacks();

        // Pump the shared PNG readback pipeline: delivers finished captures to the
        // capture systems' completion callbacks.
        _captureReadback.Pump();

        _audioDevice.Poll(delta);

        // Acquire the swapchain surface for this frame
        _mainPresenter.BeginFrame();

        OnSystemUpdate(delta);

        try
        {
            OnUpdate(delta);
        }
        catch (Exception e)
        {
            Log.Error("[Update Error]", e);
            TryErrorStop();
        }

        OnSystemEndFrame(delta);

        // Present the frame
        _mainPresenter.EndFrame();
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InternalStart()
    {
        // Install the game's synchronization context on the main thread
        _synchronizationContext.Install();

        try
        {
            OnStart();
        }
        catch (Exception e)
        {
            Log.Error("[Start Error]", e);
            TryErrorStop();
        }

        OnSystemStart();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InternalStop()
    {
        OnSystemStop();

        try
        {
            OnStop();
        }
        catch (Exception e)
        {
            Log.Error("[Stop Error]", e);
        }
    }

    private void TryErrorStop()
    {
        if (_setting.StopWhenError)
        {
            Stop();
        }
    }

    /// <summary>
    /// Stops systems and releases engine resources. Virtual so derived engines can
    /// suppress disposal when their systems must outlive them (e.g. a shared
    /// config-database donor engine); overrides must respect <see cref="IsDisposed"/>.
    /// </summary>
    public virtual void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _graphicsDevice.WaitIdle();
        OnSystemDispose();
        _mainPresenter.Dispose();
        MainView.Close();
        _platform.Dispose();
        _captureReadback.Dispose();
        _imageUploadQueue.Dispose();

        EventOnDispose?.Invoke();
        _svgAtlasCache.Dispose();
        _glyphCache.Dispose();
        _renderingSystem.Dispose();
        _graphicsDevice.Destroy();
        Gpu.SetErrorCallback(null);
        GC.SuppressFinalize(this);
    }

    private void OnSystemStart()
    {
        for (int i = 0; i < _systems.Count; i++)
        {
            try { _systems[i].OnStart(); }
            catch (Exception e) { Log.Error($"Error when start system {_systems[i].GetType().Name}: "); Log.Error(e); TryErrorStop(); }
        }
    }

    private void OnSystemTick(float delta)
    {
        for (int i = 0; i < _systems.Count; i++)
        {
            try { _systems[i].OnTick(delta); }
            catch (Exception e) { Log.Error($"Error when tick system {_systems[i].GetType().Name}: "); Log.Error(e); TryErrorStop(); }
        }
    }

    private void OnSystemUpdate(float delta)
    {
        for (int i = 0; i < _systems.Count; i++)
        {
            try { _systems[i].OnUpdate(delta); }
            catch (Exception e) { Log.Error($"Error when update system {_systems[i].GetType().Name}: "); Log.Error(e); TryErrorStop(); }
        }
    }

    private void OnSystemEndFrame(float deltaTime)
    {
        for (int i = 0; i < _systems.Count; i++)
        {
            try { _systems[i].OnEndFrame(deltaTime); }
            catch (Exception e) { Log.Error($"Error when end frame system {_systems[i].GetType().Name}: "); Log.Error(e); TryErrorStop(); }
        }
    }

    private void OnSystemStop()
    {
        for (int i = 0; i < _systems.Count; i++)
        {
            try { _systems[i].OnStop(); }
            catch (Exception e) { Log.Error($"Error when stop system {_systems[i].GetType().Name}: "); Log.Error(e); TryErrorStop(); }
        }
    }

    private void OnSystemDispose()
    {
        for (int i = 0; i < _systems.Count; i++)
        {
            try { _systems[i].Dispose(); }
            catch (Exception e) { Log.Error($"Error when dispose system {_systems[i].GetType().Name}: "); Log.Error(e); TryErrorStop(); }
        }
    }

    #endregion

    #region API

    /// <summary>
    /// Stop the game engine. This will stop the main loop and dispose all the runtime objects in the end of the frame
    /// </summary>
    public void Stop()
    {
        _platform.StopMainLoop();
    }

    /// <summary>
    /// Registers a system to be driven by the engine lifecycle.
    /// </summary>
    /// <param name="system">The system to add.</param>
    public void AddSystem(IEngineSystem system)
    {
        _systems.Add(system);
    }

    /// <summary>
    /// Attempts to find a registered system of the specified type.
    /// </summary>
    /// <typeparam name="T">The system type to find.</typeparam>
    /// <param name="system">The matching system when found.</param>
    /// <returns>True if a matching system was found; otherwise false.</returns>
    public bool TryGetSystem<T>([NotNullWhen(true)] out T? system)
    {
        for (int i = 0; i < _systems.Count; i++)
        {
            if (_systems[i] is T s)
            {
                system = s;
                return true;
            }
        }
        system = default;
        return false;
    }

    /// <summary>
    /// Forces a full garbage collection, optionally compacting the large object heap.
    /// </summary>
    /// <param name="compactLOH">Whether to compact the large object heap once.</param>
    public static void DoGarbageCollection(bool compactLOH = false)
    {
        if (compactLOH)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.Default;
        }
        else
        {
            GC.Collect();
        }
    }

    /// <summary>
    /// Gets the current memory pressure based on managed heap load thresholds.
    /// </summary>
    /// <returns>The current memory pressure level.</returns>
    public static MemoryPressure GetMemoryPressure()
    {
        GCMemoryInfo gCMemoryInfo = GC.GetGCMemoryInfo();
        if ((double)gCMemoryInfo.MemoryLoadBytes >= (double)gCMemoryInfo.HighMemoryLoadThresholdBytes * 0.9)
        {
            return MemoryPressure.High;
        }
        if ((double)gCMemoryInfo.MemoryLoadBytes >= (double)gCMemoryInfo.HighMemoryLoadThresholdBytes * 0.7)
        {
            return MemoryPressure.Medium;
        }
        return MemoryPressure.Low;
    }

    /// <summary>
    /// Throws an exception if the current thread is not the main thread
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when called from a non-main thread</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ThrowIfNotMainThread()
    {
        if (Environment.CurrentManagedThreadId != _mainThreadId)
        {
            throw new InvalidOperationException($"This operation must be called from the main thread (ID: {_mainThreadId}), but was called from thread ID: {Environment.CurrentManagedThreadId}");
        }
    }

    /// <summary>
    /// Save a preference to the application data folder as JSON
    /// </summary>
    /// <typeparam name="T">The type of the preference value</typeparam>
    /// <param name="applicationName">The name of the application</param>
    /// <param name="key">The preference key</param>
    /// <param name="preference">The preference value to save</param>
    public void SavePreference<T>(string applicationName, string key, T preference) where T : new()
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), applicationName);
            Directory.CreateDirectory(path);
            string filePath = Path.Combine(path, $"{key}.json");

            string json = JsonSerializer.Serialize(preference, _preferenceSerializerOption);
            File.WriteAllText(filePath, json);
        }
        catch (Exception e)
        {
            Log.Error($"Failed to save preference '{key}' for application '{applicationName}': ", e);
        }
    }

    /// <summary>
    /// Get a preference from the application data folder as JSON
    /// </summary>
    /// <typeparam name="T">The type of the preference value</typeparam>
    /// <param name="applicationName">The name of the application</param>
    /// <param name="key">The preference key</param>
    /// <returns>The preference value, or a new instance if not found</returns>
    public T LoadPreference<T>(string applicationName, string key) where T : new()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), applicationName);
        string filePath = Path.Combine(path, $"{key}.json");

        if (!File.Exists(filePath))
        {
            return new T();
        }

        try
        {
            string json = File.ReadAllText(filePath);
            return JsonSerializer.Deserialize<T>(json, _preferenceSerializerOption) ?? new T();
        }
        catch (Exception e)
        {
            // If deserialization fails, log error and return a new instance
            Log.Error($"Failed to load preference '{key}' for application '{applicationName}': ", e);
            return new T();
        }
    }

    #endregion

    [EventSource(Name = "Alco-Engine-Timing")]
    private sealed class EngineTimingEventSource : EventSource
    {
        public static readonly EngineTimingEventSource Instance = new();

        private long _tickSequence;
        private long _updateSequence;

        private EngineTimingEventSource()
        {
        }

        /// <summary>Starts a timing scope if Informational events are enabled.</summary>
        [NonEvent]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public EngineTimingScope Begin(bool isTick)
        {
            if (!IsEnabled(EventLevel.Informational, EventKeywords.None))
            {
                return default;
            }

            long sequence;
            if (isTick)
            {
                sequence = Interlocked.Increment(ref _tickSequence);
                TickBegin(sequence);
            }
            else
            {
                sequence = Interlocked.Increment(ref _updateSequence);
                UpdateBegin(sequence);
            }

            return new EngineTimingScope(sequence, isTick);
        }

        /// <summary>Marks the start of a tick.</summary>
        [Event(1, Level = EventLevel.Informational)]
        public void TickBegin(long sequence) => WriteEvent(1, sequence);

        /// <summary>Marks the end of a tick.</summary>
        [Event(2, Level = EventLevel.Informational)]
        public void TickEnd(long sequence) => WriteEvent(2, sequence);

        /// <summary>Marks the start of an update.</summary>
        [Event(3, Level = EventLevel.Informational)]
        public void UpdateBegin(long sequence) => WriteEvent(3, sequence);

        /// <summary>Marks the end of an update.</summary>
        [Event(4, Level = EventLevel.Informational)]
        public void UpdateEnd(long sequence) => WriteEvent(4, sequence);
    }

    private readonly struct EngineTimingScope(long sequence, bool isTick) : IDisposable
    {
        /// <summary>Writes the matching end marker for an active scope.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (sequence == 0)
            {
                return;
            }

            if (isTick)
            {
                EngineTimingEventSource.Instance.TickEnd(sequence);
            }
            else
            {
                EngineTimingEventSource.Instance.UpdateEnd(sequence);
            }
        }
    }
}
