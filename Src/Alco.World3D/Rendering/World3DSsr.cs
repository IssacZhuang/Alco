using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private const int SsrBlueNoiseSize = 128;
    private const uint MaxSsrColorMips = 6;

    private Texture? _ssrBlueNoiseTex;
    private Texture? _ssrColorPyramidTex;
    private readonly Texture?[] _ssrHistoryTex = new Texture?[2];
    private readonly Texture?[] _ssrGeometryHistoryTex = new Texture?[2];

    private Shader? _ssrBlueNoiseShader;
    private Shader? _ssrColorMipShader;
    private Shader? _ssrTraceShader;
    private Shader? _ssrResolveShader;
    private Shader? _ssrCompositeShader;
    private bool _ssrShadersLoaded;
    private bool _ssrBlueNoiseDirty = true;

    private Extent2D _ssrHistoryExtent;
    private Extent2D _ssrColorPyramidMip0;
    private uint _ssrColorPyramidMips;
    private int _submittedSsrHistoryIndex = -1;
    private ulong _submittedSsrFrameId;
    private uint _ssrFrameCounter;

    private bool _recordedSsrBlueNoise;
    private bool _recordedSsrHalfRes;
    private bool _recordedSsrHistoryValid;
    private int _recordedCurrSsrHistoryIndex = -1;
    private int _recordedPrevSsrHistoryIndex = -1;
    private Extent2D _recordedSsrTraceExtent;
    private Extent2D _recordedSsrColorPyramidMip0;
    private uint _recordedSsrColorPyramidMips;
    private int _recordedSsrMaxSteps;
    private BufferSlice _recordedSsrViews;

    /// <summary>Gets or sets runtime settings for Hi-Z accelerated stochastic SSR.</summary>
    public World3DSsrSettings Ssr { get; set; } = new();

    /// <summary>Gets the recorded SSR telemetry for the latest frame.</summary>
    public World3DSsrStats LastRecordedSsr { get; private set; }

    private void PrepareSsr(RenderContext context, Extent2D viewport, in World3DView primaryView)
    {
        LastRecordedSsr = default;
        _recordedSsrBlueNoise = false;
        _recordedSsrHistoryValid = false;
        _recordedCurrSsrHistoryIndex = -1;
        _recordedPrevSsrHistoryIndex = -1;
        _recordedSsrTraceExtent = default;
        _recordedSsrColorPyramidMip0 = default;
        _recordedSsrColorPyramidMips = 0;
        _recordedSsrMaxSteps = 0;
        _recordedSsrViews = default;

        World3DSsrSettings settings = Ssr;
        if (!_recordedWorld || !settings.Enabled || LightingDebugView is not
            (World3DLightingDebugView.None or World3DLightingDebugView.SsrReflection or World3DLightingDebugView.SsrConfidence))
            return;

        EnsureSsrShaders();
        EnsureSsrTextures(settings, viewport,
            out _recordedSsrTraceExtent, out _recordedSsrColorPyramidMip0, out _recordedSsrColorPyramidMips,
            out _recordedSsrHistoryValid, out _recordedPrevSsrHistoryIndex, out _recordedCurrSsrHistoryIndex);

        Span<World3DView> views = stackalloc World3DView[2];
        views[0] = primaryView;
        views[1] = _recordedSsrHistoryValid ? _submittedMotionView.GetValueOrDefault() : primaryView;
        _recordedSsrViews = context.UploadTransient<World3DView>(views);
        _recordedSsrHalfRes = settings.HalfResolution;
        _recordedSsrMaxSteps = Math.Clamp(settings.MaxSteps, 8, 128);
    }

    private void ReconcileSsr(bool submitted)
    {
        if (submitted && _recordedSsrBlueNoise)
            _ssrBlueNoiseDirty = false;

        if (!submitted || !LastRecordedSsr.Enabled)
        {
            _submittedSsrHistoryIndex = -1;
            return;
        }
        _submittedSsrHistoryIndex = _recordedCurrSsrHistoryIndex;
        _submittedSsrFrameId = _recordedFrame;
        ++_ssrFrameCounter;
    }

    private void DisposeSsr()
    {
        _ssrBlueNoiseTex?.Dispose();
        _ssrBlueNoiseTex = null;
        _ssrBlueNoiseDirty = true;
        _ssrColorPyramidTex?.Dispose();
        _ssrColorPyramidTex = null;
        _ssrColorPyramidMip0 = default;
        _ssrColorPyramidMips = 0;
        DisposeSsrHistory();
    }

    private void DisposeSsrHistory()
    {
        for (int i = 0; i < _ssrHistoryTex.Length; ++i)
        {
            _ssrHistoryTex[i]?.Dispose();
            _ssrHistoryTex[i] = null;
            _ssrGeometryHistoryTex[i]?.Dispose();
            _ssrGeometryHistoryTex[i] = null;
        }
        _ssrHistoryExtent = default;
        _submittedSsrHistoryIndex = -1;
    }

    private void EnsureSsrShaders()
    {
        if (_ssrShadersLoaded)
            return;

        _ssrBlueNoiseShader = LoadSceneCompute<SsrBlueNoiseRoot>("World3DSsrBlueNoise");
        _ssrColorMipShader = LoadSceneCompute<SsrColorMipRoot>("World3DSsrColorMip");
        _ssrTraceShader = LoadSceneCompute<SsrTraceRoot>("World3DSsrTrace");
        _ssrResolveShader = LoadSceneCompute<SsrResolveRoot>("World3DSsrResolve");
        _ssrCompositeShader = LoadSceneCompute<SsrCompositeRoot>("World3DSsrComposite");
        _ssrShadersLoaded = true;
    }

    private void EnsureSsrTextures(World3DSsrSettings settings, Extent2D viewport,
        out Extent2D traceExtent, out Extent2D pyramidMip0, out uint pyramidMips,
        out bool historyValid, out int prevIdx, out int currIdx)
    {
        if (_ssrBlueNoiseTex == null)
        {
            _ssrBlueNoiseTex = _system.CreateTexture(new TextureDesc
            {
                Type = TextureType.TwoD,
                Extent = new Extent3D(SsrBlueNoiseSize, SsrBlueNoiseSize, 1),
                MipLevels = 1,
                LayerCount = 1,
                Format = Format.Rgba16Float,
                Usage = TextureUsage.Sampled | TextureUsage.Storage,
            });
            _ssrBlueNoiseDirty = true;
        }

        Extent2D nextPyramidMip0 = new(Math.Max(1u, viewport.X >> 1), Math.Max(1u, viewport.Y >> 1));
        uint nextPyramidMips = Math.Min(ComputeMipCount(nextPyramidMip0), MaxSsrColorMips);
        if (!_ssrColorPyramidMip0.Equals(nextPyramidMip0) || _ssrColorPyramidMips != nextPyramidMips || _ssrColorPyramidTex == null)
        {
            _ssrColorPyramidTex?.Dispose();
            _ssrColorPyramidTex = _system.CreateTexture(new TextureDesc
            {
                Type = TextureType.TwoD,
                Extent = new Extent3D(nextPyramidMip0.X, nextPyramidMip0.Y, 1),
                MipLevels = nextPyramidMips,
                LayerCount = 1,
                Format = Format.Rgba16Float,
                Usage = TextureUsage.Sampled | TextureUsage.Storage,
            });
            _ssrColorPyramidMip0 = nextPyramidMip0;
            _ssrColorPyramidMips = nextPyramidMips;
        }
        pyramidMip0 = _ssrColorPyramidMip0;
        pyramidMips = _ssrColorPyramidMips;

        traceExtent = settings.HalfResolution
            ? new Extent2D(Math.Max(1u, (viewport.X + 1u) >> 1), Math.Max(1u, (viewport.Y + 1u) >> 1))
            : viewport;

        if (!_ssrHistoryExtent.Equals(traceExtent))
        {
            DisposeSsrHistory();
            TextureDesc historyDesc = new()
            {
                Type = TextureType.TwoD,
                Extent = new Extent3D(traceExtent.X, traceExtent.Y, 1),
                MipLevels = 1,
                LayerCount = 1,
                Format = Format.Rgba16Float,
                Usage = TextureUsage.Sampled | TextureUsage.Storage,
            };
            for (int i = 0; i < _ssrHistoryTex.Length; ++i)
            {
                _ssrHistoryTex[i] = _system.CreateTexture(historyDesc);
                _ssrGeometryHistoryTex[i] = _system.CreateTexture(historyDesc);
            }
            _ssrHistoryExtent = traceExtent;
        }

        // Motion history rejects cuts and full viewport changes even when the trace extent is unchanged.
        // ReconcileFrame rejects discarded work; the frame ID also rules out intervening context frames.
        historyValid = LastRecordedMotionHistoryValid && _submittedSsrHistoryIndex >= 0
            && _submittedSsrFrameId == _recordedFrame - 1 && _recordedSsrHalfRes == settings.HalfResolution;
        prevIdx = historyValid ? _submittedSsrHistoryIndex : -1;
        currIdx = historyValid ? 1 - _submittedSsrHistoryIndex : 0;
    }

    private sealed class SsrPasses(World3DScene scene, RenderChain chain) : IRenderGraphNode
    {
        private const int PassBlueNoise = 0;
        private const int PassTrace = 1;
        private const int PassResolve = 2;
        private const int PassComposite = 3;
        private const int PassColorMipBase = 10;

        private readonly World3DScene _scene = scene;
        private readonly RenderChain _chain = chain;
        private RGTexture _blueNoiseRG;
        private RGTexture _colorPyramidRG;
        private RGTexture _rawColorRG;
        private RGTexture _metaRG;
        private RGTexture _historyInRG;
        private RGTexture _historyOutRG;
        private RGTexture _geometryInRG;
        private RGTexture _geometryOutRG;
        private RGTexture _hdrInRG;
        private RGTexture _hdrOutRG;

        void IRenderGraphNode.Setup(RenderGraphBuilder builder)
        {
            _blueNoiseRG = default;
            _colorPyramidRG = default;
            _rawColorRG = default;
            _metaRG = default;
            _historyInRG = default;
            _historyOutRG = default;
            _geometryInRG = default;
            _geometryOutRG = default;
            _hdrInRG = default;
            _hdrOutRG = default;

            GBufferTargets gb = _scene._gbufferTargets;
            int currIdx = _scene._recordedCurrSsrHistoryIndex;
            if (currIdx < 0 || !_chain.Current.IsValid || !gb.Depth.IsValid)
                return;

            _hdrInRG = _chain.Current;
            _blueNoiseRG = builder.ImportTexture(_scene._ssrBlueNoiseTex!, "World3D.Ssr.BlueNoise");
            if (_scene._ssrBlueNoiseDirty)
            {
                RenderGraphPassBuilder bnPass = builder.AddPass("World3D.Ssr.BlueNoise", PassBlueNoise);
                bnPass.Write(_blueNoiseRG, RGUsage.ComputeWrite);
            }

            _colorPyramidRG = builder.ImportTexture(_scene._ssrColorPyramidTex!, "World3D.Ssr.ColorPyramid");
            uint colorMips = _scene._recordedSsrColorPyramidMips;
            for (uint mip = 0; mip < colorMips; ++mip)
            {
                RenderGraphPassBuilder mipPass = builder.AddPass($"World3D.Ssr.ColorMip{mip}", PassColorMipBase + (int)mip);
                if (mip == 0)
                {
                    mipPass.Read(_hdrInRG, RGUsage.ComputeRead);
                    mipPass.Write(_colorPyramidRG, RGUsage.ComputeWrite);
                }
                else
                {
                    mipPass.ReadWrite(_colorPyramidRG, RGUsage.ComputeReadWrite);
                }
            }

            Extent2D trace = _scene._recordedSsrTraceExtent;
            Extent3D traceExt3 = new(trace.X, trace.Y, 1u);
            _rawColorRG = builder.CreateTexture(new RGTextureDesc { Name = "World3D.Ssr.RawColor", Extent = traceExt3, Format = Format.Rgba16Float });
            _metaRG = builder.CreateTexture(new RGTextureDesc { Name = "World3D.Ssr.Meta", Extent = traceExt3, Format = Format.Rgba16Float });
            _historyOutRG = builder.ImportTexture(_scene._ssrHistoryTex[currIdx]!, "World3D.Ssr.HistoryOut");
            _geometryOutRG = builder.ImportTexture(_scene._ssrGeometryHistoryTex[currIdx]!, "World3D.Ssr.GeometryOut");

            RGBuffer views = builder.ImportBuffer(_scene._frameViews.Buffer!, "World3D.Views");
            RGBuffer ssrViews = builder.ImportBuffer(_scene._recordedSsrViews.Buffer!, "World3D.SsrViews");
            RenderGraphPassBuilder tracePass = builder.AddPass("World3D.Ssr.Trace", PassTrace);
            tracePass.Read(views, RGUsage.ComputeRead);
            tracePass.Read(_hdrInRG, RGUsage.ComputeRead);
            tracePass.Read(_colorPyramidRG, RGUsage.ComputeRead);
            tracePass.Read(gb.Normal, RGUsage.ComputeRead);
            tracePass.Read(gb.Material, RGUsage.ComputeRead);
            tracePass.Read(gb.Depth, RGUsage.ComputeRead);
            tracePass.Read(_blueNoiseRG, RGUsage.ComputeRead);
            if (_scene._frameCurrHiZ.IsValid)
                tracePass.Read(_scene._frameCurrHiZ, RGUsage.ComputeRead);
            tracePass.Write(_rawColorRG, RGUsage.ComputeWrite);
            tracePass.Write(_metaRG, RGUsage.ComputeWrite);

            RenderGraphPassBuilder resolvePass = builder.AddPass("World3D.Ssr.Resolve", PassResolve);
            resolvePass.Read(ssrViews, RGUsage.ComputeRead);
            resolvePass.Read(_rawColorRG, RGUsage.ComputeRead);
            resolvePass.Read(_metaRG, RGUsage.ComputeRead);
            resolvePass.Read(gb.Normal, RGUsage.ComputeRead);
            resolvePass.Read(gb.Material, RGUsage.ComputeRead);
            resolvePass.Read(gb.Depth, RGUsage.ComputeRead);
            resolvePass.Read(gb.MotionVectors, RGUsage.ComputeRead);
            int prevIdx = _scene._recordedPrevSsrHistoryIndex;
            if (prevIdx >= 0)
            {
                _historyInRG = builder.ImportTexture(_scene._ssrHistoryTex[prevIdx]!, "World3D.Ssr.HistoryIn");
                _geometryInRG = builder.ImportTexture(_scene._ssrGeometryHistoryTex[prevIdx]!, "World3D.Ssr.GeometryIn");
                resolvePass.Read(_historyInRG, RGUsage.ComputeRead);
                resolvePass.Read(_geometryInRG, RGUsage.ComputeRead);
            }
            resolvePass.Write(_historyOutRG, RGUsage.ComputeWrite);
            resolvePass.Write(_geometryOutRG, RGUsage.ComputeWrite);

            _hdrOutRG = builder.CreateTexture(new RGTextureDesc
            {
                Name = "World3D.Ssr.HDR",
                Extent = builder.GetExtent(_hdrInRG),
                Format = Format.Rgba16Float,
            });
            RenderGraphPassBuilder compPass = builder.AddPass("World3D.Ssr.Composite", PassComposite);
            compPass.Read(views, RGUsage.ComputeRead);
            if (!_scene._frameShadowData.IsEmpty)
                compPass.Read(builder.ImportBuffer(_scene._frameShadowData.Buffer!, "World3D.ShadowFrame"), RGUsage.ComputeRead);
            compPass.Read(_hdrInRG, RGUsage.ComputeRead);
            compPass.Read(_historyOutRG, RGUsage.ComputeRead);
            compPass.Read(gb.Albedo, RGUsage.ComputeRead);
            compPass.Read(gb.Normal, RGUsage.ComputeRead);
            compPass.Read(gb.Material, RGUsage.ComputeRead);
            compPass.Read(gb.Depth, RGUsage.ComputeRead);
            if (_scene._recordedVoxelGiEnabled && _scene._frameGiOutputSpecularRG.IsValid)
                compPass.Read(_scene._frameGiOutputSpecularRG, RGUsage.ComputeRead);
            compPass.Write(_hdrOutRG, RGUsage.ComputeWrite);

            _chain.Advance(_hdrOutRG);
        }

        void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
        {
            using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();
            if (passId == PassBlueNoise)
            {
                SsrBlueNoiseRoot bnRoot = new(_scene._ssrBlueNoiseTex!.GetStorageId(0), SsrBlueNoiseSize, 0u, 0u, 0u);
                uint bnGroups = (SsrBlueNoiseSize + 7u) / 8u;
                compute.Dispatch(_scene._ssrBlueNoiseShader!, in bnRoot, new Extent3D(bnGroups, bnGroups, 1u));
                _scene._recordedSsrBlueNoise = true;
                return;
            }

            if (passId >= PassColorMipBase)
            {
                uint mip = (uint)(passId - PassColorMipBase);
                Texture pyramid = _scene._ssrColorPyramidTex!;
                Extent3D hdrExtent = context.GetExtent(_hdrInRG);
                Extent2D mip0 = _scene._recordedSsrColorPyramidMip0;
                uint srcW = mip == 0 ? hdrExtent.X : Math.Max(1u, mip0.X >> (int)(mip - 1));
                uint srcH = mip == 0 ? hdrExtent.Y : Math.Max(1u, mip0.Y >> (int)(mip - 1));
                uint dstW = Math.Max(1u, mip0.X >> (int)mip);
                uint dstH = Math.Max(1u, mip0.Y >> (int)mip);
                SsrColorMipRoot mipRoot = new(
                    mip == 0 ? GPUTextureId.FromSampled(context.GetTexture(_hdrInRG)) : GPUTextureId.FromSampled(pyramid),
                    pyramid.GetStorageId(mip),
                    srcW,
                    srcH,
                    dstW,
                    dstH,
                    mip == 0 ? 0u : mip - 1u,
                    mip == 0 ? 1u : 0u);
                compute.Dispatch(_scene._ssrColorMipShader!, in mipRoot, new Extent3D((dstW + 7u) / 8u, (dstH + 7u) / 8u, 1u));
                return;
            }

            GBufferTargets gb = _scene._gbufferTargets;
            World3DSsrSettings settings = _scene.Ssr;
            Extent2D trace = _scene._recordedSsrTraceExtent;
            Extent3D traceGroups = new((trace.X + 7u) / 8u, (trace.Y + 7u) / 8u, 1u);

            bool hizActive = _scene._frameCurrHiZ.IsValid && _scene._frameCurrHiZTexture != null;
            if (passId == PassTrace)
            {
                SsrTraceRoot traceRoot = new(
                    new Vector4(Math.Max(settings.MaxDistanceMeters, 1f), Math.Max(settings.ThicknessMeters, 0.02f),
                        Math.Clamp(settings.MaxRoughness, 0.05f, 1f), Math.Clamp(settings.EdgeFade, 0.01f, 0.5f)),
                    new Vector4(trace.X, trace.Y, hizActive ? _scene._recordedHiZMipCount : 0u, _scene._recordedSsrMaxSteps),
                    _scene._frameViews.View,
                    GPUTextureId.FromSampled(context.GetTexture(_hdrInRG)),
                    GPUTextureId.FromSampled(context.GetTexture(_colorPyramidRG)),
                    GPUTextureId.FromSampled(context.GetTexture(gb.Normal)),
                    GPUTextureId.FromSampled(context.GetTexture(gb.Material)),
                    GPUTextureId.FromSampled(context.GetTexture(gb.Depth)),
                    hizActive ? _scene._frameCurrHiZTexture!.SampledId : GPUTextureId.Invalid,
                    _scene._ssrBlueNoiseTex!.SampledId,
                    GPUTextureId.FromStorage(context.GetTexture(_rawColorRG)),
                    GPUTextureId.FromStorage(context.GetTexture(_metaRG)),
                    _scene._ssrFrameCounter + 1u,
                    hizActive ? 1u : 0u,
                    settings.RejectBackfaceHits ? 1u : 0u,
                    _scene._recordedSsrColorPyramidMips,
                    0u);
                compute.Dispatch(_scene._ssrTraceShader!, in traceRoot, traceGroups);
                return;
            }

            if (passId == PassResolve)
            {
                bool historyValid = _historyInRG.IsValid;
                SsrResolveRoot resolveRoot = new(
                    _scene._recordedSsrViews.View,
                    GPUTextureId.FromSampled(context.GetTexture(_rawColorRG)),
                    GPUTextureId.FromSampled(context.GetTexture(_metaRG)),
                    GPUTextureId.FromSampled(context.GetTexture(gb.Normal)),
                    GPUTextureId.FromSampled(context.GetTexture(gb.Material)),
                    GPUTextureId.FromSampled(context.GetTexture(gb.Depth)),
                    GPUTextureId.FromSampled(context.GetTexture(gb.MotionVectors)),
                    historyValid ? context.GetTexture(_geometryInRG).SampledId : GPUTextureId.Invalid,
                    context.GetTexture(_geometryOutRG).StorageId,
                    historyValid ? context.GetTexture(_historyInRG).SampledId : GPUTextureId.Invalid,
                    context.GetTexture(_historyOutRG).StorageId,
                    trace.X,
                    trace.Y,
                    Math.Clamp(settings.TemporalBlend, 0f, 0.96f),
                    historyValid ? 1u : 0u);
                compute.Dispatch(_scene._ssrResolveShader!, in resolveRoot, traceGroups);
                _scene.LastRecordedSsr = new World3DSsrStats(true, trace, _scene._recordedSsrMaxSteps, historyValid, hizActive);
                return;
            }

            if (passId != PassComposite)
                return;

            Extent3D full = context.GetExtent(_hdrOutRG);
            bool giSpecValid = _scene._recordedVoxelGiEnabled && _scene._frameGiOutputSpecularRG.IsValid;
            SsrCompositeRoot compRoot = new(
                _scene._frameViews.View,
                _scene._frameShadowData.View,
                GPUTextureId.FromSampled(context.GetTexture(_hdrInRG)),
                _scene._ssrHistoryTex[_scene._recordedCurrSsrHistoryIndex]!.SampledId,
                GPUTextureId.FromSampled(context.GetTexture(gb.Albedo)),
                GPUTextureId.FromSampled(context.GetTexture(gb.Normal)),
                GPUTextureId.FromSampled(context.GetTexture(gb.Material)),
                GPUTextureId.FromSampled(context.GetTexture(gb.Depth)),
                giSpecValid ? GPUTextureId.FromSampled(context.GetTexture(_scene._frameGiOutputSpecularRG)) : GPUTextureId.Invalid,
                GPUTextureId.FromStorage(context.GetTexture(_hdrOutRG)),
                trace.X,
                trace.Y,
                _scene._recordedSsrHalfRes ? 1u : 0u,
                Math.Max(settings.Intensity, 0f),
                Math.Clamp(settings.MaxRoughness, 0.05f, 1f),
                MathF.Max(0f, _scene.VoxelGi.IndirectSpecularIntensity),
                giSpecValid ? 1u : 0u,
                settings.DisableVoxelSpecularFallback ? 1u : 0u);
            compute.Dispatch(_scene._ssrCompositeShader!, in compRoot, new Extent3D((full.X + 7u) / 8u, (full.Y + 7u) / 8u, 1u));
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 20)]
    private readonly record struct SsrBlueNoiseRoot(
        GPUTextureId OutputTex,
        uint Size,
        uint Reserved0,
        uint Reserved1,
        uint Reserved2);

    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private readonly record struct SsrColorMipRoot(
        GPUTextureId SrcTex,
        GPUTextureId DstTex,
        uint SrcWidth,
        uint SrcHeight,
        uint DstWidth,
        uint DstHeight,
        uint SrcMip,
        uint UseKarisWeight);

    [StructLayout(LayoutKind.Sequential, Size = 96)]
    private readonly record struct SsrTraceRoot(
        Vector4 SsrParams,
        Vector4 ScreenAndStepParams,
        GPUBufferView Views,
        GPUTextureId HdrInTex,
        GPUTextureId ColorPyramidTex,
        GPUTextureId NormalTex,
        GPUTextureId MaterialTex,
        GPUTextureId DepthTex,
        GPUTextureId HiZTex,
        GPUTextureId BlueNoiseTex,
        GPUTextureId OutRawColorTex,
        GPUTextureId OutMetaTex,
        uint FrameIndex,
        uint HiZActive,
        uint RejectBackface,
        uint ColorPyramidMipCount,
        uint Reserved0);

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private readonly record struct SsrResolveRoot(
        GPUBufferView Views,
        GPUTextureId RawColorTex,
        GPUTextureId MetaTex,
        GPUTextureId NormalTex,
        GPUTextureId MaterialTex,
        GPUTextureId DepthTex,
        GPUTextureId MotionTex,
        GPUTextureId GeometryInTex,
        GPUTextureId GeometryOutTex,
        GPUTextureId HistoryInTex,
        GPUTextureId HistoryOutTex,
        uint TraceWidth,
        uint TraceHeight,
        float TemporalBlend,
        uint HistoryValid);

    [StructLayout(LayoutKind.Sequential, Size = 80)]
    private readonly record struct SsrCompositeRoot(
        GPUBufferView Views,
        GPUBufferView ShadowFrame,
        GPUTextureId HdrInTex,
        GPUTextureId ResolvedSsrTex,
        GPUTextureId AlbedoTex,
        GPUTextureId NormalTex,
        GPUTextureId MaterialTex,
        GPUTextureId DepthTex,
        GPUTextureId GiSpecularTex,
        GPUTextureId HdrOutTex,
        uint TraceWidth,
        uint TraceHeight,
        uint HalfResolution,
        float Intensity,
        float MaxRoughness,
        float GiSpecularScale,
        uint GiSpecularValid,
        uint DisableVoxelFallback);
}
