// Minimal D3D12 DXR 1.1 (inline RayQuery) constants, descriptors, and COM vtable slots (Windows SDK 10.0.26100.0 d3d12.h).

using System.Runtime.InteropServices;
using Alco.Graphics.LowLevel;

namespace D3D12;

internal static unsafe partial class D3D12Native
{
    internal const int FeatureD3D12Options5 = 27;
    internal const int RaytracingTier11 = 11;
    internal const uint ResourceFlagRaytracingAccelerationStructure = 0x100;
    internal const uint RayQueryRootParameter = 2;

    internal const uint CommandSyncEmitPostbuildInfo = 0x4000;
    internal const uint CommandSyncBuildRaytracing = 0x800000;
    internal const uint CommandSyncCopyRaytracing = 0x1000000;
    internal const uint CommandAccessUnorderedAccess = 0x10;
    internal const uint CommandAccessShaderResource = 0x80;
    internal const uint CommandAccessAccelerationStructureRead = 0x4000;
    internal const uint CommandAccessAccelerationStructureWrite = 0x8000;

    internal const ulong RaytracingAsByteAlignment = 256;
    internal const uint RaytracingMaxGeometries = 16_777_216;
    internal const uint RaytracingMaxInstances = 16_777_216;
    internal const uint RaytracingMaxPrimitives = 536_870_912;

    internal const uint RaytracingAsTypeTopLevel = 0;
    internal const uint RaytracingAsTypeBottomLevel = 1;
    internal const uint RaytracingBuildFlagAllowUpdate = 0x1;
    internal const uint RaytracingBuildFlagAllowCompaction = 0x2;
    internal const uint RaytracingBuildFlagPreferFastTrace = 0x4;
    internal const uint RaytracingBuildFlagPreferFastBuild = 0x8;
    internal const uint RaytracingBuildFlagPerformUpdate = 0x20;
    internal const uint RaytracingCopyModeClone = 0;
    internal const uint RaytracingCopyModeCompact = 1;
    internal const uint RaytracingPostbuildInfoCompactedSize = 0;
    internal const uint RaytracingGeometryTypeTriangles = 0;
    internal const uint RaytracingGeometryFlagNone = 0;
    internal const uint RaytracingGeometryFlagOpaque = 1;

    internal const int DxgiFormatR32G32B32Float = 6;
    internal const int DxgiFormatR16Uint = 57;
    internal const int DxgiFormatR32Uint = 42;

    [StructLayout(LayoutKind.Sequential)]
    internal struct FeatureOptions5
    {
        internal int SRVOnlyTiledResourceTier3;
        internal int RenderPassesTier;
        internal int RaytracingTier;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RaytracingGpuVirtualAddressAndStride
    {
        internal ulong StartAddress;
        internal ulong StrideInBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RaytracingGeometryTrianglesDesc
    {
        internal ulong Transform3x4;
        internal int IndexFormat;
        internal int VertexFormat;
        internal uint IndexCount;
        internal uint VertexCount;
        internal ulong IndexBuffer;
        internal RaytracingGpuVirtualAddressAndStride VertexBuffer;
    }

    // Unions D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC (48B), AABBS_DESC (24B), and OMM_TRIANGLES_DESC (16B).
    [StructLayout(LayoutKind.Sequential)]
    internal struct RaytracingGeometryDesc
    {
        internal uint Type;
        internal uint Flags;
        internal RaytracingGeometryTrianglesDesc Triangles;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct BuildRaytracingAccelerationStructureInputs
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(4)] internal uint Flags;
        [FieldOffset(8)] internal uint NumDescs;
        [FieldOffset(12)] internal uint DescsLayout;
        [FieldOffset(16)] internal ulong InstanceDescs;
        [FieldOffset(16)] internal RaytracingGeometryDesc* GeometryDescs;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BuildRaytracingAccelerationStructureDesc
    {
        internal ulong DestAccelerationStructureData;
        internal BuildRaytracingAccelerationStructureInputs Inputs;
        internal ulong SourceAccelerationStructureData;
        internal ulong ScratchAccelerationStructureData;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RaytracingAccelerationStructurePrebuildInfo
    {
        internal ulong ResultDataMaxSizeInBytes;
        internal ulong ScratchDataSizeInBytes;
        internal ulong UpdateScratchDataSizeInBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RaytracingInstanceDesc
    {
        internal RayQueryTransform Transform;
        internal uint InstanceIdAndMask;
        internal uint ContributionAndFlags;
        internal ulong AccelerationStructure;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RaytracingAccelerationStructurePostbuildInfoDesc
    {
        internal ulong DestBuffer;
        internal uint InfoType;
    }

    // ID3D12Device5::GetRaytracingAccelerationStructurePrebuildInfo (slot 63 on _WIN32 ID3D12Device10Vtbl).
    internal static void GetRaytracingAccelerationStructurePrebuildInfo(
        nint device,
        BuildRaytracingAccelerationStructureInputs* desc,
        RaytracingAccelerationStructurePrebuildInfo* info) =>
        ((delegate* unmanaged[Stdcall]<nint, BuildRaytracingAccelerationStructureInputs*, RaytracingAccelerationStructurePrebuildInfo*, void>)
            (*(void***)device)[63])(device, desc, info);

    // ID3D12GraphicsCommandList4::BuildRaytracingAccelerationStructure (slot 72 on ID3D12GraphicsCommandList8Vtbl).
    internal static void CommandBuildRaytracingAccelerationStructure(
        nint commands,
        BuildRaytracingAccelerationStructureDesc* desc) =>
        ((delegate* unmanaged[Stdcall]<nint, BuildRaytracingAccelerationStructureDesc*, uint, void*, void>)
            (*(void***)commands)[72])(commands, desc, 0, null);

    // ID3D12GraphicsCommandList4::EmitRaytracingAccelerationStructurePostbuildInfo (slot 73 on ID3D12GraphicsCommandList8Vtbl).
    internal static void CommandEmitRaytracingAccelerationStructurePostbuildInfo(
        nint commands,
        RaytracingAccelerationStructurePostbuildInfoDesc* desc,
        ulong* sourceAccelerationStructureData) =>
        ((delegate* unmanaged[Stdcall]<nint, RaytracingAccelerationStructurePostbuildInfoDesc*, uint, ulong*, void>)
            (*(void***)commands)[73])(commands, desc, 1, sourceAccelerationStructureData);

    // ID3D12GraphicsCommandList4::CopyRaytracingAccelerationStructure (slot 74 on ID3D12GraphicsCommandList8Vtbl).
    internal static void CommandCopyRaytracingAccelerationStructure(
        nint commands,
        ulong destAccelerationStructureData,
        ulong sourceAccelerationStructureData,
        uint mode) =>
        ((delegate* unmanaged[Stdcall]<nint, ulong, ulong, uint, void>)
            (*(void***)commands)[74])(commands, destAccelerationStructureData, sourceAccelerationStructureData, mode);

    // Root parameter index 2: top-level acceleration structure SRV at register(t5, space0).
    internal static void CommandRootTlas(nint commands, ulong address, bool graphics) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, ulong, void>)(*(void***)commands)[graphics ? 40 : 39])
            (commands, RayQueryRootParameter, address);
}
