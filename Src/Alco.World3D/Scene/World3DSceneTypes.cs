using System.Numerics;
using Alco.Graphics;

namespace Alco.World3D;

/// <summary>Identifies a geometry in its originating scene.</summary>
/// <param name="SceneId">The owning scene.</param>
/// <param name="Slot">The scene-local slot.</param>
/// <param name="Generation">The slot generation; zero is invalid.</param>
public readonly record struct WorldGeometryHandle(Guid SceneId, int Slot, uint Generation);

/// <summary>Identifies a material in its originating scene.</summary>
/// <param name="SceneId">The owning scene.</param>
/// <param name="Slot">The scene-local slot.</param>
/// <param name="Generation">The slot generation; zero is invalid.</param>
public readonly record struct WorldMaterialHandle(Guid SceneId, int Slot, uint Generation);

/// <summary>Identifies an instance in its originating scene.</summary>
/// <param name="SceneId">The owning scene.</param>
/// <param name="Slot">The scene-local slot.</param>
/// <param name="Generation">The slot generation; zero is invalid.</param>
public readonly record struct WorldInstanceHandle(Guid SceneId, int Slot, uint Generation);

/// <summary>Identifies a point light in its originating scene.</summary>
/// <param name="SceneId">The owning scene.</param>
/// <param name="Slot">The scene-local slot.</param>
/// <param name="Generation">The slot generation; zero is invalid.</param>
public readonly record struct WorldPointLightHandle(Guid SceneId, int Slot, uint Generation);

/// <summary>Identifies instances and lights that can be unloaded together.</summary>
/// <param name="SceneId">The owning scene.</param>
/// <param name="Slot">The scene-local slot.</param>
/// <param name="Generation">The slot generation; zero is invalid.</param>
public readonly record struct WorldSectorHandle(Guid SceneId, int Slot, uint Generation);

/// <summary>Identifies a scene-owned sampled texture.</summary>
/// <param name="SceneId">The owning scene.</param>
/// <param name="Slot">The scene-local slot.</param>
/// <param name="Generation">The slot generation; zero is invalid.</param>
public readonly record struct WorldTextureHandle(Guid SceneId, int Slot, uint Generation);

/// <summary>Determines how a standard world material handles opacity.</summary>
public enum World3DAlphaMode : uint
{
    /// <summary>Discards no fragments based on alpha.</summary>
    Opaque,
    /// <summary>Discards fragments below the alpha cutoff.</summary>
    Mask,
    /// <summary>Routes the material to alpha-blended rendering.</summary>
    Blend,
}

/// <summary>Selects a sampler from the rendering system's shared sampler bank.</summary>
public enum World3DMaterialSampler
{
    /// <summary>Linear filtering with repeat addressing.</summary>
    LinearRepeat,
    /// <summary>Linear filtering with clamp addressing.</summary>
    LinearClamp,
    /// <summary>Nearest filtering with repeat addressing.</summary>
    NearestRepeat,
    /// <summary>Nearest filtering with clamp addressing.</summary>
    NearestClamp,
    /// <summary>Anisotropic filtering with repeat addressing.</summary>
    AnisotropicRepeat,
    /// <summary>Anisotropic filtering with clamp addressing.</summary>
    AnisotropicClamp,
}

/// <summary>Describes one entry in the standard bindless material table.</summary>
public readonly record struct World3DMaterialDesc
{
    /// <summary>Creates a white, rough, opaque material with no authored textures.</summary>
    public World3DMaterialDesc() { }

    /// <summary>The linear color and opacity factors.</summary>
    public Vector4 BaseColor { get; init; } = Vector4.One;
    /// <summary>The linear emissive factor.</summary>
    public Vector3 Emissive { get; init; }
    /// <summary>The metallic factor in [0, 1].</summary>
    public float Metallic { get; init; }
    /// <summary>The roughness factor in [0, 1].</summary>
    public float Roughness { get; init; } = 1;
    /// <summary>The alpha masking threshold in [0, 1].</summary>
    public float AlphaCutoff { get; init; } = 0.5f;
    /// <summary>The opacity routing mode.</summary>
    public World3DAlphaMode AlphaMode { get; init; }
    /// <summary>Whether both triangle faces render.</summary>
    public bool DoubleSided { get; init; }
    /// <summary>The shared sampler used for this material's textures.</summary>
    public World3DMaterialSampler Sampler { get; init; }
    /// <summary>The optional base color texture; the default handle uses white.</summary>
    public WorldTextureHandle BaseColorTexture { get; init; }
    /// <summary>The optional normal texture; the default handle selects a flat normal.</summary>
    public WorldTextureHandle NormalTexture { get; init; }
    /// <summary>The optional metallic-roughness texture; the default handle uses white.</summary>
    public WorldTextureHandle MetallicRoughnessTexture { get; init; }
    /// <summary>The optional emissive texture; the default handle has no emissive map.</summary>
    public WorldTextureHandle EmissiveTexture { get; init; }
    /// <summary>Optical transmission factor in [0, 1] for transmissive glass materials; default is 0.</summary>
    public float Transmission { get; init; }
    /// <summary>Index of refraction in [1, 3] for dielectrics and transmissive glass; default 0 resolves to 1.5.</summary>
    public float Ior { get; init; }
    /// <summary>The shader module exporting an ISurface implementation, or null for the standard PBR surface.</summary>
    public ShaderModule? SurfaceModule { get; init; }
}

/// <summary>Describes an instance's resources, placement, and sector ownership.</summary>
/// <param name="Sector">The sector that unloads this instance.</param>
/// <param name="Geometry">The geometry whose LODs the instance can draw.</param>
/// <param name="Material">The instance's material.</param>
/// <param name="Transform">The authoritative double-position transform.</param>
/// <param name="Fade">The authored opacity multiplier in [0, 1].</param>
/// <param name="CastsShadow">Whether the instance renders into sun and point shadow maps and far-field capture.</param>
/// <param name="Dynamic">Whether the instance moves frequently and feeds dynamic GI clipmap levels instead of static bricks.</param>
/// <param name="AffectsGlobalIllumination">Whether the instance contributes albedo, emissive, and opacity to global illumination.</param>
public readonly record struct World3DInstanceDesc(WorldSectorHandle Sector, WorldGeometryHandle Geometry,
    WorldMaterialHandle Material, World3DTransform Transform, float Fade = 1, bool CastsShadow = true,
    bool Dynamic = false, bool AffectsGlobalIllumination = true);

/// <summary>Describes a point light contributing to direct lighting and global illumination radiance injection.</summary>
/// <param name="Position">The double-precision light position in world coordinates.</param>
/// <param name="Color">The linear RGB tint.</param>
/// <param name="Intensity">The luminous intensity multiplier.</param>
/// <param name="Radius">The attenuation radius in meters.</param>
public readonly record struct World3DPointLight(World3DPosition Position, Vector3 Color, float Intensity, float Radius)
{
    /// <summary>The physical emitter radius in meters; zero selects the minimum shadow filter width.</summary>
    public float SourceRadius { get; init; }
    /// <summary>Whether this light can receive a budgeted local shadow map.</summary>
    public bool CastsShadow { get; init; }
    /// <summary>The nonnegative relative priority for shadow updates.</summary>
    public float ShadowPriority { get; init; } = 1f;
    /// <summary>Whether this light feeds global illumination.</summary>
    public bool AffectsGlobalIllumination { get; init; } = true;
}

/// <summary>Controls the camera's direct point-light selection independently of global illumination.</summary>
public sealed class World3DLocalLightSettings
{
    /// <summary>The candidate budget per view, clamped to [0, 4096].</summary>
    public int MaxViewLights { get; set; } = 4096;
    /// <summary>The candidate budget within that limit for lights covering most of the view.</summary>
    public int MaxWideViewLights { get; set; } = 8;
    /// <summary>The camera-space depth, in meters, beyond which direct point lights are omitted.</summary>
    public float MaximumViewDepth { get; set; } = 2048f;
    /// <summary>Copies cluster overflow counters into a nonblocking diagnostic readback ring.</summary>
    public bool EnableOverflowTelemetry { get; set; }
}

/// <summary>Counts resident, queried, visible, and retained direct point lights.</summary>
/// <param name="ResidentLights">Live sector-owned and compatibility lights.</param>
/// <param name="QueriedLights">Lights whose bounds overlap the finite view's broadphase.</param>
/// <param name="VisibleLights">Active lights whose influence intersects the view frustum.</param>
/// <param name="SelectedLights">Lights retained for GPU binning.</param>
/// <param name="WideLightsDropped">Very wide lights excluded by their separate budget.</param>
public readonly record struct World3DLocalLightStats(int ResidentLights, int QueriedLights, int VisibleLights,
    int SelectedLights, int WideLightsDropped)
{
    /// <summary>Lights excluded by the view and wide-light budgets.</summary>
    public int DroppedLights => VisibleLights - SelectedLights;
}

/// <summary>Counts persistent scene uploads recorded in a frame, excluding per-view data.</summary>
/// <param name="GeometryBytes">Bytes of vertex and index payload copied.</param>
/// <param name="GeometryPatches">Dirty geometry table entries.</param>
/// <param name="MaterialPatches">Dirty material table entries.</param>
/// <param name="InstancePatches">Dirty instance table entries.</param>
/// <param name="InitializedTablePages">New GPU table pages initialized.</param>
public readonly record struct World3DSceneSyncStats(ulong GeometryBytes, int GeometryPatches,
    int MaterialPatches, int InstancePatches, int InitializedTablePages)
{
    /// <summary>Dirty direct point-light rows staged this frame.</summary>
    public int LocalLightPatches { get; init; }
}

/// <summary>Counts GBuffer submissions before GPU culling determines which draws execute.</summary>
/// <param name="MdiCalls">The number of indexed indirect API calls.</param>
/// <param name="IndirectSlots">The total submitted commands, including commands with zero instances.</param>
public readonly record struct World3DDrawStats(int MdiCalls, int IndirectSlots);

/// <summary>Snapshot of live handles, GPU pages, and pending retirements in a <see cref="World3DScene"/>.</summary>
/// <param name="LiveSectors">Number of attached live sectors.</param>
/// <param name="LiveInstances">Number of live scene instances.</param>
/// <param name="LiveMaterials">Number of live registered materials.</param>
/// <param name="LiveGeometries">Number of live registered geometries.</param>
/// <param name="LiveTextures">Total number of registered textures (owned plus external).</param>
/// <param name="OwnedTextures">Number of scene-owned textures created via <see cref="World3DScene.TryCreateTexture"/>.</param>
/// <param name="ExternalTextures">Number of caller-owned textures registered via <see cref="World3DScene.TryRegisterExternalTexture"/>.</param>
/// <param name="LiveGeometryPages">Number of allocated GPU geometry payload pages.</param>
/// <param name="LiveGeometryPageBytes">Total capacity in bytes across all allocated GPU geometry payload pages.</param>
/// <param name="LiveTablePages">Total number of allocated GPU descriptor table pages.</param>
/// <param name="PendingLodUploads">Number of geometry LOD uploads currently queued or in progress.</param>
/// <param name="PendingRetirementBatches">Number of deferred retirement batches awaiting completion or drain.</param>
public readonly record struct World3DSceneResourceStats(
    int LiveSectors,
    int LiveInstances,
    int LiveMaterials,
    int LiveGeometries,
    int LiveTextures,
    int OwnedTextures,
    int ExternalTextures,
    int LiveGeometryPages,
    ulong LiveGeometryPageBytes,
    int LiveTablePages,
    int PendingLodUploads,
    int PendingRetirementBatches);
