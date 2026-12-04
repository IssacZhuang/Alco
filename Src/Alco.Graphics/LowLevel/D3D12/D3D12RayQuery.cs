// D3D12 DXR 1.1 inline ray-query acceleration structures, BLAS/TLAS builds/updates, compaction, and root SRV binding.

using System.Diagnostics;
using System.Runtime.InteropServices;
using static D3D12.D3D12Native;

namespace Alco.Graphics.LowLevel;

internal sealed unsafe class D3D12Blas : GPUBlas
{
    internal required D3D12Device Owner;
    internal ulong Address;
    internal HeapAllocation<byte> Storage;

    public override void Destroy() => Owner.DestroyAccelerationStructure(Storage);
}

internal sealed unsafe class D3D12Tlas : GPUTlas
{
    internal required D3D12Device Owner;
    internal ulong Address;
    internal HeapAllocation<byte> Storage;

    public override void Destroy() => Owner.DestroyAccelerationStructure(Storage);
}

internal sealed unsafe partial class D3D12Device
{
    private readonly Lock RayQueryStorageLock = new();
    private GPUHeapPool? RayQueryStoragePool;

    private void DestroyRayQuery()
    {
        lock (RayQueryStorageLock)
        {
            RayQueryStoragePool?.Destroy();
            RayQueryStoragePool = null;
        }
    }

    private void RequireInlineRayQuery()
    {
        if (!Capabilities.InlineRayQuery)
            throw new GPUException(Error.Unsupported, "Inline ray queries are not supported by this D3D12 device.");
    }

    internal static uint MapBuildFlags(AccelerationStructureBuildFlags flags, uint preference, DeviceCaps caps)
    {
        _ = RayQueryValidation.MapFlagsOrThrow(flags, caps);
        uint result = preference;
        if ((flags & AccelerationStructureBuildFlags.AllowUpdate) != 0)
            result |= RaytracingBuildFlagAllowUpdate;
        if ((flags & AccelerationStructureBuildFlags.AllowCompaction) != 0)
            result |= RaytracingBuildFlagAllowCompaction;
        return result;
    }

    internal void FillTriangleBuildInputs(
        ReadOnlySpan<BlasTriangleGeometry> geometries,
        RaytracingGeometryDesc* nativeGeometries)
    {
        RayQueryValidation.ValidateTriangleGeometries(geometries);
        if ((ulong)geometries.Length > RaytracingMaxGeometries)
            throw new ArgumentOutOfRangeException(nameof(geometries), "BLAS geometry count exceeds the DXR limit.");

        ulong totalPrimitives = 0;
        for (int i = 0; i < geometries.Length; ++i)
        {
            ref readonly BlasTriangleGeometry src = ref geometries[i];
            D3D12GpuHeapOwner positions = (D3D12GpuHeapOwner)src.Positions.Buffer!;
            D3D12GpuHeapOwner indices = (D3D12GpuHeapOwner)src.Indices.Buffer!;
            Debug.Assert(positions.Device == this && indices.Device == this);

            nativeGeometries[i] = new RaytracingGeometryDesc
            {
                Type = RaytracingGeometryTypeTriangles,
                Flags = src.Opaque ? RaytracingGeometryFlagOpaque : RaytracingGeometryFlagNone,
                Triangles = new RaytracingGeometryTrianglesDesc
                {
                    Transform3x4 = 0,
                    IndexFormat = src.IndexType == IndexType.UInt16 ? DxgiFormatR16Uint : DxgiFormatR32Uint,
                    VertexFormat = DxgiFormatR32G32B32Float,
                    IndexCount = src.TriangleCount * 3u,
                    VertexCount = src.VertexCount,
                    IndexBuffer = indices.Address + src.Indices.Offset,
                    VertexBuffer = new RaytracingGpuVirtualAddressAndStride
                    {
                        StartAddress = positions.Address + src.Positions.Offset,
                        StrideInBytes = src.PositionStride,
                    },
                },
            };
            totalPrimitives += src.TriangleCount;
        }
        if (totalPrimitives > RaytracingMaxPrimitives)
            throw new ArgumentOutOfRangeException(nameof(geometries), "BLAS total triangle count exceeds the DXR limit.");
    }

    /// <summary>Queries the byte requirements for building a bottom-level acceleration structure.</summary>
    public override AccelerationStructureBuildSizes GetBlasBuildSizes(
        ReadOnlySpan<BlasTriangleGeometry> geometries,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        RequireInlineRayQuery();
        uint nativeFlags = MapBuildFlags(flags, RaytracingBuildFlagPreferFastTrace, Capabilities);
        Span<RaytracingGeometryDesc> geomSpan = geometries.Length <= 16
            ? stackalloc RaytracingGeometryDesc[geometries.Length]
            : new RaytracingGeometryDesc[geometries.Length];

        fixed (RaytracingGeometryDesc* geometryPointer = geomSpan)
        {
            FillTriangleBuildInputs(geometries, geometryPointer);
            BuildRaytracingAccelerationStructureInputs inputs = new()
            {
                Type = RaytracingAsTypeBottomLevel,
                Flags = nativeFlags,
                NumDescs = (uint)geometries.Length,
                DescsLayout = 0,
                GeometryDescs = geometryPointer,
            };
            RaytracingAccelerationStructurePrebuildInfo info;
            GetRaytracingAccelerationStructurePrebuildInfo(Native, &inputs, &info);
            return new AccelerationStructureBuildSizes
            {
                Size = Backend.AlignUp(info.ResultDataMaxSizeInBytes, RaytracingAsByteAlignment),
                BuildScratch = new SizeAlign { Size = info.ScratchDataSizeInBytes, Align = RaytracingAsByteAlignment },
                UpdateScratch = (flags & AccelerationStructureBuildFlags.AllowUpdate) != 0
                    ? new SizeAlign { Size = info.UpdateScratchDataSizeInBytes, Align = RaytracingAsByteAlignment } : default,
            };
        }
    }

    /// <summary>Queries the byte requirements for building a top-level acceleration structure.</summary>
    public override AccelerationStructureBuildSizes GetTlasBuildSizes(
        ReadOnlySpan<TlasInstance> instances,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        RequireInlineRayQuery();
        RayQueryValidation.ValidateTlasInstances(instances);
        if ((ulong)instances.Length > RaytracingMaxInstances)
            throw new ArgumentOutOfRangeException(nameof(instances), "TLAS instance count exceeds the DXR limit.");

        uint nativeFlags = MapBuildFlags(flags, RaytracingBuildFlagPreferFastBuild, Capabilities);
        BuildRaytracingAccelerationStructureInputs inputs = new()
        {
            Type = RaytracingAsTypeTopLevel,
            Flags = nativeFlags,
            NumDescs = (uint)instances.Length,
            DescsLayout = 0,
            InstanceDescs = 0,
        };
        RaytracingAccelerationStructurePrebuildInfo info;
        GetRaytracingAccelerationStructurePrebuildInfo(Native, &inputs, &info);
        return new AccelerationStructureBuildSizes
        {
            Size = Backend.AlignUp(info.ResultDataMaxSizeInBytes, RaytracingAsByteAlignment),
            BuildScratch = new SizeAlign { Size = info.ScratchDataSizeInBytes, Align = RaytracingAsByteAlignment },
            UpdateScratch = (flags & AccelerationStructureBuildFlags.AllowUpdate) != 0
                ? new SizeAlign { Size = info.UpdateScratchDataSizeInBytes, Align = RaytracingAsByteAlignment } : default,
        };
    }

    private GPUHeap AllocateRayQueryStorageHeap(ulong size)
    {
        ulong aligned = Backend.AlignUp(size, RaytracingAsByteAlignment);
        HeapProperties properties = new() { Type = 1, CreationNodeMask = 1, VisibleNodeMask = 1 };
        ResourceDesc1 desc = new()
        {
            Dimension = 1,
            Width = aligned,
            Height = 1,
            DepthOrArraySize = 1,
            MipLevels = 1,
            SampleDesc = new SampleDesc { Count = 1 },
            Layout = 1,
            Flags = ResourceFlagAllowUnorderedAccess | ResourceFlagRaytracingAccelerationStructure,
        };
        nint resource = 0;
        D3D12Interop.Check(CreateCommittedResource3(Native, &properties, 0, &desc, -1, &resource),
            "create acceleration-structure storage buffer");
        // AS storage resources must not expose regular buffer SRV/UAV descriptors; keep ViewIndex = 0.
        D3D12GpuHeapOwner owner = new()
        {
            Device = this,
            Native = resource,
            Address = GetGPUVirtualAddress(resource),
            Size = aligned,
            Memory = MemoryType.GpuOnly,
        };
        return new GPUHeap
        {
            Range = new GPUAllocation<byte> { Buffer = owner, SizeBytes = aligned },
            Owner = owner,
        };
    }

    private (HeapAllocation<byte> Storage, ulong Address) AllocateAccelerationStructure(ulong size)
    {
        RequireInlineRayQuery();
        ArgumentOutOfRangeException.ThrowIfZero(size);
        ulong aligned = Backend.AlignUp(size, RaytracingAsByteAlignment);
        HeapAllocation<byte> storage;
        lock (RayQueryStorageLock)
        {
            RayQueryStoragePool ??= new GPUHeapPool(this, new HeapPoolDesc
            {
                InitialHeapSize = 16UL << 20,
                MaxHeapSize = 256UL << 20,
            }, MemoryType.GpuOnly, AllocateRayQueryStorageHeap, RaytracingAsByteAlignment);
            storage = RayQueryStoragePool.AllocateAligned(aligned, RaytracingAsByteAlignment);
        }
        if (storage.Range.SizeBytes == 0)
            throw new GPUException(Error.OutOfMemory, "Could not allocate device storage for acceleration structure.");

        D3D12GpuHeapOwner owner = (D3D12GpuHeapOwner)storage.Range.Buffer!;
        return (storage, owner.Address + storage.Range.Offset);
    }

    internal void DestroyAccelerationStructure(HeapAllocation<byte> storage)
    {
        if (storage.Range.SizeBytes == 0)
            return;
        lock (RayQueryStorageLock)
            RayQueryStoragePool?.Free(storage);
    }

    /// <summary>Allocates unbuilt storage for a bottom-level acceleration structure.</summary>
    public override GPUBlas CreateBlas(ulong size)
    {
        (HeapAllocation<byte> storage, ulong address) = AllocateAccelerationStructure(size);
        return new D3D12Blas { Owner = this, Storage = storage, Address = address };
    }

    /// <summary>Allocates unbuilt storage for a top-level acceleration structure.</summary>
    public override GPUTlas CreateTlas(ulong size)
    {
        (HeapAllocation<byte> storage, ulong address) = AllocateAccelerationStructure(size);
        return new D3D12Tlas { Owner = this, Storage = storage, Address = address };
    }
}

internal sealed unsafe partial class D3D12CommandBuffer
{
    private RayQueryStagingPool InstanceStaging;

    private void AssertComputeOrGeneralQueue()
    {
        Debug.Assert(Recording && !InRenderPass && Owner.Queues[Pool.QueueIndex].Type is 0 or 2,
            "Acceleration structure commands require a general or compute queue outside a render pass.");
    }

    internal void ResetRayQuery() => InstanceStaging.Reset();

    internal void DestroyRayQuery() => InstanceStaging.Destroy();

    /// <summary>Records a triangle BLAS build or update outside a render pass.</summary>
    public override void BuildBlas(
        GPUBlas destination,
        ReadOnlySpan<BlasTriangleGeometry> geometries,
        GPURange scratch,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None,
        GPUBlas? updateSource = null)
    {
        if (!Owner.Capabilities.InlineRayQuery)
            throw new GPUException(Error.Unsupported, "Inline ray queries are unsupported on this D3D12 device.");
        AssertComputeOrGeneralQueue();

        D3D12Blas dst = (D3D12Blas)destination;
        D3D12Blas? src = (D3D12Blas?)updateSource;
        Debug.Assert(dst != null && dst.Owner == Owner);
        Debug.Assert(src == null || src.Owner == Owner);

        uint nativeFlags = D3D12Device.MapBuildFlags(flags, RaytracingBuildFlagPreferFastTrace, Owner.Capabilities);
        if (src != null)
            nativeFlags |= RaytracingBuildFlagPerformUpdate;

        Span<RaytracingGeometryDesc> geomSpan = geometries.Length <= 16
            ? stackalloc RaytracingGeometryDesc[geometries.Length]
            : new RaytracingGeometryDesc[geometries.Length];

        fixed (RaytracingGeometryDesc* geometryPointer = geomSpan)
        {
            Owner.FillTriangleBuildInputs(geometries, geometryPointer);
            D3D12GpuHeapOwner scratchOwner = (D3D12GpuHeapOwner)scratch.Buffer!;
            Debug.Assert(scratchOwner != null && scratchOwner.Device == Owner);
            ulong scratchAddress = scratchOwner.Address + scratch.Offset;
            Debug.Assert(scratchAddress % RaytracingAsByteAlignment == 0,
                "Scratch address must be 256-byte aligned for DXR builds.");

            BuildRaytracingAccelerationStructureDesc desc = new()
            {
                DestAccelerationStructureData = dst.Address,
                Inputs = new BuildRaytracingAccelerationStructureInputs
                {
                    Type = RaytracingAsTypeBottomLevel,
                    Flags = nativeFlags,
                    NumDescs = (uint)geometries.Length,
                    DescsLayout = 0,
                    GeometryDescs = geometryPointer,
                },
                SourceAccelerationStructureData = src != null ? src.Address : 0,
                ScratchAccelerationStructureData = scratchAddress,
            };
            HasGpuWork = true;
            CommandBuildRaytracingAccelerationStructure(Native, &desc);
        }
    }

    /// <summary>Records an instance TLAS build or update outside a render pass.</summary>
    public override void BuildTlas(
        GPUTlas destination,
        ReadOnlySpan<TlasInstance> instances,
        GPURange scratch,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None,
        GPUTlas? updateSource = null)
    {
        if (!Owner.Capabilities.InlineRayQuery)
            throw new GPUException(Error.Unsupported, "Inline ray queries are unsupported on this D3D12 device.");
        AssertComputeOrGeneralQueue();

        D3D12Tlas dst = (D3D12Tlas)destination;
        D3D12Tlas? src = (D3D12Tlas?)updateSource;
        Debug.Assert(dst != null && dst.Owner == Owner);
        Debug.Assert(src == null || src.Owner == Owner);
        RayQueryValidation.ValidateTlasInstances(instances);

        uint nativeFlags = D3D12Device.MapBuildFlags(flags, RaytracingBuildFlagPreferFastBuild, Owner.Capabilities);
        if (src != null)
            nativeFlags |= RaytracingBuildFlagPerformUpdate;

        ulong instanceBytes = (ulong)instances.Length * (ulong)sizeof(RaytracingInstanceDesc);
        GPUAllocation<byte> staging = InstanceStaging.Allocate(Owner, instanceBytes, 16);
        RaytracingInstanceDesc* records = (RaytracingInstanceDesc*)staging.Cpu;
        for (int i = 0; i < instances.Length; ++i)
        {
            ref readonly TlasInstance inst = ref instances[i];
            D3D12Blas blas = (D3D12Blas)inst.Blas;
            Debug.Assert(blas.Owner == Owner);
            records[i] = new RaytracingInstanceDesc
            {
                Transform = RayQueryTransform.FromMatrix(inst.Transform),
                InstanceIdAndMask = (inst.InstanceId & Backend.MaxAccelerationStructureInstanceId) | ((uint)inst.Mask << 24),
                ContributionAndFlags = 0,
                AccelerationStructure = blas.Address,
            };
        }

        ulong instancesAddress = ((D3D12GpuHeapOwner)staging.Buffer!).Address + staging.Offset;
        D3D12GpuHeapOwner scratchOwner = (D3D12GpuHeapOwner)scratch.Buffer!;
        Debug.Assert(scratchOwner != null && scratchOwner.Device == Owner);
        ulong scratchAddress = scratchOwner.Address + scratch.Offset;
        Debug.Assert(scratchAddress % RaytracingAsByteAlignment == 0,
            "Scratch address must be 256-byte aligned for DXR builds.");

        BuildRaytracingAccelerationStructureDesc desc = new()
        {
            DestAccelerationStructureData = dst.Address,
            Inputs = new BuildRaytracingAccelerationStructureInputs
            {
                Type = RaytracingAsTypeTopLevel,
                Flags = nativeFlags,
                NumDescs = (uint)instances.Length,
                DescsLayout = 0,
                InstanceDescs = instancesAddress,
            },
            SourceAccelerationStructureData = src != null ? src.Address : 0,
            ScratchAccelerationStructureData = scratchAddress,
        };
        HasGpuWork = true;
        CommandBuildRaytracingAccelerationStructure(Native, &desc);
    }

    private static ulong NativeAsAddress(GPUAccelerationStructure structure, D3D12Device owner)
    {
        if (structure is D3D12Blas blas)
        {
            Debug.Assert(blas.Owner == owner);
            return blas.Address;
        }
        D3D12Tlas tlas = (D3D12Tlas)structure;
        Debug.Assert(tlas.Owner == owner);
        return tlas.Address;
    }

    /// <summary>Records a GPU write of the compacted byte size outside a render pass.</summary>
    public override void WriteAccelerationStructureCompactedSize(GPUAccelerationStructure source, GPURange destination)
    {
        if (!Owner.Capabilities.AccelerationStructureCompaction)
            throw new GPUException(Error.Unsupported, "Acceleration structure compaction is unsupported on this D3D12 device.");
        AssertComputeOrGeneralQueue();
        Debug.Assert((destination.Offset & 7) == 0 && destination.Size >= sizeof(ulong),
            "Compacted-size destination range must be 8-byte aligned and at least 8 bytes.");

        ulong srcAddress = NativeAsAddress(source, Owner);
        D3D12GpuHeapOwner dstOwner = (D3D12GpuHeapOwner)destination.Buffer!;
        Debug.Assert(dstOwner != null && dstOwner.Device == Owner);

        RaytracingAccelerationStructurePostbuildInfoDesc desc = new()
        {
            DestBuffer = dstOwner.Address + destination.Offset,
            InfoType = RaytracingPostbuildInfoCompactedSize,
        };
        HasGpuWork = true;
        CommandEmitRaytracingAccelerationStructurePostbuildInfo(Native, &desc, &srcAddress);
    }

    /// <summary>Records a compact copy outside a render pass.</summary>
    public override void CopyCompactedAccelerationStructure(GPUAccelerationStructure source, GPUAccelerationStructure destination)
    {
        if (!Owner.Capabilities.AccelerationStructureCompaction)
            throw new GPUException(Error.Unsupported, "Acceleration structure compaction is unsupported on this D3D12 device.");
        AssertComputeOrGeneralQueue();
        Debug.Assert(source.GetType() == destination.GetType() && !ReferenceEquals(source, destination),
            "Compacted copy requires two distinct structures of the same kind.");

        HasGpuWork = true;
        CommandCopyRaytracingAccelerationStructure(Native,
            NativeAsAddress(destination, Owner), NativeAsAddress(source, Owner), RaytracingCopyModeCompact);
    }

    /// <summary>Sets the single TLAS binding for subsequent compute or graphics ray queries.</summary>
    public override void SetRayQueryScene(GPUTlas? scene)
    {
        if (!Owner.Capabilities.InlineRayQuery)
            throw new GPUException(Error.Unsupported, "Inline ray queries are unsupported on this D3D12 device.");
        Debug.Assert(Recording && Owner.Queues[Pool.QueueIndex].Type is 0 or 2);

        ulong address = 0;
        if (scene != null)
        {
            D3D12Tlas tlas = (D3D12Tlas)scene;
            Debug.Assert(tlas.Owner == Owner);
            address = tlas.Address;
        }
        BoundTlas = address;
        if (address != 0)
        {
            CommandRootTlas(Native, address, false);
            if (Owner.Queues[Pool.QueueIndex].Type == 0)
                CommandRootTlas(Native, address, true);
        }
    }
}
