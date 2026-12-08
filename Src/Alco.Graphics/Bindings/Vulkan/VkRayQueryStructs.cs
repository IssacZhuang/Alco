// Vulkan KHR acceleration structure and inline ray query handle and struct layouts (vulkan_core.h 1.4).

using System.Diagnostics;
using System.Runtime.InteropServices;
using Alco.Graphics.LowLevel;

namespace Vulkan;

[DebuggerDisplay("{DebuggerDisplay,nq}")]
internal readonly partial struct VkAccelerationStructureKHR : IEquatable<VkAccelerationStructureKHR>
{
    public VkAccelerationStructureKHR(ulong handle) { Handle = handle; }
    public ulong Handle { get; }
    public bool IsNull => Handle == 0;
    public bool IsNotNull => Handle != 0;
    public static VkAccelerationStructureKHR Null => new(0);
    public static implicit operator VkAccelerationStructureKHR(ulong handle) => new(handle);
    public static implicit operator ulong(VkAccelerationStructureKHR handle) => handle.Handle;
    public static bool operator ==(VkAccelerationStructureKHR left, VkAccelerationStructureKHR right) => left.Handle == right.Handle;
    public static bool operator !=(VkAccelerationStructureKHR left, VkAccelerationStructureKHR right) => left.Handle != right.Handle;
    public bool Equals(VkAccelerationStructureKHR other) => Handle == other.Handle;
    public override bool Equals(object? obj) => obj is VkAccelerationStructureKHR handle && Equals(handle);
    public override int GetHashCode() => Handle.GetHashCode();
    private string DebuggerDisplay => $"{nameof(VkAccelerationStructureKHR)} [0x{Handle.ToString("X")}]";
}

internal unsafe struct VkPhysicalDeviceRayQueryFeaturesKHR
{
    public VkStructureType sType = VkStructureType.PhysicalDeviceRayQueryFeaturesKHR;
    public void* pNext;
    public VkBool32 rayQuery;
    public VkPhysicalDeviceRayQueryFeaturesKHR() { }
}

internal unsafe struct VkPhysicalDeviceAccelerationStructureFeaturesKHR
{
    public VkStructureType sType = VkStructureType.PhysicalDeviceAccelerationStructureFeaturesKHR;
    public void* pNext;
    public VkBool32 accelerationStructure;
    public VkBool32 accelerationStructureCaptureReplay;
    public VkBool32 accelerationStructureIndirectBuild;
    public VkBool32 accelerationStructureHostCommands;
    public VkBool32 descriptorBindingAccelerationStructureUpdateAfterBind;
    public VkPhysicalDeviceAccelerationStructureFeaturesKHR() { }
}

internal unsafe struct VkPhysicalDeviceAccelerationStructurePropertiesKHR
{
    public VkStructureType sType = VkStructureType.PhysicalDeviceAccelerationStructurePropertiesKHR;
    public void* pNext;
    public ulong maxGeometryCount;
    public ulong maxInstanceCount;
    public ulong maxPrimitiveCount;
    public uint maxPerStageDescriptorAccelerationStructures;
    public uint maxPerStageDescriptorUpdateAfterBindAccelerationStructures;
    public uint maxDescriptorSetAccelerationStructures;
    public uint maxDescriptorSetUpdateAfterBindAccelerationStructures;
    public uint minAccelerationStructureScratchOffsetAlignment;
    public VkPhysicalDeviceAccelerationStructurePropertiesKHR() { }
}

internal unsafe struct VkAccelerationStructureGeometryTrianglesDataKHR
{
    public VkStructureType sType = VkStructureType.AccelerationStructureGeometryTrianglesDataKHR;
    public void* pNext;
    public VkFormat vertexFormat;
    public ulong vertexData;
    public ulong vertexStride;
    public uint maxVertex;
    public VkIndexType indexType;
    public ulong indexData;
    public ulong transformData;
    public VkAccelerationStructureGeometryTrianglesDataKHR() { }
}

internal unsafe struct VkAccelerationStructureGeometryInstancesDataKHR
{
    public VkStructureType sType = VkStructureType.AccelerationStructureGeometryInstancesDataKHR;
    public void* pNext;
    public VkBool32 arrayOfPointers;
    public ulong data;
    public VkAccelerationStructureGeometryInstancesDataKHR() { }
}

[StructLayout(LayoutKind.Explicit)]
internal struct VkAccelerationStructureGeometryDataKHR
{
    [FieldOffset(0)] public VkAccelerationStructureGeometryTrianglesDataKHR triangles;
    [FieldOffset(0)] public VkAccelerationStructureGeometryInstancesDataKHR instances;
}

internal unsafe struct VkAccelerationStructureGeometryKHR
{
    public VkStructureType sType = VkStructureType.AccelerationStructureGeometryKHR;
    public void* pNext;
    public VkGeometryTypeKHR geometryType;
    public VkAccelerationStructureGeometryDataKHR geometry;
    public VkGeometryFlagsKHR flags;
    public VkAccelerationStructureGeometryKHR() { }
}

internal unsafe struct VkAccelerationStructureBuildGeometryInfoKHR
{
    public VkStructureType sType = VkStructureType.AccelerationStructureBuildGeometryInfoKHR;
    public void* pNext;
    public VkAccelerationStructureTypeKHR type;
    public VkBuildAccelerationStructureFlagsKHR flags;
    public VkBuildAccelerationStructureModeKHR mode;
    public VkAccelerationStructureKHR srcAccelerationStructure;
    public VkAccelerationStructureKHR dstAccelerationStructure;
    public uint geometryCount;
    public VkAccelerationStructureGeometryKHR* pGeometries;
    public VkAccelerationStructureGeometryKHR** ppGeometries;
    public ulong scratchData;
    public VkAccelerationStructureBuildGeometryInfoKHR() { }
}

internal struct VkAccelerationStructureBuildRangeInfoKHR
{
    public uint primitiveCount;
    public uint primitiveOffset;
    public uint firstVertex;
    public uint transformOffset;
}

internal unsafe struct VkAccelerationStructureBuildSizesInfoKHR
{
    public VkStructureType sType = VkStructureType.AccelerationStructureBuildSizesInfoKHR;
    public void* pNext;
    public ulong accelerationStructureSize;
    public ulong updateScratchSize;
    public ulong buildScratchSize;
    public VkAccelerationStructureBuildSizesInfoKHR() { }
}

internal unsafe struct VkAccelerationStructureCreateInfoKHR
{
    public VkStructureType sType = VkStructureType.AccelerationStructureCreateInfoKHR;
    public void* pNext;
    public uint createFlags;
    public VkBuffer buffer;
    public ulong offset;
    public ulong size;
    public VkAccelerationStructureTypeKHR type;
    public ulong deviceAddress;
    public VkAccelerationStructureCreateInfoKHR() { }
}

internal unsafe struct VkAccelerationStructureDeviceAddressInfoKHR
{
    public VkStructureType sType = VkStructureType.AccelerationStructureDeviceAddressInfoKHR;
    public void* pNext;
    public VkAccelerationStructureKHR accelerationStructure;
    public VkAccelerationStructureDeviceAddressInfoKHR() { }
}

internal unsafe struct VkCopyAccelerationStructureInfoKHR
{
    public VkStructureType sType = VkStructureType.CopyAccelerationStructureInfoKHR;
    public void* pNext;
    public VkAccelerationStructureKHR src;
    public VkAccelerationStructureKHR dst;
    public VkCopyAccelerationStructureModeKHR mode;
    public VkCopyAccelerationStructureInfoKHR() { }
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkAccelerationStructureInstanceKHR
{
    public RayQueryTransform transform;
    public uint customIndexAndMask;
    public uint shaderBindingTableOffsetAndFlags;
    public ulong accelerationStructureReference;
}
