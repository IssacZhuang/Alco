using System.Runtime.InteropServices;

namespace Alco.World3D;

/// <summary>Configures BVH level-of-detail selection, build/compaction budgets, and TLAS update behavior.</summary>
public sealed class World3DTracerBvhSettings
{
    /// <summary>Gets or sets the soft per-frame GPU build byte budget for newly queued BLAS uploads.</summary>
    public ulong BuildBudgetBytesPerFrame { get; set; } = 16 * 1024 * 1024;

    /// <summary>Gets or sets the soft per-frame GPU copy byte budget for async BLAS compaction.</summary>
    public ulong CompactionBudgetBytesPerFrame { get; set; } = 8 * 1024 * 1024;

    /// <summary>Gets or sets whether newly built BLASes request async compaction.</summary>
    public bool EnableCompaction { get; set; } = true;

    /// <summary>Gets or sets the minimum triangle count required before requesting BLAS compaction.</summary>
    public uint CompactionMinTriangles { get; set; } = 16;

    /// <summary>Gets or sets whether transform-only updates prefer incremental TLAS refits when supported.</summary>
    public bool EnableTlasRefit { get; set; } = true;

    /// <summary>Gets or sets the maximum consecutive TLAS refits before forcing a full rebuild.</summary>
    public int MaxConsecutiveTlasRefits { get; set; } = 16;

    /// <summary>Gets or sets a multiplier applied to camera distance when selecting BLAS LODs.</summary>
    public float LodDistanceScale { get; set; } = 1.0f;

    /// <summary>Gets or sets an additive bias in meters applied after distance scaling when selecting BLAS LODs.</summary>
    public float LodDistanceBiasMeters { get; set; }

    /// <summary>Gets or sets the relative hysteresis deadband fraction preventing rapid BLAS LOD oscillation.</summary>
    public float LodHysteresisFraction { get; set; } = 0.1f;

    /// <summary>Gets or sets the maximum distance in meters from the camera included in the ray-tracing TLAS; nonpositive is unlimited.</summary>
    public float MaxDistanceMeters { get; set; } = 4096f;

    /// <summary>Gets or sets the distance threshold in meters beyond which static casters use the far-proxy mask bit.</summary>
    public float FarProxyDistanceMeters { get; set; } = 256f;
}

/// <summary>Configures 2-pass adaptive ray-traced directional sun soft shadows and contact-hardening denoising.</summary>
public sealed class World3DTracerSunShadowSettings
{
    /// <summary>Gets or sets whether ray-traced directional sun shadows are enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the sun disc angular radius in degrees controlling penumbra softness.</summary>
    public float SunAngularRadiusDegrees { get; set; } = 0.53f;

    /// <summary>Gets or sets the maximum shadow ray trace distance in meters.</summary>
    public float MaxDistanceMeters { get; set; } = 4096f;

    /// <summary>Gets or sets the number of coarse probe shadow rays per pixel in Pass 1.</summary>
    public int Pass1SampleCount { get; set; } = 1;

    /// <summary>Gets or sets the number of additional shadow rays per pixel in penumbra/edge tiles during Pass 2.</summary>
    public int Pass2SampleCount { get; set; } = 3;

    /// <summary>Gets or sets whether non-opaque alpha-masked geometry evaluates base-color alpha along shadow rays.</summary>
    public bool EnableAlphaMask { get; set; } = true;

    /// <summary>Gets or sets whether the 8x8 normal-cone pyramid culls back-facing tiles before tracing.</summary>
    public bool EnableNormalConeCulling { get; set; } = true;

    /// <summary>Gets or sets whether sqrt-domain temporal reprojection and variance clamping are active.</summary>
    public bool EnableTemporalDenoise { get; set; } = true;

    /// <summary>Gets or sets whether blocker-distance contact-hardening spatial bilateral filtering is active.</summary>
    public bool EnableSpatialDenoise { get; set; } = true;

    /// <summary>Gets or sets the maximum temporal accumulation history length in frames.</summary>
    public int MaxTemporalHistoryFrames { get; set; } = 12;

    /// <summary>Gets or sets the maximum spatial filter radius in pixels for wide far-blocker penumbrae.</summary>
    public float SpatialFilterMaxRadiusPixels { get; set; } = 10f;

    /// <summary>Gets or sets the multiplier scaling contact-hardening spatial filter width from blocker distance.</summary>
    public float ContactHardeningScale { get; set; } = 1.0f;
}

/// <summary>Configures screen-space diffuse GI, BVH fallback tracing, and the world-space radiance cache.</summary>
public sealed class World3DTracerGiSettings
{
    /// <summary>Gets or sets whether hardware ray-traced indirect illumination is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets whether nearby diffuse rays trace screen space before falling back to BVH rays.</summary>
    public bool SsrtgiEnabled { get; set; }

    /// <summary>Gets or sets whether Screen-Space ReSTIR GI spatiotemporal reservoir reuse is enabled in direct BVH GI mode.</summary>
    public bool RestirGiEnabled { get; set; } = true;

    /// <summary>Gets or sets whether SSRTGI runs without BVH fallback or radiance caching.</summary>
    public bool SsrtgiOnly { get; set; }

    /// <summary>Gets or sets whether SSRTGI integrates eight hemisphere directions instead of four.</summary>
    public bool SsrtgiReference { get; set; }

    /// <summary>Gets or sets whether diagnostic work counters are collected during GI tracing.</summary>
    public bool SsrtgiWorkDiagnostics { get; set; }

    /// <summary>Gets or sets the maximum screen-space ray length in meters, clamped to [0.05, 32].</summary>
    public float SsrtgiMaxDistanceMeters { get; set; } = 8f;

    /// <summary>Gets or sets the base SSRTGI diffuse rays per receiver (2, 4, or 8).</summary>
    public int SsrtgiRaysPerReceiver { get; set; } = 2;

    /// <summary>Gets or sets whether SSRTGI reduces flat converged cells from 4 rays down to 2 rays per trace cell.</summary>
    public bool SsrtgiAdaptiveRayBudget { get; set; } = true;

    /// <summary>Gets or sets whether SSRTGI samples prefiltered mips of BounceSource on distant screen hits.</summary>
    public bool SsrtgiBounceMipEnabled { get; set; } = true;

    /// <summary>Gets or sets whether SVGF variance-guided temporal accumulation and edge-avoiding À-Trous filtering are enabled.</summary>
    public bool SsrtgiSvgfEnabled { get; set; } = true;

    /// <summary>Gets or sets the number of À-Trous spatial filtering iterations applied to diffuse GI output, clamped to [0, 4].</summary>
    public int SsrtgiAtrousIterations { get; set; } = 3;

    /// <summary>Gets or sets whether GI traces one receiver per 2x2 pixel block.</summary>
    public bool HalfResolutionTrace { get; set; } = true;

    /// <summary>Gets or sets whether screen-space bent cones are computed for specular occlusion.</summary>
    public bool BentConesEnabled { get; set; } = true;

    /// <summary>Gets or sets the world-space sampling radius in meters for screen-space bent cones.</summary>
    public float BentConeRadiusMeters { get; set; } = 1.0f;

    /// <summary>Gets or sets the specular occlusion strength applied from screen-space bent cones, clamped to [0, 1].</summary>
    public float BentConeSpecularOcclusion { get; set; } = 1.0f;

    /// <summary>Gets or sets the emissive multiplier applied inside GI bounce passes.</summary>
    public float EmissiveBoost { get; set; } = 1.0f;

    /// <summary>Gets or sets the indirect diffuse GI contribution multiplier.</summary>
    public float IndirectDiffuseIntensity { get; set; } = 1.0f;

    /// <summary>Gets or sets the indirect specular fallback contribution multiplier.</summary>
    public float IndirectSpecularIntensity { get; set; } = 1.0f;

    /// <summary>Gets or sets the base GI temporal convergence rate (1/s).</summary>
    public float TemporalBlendSpeed { get; set; } = 3.0f;

    /// <summary>Gets or sets the maximum world-space GI ray trace distance in meters.</summary>
    public float MaxTraceDistanceMeters { get; set; } = 64f;

    /// <summary>Gets or sets whether non-opaque alpha-masked triangles evaluate cutout alpha along GI rays.</summary>
    public bool EnableAlphaMask { get; set; } = true;

    /// <summary>Gets or sets the maximum number of point lights evaluated on BVH GI hit surfaces.</summary>
    public int MaxPointLights { get; set; } = 64;

    /// <summary>Gets or sets whether the world-space spatial hash radiance cache is active for multi-bounce GI.</summary>
    public bool RadianceCacheEnabled { get; set; } = true;

    /// <summary>Gets or sets whether cold or periodically refreshed BVH GI hits trace a secondary bounce ray.</summary>
    public bool RadianceCacheSecondaryBounce { get; set; } = true;

    /// <summary>Gets or sets the multi-bounce multiplier applied to radiance cache irradiance on bounce hits.</summary>
    public float RadianceCacheMultiBounceIntensity { get; set; } = 1.0f;

    /// <summary>Gets or sets the maximum effective EMA sample window for steady-state radiance cache convergence.</summary>
    public float RadianceCacheEmaMaxSamples { get; set; } = 24f;

    /// <summary>Gets or sets the minimum temporal EMA blend factor per frame when updating occupied cache slots.</summary>
    public float RadianceCacheMinAlpha { get; set; } = 0.04f;

    /// <summary>Gets or sets the number of unreferenced frames before an LRU radiance cache slot is evicted.</summary>
    public int RadianceCacheMaxIdleFrames { get; set; } = 180;

    /// <summary>Gets or sets whether GPU radiance cache slot and lookup counters are collected for readback.</summary>
    public bool RadianceCacheCollectCounters { get; set; }
}

/// <summary>Stores per-frame GPU counters read back from the world-space spatial hash radiance cache.</summary>
/// <param name="ActiveSlots">Number of occupied hash table slots surviving the frame maintenance pass.</param>
/// <param name="EvictedThisFrame">Number of expired LRU slots cleared during maintenance.</param>
/// <param name="InjectedSamples">Total screen and secondary bounce samples accumulated into active slots.</param>
/// <param name="LookupHits">Total multi-bounce cache queries that resolved a warmed slot.</param>
/// <param name="LookupMisses">Total multi-bounce cache queries that missed or found an unwarmed slot.</param>
/// <param name="InsertOverflows">Total injections dropped because all 8 ways of the target hash set were occupied.</param>
/// <param name="SecondaryRays">Total secondary bounce BVH rays traced to warm or refresh cache slots.</param>
/// <param name="Reserved0">Reserved padding field.</param>
[StructLayout(LayoutKind.Sequential, Size = 32)]
public readonly record struct World3DTracerRadianceCacheCounters(
    uint ActiveSlots,
    uint EvictedThisFrame,
    uint InjectedSamples,
    uint LookupHits,
    uint LookupMisses,
    uint InsertOverflows,
    uint SecondaryRays,
    uint Reserved0);

/// <summary>Summarizes the recorded tracer GI and radiance cache state for one frame.</summary>
/// <param name="Enabled">True when tracer GI recorded passes for the frame.</param>
/// <param name="RadianceCacheEnabled">True when the world-space radiance cache was active for multi-bounce GI.</param>
/// <param name="RadianceCacheFrameIndex">Monotonic radiance cache maintenance frame index used for LRU age tracking.</param>
/// <param name="PointLightCount">Number of scene point lights uploaded for BVH hit evaluation.</param>
/// <param name="CollectsCounters">True when radiance cache GPU counter collection was enabled for the frame.</param>
/// <param name="LastReadbackCounters">Most recently read back radiance cache counters.</param>
public readonly record struct World3DTracerGiStats(
    bool Enabled,
    bool RadianceCacheEnabled,
    uint RadianceCacheFrameIndex,
    int PointLightCount,
    bool CollectsCounters,
    World3DTracerRadianceCacheCounters LastReadbackCounters);

/// <summary>Configures the hardware inline ray-tracing lighting pipeline.</summary>
public sealed class World3DTracerSettings
{
    /// <summary>Gets the acceleration structure management configuration.</summary>
    public World3DTracerBvhSettings Bvh { get; } = new();

    /// <summary>Gets the ray-traced sun soft shadow configuration.</summary>
    public World3DTracerSunShadowSettings SunShadow { get; } = new();

    /// <summary>Gets the global illumination and radiance cache configuration.</summary>
    public World3DTracerGiSettings Gi { get; } = new();
}

/// <summary>Summarizes acceleration structure residency, compaction, and shadow status for the latest recorded tracer frame.</summary>
public readonly record struct World3DTracerStats(
    bool Active,
    bool HasTlas,
    int ActiveTlasInstanceCount,
    int ResidentBlasCount,
    int CompactedBlasCount,
    int PendingBlasBuildCount,
    int PendingBlasCompactionCount,
    int FrameBlasBuilds,
    int FrameBlasCompactions,
    ulong TotalBlasBytes,
    ulong TotalBlasSavedBytes,
    ulong ActiveTlasBytes,
    bool TlasRebuiltThisFrame,
    bool TlasRefittedThisFrame,
    World3DCell TlasOriginAnchorCell,
    int Lod0InstanceCount,
    int Lod1InstanceCount,
    int Lod2InstanceCount,
    int Lod3InstanceCount,
    bool SunShadowEnabled,
    uint NormalConeMipCount);
