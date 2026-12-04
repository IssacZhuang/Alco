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

/// <summary>Configures the hardware inline ray-tracing lighting pipeline.</summary>
public sealed class World3DTracerSettings
{
    /// <summary>Gets the acceleration structure management configuration.</summary>
    public World3DTracerBvhSettings Bvh { get; } = new();

    /// <summary>Gets the ray-traced sun soft shadow configuration.</summary>
    public World3DTracerSunShadowSettings SunShadow { get; } = new();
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
