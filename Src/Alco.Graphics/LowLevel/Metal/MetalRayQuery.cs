// Metal 4 inline ray-query acceleration structures, BLAS/TLAS builds/refits, compaction, and argument-table binding.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Mtl = Metal;

namespace Alco.Graphics.LowLevel;

internal sealed unsafe class MetalBlas : GPUBlas
{
    internal required MetalDevice Owner;
    internal Mtl.MTLAccelerationStructure Native;
    internal Mtl.MTLResourceID ResourceId;

    public override void Destroy() => Owner.DestroyAccelerationStructure(Native);
}

internal sealed unsafe class MetalTlas : GPUTlas
{
    internal required MetalDevice Owner;
    internal Mtl.MTLAccelerationStructure Native;
    internal Mtl.MTLResourceID ResourceId;

    public override void Destroy() => Owner.DestroyAccelerationStructure(Native);
}

[StructLayout(LayoutKind.Sequential)]
internal struct MetalRayQueryInstanceRecord
{
    internal RayQueryTransform Transform;
    internal uint Options;
    internal uint Mask;
    internal uint IntersectionFunctionTableOffset;
    internal uint UserId;
    internal ulong AccelerationStructureId;
}

internal sealed unsafe partial class MetalDevice
{
    private const uint RayQueryMaxInstances = 1u << 24;
    private const int RayQueryMaxGeometries = 1 << 24;
    private const uint RayQueryMaxPrimitives = 1u << 28;

    private void RequireInlineRayQuery()
    {
        if (!Capabilities.InlineRayQuery)
            throw new GPUException(Error.Unsupported, "Inline ray queries are not supported by this Metal device.");
    }

    internal Mtl.MTLAccelerationStructureUsage MapBuildFlags(
        AccelerationStructureBuildFlags flags,
        Mtl.MTLAccelerationStructureUsage preference)
    {
        _ = RayQueryValidation.MapFlagsOrThrow(flags, Capabilities);
        Mtl.MTLAccelerationStructureUsage result = preference;
        if ((flags & AccelerationStructureBuildFlags.AllowUpdate) != 0)
            result |= Mtl.MTLAccelerationStructureUsage.Refit;
        return result;
    }

    internal Mtl.MTL4PrimitiveAccelerationStructureDescriptor DescribeRayQueryBlas(
        ReadOnlySpan<BlasTriangleGeometry> geometries,
        AccelerationStructureBuildFlags flags)
    {
        RayQueryValidation.ValidateTriangleGeometries(geometries);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(geometries.Length, RayQueryMaxGeometries, nameof(geometries));

        nint* geometryPtrs = stackalloc nint[geometries.Length <= 64 ? geometries.Length : 0];
        bool heapAllocated = geometries.Length > 64;
        if (heapAllocated)
            geometryPtrs = (nint*)NativeMemory.Alloc((nuint)geometries.Length, (nuint)sizeof(nint));
        Mtl.MTL4PrimitiveAccelerationStructureDescriptor descriptor = new();
        if (descriptor.NativePtr == 0)
        {
            if (heapAllocated) NativeMemory.Free(geometryPtrs);
            throw MetalBackend.CreationFailure(default, "primitive acceleration-structure descriptor");
        }

        int created = 0;
        ulong totalTriangles = 0;
        try
        {
            descriptor.Usage = MapBuildFlags(flags, Mtl.MTLAccelerationStructureUsage.PreferFastIntersection);
            for (int i = 0; i < geometries.Length; ++i)
            {
                ref readonly BlasTriangleGeometry input = ref geometries[i];
                MetalGpuHeapOwner positions = (MetalGpuHeapOwner)input.Positions.Buffer!;
                MetalGpuHeapOwner indices = (MetalGpuHeapOwner)input.Indices.Buffer!;
                Debug.Assert(positions.Device == this && indices.Device == this);

                totalTriangles += input.TriangleCount;
                if (totalTriangles > RayQueryMaxPrimitives)
                    throw new ArgumentOutOfRangeException(nameof(geometries), $"A Metal BLAS can contain at most {RayQueryMaxPrimitives} triangles.");

                Mtl.MTL4AccelerationStructureTriangleGeometryDescriptor geometry = new();
                if (geometry.NativePtr == 0)
                    throw MetalBackend.CreationFailure(default, "acceleration-structure triangle geometry descriptor");
                geometryPtrs[created++] = geometry.NativePtr;
                geometry.VertexBuffer = new Mtl.MTL4BufferRange
                {
                    BufferAddress = positions.Address + input.Positions.Offset,
                    Length = input.Positions.Size,
                };
                geometry.VertexStride = input.PositionStride;
                geometry.IndexBuffer = new Mtl.MTL4BufferRange
                {
                    BufferAddress = indices.Address + input.Indices.Offset,
                    Length = input.Indices.Size,
                };
                geometry.IndexType = input.IndexType == IndexType.UInt16 ? Mtl.MTLIndexType.UInt16 : Mtl.MTLIndexType.UInt32;
                geometry.TriangleCount = input.TriangleCount;
                geometry.Opaque = input.Opaque;
            }
            descriptor.GeometryDescriptors = Mtl.NSArray.Array(geometryPtrs, (ulong)geometries.Length);
            return descriptor;
        }
        catch
        {
            descriptor.Dispose();
            throw;
        }
        finally
        {
            for (int i = 0; i < created; ++i)
                new Mtl.NSObject(geometryPtrs[i]).Dispose();
            if (heapAllocated)
                NativeMemory.Free(geometryPtrs);
        }
    }

    internal Mtl.MTL4InstanceAccelerationStructureDescriptor DescribeRayQueryTlas(
        uint count,
        Mtl.MTL4BufferRange instances,
        AccelerationStructureBuildFlags flags)
    {
        Mtl.MTL4InstanceAccelerationStructureDescriptor descriptor = new();
        if (descriptor.NativePtr == 0)
            throw MetalBackend.CreationFailure(default, "instance acceleration-structure descriptor");
        descriptor.InstanceDescriptorBuffer = instances;
        descriptor.InstanceCount = count;
        descriptor.InstanceTransformationMatrixLayout = Mtl.MTLMatrixLayout.RowMajor;
        descriptor.Usage = MapBuildFlags(flags, Mtl.MTLAccelerationStructureUsage.PreferFastBuild);
        return descriptor;
    }

    private AccelerationStructureBuildSizes QueryBuildSizes(nint descriptor, AccelerationStructureBuildFlags flags)
    {
        Mtl.MTLAccelerationStructureSizes sizes = MtlDevice.GetAccelerationStructureSizes(descriptor);
        return new AccelerationStructureBuildSizes
        {
            Size = Backend.AlignUp(sizes.AccelerationStructureSize, Backend.AccelerationStructureStorageAlignment),
            BuildScratch = new SizeAlign
            {
                Size = Backend.AlignUp(Math.Max(sizes.BuildScratchBufferSize, 1ul), Backend.AccelerationStructureStorageAlignment),
                Align = Backend.AccelerationStructureStorageAlignment,
            },
            UpdateScratch = (flags & AccelerationStructureBuildFlags.AllowUpdate) != 0
                ? new SizeAlign
                {
                    Size = Backend.AlignUp(Math.Max(sizes.RefitScratchBufferSize, 1ul), Backend.AccelerationStructureStorageAlignment),
                    Align = Backend.AccelerationStructureStorageAlignment,
                }
                : default,
        };
    }

    /// <summary>Queries the byte requirements for building a bottom-level acceleration structure.</summary>
    public override AccelerationStructureBuildSizes GetBlasBuildSizes(
        ReadOnlySpan<BlasTriangleGeometry> geometries,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        RequireInlineRayQuery();
        using Mtl.NSAutoreleasePool pool = new();
        using Mtl.MTL4PrimitiveAccelerationStructureDescriptor descriptor = DescribeRayQueryBlas(geometries, flags);
        return QueryBuildSizes(descriptor.NativePtr, flags);
    }

    /// <summary>Queries the byte requirements for building a top-level acceleration structure.</summary>
    public override AccelerationStructureBuildSizes GetTlasBuildSizes(
        ReadOnlySpan<TlasInstance> instances,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        RequireInlineRayQuery();
        RayQueryValidation.ValidateTlasInstances(instances);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)instances.Length, RayQueryMaxInstances, nameof(instances));

        using Mtl.NSAutoreleasePool pool = new();
        using Mtl.MTL4InstanceAccelerationStructureDescriptor descriptor = DescribeRayQueryTlas((uint)instances.Length, default, flags);
        return QueryBuildSizes(descriptor.NativePtr, flags);
    }

    private Mtl.MTLAccelerationStructure CreateNativeAccelerationStructure(ulong size)
    {
        RequireInlineRayQuery();
        ArgumentOutOfRangeException.ThrowIfZero(size);
        ulong alignedSize = Backend.AlignUp(size, Backend.AccelerationStructureStorageAlignment);
        using Mtl.NSAutoreleasePool pool = new();
        Mtl.MTLAccelerationStructure structure = MtlDevice.NewAccelerationStructure(alignedSize);
        if (structure.NativePtr == 0)
            throw MetalBackend.CreationFailure(default, "acceleration-structure storage", Error.OutOfMemory);
        MetalBackend.AddResident(this, (Mtl.MTLResource)structure);
        return structure;
    }

    internal void DestroyAccelerationStructure(Mtl.MTLAccelerationStructure structure)
    {
        if (structure.NativePtr == 0)
            return;
        using Mtl.NSAutoreleasePool pool = new();
        MetalBackend.RemoveResident(this, (Mtl.MTLResource)structure);
        structure.Dispose();
    }

    /// <summary>Allocates unbuilt storage for a bottom-level acceleration structure.</summary>
    public override GPUBlas CreateBlas(ulong size)
    {
        Mtl.MTLAccelerationStructure native = CreateNativeAccelerationStructure(size);
        return new MetalBlas { Owner = this, Native = native, ResourceId = native.GpuResourceID };
    }

    /// <summary>Allocates unbuilt storage for a top-level acceleration structure.</summary>
    public override GPUTlas CreateTlas(ulong size)
    {
        Mtl.MTLAccelerationStructure native = CreateNativeAccelerationStructure(size);
        return new MetalTlas { Owner = this, Native = native, ResourceId = native.GpuResourceID };
    }
}

internal sealed unsafe partial class MetalCommandBuffer
{
    private RayQueryStagingPool InstanceStaging;

    private void ResetRayQuery() => InstanceStaging.Reset();

    private void DestroyRayQuery() => InstanceStaging.Destroy();

    private void AssertComputeOrGeneralQueue()
    {
        Debug.Assert(Recording && Render.NativePtr == 0 && (Pool.Kind == MetalQueueKind.General || Pool.Kind == MetalQueueKind.Compute),
            "Acceleration structure commands require a general or compute queue outside a render pass.");
    }

    private Mtl.MTL4BufferRange ScratchRange(GPURange scratch)
    {
        MetalGpuHeapOwner owner = (MetalGpuHeapOwner)scratch.Buffer!;
        Debug.Assert(owner != null && owner.Device == Owner);
        ulong address = owner.Address + scratch.Offset;
        Debug.Assert(address % Backend.AccelerationStructureStorageAlignment == 0,
            "Scratch address must be 256-byte aligned for Metal 4 acceleration structure builds.");
        return new Mtl.MTL4BufferRange { BufferAddress = address, Length = scratch.Size };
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
            throw new GPUException(Error.Unsupported, "Inline ray queries are unsupported on this Metal device.");
        AssertComputeOrGeneralQueue();

        MetalBlas dst = (MetalBlas)destination;
        MetalBlas? src = (MetalBlas?)updateSource;
        Debug.Assert(dst != null && dst.Owner == Owner);
        Debug.Assert(src == null || src.Owner == Owner);

        using Mtl.NSAutoreleasePool pool = new();
        using Mtl.MTL4PrimitiveAccelerationStructureDescriptor descriptor = Owner.DescribeRayQueryBlas(geometries, flags);
        Mtl.MTL4BufferRange scratchRange = ScratchRange(scratch);
        Mtl.MTL4ComputeCommandEncoder encoder = ComputeEncoder();
        if (src != null)
            encoder.RefitAccelerationStructure(src.Native, descriptor.NativePtr, ReferenceEquals(dst, src) ? default : dst.Native, scratchRange);
        else
            encoder.BuildAccelerationStructure(dst.Native, descriptor.NativePtr, scratchRange);
        HasPendingRayQueryBuild = true;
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
            throw new GPUException(Error.Unsupported, "Inline ray queries are unsupported on this Metal device.");
        AssertComputeOrGeneralQueue();

        MetalTlas dst = (MetalTlas)destination;
        MetalTlas? src = (MetalTlas?)updateSource;
        Debug.Assert(dst != null && dst.Owner == Owner);
        Debug.Assert(src == null || src.Owner == Owner);
        RayQueryValidation.ValidateTlasInstances(instances);

        ulong instanceBytes = (ulong)instances.Length * (ulong)sizeof(MetalRayQueryInstanceRecord);
        GPUAllocation<byte> staging = InstanceStaging.Allocate(Owner, instanceBytes, 16);
        MetalRayQueryInstanceRecord* records = (MetalRayQueryInstanceRecord*)staging.Cpu;
        for (int i = 0; i < instances.Length; ++i)
        {
            ref readonly TlasInstance inst = ref instances[i];
            MetalBlas blas = (MetalBlas)inst.Blas;
            Debug.Assert(blas.Owner == Owner);
            records[i] = new MetalRayQueryInstanceRecord
            {
                Transform = RayQueryTransform.FromMatrix(inst.Transform),
                Options = 0,
                Mask = inst.Mask,
                IntersectionFunctionTableOffset = 0,
                UserId = inst.InstanceId & Backend.MaxAccelerationStructureInstanceId,
                AccelerationStructureId = blas.ResourceId._impl,
            };
        }

        Mtl.MTL4BufferRange instanceRange = new()
        {
            BufferAddress = ((MetalGpuHeapOwner)staging.Buffer!).Address + staging.Offset,
            Length = instanceBytes,
        };
        Mtl.MTL4BufferRange scratchRange = ScratchRange(scratch);

        using Mtl.NSAutoreleasePool pool = new();
        using Mtl.MTL4InstanceAccelerationStructureDescriptor descriptor = Owner.DescribeRayQueryTlas((uint)instances.Length, instanceRange, flags);
        Mtl.MTL4ComputeCommandEncoder encoder = ComputeEncoder();
        if (src != null)
            encoder.RefitAccelerationStructure(src.Native, descriptor.NativePtr, ReferenceEquals(dst, src) ? default : dst.Native, scratchRange);
        else
            encoder.BuildAccelerationStructure(dst.Native, descriptor.NativePtr, scratchRange);
        HasPendingRayQueryBuild = true;
    }

    private static Mtl.MTLAccelerationStructure NativeAsHandle(GPUAccelerationStructure structure, MetalDevice owner)
    {
        if (structure is MetalBlas blas)
        {
            Debug.Assert(blas.Owner == owner);
            return blas.Native;
        }
        MetalTlas tlas = (MetalTlas)structure;
        Debug.Assert(tlas.Owner == owner);
        return tlas.Native;
    }

    /// <summary>Records a GPU write of the compacted byte size outside a render pass.</summary>
    public override void WriteAccelerationStructureCompactedSize(GPUAccelerationStructure source, GPURange destination)
    {
        if (!Owner.Capabilities.AccelerationStructureCompaction)
            throw new GPUException(Error.Unsupported, "Acceleration structure compaction is unsupported on this Metal device.");
        AssertComputeOrGeneralQueue();
        Debug.Assert((destination.Offset & 7) == 0 && destination.Size >= sizeof(ulong),
            "Compacted-size destination range must be 8-byte aligned and at least 8 bytes.");

        MetalGpuHeapOwner dstOwner = (MetalGpuHeapOwner)destination.Buffer!;
        Debug.Assert(dstOwner != null && dstOwner.Device == Owner);
        Mtl.MTL4BufferRange dstRange = new()
        {
            BufferAddress = dstOwner.Address + destination.Offset,
            Length = destination.Size,
        };
        using Mtl.NSAutoreleasePool pool = new();
        ComputeEncoder().WriteCompactedAccelerationStructureSize(NativeAsHandle(source, Owner), dstRange);
        HasPendingRayQueryBuild = true;
    }

    /// <summary>Records a compact copy outside a render pass.</summary>
    public override void CopyCompactedAccelerationStructure(GPUAccelerationStructure source, GPUAccelerationStructure destination)
    {
        if (!Owner.Capabilities.AccelerationStructureCompaction)
            throw new GPUException(Error.Unsupported, "Acceleration structure compaction is unsupported on this Metal device.");
        AssertComputeOrGeneralQueue();
        Debug.Assert(source.GetType() == destination.GetType() && !ReferenceEquals(source, destination),
            "Compacted copy requires two distinct structures of the same kind.");

        using Mtl.NSAutoreleasePool pool = new();
        ComputeEncoder().CopyAndCompactAccelerationStructure(NativeAsHandle(source, Owner), NativeAsHandle(destination, Owner));
        HasPendingRayQueryBuild = true;
    }

    /// <summary>Sets the single TLAS binding for subsequent compute or graphics ray queries.</summary>
    public override void SetRayQueryScene(GPUTlas? scene)
    {
        if (!Owner.Capabilities.InlineRayQuery)
            throw new GPUException(Error.Unsupported, "Inline ray queries are unsupported on this Metal device.");
        Debug.Assert(Recording && (Pool.Kind == MetalQueueKind.General || Pool.Kind == MetalQueueKind.Compute));

        using Mtl.NSAutoreleasePool pool = new();
        if (scene != null)
        {
            MetalTlas tlas = (MetalTlas)scene;
            Debug.Assert(tlas.Owner == Owner);
            Arguments.SetResource(tlas.ResourceId, MetalInterop.ArgRayQuerySceneIndex);
        }
        else
        {
            Arguments.SetAddress(0, MetalInterop.ArgRayQuerySceneIndex);
        }
    }
}
