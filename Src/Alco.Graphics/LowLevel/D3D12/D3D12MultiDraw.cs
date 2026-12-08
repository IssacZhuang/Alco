using Alco.Graphics.Slang;
using static D3D12.D3D12Native;
using NativeSlangCompiler = Alco.Graphics.Slang.SlangCompiler;

namespace Alco.Graphics.LowLevel;

internal sealed unsafe partial class D3D12Device
{
    private const uint IndirectPackThreads = 64;
    private const uint MaxPackedIndirectDrawCount = 65535 * IndirectPackThreads;
    private readonly Lock IndirectPackLock = new();
    private nint IndirectPackRootSignature;
    private nint IndirectPackPipeline;

    private const string IndirectPackSource = """
        ByteAddressBuffer source : register(t0);
        RWByteAddressBuffer destination : register(u0);

        cbuffer PackParameters : register(b0)
        {
            uint sourceOffset;
            uint sourceStride;
            uint count;
            uint firstSlot;
            uint recordBytes;
        };

        [shader("compute")]
        [numthreads(64, 1, 1)]
        void packIndirect(uint3 threadId : SV_DispatchThreadID)
        {
            uint local = threadId.x;
            if (local >= count) return;
            uint slot = firstSlot + local;
            uint src = sourceOffset + local * sourceStride;
            uint dst = slot * (recordBytes + 4);
            destination.Store(dst, slot);
            destination.Store4(dst + 4, source.Load4(src));
            if (recordBytes == 20)
                destination.Store(dst + 20, source.Load(src + 16));
        }
        """;

    /// <summary>Records the GPU expansion from native draw records to explicit ordinal and draw records.</summary>
    public void PackIndirect(nint commands, ulong source, ulong destination, uint count, uint stride, uint recordBytes)
    {
        EnsureIndirectPackPipeline();
        CommandSetPipeline(commands, IndirectPackPipeline);
        CommandRootSignature(commands, IndirectPackRootSignature, false);
        Span<uint> constants = stackalloc uint[5];
        constants[1] = stride;
        constants[4] = recordBytes;
        // Byte-address shader operations take 32-bit offsets relative to the current source address.
        uint maxSliceCount = 1 + (uint.MaxValue - 32) / stride;
        for (uint first = 0; first < count;)
        {
            uint sliceCount = Math.Min(maxSliceCount, count - first);
            ulong address = source + (ulong)first * stride;
            constants[0] = (uint)(address & 15);
            constants[2] = sliceCount;
            constants[3] = first;
            CommandBindIndirectPack(commands, address & ~15ul, destination, constants);
            CommandDispatch(commands, (sliceCount + IndirectPackThreads - 1) / IndirectPackThreads, 1, 1);
            first += sliceCount;
        }
    }

    private void EnsureIndirectPackPipeline()
    {
        if (Volatile.Read(ref IndirectPackPipeline) != 0) return;
        lock (IndirectPackLock)
        {
            if (IndirectPackPipeline != 0) return;
            const string moduleName = "alco_dx12_indirect_pack";
            using NativeSlangCompiler compiler = new();
            using SlangCompileSession session = compiler.CreateSession(new SlangCompilerOptions { Target = SlangCodeTarget.Dxil });
            SlangModuleHandle module = session.LoadModuleFromSource(moduleName, moduleName + ".slang", IndirectPackSource);
            using SlangProgram program = session.Compile(module, [new("packIndirect", SlangShaderStage.Compute)]);
            RootParameter1* parameters = stackalloc RootParameter1[3];
            parameters[0] = new RootParameter1 { ParameterType = 3, Flags = 2 };
            parameters[1] = new RootParameter1 { ParameterType = 4, Flags = 2 };
            parameters[2] = new RootParameter1 { ParameterType = 1, ConstantCount = 5 };
            nint signature = CreateRootSignature(parameters, 3, 0);
            try
            {
                fixed (byte* code = program.EntryCode[0])
                {
                    PipelineComputeStream stream = new()
                    {
                        Root = new PipelineRootSubobject { Value = signature },
                        Compute = new PipelineShaderSubobject
                        {
                            Type = 6,
                            Value = new PipelineShaderBytecode { Code = code, Length = (nuint)program.EntryCode[0].Length },
                        },
                    };
                    D3D12Interop.Check(PipelineCreateState(Native, &stream, (nuint)sizeof(PipelineComputeStream), out nint pipeline),
                        "CreatePipelineState (indirect argument packing)");
                    IndirectPackRootSignature = signature;
                    Volatile.Write(ref IndirectPackPipeline, pipeline);
                }
            }
            catch
            {
                Release(signature);
                throw;
            }
        }
    }
}

internal sealed unsafe partial class D3D12CommandBuffer
{
    private CommandRenderTarget[]? PackedPassColors;
    private CommandDepthStencil PackedPassDepth;
    private bool PackedPassHasResolve;
    private GPUHeap PackedArguments;
    private List<GPUHeap>? SupersededPackedArguments;
    private bool PackedArgumentsUsed;

    private void BeginPackablePass(CommandRenderTarget* colors, CommandDepthStencil depthStencil)
    {
        PackedPassColors ??= new CommandRenderTarget[8];
        new ReadOnlySpan<CommandRenderTarget>(colors, (int)ColorCount).CopyTo(PackedPassColors);
        PackedPassDepth = depthStencil;
        PackedPassHasResolve = false;
        for (uint i = 0; i < ColorCount; ++i)
            PackedPassHasResolve |= colors[i].Ending.Type == 2;
        BeginPackedSegment(preserveContents: (RenderFlags & RenderingFlags.Resuming) != 0);
    }

    private void BeginPackedSegment(bool preserveContents, bool resolve = false)
    {
        // Compatibility segments must store attachments across argument preparation. Resolve only at the logical end.
        CommandRenderTarget* colors = stackalloc CommandRenderTarget[8];
        CommandDepthStencil depth = PackedPassDepth;
        for (uint i = 0; i < ColorCount; ++i)
        {
            colors[i] = PackedPassColors![i];
            if (preserveContents) colors[i].Beginning.Type = 1;
            if (!resolve) colors[i].Ending.Type = 1;
        }
        if (depth.DepthBeginning.Type != 3)
        {
            if (preserveContents) depth.DepthBeginning.Type = 1;
            depth.DepthEnding.Type = 1;
        }
        if (depth.StencilBeginning.Type != 3)
        {
            if (preserveContents) depth.StencilBeginning.Type = 1;
            depth.StencilEnding.Type = 1;
        }
        CommandBeginPass(Native, ColorCount, colors, DepthView != null || StencilView != null ? &depth : null, 1);
    }

    private D3D12GpuHeapOwner PreparePackedDraws(D3D12GpuHeapOwner source, ulong offset, uint count, uint stride, uint recordBytes)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, Owner.Capabilities.MaxIndirectDrawCount);
        ulong bytes = (ulong)count * (recordBytes + sizeof(uint));
        if (PackedArguments.Range.SizeBytes < bytes)
        {
            GPUHeap grown = Owner.CreateGPUHeap(Math.Max(bytes, Math.Max(65536ul, PackedArguments.Range.SizeBytes * 2)), MemoryType.GpuOnly);
            if (PackedArguments.Owner != null) (SupersededPackedArguments ??= []).Add(PackedArguments);
            PackedArguments = grown;
            PackedArgumentsUsed = false;
        }

        D3D12GpuHeapOwner target = (D3D12GpuHeapOwner)PackedArguments.Owner!;
        CommandEndPass(Native);
        if (PackedArgumentsUsed) BarrierPackedArguments(target.Native, read: false);
        Owner.PackIndirect(Native, source.Address + offset, target.Address, count, stride, recordBytes);
        BarrierPackedArguments(target.Native, read: true);
        PackedArgumentsUsed = true;
        CommandRootSignature(Native, Owner.RootSignature, false);
        CommandRootAddress(Native, BoundRoot, false);
        if (BoundTlas != 0) CommandRootTlas(Native, BoundTlas, false);
        NativePipeline = 0;
        PipelineDirty = true;
        BeginPackedSegment(preserveContents: true);
        BindNativePipeline(PipelineIndexType);
        return target;
    }

    private void BarrierPackedArguments(nint buffer, bool read)
    {
        CommandBufferBarrier barrier = new()
        {
            SyncBefore = read ? CommandSyncCompute : CommandSyncIndirect,
            SyncAfter = read ? CommandSyncIndirect : CommandSyncCompute,
            AccessBefore = BarrierAccess(read ? Access.ShaderWrite : Access.IndirectRead),
            AccessAfter = BarrierAccess(read ? Access.IndirectRead : Access.ShaderWrite),
            Resource = buffer,
            Size = ulong.MaxValue,
        };
        CommandBarrierGroup group = new() { Type = 2, Count = 1, Barriers = &barrier };
        CommandBarriers(Native, &group);
    }

    /// <summary>Retires replaced argument storage and makes the remaining allocation reusable.</summary>
    public void ResetPackedArguments()
    {
        PackedArgumentsUsed = false;
        if (SupersededPackedArguments == null) return;
        foreach (GPUHeap heap in SupersededPackedArguments) heap.Destroy();
        SupersededPackedArguments.Clear();
    }
}
