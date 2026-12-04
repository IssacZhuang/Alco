using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed partial class TracerLightingPipeline
    {
        private const int MaxNormalConeMips = 4;

        private Shader? _normalConeShader;
        private Shader? _rtSunShadowShader;
        private Shader? _rtSunShadowDenoiseShader;

        private Texture? _rtSunShadowOutput;
        private readonly Texture?[] _sunShadowHistory = new Texture?[2];
        private readonly Texture?[] _sunShadowPrevGeo = new Texture?[2];
        private Extent2D _sunShadowExtent;
        private int _submittedSunHistoryIndex = -1;
        private ulong _submittedSunShadowFrameId;
        private ulong _submittedSunDiscardVersion;
        private Vector3 _submittedSunDir;
        private uint _sunShadowFrameCounter;

        private bool _recordedSunShadowActive;
        private bool _recordedSunHistoryValid;
        private int _recordedCurrSunHistoryIndex = -1;
        private int _recordedPrevSunHistoryIndex = -1;
        private Extent2D _recordedSunViewport;
        private Extent2D _recordedNormalConeSize;
        private uint _recordedNormalConeMipCount;
        private Vector3 _recordedSunDir;
        private float _recordedSunAngularRadiusRad;
        private float _recordedTanSunAngularRadius;
        private float _recordedPenumbraProjScale;

        private RGTexture _frameNormalConesRG;
        private RGTexture _frameRtSunShadowRG;

        private void PrepareSunShadow(RenderContext context, in World3DCamera camera, Extent2D viewport)
        {
            _recordedSunShadowActive = false;
            _recordedSunHistoryValid = false;
            _recordedCurrSunHistoryIndex = -1;
            _recordedPrevSunHistoryIndex = -1;
            _recordedSunViewport = default;
            _recordedNormalConeSize = default;
            _recordedNormalConeMipCount = 0;
            _frameNormalConesRG = default;
            _frameRtSunShadowRG = default;

            Vector3 rawSun = _scene.Lighting.DirectionToSun;
            float sunLenSq = rawSun.LengthSquared();
            Vector3 sunDir = sunLenSq > 1e-8f && float.IsFinite(sunLenSq)
                ? rawSun / MathF.Sqrt(sunLenSq)
                : Vector3.UnitZ;
            _recordedSunDir = sunDir;

            World3DTracerSunShadowSettings settings = _scene.Tracer.SunShadow;
            bool giDebug = _scene.Tracer.Gi.Enabled && _scene.LightingDebugView is World3DLightingDebugView.GiDiffuse
                or World3DLightingDebugView.GiSpecular
                or World3DLightingDebugView.GiVisibility
                or World3DLightingDebugView.GiRawDiffuseTrace
                or World3DLightingDebugView.SsrtgiCoverage
                or World3DLightingDebugView.BentCones;
            bool needPass = _scene._recordedWorld && settings.Enabled && viewport.X > 0 && viewport.Y > 0
                && (giDebug || _scene.LightingDebugView is World3DLightingDebugView.None
                    or World3DLightingDebugView.ShadowFactor
                    or World3DLightingDebugView.CloudOpacity);
            if (!needPass)
                return;

            EnsureSunShadowShaders();
            EnsureSunShadowTextures(viewport);

            bool historyCompatible = _submittedSunHistoryIndex >= 0
                && _submittedSunShadowFrameId != 0
                && _submittedSunDiscardVersion == context.DiscardVersion
                && _scene.LastRecordedMotionHistoryValid
                && settings.EnableTemporalDenoise
                && settings.MaxTemporalHistoryFrames > 1
                && Vector3.Dot(_submittedSunDir, sunDir) >= 0.99995f
                && _sunShadowHistory[_submittedSunHistoryIndex] != null
                && _sunShadowPrevGeo[_submittedSunHistoryIndex] != null;

            int currIdx = historyCompatible ? 1 - _submittedSunHistoryIndex : 0;
            _recordedSunShadowActive = true;
            _recordedSunHistoryValid = historyCompatible;
            _recordedCurrSunHistoryIndex = currIdx;
            _recordedPrevSunHistoryIndex = historyCompatible ? _submittedSunHistoryIndex : -1;
            _recordedSunViewport = viewport;
            ++_sunShadowFrameCounter;

            float deg = Math.Clamp(settings.SunAngularRadiusDegrees, 0f, 30f);
            float rad = deg * (MathF.PI / 180f);
            float tanRad = MathF.Tan(rad);
            float projScale = viewport.Y * 0.5f / MathF.Max(MathF.Tan(camera.Fov * 0.5f), 1e-4f);
            _recordedSunAngularRadiusRad = rad;
            _recordedTanSunAngularRadius = tanRad;
            _recordedPenumbraProjScale = tanRad * projScale * Math.Max(0f, settings.ContactHardeningScale);

            if (settings.EnableNormalConeCulling)
            {
                uint tileW = (viewport.X + 7u) / 8u;
                uint tileH = (viewport.Y + 7u) / 8u;
                _recordedNormalConeSize = new Extent2D(tileW, tileH);
                _recordedNormalConeMipCount = Math.Min((uint)MaxNormalConeMips, ComputeMipCount(_recordedNormalConeSize));
            }
        }

        private void ReconcileSunShadow(bool submitted)
        {
            if (submitted && _scene._recordedWorld && _recordedSunShadowActive)
            {
                _submittedSunHistoryIndex = _recordedCurrSunHistoryIndex;
                _submittedSunShadowFrameId = _scene._recordedFrame;
                _submittedSunDiscardVersion = _scene._recordedDiscardVersion;
                _submittedSunDir = _recordedSunDir;
            }
            else if (!submitted)
            {
                _submittedSunHistoryIndex = -1;
                _submittedSunShadowFrameId = 0;
            }
        }

        private void EnsureSunShadowShaders()
        {
            _normalConeShader ??= _scene.LoadSceneCompute<NormalConeRoot>("World3DNormalCone");
            _rtSunShadowShader ??= _scene.LoadSceneCompute<RtSunShadowRoot>("World3DRtSunShadow");
            _rtSunShadowDenoiseShader ??= _scene.LoadSceneCompute<RtSunShadowDenoiseRoot>("World3DRtSunShadowDenoise");
        }

        private void EnsureSunShadowTextures(Extent2D viewport)
        {
            if (_rtSunShadowOutput != null && _sunShadowExtent.Equals(viewport))
                return;

            DisposeSunShadowTextures();
            _sunShadowExtent = viewport;
            Extent3D extent = new(viewport.X, viewport.Y, 1u);
            _rtSunShadowOutput = _scene._system.CreateTexture(new TextureDesc
            {
                Type = TextureType.TwoD,
                Extent = extent,
                Format = Format.R16Float,
                Usage = TextureUsage.Sampled | TextureUsage.Storage,
            });
            for (int i = 0; i < 2; ++i)
            {
                _sunShadowHistory[i] = _scene._system.CreateTexture(new TextureDesc
                {
                    Type = TextureType.TwoD,
                    Extent = extent,
                    Format = Format.Rgba16Float,
                    Usage = TextureUsage.Sampled | TextureUsage.Storage,
                });
                _sunShadowPrevGeo[i] = _scene._system.CreateTexture(new TextureDesc
                {
                    Type = TextureType.TwoD,
                    Extent = extent,
                    Format = Format.Rgba16Float,
                    Usage = TextureUsage.Sampled | TextureUsage.Storage,
                });
            }
            _submittedSunHistoryIndex = -1;
            _submittedSunShadowFrameId = 0;
        }

        private void DisposeSunShadowTextures()
        {
            _rtSunShadowOutput?.Dispose();
            _rtSunShadowOutput = null;
            for (int i = 0; i < 2; ++i)
            {
                _sunShadowHistory[i]?.Dispose();
                _sunShadowHistory[i] = null;
                _sunShadowPrevGeo[i]?.Dispose();
                _sunShadowPrevGeo[i] = null;
            }
            _sunShadowExtent = default;
            _submittedSunHistoryIndex = -1;
            _submittedSunShadowFrameId = 0;
        }

        private void DisposeSunShadowResources() => DisposeSunShadowTextures();

        private sealed class TracerNormalConePasses(TracerLightingPipeline pipeline) : IRenderGraphNode
        {
            void IRenderGraphNode.Setup(RenderGraphBuilder builder)
            {
                pipeline._frameNormalConesRG = default;
                if (!pipeline._recordedSunShadowActive || pipeline._recordedNormalConeMipCount == 0)
                    return;

                GBufferTargets gbuffer = pipeline._scene._gbufferTargets;
                if (!gbuffer.Depth.IsValid)
                    return;

                Extent2D baseSize = pipeline._recordedNormalConeSize;
                uint mips = pipeline._recordedNormalConeMipCount;
                RGTexture cones = builder.CreateTexture(new RGTextureDesc
                {
                    Name = "World3D.Tracer.NormalCones",
                    Extent = new Extent3D(baseSize.X, baseSize.Y, 1u),
                    Format = Format.Rgba16Float,
                    MipLevels = mips,
                });
                pipeline._frameNormalConesRG = cones;

                for (uint mip = 0; mip < mips; ++mip)
                {
                    RenderGraphPassBuilder pass = builder.AddPass($"World3D.Tracer.NormalCones.Mip{mip}", (int)mip);
                    if (mip == 0)
                    {
                        pass.Read(gbuffer.Depth, RGUsage.ComputeRead);
                        pass.Read(gbuffer.Normal, RGUsage.ComputeRead);
                        pass.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                        pass.Write(cones, RGUsage.ComputeWrite);
                    }
                    else
                    {
                        pass.ReadWrite(cones, RGUsage.ComputeReadWrite);
                    }
                }
            }

            void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
            {
                World3DScene scene = pipeline._scene;
                Texture cones = context.GetTexture(pipeline._frameNormalConesRG);
                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();

                if (passId == 0)
                {
                    GBufferTargets gbuffer = scene._gbufferTargets;
                    Extent2D full = pipeline._recordedSunViewport;
                    Extent2D dst = pipeline._recordedNormalConeSize;
                    NormalConeRoot root = new(
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                        GPUTextureId.Invalid,
                        cones.GetStorageId(0),
                        full.X,
                        full.Y,
                        dst.X,
                        dst.Y,
                        0u,
                        0u,
                        0u);
                    compute.Dispatch(pipeline._normalConeShader!, in root, new Extent3D(dst.X, dst.Y, 1u));
                    return;
                }

                uint srcMip = (uint)(passId - 1);
                uint dstMip = (uint)passId;
                Extent2D baseSize = pipeline._recordedNormalConeSize;
                uint srcW = Math.Max(1u, baseSize.X >> (int)srcMip);
                uint srcH = Math.Max(1u, baseSize.Y >> (int)srcMip);
                uint dstW = Math.Max(1u, baseSize.X >> (int)dstMip);
                uint dstH = Math.Max(1u, baseSize.Y >> (int)dstMip);
                NormalConeRoot mergeRoot = new(
                    GPUTextureId.Invalid,
                    GPUTextureId.Invalid,
                    GPUTextureId.Invalid,
                    GPUTextureId.FromSampled(cones),
                    cones.GetStorageId(dstMip),
                    srcW,
                    srcH,
                    dstW,
                    dstH,
                    1u,
                    srcMip,
                    0u);
                compute.Dispatch(pipeline._normalConeShader!, in mergeRoot, new Extent3D((dstW + 7u) / 8u, (dstH + 7u) / 8u, 1u));
            }
        }

        private sealed class TracerRtSunShadowPasses(TracerLightingPipeline pipeline) : IRenderGraphNode
        {
            private const int PassTrace1 = 0;
            private const int PassTrace2 = 1;
            private const int PassTemporal = 2;
            private const int PassSpatial = 3;

            private RGTexture _rawShadowRG;
            private RGTexture _tileMetaRG;
            private RGTexture _currHistRG;
            private RGTexture _currGeoRG;
            private RGTexture _prevHistRG;
            private RGTexture _prevGeoRG;

            void IRenderGraphNode.Setup(RenderGraphBuilder builder)
            {
                _rawShadowRG = default;
                _tileMetaRG = default;
                _currHistRG = default;
                _currGeoRG = default;
                _prevHistRG = default;
                _prevGeoRG = default;
                pipeline._frameRtSunShadowRG = default;

                if (!pipeline._recordedSunShadowActive)
                    return;

                World3DScene scene = pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                if (!gbuffer.Depth.IsValid || scene._frameViews.IsEmpty)
                    return;

                Extent2D viewport = pipeline._recordedSunViewport;
                uint tileW = (viewport.X + 7u) / 8u;
                uint tileH = (viewport.Y + 7u) / 8u;

                _rawShadowRG = builder.CreateTexture(new RGTextureDesc
                {
                    Name = "World3D.Tracer.RawSunShadow",
                    Extent = new Extent3D(viewport.X, viewport.Y, 1u),
                    Format = Format.Rg16Float,
                });
                _tileMetaRG = builder.CreateTexture(new RGTextureDesc
                {
                    Name = "World3D.Tracer.SunTileMeta",
                    Extent = new Extent3D(tileW, tileH, 1u),
                    Format = Format.R8Uint,
                });

                int currIdx = pipeline._recordedCurrSunHistoryIndex;
                _currHistRG = builder.ImportTexture(pipeline._sunShadowHistory[currIdx]!, "World3D.Tracer.SunShadowHist");
                _currGeoRG = builder.ImportTexture(pipeline._sunShadowPrevGeo[currIdx]!, "World3D.Tracer.SunShadowGeo");
                pipeline._frameRtSunShadowRG = builder.ImportTexture(pipeline._rtSunShadowOutput!, "World3D.Tracer.RtSunShadow");

                RGBuffer views = builder.ImportBuffer(scene._frameViews.Buffer!, "World3D.Views");
                bool hasTlas = pipeline._frameTlasRG.IsValid && scene._gpu.Directory != null;

                RenderGraphPassBuilder p1 = builder.AddPass("World3D.Tracer.RtSunShadow.Pass1", PassTrace1);
                p1.Read(views, RGUsage.ComputeRead);
                p1.Read(gbuffer.Depth, RGUsage.ComputeRead);
                p1.Read(gbuffer.Normal, RGUsage.ComputeRead);
                p1.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                if (pipeline._frameNormalConesRG.IsValid)
                    p1.Read(pipeline._frameNormalConesRG, RGUsage.ComputeRead);
                if (hasTlas)
                {
                    p1.Read(pipeline._frameTlasRG, RGUsage.ComputeRead);
                    scene._gpu.ReadTables(builder, p1, RGUsage.ComputeRead, materials: true);
                    scene._gpu.ReadAllGeometryPayloadPages(builder, p1, RGUsage.ComputeRead);
                }
                p1.Write(_rawShadowRG, RGUsage.ComputeWrite);
                p1.Write(_tileMetaRG, RGUsage.ComputeWrite);

                if (scene.Tracer.SunShadow.Pass2SampleCount > 0)
                {
                    RenderGraphPassBuilder p2 = builder.AddPass("World3D.Tracer.RtSunShadow.Pass2", PassTrace2);
                    p2.Read(views, RGUsage.ComputeRead);
                    p2.Read(gbuffer.Depth, RGUsage.ComputeRead);
                    p2.Read(gbuffer.Normal, RGUsage.ComputeRead);
                    p2.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                    p2.Read(_tileMetaRG, RGUsage.ComputeRead);
                    if (hasTlas)
                    {
                        p2.Read(pipeline._frameTlasRG, RGUsage.ComputeRead);
                        scene._gpu.ReadTables(builder, p2, RGUsage.ComputeRead, materials: true);
                        scene._gpu.ReadAllGeometryPayloadPages(builder, p2, RGUsage.ComputeRead);
                    }
                    p2.ReadWrite(_rawShadowRG, RGUsage.ComputeReadWrite);
                }

                RenderGraphPassBuilder temporal = builder.AddPass("World3D.Tracer.RtSunShadow.Temporal", PassTemporal);
                temporal.Read(gbuffer.Depth, RGUsage.ComputeRead);
                temporal.Read(gbuffer.Normal, RGUsage.ComputeRead);
                temporal.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                temporal.Read(gbuffer.Material, RGUsage.ComputeRead);
                temporal.Read(gbuffer.MotionVectors, RGUsage.ComputeRead);
                temporal.Read(_rawShadowRG, RGUsage.ComputeRead);
                if (pipeline._recordedSunHistoryValid)
                {
                    int prevIdx = pipeline._recordedPrevSunHistoryIndex;
                    _prevHistRG = builder.ImportTexture(pipeline._sunShadowHistory[prevIdx]!, "World3D.Tracer.SunShadowPrevHist");
                    _prevGeoRG = builder.ImportTexture(pipeline._sunShadowPrevGeo[prevIdx]!, "World3D.Tracer.SunShadowPrevGeo");
                    temporal.Read(_prevHistRG, RGUsage.ComputeRead);
                    temporal.Read(_prevGeoRG, RGUsage.ComputeRead);
                }
                temporal.Write(_currHistRG, RGUsage.ComputeWrite);
                temporal.Write(_currGeoRG, RGUsage.ComputeWrite);

                RenderGraphPassBuilder spatial = builder.AddPass("World3D.Tracer.RtSunShadow.Spatial", PassSpatial);
                spatial.Read(views, RGUsage.ComputeRead);
                spatial.Read(gbuffer.Depth, RGUsage.ComputeRead);
                spatial.Read(gbuffer.Normal, RGUsage.ComputeRead);
                spatial.Read(gbuffer.Emissive, RGUsage.ComputeRead);
                spatial.Read(_currHistRG, RGUsage.ComputeRead);
                spatial.Write(pipeline._frameRtSunShadowRG, RGUsage.ComputeWrite);
            }

            void IRenderGraphNode.Execute(in RenderGraphContext context, int passId)
            {
                World3DScene scene = pipeline._scene;
                GBufferTargets gbuffer = scene._gbufferTargets;
                Extent2D viewport = pipeline._recordedSunViewport;
                uint tileW = (viewport.X + 7u) / 8u;
                uint tileH = (viewport.Y + 7u) / 8u;
                World3DTracerSunShadowSettings settings = scene.Tracer.SunShadow;

                using RenderContext.ComputeScope compute = context.RenderContext.BeginCompute();

                if (passId is PassTrace1 or PassTrace2)
                {
                    bool hasTlas = pipeline._bvh.HasTlas && scene._gpu.Directory != null;
                    Tlas? tlas = hasTlas ? pipeline._bvh.ActiveTlas : null;
                    compute.SetRayQueryScene(tlas);

                    int p1Samples = Math.Clamp(settings.Pass1SampleCount, 1, 16);
                    int p2Samples = Math.Clamp(settings.Pass2SampleCount, 0, 16);
                    uint totalSamples = (uint)(p1Samples + p2Samples);

                    uint traceFlags = 0u;
                    if (hasTlas) traceFlags |= 1u;
                    if (settings.EnableAlphaMask) traceFlags |= 2u;
                    if (settings.EnableNormalConeCulling && pipeline._frameNormalConesRG.IsValid) traceFlags |= 4u;
                    if (settings.Enabled) traceFlags |= 8u;

                    Texture rawTex = context.GetTexture(_rawShadowRG);
                    Texture tileMetaTex = context.GetTexture(_tileMetaRG);

                    RtSunShadowRoot root = new(
                        scene._gpu.Directory?.View ?? default,
                        scene._frameViews.View,
                        default,
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                        pipeline._frameNormalConesRG.IsValid
                            ? GPUTextureId.FromSampled(context.GetTexture(pipeline._frameNormalConesRG))
                            : GPUTextureId.Invalid,
                        rawTex.GetStorageId(0),
                        passId == PassTrace1 ? tileMetaTex.GetStorageId(0) : GPUTextureId.FromSampled(tileMetaTex),
                        new Vector4(pipeline._recordedSunDir, pipeline._recordedTanSunAngularRadius),
                        viewport.X,
                        viewport.Y,
                        tileW,
                        tileH,
                        passId == PassTrace1 ? 0u : 1u,
                        (uint)(passId == PassTrace1 ? p1Samples : p2Samples),
                        passId == PassTrace1 ? 0u : (uint)p1Samples,
                        traceFlags,
                        pipeline._sunShadowFrameCounter,
                        Math.Max(settings.MaxDistanceMeters, 1f),
                        pipeline._recordedSunAngularRadiusRad,
                        totalSamples);
                    compute.Dispatch(pipeline._rtSunShadowShader!, in root, new Extent3D(tileW, tileH, 1u));
                    return;
                }

                uint denoiseFlags = 0u;
                if (pipeline._recordedSunHistoryValid) denoiseFlags |= 1u;
                if (settings.EnableTemporalDenoise) denoiseFlags |= 2u;
                if (settings.EnableSpatialDenoise) denoiseFlags |= 4u;

                if (passId == PassTemporal)
                {
                    RtSunShadowDenoiseRoot tempRoot = new(
                        scene._frameViews.View,
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.Material)),
                        GPUTextureId.FromSampled(context.GetTexture(gbuffer.MotionVectors)),
                        GPUTextureId.FromSampled(context.GetTexture(_rawShadowRG)),
                        pipeline._recordedSunHistoryValid ? GPUTextureId.FromSampled(context.GetTexture(_prevHistRG)) : GPUTextureId.Invalid,
                        pipeline._recordedSunHistoryValid ? GPUTextureId.FromSampled(context.GetTexture(_prevGeoRG)) : GPUTextureId.Invalid,
                        context.GetTexture(_currHistRG).GetStorageId(0),
                        context.GetTexture(_currGeoRG).GetStorageId(0),
                        GPUTextureId.Invalid,
                        viewport.X,
                        viewport.Y,
                        0u,
                        denoiseFlags,
                        pipeline._sunShadowFrameCounter,
                        Math.Clamp(settings.MaxTemporalHistoryFrames, 1, 64),
                        pipeline._recordedPenumbraProjScale,
                        Math.Clamp(settings.SpatialFilterMaxRadiusPixels, 0f, 32f),
                        0u);
                    compute.Dispatch(pipeline._rtSunShadowDenoiseShader!, in tempRoot, new Extent3D(tileW, tileH, 1u));
                    return;
                }

                RtSunShadowDenoiseRoot spatRoot = new(
                    scene._frameViews.View,
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Depth)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Normal)),
                    GPUTextureId.FromSampled(context.GetTexture(gbuffer.Emissive)),
                    GPUTextureId.Invalid,
                    GPUTextureId.Invalid,
                    GPUTextureId.Invalid,
                    GPUTextureId.FromSampled(context.GetTexture(_currHistRG)),
                    GPUTextureId.Invalid,
                    GPUTextureId.Invalid,
                    GPUTextureId.Invalid,
                    context.GetTexture(pipeline._frameRtSunShadowRG).GetStorageId(0),
                    viewport.X,
                    viewport.Y,
                    1u,
                    denoiseFlags,
                    pipeline._sunShadowFrameCounter,
                    Math.Clamp(settings.MaxTemporalHistoryFrames, 1, 64),
                    pipeline._recordedPenumbraProjScale,
                    Math.Clamp(settings.SpatialFilterMaxRadiusPixels, 0f, 32f),
                    0u);
                compute.Dispatch(pipeline._rtSunShadowDenoiseShader!, in spatRoot, new Extent3D(tileW, tileH, 1u));
            }
        }

        [StructLayout(LayoutKind.Sequential, Size = 48)]
        private readonly record struct NormalConeRoot(
            GPUTextureId DepthTex,
            GPUTextureId NormalTex,
            GPUTextureId EmissiveTex,
            GPUTextureId SrcConeTex,
            GPUTextureId DstConeTex,
            uint SrcWidth,
            uint SrcHeight,
            uint DstWidth,
            uint DstHeight,
            uint Mode,
            uint SrcMip,
            uint Reserved0);

        [StructLayout(LayoutKind.Sequential, Size = 112)]
        private readonly record struct RtSunShadowRoot(
            GPUBufferView Directory,
            GPUBufferView Views,
            GPUBufferView Counters,
            GPUTextureId DepthTex,
            GPUTextureId NormalTex,
            GPUTextureId EmissiveTex,
            GPUTextureId NormalConeTex,
            GPUTextureId RawShadowTex,
            GPUTextureId TileMetaTex,
            Vector4 SunDirAndTanRadius,
            uint Width,
            uint Height,
            uint TileWidth,
            uint TileHeight,
            uint Mode,
            uint SampleCount,
            uint SampleOffset,
            uint Flags,
            uint FrameIndex,
            float MaxDistance,
            float SunAngularRadiusRad,
            uint TotalSamples);

        [StructLayout(LayoutKind.Sequential, Size = 88)]
        private readonly record struct RtSunShadowDenoiseRoot(
            GPUBufferView Views,
            GPUTextureId DepthTex,
            GPUTextureId NormalTex,
            GPUTextureId EmissiveTex,
            GPUTextureId MaterialTex,
            GPUTextureId MotionTex,
            GPUTextureId RawShadowTex,
            GPUTextureId PrevHistoryTex,
            GPUTextureId PrevGeoTex,
            GPUTextureId OutHistoryTex,
            GPUTextureId OutGeoTex,
            GPUTextureId OutShadowTex,
            uint Width,
            uint Height,
            uint Mode,
            uint Flags,
            uint FrameIndex,
            float MaxHistory,
            float PenumbraProjScale,
            float MaxFilterRadiusPx,
            uint Reserved0);
    }
}
