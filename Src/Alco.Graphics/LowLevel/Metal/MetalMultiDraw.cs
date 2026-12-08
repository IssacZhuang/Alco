using System.Numerics;
using System.Runtime.InteropServices;
using Mtl = Metal;

namespace Alco.Graphics.LowLevel;

internal sealed unsafe partial class MetalDevice
{
    private const uint IndirectDrawCapacity = 16_384;
    private const uint IndirectGroupSize = 32;
    private readonly Lock IndirectLock = new();
    private MetalPso? IndirectPipeline;
    private Mtl.MTLBuffer DrawOrdinals;

    private const string PrepareIndirectSource = """
        #include <metal_stdlib>
        #include <metal_command_buffer>
        using namespace metal;

        struct Batch
        {
            command_buffer commands;
            const device uchar* arguments;
            const device uchar* indices;
            const device uint* ordinals;
            const device uint* root;
            const device uint* textures;
            const device uint* samplers;
            const device uint* views;
            uint stride;
            uint primitive;
            uint indexSize;
        };

        kernel void prepareIndirect(constant Batch& batch [[buffer(0)]], uint slot [[thread_position_in_grid]])
        {
            render_command command(batch.commands, slot);
            command.reset();
            const device uint* args = reinterpret_cast<const device uint*>(batch.arguments + ulong(slot) * batch.stride);
            const uint count = args[0];
            const uint instances = args[1];
            if (count == 0 || instances == 0) return;

            if (batch.root) {
                command.set_vertex_buffer(batch.root, 0);
                command.set_fragment_buffer(batch.root, 0);
            }
            if (batch.textures) {
                command.set_vertex_buffer(batch.textures, 1);
                command.set_fragment_buffer(batch.textures, 1);
            }
            if (batch.samplers) {
                command.set_vertex_buffer(batch.samplers, 2);
                command.set_fragment_buffer(batch.samplers, 2);
            }
            command.set_vertex_buffer(batch.views, 3);
            command.set_fragment_buffer(batch.views, 3);
            command.set_vertex_buffer(batch.ordinals + slot, 4);

            const primitive_type primitive = primitive_type(batch.primitive);
            const uint first = args[2];
            if (batch.indexSize == 0) {
                command.draw_primitives(primitive, first, count, instances, args[3]);
                return;
            }
            const device uchar* indices = batch.indices + ulong(first) * batch.indexSize;
            const int baseVertex = as_type<int>(args[3]);
            const uint baseInstance = args[4];
            if (batch.indexSize == 2)
                command.draw_indexed_primitives(primitive, count, reinterpret_cast<const device ushort*>(indices), instances, baseVertex, baseInstance);
            else
                command.draw_indexed_primitives(primitive, count, reinterpret_cast<const device uint*>(indices), instances, baseVertex, baseInstance);
        }
        """;

    /// <summary>Returns the address of the shared immutable command-slot ordinals.</summary>
    public ulong DrawOrdinalAddress => DrawOrdinals.GpuAddress;

    private void CreateDrawOrdinals()
    {
        DrawOrdinals = MtlDevice.NewBuffer(IndirectDrawCapacity * sizeof(uint), Mtl.MTLResourceOptions.ResourceStorageModeShared);
        if (DrawOrdinals.NativePtr == 0) throw MetalBackend.CreationFailure(default, "draw ordinal storage");
        uint* values = (uint*)DrawOrdinals.Contents;
        for (uint i = 0; i < IndirectDrawCapacity; ++i) values[i] = i;
        MetalBackend.AddResident(this, DrawOrdinals);
    }

    private void DestroyIndirectDrawStorage()
    {
        IndirectPipeline?.Destroy();
        if (DrawOrdinals.NativePtr == 0) return;
        MetalBackend.RemoveResident(this, DrawOrdinals);
        DrawOrdinals.Dispose();
    }

    /// <summary>Gets the cached kernel for encoding batches into render ICBs.</summary>
    public MetalPso GetIndirectPipeline()
    {
        lock (IndirectLock)
        {
            return IndirectPipeline ??= (MetalPso)CreateComputePipeline(new ShaderStage
            {
                Code = System.Text.Encoding.UTF8.GetBytes(PrepareIndirectSource),
                EntryPoint = "prepareIndirect",
                ThreadgroupSize = new Extent3D(IndirectGroupSize, 1, 1),
            });
        }
    }
}

internal sealed unsafe partial class MetalCommandBuffer
{
    [StructLayout(LayoutKind.Sequential, Size = 80)]
    private struct IndirectParameters
    {
        public Mtl.MTLResourceID Commands;
        public ulong Arguments;
        public ulong Indices;
        public ulong Ordinals;
        public ulong Root;
        public ulong Textures;
        public ulong Samplers;
        public ulong Views;
        public uint Stride;
        public uint Primitive;
        public uint IndexSize;
    }

    private struct IndirectBatch
    {
        public Mtl.MTLIndirectCommandBuffer Commands;
        public Mtl.MTLBuffer Parameters;
        public uint Capacity;
        public uint Count;
    }

    private IndirectBatch[] IndirectBatches = [];
    private int IndirectBatchCount;
    private Mtl.MTL4ArgumentTable IndirectArguments;

    /// <summary>Counts the native preparation buffers in the current recording.</summary>
    public int IndirectPreparationCount { get; private set; }

    private ulong TextureHeapAddress;
    private ulong SamplerHeapAddress;

    private ref IndirectBatch ReserveIndirectBatch(uint count)
    {
        if (IndirectBatchCount == IndirectBatches.Length)
            Array.Resize(ref IndirectBatches, Math.Max(4, IndirectBatches.Length * 2));
        ref IndirectBatch batch = ref IndirectBatches[IndirectBatchCount];
        if (batch.Capacity < count)
        {
            using Mtl.MTLIndirectCommandBufferDescriptor descriptor = new(MetalInterop.ArgDrawOrdinalIndex + 1, MetalInterop.ArgBufferViewTableIndex + 1);
            if (descriptor.NativePtr == 0) throw MetalBackend.CreationFailure(default, "indirect render command descriptor");
            uint capacity = BitOperations.RoundUpToPowerOf2(count);
            Mtl.MTLIndirectCommandBuffer commands = Owner.MtlDevice.NewIndirectCommandBuffer(descriptor, capacity,
                Mtl.MTLResourceOptions.ResourceStorageModePrivate);
            if (commands.NativePtr == 0) throw MetalBackend.CreationFailure(default, "indirect render commands");
            MetalBackend.AddResident(Owner, commands);
            if (batch.Commands.NativePtr != 0)
            {
                MetalBackend.RemoveResident(Owner, batch.Commands);
                batch.Commands.Dispose();
            }
            batch.Commands = commands;
            batch.Capacity = capacity;
        }
        if (batch.Parameters.NativePtr == 0)
        {
            batch.Parameters = Owner.MtlDevice.NewBuffer((ulong)sizeof(IndirectParameters), Mtl.MTLResourceOptions.ResourceStorageModeShared);
            if (batch.Parameters.NativePtr == 0) throw MetalBackend.CreationFailure(default, "indirect batch parameters");
            MetalBackend.AddResident(Owner, batch.Parameters);
        }
        batch.Count = count;
        ++IndirectBatchCount;
        return ref batch;
    }

    private void DrawMultiIndirect(ulong arguments, uint count, uint stride, ulong indices = 0, uint indexSize = 0)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, Owner.Capabilities.MaxIndirectDrawCount);
        ref IndirectBatch batch = ref ReserveIndirectBatch(count);
        *(IndirectParameters*)batch.Parameters.Contents = new IndirectParameters
        {
            Commands = batch.Commands.GpuResourceID,
            Arguments = arguments,
            Indices = indices,
            Ordinals = Owner.DrawOrdinalAddress,
            Root = RootAddress,
            Textures = TextureHeapAddress,
            Samplers = SamplerHeapAddress,
            Views = Owner.BufferViewTable.GpuAddress,
            Stride = stride,
            Primitive = (uint)Pipeline!.PrimitiveType,
            IndexSize = indexSize,
        };
        ++Native.IndirectCount;
        Render.ExecuteCommands(batch.Commands, new Mtl.NSRange { length = count });
    }

    private void EncodeIndirectPreparation(NativeCommandBuffer native, MetalPso pipeline)
    {
        if (IndirectArguments.NativePtr == 0)
        {
            using Mtl.MTL4ArgumentTableDescriptor descriptor = new() { MaxBufferBindCount = 1 };
            if (descriptor.NativePtr == 0) throw MetalBackend.CreationFailure(default, "indirect batch argument table descriptor");
            Mtl.NSError error = default;
            IndirectArguments = Owner.MtlDevice.NewArgumentTable(descriptor, ref error);
            if (IndirectArguments.NativePtr == 0) throw MetalBackend.CreationFailure(error, "indirect batch argument table");
        }
        Mtl.MTL4CommandBuffer preparation = native.BeginPreparation(Owner.MtlDevice);
        Mtl.MTL4ComputeCommandEncoder encoder = preparation.ComputeCommandEncoder;
        encoder.SetComputePipelineState(pipeline.Compute);
        encoder.SetArgumentTable(IndirectArguments);
        int end = native.FirstIndirect + native.IndirectCount;
        for (int i = native.FirstIndirect; i < end; ++i)
        {
            ref IndirectBatch batch = ref IndirectBatches[i];
            IndirectArguments.SetAddress(batch.Parameters.GpuAddress, 0);
            encoder.DispatchThreads(new Mtl.MTLSize { width = batch.Count, height = 1, depth = 1 }, pipeline.Threads);
        }
        // The consumer may be in a different native command buffer.
        encoder.BarrierAfterStages(Mtl.MTLStages.StageDispatch, Mtl.MTLStages.StageVertex, Mtl.MTL4VisibilityOptions.Device);
        encoder.EndEncoding();
        preparation.EndCommandBuffer();
    }

    private void DestroyIndirectBatches()
    {
        for (int i = 0; i < IndirectBatches.Length; ++i)
        {
            ref IndirectBatch batch = ref IndirectBatches[i];
            if (batch.Commands.NativePtr != 0) MetalBackend.RemoveResident(Owner, batch.Commands);
            if (batch.Parameters.NativePtr != 0) MetalBackend.RemoveResident(Owner, batch.Parameters);
            batch.Commands.Dispose();
            batch.Parameters.Dispose();
        }
        IndirectArguments.Dispose();
    }
}
