using System.Numerics;
using Alco.Graphics;
using Alco.Rendering;
using GpuBuffer = Alco.Graphics.Buffer;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private RenderContext? _context;
    private ulong _recordedFrame;
    private ulong _recordedDiscardVersion;
    private World3DCamera _recordedCamera;
    private World3DView _recordedView;
    private World3DView? _submittedView;
    private bool _recordingSucceeded;
    private RGNode_AutoExposure? _autoExposureNode;

    /// <summary>Gets the histogram-based automatic exposure configuration for this scene.</summary>
    public World3DAutoExposureSettings AutoExposure { get; } = new();

    /// <summary>Gets the recorded automatic exposure status and latest async telemetry for the latest frame.</summary>
    public World3DAutoExposureStats LastRecordedAutoExposure { get; private set; }

    /// <summary>Gets the latest async 256-bin log2 luminance histogram weights when telemetry is enabled.</summary>
    public ReadOnlySpan<uint> LastAutoExposureHistogram =>
        _autoExposureNode != null ? _autoExposureNode.LastHistogram : ReadOnlySpan<uint>.Empty;

    /// <summary>Enables per-pass GPU timestamp collection when the backend supports it.</summary>
    public bool GpuProfilingEnabled
    {
        get => _graph.ProfilingEnabled;
        set
        {
            _graph.ProfilingEnabled = value;
            if (value)
                _graph.MaxTimestampPasses = 128;
        }
    }

    /// <summary>Gets the render-context frame ID of the latest timestamp result, or zero when unavailable.</summary>
    public ulong GpuPassReportFrame => _graph.CompletedGpuFrameId;

    /// <summary>Gets the timestamped pass names and durations for <see cref="GpuPassReportFrame"/>.</summary>
    public ReadOnlySpan<RenderGraphPassReport> GpuPassReports => _graph.CompletedGpuPasses;

    /// <summary>Forces the next rendered frame to snap immediately to the metered exposure without temporal lag.</summary>
    public void ResetAutoExposure() => _autoExposureNode?.Reset();

    /// <summary>Synchronously reads the latest GPU automatic exposure state from the last submitted world frame.</summary>
    /// <param name="state">Receives the GPU exposure state on success.</param>
    /// <returns>True when a submitted GPU world frame with initialized exposure state was available.</returns>
    public bool TryReadAutoExposureState(out AutoExposureState state)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        state = default;
        if (_context == null || _context.IsDisposed || _context.CurrentFrameId != 0 || _system.ActiveBackend == GraphicsBackend.NoGPU)
            return false;
        ReconcileFrame();
        if (!_submittedWorld || _autoExposureNode == null || !_autoExposureNode.TryReadState(out state))
            return false;
        LastRecordedAutoExposure = new World3DAutoExposureStats(
            AutoExposure.Enabled && LightingDebugView == World3DLightingDebugView.None,
            true,
            state.Exposure,
            state.AdaptedEV,
            state.TargetEV,
            state.AverageLuminance);
        return true;
    }

    private void UpdateAutoExposureStats(bool active)
    {
        if (_autoExposureNode != null && _autoExposureNode.HasTelemetry)
        {
            AutoExposureState s = _autoExposureNode.LastState;
            LastRecordedAutoExposure = new World3DAutoExposureStats(
                active,
                true,
                s.Exposure,
                s.AdaptedEV,
                s.TargetEV,
                s.AverageLuminance);
        }
        else
        {
            LastRecordedAutoExposure = new World3DAutoExposureStats(active, false, 1f, 0f, 0f, 0f);
        }
    }

    private void BuildRenderGraph()
    {
        RenderChain chain = new();
        RGNode_AutoExposure autoExposure = new(_system, chain, name: "World3D.AutoExposure");
        _autoExposureNode = autoExposure;
        RGNode_Bloom bloom = new(_system, chain, name: "World3D.Bloom")
        {
            Threshold = 1.0f,
            ExposureProvider = _ => AutoExposure.ExposureAwareBloom ? autoExposure.OutputBuffer : default,
        };
        RGNode_Tonemap tonemap = new(_system, chain, name: "World3D.Tonemap")
        {
            Operator = TonemapType.ACES,
            ExposureProvider = _ => autoExposure.OutputBuffer,
        };
        RGNode_FXAA fxaa = new(_system, _ => chain.Current, name: "World3D.FXAA");

        _graph.Use(new SyncNode(_gpu))
            .Use(new ClearNode(this))
            .Use(new GeometryPasses(this))
            .Use(new VolumetricCloudsPreNode(this));
        _lightingPipeline.RegisterPreLightingNodes(_graph, chain);
        _graph.Use(new VolumetricCloudsPostNode(this, chain))
            .Use(new VolumetricLightNode(this, chain));
        _lightingPipeline.RegisterPostAtmosphereNodes(_graph, chain);
        _graph.Use(new ForwardPasses(this, chain))
            .Use(new PostProcessConfigureNode(this, autoExposure, bloom, tonemap, fxaa))
            .Use(autoExposure).Use(bloom).Use(tonemap).Use(fxaa);
    }

    /// <summary>Records incremental scene updates and writes color and motion vectors when rendering the world.</summary>
    /// <param name="context">The same active render context for every frame, recording on queue zero.</param>
    /// <param name="camera">The primary view's double-position camera.</param>
    /// <param name="viewport">The headless viewport size; a valid output supplies its own size.</param>
    /// <param name="view">Receives the frame's camera-relative view.</param>
    /// <param name="output">An optional color output target.</param>
    /// <param name="outputFinalUsage">The output's next usage outside the graph.</param>
    /// <param name="renderWorld">Whether to render instead of only synchronizing and clearing the output.</param>
    /// <param name="deltaTime">Elapsed frame time in seconds for temporal GI convergence.</param>
    /// <param name="motionVectors">Optional caller-owned RG16Float destination matching the color output size, with color-attachment and sampled usage.
    /// If omitted, the graph allocates the target. Both store previous-minus-current UV displacement for opaque and cutout surfaces.</param>
    /// <returns>Whether the camera and targets were valid and the frame was recorded.</returns>
    /// <remarks>Call after BeginFrame, then submit or discard before editing the scene. Discard the frame if recording throws.</remarks>
    public bool TryRecordFrame(RenderContext context, in World3DCamera camera, Extent2D viewport, out World3DView view,
        RenderGraphTarget output = default, RGUsage outputFinalUsage = RGUsage.None, bool renderWorld = true,
        float deltaTime = 1f / 60f, Texture? motionVectors = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(context.IsDisposed, context);
        if (context.CurrentFrameId == 0 || (_context != null && !ReferenceEquals(_context, context)))
            throw new InvalidOperationException("World3D requires a single active render context for its submission stream.");
        BeginEdit();
        if (output.IsValid)
            viewport = output.Extent;
        view = default;
        if (motionVectors != null && (!output.IsValid || !renderWorld || ReferenceEquals(output.Texture, motionVectors) ||
            !IsMotionTargetValid(motionVectors, viewport)))
            return false;
        if (!World3DView.TryCreate(camera, viewport, _submittedView?.OriginAnchorCell, out view))
            return false;
        if (!_graph.Viewport.Equals(viewport))
            _graph.Resize(viewport);

        _context = context;
        _recordedFrame = context.CurrentFrameId;
        _recordedDiscardVersion = context.DiscardVersion;
        _recordedCamera = camera;
        _recordedView = view;
        _recordedWorld = output.IsValid && renderWorld;
        _recordedMotionTarget = motionVectors;
        _gpu.ResetJobs();
        LastRecordedSync = default;
        LastRecordedDraws = default;
        LastRecordedOcclusion = default;
        ulong geometryBytes = PrepareGeometryCopies(context);
        PrepareOcclusion(context, viewport);
        PrepareVolumetricClouds(context, in camera, viewport, in view, deltaTime);
        PrepareGeometryPasses(context);
        _lightingPipeline.PrepareFrame(context, in camera, viewport, in view, deltaTime);
        PrepareVolumetricLight(viewport, in camera);
        PrepareForwardPasses(context);
        _gpu.PrepareTables(context);
        _graph.Execute(context, output, deltaTime, outputFinalUsage: outputFinalUsage);
        UpdateAutoExposureStats(_recordedWorld && AutoExposure.Enabled && LightingDebugView == World3DLightingDebugView.None);
        _recordingSucceeded = true;
        LastRecordedSync = new World3DSceneSyncStats(geometryBytes, _gpu.GeometryPatches, _gpu.MaterialPatches,
            _gpu.InstancePatches, _gpu.InitializedTablePages) { LocalLightPatches = _gpu.LocalLightPatches };
        return true;
    }

    private void ReconcileFrame()
    {
        if (_recordedFrame == 0)
            return;
        RenderContext context = _context!;
        if (context.CurrentFrameId == _recordedFrame && !context.IsDisposed)
            return;

        bool submitted = _recordingSucceeded && !context.IsDisposed && context.DiscardVersion == _recordedDiscardVersion;
        _submittedWorld = submitted && _recordedWorld;
        CompleteGeometryCopies(submitted);
        ReconcileOcclusion(submitted);
        ReconcileVolumetricClouds(submitted);
        ReconcileMotionVectors(submitted);
        _lightingPipeline.ReconcileFrame(submitted);
        ReconcileForwardPasses(submitted);
        _stagedDrawLods.Clear();
        if (_recordedWorld)
        {
            if (submitted)
            {
                _drawLayout.Commit();
                _dirtyDrawInstances.Clear();
            }
            else
            {
                RefreshDrawLayout();
            }
        }
        if (submitted)
        {
            _submittedView = _recordedView;
            _gpu.CommitTables();
            if (_retireOnSubmit.Count != 0)
            {
                if (context.IsFrameCompleted(_recordedFrame))
                {
                    foreach (Action reclaim in _retireOnSubmit)
                        reclaim();
                }
                else
                {
                    Action[] retirements = _retireOnSubmit.ToArray();
                    _system.Defer(() => _retired.Enqueue(retirements));
                }
                _retireOnSubmit.Clear();
            }
        }
        else
        {
            // A discarded write may have replaced the previous writer in the graph's hazard cache.
            if (!context.IsDisposed)
                context.Wait();
            _graph.MarkCompleted();
        }
        _gpu.ResetJobs();
        _recordingSucceeded = false;
        _recordedFrame = 0;
    }

    internal RenderGraphStatistics LastGraphStatistics => _graph.Statistics;

    internal BufferSlice GetInstanceGpuSlice(int slot) => _gpu.GetInstanceSlice(slot);

    internal BufferSlice GetGeometryLodGpuSlice(int slot, int lod) => _gpu.GetGeometrySlice(slot, lod);

    internal BufferSlice GetGeometryPayloadGpuSlice(WorldGeometryHandle handle, int lod)
    {
        ReconcileFrame();
        if (!TryGetGeometry(handle, out GeometryEntry? geometry) || geometry.Resident[lod] is not ResidentLod resident)
            return default;
        GeometryLodGpu data = resident.Gpu;
        ulong byteCount = data.IndexByteOffset - data.VertexByteOffset + (ulong)data.IndexCount * sizeof(uint);
        return resident.Allocation.Buffer.Slice(resident.Allocation.Offset, byteCount);
    }

    private sealed class SyncNode(GpuStore gpu) : IRenderGraphNode
    {
        private const int Transfer = 0;
        private const int Scatter = 1;
        private readonly GpuStore _gpu = gpu;
        private readonly Dictionary<GpuBuffer, RGBuffer> _imports = new();
        private readonly HashSet<GpuBuffer> _reads = [];
        private readonly HashSet<GpuBuffer> _writes = [];

        void IRenderGraphNode.Setup(RenderGraphBuilder builder)
        {
            _imports.Clear();
            _reads.Clear();
            _writes.Clear();
            if (_gpu.Copies.Count != 0)
            {
                RenderGraphPassBuilder pass = builder.AddPass("World3D.SceneSync.Copy", Transfer);
                pass.ProducesOutput();
                foreach (CopyJob copy in _gpu.Copies)
                {
                    DeclareRead(builder, pass, copy.Source.Buffer!, RGUsage.TransferRead);
                    DeclareWrite(builder, pass, copy.Destination.Buffer!, RGUsage.TransferRead | RGUsage.TransferWrite);
                }
                _reads.Clear();
                _writes.Clear();
            }
            if (_gpu.Scatters.Count != 0)
            {
                RenderGraphPassBuilder pass = builder.AddPass("World3D.SceneSync.Scatter", Scatter);
                pass.ProducesOutput();
                foreach (ScatterJob job in _gpu.Scatters)
                {
                    DeclareRead(builder, pass, job.Patches.Buffer!, RGUsage.ComputeRead);
                    DeclareRead(builder, pass, job.Slots.Buffer!, RGUsage.ComputeRead);
                    DeclareWrite(builder, pass, job.Destination, RGUsage.ComputeReadWrite);
                }
                _reads.Clear();
                _writes.Clear();
            }
            _imports.Clear();
        }

        void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
        {
            RenderContext commands = context.RenderContext;
            if (passId == Transfer)
            {
                foreach (CopyJob job in _gpu.Copies)
                    commands.CopyBuffer(job.Source, job.Destination);
                return;
            }
            using RenderContext.ComputeScope compute = commands.BeginCompute();
            foreach (ScatterJob job in _gpu.Scatters)
            {
                ScatterRoot root = job.Root;
                compute.Dispatch(_gpu.ScatterShader, in root, new Extent3D((root.PatchCount + 63) / 64, 1, 1));
            }
        }

        private void DeclareRead(RenderGraphBuilder builder, RenderGraphPassBuilder pass, GpuBuffer buffer, RGUsage usage)
        {
            if (_reads.Add(buffer))
                pass.Read(Import(builder, buffer), usage);
        }

        private void DeclareWrite(RenderGraphBuilder builder, RenderGraphPassBuilder pass, GpuBuffer buffer, RGUsage usage)
        {
            if (_writes.Add(buffer))
                pass.ReadWrite(Import(builder, buffer), usage);
        }

        private RGBuffer Import(RenderGraphBuilder builder, GpuBuffer buffer)
        {
            if (!_imports.TryGetValue(buffer, out RGBuffer handle))
            {
                handle = builder.ImportBuffer(buffer, "World3D.SceneSync");
                _imports.Add(buffer, handle);
            }
            return handle;
        }
    }

    private sealed class ClearNode(World3DScene scene) : IRenderGraphNode
    {
        void IRenderGraphNode.Setup(RenderGraphBuilder builder)
        {
            if (builder.HasOutput && !scene._recordedWorld)
                builder.AddPass("World3D.Clear").Write(builder.Output, RGUsage.ColorAttachmentWrite);
        }

        void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
        {
            RenderingDesc clear = new()
            {
                Colors = [new ColorAttachment { Target = context.Output.Target, Clear = Vector4.UnitW, Load = LoadOp.Clear, Store = StoreOp.Store }],
            };
            using var render = context.RenderContext.BeginRenderPass(clear);
        }
    }

    private sealed class PostProcessConfigureNode(World3DScene scene, RGNode_AutoExposure autoExposure,
        RGNode_Bloom bloom, RGNode_Tonemap tonemap, RGNode_FXAA fxaa) : IRenderGraphNode
    {
        private readonly World3DScene _scene = scene;
        private readonly RGNode_AutoExposure _autoExposure = autoExposure;
        private readonly RGNode_Bloom _bloom = bloom;
        private readonly RGNode_Tonemap _tonemap = tonemap;
        private readonly RGNode_FXAA _fxaa = fxaa;
        private bool _wasAutoExposureActive;

        void IRenderGraphNode.Setup(RenderGraphBuilder builder)
        {
            GBufferTargets gbuffer = _scene._gbufferTargets;
            BufferSlice views = _scene._frameViews;
            bool active = builder.HasOutput && gbuffer.Depth.IsValid && !views.IsEmpty;
            // Setup runs in registration order, before the post nodes inspect IsEnabled.
            // A skipped frame must not let them read the previous frame's chain handles.
            bool autoExposureActive = active && _scene.AutoExposure.Enabled && _scene.LightingDebugView == World3DLightingDebugView.None;
            if (autoExposureActive && !_wasAutoExposureActive)
                _autoExposure.Reset();
            _wasAutoExposureActive = autoExposureActive;

            _autoExposure.IsEnabled = autoExposureActive;
            if (autoExposureActive)
            {
                World3DAutoExposureSettings ae = _scene.AutoExposure;
                _autoExposure.Settings = new AutoExposureSettings
                {
                    MinEV = ae.MinEV,
                    MaxEV = ae.MaxEV,
                    ExposureCompensation = ae.ExposureCompensation,
                    KeyValue = ae.KeyValue,
                    LowPercent = ae.LowPercent,
                    HighPercent = ae.HighPercent,
                    MinLogLuminance = ae.MinLogLuminance,
                    MaxLogLuminance = ae.MaxLogLuminance,
                    SpeedUp = ae.SpeedUp,
                    SpeedDown = ae.SpeedDown,
                    MeteringMode = ae.MeteringMode,
                    CenterWeightRadius = ae.CenterWeightRadius,
                    IgnoreDarkFloor = ae.IgnoreDarkFloor,
                    HalfResolution = ae.HalfResolution,
                };
                _autoExposure.TelemetryEnabled = ae.TelemetryEnabled;
            }
            else
            {
                _autoExposure.TelemetryEnabled = false;
            }

            _bloom.IsEnabled = active;
            _tonemap.IsEnabled = active;
            _fxaa.IsEnabled = active;
            if (!active)
                return;

            // FXAA writes directly to the graph output. An sRGB attachment encodes on write.
            bool srgbOutput = builder.GetFormat(builder.Output) is Format.Rgba8Srgb or Format.Bgra8Srgb;
            _tonemap.ACESData = ACESTonemapData.Default with { Gamma = srgbOutput ? 1.0f : 2.2f };
            _tonemap.OutputFormat = srgbOutput ? Format.Rgba16Float : Format.Rgba8Unorm;
            _tonemap.DitherEnabled = !srgbOutput;
            _fxaa.ColorSpace = srgbOutput ? FXAAColorSpace.Linear : FXAAColorSpace.Gamma;
        }

        void IRenderGraphNode.Execute(in RenderGraphContext context, int passId) { }
    }
}
