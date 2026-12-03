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

    /// <summary>Gets or sets whether to count diffuse trace work, including voxel-only tracing, for on-demand readback.</summary>
    public bool SsrtgiWorkDiagnostics { get; set; }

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

    /// <summary>Gets or sets whether GI traces one receiver per 2×2 pixel block. Screen GI can select an otherwise unrepresented depth layer.</summary>
    public bool HalfResolutionTrace { get; set; } = true;

    /// <summary>Gets or sets the maximum number of point lights injected into RasterGI, clamped to [0, 256].</summary>
    public int MaxPointLights { get; set; } = 64;
}

/// <summary>Counts diffuse screen-space traversal and voxel cone work for one RasterGI trace dispatch.</summary>
/// <param name="Receivers">Trace samples with a receiver, excluding sky and padding.</param>
/// <param name="ScreenReceivers">Receivers that selected screen-space tracing.</param>
/// <param name="HemisphereRejected">Directions rejected by the receiver's geometric horizon before marching.</param>
/// <param name="MarchedRays">Directions passed to the screen-space marcher.</param>
/// <param name="FullSurfaceHits">Eligible surface hits with full screen weight.</param>
/// <param name="PartialSurfaceHits">Eligible surface hits with partial screen weight.</param>
/// <param name="IneligibleSurfaceHits">Surface hits that cannot supply diffuse bounce.</param>
/// <param name="FrustumExits">Finite clear intervals ending at the viewport or near plane instead of the requested range.</param>
/// <param name="BudgetExits">Unresolved finite rays that ran out of cell advances, excluding optional sky proofs.</param>
/// <param name="SkyProofs">Additional corridors actually marched after a clear finite interval and a zero-depth vanishing point.</param>
/// <param name="SkyHits">Rays that reached verified sky.</param>
/// <param name="HiZLoads">Hierarchical depth samples read during traversal.</param>
/// <param name="DepthLoads">Full-resolution depth samples read during traversal.</param>
/// <param name="PlaneTests">Surface plane intersection tests.</param>
/// <param name="ScreenFallbackCones">Actual diffuse cone calls after screen selection, including invalid ray origins.</param>
/// <param name="DirectVoxelCones">Actual diffuse cone calls on receivers that did not select screen tracing.</param>
/// <param name="ClearRays">Rays with a verified finite clear segment but no surface or sky hit.</param>
/// <param name="InvalidRays">Rays reported invalid by the screen-space marcher.</param>
/// <param name="OccludedRays">Rays reported occluded by the screen-space marcher.</param>
/// <param name="CellAdvances">Traversal steps that advanced past a screen-space cell.</param>
[StructLayout(LayoutKind.Sequential, Size = 80)]
public readonly record struct World3DSsrtgiWork(
    uint Receivers, uint ScreenReceivers, uint HemisphereRejected, uint MarchedRays,
    uint FullSurfaceHits, uint PartialSurfaceHits, uint IneligibleSurfaceHits, uint FrustumExits, uint BudgetExits,
    uint SkyProofs, uint SkyHits, uint HiZLoads, uint DepthLoads, uint PlaneTests,
    uint ScreenFallbackCones, uint DirectVoxelCones, uint ClearRays, uint InvalidRays, uint OccludedRays, uint CellAdvances);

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
