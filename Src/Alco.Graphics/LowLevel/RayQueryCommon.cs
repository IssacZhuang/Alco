// Shared low-level helpers for acceleration structure geometry validation, 3x4 transforms, and TLAS instance staging.

using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Alco.Graphics.LowLevel;

// Transposed 3x4 affine row-major transform matching VkTransformMatrixKHR, DXR 3x4 rows, and MTL4 RowMajor layout.
[StructLayout(LayoutKind.Sequential)]
internal struct RayQueryTransform
{
    internal Vector4 Row0;
    internal Vector4 Row1;
    internal Vector4 Row2;

    internal static RayQueryTransform FromMatrix(Matrix4x4 matrix) => new()
    {
        Row0 = new Vector4(matrix.M11, matrix.M21, matrix.M31, matrix.M41),
        Row1 = new Vector4(matrix.M12, matrix.M22, matrix.M32, matrix.M42),
        Row2 = new Vector4(matrix.M13, matrix.M23, matrix.M33, matrix.M43),
    };
}

// Shared 64-byte hardware instance layout matching VkAccelerationStructureInstanceKHR and D3D12_RAYTRACING_INSTANCE_DESC.
[StructLayout(LayoutKind.Sequential)]
internal struct RayQueryInstanceRecord
{
    internal RayQueryTransform Transform;
    internal uint CustomIndexAndMask;
    internal uint ContributionAndFlags;
    internal ulong AccelerationStructureReference;
}

internal struct RayQueryStagingPool
{
    private GPUHeap ActiveHeap;
    private ulong Cursor;
    private List<GPUHeap>? Superseded;

    internal unsafe GPUAllocation<byte> Allocate(GPUDevice device, ulong size, ulong alignment = 16)
    {
        Debug.Assert(size != 0 && alignment != 0 && (alignment & (alignment - 1)) == 0);
        ulong alignedCursor = Backend.AlignUp(Cursor, alignment);
        if (ActiveHeap.Owner == null || alignedCursor > ActiveHeap.Range.SizeBytes ||
            size > ActiveHeap.Range.SizeBytes - alignedCursor)
        {
            ulong minCapacity = alignment > 16 ? size + alignment : size;
            ulong nextCapacity = Math.Max(minCapacity, Math.Max(64ul * 1024ul, ActiveHeap.Range.SizeBytes * 2));
            GPUHeap grown = device.CreateGPUHeap(nextCapacity, MemoryType.CpuVisible);
            if (ActiveHeap.Owner != null)
                (Superseded ??= []).Add(ActiveHeap);
            ActiveHeap = grown;
            alignedCursor = 0;
        }

        Cursor = alignedCursor + size;
        return new GPUAllocation<byte>
        {
            Cpu = ActiveHeap.Range.Cpu + alignedCursor,
            Buffer = ActiveHeap.Range.Buffer,
            Offset = ActiveHeap.Range.Offset + alignedCursor,
            SizeBytes = size,
        };
    }

    internal void Reset()
    {
        Cursor = 0;
        if (Superseded == null)
            return;
        for (int index = 0; index < Superseded.Count; ++index)
            Superseded[index].Destroy();
        Superseded.Clear();
    }

    internal void Destroy()
    {
        Reset();
        if (ActiveHeap.Owner != null)
        {
            ActiveHeap.Destroy();
            ActiveHeap = default;
        }
    }
}

internal static class RayQueryValidation
{
    internal static uint MapFlagsOrThrow(AccelerationStructureBuildFlags flags, DeviceCaps caps)
    {
        if ((flags & AccelerationStructureBuildFlags.AllowUpdate) != 0 && !caps.AccelerationStructureUpdate)
            throw new GPUException(Error.Unsupported, "Acceleration structure updates are unsupported on this device.");
        if ((flags & AccelerationStructureBuildFlags.AllowCompaction) != 0 && !caps.AccelerationStructureCompaction)
            throw new GPUException(Error.Unsupported, "Acceleration structure compaction is unsupported on this device.");
        return (uint)flags;
    }

    internal static void ValidateTriangleGeometries(ReadOnlySpan<BlasTriangleGeometry> geometries)
    {
        if (geometries.IsEmpty)
            throw new ArgumentException("At least one triangle geometry is required.", nameof(geometries));
        for (int i = 0; i < geometries.Length; ++i)
        {
            ref readonly BlasTriangleGeometry geometry = ref geometries[i];
            Debug.Assert(geometry.Positions.Buffer != null, "BLAS geometry Positions range must have a backing buffer.");
            Debug.Assert(geometry.Indices.Buffer != null, "BLAS geometry Indices range must have a backing buffer.");
            Debug.Assert(geometry.PositionStride >= 12 && (geometry.PositionStride & 3) == 0,
                "BLAS PositionStride must be a multiple of 4 and at least 12 bytes.");
            Debug.Assert((geometry.Positions.Offset & 3) == 0, "BLAS Positions offset must be 4-byte aligned.");
            Debug.Assert(geometry.VertexCount != 0 && geometry.TriangleCount != 0,
                "BLAS geometry VertexCount and TriangleCount must be positive.");
            ulong indexStride = geometry.IndexType == IndexType.UInt16 ? 2ul : 4ul;
            Debug.Assert((geometry.Indices.Offset & (indexStride - 1)) == 0, "BLAS Indices offset must match index alignment.");
            Debug.Assert(geometry.Indices.Size >= (ulong)geometry.TriangleCount * 3ul * indexStride,
                "BLAS Indices range is smaller than TriangleCount * 3 indices.");
            Debug.Assert(geometry.Positions.Size >= ((ulong)(geometry.VertexCount - 1) * geometry.PositionStride) + 12ul,
                "BLAS Positions range is smaller than VertexCount positions.");
        }
    }

    internal static void ValidateTlasInstances(ReadOnlySpan<TlasInstance> instances)
    {
        if (instances.IsEmpty)
            throw new ArgumentException("At least one TLAS instance is required.", nameof(instances));
        for (int i = 0; i < instances.Length; ++i)
        {
            ref readonly TlasInstance instance = ref instances[i];
            Debug.Assert(instance.Blas != null, "TLAS instance Blas cannot be null.");
            if (instance.InstanceId > Backend.MaxAccelerationStructureInstanceId)
                throw new ArgumentOutOfRangeException(nameof(instances), instance.InstanceId,
                    $"TLAS InstanceId must not exceed 0x{Backend.MaxAccelerationStructureInstanceId:X}.");
        }
    }
}
