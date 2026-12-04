// High-level RAII acceleration structure wrappers and geometry/instance descriptors for inline ray queries.

using System.Diagnostics;
using System.Numerics;
using Alco.Graphics.LowLevel;

namespace Alco.Graphics;

/// <summary>Describes one indexed triangle mesh input for a bottom-level acceleration structure.</summary>
public readonly record struct BlasGeometry
{
    /// <summary>Byte slice of float32 XYZ vertex positions starting at vertex zero.</summary>
    public required BufferSlice Positions { get; init; }

    /// <summary>Byte stride between consecutive vertex positions (a multiple of 4 and at least 12).</summary>
    public uint PositionStride { get; init; } = 12;

    /// <summary>Number of vertices accessible by the index range.</summary>
    public uint VertexCount { get; init; }

    /// <summary>Tightly packed index buffer slice (3 indices per triangle).</summary>
    public required BufferSlice Indices { get; init; }

    /// <summary>Element type stored in <see cref="Indices"/>.</summary>
    public IndexType IndexType { get; init; }

    /// <summary>Number of triangles referenced by this geometry.</summary>
    public uint TriangleCount { get; init; }

    /// <summary>Whether ray hits against this geometry can be committed without shader any-hit evaluation.</summary>
    public bool Opaque { get; init; } = true;

    /// <summary>Creates a triangle geometry descriptor with packed 12-byte position stride and opaque hit handling.</summary>
    public BlasGeometry() { }

    internal BlasTriangleGeometry ToLowLevel(RenderingSystem system)
    {
        Debug.Assert(Positions.Buffer != null && !Positions.Buffer.IsDisposed && ReferenceEquals(Positions.Buffer.System, system),
            "BLAS geometry Positions buffer must be live and owned by the target RenderingSystem.");
        Debug.Assert(Indices.Buffer != null && !Indices.Buffer.IsDisposed && ReferenceEquals(Indices.Buffer.System, system),
            "BLAS geometry Indices buffer must be live and owned by the target RenderingSystem.");
        return new BlasTriangleGeometry
        {
            Positions = Positions.LowLevelRange,
            PositionStride = PositionStride,
            VertexCount = VertexCount,
            Indices = Indices.LowLevelRange,
            IndexType = IndexType,
            TriangleCount = TriangleCount,
            Opaque = Opaque,
        };
    }
}

/// <summary>Describes an instance of a <see cref="Blas"/> placed inside a <see cref="Tlas"/>.</summary>
public readonly record struct TlasInstanceDesc
{
    /// <summary>The referenced bottom-level acceleration structure.</summary>
    public required Blas Blas { get; init; }

    /// <summary>Object-to-world affine transform in <see cref="Matrix4x4"/> row-vector convention.</summary>
    public required Matrix4x4 Transform { get; init; }

    /// <summary>Application-chosen 24-bit instance identifier visible to shaders (<c>0..0xFFFFFF</c>).</summary>
    public uint InstanceId { get; init; }

    /// <summary>8-bit visibility mask intersected against each ray's instance inclusion mask.</summary>
    public byte Mask { get; init; } = byte.MaxValue;

    /// <summary>Creates an instance descriptor with all visibility mask bits enabled.</summary>
    public TlasInstanceDesc() { }

    internal TlasInstance ToLowLevel(RenderingSystem system)
    {
        Debug.Assert(Blas != null && !Blas.IsDisposed && ReferenceEquals(Blas.System, system),
            "TLAS instance BLAS must be live and owned by the target RenderingSystem.");
        return new TlasInstance
        {
            Blas = Blas.Native,
            Transform = Transform,
            InstanceId = InstanceId,
            Mask = Mask,
        };
    }
}

/// <summary>Base RAII wrapper for a device-owned acceleration structure retired safely behind active GPU work.</summary>
public abstract class AccelerationStructure : RenderingResource
{
    internal readonly GPUAccelerationStructure NativeStructure;

    /// <summary>Allocated GPU storage size in bytes.</summary>
    public ulong SizeBytes { get; }

    /// <summary>Build flags specified when the acceleration structure was created.</summary>
    public AccelerationStructureBuildFlags BuildFlags { get; }

    internal RenderingSystem System => _system;

    private protected AccelerationStructure(
        RenderingSystem system,
        GPUAccelerationStructure native,
        ulong sizeBytes,
        AccelerationStructureBuildFlags buildFlags) : base(system)
    {
        NativeStructure = native;
        SizeBytes = sizeBytes;
        BuildFlags = buildFlags;
        system.OnAccelerationStructureCreated();
    }

    /// <summary>Releases native acceleration structure storage after GPU completion.</summary>
    protected override void Release()
    {
        NativeStructure.Destroy();
        _system.OnAccelerationStructureReleased();
    }
}

/// <summary>Bottom-level acceleration structure storing triangle geometry.</summary>
public sealed class Blas : AccelerationStructure
{
    internal GPUBlas Native => (GPUBlas)NativeStructure;

    internal Blas(
        RenderingSystem system,
        GPUBlas native,
        ulong sizeBytes,
        AccelerationStructureBuildFlags buildFlags) : base(system, native, sizeBytes, buildFlags)
    {
    }
}

/// <summary>Top-level acceleration structure storing transformed <see cref="Blas"/> instances for inline ray queries.</summary>
public sealed class Tlas : AccelerationStructure
{
    internal GPUTlas Native => (GPUTlas)NativeStructure;

    internal Tlas(
        RenderingSystem system,
        GPUTlas native,
        ulong sizeBytes,
        AccelerationStructureBuildFlags buildFlags) : base(system, native, sizeBytes, buildFlags)
    {
    }
}
