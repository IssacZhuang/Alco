#language slang 2025
module World3DScreenTrace;

import Core;
import SharedSampler;
import World3DSceneData;

public struct World3DScreenRay
{
    public float3 start; // UV and reverse-Z, affine in projected segment t.
    public float3 delta;
    public uint2 fullDims;
    public float pixelLength;
};

public struct World3DScreenMarch
{
    public float nearPlane;
    public float thickness; // Linear view-depth meters, independent of the ray origin bias.
    public uint maxSteps;
    public int hiZMipCount; // Zero selects the uniform full-resolution march used by SSR without HiZ.
};

public static const uint WORLD3D_SCREEN_UNRESOLVED = 0u;
public static const uint WORLD3D_SCREEN_SURFACE = 1u;
public static const uint WORLD3D_SCREEN_SKY = 2u;
public static const uint WORLD3D_SCREEN_CLEAR = 3u; // A verified finite interval, not an environment hit.
public static const uint WORLD3D_SCREEN_REJECTED = 4u; // Below the receiver horizon: known black without tracing.
public static const uint WORLD3D_SCREEN_OPEN_HINT = 5u; // Finite open suffix beyond a foreground gap; Only visibility, never coverage.

public static const uint WORLD3D_SCREEN_END_INVALID = 0u;
public static const uint WORLD3D_SCREEN_END_HORIZON = 1u;
public static const uint WORLD3D_SCREEN_END_HIT = 2u;
public static const uint WORLD3D_SCREEN_END_INELIGIBLE = 3u;
public static const uint WORLD3D_SCREEN_END_SKY = 4u;
public static const uint WORLD3D_SCREEN_END_RANGE = 5u;
public static const uint WORLD3D_SCREEN_END_FRUSTUM = 6u;
public static const uint WORLD3D_SCREEN_END_OCCLUDED = 7u;
public static const uint WORLD3D_SCREEN_END_BUDGET = 8u;

public struct World3DScreenHit
{
    public float2 uv; // Surface contact, finite endpoint (CLEAR/OPEN_HINT), or the direction at infinity (SKY).
    public int2 pixel; // The actual depth sample; a subpixel contact can lie on its outgoing edge.
    public float linearDepth;
    public float3 eyeRelative; // SURFACE: contact; CLEAR/OPEN_HINT/SKY: finite endpoint, never a point at infinity.
    public float confidence; // Geometric support, independent of radiance. On OPEN_HINT this weights Only visibility, not coverage.
    public float clearDistance; // Verified pencil-ray prefix from the biased origin in meters; zero if unobserved.
};

/// Diffuse screen evidence before any world-space continuation or environment boundary condition.
public struct World3DDiffuseScreenSample
{
    public uint kind;
    public uint reason;
    public float3 direction;
    public World3DScreenHit hit;
    public float3 radiance; // Unweighted incident light from an eligible SURFACE, including opaque black.
    public float resolved; // Screen contribution; the world-space tracer owns 1 - resolved.

    /// Returns the residual weight, independent of radiance. The verified prefix is in meters along this
    /// pencil ray from its biased origin; it does not certify a different origin, a cone, or the far field.
    public float continuationWeight(out float axialClearDistance)
    {
        axialClearDistance = hit.clearDistance;
        return 1.0 - resolved;
    }
};

/// Logical texture reads and traversal work; excludes receiver preparation and world-space fallback.
public struct World3DDiffuseScreenWork
{
    public uint marchedRays;
    public uint hiZLoads;
    public uint depthLoads;
    public uint planeTests;
    public uint cellAdvances;
    public uint skyProofs;
};

// World3DHiZBuild stores full-resolution level k in mip k-1. Its last cell owns the odd tail on each axis.
int2 screenLevelDims(int2 fullDims, int level)
{
    return max(int2(1), fullDims >> uint(level));
}

float3 screenEyeRay(float2 uv, World3DView view)
{
    // Reverse-infinite perspective: an eye-relative vector at unit view depth, not a unit length vector.
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    return mul(float4(ndc, 0.0, 1.0), view.CameraInvVP).xyz;
}

float linearViewZ(float nearPlane, float depth)
{
    return nearPlane / max(depth, 1e-6);
}

/// Clips a projected eye-relative ray to the camera near plane and viewport.
public bool world3d_project_screen_ray(float4 c0, float4 c1, float nearPlane, uint2 fullDims, out World3DScreenRay ray)
{
    ray = (World3DScreenRay)0;
    if (c1.w < nearPlane)
    {
        float clipT = saturate((nearPlane - c0.w) / (c1.w - c0.w));
        c1 = lerp(c0, c1, clipT);
    }

    float2 startUv = (c0.xy / max(c0.w, 1e-5)) * float2(0.5, -0.5) + float2(0.5, 0.5);
    float startZ = saturate(c0.z / max(c0.w, 1e-5));
    float2 endUv = (c1.xy / max(c1.w, 1e-5)) * float2(0.5, -0.5) + float2(0.5, 0.5);
    float endZ = saturate(c1.z / max(c1.w, 1e-5));

    float2 rawDeltaUv = endUv - startUv;
    float rawDeltaZ = endZ - startZ;
    float tMin = 0.0;
    float tMax = 1.0;
    if (abs(rawDeltaUv.x) > 1e-6)
    {
        float tx0 = (0.0 - startUv.x) / rawDeltaUv.x;
        float tx1 = (1.0 - startUv.x) / rawDeltaUv.x;
        tMin = max(tMin, min(tx0, tx1));
        tMax = min(tMax, max(tx0, tx1));
    }
    else if (startUv.x < 0.0 || startUv.x > 1.0)
    {
        tMax = -1.0;
    }
    if (abs(rawDeltaUv.y) > 1e-6)
    {
        float ty0 = (0.0 - startUv.y) / rawDeltaUv.y;
        float ty1 = (1.0 - startUv.y) / rawDeltaUv.y;
        tMin = max(tMin, min(ty0, ty1));
        tMax = min(tMax, max(ty0, ty1));
    }
    else if (startUv.y < 0.0 || startUv.y > 1.0)
    {
        tMax = -1.0;
    }
    if (tMax <= tMin)
        return false;

    ray.start = float3(startUv, startZ) + float3(rawDeltaUv, rawDeltaZ) * tMin;
    ray.delta = float3(rawDeltaUv, rawDeltaZ) * (tMax - tMin);
    ray.fullDims = fullDims;
    ray.pixelLength = length(ray.delta.xy * float2(fullDims));
    return ray.pixelLength >= 1.5;
}

/// Finds SSR's midpoint depth-slab hit and refines it, with or without a HiZ pyramid.
public bool world3d_trace_screen_ray(World3DScreenRay ray, World3DScreenMarch march, World3DView view,
    Texture2D<float> depthTex, GPUTextureId hiZ, float startT, out World3DScreenHit hit)
{
    hit = (World3DScreenHit)0;
    uint2 fullDims = ray.fullDims;
    int2 maxFull = int2(fullDims) - int2(1, 1);
    float2 pStart = ray.start.xy * float2(fullDims);
    float2 pDelta = ray.delta.xy * float2(fullDims);
    float curT = startT;
    float prevT = curT;
    float hitT = 0.0;
    bool hitFound = false;

    if (hiZ.index != 0u && march.hiZMipCount > 0)
    {
        Texture2D<float2> hizTex = gpu_texture<Texture2D<float2>>(hiZ.index);
        // Level zero is a full-res pixel. HiZ mip k-1 holds (farthest, nearest) for level k, including odd tails.
        int maxLevel = min(march.hiZMipCount, 6);
        int level = min(2, maxLevel);
        uint2 mip0Dims = max(uint2(1u), fullDims >> 1u);
        float pxEps = 0.05 / max(ray.pixelLength, 1.0);

        for (uint iter = 0u; iter < march.maxSteps && curT < 1.0; ++iter)
        {
            float2 curPx = pStart + pDelta * curT;
            if (curPx.x < 0.0 || curPx.x >= float(fullDims.x) || curPx.y < 0.0 || curPx.y >= float(fullDims.y))
                break;

            int2 levelDims = level == 0 ? int2(fullDims) : max(int2(1, 1), int2(mip0Dims >> uint(level - 1)));
            float cellSize = float(1u << uint(level));
            int2 cell = clamp(int2(floor(curPx / cellSize)), int2(0, 0), levelDims - int2(1, 1));
            float nextEdgeX = pDelta.x >= 0.0
                ? (cell.x == levelDims.x - 1 ? float(fullDims.x) : float(cell.x + 1) * cellSize)
                : float(cell.x) * cellSize;
            float nextEdgeY = pDelta.y >= 0.0
                ? (cell.y == levelDims.y - 1 ? float(fullDims.y) : float(cell.y + 1) * cellSize)
                : float(cell.y) * cellSize;
            float tx = abs(pDelta.x) > 1e-4 ? (nextEdgeX - curPx.x) / pDelta.x : 1.0e9;
            float ty = abs(pDelta.y) > 1e-4 ? (nextEdgeY - curPx.y) / pDelta.y : 1.0e9;
            float cellStep = max(min(tx, ty), 0.0);
            float stepT = cellStep + pxEps;
            float nextT = min(curT + stepT, 1.0);
            float curZ = ray.start.z + ray.delta.z * curT;
            float nextZ = ray.start.z + ray.delta.z * nextT;
            float segMinZ = min(curZ, nextZ);
            float segMaxZ = max(curZ, nextZ);

            if (level > 0)
            {
                float2 cellZ = hizTex.Load(int3(cell, level - 1));
                if (segMinZ > cellZ.y + 1e-6)
                {
                    prevT = curT;
                    curT = nextT;
                    level = min(level + 1, maxLevel);
                    continue;
                }
                float cellThickness = march.thickness * (1.0 + nextT * 0.5);
                if (cellZ.x > 0.0 && segMaxZ < cellZ.x)
                {
                    float segNearLinZ = linearViewZ(march.nearPlane, segMaxZ);
                    float cellFarLinZ = linearViewZ(march.nearPlane, cellZ.x);
                    if ((segNearLinZ - cellFarLinZ) > cellThickness * 1.5)
                    {
                        prevT = curT;
                        curT = nextT;
                        level = min(level + 1, maxLevel);
                        continue;
                    }
                }
                level -= 1;
                continue;
            }

            float sceneDepth = depthTex.Load(int3(cell, 0));
            if (sceneDepth > 0.0)
            {
                float sampleT = 0.5 * (curT + nextT);
                float rayZ = ray.start.z + ray.delta.z * sampleT;
                if (rayZ <= sceneDepth)
                {
                    float rayLinZ = linearViewZ(march.nearPlane, rayZ);
                    float sceneLinZ = linearViewZ(march.nearPlane, sceneDepth);
                    float thickness = march.thickness * (1.0 + sampleT * 0.5);
                    float error = rayLinZ - sceneLinZ;
                    float zSpan = abs(linearViewZ(march.nearPlane, nextZ) - linearViewZ(march.nearPlane, curZ));
                    thickness = max(thickness, min(zSpan * 1.5, march.thickness * 2.5));
                    if (error <= thickness)
                    {
                        hitFound = true;
                        prevT = curT;
                        hitT = sampleT;
                        break;
                    }
                }
            }
            prevT = curT;
            curT = nextT;
            level = 1;
        }
    }
    else
    {
        float dt = 1.0 / float(march.maxSteps);
        float t = curT;
        for (uint iter = 0u; iter < march.maxSteps && t <= 1.0; ++iter)
        {
            float2 sampleUv = ray.start.xy + ray.delta.xy * t;
            int2 px = clamp(int2(sampleUv * float2(fullDims)), int2(0, 0), maxFull);
            float sceneDepth = depthTex.Load(int3(px, 0));
            float rayZ = ray.start.z + ray.delta.z * t;
            if (sceneDepth > 0.0 && rayZ <= sceneDepth)
            {
                float rayLinZ = linearViewZ(march.nearPlane, rayZ);
                float sceneLinZ = linearViewZ(march.nearPlane, sceneDepth);
                float prevZ = ray.start.z + ray.delta.z * prevT;
                float zSpan = abs(rayLinZ - linearViewZ(march.nearPlane, prevZ));
                float thickness = max(march.thickness * (1.0 + t * 0.5), min(zSpan * 1.5, march.thickness * 2.5));
                if (rayLinZ - sceneLinZ <= thickness)
                {
                    hitFound = true;
                    hitT = t;
                    break;
                }
            }
            prevT = t;
            t = min(t + dt, 1.0 + 1e-4);
        }
    }
    if (!hitFound)
        return false;

    float hi = hitT;
    float lo = prevT;
    [unroll]
    for (uint r = 0u; r < 4u; ++r)
    {
        float midT = 0.5 * (lo + hi);
        float2 midUv = ray.start.xy + ray.delta.xy * midT;
        int2 px = clamp(int2(midUv * float2(fullDims)), int2(0, 0), maxFull);
        float sd = depthTex.Load(int3(px, 0));
        float midRayZ = ray.start.z + ray.delta.z * midT;
        if (sd > 0.0 && midRayZ <= sd)
            hi = midT;
        else
            lo = midT;
    }

    float2 hitUv = ray.start.xy + ray.delta.xy * hi;
    if (hitUv.x <= 0.0 || hitUv.x >= 1.0 || hitUv.y <= 0.0 || hitUv.y >= 1.0)
        return false;
    int2 hitPx = clamp(int2(hitUv * float2(fullDims)), int2(0, 0), maxFull);
    float finalSceneDepth = depthTex.Load(int3(hitPx, 0));
    float finalRayZ = ray.start.z + ray.delta.z * hi;
    float finalRayLinZ = linearViewZ(march.nearPlane, finalRayZ);
    float finalSceneLinZ = finalSceneDepth > 0.0 ? linearViewZ(march.nearPlane, finalSceneDepth) : 1.0e8;
    float finalThickness = march.thickness * (1.0 + hi * 0.5);
    if (finalSceneDepth <= 0.0 || abs(finalRayLinZ - finalSceneLinZ) > finalThickness)
        return false;

    float2 hitNdc = hitUv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 hitEyeH = mul(float4(hitNdc, finalSceneDepth, 1.0), view.CameraInvVP);
    hit.uv = hitUv;
    hit.pixel = hitPx;
    hit.linearDepth = finalSceneLinZ;
    hit.eyeRelative = hitEyeH.xyz / max(hitEyeH.w, 1e-6);
    hit.confidence = 1.0;
    return true;
}

// The cell immediately after p along delta. Unlike a t epsilon this does not discard any of the next pixel.
int2 directedPixel(float2 p, float2 delta)
{
    return int2(delta.x < 0.0 ? ceil(p.x) - 1.0 : floor(p.x), delta.y < 0.0 ? ceil(p.y) - 1.0 : floor(p.y));
}

struct DiffuseScreenGeometry
{
    int2 dims;
    int2 receiver;
    float2 invDims;
    float3 eyeStepX; // Change in the unit-view-depth eye ray per full-resolution pixel.
    float3 eyeStepY;
    float3 dir;
    float pixelFootprint;
    float maxRelativeSlope;
    float maxThickness;
    float2 thicknessOverNear;
    World3DScreenMarch march;
};

// Beyond even the farthest supported surface plus the accepted linear-depth slab. Multiply through by depth
// instead of linearizing twice; the argument may be zero (a HiZ node that includes sky).
float hiddenSlab(float rayZ, float farthest, DiffuseScreenGeometry g)
{
    float2 slab = farthest * g.thicknessOverNear;
    return rayZ * max(1e-6, min(slab.y, max(slab.x, g.pixelFootprint)));
}

bool definitelyHidden(float rayZ, float farthest, DiffuseScreenGeometry g)
{
    return farthest - rayZ > hiddenSlab(rayZ, farthest, g);
}

// Private leaf result: separated at entry, but not necessarily through the outgoing edge or from the backing.
static const uint diffuseForegroundLeaf = 6u;

// Depth within a projected plane is affine in screen coordinates, just like the ray's reverse-Z.
// Use the G-buffer geometric normal, not a normal map. Limit its extrapolation to depth variation actually
// supported by the leaf's 2x2 HiZ cell: interpolated vertex normals need not be triangle-plane normals.
uint resolveDiffusePixel<let collectWork : bool>(DiffuseScreenGeometry g, World3DView view, GPUTextureId normalTex,
    GPUTextureId emissiveTex, int2 pixel, float sceneZ, float support, float2 entryPx, float2 exitPx,
    float entryZ, float exitZ, inout World3DScreenHit hit, inout World3DDiffuseScreenWork work)
{
    if (sceneZ == 0.0 || min(entryZ, exitZ) > sceneZ + support)
        return WORLD3D_SCREEN_CLEAR;
    if (definitelyHidden(entryZ, sceneZ - support, g)) return diffuseForegroundLeaf;

    if (collectWork) ++work.planeTests;
    int3 p = int3(pixel, 0);
    float nx = gpu_texture<Texture2D<float4>>(normalTex.index).Load(p).a;
    float ny = gpu_texture<Texture2D<float4>>(emissiveTex.index).Load(p).a;
    float3 n = decodeGeometryNormal(float2(nx, ny));
    float2 center = float2(pixel) + 0.5;
    float3 centerRay = screenEyeRay(center * g.invDims, view);
    float nDotEye = dot(n, centerRay);
    float2 slope = float2(dot(n, g.eyeStepX), dot(n, g.eyeStepY));
    // Scale both derivatives together, bounding the correction even at grazing incidence or a silhouette.
    float denominator = max(max(abs(nDotEye), 1e-8) * support, 0.5 * (abs(slope.x) + abs(slope.y)) * sceneZ);
    slope *= (nDotEye < 0.0 ? -sceneZ : sceneZ) * support / max(denominator, 1e-30);
    float surface0 = sceneZ + dot(slope, clamp(entryPx - center, -0.5, 0.5));
    float surface1 = sceneZ + dot(slope, clamp(exitPx - center, -0.5, 0.5));
    float front0 = entryZ - surface0;
    float front1 = exitZ - surface1;
    if (min(front0, front1) > 0.0)
        return WORLD3D_SCREEN_CLEAR;

    // A depth discontinuity is not a license to tunnel behind the first layer. Backfaces and the receiver
    // cannot supply incident radiance. A receiver span is clear only if the biased ray really leaves it in front.
    if (all(pixel == g.receiver))
        return min(front0, front1) >= -sceneZ * 1e-6 && front1 >= front0 ? WORLD3D_SCREEN_CLEAR : WORLD3D_SCREEN_UNRESOLVED;
    float facing = -dot(g.dir, n);
    if (facing <= 0.0 || front1 > front0)
        return WORLD3D_SCREEN_UNRESOLVED;

    float s = 0.0;
    float confidence = smoothstep(0.0, 0.02, facing);
    if (front0 > 0.0)
    {
        s = front0 / (front0 - front1); // True contact inside this very pixel. Never move it to a neighboring sample.
    }
    else if (front0 < 0.0)
    {
        // Entering just behind a rasterized edge is the only approximate contact. Test its closest point
        // (entry), not the midpoint; size the one-sided slab at the source texel, not just at the receiver.
        if (entryZ <= 0.0)
            return WORLD3D_SCREEN_UNRESOLVED;
        float sourceDepth = g.march.nearPlane / surface0;
        float thickness = min(g.maxThickness, max(g.march.thickness, g.pixelFootprint * sourceDepth));
        float error = -front0 * sourceDepth / entryZ;
        if (error >= thickness)
            return WORLD3D_SCREEN_UNRESOLVED;
        confidence *= 1.0 - smoothstep(0.0, thickness, error);
    }
    hit.uv = lerp(entryPx, exitPx, s) * g.invDims;
    hit.pixel = pixel;
    hit.linearDepth = g.march.nearPlane / lerp(surface0, surface1, s);
    hit.eyeRelative = screenEyeRay(hit.uv, view) * hit.linearDepth;
    hit.confidence = confidence;
    return WORLD3D_SCREEN_SURFACE;
}

// Walk a complete interval in order. Charge the budget for traversed cells, not empty hierarchy descents;
// after advancing, only the largest newly entered node needs testing (an already refined parent is still valid).
uint traceDiffuseSpan<let collectWork : bool>(float3 a, float3 b, DiffuseScreenGeometry g, World3DView view,
    Texture2D<float> depthTex, Texture2D<float2> hizTex, GPUTextureId normalTex, GPUTextureId emissiveTex,
    GPUTextureId bounceSource, bool allowPeel, inout uint remaining, inout World3DScreenHit hit, out float t,
    inout World3DDiffuseScreenWork work)
{
    float2 origin = a.xy * float2(g.dims);
    float2 endPx = b.xy * float2(g.dims);
    float2 delta = endPx - origin;
    // Fold each negative axis about zero. Traversal always increases; a texel i on a folded axis is ~i.
    int2 flip = int2(delta.x < 0.0 ? -1 : 0, delta.y < 0.0 ? -1 : 0);
    float2 signXY = float2(1 + 2 * flip);
    float2 walkOrigin = origin * signXY;
    float2 walkDelta = abs(delta);
    float2 invDelta = rcp(max(walkDelta, 1e-30));
    int2 walk = clamp(directedPixel(origin, delta), int2(0), g.dims - 1) ^ flip;
    int2 stopPixel = clamp(directedPixel(endPx, -delta), int2(0), g.dims - 1);
    int maxLevel = min(g.march.hiZMipCount, 16);
    int2 stop = stopPixel ^ flip;
    t = 0.0;
    if (all(walk == stop) && remaining != 0u)
    {
        if (collectWork) ++work.depthLoads;
        float sceneZ = depthTex.Load(int3(stopPixel, 0));
        if (min(a.z, b.z) <= (1.0 + g.maxRelativeSlope) * sceneZ && sceneZ > 0.0)
        {
            if (definitelyHidden(a.z, (1.0 - g.maxRelativeSlope) * sceneZ, g))
                return WORLD3D_SCREEN_UNRESOLVED;
            if (collectWork) ++work.hiZLoads;
            int2 cell = min(stopPixel >> 1, screenLevelDims(g.dims, 1) - 1);
            float2 bounds = hizTex.Load(int3(cell, 0));
            float support = min(0.5 * (bounds.y - bounds.x), g.maxRelativeSlope * sceneZ);
            uint result = resolveDiffusePixel<collectWork>(g, view, normalTex, emissiveTex, stopPixel, sceneZ,
                support, origin, endPx, a.z, b.z, hit, work);
            if (result != WORLD3D_SCREEN_CLEAR)
                return result == diffuseForegroundLeaf ? WORLD3D_SCREEN_UNRESOLVED : result; // No axial brackets inside one texel.
        }
        --remaining;
        if (collectWork) ++work.cellAdvances;
        return WORLD3D_SCREEN_CLEAR;
    }
    int2 spanBits = walk ^ stop;
    int level = min(min(2, maxLevel), max(1, int(firstbithigh(uint(spanBits.x | spanBits.y))) + 1));
    float inverseZTravel = rcp(max(a.z - b.z, 1e-30));
    float entryZ = a.z;
    float halfRange = 0.0;
    float spanPixels = max(walkDelta.x, walkDelta.y);
    float firstPeelT = 1.0, lastPeelExitT = -1.0, peelConfidence = 0.98;
    uint outcome = WORLD3D_SCREEN_UNRESOLVED;
    while (remaining != 0u)
    {
        int2 pixel = walk ^ flip;
        int2 maxCell = screenLevelDims(g.dims, level) - 1;
        int2 cell = min(pixel >> uint(level), maxCell);
        float upper = -1.0;
        float pad = 0.0;
        if (level > 0)
        {
            if (collectWork) ++work.hiZLoads;
            float2 bounds = hizTex.Load(int3(cell, level - 1));
            pad = 0.5 * (bounds.y - bounds.x);
            upper = bounds.y > 0.0 ? bounds.y + min(pad, bounds.y * g.maxRelativeSlope) : -1.0;
            if (entryZ <= upper)
            {
                float farthest = max(bounds.x * (1.0 - g.maxRelativeSlope), bounds.x - pad);
                // A wholly hidden 4x4 (or larger) node is not a thin strand. A 2x2 node can contain a
                // two-texel strand; refine it normally and require a backing certificate at EACH visited leaf.
                if ((level > 1 || !allowPeel || t == 0.0) && definitelyHidden(entryZ, farthest, g)) break;
                if (level == 1) halfRange = pad;
                --level;
                continue;
            }
        }

        // End-cell ownership is integer-exact even at an odd tail or a frustum edge (dx*rcp(dx) need not be 1).
        bool2 done = cell == min(stopPixel >> uint(level), maxCell);
        int2 edge = ((cell ^ flip) + 1) << uint(level);
        float2 crossing = (float2(edge) - walkOrigin) * invDelta;
        float tx = done.x ? 1e30 : crossing.x;
        float ty = done.y ? 1e30 : crossing.y;
        float exitT = clamp(min(tx, ty), t, 1.0);
        float exitZ = lerp(a.z, b.z, exitT);
        int2 lastInside = int2(done.x ? stop.x : edge.x - 1, done.y ? stop.y : edge.y - 1);
        if (level > 0 && exitZ <= upper)
        {
            // The entry is in front. Skip the proven-free prefix before descending toward a possible crossing.
            // Keep a few float ulps on the near side rather than rounding past the first source texel.
            t = clamp((a.z - upper * 1.000001) * inverseZTravel - 2e-7, t, exitT);
            walk = clamp(int2(floor(walkOrigin + walkDelta * t)), walk, lastInside);
            entryZ = lerp(a.z, b.z, t);
            if (level == 1) halfRange = pad;
            --level;
            continue;
        }
        if (level == 0 && exitT > t)
        {
            if (collectWork) ++work.depthLoads;
            float sceneZ = depthTex.Load(int3(pixel, 0));
            float planeSupport = min(halfRange, g.maxRelativeSlope * sceneZ);
            uint result = resolveDiffusePixel<collectWork>(g, view, normalTex, emissiveTex, pixel, sceneZ,
                planeSupport, origin + delta * t, origin + delta * exitT, entryZ, exitZ, hit, work);
            if (result != WORLD3D_SCREEN_CLEAR)
            {
                if (result != diffuseForegroundLeaf) { outcome = result; break; }
                if (!allowPeel || all(pixel == g.receiver) || t * spanPixels < 0.25) break;
                float nearestRay = max(entryZ, exitZ), farthestRay = min(entryZ, exitZ);
                float front = sceneZ - planeSupport;
                float slab = hiddenSlab(nearestRay, front, g);
                float separation = front - nearestRay;
                if (separation <= 2.0 * slab) break; // Includes a ray contacting the strand toward the eye.
                float tag = gpu_texture<Texture2D<float4>>(bounceSource.index).Load(int3(pixel, 0)).a;
                float ratio = world3d_diffuse_backing_ratio(tag);
                float backing = sceneZ * ratio;
                if (ratio < 0.0 || farthestRay <= backing) break; // Neither ordinary 0/1 nor a ray behind the backing is a peel.
                // The nearer side witness already bounds a sloped backing. Fade within a footprint in front
                // of that bound; never use slope tolerance to step through an actual backing contact.
                float frontSupport = smoothstep(2.0 * slab, 4.0 * slab, separation);
                float backSupport = saturate((farthestRay - backing) / max(backing * g.pixelFootprint, 1e-20));
                // Penalize total unobserved length, not the number of cells/strands. Every crossed texel is
                // independently certified and charged; multiplying strong per-texel weights would darken a wire.
                peelConfidence = min(peelConfidence, min(frontSupport, backSupport)) - 0.003 * ((exitT - t) * spanPixels);
                if (peelConfidence <= 0.0) break;
                firstPeelT = min(firstPeelT, t);
                lastPeelExitT = exitT;
            }
        }
        --remaining;
        if (collectWork) ++work.cellAdvances;
        if (all(done)) { outcome = WORLD3D_SCREEN_CLEAR; break; }
        int2 next = clamp(int2(floor(walkOrigin + walkDelta * exitT)), walk, lastInside);
        if (tx <= ty) next.x = edge.x;
        if (ty <= tx) next.y = edge.y;
        int2 changed = walk ^ next;
        level = min(maxLevel, int(firstbithigh(uint(changed.x | changed.y))));
        walk = next;
        t = exitT;
        entryZ = exitZ;
    }
    if (lastPeelExitT >= 0.0)
    {
        // Measure only observed free space after the LAST peeled leaf (before the contact texel, if any).
        float openEnd = outcome == WORLD3D_SCREEN_CLEAR ? 1.0 : t;
        float weight = peelConfidence * smoothstep(0.5, 1.5, (openEnd - lastPeelExitT) * spanPixels);
        t = firstPeelT; // Freeze the contiguous axial prefix even on a later hit, unknown, or budget exit.
        if (!(weight > 0.0))
        {
            hit = (World3DScreenHit)0;
            return WORLD3D_SCREEN_UNRESOLVED;
        }
        if (outcome == WORLD3D_SCREEN_CLEAR)
        {
            hit.confidence = weight;
            return WORLD3D_SCREEN_OPEN_HINT;
        }
        if (outcome == WORLD3D_SCREEN_SURFACE) hit.confidence *= weight;
    }
    return outcome;
}

/// Traces a unit diffuse direction from its biased origin, independently of the world-space tracer.
/// CLEAR certifies only the observed interval; neither a frustum exit nor a failed sky proof implies an open far field.
public World3DDiffuseScreenSample world3d_trace_diffuse_screen_ray<let collectWork : bool>(float4 clipOrigin,
    float3 dir, float3 geomNormal, float maxDistance, uint2 fullDims, World3DScreenMarch march, World3DView view,
    Texture2D<float> depthTex, GPUTextureId hiZ, GPUTextureId normalTex, GPUTextureId emissiveTex,
    GPUTextureId bounceSource, int2 receiverPixel, inout World3DDiffuseScreenWork work, uint bounceMipCount = 1u)
{
    World3DDiffuseScreenSample sample = (World3DDiffuseScreenSample)0;
    sample.direction = dir;
    // The material normal before normal mapping defines the horizon, not the camera-facing offset normal.
    if (dot(dir, geomNormal) <= 0.0)
    {
        sample.kind = WORLD3D_SCREEN_REJECTED;
        sample.reason = WORLD3D_SCREEN_END_HORIZON;
        sample.resolved = 1.0;
        return sample;
    }
    if (!(maxDistance > 0.0 && march.nearPlane > 0.0 && clipOrigin.w >= march.nearPlane) || any(fullDims == 0u)
        || !all(isfinite(clipOrigin)) || !all(isfinite(float4(dir, maxDistance))) || !(dot(dir, dir) > 0.0)
        || any(abs(clipOrigin.xy) >= clipOrigin.w) || hiZ.index == 0u || march.hiZMipCount <= 0
        || normalTex.index == 0u || emissiveTex.index == 0u || bounceSource.index == 0u)
        return sample;

    // Clip in homogeneous space before division. In particular, extending a ray from 3 to 32 meters cannot
    // send a behind-camera endpoint through the perspective divide or change the first pixel inspected.
    float4 d = mul(float4(dir, 0.0), view.CameraVP);
    // The inverse distances to the five frustum planes at the origin are common to every ray on this receiver.
    float4 clearance = clipOrigin.w + float4(clipOrigin.xy, -clipOrigin.xy);
    float4 rates = -(d.w + float4(d.xy, -d.xy)) * rcp(clearance);
    float nearGap = clipOrigin.w - march.nearPlane;
    if (nearGap == 0.0 && d.w < 0.0)
        return sample;
    float invFlight = max(max(rates.x, rates.y), max(rates.z, rates.w));
    invFlight = max(invFlight, -d.w / max(nearGap, 1e-30));
    float flight = rcp(max(rcp(maxDistance), invFlight));
    if (!(flight > 0.0))
        return sample;
    float4 clipEnd = clipOrigin + d * flight;
    float endW = max(march.nearPlane, clipEnd.w);
    float2 uvScale = float2(0.5, -0.5);
    float3 a = float3(clipOrigin.xy / clipOrigin.w * uvScale + 0.5, march.nearPlane / clipOrigin.w);
    float3 b = float3(saturate(clipEnd.xy / endW * uvScale + 0.5), march.nearPlane / endW);

    DiffuseScreenGeometry g;
    g.dims = int2(fullDims);
    g.receiver = receiverPixel;
    g.invDims = rcp(float2(fullDims));
    g.eyeStepX = 2.0 * g.invDims.x * view.CameraInvVP[0].xyz;
    g.eyeStepY = -2.0 * g.invDims.y * view.CameraInvVP[1].xyz;
    g.pixelFootprint = length(g.eyeStepY); // World3D's perspective aspect matches the viewport: pixels are square.
    // One pixel of a discontinuity is not evidence for a plane extending dozens of pixel footprints in depth.
    g.maxRelativeSlope = min(0.5, 8.0 * g.pixelFootprint);
    g.dir = dir;
    g.maxThickness = 0.1 * maxDistance;
    g.thicknessOverNear = float2(march.thickness, g.maxThickness) / march.nearPlane;
    g.march = march;
    Texture2D<float2> hizTex = gpu_texture<Texture2D<float2>>(hiZ.index);
    uint remaining = march.maxSteps;
    if (collectWork) ++work.marchedRays;
    // One generated walk loop for both the real ray and the optional sky proof, not two inlined marchers.
    [loop]
    for (uint pass = 0u; pass < 2u; ++pass)
    {
        World3DScreenHit candidate = (World3DScreenHit)0;
        float clearT;
        uint result = traceDiffuseSpan<collectWork>(a, b, g, view, depthTex, hizTex, normalTex, emissiveTex,
            bounceSource, pass == 0u, remaining, candidate, clearT, work);
        if (pass != 0u)
        {
            // A failed optional sky proof cannot erase the already established finite CLEAR interval.
            if (result == WORLD3D_SCREEN_CLEAR)
            {
                sample.kind = WORLD3D_SCREEN_SKY;
                sample.reason = WORLD3D_SCREEN_END_SKY;
                sample.hit.uv = b.xy;
                sample.hit.pixel = clamp(int2(b.xy * float2(g.dims)), int2(0), g.dims - 1);
                sample.resolved = 1.0;
            }
            break;
        }
        sample.kind = result;
        if (result == WORLD3D_SCREEN_SURFACE) sample.hit = candidate;
        // Projected t is not meters. Across a gap the suffix endpoint and the end of the verified prefix differ.
        sample.hit.clearDistance = result == WORLD3D_SCREEN_CLEAR ? flight : flight * (clearT * clipOrigin.w / lerp(endW, clipOrigin.w, clearT));
        if (result == WORLD3D_SCREEN_UNRESOLVED)
        {
            sample.reason = remaining == 0u ? WORLD3D_SCREEN_END_BUDGET : WORLD3D_SCREEN_END_OCCLUDED;
            break;
        }
        if (result == WORLD3D_SCREEN_SURFACE)
        {
            Texture2D<float4> bounceTex = gpu_texture<Texture2D<float4>>(bounceSource.index);
            float4 source = bounceTex.Load(int3(candidate.pixel, 0));
            sample.reason = WORLD3D_SCREEN_END_INELIGIBLE;
            if (source.a >= 0.5)
            {
                float3 radiance = source.rgb;
                float travelPx = length((candidate.uv - a.xy) * float2(g.dims));
                if (bounceMipCount > 1u && travelPx >= 6.0 && candidate.confidence >= 0.99)
                {
                    uint mip = min(uint(max(1, int(floor(log2(travelPx * 0.25))))), min(bounceMipCount - 1u, 3u));
                    int hizLevel = int(min(mip, uint(march.hiZMipCount)));
                    if (hizLevel > 0)
                    {
                        int2 hizCell = min(candidate.pixel >> uint(hizLevel), screenLevelDims(g.dims, hizLevel) - 1);
                        float2 cellZ = hizTex.Load(int3(hizCell, hizLevel - 1));
                        if (cellZ.x > 0.0 && cellZ.y > 0.0)
                        {
                            float cellNear = linearViewZ(march.nearPlane, cellZ.y);
                            float cellFar = linearViewZ(march.nearPlane, cellZ.x);
                            if ((cellFar - cellNear) / max(cellNear, 1e-4) < 0.08)
                            {
                                float2 sampleUv = (float2(candidate.pixel) + 0.5) * g.invDims;
                                float4 mipSource = bounceTex.SampleLevel(shared_sampler_linear_clamp(), sampleUv, float(mip));
                                if (mipSource.a >= 0.98)
                                    radiance = mipSource.rgb;
                            }
                        }
                    }
                }
                sample.reason = WORLD3D_SCREEN_END_HIT;
                sample.radiance = radiance;
                sample.resolved = candidate.confidence;
            }
            break;
        }
        sample.hit.uv = b.xy;
        sample.hit.pixel = clamp(directedPixel(b.xy * float2(g.dims), a.xy - b.xy), int2(0), g.dims - 1);
        sample.hit.linearDepth = endW;
        sample.hit.eyeRelative = screenEyeRay(b.xy, view) * endW;
        if (result == WORLD3D_SCREEN_OPEN_HINT)
        {
            sample.reason = WORLD3D_SCREEN_END_OCCLUDED;
            sample.hit.confidence = candidate.confidence;
            break; // Only may use the finite open suffix. No screen coverage, world skip, or infinity proof.
        }
        sample.reason = invFlight > rcp(maxDistance) ? WORLD3D_SCREEN_END_FRUSTUM : WORLD3D_SCREEN_END_RANGE;
        sample.hit.confidence = 1.0;

        // A finite sky pixel is not necessarily this ray's sky. Test the actual vanishing point, then verify
        // the remaining corridor. The coarsest HiZ tile cheaply rules out a frame/region with no sky anywhere.
        if (remaining == 0u || d.w <= 0.0 || any(abs(d.xy) >= d.w))
            break;
        float2 skyUv = d.xy / d.w * uvScale + 0.5;
        int2 skyPixel = clamp(int2(skyUv * float2(g.dims)), int2(0), g.dims - 1);
        int top = min(march.hiZMipCount, 16);
        int2 tile = min(skyPixel >> uint(top), screenLevelDims(g.dims, top) - 1);
        if (collectWork) ++work.hiZLoads;
        if (hizTex.Load(int3(tile, top - 1)).x > 0.0)
            break;
        if (collectWork) ++work.depthLoads;
        if (depthTex.Load(int3(skyPixel, 0)) > 0.0)
            break;
        if (collectWork) ++work.skyProofs;
        a = b;
        b = float3(skyUv, 0.0);
    }
    return sample;
}
