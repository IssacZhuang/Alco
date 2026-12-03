using System.Runtime.InteropServices;

namespace Alco.World3D;

/// <summary>Configures screen-space diffuse tracing and the sparse voxel clipmaps used by RasterGI.</summary>
public sealed class World3DRasterGiSettings
{
    /// <summary>Gets or sets whether RasterGI updates and indirect illumination are active.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets whether nearby diffuse rays try screen space before tracing the voxel clipmap.</summary>
    public bool SsrtgiEnabled { get; set; } = true;

    /// <summary>Gets or sets whether screen-space diffuse and its sky visibility are shown without voxel or RSM fallback.</summary>
    public bool SsrtgiOnly { get; set; }

    /// <summary>Gets or sets whether SSRTGI integrates eight hemisphere directions instead of four.</summary>
    public bool SsrtgiReference { get; set; }

    /// <summary>Gets or sets the maximum screen-space ray length in meters, clamped to [0.05, 32].</summary>
    public float SsrtgiMaxDistanceMeters { get; set; } = 32f;

    /// <summary>Gets or sets the base voxel resolution per axis for each clipmap cascade (power of two in [32, 256]).</summary>
    public int Resolution { get; set; } = 128;

    /// <summary>Gets or sets the finest cascade voxel size in meters.</summary>
    public float BaseVoxelSize { get; set; } = 0.25f;

    /// <summary>Gets or sets the persistent static sparse brick pool capacity in 8x8x8 bricks.</summary>
    public int StaticBrickPoolCapacity { get; set; } = 8192;

    /// <summary>Gets or sets the transient dynamic sparse brick pool capacity in 8x8x8 bricks.</summary>
    public int DynamicBrickPoolCapacity { get; set; } = 2048;

    /// <summary>Gets or sets how many finest clipmap cascades accept dynamic instances ([0, 4]).</summary>
    public int DynamicLevelCount { get; set; } = 2;

    /// <summary>Gets or sets the per-frame newly dirty static brick budget for cascades 0..3.</summary>
    public int[] StaticBrickBudgets { get; set; } = [1024, 512, 256, 256];

    /// <summary>Gets or sets whether cascade resets drain up to the full static pool in a single frame instead of obeying <see cref="StaticBrickBudgets"/>.</summary>
    public bool BootstrapFullVolumeOnReset { get; set; }

    /// <summary>Gets or sets the emissive contribution to screen-space and voxel bounce, without changing visible emission.</summary>
    public float EmissiveBoost { get; set; } = 1.0f;

    /// <summary>Gets or sets the indirect diffuse GI contribution multiplier.</summary>
    public float IndirectDiffuseIntensity { get; set; } = 1.0f;

    /// <summary>Gets or sets the indirect specular cone-tracing contribution multiplier.</summary>
    public float IndirectSpecularIntensity { get; set; } = 1.0f;

    /// <summary>Gets or sets the multi-bounce directional propagation retention factor per sweep.</summary>
    public float PropagationDecay { get; set; } = 0.88f;

    /// <summary>Gets or sets the base GI convergence rate (1/s) for stable lighting; glossy reflections and lighting changes converge faster.</summary>
    public float TemporalBlendSpeed { get; set; } = 8.0f;

    /// <summary>Gets or sets whether GI traces one rotating sample per 2×2 pixel block and reconstructs the full-resolution result.</summary>
    public bool HalfResolutionTrace { get; set; } = true;

    /// <summary>Gets or sets the maximum number of point lights injected into RasterGI, clamped to [0, 256].</summary>
    public int MaxPointLights { get; set; } = 64;
}

/// <summary>Stores the GPU-driven RasterGI brick pool, fallback, and indirect dispatch counters read back with low frequency.</summary>
[StructLayout(LayoutKind.Sequential, Size = 40)]
public readonly record struct World3DRasterGiGpuCounters(
    uint StaticUsedBricks,
    uint StaticAllocatedThisFrame,
    uint StaticReclaimedThisFrame,
    uint StaticFallbackBricks,
    uint StaticDirtyQueued,
    uint StaticDirtyDispatched,
    uint DynamicUsedBricks,
    uint DynamicFallbackBricks,
    uint ChunkCandidateInstances,
    uint BrickDispatchChunks);

/// <summary>Summarizes the recorded RasterGI state and latest async GPU readback counters for one frame.</summary>
public readonly record struct World3DRasterGiStats(
    bool Enabled,
    int Resolution,
    int CascadeCount,
    float BaseVoxelSize,
    int StaticPoolCapacity,
    int DynamicPoolCapacity,
    int EvictedStaticBricksThisFrame,
    int ResetCascadeMask,
    int ShiftedCascadeMask,
    int PointLightCount,
    World3DRasterGiGpuCounters LastReadbackCounters);
