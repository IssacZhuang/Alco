#language slang 2025
module World3DRasterGiBinRays;

import Core;
import World3DVoxelCommon;

// BinMeta layout (uint):
// [0..7]   OctantCounts[8]
// [8..15]  OctantOffsets[8]
// [16..23] OctantCursors[8]
// [24]     LegacyCount
[GPURoot]
public struct RasterGiBinRaysRoot
{
    public GPUBufferView MissRequests;
    public GPUBufferView BinMeta;
    public GPUBufferView SortedMissSlots;
    public GPUBufferView LegacyCells;
    public GPUBufferView IndirectArgs;
    public GPUTextureId CellFlagsTex;
    public uint TraceWidth;
    public uint TraceHeight;
    public uint MaxRaysPerCell;
    public uint Mode; // 0 = Clear meta, 1 = LDS histogram + compact legacy, 2 = Prefix sum + indirect args, 3 = LDS scatter
    public uint Reserved0;
};

groupshared uint sOctCount[8];
groupshared uint sOctBase[8];
groupshared uint sLegacyCount;
groupshared uint sLegacyBase;

[shader("compute")]
[numthreads(8, 8, 1)]
public void csMain(uint3 id : SV_DispatchThreadID, uint lane : SV_GroupIndex)
{
    RasterGiBinRaysRoot root = gpu_load_root<RasterGiBinRaysRoot>();

    if (root.Mode == 0u)
    {
        if (lane < 25u)
            gpu_store<uint>(root.BinMeta, lane, 0u);
        return;
    }

    if (root.Mode == 2u)
    {
        if (lane == 0u)
        {
            uint sum = 0u;
            [unroll]
            for (uint oct = 0u; oct < 8u; ++oct)
            {
                uint c = gpu_load<uint>(root.BinMeta, oct);
                gpu_store<uint>(root.BinMeta, 8u + oct, sum);
                gpu_store<uint>(root.BinMeta, 16u + oct, sum);
                uint groups = (c + 63u) >> 6u;
                gpu_store<uint4>(root.IndirectArgs, oct, uint4(groups, 1u, 1u, 0u));
                sum += c;
            }
            uint legacyCount = gpu_load<uint>(root.BinMeta, 24u);
            gpu_store<uint4>(root.IndirectArgs, 8u, uint4((legacyCount + 63u) >> 6u, 1u, 1u, 0u));
        }
        return;
    }

    if (lane < 8u)
        sOctCount[lane] = 0u;
    if (lane == 0u)
        sLegacyCount = 0u;
    GroupMemoryBarrierWithGroupSync();

    uint2 traceSize = uint2(root.TraceWidth, root.TraceHeight);
    bool inBounds = all(id.xy < traceSize);
    uint cellFlags = inBounds ? gpu_texture<Texture2D<uint>>(root.CellFlagsTex.index).Load(int3(id.xy, 0)) : WORLD3D_GI_CELL_SKY;
    bool isSky = (cellFlags & WORLD3D_GI_CELL_SKY) != 0u;
    bool isLegacy = !isSky && (cellFlags & WORLD3D_GI_CELL_LEGACY_VOXEL) != 0u;
    uint maxRays = max(2u, min(root.MaxRaysPerCell, 8u));
    uint lobeCount = (!isSky && !isLegacy) ? min(maxRays, voxel_decode_lobe_count(cellFlags, maxRays)) : 0u;
    uint cellIdx = id.y * traceSize.x + id.x;

    if (root.Mode == 1u)
    {
        uint localLegacyIdx = 0u;
        if (isLegacy)
            InterlockedAdd(sLegacyCount, 1u, localLegacyIdx);

        uint baseSlot = cellIdx * maxRays;
        for (uint i = 0u; i < lobeCount; ++i)
        {
            uint2 req = gpu_load<uint2>(root.MissRequests, baseSlot + i);
            if ((req.y & 0x7FFF0000u) != 0u)
            {
                uint oct = voxel_octant_bin(voxel_oct_unpack_u16(req.x));
                uint dummy;
                InterlockedAdd(sOctCount[oct], 1u, dummy);
            }
        }
        GroupMemoryBarrierWithGroupSync();

        if (lane < 8u && sOctCount[lane] != 0u)
            gpu_atomic_add_u32(gpu_offset_bytes(root.BinMeta, lane * 4u), sOctCount[lane]);
        if (lane == 0u && sLegacyCount != 0u)
            sLegacyBase = gpu_atomic_add_u32(gpu_offset_bytes(root.BinMeta, 24u * 4u), sLegacyCount);
        GroupMemoryBarrierWithGroupSync();

        if (isLegacy)
            gpu_store<uint>(root.LegacyCells, sLegacyBase + localLegacyIdx, cellIdx);
        return;
    }

    // Mode 3: Scatter miss slots into coherent 8-octant regions.
    uint localOct[8];
    uint localOffset[8];
    uint baseSlot = cellIdx * maxRays;
    for (uint i = 0u; i < lobeCount; ++i)
    {
        localOct[i] = 8u;
        localOffset[i] = 0u;
        uint2 req = gpu_load<uint2>(root.MissRequests, baseSlot + i);
        if ((req.y & 0x7FFF0000u) != 0u)
        {
            uint oct = voxel_octant_bin(voxel_oct_unpack_u16(req.x));
            localOct[i] = oct;
            uint offset;
            InterlockedAdd(sOctCount[oct], 1u, offset);
            localOffset[i] = offset;
        }
    }
    GroupMemoryBarrierWithGroupSync();

    if (lane < 8u)
    {
        uint count = sOctCount[lane];
        sOctBase[lane] = count != 0u
            ? gpu_atomic_add_u32(gpu_offset_bytes(root.BinMeta, (16u + lane) * 4u), count)
            : 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    for (uint i = 0u; i < lobeCount; ++i)
    {
        uint oct = localOct[i];
        if (oct < 8u)
            gpu_store<uint>(root.SortedMissSlots, sOctBase[oct] + localOffset[i], baseSlot + i);
    }
}
