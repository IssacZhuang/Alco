using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics.LowLevel;
using NUnit.Framework;
using Vk = Vulkan;

namespace Alco.Graphics.Test;

/// <summary>End-to-end GPU tests targeting the VulkanCompact backend.</summary>
[TestFixture]
[NonParallelizable]
[Category("VulkanCompact")]
public sealed class AlcoGraphicsVulkanCompactTests
{
    private const string ComputeWriteShaderSource = """
        import Core;

        [GPURoot]
        struct ComputeRoot
        {
            GPUBufferView Output;
            float4 Value;
        };

        [shader("compute")]
        [numthreads(1, 1, 1)]
        void csMain(uint3 id : SV_DispatchThreadID)
        {
            ComputeRoot root = gpu_load_root<ComputeRoot>();
            gpu_store(root.Output, id.x, root.Value * float(id.x + 1));
        }
        """;

    private const string QuadShaderSource = """
        import Core;

        [GPURoot]
        struct QuadRoot
        {
            GPUTextureId Albedo;
            GPUSamplerId Sampler;
            float4 Tint;
        };

        struct VsOut
        {
            float4 Pos : SV_Position;
            float2 Uv : TEXCOORD0;
        };

        [shader("vertex")]
        VsOut vsMain(uint vertexId : SV_VertexID)
        {
            float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
            VsOut o;
            o.Pos = float4(uv * 2.0 - 1.0, 0.0, 1.0);
            o.Uv = uv;
            return o;
        }

        [shader("pixel")]
        float4 psMain(VsOut input) : SV_Target
        {
            QuadRoot root = gpu_load_root<QuadRoot>();
            float4 sampled = gpu_texture<Texture2D>(root.Albedo.index).Sample(gpu_sampler(root.Sampler.index), input.Uv);
            return sampled * root.Tint;
        }
        """;

    private static GPUDevice CreateVulkanCompactOrIgnore()
    {
        try
        {
            return Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.VulkanCompact });
        }
        catch (GPUException ex)
        {
            Assert.Ignore($"VulkanCompact backend unavailable on this host: {ex.Message}");
            throw;
        }
    }

    /// <summary>Selects Vulkan (or VulkanCompact fallback) on Windows/Linux and Metal on macOS for <see cref="GraphicsBackend.Auto"/>.</summary>
    [Test]
    public void AutoBackend_SelectsPlatformPreferredOrVulkanCompactFallback()
    {
        const string variable = "ALCO_GRAPHICS_BACKEND";
        string? previous = Environment.GetEnvironmentVariable(variable);
        GPUDevice? device = null;
        GPUDevice? explicitVulkan = null;
        try
        {
            Environment.SetEnvironmentVariable(variable, null);
            try
            {
                device = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.Auto });
            }
            catch (GPUException ex) when (ex.Error == Error.Unsupported)
            {
                Assert.Ignore($"No GPU backend available on this host: {ex.Message}");
                return;
            }

            if (OperatingSystem.IsMacOS())
            {
                Assert.That(device.ActiveBackend, Is.EqualTo(GraphicsBackend.Metal));
            }
            else if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                explicitVulkan = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.Vulkan });
                Assert.That(device.ActiveBackend, Is.EqualTo(explicitVulkan.ActiveBackend));
                Assert.That(device.ActiveBackend, Is.EqualTo(GraphicsBackend.Vulkan).Or.EqualTo(GraphicsBackend.VulkanCompact));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            explicitVulkan?.Destroy();
            device?.Destroy();
        }
    }

    /// <summary>Uses VulkanCompact when the requested backend cannot run on the current OS.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void UnsupportedBackend_FallsBackToVulkanCompact(bool useAuto)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            Assert.Ignore("This test requires a Vulkan platform without Metal.");
        CreateVulkanCompactOrIgnore().Destroy();

        const string variable = "ALCO_GRAPHICS_BACKEND";
        string? previous = Environment.GetEnvironmentVariable(variable);
        GPUDevice? device = null;
        try
        {
            Environment.SetEnvironmentVariable(variable, useAuto ? "metal" : "invalid-test-backend");
            device = Gpu.CreateDevice(new DeviceDesc { Backend = useAuto ? GraphicsBackend.Auto : GraphicsBackend.Metal });
            Assert.That(device.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            device?.Destroy();
        }
    }

    /// <summary>Uses VulkanCompact when a compatible Vulkan adapter fails logical device creation.</summary>
    [Test]
    public unsafe void VulkanDeviceCreationFailure_FallsBackToVulkanCompact()
    {
        CreateVulkanCompactOrIgnore().Destroy();
        DeviceDesc desc = new() { Backend = GraphicsBackend.Vulkan };
        GPUDevice preferred = Gpu.CreateDevice(desc);
        GraphicsBackend preferredBackend = preferred.ActiveBackend;
        preferred.Destroy();
        if (preferredBackend != GraphicsBackend.Vulkan)
            Assert.Ignore("Full Vulkan must pass compatibility checks before testing a creation failure.");

        var getProcAddress = Vk.Vulkan.vkGetInstanceProcAddr_ptr;
        GetVulkanProcAddress failOnce = (instance, name) =>
        {
            if (!MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name).SequenceEqual("vkCreateDevice"u8))
                return (nint)getProcAddress(instance, name).Value;
            Vk.Vulkan.vkGetInstanceProcAddr_ptr = getProcAddress;
            return (nint)(delegate* unmanaged<Vk.VkPhysicalDevice, Vk.VkDeviceCreateInfo*, Vk.VkAllocationCallbacks*, Vk.VkDevice*, Vk.VkResult>)&FailCreateDevice;
        };
        ErrorCallback? previousCallback = Gpu.ErrorCallback;
        List<string> diagnostics = [];
        GPUDevice? device = null;
        try
        {
            Gpu.SetErrorCallback((message, _) => diagnostics.Add(message));
            Vk.Vulkan.vkGetInstanceProcAddr_ptr = (delegate* unmanaged<Vk.VkInstance, byte*, Vk.PFN_vkVoidFunction>)
                Marshal.GetFunctionPointerForDelegate(failOnce);
            device = Gpu.CreateDevice(desc);
            Assert.That(device.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
            Assert.That(diagnostics.Any(message => message.Contains("vkCreateDevice failed", StringComparison.Ordinal) &&
                message.Contains("Falling back to VulkanCompact", StringComparison.Ordinal)), Is.True, string.Join("\n", diagnostics));
        }
        finally
        {
            Vk.Vulkan.vkGetInstanceProcAddr_ptr = getProcAddress;
            GC.KeepAlive(failOnce);
            Gpu.SetErrorCallback(previousCallback);
            device?.Destroy();
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private unsafe delegate nint GetVulkanProcAddress(nint instance, byte* name);

    [UnmanagedCallersOnly]
    private static unsafe Vk.VkResult FailCreateDevice(Vk.VkPhysicalDevice physicalDevice, Vk.VkDeviceCreateInfo* createInfo,
        Vk.VkAllocationCallbacks* allocator, Vk.VkDevice* device) => Vk.VkResult.ErrorInitializationFailed;

    /// <summary>Executes a compute shader on VulkanCompact and verifies buffer readback values.</summary>
    [Test]
    public unsafe void VulkanCompact_ComputeDispatch_WritesExpectedOutput()
    {
        GPUDevice device = CreateVulkanCompactOrIgnore();
        RenderingSystem system = new(device, textureHeapByteCount: 2 * 1024 * 1024, bufferHeapByteCount: 2 * 1024 * 1024);
        RenderContext context = new(system);
        try
        {
            Shader shader = system.Shaders.GetShaderFromSource("vkc_compute_write", "vkc_compute_write.slang", ComputeWriteShaderSource);
            Buffer output = system.CreateBuffer(4 * (ulong)sizeof(Vector4));
            Material material = shader.CreateMaterial();
            material.SetBuffer("Output", output);
            Vector4 val = new(1.0f, 2.0f, 3.0f, 4.0f);
            material.SetData("Value", ref val);

            context.BeginFrame();
            using (var compute = context.BeginCompute())
            {
                compute.Dispatch(material, new Extent3D(4, 1, 1));
            }
            context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Host, Access.HostRead);
            context.SubmitWithCompletion().Wait();

            GPUHeap readback = device.AllocateGPUHeap(4 * (ulong)sizeof(Vector4), MemoryType.Readback);
            try
            {
                context.BeginFrame();
                context.CopyMemory(output.GetRange(), readback.Range.GPURange);
                context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
                context.SubmitWithCompletion().Wait();

                Vector4* results = (Vector4*)readback.Range.Cpu;
                Assert.That(results[0], Is.EqualTo(new Vector4(1, 2, 3, 4)));
                Assert.That(results[1], Is.EqualTo(new Vector4(2, 4, 6, 8)));
                Assert.That(results[2], Is.EqualTo(new Vector4(3, 6, 9, 12)));
                Assert.That(results[3], Is.EqualTo(new Vector4(4, 8, 12, 16)));
            }
            finally
            {
                readback.Destroy();
                output.Dispose();
            }
        }
        finally
        {
            context.Dispose();
            system.Dispose();
            device.Destroy();
        }
    }

    /// <summary>Executes a bindless graphics pass on VulkanCompact and verifies rendered pixel readback.</summary>
    [Test]
    public unsafe void VulkanCompact_GraphicsBindlessQuad_RendersExpectedColor()
    {
        GPUDevice device = CreateVulkanCompactOrIgnore();
        RenderingSystem system = new(device, textureHeapByteCount: 4 * 1024 * 1024, bufferHeapByteCount: 2 * 1024 * 1024);
        RenderContext context = new(system);
        try
        {
            Shader shader = system.Shaders.GetShaderFromSource("vkc_bindless_quad", "vkc_bindless_quad.slang", QuadShaderSource);
            Texture target = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(4, 4, 1),
                Format = Format.Rgba8Unorm,
                Usage = TextureUsage.ColorAttachment | TextureUsage.TransferSource,
            });
            Material material = shader.CreateMaterial();
            material.SetTexture("Albedo", system.TextureWhite);
            material.SetSampler("Sampler", system.Samplers.NearestClamp);
            Vector4 tint = new(1.0f, 0.5f, 0.25f, 1.0f);
            material.SetData("Tint", ref tint);

            GPUHeap readback = device.AllocateGPUHeap(4 * 4 * 4, MemoryType.Readback);
            try
            {
                context.BeginFrame();
                RenderingDesc passDesc = new()
                {
                    Colors = [new ColorAttachment { Target = target, Load = LoadOp.Clear, Store = StoreOp.Store }],
                };
                using (var render = context.BeginRenderPass(passDesc))
                {
                    render.SetViewport(new Viewport { Width = 4, Height = 4, MaxDepth = 1 });
                    render.SetScissor(new Scissor { Width = 4, Height = 4 });
                    render.Draw(material, 3);
                }
                context.Barrier(Stage.ColorOutput, Access.ColorWrite, Stage.Transfer, Access.TransferRead);
                context.CopyTextureToMemory(target.GetNativeTexture(), readback.Range.GPURange);
                context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
                context.SubmitWithCompletion().Wait();

                byte* pixels = readback.Range.Cpu;
                Assert.That(pixels[0], Is.EqualTo(255));
                Assert.That(pixels[1], Is.InRange((byte)127, (byte)128));
                Assert.That(pixels[2], Is.InRange((byte)63, (byte)64));
                Assert.That(pixels[3], Is.EqualTo(255));
            }
            finally
            {
                readback.Destroy();
                target.Dispose();
            }
        }
        finally
        {
            context.Dispose();
            system.Dispose();
            device.Destroy();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct MixedTestRecord
    {
        public float Ax;
        public float Ay;
        public float Az;
        public uint B;
        public float Cx;
        public float Cy;
    }

    private static unsafe bool HasSpirvCapability(ReadOnlySpan<byte> code, uint targetCapability)
    {
        fixed (byte* ptr = code)
        {
            uint* words = (uint*)ptr;
            int wordCount = code.Length / sizeof(uint);
            int index = 5;
            while (index < wordCount)
            {
                uint header = words[index];
                int count = (int)(header >> 16);
                ushort opcode = (ushort)header;
                if (count == 0 || index + count > wordCount || opcode != 17)
                    break;
                if (words[index + 1] == targetCapability)
                    return true;
                index += count;
            }
            return false;
        }
    }

    /// <summary>Verifies Unknown-format storage image read/write across Rgba16Float, Rgba8Unorm, and R32Uint.</summary>
    [Test]
    public void VulkanCompact_StorageImageReadWrite_MultipleFormats()
    {
        const string floatRwShader = """
            import Core;

            [GPURoot]
            struct RwFloatRoot
            {
                GPUTextureId Tex;
                GPUBufferView Out;
                float4 Seed;
            };

            [shader("compute")]
            [numthreads(1, 1, 1)]
            void csMain(uint3 id : SV_DispatchThreadID)
            {
                RwFloatRoot root = gpu_load_root<RwFloatRoot>();
                RWTexture2D<float4> rw = gpu_texture<RWTexture2D<float4>>(root.Tex.index);
                rw[int2(0, 0)] = root.Seed;
                float4 first = rw[int2(0, 0)];
                float4 updated = first * 2.0 + float4(0.0, 0.25, 0.0, 0.0);
                rw[int2(1, 0)] = updated;
                gpu_store(root.Out, 0, first);
                gpu_store(root.Out, 1, rw[int2(1, 0)]);
            }
            """;

        const string uintRwShader = """
            import Core;

            [GPURoot]
            struct RwUintRoot
            {
                GPUTextureId Tex;
                GPUBufferView Out;
                uint Addend;
            };

            [shader("compute")]
            [numthreads(1, 1, 1)]
            void csMain(uint3 id : SV_DispatchThreadID)
            {
                RwUintRoot root = gpu_load_root<RwUintRoot>();
                RWTexture2D<uint> rw = gpu_texture<RWTexture2D<uint>>(root.Tex.index);
                rw[int2(0, 0)] = 40u;
                uint cur = rw[int2(0, 0)] + root.Addend;
                rw[int2(0, 0)] = cur;
                gpu_store(root.Out, 0, rw[int2(0, 0)]);
            }
            """;

        GPUDevice device = CreateVulkanCompactOrIgnore();
        RenderingSystem system = new(device, textureHeapByteCount: 4 * 1024 * 1024, bufferHeapByteCount: 2 * 1024 * 1024);
        RenderContext context = new(system);
        try
        {
            Shader floatShader = system.Shaders.GetShaderFromSource("vkc_rw_float", "vkc_rw_float.slang", floatRwShader);
            Shader uintShader = system.Shaders.GetShaderFromSource("vkc_rw_uint", "vkc_rw_uint.slang", uintRwShader);
            Texture tex16f = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(2, 2, 1),
                Format = Format.Rgba16Float,
                Usage = TextureUsage.Storage,
            });
            Texture tex8 = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(2, 2, 1),
                Format = Format.Rgba8Unorm,
                Usage = TextureUsage.Storage,
            });
            Texture tex32u = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(2, 2, 1),
                Format = Format.R32Uint,
                Usage = TextureUsage.Storage,
            });
            Buffer outFloat = system.CreateBuffer(2 * (ulong)System.Runtime.InteropServices.Marshal.SizeOf<Vector4>());
            Buffer outUint = system.CreateBuffer(sizeof(uint));

            Material mat16f = floatShader.CreateMaterial();
            mat16f.SetStorageTexture("Tex", tex16f);
            mat16f.SetBuffer("Out", outFloat);
            Vector4 seed16f = new(1.0f, 1.5f, 2.0f, 3.0f);
            mat16f.SetData("Seed", ref seed16f);

            Material mat8 = floatShader.CreateMaterial();
            mat8.SetStorageTexture("Tex", tex8);
            mat8.SetBuffer("Out", outFloat);
            Vector4 seed8 = new(1.0f, 0.25f, 0.0f, 1.0f);
            mat8.SetData("Seed", ref seed8);

            Material matUint = uintShader.CreateMaterial();
            matUint.SetStorageTexture("Tex", tex32u);
            matUint.SetBuffer("Out", outUint);
            uint addend = 7u;
            matUint.SetData("Addend", ref addend);

            try
            {
                Span<Vector4> resFloat = stackalloc Vector4[2];
                context.BeginFrame();
                using (var compute = context.BeginCompute())
                    compute.Dispatch(mat16f, new Extent3D(1, 1, 1));
                context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Host, Access.HostRead);
                context.SubmitWithCompletion().Wait();
                outFloat.GetData(resFloat);
                Assert.That(resFloat[0], Is.EqualTo(new Vector4(1.0f, 1.5f, 2.0f, 3.0f)));
                Assert.That(resFloat[1], Is.EqualTo(new Vector4(2.0f, 3.25f, 4.0f, 6.0f)));

                context.BeginFrame();
                using (var compute = context.BeginCompute())
                    compute.Dispatch(mat8, new Extent3D(1, 1, 1));
                context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Host, Access.HostRead);
                context.SubmitWithCompletion().Wait();
                outFloat.GetData(resFloat);
                Assert.That(resFloat[0].X, Is.EqualTo(1.0f).Within(0.01f));
                Assert.That(resFloat[0].Y, Is.EqualTo(0.25f).Within(0.01f));
                Assert.That(resFloat[1].X, Is.EqualTo(1.0f).Within(0.01f));
                Assert.That(resFloat[1].Y, Is.EqualTo(0.75f).Within(0.01f));

                Span<uint> resUint = stackalloc uint[1];
                context.BeginFrame();
                using (var compute = context.BeginCompute())
                    compute.Dispatch(matUint, new Extent3D(1, 1, 1));
                context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Host, Access.HostRead);
                context.SubmitWithCompletion().Wait();
                outUint.GetData(resUint);
                Assert.That(resUint[0], Is.EqualTo(47u));
            }
            finally
            {
                outUint.Dispose();
                outFloat.Dispose();
                tex32u.Dispose();
                tex8.Dispose();
                tex16f.Dispose();
            }
        }
        finally
        {
            context.Dispose();
            system.Dispose();
            device.Destroy();
        }
    }

    /// <summary>Verifies mixed struct indexing and u32 atomics (add, max, cas) through Core buffer operations.</summary>
    [Test]
    public unsafe void VulkanCompact_BufferAtomics_AndStructIndexing()
    {
        const string shaderSource = """
            import Core;

            struct MixedRecord
            {
                float3 a;
                uint b;
                float2 c;
            };

            [GPURoot]
            struct AtomicRoot
            {
                GPUBufferView Input;
                GPUBufferView Output;
                GPUBufferView Atomics;
            };

            [shader("compute")]
            [numthreads(1, 1, 1)]
            void csMain(uint3 id : SV_DispatchThreadID)
            {
                AtomicRoot root = gpu_load_root<AtomicRoot>();
                MixedRecord rec = gpu_load<MixedRecord>(root.Input, id.x);
                rec.a *= float(id.x + 1u);
                rec.b += id.x * 10u;
                rec.c += float2(float(id.x), float(id.x) * 2.0);
                gpu_store(root.Output, id.x, rec);

                gpu_atomic_add_u32(root.Atomics, 1u);
                gpu_atomic_max_u32(gpu_offset_bytes(root.Atomics, 4u), id.x + 10u);
                if (id.x == 0u)
                    gpu_atomic_cas_u32(gpu_offset_bytes(root.Atomics, 8u), 5u, 99u);
            }
            """;

        GPUDevice device = CreateVulkanCompactOrIgnore();
        RenderingSystem system = new(device, textureHeapByteCount: 2 * 1024 * 1024, bufferHeapByteCount: 2 * 1024 * 1024);
        RenderContext context = new(system);
        try
        {
            Shader shader = system.Shaders.GetShaderFromSource("vkc_atomics_struct", "vkc_atomics_struct.slang", shaderSource);
            ulong structStride = (ulong)sizeof(MixedTestRecord);
            Buffer input = system.CreateBuffer(4 * structStride);
            Buffer output = system.CreateBuffer(4 * structStride);
            Buffer atomics = system.CreateBuffer(16);

            MixedTestRecord[] seed = new MixedTestRecord[4];
            for (int i = 0; i < 4; i++)
                seed[i] = new MixedTestRecord { Ax = 1f, Ay = 2f, Az = 3f, B = 100u, Cx = 0.5f, Cy = 1.5f };
            input.SetData<MixedTestRecord>(seed);
            uint[] atomicInit = [0u, 2u, 5u, 0u];
            atomics.SetData<uint>(atomicInit);

            Material material = shader.CreateMaterial();
            material.SetBuffer("Input", input);
            material.SetBuffer("Output", output);
            material.SetBuffer("Atomics", atomics);

            try
            {
                context.BeginFrame();
                using (var compute = context.BeginCompute())
                    compute.Dispatch(material, new Extent3D(4, 1, 1));
                context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Host, Access.HostRead);
                context.SubmitWithCompletion().Wait();

                Span<MixedTestRecord> outRecords = stackalloc MixedTestRecord[4];
                Span<uint> outAtomics = stackalloc uint[4];
                output.GetData(outRecords);
                atomics.GetData(outAtomics);

                Assert.That(outRecords[3].Ax, Is.EqualTo(4f));
                Assert.That(outRecords[3].Ay, Is.EqualTo(8f));
                Assert.That(outRecords[3].Az, Is.EqualTo(12f));
                Assert.That(outRecords[3].B, Is.EqualTo(130u));
                Assert.That(outRecords[3].Cx, Is.EqualTo(3.5f));
                Assert.That(outRecords[3].Cy, Is.EqualTo(7.5f));
                Assert.That(outAtomics[0], Is.EqualTo(4u));
                Assert.That(outAtomics[1], Is.EqualTo(13u));
                Assert.That(outAtomics[2], Is.EqualTo(99u));
            }
            finally
            {
                atomics.Dispose();
                output.Dispose();
                input.Dispose();
            }
        }
        finally
        {
            context.Dispose();
            system.Dispose();
            device.Destroy();
        }
    }

    /// <summary>Verifies D32Float depth testing and 4x MSAA color resolve on VulkanCompact.</summary>
    [Test]
    public void VulkanCompact_MultisampleAndDepthRenderPass()
    {
        const string depthQuadSource = """
            import Core;

            [GPURoot]
            struct DepthQuadRoot
            {
                float4 Color;
                float Depth;
                float3 Pad0;
            };

            struct VsOut
            {
                float4 Pos : SV_Position;
            };

            [shader("vertex")]
            VsOut vsMain(uint vertexId : SV_VertexID)
            {
                DepthQuadRoot root = gpu_load_root<DepthQuadRoot>();
                float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
                VsOut o;
                o.Pos = float4(uv * 2.0 - 1.0, root.Depth, 1.0);
                return o;
            }

            [shader("pixel")]
            float4 psMain(VsOut input) : SV_Target
            {
                DepthQuadRoot root = gpu_load_root<DepthQuadRoot>();
                return root.Color;
            }
            """;

        GPUDevice device = CreateVulkanCompactOrIgnore();
        RenderingSystem system = new(device, textureHeapByteCount: 8 * 1024 * 1024, bufferHeapByteCount: 2 * 1024 * 1024);
        RenderContext context = new(system);
        try
        {
            Shader shader = system.Shaders.GetShaderFromSource("vkc_msaa_depth", "vkc_msaa_depth.slang", depthQuadSource);
            Texture msaaColor = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(4, 4, 1),
                Format = Format.Rgba8Unorm,
                SampleCount = 4,
                Usage = TextureUsage.ColorAttachment,
            });
            Texture resolvedColor = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(4, 4, 1),
                Format = Format.Rgba8Unorm,
                Usage = TextureUsage.ColorAttachment | TextureUsage.TransferSource,
            });
            Texture msaaDepth = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(4, 4, 1),
                Format = Format.D32Float,
                SampleCount = 4,
                Usage = TextureUsage.DepthStencilAttachment,
            });
            Buffer readbackBuffer = system.CreateBuffer(4 * 4 * 4);

            Material nearGreen = shader.CreateMaterial();
            nearGreen.DepthStencilState = new DepthStencilState { DepthTest = true, DepthWrite = true, DepthCompare = CompareOp.Greater };
            Vector4 green = new(0f, 1f, 0f, 1f);
            float greenDepth = 0.8f;
            nearGreen.SetData("Color", ref green);
            nearGreen.SetData("Depth", ref greenDepth);

            Material farRed = shader.CreateMaterial();
            farRed.DepthStencilState = new DepthStencilState { DepthTest = true, DepthWrite = true, DepthCompare = CompareOp.Greater };
            Vector4 red = new(1f, 0f, 0f, 1f);
            float redDepth = 0.3f;
            farRed.SetData("Color", ref red);
            farRed.SetData("Depth", ref redDepth);

            try
            {
                context.BeginFrame();
                RenderingDesc passDesc = new()
                {
                    Colors =
                    [
                        new ColorAttachment
                        {
                            Target = msaaColor,
                            ResolveTarget = resolvedColor,
                            Load = LoadOp.Clear,
                            Store = StoreOp.Discard,
                        },
                    ],
                    Depth = new DepthAttachment
                    {
                        Target = msaaDepth,
                        Load = LoadOp.Clear,
                        Store = StoreOp.Discard,
                        Clear = 0.0f,
                    },
                };
                using (var render = context.BeginRenderPass(passDesc))
                {
                    render.SetViewport(new Viewport { Width = 4, Height = 4, MaxDepth = 1 });
                    render.SetScissor(new Scissor { Width = 4, Height = 4 });
                    render.Draw(nearGreen, 3);
                    render.Draw(farRed, 3);
                }
                context.Barrier(Stage.ColorOutput, Access.ColorWrite, Stage.Transfer, Access.TransferRead);
                context.CopyTextureToBuffer(resolvedColor, readbackBuffer);
                context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
                context.SubmitWithCompletion().Wait();

                Span<byte> px = stackalloc byte[4 * 4 * 4];
                readbackBuffer.GetData(px);
                Assert.That(px[0], Is.EqualTo(0));
                Assert.That(px[1], Is.EqualTo(255));
                Assert.That(px[2], Is.EqualTo(0));
                Assert.That(px[3], Is.EqualTo(255));
            }
            finally
            {
                readbackBuffer.Dispose();
                msaaDepth.Dispose();
                resolvedColor.Dispose();
                msaaColor.Dispose();
            }
        }
        finally
        {
            context.Dispose();
            system.Dispose();
            device.Destroy();
        }
    }

    /// <summary>Verifies Suspending and Resuming render passes preserve contents across passes even under StoreOp.Discard/LoadOp.Discard.</summary>
    [Test]
    public unsafe void VulkanCompact_SuspendResumeRenderPass()
    {
        GPUDevice device = CreateVulkanCompactOrIgnore();
        using ShaderCompiler compiler = new(device);
        CompiledShader compiled = compiler.CompileSource("vkc_suspend_resume", "vkc_suspend_resume.slang", QuadShaderSource);
        GPUPipeline pipeline = device.CreateGraphicsPipeline(new GraphicsPipelineDesc
        {
            Vertex = compiled.GetGpuStage(ShaderStageKind.Vertex),
            Pixel = compiled.GetGpuStage(ShaderStageKind.Pixel),
            ColorTargets = [new ColorTargetDesc { Format = Format.Rgba8Unorm }],
        });
        TextureDesc colorDesc = new()
        {
            Extent = new Extent3D(4, 2, 1),
            Format = Format.Rgba8Unorm,
            Usage = TextureUsage.ColorAttachment | TextureUsage.TransferSource,
        };
        GPUTextureHeap colorHeap = device.CreateTextureHeap(device.GetTextureSizeAlign(colorDesc).Size);
        GPUTexture colorTexture = device.CreateTexture(colorDesc, colorHeap, 0);
        GPURenderView colorView = colorTexture.CreateRenderView(new RenderViewDesc());
        GPUHeap rootHeap = device.CreateGPUHeap(256);
        GPUHeap readback = device.CreateGPUHeap(4 * 2 * 4, MemoryType.Readback);
        GPUTextureDescriptorHeap texHeap = device.CreateTextureDescriptorHeap(16);
        GPUSamplerDescriptorHeap smpHeap = device.CreateSamplerDescriptorHeap(16);
        GPUCommandPool pool = device.CreateCommandPool(0);
        GPUTimelineSemaphore timeline = device.CreateTimelineSemaphore();

        TextureDesc whiteDesc = new() { Extent = new Extent3D(1, 1, 1), Format = Format.Rgba8Unorm, Usage = TextureUsage.Sampled | TextureUsage.TransferDestination };
        GPUTextureHeap whiteHeap = device.CreateTextureHeap(device.GetTextureSizeAlign(whiteDesc).Size);
        GPUTexture whiteTex = device.CreateTexture(whiteDesc, whiteHeap, 0);

        try
        {
            byte* rootBase = rootHeap.Range.Cpu;
            // Offset 128: white texel (255, 255, 255, 255)
            *(uint*)(rootBase + 128) = 0xFFFFFFFFu;
            texHeap.WriteTextureDescriptor(0, whiteTex, TextureDescriptorType.Sampled, new TextureDescriptorDesc());
            smpHeap.WriteSamplerDescriptor(0, new SamplerDesc());

            // Left root at offset 0: Albedo=0, Sampler=0, Tint=(0,1,0,1)
            ((uint*)(rootBase + 0))[0] = 0;
            ((uint*)(rootBase + 0))[1] = 0;
            *(Vector4*)(rootBase + 8) = new Vector4(0f, 1f, 0f, 1f);
            // Right root at offset 64: Albedo=0, Sampler=0, Tint=(1,0,0,1)
            ((uint*)(rootBase + 64))[0] = 0;
            ((uint*)(rootBase + 64))[1] = 0;
            *(Vector4*)(rootBase + 72) = new Vector4(1f, 0f, 0f, 1f);

            GPUCommandBuffer cmd = pool.BeginCommands();
            cmd.InitializeTexture(whiteTex);
            cmd.InitializeTexture(colorTexture);
            cmd.Barrier(Stage.AllCommands, Access.None, Stage.Transfer, Access.TransferWrite);
            cmd.CopyMemoryToTexture(rootHeap.Range.GPURange.Slice(128, 4), whiteTex);
            cmd.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Pixel, Access.ShaderRead);
            cmd.SetTextureDescriptorHeap(texHeap);
            cmd.SetSamplerDescriptorHeap(smpHeap);

            GPURenderingDesc pass1 = new()
            {
                Colors = [new GPUColorAttachment { RenderView = colorView, Load = LoadOp.Clear, Store = StoreOp.Discard }],
            };
            cmd.BeginRenderPass(pass1, RenderingFlags.Suspending);
            cmd.BindPipeline(pipeline);
            cmd.SetViewport(new Viewport { Width = 4, Height = 2, MaxDepth = 1 });
            cmd.SetScissor(new Scissor { X = 0, Y = 0, Width = 2, Height = 2 });
            cmd.Draw(rootHeap.Range.GPURange.Slice(0, 24), 3);
            cmd.EndRenderPass();

            GPURenderingDesc pass2 = new()
            {
                Colors = [new GPUColorAttachment { RenderView = colorView, Load = LoadOp.Discard, Store = StoreOp.Store }],
            };
            cmd.BeginRenderPass(pass2, RenderingFlags.Resuming);
            cmd.BindPipeline(pipeline);
            cmd.SetViewport(new Viewport { Width = 4, Height = 2, MaxDepth = 1 });
            cmd.SetScissor(new Scissor { X = 2, Y = 0, Width = 2, Height = 2 });
            cmd.Draw(rootHeap.Range.GPURange.Slice(64, 24), 3);
            cmd.EndRenderPass();

            cmd.Barrier(Stage.ColorOutput, Access.ColorWrite, Stage.Transfer, Access.TransferRead);
            cmd.CopyTextureToMemory(colorTexture, readback.Range.GPURange);
            cmd.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
            cmd.EndCommands();

            TimelinePoint done = new() { Semaphore = timeline, Value = 1 };
            device.Submit(new SubmitDesc { Commands = new ReadOnlySpan<GPUCommandBuffer>(ref cmd), Completion = done });
            done.Wait();

            byte* px = readback.Range.Cpu;
            string dump = string.Join(" ", Enumerable.Range(0, 8).Select(i => $"({px[i * 4]},{px[i * 4 + 1]},{px[i * 4 + 2]},{px[i * 4 + 3]})"));
            Assert.That(px[0], Is.EqualTo(0), dump);
            Assert.That(px[1], Is.EqualTo(255), dump);
            Assert.That(px[3 * 4 + 0], Is.EqualTo(255), dump);
            Assert.That(px[3 * 4 + 1], Is.EqualTo(0), dump);
        }
        finally
        {
            timeline.Destroy();
            pool.Destroy();
            smpHeap.Destroy();
            texHeap.Destroy();
            readback.Destroy();
            rootHeap.Destroy();
            whiteTex.Destroy();
            whiteHeap.Destroy();
            colorView.Destroy();
            colorTexture.Destroy();
            colorHeap.Destroy();
            pipeline.Destroy();
            device.Destroy();
        }
    }

    /// <summary>Verifies default SpirvCompact compilation without a device preserves the native Int64 path.</summary>
    [Test]
    public void VulkanCompact_DefaultTarget_PreservesNativeInt64Path()
    {
        using ShaderCompiler compiler = new(ShaderTarget.SpirvCompact);
        CompiledShader compiled = compiler.CompileSource("vkc_native_int64_default", "vkc_native_int64_default.slang", ComputeWriteShaderSource);
        ReadOnlySpan<byte> code = compiled.GetGpuStage(ShaderStageKind.Compute).Code;
        Assert.That(HasSpirvCapability(code, 11u), Is.True);
    }

    /// <summary>Verifies swapchain create, acquire, present, resize, and destroy on VulkanCompact.</summary>
    [Test]
    public unsafe void VulkanCompact_Swapchain_CreateAcquirePresentResizeDestroy()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Ignore("This test uses a native Win32 HWND.");

        nint hInstance = GetModuleHandleW(null);
        nint hwnd = CreateWindowExW(0, "STATIC", "AlcoVulkanCompactSwapchainTest", 0x80000000u,
            0, 0, 64, 64, 0, 0, hInstance, 0);
        Assert.That(hwnd, Is.Not.EqualTo(nint.Zero));

        GPUDevice? device = null;
        GPUSwapchain? swapchain = null;
        GPUCommandPool? pool = null;
        GPUTimelineSemaphore? timeline = null;
        try
        {
            try
            {
                device = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.VulkanCompact, Headless = false });
            }
            catch (GPUException ex)
            {
                Assert.Ignore($"VulkanCompact presentation unavailable on this host: {ex.Message}");
                return;
            }

            swapchain = device.CreateSwapchain(new SwapchainDesc
            {
                Surface = SurfaceSource.FromWin32(hwnd, hInstance),
                Extent = new Extent2D(64, 64),
                VSync = true,
            });
            pool = device.CreateCommandPool(0);
            timeline = device.CreateTimelineSemaphore();

            GPUCommandBuffer cmd1 = pool.BeginCommands();
            SwapchainFrame frame1 = cmd1.Acquire(swapchain);
            Assert.That(frame1.RenderView, Is.Not.Null);
            cmd1.BeginRenderPass(new GPURenderingDesc
            {
                Colors = [new GPUColorAttachment { RenderView = frame1.RenderView, Load = LoadOp.Clear, Store = StoreOp.Store, Clear = new Vector4(0f, 1f, 0f, 1f) }],
            });
            cmd1.EndRenderPass();
            cmd1.EndCommands();
            TimelinePoint point1 = new() { Semaphore = timeline, Value = 1 };
            device.SubmitAndPresent(new SubmitDesc { Commands = new ReadOnlySpan<GPUCommandBuffer>(ref cmd1), Completion = point1 }, swapchain);
            point1.Wait();
            pool.Reset();

            Assert.That(SetWindowPos(hwnd, 0, 0, 0, 96, 48, 0x0016u), Is.True);
            Assert.That(swapchain.TryResize(new Extent2D(96, 48), out Error resizeError), Is.True, $"TryResize failed: {resizeError}");
            Assert.That(resizeError, Is.EqualTo(Error.None));

            GPUCommandBuffer cmd2 = pool.BeginCommands();
            SwapchainFrame frame2 = cmd2.Acquire(swapchain);
            Assert.That(frame2.RenderView, Is.Not.Null);
            Assert.That(frame2.Extent, Is.EqualTo(new Extent2D(96, 48)));
            cmd2.BeginRenderPass(new GPURenderingDesc
            {
                Colors = [new GPUColorAttachment { RenderView = frame2.RenderView, Load = LoadOp.Clear, Store = StoreOp.Store, Clear = new Vector4(0f, 0f, 1f, 1f) }],
            });
            cmd2.EndRenderPass();
            cmd2.EndCommands();
            TimelinePoint point2 = new() { Semaphore = timeline, Value = 2 };
            device.SubmitAndPresent(new SubmitDesc { Commands = new ReadOnlySpan<GPUCommandBuffer>(ref cmd2), Completion = point2 }, swapchain);
            point2.Wait();
            device.WaitIdle();
        }
        finally
        {
            device?.WaitIdle();
            swapchain?.Destroy();
            timeline?.Destroy();
            pool?.Destroy();
            device?.Destroy();
            DestroyWindow(hwnd);
        }
    }
}
