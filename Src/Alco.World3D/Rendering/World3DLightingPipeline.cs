using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;

namespace Alco.World3D;

/// <summary>Selects the World3D lighting backend implementation.</summary>
public enum World3DLightingPipelineKind
{
    /// <summary>Uses hardware inline ray tracing when supported by the device, otherwise falls back to raster lighting.</summary>
    Auto = 0,

    /// <summary>Uses rasterized shadows, point shadow atlas, SSRTGI, voxel clipmap GI, and SSR.</summary>
    Raster = 1,

    /// <summary>Uses hardware inline ray-query acceleration structures, RT sun shadows, and ray-traced lighting passes.</summary>
    Tracer = 2,
}

/// <summary>Controls the directional sun and procedural sky used to light a World3D scene.</summary>
public readonly record struct World3DLighting
{
    /// <summary>Creates the default daylight illumination.</summary>
    public World3DLighting() { }

    /// <summary>Direction toward the sun with +Z up. It is normalized before use; a zero vector uses +Z.</summary>
    public Vector3 DirectionToSun { get; init; } = ProceduralSkyUtility.GetDirectionToSun(10.0f);

    /// <summary>Linear RGB tint multiplied by atmospheric sun transmittance.</summary>
    public Vector3 SunColor { get; init; } = new(1.0f, 1.0f, 0.94f);

    /// <summary>Direct sunlight intensity before twilight fading.</summary>
    public float SunIntensity { get; init; } = 8.0f;

    /// <summary>Rayleigh scattering density multiplier.</summary>
    public float RayleighScale { get; init; } = 1.0f;

    /// <summary>Mie scattering density multiplier.</summary>
    public float MieScale { get; init; } = 0.3f;

    /// <summary>Visible sky Mie phase anisotropy; zero is isotropic.</summary>
    public float MieAnisotropy { get; init; } = 0.9f;

    /// <summary>Linear exposure of atmospheric scattering and the night radiance floor.</summary>
    public float SkyExposure { get; init; } = 1.0f;

    /// <summary>Brightness of visible stars after sunset.</summary>
    public float StarIntensity { get; init; } = 1.0f;

    /// <summary>Baseline sky radiance at night.</summary>
    public float NightFloor { get; init; } = 0.05f;

    /// <summary>Solar radiance driving atmospheric scattering, independent of direct lighting intensity.</summary>
    public float SunRadianceScale { get; init; } = 20.0f;

    /// <summary>Strength of the diffuse ground and sky bounce floor.</summary>
    public float AmbientFloor { get; init; } = 0f;

    /// <summary>Linear RGB tint of the daylight skylight's horizon, without changing luminance.</summary>
    public Vector3 SkylightHorizonTint { get; init; } = new(1.50f, 1.12f, 1.0f);

    /// <summary>Linear RGB tint of the daylight skylight's zenith, without changing luminance.</summary>
    public Vector3 SkylightZenithTint { get; init; } = new(0.84f, 0.74f, 1.0f);

    /// <summary>Filtered sky saturation for ambient light, from zero (gray) to one (full color).</summary>
    public float AmbientSaturation { get; init; } = 1.0f;

    /// <summary>Cosine of the visible sun disc's angular radius.</summary>
    public float SunDiscCosRadius { get; init; } = 0.9995f;

    /// <summary>HDR brightness of the visible sun disc. Zero hides it without affecting direct lighting.</summary>
    public float SunDiscBrightness { get; init; } = 18.0f;
}

public sealed partial class World3DScene
{
    private const uint ShadowFlagEnabled = 1u;
    private const uint ShadowFlagUseMinMax = 2u;
    private const uint ShadowFlagStaticFarActive = 4u;
    private const uint ShadowFlagFarHeightActive = 8u;
    private const uint ShadowFlagRsmActive = 16u;
    private const uint ShadowFlagHiZActive = 32u;
    private const uint ShadowFlagCloudShadowActive = 64u;
    private const uint ShadowFlagRtSunShadow = 128u;
    private const uint ShadowFlagTlasActive = 256u;
    private const uint ShadowFlagAlphaMask = 512u;

    private World3DLighting? _cachedDeferredLighting;
    private DeferredLightingRoot _cachedDeferredEnvironment;

    private interface ILightingPipeline : IDisposable
    {
        bool RequiresHiZ { get; }
        bool UsesRayQuerySunShadow { get; }
        BufferSlice ShadowFrameData { get; }
        float IndirectDiffuseIntensity { get; }
        double LastRecordedLocalLightCpuMilliseconds { get; }

        void RegisterPreLightingNodes(RenderGraph graph, RenderChain chain);
        void RegisterPostAtmosphereNodes(RenderGraph graph, RenderChain chain);

        void AppendCullViews(RenderContext context, in World3DCamera camera, in World3DView primaryView,
            List<World3DView> views, List<World3DCullViewGpu> cullViews, List<uint> targetSlots);

        void PrepareFrame(RenderContext context, in World3DCamera camera, Extent2D viewport,
            in World3DView primaryView, float deltaTime);

        void ReconcileFrame(bool submitted);

        void OnGeometryLodCompleted(GeometryEntry geometry, int lod);
        void OnGeometryRemoved(GeometryEntry geometry);
        void OnInstanceAdded(int slot, InstanceEntry instance);
        void OnInstanceUpdated(int slot, InstanceEntry previous, InstanceEntry current);
        void OnInstanceRemoved(int slot, InstanceEntry instance);
        void OnMaterialUpdated(MaterialEntry material, MaterialRoute previousRoute, MaterialRoute nextRoute,
            in MaterialGpu previousGpu, in MaterialGpu nextGpu);
        void OnLocalLightUpdated(int slot, uint generation, in World3DPointLight previous, in World3DPointLight current);
        void OnLocalLightRemoved(int slot, uint generation);

        void DeclareVolumetricLightReads(RenderGraphBuilder builder, RenderGraphPassBuilder pass);
        void DeclareForwardLightingReads(RenderGraphBuilder builder, RenderGraphPassBuilder pass);
        Tlas? GetActiveRayQueryScene(in RenderGraphContext context);
        GPUBufferView GetForwardLocalLightingView(in RenderGraphContext context);
        bool TryGetForwardIndirectDiffuse(in RenderGraphContext context, out GPUTextureId texture);
        bool TryReadSsrtgiCoverage(out float screenWeight);
        bool TryReadSsrtgiWork(out World3DSsrtgiWork work);
    }

    private ref readonly DeferredLightingRoot EnsureDeferredEnvironment()
    {
        World3DLighting lighting = Lighting;
        if (_cachedDeferredLighting != lighting)
        {
            EvaluateFilteredSkyAndSun(in lighting, out Vector3 directionToSun, out Vector3 sunColor,
                out float sunIntensity, out Vector3 horizon, out Vector3 zenith);
            _cachedDeferredLighting = lighting;
            _cachedDeferredEnvironment = new DeferredLightingRoot
            {
                SunDirectionAndIntensity = new Vector4(directionToSun, sunIntensity),
                SunColorAndDiscCosRadius = new Vector4(sunColor, Math.Clamp(lighting.SunDiscCosRadius, 0.0f, 0.9999999f)),
                Atmosphere = new Vector4(lighting.RayleighScale, lighting.MieScale,
                    Math.Clamp(lighting.MieAnisotropy, -0.99f, 0.99f), lighting.SkyExposure),
                Sky = new Vector4(lighting.StarIntensity, lighting.NightFloor, lighting.SunRadianceScale, lighting.AmbientFloor),
                SkyHorizonAndDiscBrightness = new Vector4(horizon, lighting.SunDiscBrightness),
                SkyZenith = new Vector4(zenith, 0.0f),
            };
        }
        return ref _cachedDeferredEnvironment;
    }

    private DeferredLightingRoot GetDeferredEnvironment() => EnsureDeferredEnvironment();

    [StructLayout(LayoutKind.Explicit, Size = 96)]
    private readonly record struct World3DCascadeGpu(
        [field: FieldOffset(0)] Matrix4x4 LightViewProj,
        [field: FieldOffset(64)] World3DCell CascadeCell,
        [field: FieldOffset(80)] Vector4 CascadeLocal);

    [StructLayout(LayoutKind.Explicit, Size = 672)]
    private readonly record struct World3DShadowFrameGpu(
        [field: FieldOffset(0)] World3DCascadeGpu Cascade0,
        [field: FieldOffset(96)] World3DCascadeGpu Cascade1,
        [field: FieldOffset(192)] World3DCascadeGpu Cascade2,
        [field: FieldOffset(288)] World3DCascadeGpu Cascade3,
        [field: FieldOffset(384)] World3DCascadeGpu Cascade4,
        [field: FieldOffset(480)] Vector4 CascadeSplits,
        [field: FieldOffset(496)] Vector4 FarCascadeParams,
        [field: FieldOffset(512)] Vector4 ResolutionParams,
        [field: FieldOffset(528)] Vector4 FarHeightParams,
        [field: FieldOffset(544)] Vector4 SunDirectionParams,
        [field: FieldOffset(560)] Vector4 RsmParams,
        [field: FieldOffset(576)] uint Flags,
        [field: FieldOffset(580)] uint HiZMip0Width,
        [field: FieldOffset(584)] uint HiZMip0Height,
        [field: FieldOffset(588)] uint HiZMipCount,
        [field: FieldOffset(592)] uint DebugView,
        [field: FieldOffset(596)] uint RsmResolution,
        [field: FieldOffset(600)] uint FarHeightResolution,
        [field: FieldOffset(604)] uint FarHeightMipCount,
        [field: FieldOffset(608)] GPUTextureId ShadowArray,
        [field: FieldOffset(612)] GPUTextureId ShadowMinMaxArray,
        [field: FieldOffset(616)] GPUTextureId FarHeightTex,
        [field: FieldOffset(620)] GPUTextureId HiZTex,
        [field: FieldOffset(624)] GPUTextureId RsmFluxTex,
        [field: FieldOffset(628)] GPUTextureId RsmNormalTex,
        [field: FieldOffset(632)] GPUTextureId CloudShadowTex,
        [field: FieldOffset(636)] GPUTextureId RtSunShadowTex,
        [field: FieldOffset(640)] Vector4 CloudShadowOriginAndExtent,
        [field: FieldOffset(656)] Vector4 CloudShadowAltitudeParams);

    [StructLayout(LayoutKind.Sequential, Size = 208)]
    private struct DeferredLightingRoot
    {
        public GPUBufferView Views;
        public GPUBufferView ShadowFrame;
        public GPUTextureId Albedo;
        public GPUTextureId Normal;
        public GPUTextureId Material;
        public GPUTextureId Emissive;
        public GPUTextureId Depth;
        public GPUTextureId Hdr;
        public GPUTextureId GiDiffuse;
        public GPUTextureId GiSpecular;
        public Vector4 SunDirectionAndIntensity;
        public Vector4 SunColorAndDiscCosRadius;
        public Vector4 Atmosphere;
        public Vector4 Sky;
        public Vector4 SkyHorizonAndDiscBrightness;
        public Vector4 SkyZenith;
        public GPUBufferView LocalLighting;
        public GPUTextureId GiRawDiffuse;
        public GPUTextureId MotionVectors;
        public uint GiFlags;
        public float GiDiffuseScale;
        public float GiSpecularScale;
        public float EmissiveBoost;
        public GPUTextureId BounceSource;
        public GPUTextureId DirectBase;
        public GPUTextureId SsrtgiCoverage;
        public GPUTextureId PreviousGiGeometry;
        public GPUTextureId ReceiverOffsets;
        public uint TraceFrameIndex;
        public GPUTextureId BentCones;
        public float BentConeSpecOccScale;
    }

    private static void EvaluateFilteredSkyAndSun(
        in World3DLighting lighting,
        out Vector3 directionToSun,
        out Vector3 sunColor,
        out float sunIntensity,
        out Vector3 horizon,
        out Vector3 zenith)
    {
        float lengthSquared = lighting.DirectionToSun.LengthSquared();
        directionToSun = lengthSquared > 0.0f && float.IsFinite(lengthSquared)
            ? lighting.DirectionToSun / MathF.Sqrt(lengthSquared)
            : Vector3.UnitZ;
        sunColor = ProceduralSkyUtility.GetSunColor(directionToSun) * lighting.SunColor;
        sunIntensity = lighting.SunIntensity * ProceduralSkyUtility.GetSunLightScale(directionToSun);
        ProceduralSkyUtility.GetSkyRadianceGradient(directionToSun, lighting.RayleighScale, lighting.MieScale,
            lighting.SkyExposure, lighting.NightFloor, lighting.SunRadianceScale, out Vector3 rawHorizon, out Vector3 rawZenith);

        float daylight = EasingUtility.SmoothStep(Math.Clamp(directionToSun.Z / 0.25f, 0.0f, 1.0f));
        Vector3 horizonTint = Vector3.Lerp(Vector3.One, lighting.SkylightHorizonTint, daylight);
        Vector3 zenithTint = Vector3.Lerp(Vector3.One, lighting.SkylightZenithTint, daylight);
        float saturation = Math.Clamp(lighting.AmbientSaturation, 0.0f, 1.0f);
        horizon = GradeSkylight(rawHorizon, horizonTint, saturation);
        zenith = GradeSkylight(rawZenith, zenithTint, saturation);
    }

    private static Vector3 GradeSkylight(Vector3 radiance, Vector3 tint, float saturation)
    {
        Vector3 luminanceWeights = new(0.2126f, 0.7152f, 0.0722f);
        float luminance = Vector3.Dot(radiance, luminanceWeights);
        Vector3 tinted = radiance * tint;
        float tintedLuminance = Vector3.Dot(tinted, luminanceWeights);
        if (tintedLuminance <= 0.0f)
            return Vector3.Zero;
        return Vector3.Lerp(new Vector3(luminance), tinted * (luminance / tintedLuminance), saturation);
    }
}
