using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics.LowLevel;
using NUnit.Framework;

namespace Alco.Graphics.Test;

/// <summary>Verifies the portable draw ordinal against actual shader output.</summary>
[TestFixture]
[NonParallelizable]
public sealed unsafe class MultiDrawTests
{
    private const string ModuleName = "multi_draw_probe";
    private const string Source = """
        import Core;

        struct VertexOutput
        {
            float4 Position : SV_Position;
            nointerpolation uint3 Ids : TEXCOORD0;
        };

        [shader("vertex")]
        VertexOutput vertexMain(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
        {
            uint ordinal = gpu_draw_index();
            uint corner = vertex % 3;
            uint x = ordinal + (corner == 1 ? 1 : 0);
            uint y = instance + (corner == 2 ? 1 : 0);
            VertexOutput output;
            output.Position = float4(float(x) * (2.0 / 3.0) - 1, 1 - float(y), 0, 1);
            output.Ids = uint3(ordinal, instance, vertex / 6);
            return output;
        }

        [shader("pixel")]
        float4 pixelMain(VertexOutput input) : SV_Target0
        {
            return float4(float3(input.Ids + 1) / 255, 1);
        }
        """;

    private const string RewriteSource = """
        import Core;

        [GPURoot]
        struct RewriteRoot { GPUBufferView Arguments; };

        [shader("compute")]
        [numthreads(1, 1, 1)]
        void csMain()
        {
            GPUBufferView args = gpu_load_root<RewriteRoot>().Arguments;
            gpu_store(args, 1, 0u);
            gpu_store(args, 6, 6u);
            gpu_store(args, 7, 1u);
            gpu_store(args, 8, 21u);
            gpu_store(args, 9, 10u);
            gpu_store(args, 13, 0u);
        }
        """;

    /// <summary>Compiles a vertex entry that uses the engine's private draw ordinal.</summary>
    [TestCase(ShaderTarget.Spirv)]
    [TestCase(ShaderTarget.SpirvCompact)]
    [TestCase(ShaderTarget.Dxil)]
    [TestCase(ShaderTarget.MetalSource)]
    public void ValidateShader_DrawOrdinal(ShaderTarget target)
    {
        if (!ShaderCompiler.IsTargetSupported(target)) Assert.Ignore($"{target} is unavailable on this platform.");
        using ShaderCompiler compiler = new(target, new ShaderCompilerOptions { CacheDirectory = TestFramework.TestUtility.GetShaderCacheDirectory() });
        CompiledShader shader = Compile(compiler);
        ReadOnlySpan<byte> vertex = shader.GetStage(ShaderStageKind.Vertex).Code.Span;
        Assert.That(vertex.IsEmpty, Is.False);
        Assert.That(shader.Reflection.Root, Is.Null);
        Assert.That(shader.Reflection.Globals.Any(global => global.Name == "gpu_draw_index_data"), Is.False);
        if (target is ShaderTarget.Spirv or ShaderTarget.SpirvCompact)
        {
            ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(vertex);
            bool drawIndex = false;
            for (int i = 5; i < words.Length; i += (int)(words[i] >> 16))
            {
                if ((words[i] & 0xffff) != 71) continue;
                uint decoration = words[i + 2];
                if (decoration == 11 && words[i + 3] == 4426) drawIndex = true;
                if (decoration == 33) Assert.That(words[i + 3], Is.Not.EqualTo(4u));
            }
            Assert.That(drawIndex, Is.True, "SPIR-V must read the draw index builtin");
        }
        if (target == ShaderTarget.MetalSource)
            Assert.That(System.Text.Encoding.UTF8.GetString(vertex), Does.Contain("[[buffer(4)]]"));
    }

    /// <summary>Checks direct, single-record, and multi-record draws on a named backend.</summary>
    [TestCase(GraphicsBackend.Dx12, false)]
    [TestCase(GraphicsBackend.Dx12, true)]
    [TestCase(GraphicsBackend.VulkanCompact, false)]
    [TestCase(GraphicsBackend.Vulkan, false)]
    [TestCase(GraphicsBackend.Metal, false)]
    public void DrawOrdinal_Readback(GraphicsBackend backend, bool forcePackedDx12Arguments)
    {
        GPUDevice device;
        try
        {
            device = Gpu.CreateDevice(new DeviceDesc
            {
                Backend = backend,
                PipelineCacheDirectory = TestFramework.TestUtility.GetPipelineCacheDirectory(),
            });
        }
        catch (GPUException ex) when (ex.Error == Error.Unsupported)
        {
            Assert.Ignore($"{backend}: {ex.Message}");
            return;
        }

        try
        {
            if (device.ActiveBackend != backend)
                Assert.Ignore($"{backend} is unavailable; fell back to {device.ActiveBackend}.");
            if (device is D3D12Device dx12)
            {
                if (forcePackedDx12Arguments) dx12.IncrementingIndirectConstant = false;
                TestContext.Progress.WriteLine($"DX12 draw ordinals: {(dx12.IncrementingIndirectConstant ? "native increment" : "GPU-packed arguments")}");
            }
            TestContext.Progress.WriteLine($"Draw ordinal readback: {device.ActiveBackend}, {device.Caps.DeviceName}");
            RunReadback(device);
        }
        finally
        {
            device.Destroy();
        }
    }

    private static CompiledShader Compile(ShaderCompiler compiler) =>
        compiler.CompileSource(ModuleName, ModuleName + ".slang", Source, ShaderPipelineKind.Graphics);

    private static void RunReadback(GPUDevice device)
    {
        const int tileWidth = 8;
        const int regionWidth = 3 * tileWidth;
        const int width = 8 * regionWidth;
        const int height = 8;
        using ShaderCompiler compiler = new(device, new ShaderCompilerOptions { CacheDirectory = TestFramework.TestUtility.GetShaderCacheDirectory() });
        CompiledShader shader = Compile(compiler);
        CompiledShader rewriteShader = compiler.CompileSource("rewrite_draw_args", "rewrite_draw_args.slang", RewriteSource, ShaderPipelineKind.Compute);
        GPUPipeline? pipeline = null;
        GPUPipeline? rewritePipeline = null;
        GPUTextureHeap colorHeap = default;
        GPUTexture? color = null;
        GPURenderView? view = null;
        GPUHeap upload = default;
        GPUHeap argumentHeap = default;
        GPUHeap readback = default;
        GPUCommandPool? pool = null;
        GPUTimelineSemaphore? timeline = null;
        try
        {
            pipeline = device.CreateGraphicsPipeline(new GraphicsPipelineDesc
            {
                Vertex = shader.GetGpuStage(ShaderStageKind.Vertex),
                Pixel = shader.GetGpuStage(ShaderStageKind.Pixel),
                ColorTargets = [new ColorTargetDesc { Format = Format.Rgba8Unorm }],
            });
            rewritePipeline = device.CreateComputePipeline(rewriteShader.GetGpuStage(ShaderStageKind.Compute));
            TextureDesc desc = new()
            {
                Format = Format.Rgba8Unorm, Extent = new Extent3D(width, height, 1),
                Usage = TextureUsage.ColorAttachment | TextureUsage.TransferSource,
            };
            colorHeap = device.CreateTextureHeap(device.GetTextureSizeAlign(desc).Size);
            color = device.CreateTexture(desc, colorHeap, 0);
            view = color.CreateRenderView(new RenderViewDesc());
            upload = device.CreateGPUHeap(1024);
            argumentHeap = device.CreateGPUHeap(1024, MemoryType.GpuOnly);
            readback = device.CreateGPUHeap(width * height * 4, MemoryType.Readback);
            pool = device.CreateCommandPool(0);
            timeline = device.CreateTimelineSemaphore();

            BumpAllocator arena = new(upload.Range);
            GPUAllocation<uint> root = arena.Allocate<uint>(4);
            GPUAllocation<ushort> indices16 = arena.Allocate<ushort>(8);
            GPUAllocation<uint> indices32 = arena.Allocate<uint>(8);
            indices16.CpuSpan.Fill(90);
            indices32.CpuSpan.Fill(90);
            for (uint i = 0; i < 6; i++)
            {
                indices16.CpuSpan[(int)i + 2] = (ushort)(i + 18);
                indices32.CpuSpan[(int)i + 2] = i + 24;
            }
            ReadOnlySpan<uint> records =
            [
                0, 0, 0, 0,
                6, 2, 0, 13, 0, 0,
                6, 0, 6, 6, 0, 0,
                6, 2, 12, 5, 0, 0,
                6, 1, 2, unchecked((uint)-2), 3,
                0, 1, 2, unchecked((uint)-2), 3,
                6, 1, 2, 4, 3,
                6, 1, 36, 13,
            ];
            GPUAllocation<uint> staging = arena.Allocate<uint>((ulong)records.Length);
            records.CopyTo(staging.CpuSpan);
            GPURange arguments = argumentHeap.Range.GPURange.Slice(16, staging.SizeBytes);
            GPURange padded = arguments.Slice(16, 64);
            GPUAllocation<GPUBufferView> rewrite = arena.Allocate<GPUBufferView>(1);
            rewrite.CpuSpan[0] = padded.View;
            GPURenderingDesc clear = new() { Colors = [new GPUColorAttachment { RenderView = view, Load = LoadOp.Clear, Clear = Vector4.Zero }] };
            GPURenderingDesc load = new() { Colors = [new GPUColorAttachment { RenderView = view, Load = LoadOp.Load }] };

            for (uint frame = 0; frame < 2; frame++)
            {
                if (frame != 0) staging.CpuSpan[16] = 0;
                GPUCommandBuffer commands = pool.BeginCommands();
                if (frame == 0) commands.InitializeTexture(color);
                else commands.Barrier(Stage.Transfer | Stage.Indirect | Stage.Compute, Access.TransferRead | Access.IndirectRead | Access.ShaderWrite,
                    Stage.Transfer, Access.TransferWrite);
                commands.CopyMemory(staging.GPURange, arguments);
                commands.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Indirect | Stage.ColorOutput, Access.IndirectRead | Access.ColorWrite);
                commands.BeginRenderPass(clear);
                commands.BindPipeline(pipeline);
                SetRegion(commands, 0);
                commands.DrawIndirect(default, default, drawCount: 0);
                commands.DrawIndexedIndirect(default, default, default, default, drawCount: 0);
                commands.DrawIndirect(root.GPURange, padded, drawCount: 3, stride: 24);
                SetRegion(commands, 1);
                commands.Draw(root.GPURange, 6, firstVertex: 6, firstInstance: 8);
                IndexType type = frame == 0 ? IndexType.UInt16 : IndexType.UInt32;
                GPURange indices = frame == 0 ? indices16.GPURange : indices32.GPURange;
                int indexSize = frame == 0 ? sizeof(ushort) : sizeof(uint);
                SetRegion(commands, 2);
                commands.DrawIndexedIndirect(default, indices, type, arguments.Slice(88, 60), drawCount: 3);
                SetRegion(commands, 3);
                commands.DrawIndirect(default, arguments.Slice(148, 16));
                SetRegion(commands, 4);
                commands.DrawIndexed(default, indices.Slice((ulong)(2 * indexSize), (ulong)(6 * indexSize)), type, 6,
                    vertexOffset: frame == 0 ? 22 : 16, firstInstance: 4);
                commands.EndRenderPass();
                commands.Barrier(Stage.Indirect | Stage.Transfer, Access.IndirectRead | Access.TransferWrite, Stage.Compute, Access.ShaderWrite);
                commands.BindPipeline(rewritePipeline);
                commands.Dispatch(rewrite.GPURange, new Extent3D(1, 1, 1));
                commands.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Indirect, Access.IndirectRead);
                commands.Barrier(Stage.ColorOutput, Access.ColorWrite, Stage.ColorOutput, Access.ColorRead | Access.ColorWrite);
                commands.BeginRenderPass(load);
                commands.BindPipeline(pipeline);
                SetRegion(commands, 5);
                commands.DrawIndirect(default, padded, drawCount: 3, stride: 24);
                commands.EndRenderPass();
                commands.Barrier(Stage.ColorOutput, Access.ColorWrite, Stage.ColorOutput, Access.ColorRead | Access.ColorWrite);
                commands.BeginRenderPass(load, RenderingFlags.Suspending);
                commands.BindPipeline(pipeline);
                SetRegion(commands, 6);
                commands.Draw(default, 6);
                commands.EndRenderPass();
                commands.EndCommands();

                GPUCommandBuffer resumed = pool.BeginCommands();
                resumed.BeginRenderPass(load, RenderingFlags.Resuming);
                resumed.BindPipeline(pipeline);
                SetRegion(resumed, 7);
                resumed.DrawIndirect(default, padded, drawCount: 3, stride: 24);
                resumed.EndRenderPass();
                resumed.Barrier(Stage.ColorOutput, Access.ColorWrite, Stage.Transfer, Access.TransferRead);
                resumed.CopyTextureToMemory(color, readback.Range.GPURange);
                resumed.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
                resumed.EndCommands();
                TimelinePoint completion = new() { Semaphore = timeline, Value = frame + 1 };
                device.Submit(new SubmitDesc { Commands = [commands, resumed], Completion = completion });
                completion.Wait();

                byte lastSlot = frame == 0 ? (byte)3 : (byte)0;
                ReadOnlySpan<byte> firstRow = [1, 0, lastSlot, 1, 0, 0, 1, 0, 3, 1, 0, 0, 1, 0, 0, 0, 2, 0, 1, 0, 0, 0, 2, 0];
                ReadOnlySpan<byte> secondRow = [1, 0, lastSlot];
                byte indexId = frame == 0 ? (byte)4 : (byte)5;
                ReadOnlySpan<byte> vertexIds = [1, 0, 1, 1, 0, 0, indexId, 0, indexId, 1, 0, 0, indexId, 0, 0, 0, 1, 0, 1, 0, 0, 0, 1, 0];
                for (int row = 0; row < 2; row++)
                for (int tile = 0; tile < width / tileWidth; tile++)
                {
                    byte red = row == 0 ? firstRow[tile] : tile < secondRow.Length ? secondRow[tile] : (byte)0;
                    byte* pixel = readback.Range.Cpu + ((row * 4 + 1) * width + tile * tileWidth + 1) * 4;
                    Assert.That(pixel[0], Is.EqualTo(red), $"frame {frame}, tile {tile}, row {row}: draw ordinal + 1");
                    Assert.That(pixel[1], Is.EqualTo(red == 0 ? 0 : row + 1), $"frame {frame}, tile {tile}, row {row}: local instance + 1");
                    Assert.That(pixel[2], Is.EqualTo(red == 0 ? 0 : vertexIds[tile]), $"frame {frame}, tile {tile}, row {row}: vertex range");
                }
                pool.Reset();

                static void SetRegion(GPUCommandBuffer commands, int index) =>
                    commands.SetViewport(new Viewport { X = index * regionWidth, Width = regionWidth, Height = height });
            }
        }
        finally
        {
            device.WaitIdle();
            pool?.Destroy();
            timeline?.Destroy();
            readback.Destroy();
            argumentHeap.Destroy();
            upload.Destroy();
            view?.Destroy();
            color?.Destroy();
            colorHeap.Destroy();
            rewritePipeline?.Destroy();
            pipeline?.Destroy();
        }
    }
}
