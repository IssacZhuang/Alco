// High-level ray-query acceleration structure recording and GPU-only per-frame scratch allocation on RenderContext.

using System.Buffers;
using System.Diagnostics;
using Alco.Graphics.LowLevel;

namespace Alco.Graphics;

public sealed partial class RenderContext
{
    private GPUCommandBuffer CommandsOutsideRenderPass
    {
        get
        {
            Debug.Assert(!IsDisposed && _recording && _commands != null && !HasRenderPass,
                "Acceleration structure build/copy commands must be recorded outside a render pass.");
            FlushPendingTextureUploads(_commands);
            return _commands;
        }
    }

    private static void ResetScratchSlot(FrameSlot frame)
    {
        frame.ScratchCursor = 0;
        if (frame.SupersededScratchHeaps == null)
            return;
        for (int i = 0; i < frame.SupersededScratchHeaps.Count; ++i)
            frame.SupersededScratchHeaps[i].Destroy();
        frame.SupersededScratchHeaps.Clear();
    }

    private static void DestroyScratchSlot(FrameSlot frame)
    {
        ResetScratchSlot(frame);
        if (frame.ScratchHeap.Owner != null)
        {
            frame.ScratchHeap.Destroy();
            frame.ScratchHeap = default;
        }
    }

    private GPURange AllocateScratch(SizeAlign requirement)
    {
        ulong size = Math.Max(requirement.Size, 16);
        ulong alignment = Math.Max(requirement.Align, 16);
        Debug.Assert((alignment & (alignment - 1)) == 0);

        FrameSlot frame = _frames[_frameIndex];
        ulong alignedCursor = Backend.AlignUp(frame.ScratchCursor, alignment);
        if (frame.ScratchHeap.Owner == null ||
            alignedCursor > frame.ScratchHeap.Range.SizeBytes ||
            size > frame.ScratchHeap.Range.SizeBytes - alignedCursor)
        {
            ulong nextCapacity = Math.Max(size + alignment, Math.Max(256ul * 1024ul, frame.ScratchHeap.Range.SizeBytes * 2));
            GPUHeap grown = _system.Device.CreateGPUHeap(nextCapacity, MemoryType.GpuOnly);
            if (frame.ScratchHeap.Owner != null)
                (frame.SupersededScratchHeaps ??= []).Add(frame.ScratchHeap);
            frame.ScratchHeap = grown;
            alignedCursor = 0;
        }

        frame.ScratchCursor = alignedCursor + size;
        return frame.ScratchHeap.Range.GPURange.Slice(alignedCursor, size);
    }

    private void AssertOwnedStructure(AccelerationStructure structure)
    {
        ArgumentNullException.ThrowIfNull(structure);
        Debug.Assert(!structure.IsDisposed && ReferenceEquals(structure.System, _system),
            "AccelerationStructure must be live and owned by this RenderContext's RenderingSystem.");
    }

    /// <summary>Records a full triangle BLAS build outside a render pass using frame-managed GPU scratch memory.</summary>
    public void BuildBlas(Blas destination, ReadOnlySpan<BlasGeometry> geometries)
    {
        GPUCommandBuffer commands = CommandsOutsideRenderPass;
        AssertOwnedStructure(destination);
        BlasTriangleGeometry[] native = RenderingSystem.RentLowLevelGeometries(_system, geometries);
        try
        {
            ReadOnlySpan<BlasTriangleGeometry> span = native.AsSpan(0, geometries.Length);
            AccelerationStructureBuildSizes sizes = _system.Device.GetBlasBuildSizes(span, destination.BuildFlags);
            GPURange scratch = AllocateScratch(sizes.BuildScratch);
            commands.BuildBlas(destination.Native, span, scratch, destination.BuildFlags);
        }
        finally
        {
            Array.Clear(native, 0, geometries.Length);
            ArrayPool<BlasTriangleGeometry>.Shared.Return(native);
        }
    }

    /// <summary>Records an incremental vertex-position refit on a BLAS built with <see cref="AccelerationStructureBuildFlags.AllowUpdate"/>.</summary>
    public void UpdateBlas(Blas destination, ReadOnlySpan<BlasGeometry> geometries, Blas? updateSource = null)
    {
        GPUCommandBuffer commands = CommandsOutsideRenderPass;
        AssertOwnedStructure(destination);
        Blas source = updateSource ?? destination;
        AssertOwnedStructure(source);
        if ((source.BuildFlags & AccelerationStructureBuildFlags.AllowUpdate) == 0 ||
            (destination.BuildFlags & AccelerationStructureBuildFlags.AllowUpdate) == 0)
        {
            throw new InvalidOperationException("BLAS update requires AccelerationStructureBuildFlags.AllowUpdate on both source and destination.");
        }

        BlasTriangleGeometry[] native = RenderingSystem.RentLowLevelGeometries(_system, geometries);
        try
        {
            ReadOnlySpan<BlasTriangleGeometry> span = native.AsSpan(0, geometries.Length);
            AccelerationStructureBuildSizes sizes = _system.Device.GetBlasBuildSizes(span, source.BuildFlags);
            GPURange scratch = AllocateScratch(sizes.UpdateScratch);
            commands.BuildBlas(destination.Native, span, scratch, source.BuildFlags, source.Native);
        }
        finally
        {
            Array.Clear(native, 0, geometries.Length);
            ArrayPool<BlasTriangleGeometry>.Shared.Return(native);
        }
    }

    /// <summary>Records a full TLAS build outside a render pass using frame-managed GPU scratch memory.</summary>
    public void BuildTlas(Tlas destination, ReadOnlySpan<TlasInstanceDesc> instances)
    {
        GPUCommandBuffer commands = CommandsOutsideRenderPass;
        AssertOwnedStructure(destination);
        TlasInstance[] native = RenderingSystem.RentLowLevelInstances(_system, instances);
        try
        {
            ReadOnlySpan<TlasInstance> span = native.AsSpan(0, instances.Length);
            AccelerationStructureBuildSizes sizes = _system.Device.GetTlasBuildSizes(span, destination.BuildFlags);
            GPURange scratch = AllocateScratch(sizes.BuildScratch);
            commands.BuildTlas(destination.Native, span, scratch, destination.BuildFlags);
        }
        finally
        {
            Array.Clear(native, 0, instances.Length);
            ArrayPool<TlasInstance>.Shared.Return(native);
        }
    }

    /// <summary>Records an incremental instance-transform refit on a TLAS built with <see cref="AccelerationStructureBuildFlags.AllowUpdate"/>.</summary>
    public void UpdateTlas(Tlas destination, ReadOnlySpan<TlasInstanceDesc> instances, Tlas? updateSource = null)
    {
        GPUCommandBuffer commands = CommandsOutsideRenderPass;
        AssertOwnedStructure(destination);
        Tlas source = updateSource ?? destination;
        AssertOwnedStructure(source);
        if ((source.BuildFlags & AccelerationStructureBuildFlags.AllowUpdate) == 0 ||
            (destination.BuildFlags & AccelerationStructureBuildFlags.AllowUpdate) == 0)
        {
            throw new InvalidOperationException("TLAS update requires AccelerationStructureBuildFlags.AllowUpdate on both source and destination.");
        }

        TlasInstance[] native = RenderingSystem.RentLowLevelInstances(_system, instances);
        try
        {
            ReadOnlySpan<TlasInstance> span = native.AsSpan(0, instances.Length);
            AccelerationStructureBuildSizes sizes = _system.Device.GetTlasBuildSizes(span, source.BuildFlags);
            GPURange scratch = AllocateScratch(sizes.UpdateScratch);
            commands.BuildTlas(destination.Native, span, scratch, source.BuildFlags, source.Native);
        }
        finally
        {
            Array.Clear(native, 0, instances.Length);
            ArrayPool<TlasInstance>.Shared.Return(native);
        }
    }

    /// <summary>Records a GPU write of the compacted byte size into an 8-byte-aligned buffer slice.</summary>
    public void WriteAccelerationStructureCompactedSize(AccelerationStructure source, BufferSlice destination)
    {
        GPUCommandBuffer commands = CommandsOutsideRenderPass;
        AssertOwnedStructure(source);
        if ((source.BuildFlags & AccelerationStructureBuildFlags.AllowCompaction) == 0)
            throw new InvalidOperationException("Acceleration structure compaction query requires AccelerationStructureBuildFlags.AllowCompaction.");
        GPURange dstRange = ValidateBufferSlice(destination);
        commands.WriteAccelerationStructureCompactedSize(source.NativeStructure, dstRange);
    }

    /// <summary>Records a compacted copy from <paramref name="source"/> into a smaller <paramref name="destination"/>.</summary>
    public void CopyCompactedAccelerationStructure(AccelerationStructure source, AccelerationStructure destination)
    {
        GPUCommandBuffer commands = CommandsOutsideRenderPass;
        AssertOwnedStructure(source);
        AssertOwnedStructure(destination);
        if ((source.BuildFlags & AccelerationStructureBuildFlags.AllowCompaction) == 0)
            throw new InvalidOperationException("Acceleration structure compaction copy requires AccelerationStructureBuildFlags.AllowCompaction.");
        if (source.GetType() != destination.GetType() || ReferenceEquals(source, destination))
            throw new ArgumentException("Compacted copy requires two distinct acceleration structures of the same kind.");
        commands.CopyCompactedAccelerationStructure(source.NativeStructure, destination.NativeStructure);
    }

    /// <summary>Binds or clears the active top-level acceleration structure for subsequent shader ray queries.</summary>
    public void SetRayQueryScene(Tlas? scene) => SetRayQuerySceneCore(scene);

    private void SetRayQuerySceneCore(Tlas? scene)
    {
        if (scene != null)
            AssertOwnedStructure(scene);
        RecordingCommands.SetRayQueryScene(scene?.Native);
    }
}
