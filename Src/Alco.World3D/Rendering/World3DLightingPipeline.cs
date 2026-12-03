using System.Numerics;
using Alco.Graphics;

namespace Alco.World3D;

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
    public float AmbientFloor { get; init; } = 0.25f;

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
    private interface ILightingPipeline : IDisposable
    {
        bool RequiresHiZ { get; }
        BufferSlice ShadowFrameData { get; }
        float IndirectDiffuseIntensity { get; }

        void RegisterPreLightingNodes(RenderGraph graph, RenderChain chain);
        void RegisterPostAtmosphereNodes(RenderGraph graph, RenderChain chain);

        void AppendCullViews(RenderContext context, in World3DCamera camera, in World3DView primaryView,
            List<World3DView> views, List<World3DCullViewGpu> cullViews, List<uint> targetSlots);

        void PrepareFrame(RenderContext context, in World3DCamera camera, Extent2D viewport,
            in World3DView primaryView, float deltaTime);

        void ReconcileFrame(bool submitted);

        void OnGeometryLodCompleted(GeometryEntry geometry, int lod);
        void OnInstanceAdded(int slot, InstanceEntry instance);
        void OnInstanceUpdated(int slot, InstanceEntry previous, InstanceEntry current);
        void OnInstanceRemoved(int slot, InstanceEntry instance);
        void OnMaterialUpdated(MaterialEntry material, MaterialRoute previousRoute, MaterialRoute nextRoute,
            in MaterialGpu previousGpu, in MaterialGpu nextGpu);
        void OnLocalLightUpdated(int slot, uint generation, in World3DPointLight previous, in World3DPointLight current);
        void OnLocalLightRemoved(int slot, uint generation);

        void DeclareVolumetricLightReads(RenderGraphBuilder builder, RenderGraphPassBuilder pass);
        void DeclareForwardLightingReads(RenderGraphBuilder builder, RenderGraphPassBuilder pass);
        GPUBufferView GetForwardLocalLightingView(in RenderGraphContext context);
        bool TryGetForwardIndirectDiffuse(in RenderGraphContext context, out GPUTextureId texture);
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
