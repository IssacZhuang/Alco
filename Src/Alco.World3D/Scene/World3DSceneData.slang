#language slang 2025
module World3DSceneData;

import Core;

// Directory windows are measured in GPUBufferView entries, not bytes.
public static const uint WORLD3D_TABLE_PAGE_SIZE = 256u;
public static const uint WORLD3D_DIRECTORY_PAGE_COUNT = 1024u;
public static const uint WORLD3D_MAX_TABLE_SLOTS = WORLD3D_TABLE_PAGE_SIZE * WORLD3D_DIRECTORY_PAGE_COUNT;
public static const uint WORLD3D_MAX_GEOMETRY_LODS = 4u;
public static const uint WORLD3D_INSTANCE_WINDOW = 0u;
public static const uint WORLD3D_MATERIAL_WINDOW = WORLD3D_DIRECTORY_PAGE_COUNT;
public static const uint WORLD3D_GEOMETRY_WINDOW = 2u * WORLD3D_DIRECTORY_PAGE_COUNT;
public static const uint WORLD3D_GEOMETRY_PAYLOAD_WINDOW = 3u * WORLD3D_DIRECTORY_PAGE_COUNT;
public static const uint WORLD3D_LOCAL_LIGHT_WINDOW = 4u * WORLD3D_DIRECTORY_PAGE_COUNT;
public static const float WORLD3D_CELL_SIZE = 512.0;

public static const uint WORLD3D_INSTANCE_LIVE = 1u;
public static const uint WORLD3D_INSTANCE_CAST_SHADOW = 2u;
public static const uint WORLD3D_INSTANCE_DYNAMIC = 4u;
public static const uint WORLD3D_INSTANCE_AFFECTS_GI = 8u;
public static const uint WORLD3D_MATERIAL_ALPHA_MODE_MASK = 3u;
public static const uint WORLD3D_MATERIAL_DOUBLE_SIDED = 4u;
public static const uint WORLD3D_MATERIAL_SURFACE_BUCKET_SHIFT = 8u;
public static const uint WORLD3D_MATERIAL_SURFACE_BUCKET_MASK = 0xFFu;
public static const uint WORLD3D_MATERIAL_TRANSMISSION_SHIFT = 16u;
public static const uint WORLD3D_MATERIAL_TRANSMISSION_MASK = 0xFFu;
public static const uint WORLD3D_MATERIAL_IOR_SHIFT = 24u;
public static const uint WORLD3D_MATERIAL_IOR_MASK = 0xFFu;

public static const uint WORLD3D_CULL_VIEW_ENABLED = 1u;
public static const uint WORLD3D_CULL_VIEW_ORTHOGRAPHIC = 2u;
public static const uint WORLD3D_CULL_VIEW_SHADOW_CASTER_ONLY = 4u;
public static const uint WORLD3D_CULL_VIEW_HIZ_OCCLUSION = 8u;
public static const uint WORLD3D_CULL_VIEW_USE_MAX_DISTANCE = 16u;
public static const uint WORLD3D_CULL_VIEW_IS_PRIMARY = 32u;

public struct World3DInstanceSpatialGpu
{
    public row_major float4x4 ObjectToCell;
    public int4 Cell;
    public float4 BoundsCenterRadius;
    public float4 BoundsExtent;
};

public struct World3DView
{
    public row_major float4x4 CameraVP;
    public row_major float4x4 CameraInvVP;
    public int4 EyeCell;
    public int4 OriginAnchorCell;
    public float4 EyeLocalNear;
    public float4 ViewportSizeInvSize;
};

// GBuffer material alpha is UNORM8: zero means no previous surface, 128 means unchanged reverse-Z.
static const float PREVIOUS_DEPTH_BIAS = 128.0;
static const float PREVIOUS_DEPTH_STEPS_PER_STOP = 64.0;

public float world3d_encode_previous_depth(float4 currentClip, float4 previousClip)
{
    if (!(previousClip.z > 0.0 && previousClip.z <= previousClip.w && all(abs(previousClip.xy) <= previousClip.w)))
        return 0.0;

    float depthRatio = (previousClip.z * currentClip.w) / (currentClip.z * previousClip.w);
    float code = PREVIOUS_DEPTH_BIAS + round(log2(depthRatio) * PREVIOUS_DEPTH_STEPS_PER_STOP);
    return code >= 1.0 && code <= 255.0 ? code / 255.0 : 0.0;
}

public bool world3d_try_previous_log_depth(float encoded, float currentLogDepth, out float previousLogDepth)
{
    float code = round(encoded * 255.0);
    previousLogDepth = currentLogDepth + (code - PREVIOUS_DEPTH_BIAS) / PREVIOUS_DEPTH_STEPS_PER_STOP;
    return code > 0.0;
}

public bool world3d_history_geometry_matches(float logDepth, float expectedLogDepth, float3 normal, float3 expectedNormal)
{
    return abs(logDepth - expectedLogDepth) <= 0.03125 && dot(normal, expectedNormal) >= 0.9;
}

// SSR samples one actual G-buffer pixel per trace texel. The last pixel is represented on odd and even viewports.
public struct SsrTraceGrid
{
    public int2 stride;
    public int2 origin;

    public int2 receiver(int2 tracePixel) { return origin + tracePixel * stride; }
    public float2 tracePosition(float2 fullPixel) { return (fullPixel - float2(origin)) / float2(stride); }
};

public SsrTraceGrid ssr_trace_grid(int2 fullSize, int2 traceSize)
{
    SsrTraceGrid grid;
    grid.stride = int2(fullSize.x == traceSize.x ? 1 : 2, fullSize.y == traceSize.y ? 1 : 2);
    grid.origin = fullSize - 1 - (traceSize - 1) * grid.stride;
    return grid;
}

/// Returns the nominal rotating pixel; half-rate screen GI can replace it at a depth discontinuity.
[ForceInline]
public uint2 voxel_trace_coord_to_full_pixel(uint2 traceCoord, uint frameIndex, uint halfRes, uint2 fullSize)
{
    if (halfRes == 0u)
        return min(traceCoord, fullSize - 1u);
    uint2 offset = (traceCoord ^ uint2(frameIndex, frameIndex >> 1)) & 1u;
    return min(traceCoord * 2u + offset, fullSize - 1u);
}

/// Encodes a full pixel's local offset within its 2x2 trace block.
[ForceInline]
public uint world3d_receiver_offset(uint2 pixel)
{
    return (pixel.x & 1u) | ((pixel.y & 1u) << 1u);
}

/// Decodes the local offset of an actual receiver inside its trace cell.
[ForceInline]
public uint2 world3d_receiver_pixel(uint2 block, uint code)
{
    return block * 2u + uint2(code & 1u, (code >> 1u) & 1u);
}

/// Resolves the current trace cell's actual receiver, including at a clipped viewport edge.
[ForceInline]
public uint2 voxel_trace_receiver(uint2 traceCoord, uint frameIndex, uint halfRes, uint2 fullSize, GPUTextureId offsets)
{
    if (offsets.index == 0xffffffffu)
        return voxel_trace_coord_to_full_pixel(traceCoord, frameIndex, halfRes, fullSize);
    uint code = gpu_texture<Texture2D<uint>>(offsets.index).Load(int3(traceCoord, 0));
    return world3d_receiver_pixel(traceCoord, code);
}

bool voxel_depth_matches(Texture2D<float> depthTex, int2 p, int2 size, float expected, float tolerance)
{
    if (expected <= 0.0 || any(p < 0) || any(p >= size))
        return false;
    float depth = depthTex.Load(int3(p, 0));
    return depth > 0.0 && abs(depth - expected) <= tolerance;
}

// Rasterized reverse-Z is affine on a triangle. A third pixel must corroborate a steep slope;
// accepting a depth step here would bake foreign light into even a correctly reprojected receiver.
public bool voxel_same_surface_depth(Texture2D<float> depthTex, int2 size, int2 center, int2 tap, float centerDepth, float tapDepth)
{
    float tolerance = min(centerDepth, tapDepth) * 0.01;
    float dz = tapDepth - centerDepth;
    if (abs(dz) <= tolerance)
        return true;
    int2 delta = tap - center;
    int2 extent = abs(delta);
    int span = max(extent.x, extent.y);
    if (span > 1 && (extent.x == 0 || extent.y == 0 || extent.x == extent.y))
    {
        float t = rcp(float(span));
        return voxel_depth_matches(depthTex, center + clamp(delta, int2(-1), int2(1)), size, centerDepth + dz * t, tolerance * t);
    }
    return voxel_depth_matches(depthTex, center - delta, size, centerDepth - dz, tolerance)
        || voxel_depth_matches(depthTex, tap + delta, size, tapDepth + dz, tolerance);
}

/// Encodes an observed backing behind a one- or two-pixel foreground in the RGBA16F diffuse source alpha.
public float world3d_diffuse_source_alpha(Texture2D<float> depthTex, SamplerState samplerState, int2 pixel,
    int2 size, float2 invSize, float depth, float eligibility)
{
    // Two corner gathers supply left/up and right/down. A continuous plane usually fails this single gate.
    float2 neg = depthTex.GatherRed(samplerState, float2(pixel) * invSize).xz;
    float2 pos = depthTex.GatherRed(samplerState, (float2(pixel) + 1.0) * invSize).zx;
    float farLimit = 0.75 * depth;
    if (all(min(neg, pos) >= farLimit)) return eligibility;

    float backing = -1.0;
    [unroll]
    for (int axis = 0; axis < 2; ++axis)
    {
        // A clamped/offscreen texel must never supply a witness, even if the other side really is sky.
        if (pixel[axis] == 0 || pixel[axis] + 1 >= size[axis]) continue;
        bool farNeg = neg[axis] < farLimit, farPos = pos[axis] < farLimit;
        if (!farNeg && !farPos) continue;
        float pairMax = max(neg[axis], pos[axis]);
        if (farNeg != farPos)
        {
            // Cross at most one more foreground texel, and only if it agrees in depth. Never accept a 2+2 bracket.
            if (abs(pairMax - depth) > 0.125 * depth) continue;
            int2 other = pixel;
            other[axis] += farNeg ? 2 : -2;
            if (other[axis] < 0 || other[axis] >= size[axis]) continue;
            float farDepth = depthTex.Load(int3(other, 0));
            if (!(farDepth < farLimit)) continue;
            pairMax = max(farNeg ? neg[axis] : pos[axis], farDepth);
        }
        // Reverse-Z is affine on a projected plane: the larger endpoint bounds a sloped backing, unlike its average.
        backing = max(backing, pairMax);
    }
    if (backing < 0.0) return eligibility;
    // Regular alpha stays 0/1. Supported geometry stores signed front/back; only two sky witnesses encode pure sky.
    float tag = backing == 0.0 ? 65504.0 : min(depth / backing, 32768.0);
    return eligibility >= 0.5 ? tag : -tag;
}

/// Returns a conservative backing/foreground reverse-Z ratio, zero for observed sky, or -1 for ordinary 0/1 alpha.
public float world3d_diffuse_backing_ratio(float alpha)
{
    float tag = abs(alpha);
    if (!(tag > 1.0)) return -1.0;
    return tag == 65504.0 ? 0.0 : min(1.0, (1.0 + 1.0 / 1024.0) / tag); // Allow for an upward FP16 rounding of front/back.
}

float4 diffuseBlockDepths(Texture2D<float> depthTex, SamplerState clampSampler, uint2 block, float2 invSize)
{
    // Gather returns (-x,+y), (+x,+y), (+x,-y), (-x,-y). Keep x + 2*y indexing throughout.
    return depthTex.GatherRed(clampSampler, (float2(block * 2u) + 1.0) * invSize).wzxy;
}

float nearestDiffuseDepth(float4 z) { return max(max(z.x, z.y), max(z.z, z.w)); }

float diffuseAnchorDepth(Texture2D<float> depthTex, SamplerState clampSampler, uint2 block, uint frameIndex, uint2 size, float2 invSize)
{
    float4 z = diffuseBlockDepths(depthTex, clampSampler, block, invSize);
    float anchor = z[world3d_receiver_offset(voxel_trace_coord_to_full_pixel(block, frameIndex, 1u, size))];
    return anchor > 0.0 ? anchor : nearestDiffuseDepth(z);
}

/// Previous packed GI geometry and the current G-buffer used to reproject a candidate receiver.
public struct World3DDiffuseReceiverHistory
{
    public GPUTextureId geometry, motion, material, normal;
};

bool hasDiffuseReceiverHistory(World3DDiffuseReceiverHistory history, uint2 pixel, uint2 size, float depth)
{
    if (history.geometry.index == 0xffffffffu)
        return false;
    float code = gpu_texture<Texture2D<float4>>(history.material.index).Load(int3(pixel, 0)).a;
    float2 previousPixel;
    float expectedLogDepth;
    if (!world3d_try_gi_history_position(history.motion, pixel, size, code, log2(depth), previousPixel, expectedLogDepth))
        return false;
    // The nearest bilinear tap has at least 1/4 support. Age three cannot supply another partial footprint.
    float4 geometry = gpu_texture<Texture2D<float4>>(history.geometry.index).Load(int3(int2(floor(previousPixel + 0.5)), 0));
    float3 normal = normalize(gpu_texture<Texture2D<float4>>(history.normal.index).Load(int3(pixel, 0)).xyz * 2.0 - 1.0);
    uint carried;
    return world3d_gi_history_geometry_matches(geometry, true, expectedLogDepth, normal, 2u, carried);
}

/// Selects an unrepresented real surface without changing the half-rate block's ray budget.
public uint2 world3d_select_diffuse_receiver(Texture2D<float> depthTex, SamplerState clampSampler, uint2 block,
    uint frameIndex, uint2 fullSize, float2 invFullSize, World3DDiffuseReceiverHistory history, out float depth)
{
    uint2 nominal = voxel_trace_coord_to_full_pixel(block, frameIndex, 1u, fullSize);
    uint phase = world3d_receiver_offset(nominal);
    float4 z = diffuseBlockDepths(depthTex, clampSampler, block, invFullSize);
    depth = z[phase];
    float closest = nearestDiffuseDepth(z);
    float target = closest;
    if (depth > 0.0)
    {
        // A checkerboard of stable anchors prevents adjacent cells from simultaneously abandoning a layer.
        if (((block.x ^ block.y ^ frameIndex ^ (frameIndex >> 1u) ^ (frameIndex >> 2u)) & 1u) == 0u)
            return nominal;
        float4 solid = select(z > 0.0, z, float4(closest));
        float farthest = min(min(solid.x, solid.y), min(solid.z, solid.w));
        if (closest - farthest <= 0.01 * farthest)
            return nominal;

        uint2 count = (fullSize + 1u) >> 1u;
        uint2 mate = block ^ 1u;
        mate = select(mate < count, mate, max(block, 1u) - 1u);
        float2 anchors = float2(mate.x != block.x ? diffuseAnchorDepth(depthTex, clampSampler, uint2(mate.x, block.y), frameIndex, fullSize, invFullSize) : 0.0,
            mate.y != block.y ? diffuseAnchorDepth(depthTex, clampSampler, uint2(block.x, mate.y), frameIndex, fullSize, invFullSize) : 0.0);
        if (all(abs(anchors - depth) > 0.01 * depth))
            return nominal;
        float nearGap = any(abs(anchors - closest) <= 0.01 * closest) ? 0.0 : closest - depth;
        float farGap = any(abs(anchors - farthest) <= 0.01 * farthest) ? 0.0 : depth - farthest;
        if (max(nearGap, farGap) <= 0.01 * depth)
            return nominal;
        target = nearGap >= farGap ? closest : farthest;
    }
    if (target == depth)
        return nominal;

    uint code = z[phase ^ 1u] == target ? phase ^ 1u : (z[phase ^ 2u] == target ? phase ^ 2u : phase ^ 3u);
    uint2 p = min(world3d_receiver_pixel(block, code), fullSize - 1u);
    if (depth > 0.0)
    {
        int2 a = int2(nominal), b = int2(p), size = int2(fullSize);
        if (voxel_same_surface_depth(depthTex, size, a, b, depth, target))
            return nominal;
        // An affine block at a viewport corner can lack a third pixel on either side of this pair.
        int2 before = a + (a - b), after = b + (b - a);
        if (abs((z.w - z.y) - (z.z - z.x)) <= 0.01 * min(depth, target)
            && any(before != clamp(before, int2(0), size - 1)) && any(after != clamp(after, int2(0), size - 1)))
            return nominal;
        if (hasDiffuseReceiverHistory(history, p, fullSize, target))
            return nominal;
    }
    depth = target;
    return p;
}

/// Brackets a full-resolution pixel center on the nominal separable half-rate trace lattice.
[ForceInline]
public void voxel_half_trace_footprint(float2 pixel, uint frameIndex, uint2 fullSize, int2 maxTrace,
    out int2 base, out float2 fraction)
{
    // XOR phase alternates one- and three-pixel gaps; the final sample may be clamped on an odd viewport.
    int2 block = min(int2((pixel + 0.5) * 0.5), maxTrace);
    float2 samplePixel = float2(voxel_trace_coord_to_full_pixel(uint2(block), frameIndex, 1u, fullSize));
    base = max(block - int2(pixel.x < samplePixel.x ? 1 : 0, pixel.y < samplePixel.y ? 1 : 0), int2(0));
    float2 lo = float2(voxel_trace_coord_to_full_pixel(uint2(base), frameIndex, 1u, fullSize));
    float2 hi = float2(voxel_trace_coord_to_full_pixel(uint2(min(base + 1, maxTrace)), frameIndex, 1u, fullSize));
    fraction = saturate((pixel - lo) / max(hi - lo, 1.0));
}

// GBuffer Normal.a and Emissive.a contain the octahedral normal before normal mapping.
public float2 encodeGeometryNormal(float3 normal)
{
    normal /= max(abs(normal.x) + abs(normal.y) + abs(normal.z), 0.0001);
    float2 encoded = normal.xy;
    if (normal.z < 0.0)
    {
        encoded = (1.0 - abs(encoded.yx))
            * float2(encoded.x >= 0.0 ? 1.0 : -1.0, encoded.y >= 0.0 ? 1.0 : -1.0);
    }
    return encoded * 0.5 + 0.5;
}

public float3 decodeGeometryNormal(float2 encoded)
{
    float2 f = encoded * 2.0 - 1.0;
    float3 gn = float3(f.x, f.y, 1.0 - abs(f.x) - abs(f.y));
    float t = saturate(-gn.z);
    gn.xy += float2(gn.x >= 0.0 ? -t : t, gn.y >= 0.0 ? -t : t);
    float lenSq = dot(gn, gn);
    return lenSq > 0.0 && isfinite(lenSq) ? gn * rsqrt(lenSq) : float3(0.0, 0.0, 1.0);
}

// GI history is resolved at full resolution even when the trace was half rate. Motion and the
// previous depth code must both come from the actual current surface, not a nearby trace texel.
public bool world3d_try_gi_history_position(GPUTextureId motionTex, uint2 receiver, uint2 size, float depthCode,
    float logDepth, out float2 previousPixel, out float expectedLogDepth)
{
    previousPixel = 0.0;
    if (!world3d_try_previous_log_depth(depthCode, logDepth, expectedLogDepth))
        return false;
    float2 motion = gpu_texture<Texture2D<float2>>(motionTex.index).Load(int3(receiver, 0));
    previousPixel = float2(receiver) + motion * float2(size);
    return all(previousPixel >= -0.5) && all(previousPixel < float2(size) - 0.5);
}

public bool world3d_gi_history_geometry_matches(float4 geometry, bool packed, float expectedLogDepth,
    float3 normal, uint maxCarried, out uint carriedFrames)
{
    carriedFrames = 0u;
    if (!packed)
        return world3d_history_geometry_matches(geometry.w, expectedLogDepth, geometry.xyz, normal);

    uint2 bytes = uint2(round(geometry.zw * 255.0));
    uint code = bytes.x | ((bytes.y & 63u) << 8u);
    carriedFrames = bytes.y >> 6u;
    if (code == 0u || carriedFrames > maxCarried)
        return false;
    float logDepth = -float(code - 1u) / 128.0;
    // Account for RGBA8 rounding without expanding the full-rate depth or normal acceptance cone.
    return abs(logDepth - expectedLogDepth) <= 0.03125 - 0.5 / 128.0 && dot(decodeGeometryNormal(geometry.xy), normal) >= 0.908;
}

// A unit normal has two local degrees of freedom. Drop its largest component to avoid a singular chart.
[ForceInline]
public uint voxel_normal_axis(float3 normal)
{
    float3 a = abs(normal);
    return a.x >= max(a.y, a.z) ? 0u : (a.y >= a.z ? 1u : 2u);
}

[ForceInline]
public float2 voxel_normal_coords(float3 value, uint axis)
{
    return axis == 0u ? value.yz : (axis == 1u ? value.xz : value.xy);
}

[ForceInline]
public float2 voxel_normal_gain(float4 response, float2 delta)
{
    return clamp(1.0 + float2(dot(response.xy, delta), dot(response.zw, delta)), 0.5, 2.0);
}

public struct World3DCullViewGpu
{
    public row_major float4x4 ViewProj;
    public int4 EyeCell;
    public float4 EyeLocalNear;
    public uint TargetViewSlot;
    public uint Flags;
    public float MinObjectRadius;
    public float MinTexelLodBiasMeters;
    public float MaxDistance;
    public uint Reserved0;
    public uint Reserved1;
    public uint Reserved2;
};

public struct World3DOccludedCandidate
{
    public uint InstanceSlot;
    public uint Lod;
};

public struct World3DPointLightGpu
{
    public int4 Cell;
    public float4 LocalPositionAndRadius;
    public float4 ColorAndIntensity;
};

public struct World3DLocalLightGpu
{
    public int4 Cell;
    public float4 LocalPositionAndRadius;
    public float4 ColorAndIntensity;
    public float4 Shape; // x: source radius, y: contributes to GI (0 or 1).
};

public struct World3DInstanceGpu
{
    public World3DInstanceSpatialGpu Spatial;
    public uint GeometrySlot;
    public uint MaterialSlot;
    public uint Flags;
    public float Fade;
};

public struct World3DMaterialGpu
{
    public float4 BaseColor;
    public float4 EmissiveAlphaCutoff;
    public float2 MetallicRoughness;
    public uint Flags;
    public GPUSamplerId Sampler;
    public GPUTextureId BaseColorTexture;
    public GPUTextureId NormalTexture;
    public GPUTextureId MetallicRoughnessTexture;
    public GPUTextureId EmissiveTexture;
};

// Offsets are relative to the geometry payload page. A zero index count marks an absent LOD.
public struct World3DGeometryLodGpu
{
    public uint PageId;
    public uint VertexByteOffset;
    public uint IndexByteOffset;
    public uint VertexCount;
    public uint IndexCount;
    public float MinimumDistance;
    public uint Reserved0;
    public uint Reserved1;
    public float4 LocalBoundsMin;
    public float4 LocalBoundsMax;
};

// Geometry payloads contain tightly packed VertexPBR vertices and geometry-local UInt32 indices.
public struct World3DVertexGpu
{
    public float3 Position;
    public float3 Normal;
    public float2 UV;
    public float4 Tangent;
};

// Typed descriptions of the backing arrays; consumers load individual entries, not whole pages.
public struct World3DPageDirectory
{
    public GPUBufferView Instances[WORLD3D_DIRECTORY_PAGE_COUNT];
    public GPUBufferView Materials[WORLD3D_DIRECTORY_PAGE_COUNT];
    public GPUBufferView Geometry[WORLD3D_DIRECTORY_PAGE_COUNT];
    public GPUBufferView GeometryPayload[WORLD3D_DIRECTORY_PAGE_COUNT];
    public GPUBufferView LocalLights[WORLD3D_DIRECTORY_PAGE_COUNT];
};

public struct World3DLocalLightPage
{
    public World3DLocalLightGpu Rows[WORLD3D_TABLE_PAGE_SIZE];
};

public struct World3DInstancePage
{
    public World3DInstanceGpu Rows[WORLD3D_TABLE_PAGE_SIZE];
};

public struct World3DMaterialPage
{
    public World3DMaterialGpu Rows[WORLD3D_TABLE_PAGE_SIZE];
};

public struct World3DGeometryRow
{
    public World3DGeometryLodGpu Lods[WORLD3D_MAX_GEOMETRY_LODS];
};

public struct World3DGeometryPage
{
    public World3DGeometryRow Rows[WORLD3D_TABLE_PAGE_SIZE];
};

[ForceInline]
GPUBufferView world3d_lookup_page(GPUBufferView directory, uint window, uint pageId)
{
    if (directory.Index == 0u || pageId >= WORLD3D_DIRECTORY_PAGE_COUNT)
        return (GPUBufferView)0;
    return gpu_load<GPUBufferView>(directory, window + pageId);
}

[ForceInline]
public World3DInstanceGpu world3d_load_instance(GPUBufferView directory, uint slot)
{
    GPUBufferView page = world3d_lookup_page(directory, WORLD3D_INSTANCE_WINDOW, slot / WORLD3D_TABLE_PAGE_SIZE);
    if (page.Index == 0u)
        return (World3DInstanceGpu)0;
    return gpu_load<World3DInstanceGpu>(page, slot % WORLD3D_TABLE_PAGE_SIZE);
}

[ForceInline]
public World3DLocalLightGpu world3d_load_local_light(GPUBufferView directory, uint slot)
{
    GPUBufferView page = world3d_lookup_page(directory, WORLD3D_LOCAL_LIGHT_WINDOW, slot / WORLD3D_TABLE_PAGE_SIZE);
    if (page.Index == 0u)
        return (World3DLocalLightGpu)0;
    return gpu_load<World3DLocalLightGpu>(page, slot % WORLD3D_TABLE_PAGE_SIZE);
}

// Only read material slots referenced by live instances; a zero material is not a liveness flag.
[ForceInline]
public World3DMaterialGpu world3d_load_material(GPUBufferView directory, uint slot)
{
    GPUBufferView page = world3d_lookup_page(directory, WORLD3D_MATERIAL_WINDOW, slot / WORLD3D_TABLE_PAGE_SIZE);
    if (page.Index == 0u)
        return (World3DMaterialGpu)0;
    return gpu_load<World3DMaterialGpu>(page, slot % WORLD3D_TABLE_PAGE_SIZE);
}

[ForceInline]
public float world3d_material_transmission(World3DMaterialGpu mat)
{
    return float((mat.Flags >> WORLD3D_MATERIAL_TRANSMISSION_SHIFT) & WORLD3D_MATERIAL_TRANSMISSION_MASK) * (1.0 / 255.0);
}

[ForceInline]
public float world3d_material_ior(World3DMaterialGpu mat)
{
    float normalized = float((mat.Flags >> WORLD3D_MATERIAL_IOR_SHIFT) & WORLD3D_MATERIAL_IOR_MASK) * (1.0 / 255.0);
    return 1.0 + normalized * 2.0;
}

[ForceInline]
public World3DGeometryLodGpu world3d_load_geometry_lod(GPUBufferView directory, uint slot, uint lod)
{
    GPUBufferView page = world3d_lookup_page(directory, WORLD3D_GEOMETRY_WINDOW, slot / WORLD3D_TABLE_PAGE_SIZE);
    if (page.Index == 0u || lod >= WORLD3D_MAX_GEOMETRY_LODS)
        return (World3DGeometryLodGpu)0;
    uint entry = (slot % WORLD3D_TABLE_PAGE_SIZE) * WORLD3D_MAX_GEOMETRY_LODS + lod;
    return gpu_load<World3DGeometryLodGpu>(page, entry);
}

[ForceInline]
public bool world3d_try_get_geometry_views(GPUBufferView directory, World3DGeometryLodGpu lod,
    out GPUBufferView vertices, out GPUBufferView indices)
{
    vertices = (GPUBufferView)0;
    indices = (GPUBufferView)0;
    if (lod.IndexCount == 0u)
        return false;
    GPUBufferView page = world3d_lookup_page(directory, WORLD3D_GEOMETRY_PAYLOAD_WINDOW, lod.PageId);
    if (page.Index == 0u)
        return false;
    vertices = gpu_offset_bytes(page, lod.VertexByteOffset);
    indices = gpu_offset_bytes(page, lod.IndexByteOffset);
    return true;
}

[ForceInline]
public uint4 world3d_load_instance_meta(GPUBufferView directory, uint slot)
{
    GPUBufferView page = world3d_lookup_page(directory, WORLD3D_INSTANCE_WINDOW, slot / WORLD3D_TABLE_PAGE_SIZE);
    if (page.Index == 0u)
        return uint4(0u);
    uint byteOffset = (slot % WORLD3D_TABLE_PAGE_SIZE) * 128u + 112u;
    return gpu_load<uint4>(gpu_offset_bytes(page, byteOffset), 0u);
}

[ForceInline]
public float3x3 world3d_load_instance_linear(GPUBufferView directory, uint slot)
{
    GPUBufferView page = world3d_lookup_page(directory, WORLD3D_INSTANCE_WINDOW, slot / WORLD3D_TABLE_PAGE_SIZE);
    if (page.Index == 0u)
        return (float3x3)0;
    uint baseByte = (slot % WORLD3D_TABLE_PAGE_SIZE) * 128u;
    float3 r0 = gpu_load<float3>(gpu_offset_bytes(page, baseByte + 0u), 0u);
    float3 r1 = gpu_load<float3>(gpu_offset_bytes(page, baseByte + 16u), 0u);
    float3 r2 = gpu_load<float3>(gpu_offset_bytes(page, baseByte + 32u), 0u);
    return float3x3(r0, r1, r2);
}

[ForceInline]
public bool world3d_try_load_material_alpha(GPUBufferView directory, uint slot,
    out float baseAlpha, out float alphaCutoff, out uint samplerIndex, out uint baseColorTexIndex)
{
    GPUBufferView page = world3d_lookup_page(directory, WORLD3D_MATERIAL_WINDOW, slot / WORLD3D_TABLE_PAGE_SIZE);
    if (page.Index == 0u)
    {
        baseAlpha = 0.0;
        alphaCutoff = 0.0;
        samplerIndex = 0xffffffffu;
        baseColorTexIndex = 0xffffffffu;
        return false;
    }
    uint baseByte = (slot % WORLD3D_TABLE_PAGE_SIZE) * 64u;
    baseAlpha = gpu_load<float>(gpu_offset_bytes(page, baseByte + 12u), 0u);
    alphaCutoff = gpu_load<float>(gpu_offset_bytes(page, baseByte + 28u), 0u);
    samplerIndex = gpu_load<uint>(gpu_offset_bytes(page, baseByte + 44u), 0u);
    baseColorTexIndex = gpu_load<uint>(gpu_offset_bytes(page, baseByte + 48u), 0u);
    return true;
}

[ForceInline]
public bool world3d_try_get_geometry_lod_views(GPUBufferView directory, uint geometrySlot, uint lod,
    out GPUBufferView vertices, out GPUBufferView indices, out uint indexCount)
{
    vertices = (GPUBufferView)0;
    indices = (GPUBufferView)0;
    indexCount = 0u;
    GPUBufferView page = world3d_lookup_page(directory, WORLD3D_GEOMETRY_WINDOW, geometrySlot / WORLD3D_TABLE_PAGE_SIZE);
    if (page.Index == 0u || lod >= WORLD3D_MAX_GEOMETRY_LODS)
        return false;
    uint entryByte = ((geometrySlot % WORLD3D_TABLE_PAGE_SIZE) * WORLD3D_MAX_GEOMETRY_LODS + lod) * 64u;
    uint4 head = gpu_load<uint4>(gpu_offset_bytes(page, entryByte), 0u);
    indexCount = gpu_load<uint>(gpu_offset_bytes(page, entryByte + 16u), 0u);
    if (indexCount == 0u)
        return false;
    GPUBufferView payloadPage = world3d_lookup_page(directory, WORLD3D_GEOMETRY_PAYLOAD_WINDOW, head.x);
    if (payloadPage.Index == 0u)
        return false;
    vertices = gpu_offset_bytes(payloadPage, head.y);
    indices = gpu_offset_bytes(payloadPage, head.z);
    return true;
}

[ForceInline]
public World3DVertexGpu world3d_load_vertex(GPUBufferView vertices, uint vertex)
{
    return gpu_load<World3DVertexGpu>(vertices, vertex);
}

[ForceInline]
public uint world3d_load_index(GPUBufferView indices, uint index)
{
    return gpu_load<uint>(indices, index);
}

[ForceInline]
public float3 world3d_eye_relative_pivot_from_cell(World3DInstanceSpatialGpu spatial, int4 eyeCell, float3 eyeLocal)
{
    // Subtract cells in integer space before converting to float. The origin anchor does not enter eye-relative math.
    return float3(spatial.Cell.xyz - eyeCell.xyz) * WORLD3D_CELL_SIZE
        + (spatial.ObjectToCell[3].xyz - eyeLocal);
}

[ForceInline]
public float3 world3d_eye_relative_pivot(World3DInstanceSpatialGpu spatial, World3DView view)
{
    return world3d_eye_relative_pivot_from_cell(spatial, view.EyeCell, view.EyeLocalNear.xyz);
}

[ForceInline]
public float3 world3d_eye_relative_position(World3DInstanceSpatialGpu spatial, World3DView view, float3 localPosition)
{
    return mul(float4(localPosition, 0.0), spatial.ObjectToCell).xyz + world3d_eye_relative_pivot(spatial, view);
}

/// Computes physical cone-to-cone specular occlusion from view/world bent normal and scalar AO.
[ForceInline]
public float world3d_bent_specular_occlusion(float3 reflDir, float3 bentNormal, float ao, float roughness, float strength)
{
    if (strength <= 0.0)
        return 1.0;
    float aoClamped = saturate(ao);
    float visAngle = asin(min(sqrt(aoClamped), 0.9999));
    float specAngle = clamp(roughness * 1.25, 0.08, 1.35);
    float dirAngle = acos(clamp(dot(normalize(reflDir), normalize(bentNormal)), -1.0, 1.0));
    float overlap = smoothstep(0.0, 1.0, (visAngle + specAngle - dirAngle) / max(2.0 * specAngle, 1e-4));
    float coneOcc = lerp(overlap, 1.0, smoothstep(0.95, 1.0, aoClamped));
    return lerp(1.0, coneOcc, saturate(strength));
}
