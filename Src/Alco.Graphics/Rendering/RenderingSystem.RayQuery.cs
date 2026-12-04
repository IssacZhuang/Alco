// High-level acceleration structure creation and build-size queries on RenderingSystem.

using System.Buffers;
using System.Diagnostics;
using Alco.Graphics.LowLevel;

namespace Alco.Graphics;

public sealed partial class RenderingSystem
{
    internal void OnAccelerationStructureCreated() => Interlocked.Increment(ref _liveAccelerationStructures);

    internal void OnAccelerationStructureReleased()
    {
        uint remaining = Interlocked.Decrement(ref _liveAccelerationStructures);
        Debug.Assert(!_destroyed && remaining != uint.MaxValue);
    }

    internal static TlasInstance[] RentLowLevelInstances(RenderingSystem system, ReadOnlySpan<TlasInstanceDesc> instances)
    {
        TlasInstance[] rented = ArrayPool<TlasInstance>.Shared.Rent(instances.Length);
        for (int i = 0; i < instances.Length; ++i)
            rented[i] = instances[i].ToLowLevel(system);
        return rented;
    }

    internal static BlasTriangleGeometry[] RentLowLevelGeometries(RenderingSystem system, ReadOnlySpan<BlasGeometry> geometries)
    {
        BlasTriangleGeometry[] rented = ArrayPool<BlasTriangleGeometry>.Shared.Rent(geometries.Length);
        for (int i = 0; i < geometries.Length; ++i)
            rented[i] = geometries[i].ToLowLevel(system);
        return rented;
    }

    /// <summary>Queries the storage and scratch sizes required to build a <see cref="Blas"/> from triangle geometries.</summary>
    public AccelerationStructureBuildSizes GetBlasBuildSizes(
        ReadOnlySpan<BlasGeometry> geometries,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        ObjectDisposedException.ThrowIf(_destroyed, this);
        BlasTriangleGeometry[] native = RentLowLevelGeometries(this, geometries);
        try
        {
            return _device.GetBlasBuildSizes(native.AsSpan(0, geometries.Length), flags);
        }
        finally
        {
            Array.Clear(native, 0, geometries.Length);
            ArrayPool<BlasTriangleGeometry>.Shared.Return(native);
        }
    }

    /// <summary>Queries the storage and scratch sizes required to build a <see cref="Tlas"/> from BLAS instances.</summary>
    public AccelerationStructureBuildSizes GetTlasBuildSizes(
        ReadOnlySpan<TlasInstanceDesc> instances,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        ObjectDisposedException.ThrowIf(_destroyed, this);
        TlasInstance[] native = RentLowLevelInstances(this, instances);
        try
        {
            return _device.GetTlasBuildSizes(native.AsSpan(0, instances.Length), flags);
        }
        finally
        {
            Array.Clear(native, 0, instances.Length);
            ArrayPool<TlasInstance>.Shared.Return(native);
        }
    }

    /// <summary>Allocates unbuilt bottom-level acceleration structure storage with an explicit byte size.</summary>
    public Blas CreateBlas(ulong sizeBytes, AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        ObjectDisposedException.ThrowIf(_destroyed, this);
        GPUBlas native = _device.CreateBlas(sizeBytes);
        return new Blas(this, native, sizeBytes, flags);
    }

    /// <summary>Allocates unbuilt top-level acceleration structure storage with an explicit byte size.</summary>
    public Tlas CreateTlas(ulong sizeBytes, AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        ObjectDisposedException.ThrowIf(_destroyed, this);
        GPUTlas native = _device.CreateTlas(sizeBytes);
        return new Tlas(this, native, sizeBytes, flags);
    }

    /// <summary>Queries the required size for <paramref name="geometries"/> and allocates unbuilt <see cref="Blas"/> storage.</summary>
    public Blas CreateBlas(
        ReadOnlySpan<BlasGeometry> geometries,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        AccelerationStructureBuildSizes sizes = GetBlasBuildSizes(geometries, flags);
        return CreateBlas(sizes.Size, flags);
    }

    /// <summary>Queries the required size for <paramref name="instances"/> and allocates unbuilt <see cref="Tlas"/> storage.</summary>
    public Tlas CreateTlas(
        ReadOnlySpan<TlasInstanceDesc> instances,
        AccelerationStructureBuildFlags flags = AccelerationStructureBuildFlags.None)
    {
        AccelerationStructureBuildSizes sizes = GetTlasBuildSizes(instances, flags);
        return CreateTlas(sizes.Size, flags);
    }
}
