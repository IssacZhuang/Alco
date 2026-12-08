// Vulkan Heap acceleration structure allocation, BLAS/TLAS builds/updates, compaction, and inline RayQuery scene binding.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Vk = Vulkan;

namespace Alco.Graphics.LowLevel;

internal static unsafe partial class VulkanBackend
{
    private const Vk.VkBufferUsageFlags RayQueryStorageUsage =
        Vk.VkBufferUsageFlags.AccelerationStructureStorageKHR | Vk.VkBufferUsageFlags.ShaderDeviceAddress;

    private const Vk.VkBufferUsageFlags RayQueryBuildInputBufferUsage =
        Backend.UniversalBufferUsage | Vk.VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR;

    internal static bool HasRayQueryEntryPoints(VulkanDeviceBase device)
    {
        Vk.VkDeviceApi api = device.Api;
        return api.vkResetQueryPool_ptr != default &&
            api.vkCmdCopyQueryPoolResults_ptr != default &&
            api.vkCreateAccelerationStructureKHR_ptr != default &&
            api.vkDestroyAccelerationStructureKHR_ptr != default &&
            api.vkGetAccelerationStructureDeviceAddressKHR_ptr != default &&
            api.vkGetAccelerationStructureBuildSizesKHR_ptr != default &&
            api.vkCmdBuildAccelerationStructuresKHR_ptr != default &&
            api.vkCmdWriteAccelerationStructuresPropertiesKHR_ptr != default &&
            api.vkCmdCopyAccelerationStructureKHR_ptr != default;
    }

    internal static bool SupportsRayQueryHeapMemory(VulkanDeviceBase device)
    {
        Vk.VkMemoryRequirements inputReqs = BufferMemoryRequirements(device, RayQueryBuildInputBufferUsage);
        if (!device.FindMemoryType(inputReqs.memoryTypeBits, Backend.CpuVisibleMemoryProperties, 0, inputReqs.size, out _) ||
            !device.FindMemoryType(inputReqs.memoryTypeBits, Vk.VkMemoryPropertyFlags.DeviceLocal, 0, inputReqs.size, out _,
                Vk.VkMemoryPropertyFlags.HostVisible))
        {
            return false;
        }
        Vk.VkMemoryRequirements storageReqs = BufferMemoryRequirements(device, RayQueryStorageUsage);
        return device.FindMemoryType(storageReqs.memoryTypeBits, Vk.VkMemoryPropertyFlags.DeviceLocal, 0, storageReqs.size, out _,
            Vk.VkMemoryPropertyFlags.HostVisible);
    }
}

internal sealed unsafe class VulkanBlas : GPUBlas
{
    internal required VulkanDevice Owner;
    internal Vk.VkAccelerationStructureKHR Handle;
    internal ulong Address;
    internal HeapAllocation<byte> Storage;

    public override void Destroy() => Owner.DestroyAccelerationStructure(Handle, Storage);
}

internal sealed unsafe class VulkanTlas : GPUTlas
{
    internal required VulkanDevice Owner;
    internal Vk.VkAccelerationStructureKHR Handle;
    internal ulong Address;
    internal HeapAllocation<byte> Storage;

    public override void Destroy() => Owner.DestroyAccelerationStructure(Handle, Storage);
}

internal sealed unsafe partial class VulkanDevice
{
    private readonly Lock RayQueryStorageLock = new();
    private GPUHeapPool? RayQueryStoragePool;

    internal override void DestroyRayQuery()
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
            throw new GPUException(Error.Unsupported, "Inline ray queries are not supported by this Vulkan device.");
    }

    private ulong ScratchAlignment => Math.Max((ulong)RayQueryProperties.minAccelerationStructureScratchOffsetAlignment, 16ul);

    internal static Vk.VkBuildAccelerationStructureFlagsKHR MapBuildFlags(
        AccelerationStructureBuildFlags flags,
        Vk.VkBuildAccelerationStructureFlagsKHR preference,
        DeviceCaps caps)
    {
        _ = RayQueryValidation.MapFlagsOrThrow(flags, caps);
        Vk.VkBuildAccelerationStructureFlagsKHR result = preference;
        if ((flags & AccelerationStructureBuildFlags.AllowUpdate) != 0)
            result |= Vk.VkBuildAccelerationStructureFlagsKHR.AllowUpdate;
        if ((flags & AccelerationStructureBuildFlags.AllowCompaction) != 0)
            result |= Vk.VkBuildAccelerationStructureFlagsKHR.AllowCompaction;
        return result;
    }

    private ulong ValidateTriangleGeometriesAndFill(
        ReadOnlySpan<BlasTriangleGeometry> geometries,
        Vk.VkAccelerationStructureGeometryKHR* nativeGeometries,
        uint* primitiveCounts)
    {
        RayQueryValidation.ValidateTriangleGeometries(geometries);
        if ((ulong)geometries.Length > RayQueryProperties.maxGeometryCount)
            throw new ArgumentOutOfRangeException(nameof(geometries), "BLAS geometry count exceeds the device limit.");

        ulong totalPrimitives = 0;
        for (int i = 0; i < geometries.Length; ++i)
        {
            ref readonly BlasTriangleGeometry src = ref geometries[i];
            VulkanGpuHeapOwner positions = (VulkanGpuHeapOwner)src.Positions.Buffer!;
            VulkanGpuHeapOwner indices = (VulkanGpuHeapOwner)src.Indices.Buffer!;
            Debug.Assert(positions.Device == this && indices.Device == this);

            nativeGeometries[i] = new Vk.VkAccelerationStructureGeometryKHR
            {
                geometryType = Vk.VkGeometryTypeKHR.Triangles,
                flags = src.Opaque ? Vk.VkGeometryFlagsKHR.Opaque : Vk.VkGeometryFlagsKHR.None,
                geometry = new Vk.VkAccelerationStructureGeometryDataKHR
                {
                    triangles = new Vk.VkAccelerationStructureGeometryTrianglesDataKHR
                    {
                        vertexFormat = Vk.VkFormat.R32G32B32Sfloat,
                        vertexData = positions.Backing.Address + src.Positions.Offset,
                        vertexStride = src.PositionStride,
                        maxVertex = src.VertexCount - 1,
                        indexType = src.IndexType == IndexType.UInt16 ? Vk.VkIndexType.Uint16 : Vk.VkIndexType.Uint32,
                        indexData = indices.Backing.Address + src.Indices.Offset,
                    },
                },
            };
            primitiveCounts[i] = src.TriangleCount;
            totalPrimitives += src.TriangleCount;
        }
        if (totalPrimitives > RayQueryProperties.maxPrimitiveCount)
            throw new ArgumentOutOfRangeException(nameof(geometries), "BLAS total triangle count exceeds the device limit.");
        return totalPrimitives;
    }

    /// <summary>Queries the byte requirements for building a bottom-level acceleration structure.</summary>
    public override AccelerationStructureBuildSizes GetBlasBuildSizes(
        ReadOnlySpan<BlasTriangleGeometry> geometries,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        RequireInlineRayQuery();
        Vk.VkBuildAccelerationStructureFlagsKHR nativeFlags = MapBuildFlags(flags, Vk.VkBuildAccelerationStructureFlagsKHR.PreferFastTrace, Capabilities);
        Span<Vk.VkAccelerationStructureGeometryKHR> geomSpan = geometries.Length <= 16
            ? stackalloc Vk.VkAccelerationStructureGeometryKHR[geometries.Length]
            : new Vk.VkAccelerationStructureGeometryKHR[geometries.Length];
        Span<uint> countsSpan = geometries.Length <= 16
            ? stackalloc uint[geometries.Length]
            : new uint[geometries.Length];

        fixed (Vk.VkAccelerationStructureGeometryKHR* nativeGeometries = geomSpan)
        fixed (uint* counts = countsSpan)
        {
            ValidateTriangleGeometriesAndFill(geometries, nativeGeometries, counts);
            Vk.VkAccelerationStructureBuildGeometryInfoKHR buildInfo = new()
            {
                type = Vk.VkAccelerationStructureTypeKHR.BottomLevel,
                flags = nativeFlags,
                geometryCount = (uint)geometries.Length,
                pGeometries = nativeGeometries,
            };
            Vk.VkAccelerationStructureBuildSizesInfoKHR sizes = new();
            Api.vkGetAccelerationStructureBuildSizesKHR(Vk.VkAccelerationStructureBuildTypeKHR.Device, &buildInfo, counts, &sizes);
            ulong align = ScratchAlignment;
            return new AccelerationStructureBuildSizes
            {
                Size = Backend.AlignUp(sizes.accelerationStructureSize, Backend.AccelerationStructureStorageAlignment),
                BuildScratch = new SizeAlign { Size = sizes.buildScratchSize, Align = align },
                UpdateScratch = (flags & AccelerationStructureBuildFlags.AllowUpdate) != 0
                    ? new SizeAlign { Size = sizes.updateScratchSize, Align = align } : default,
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
        if ((ulong)instances.Length > RayQueryProperties.maxInstanceCount)
            throw new ArgumentOutOfRangeException(nameof(instances), "TLAS instance count exceeds the device limit.");

        Vk.VkBuildAccelerationStructureFlagsKHR nativeFlags = MapBuildFlags(flags, Vk.VkBuildAccelerationStructureFlagsKHR.PreferFastBuild, Capabilities);
        Vk.VkAccelerationStructureGeometryKHR geometry = new()
        {
            geometryType = Vk.VkGeometryTypeKHR.Instances,
            geometry = new Vk.VkAccelerationStructureGeometryDataKHR
            {
                instances = new Vk.VkAccelerationStructureGeometryInstancesDataKHR(),
            },
        };
        Vk.VkAccelerationStructureBuildGeometryInfoKHR buildInfo = new()
        {
            type = Vk.VkAccelerationStructureTypeKHR.TopLevel,
            flags = nativeFlags,
            geometryCount = 1,
            pGeometries = &geometry,
        };
        uint count = (uint)instances.Length;
        Vk.VkAccelerationStructureBuildSizesInfoKHR sizes = new();
        Api.vkGetAccelerationStructureBuildSizesKHR(Vk.VkAccelerationStructureBuildTypeKHR.Device, &buildInfo, &count, &sizes);
        ulong align = ScratchAlignment;
        return new AccelerationStructureBuildSizes
        {
            Size = Backend.AlignUp(sizes.accelerationStructureSize, Backend.AccelerationStructureStorageAlignment),
            BuildScratch = new SizeAlign { Size = sizes.buildScratchSize, Align = align },
            UpdateScratch = (flags & AccelerationStructureBuildFlags.AllowUpdate) != 0
                ? new SizeAlign { Size = sizes.updateScratchSize, Align = align } : default,
        };
    }

    private GPUHeap AllocateRayQueryStorageHeap(ulong size)
    {
        VulkanGpuHeapOwner backing = new()
        {
            Device = this,
            Backing = CreateBackingBuffer(size,
                Vk.VkBufferUsageFlags.AccelerationStructureStorageKHR | Vk.VkBufferUsageFlags.ShaderDeviceAddress,
                Vk.VkMemoryPropertyFlags.DeviceLocal, 0, Vk.VkMemoryPropertyFlags.HostVisible),
        };
        return new GPUHeap { Range = new GPUAllocation<byte> { Buffer = backing, SizeBytes = size }, Owner = backing };
    }

    private (Vk.VkAccelerationStructureKHR Handle, HeapAllocation<byte> Storage, ulong Address) AllocateAccelerationStructure(
        Vk.VkAccelerationStructureTypeKHR type, ulong size)
    {
        RequireInlineRayQuery();
        ArgumentOutOfRangeException.ThrowIfZero(size);
        ulong alignedSize = Backend.AlignUp(size, Backend.AccelerationStructureStorageAlignment);
        HeapAllocation<byte> storage;
        lock (RayQueryStorageLock)
        {
            RayQueryStoragePool ??= new GPUHeapPool(this, new HeapPoolDesc
            {
                InitialHeapSize = 16UL << 20,
                MaxHeapSize = 256UL << 20,
            }, MemoryType.GpuOnly, AllocateRayQueryStorageHeap, Backend.AccelerationStructureStorageAlignment);
            storage = RayQueryStoragePool.AllocateAligned(alignedSize, Backend.AccelerationStructureStorageAlignment);
        }
        if (storage.Range.SizeBytes == 0)
            throw new GPUException(Error.OutOfMemory, "Could not allocate device storage for acceleration structure.");

        Vk.VkAccelerationStructureKHR handle = default;
        try
        {
            Vk.VkAccelerationStructureCreateInfoKHR info = new()
            {
                type = type,
                buffer = ((VulkanGpuHeapOwner)storage.Range.Buffer!).Backing.Buffer,
                offset = storage.Range.Offset,
                size = alignedSize,
            };
            Backend.CheckVk(Api.vkCreateAccelerationStructureKHR(&info, null, out handle), "vkCreateAccelerationStructureKHR", alignedSize);
            Vk.VkAccelerationStructureDeviceAddressInfoKHR addressInfo = new() { accelerationStructure = handle };
            ulong address = Api.vkGetAccelerationStructureDeviceAddressKHR(&addressInfo);
            if (address == 0)
                throw new GPUException(Error.DriverError, "The Vulkan driver did not return an acceleration structure device address.");
            return (handle, storage, address);
        }
        catch
        {
            DestroyAccelerationStructure(handle, storage);
            throw;
        }
    }

    internal void DestroyAccelerationStructure(Vk.VkAccelerationStructureKHR handle, HeapAllocation<byte> storage)
    {
        if (!handle.IsNull)
            Api.vkDestroyAccelerationStructureKHR(handle, null);
        if (storage.Range.SizeBytes != 0)
        {
            lock (RayQueryStorageLock)
                RayQueryStoragePool?.Free(storage);
        }
    }

    /// <summary>Allocates unbuilt storage for a bottom-level acceleration structure.</summary>
    public override GPUBlas CreateBlas(ulong size)
    {
        (Vk.VkAccelerationStructureKHR handle, HeapAllocation<byte> storage, ulong address) =
            AllocateAccelerationStructure(Vk.VkAccelerationStructureTypeKHR.BottomLevel, size);
        return new VulkanBlas { Owner = this, Handle = handle, Storage = storage, Address = address };
    }

    /// <summary>Allocates unbuilt storage for a top-level acceleration structure.</summary>
    public override GPUTlas CreateTlas(ulong size)
    {
        (Vk.VkAccelerationStructureKHR handle, HeapAllocation<byte> storage, ulong address) =
            AllocateAccelerationStructure(Vk.VkAccelerationStructureTypeKHR.TopLevel, size);
        return new VulkanTlas { Owner = this, Handle = handle, Storage = storage, Address = address };
    }

    internal void FillTriangleBuildInputs(
        ReadOnlySpan<BlasTriangleGeometry> geometries,
        Vk.VkAccelerationStructureGeometryKHR* nativeGeometries,
        uint* primitiveCounts) => ValidateTriangleGeometriesAndFill(geometries, nativeGeometries, primitiveCounts);

    internal uint GetMinScratchAlignment() => Math.Max(RayQueryProperties.minAccelerationStructureScratchOffsetAlignment, 16u);
}

internal sealed unsafe partial class VulkanHeapCommandBuffer
{
    private const uint CompactedSizePoolCapacity = 64;

    private RayQueryStagingPool InstanceStaging;
    private List<Vk.VkQueryPool>? CompactedSizePools;
    private uint CompactedSizeCursor;

    internal override void ResetRayQuery()
    {
        InstanceStaging.Reset();
        if (CompactedSizePools != null && CompactedSizeCursor != 0)
        {
            uint remaining = CompactedSizeCursor;
            for (int i = 0; i < CompactedSizePools.Count && remaining != 0; ++i)
            {
                uint count = Math.Min(remaining, CompactedSizePoolCapacity);
                Owner.Api.vkResetQueryPool(CompactedSizePools[i], 0, count);
                remaining -= count;
            }
            CompactedSizeCursor = 0;
        }
    }

    internal override void DestroyRayQuery()
    {
        InstanceStaging.Destroy();
        if (CompactedSizePools != null)
        {
            for (int i = 0; i < CompactedSizePools.Count; ++i)
            {
                if (!CompactedSizePools[i].IsNull)
                    Owner.Api.vkDestroyQueryPool(CompactedSizePools[i], null);
            }
            CompactedSizePools.Clear();
            CompactedSizePools = null;
        }
        CompactedSizeCursor = 0;
    }

    private void AssertComputeOrGeneralQueue()
    {
        Debug.Assert(QueueIndex < Owner.Caps.GeneralQueueCount + Owner.Caps.ComputeQueueCount,
            "Acceleration structure commands require a general or compute queue.");
    }

    /// <summary>Records a triangle BLAS build or update outside a render pass.</summary>
    public override void BuildBlas(
        GPUBlas destination,
        ReadOnlySpan<BlasTriangleGeometry> geometries,
        GPURange scratch,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None,
        GPUBlas? updateSource = null)
    {
        if (!Owner.Capabilities.InlineRayQuery)
            throw new GPUException(Error.Unsupported, "Inline ray queries are unsupported on this Vulkan device.");
        AssertComputeOrGeneralQueue();

        VulkanBlas dst = (VulkanBlas)destination;
        VulkanBlas? src = (VulkanBlas?)updateSource;
        Debug.Assert(dst != null && dst.Owner == Owner);
        Debug.Assert(src == null || src.Owner == Owner);

        VulkanDevice heapDevice = (VulkanDevice)Owner;
        Vk.VkBuildAccelerationStructureFlagsKHR nativeFlags =
            VulkanDevice.MapBuildFlags(flags, Vk.VkBuildAccelerationStructureFlagsKHR.PreferFastTrace, Owner.Capabilities);

        Span<Vk.VkAccelerationStructureGeometryKHR> geomSpan = geometries.Length <= 16
            ? stackalloc Vk.VkAccelerationStructureGeometryKHR[geometries.Length]
            : new Vk.VkAccelerationStructureGeometryKHR[geometries.Length];
        Span<uint> countsSpan = geometries.Length <= 16
            ? stackalloc uint[geometries.Length]
            : new uint[geometries.Length];
        Span<Vk.VkAccelerationStructureBuildRangeInfoKHR> rangesSpan = geometries.Length <= 16
            ? stackalloc Vk.VkAccelerationStructureBuildRangeInfoKHR[geometries.Length]
            : new Vk.VkAccelerationStructureBuildRangeInfoKHR[geometries.Length];

        fixed (Vk.VkAccelerationStructureGeometryKHR* nativeGeometries = geomSpan)
        fixed (uint* counts = countsSpan)
        fixed (Vk.VkAccelerationStructureBuildRangeInfoKHR* ranges = rangesSpan)
        {
            heapDevice.FillTriangleBuildInputs(geometries, nativeGeometries, counts);
            for (int i = 0; i < geometries.Length; ++i)
                ranges[i] = new Vk.VkAccelerationStructureBuildRangeInfoKHR { primitiveCount = counts[i] };

            VulkanGpuHeapOwner scratchOwner = (VulkanGpuHeapOwner)scratch.Buffer!;
            Debug.Assert(scratchOwner != null && scratchOwner.Device == Owner);
            ulong scratchAddress = scratchOwner.Backing.Address + scratch.Offset;
            Debug.Assert(scratchAddress % heapDevice.GetMinScratchAlignment() == 0,
                "Scratch address violates minAccelerationStructureScratchOffsetAlignment.");

            Vk.VkAccelerationStructureBuildGeometryInfoKHR buildInfo = new()
            {
                type = Vk.VkAccelerationStructureTypeKHR.BottomLevel,
                flags = nativeFlags,
                mode = src != null ? Vk.VkBuildAccelerationStructureModeKHR.Update : Vk.VkBuildAccelerationStructureModeKHR.Build,
                srcAccelerationStructure = src != null ? src.Handle : default,
                dstAccelerationStructure = dst.Handle,
                geometryCount = (uint)geometries.Length,
                pGeometries = nativeGeometries,
                scratchData = scratchAddress,
            };
            Vk.VkAccelerationStructureBuildRangeInfoKHR* rangePtr = ranges;
            Owner.Api.vkCmdBuildAccelerationStructuresKHR(Handle, 1, &buildInfo, &rangePtr);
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
            throw new GPUException(Error.Unsupported, "Inline ray queries are unsupported on this Vulkan device.");
        AssertComputeOrGeneralQueue();

        VulkanTlas dst = (VulkanTlas)destination;
        VulkanTlas? src = (VulkanTlas?)updateSource;
        Debug.Assert(dst != null && dst.Owner == Owner);
        Debug.Assert(src == null || src.Owner == Owner);
        RayQueryValidation.ValidateTlasInstances(instances);
        Vk.VkBuildAccelerationStructureFlagsKHR nativeFlags =
            VulkanDevice.MapBuildFlags(flags, Vk.VkBuildAccelerationStructureFlagsKHR.PreferFastBuild, Owner.Capabilities);

        ulong instanceBytes = (ulong)instances.Length * (ulong)sizeof(Vk.VkAccelerationStructureInstanceKHR);
        GPUAllocation<byte> staging = InstanceStaging.Allocate(Owner, instanceBytes, 16);
        Vk.VkAccelerationStructureInstanceKHR* records = (Vk.VkAccelerationStructureInstanceKHR*)staging.Cpu;
        for (int i = 0; i < instances.Length; ++i)
        {
            ref readonly TlasInstance inst = ref instances[i];
            VulkanBlas blas = (VulkanBlas)inst.Blas;
            Debug.Assert(blas.Owner == Owner);
            records[i] = new Vk.VkAccelerationStructureInstanceKHR
            {
                transform = RayQueryTransform.FromMatrix(inst.Transform),
                customIndexAndMask = (inst.InstanceId & Backend.MaxAccelerationStructureInstanceId) | ((uint)inst.Mask << 24),
                shaderBindingTableOffsetAndFlags = 0,
                accelerationStructureReference = blas.Address,
            };
        }

        ulong instancesAddress = ((VulkanGpuHeapOwner)staging.Buffer!).Backing.Address + staging.Offset;
        Vk.VkAccelerationStructureGeometryKHR geometry = new()
        {
            geometryType = Vk.VkGeometryTypeKHR.Instances,
            geometry = new Vk.VkAccelerationStructureGeometryDataKHR
            {
                instances = new Vk.VkAccelerationStructureGeometryInstancesDataKHR { data = instancesAddress },
            },
        };

        VulkanDevice heapDevice = (VulkanDevice)Owner;
        VulkanGpuHeapOwner scratchOwner = (VulkanGpuHeapOwner)scratch.Buffer!;
        Debug.Assert(scratchOwner != null && scratchOwner.Device == Owner);
        ulong scratchAddress = scratchOwner.Backing.Address + scratch.Offset;
        Debug.Assert(scratchAddress % heapDevice.GetMinScratchAlignment() == 0,
            "Scratch address violates minAccelerationStructureScratchOffsetAlignment.");

        Vk.VkAccelerationStructureBuildGeometryInfoKHR buildInfo = new()
        {
            type = Vk.VkAccelerationStructureTypeKHR.TopLevel,
            flags = nativeFlags,
            mode = src != null ? Vk.VkBuildAccelerationStructureModeKHR.Update : Vk.VkBuildAccelerationStructureModeKHR.Build,
            srcAccelerationStructure = src != null ? src.Handle : default,
            dstAccelerationStructure = dst.Handle,
            geometryCount = 1,
            pGeometries = &geometry,
            scratchData = scratchAddress,
        };
        Vk.VkAccelerationStructureBuildRangeInfoKHR range = new() { primitiveCount = (uint)instances.Length };
        Vk.VkAccelerationStructureBuildRangeInfoKHR* rangePtr = &range;
        Owner.Api.vkCmdBuildAccelerationStructuresKHR(Handle, 1, &buildInfo, &rangePtr);
    }

    private static Vk.VkAccelerationStructureKHR NativeAsHandle(GPUAccelerationStructure structure, VulkanDeviceBase owner)
    {
        if (structure is VulkanBlas blas)
        {
            Debug.Assert(blas.Owner == owner);
            return blas.Handle;
        }
        VulkanTlas tlas = (VulkanTlas)structure;
        Debug.Assert(tlas.Owner == owner);
        return tlas.Handle;
    }

    /// <summary>Records a GPU write of the compacted byte size outside a render pass.</summary>
    public override void WriteAccelerationStructureCompactedSize(GPUAccelerationStructure source, GPURange destination)
    {
        if (!Owner.Capabilities.AccelerationStructureCompaction)
            throw new GPUException(Error.Unsupported, "Acceleration structure compaction is unsupported on this Vulkan device.");
        AssertComputeOrGeneralQueue();
        Debug.Assert((destination.Offset & 7) == 0 && destination.Size >= sizeof(ulong),
            "Compacted-size destination range must be 8-byte aligned and at least 8 bytes.");

        Vk.VkAccelerationStructureKHR srcHandle = NativeAsHandle(source, Owner);
        VulkanGpuHeapOwner dstOwner = (VulkanGpuHeapOwner)destination.Buffer!;
        Debug.Assert(dstOwner != null && dstOwner.Device == Owner);

        CompactedSizePools ??= [];
        int poolIndex = (int)(CompactedSizeCursor / CompactedSizePoolCapacity);
        uint queryIndex = CompactedSizeCursor % CompactedSizePoolCapacity;
        if (poolIndex >= CompactedSizePools.Count)
        {
            Vk.VkQueryPoolCreateInfo createInfo = new()
            {
                queryType = Vk.VkQueryType.AccelerationStructureCompactedSizeKHR,
                queryCount = CompactedSizePoolCapacity,
            };
            Backend.CheckVk(Owner.Api.vkCreateQueryPool(&createInfo, null, out Vk.VkQueryPool newPool), "vkCreateQueryPool (compacted size)");
            Owner.Api.vkResetQueryPool(newPool, 0, CompactedSizePoolCapacity);
            CompactedSizePools.Add(newPool);
        }

        Vk.VkQueryPool pool = CompactedSizePools[poolIndex];
        ++CompactedSizeCursor;

        Owner.Api.vkCmdWriteAccelerationStructuresPropertiesKHR(Handle, 1, &srcHandle,
            Vk.VkQueryType.AccelerationStructureCompactedSizeKHR, pool, queryIndex);

        Vk.VkMemoryBarrier2 queryBarrier = new()
        {
            srcStageMask = Vk.VkPipelineStageFlags2.AccelerationStructureBuildKHR,
            dstStageMask = Vk.VkPipelineStageFlags2.Copy,
        };
        Vk.VkDependencyInfo dep = new() { memoryBarrierCount = 1, pMemoryBarriers = &queryBarrier };
        Owner.Dispatch.CmdPipelineBarrier2(Handle, &dep);

        Owner.Api.vkCmdCopyQueryPoolResults(Handle, pool, queryIndex, 1, dstOwner.Backing.Buffer, destination.Offset,
            sizeof(ulong), Vk.VkQueryResultFlags.Bit64 | Vk.VkQueryResultFlags.Wait);
    }

    /// <summary>Records a compact copy outside a render pass.</summary>
    public override void CopyCompactedAccelerationStructure(GPUAccelerationStructure source, GPUAccelerationStructure destination)
    {
        if (!Owner.Capabilities.AccelerationStructureCompaction)
            throw new GPUException(Error.Unsupported, "Acceleration structure compaction is unsupported on this Vulkan device.");
        AssertComputeOrGeneralQueue();
        Debug.Assert(source.GetType() == destination.GetType() && !ReferenceEquals(source, destination),
            "Compacted copy requires two distinct structures of the same kind.");

        Vk.VkCopyAccelerationStructureInfoKHR copyInfo = new()
        {
            src = NativeAsHandle(source, Owner),
            dst = NativeAsHandle(destination, Owner),
            mode = Vk.VkCopyAccelerationStructureModeKHR.Compact,
        };
        Owner.Api.vkCmdCopyAccelerationStructureKHR(Handle, &copyInfo);
    }

    /// <summary>Sets the single TLAS binding for subsequent compute or graphics ray queries.</summary>
    public override void SetRayQueryScene(GPUTlas? scene)
    {
        if (!Owner.Capabilities.InlineRayQuery)
            throw new GPUException(Error.Unsupported, "Inline ray queries are unsupported on this Vulkan device.");
        AssertComputeOrGeneralQueue();
        ulong address = 0;
        if (scene != null)
        {
            VulkanTlas tlas = (VulkanTlas)scene;
            Debug.Assert(tlas.Owner == Owner);
            address = tlas.Address;
        }
        PushAddress(2 * sizeof(ulong), address);
    }
}
