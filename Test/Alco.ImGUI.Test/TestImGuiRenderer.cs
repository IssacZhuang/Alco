using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Alco.Engine;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.IO;
using Alco.Rendering;

namespace Alco.ImGUI.Test;

/// <summary>
/// End-to-end tests for <see cref="ImGUIRenderer"/> and <see cref="ImGUISystem"/> across NoGPU and GPU backends.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class TestImGuiRenderer
{
    private sealed class OverlayCaptureGame : GameEngine
    {
        private readonly RenderContext _renderContext;
        private int _frames;
        private Task<RenderCaptureResult>? _captureTask;

        public RenderCaptureResult? CaptureResult { get; private set; }

        public OverlayCaptureGame(GameEngineSetting setting) : base(setting)
        {
            _renderContext = new RenderContext(RenderingSystem);
            AddSystem(new ImGUISystem(this));

            if (AssetSystem.TryLoadRaw(BuiltInAssetsPath.Font_Default, out SafeMemoryHandle fontData))
            {
                ImGUIRenderer.Instance!.AddFontForLanguage(fontData.AsSpan(), FontLanguage.Basic);
            }
        }

        protected override void OnUpdate(float delta)
        {
            _frames++;
            if (_frames == 2 && _captureTask == null)
            {
                _captureTask = SwapchainCapture.RequestCaptureAsync();
            }

            if (_captureTask != null && _captureTask.IsCompleted)
            {
                CaptureResult = _captureTask.GetAwaiter().GetResult();
                Stop();
                return;
            }

            if (_frames > 240)
            {
                Stop();
                return;
            }

            if (MainPresenter.HasValidFrame)
            {
                bool begun = false;
                try
                {
                    _renderContext.BeginFrame();
                    begun = true;

                    ColorAttachment color = new()
                    {
                        Target = MainPresenter.CurrentRenderTarget,
                        Load = LoadOp.Clear,
                        Store = StoreOp.Store,
                        Clear = new Vector4(0.0f, 0.0f, 0.0f, 1.0f),
                    };
                    RenderingDesc pass = new() { Colors = [color] };
                    using (_renderContext.BeginRenderPass(pass, [MainPresenter.SurfaceFormat]))
                    {
                    }

                    MainPresenter.EnqueueFrameContext(_renderContext);
                }
                catch
                {
                    if (begun)
                    {
                        _renderContext.DiscardFrame();
                    }
                    throw;
                }
            }

            ImDrawListPtr foreground = ImGui.GetForegroundDrawList();
            foreground.AddRectFilled(
                new Vector2(20.0f, 20.0f),
                new Vector2(108.0f, 76.0f),
                ImGui.GetColorU32(new Vector4(0.0f, 1.0f, 0.0f, 1.0f)));
        }

        public override void Dispose()
        {
            if (IsDisposed)
            {
                return;
            }

            RenderingSystem.WaitIdle();
            _renderContext.Dispose();
            base.Dispose();
        }
    }

    /// <summary>
    /// Verifies NoGPU lifecycle, transient buffer pool growth, font atlas rebuild retirement, and zero leaked GPU resources.
    /// </summary>
    [Test]
    public void NoGpu_Lifecycle_BufferGrowth_And_FontRebuild_ReleaseAllResources()
    {
        GPUDevice device = Gpu.CreateDevice(new DeviceDesc
        {
            Backend = GraphicsBackend.NoGPU,
            PipelineCacheDirectory = TestFramework.TestUtility.GetPipelineCacheDirectory(),
        });
        RenderingSystem system = new(
            device,
            textureHeapByteCount: 8 * 1024 * 1024,
            bufferHeapByteCount: 8 * 1024 * 1024,
            shaderOptions: new ShaderCompilerOptions { CacheDirectory = TestFramework.TestUtility.GetShaderCacheDirectory() });
        using ShaderSystem shaderSystem = system.CreateShaderSystem();
        RenderContext context = new(system, frameDataByteCount: 256 * 1024);
        Material material = CreateImGuiMaterial(shaderSystem);

        Texture? rawSampled = null;
        Texture? offscreen = null;
        Texture? imageTex = null;
        ImGUIRenderer? renderer = null;
        try
        {
            renderer = new ImGUIRenderer(system, material, "NoGpuTest");
            rawSampled = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(16, 16, 1),
                Format = Format.Rgba8Unorm,
                Usage = TextureUsage.Sampled | TextureUsage.TransferDestination,
            });
            offscreen = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(128, 128, 1),
                Format = Format.Rgba8Unorm,
                Usage = TextureUsage.ColorAttachment,
            });
            imageTex = TextureUtility.CreateTexture(system, new byte[8 * 8 * 4], 8, 8);

            // Frame 1: exercise Image/ImageButton overloads (valid + null fallback) and overlay Draw.
            renderer.Begin(128, 128, 1.0f / 60.0f);
            ImGui.SetNextWindowPos(Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(128, 128));
            if (ImGui.Begin("NoGpuPanel", ImGuiWindowFlags.NoSavedSettings))
            {
                ImGui.Text("Hello Alco.ImGUI");
                ImGui.Image(imageTex, new Vector2(16, 16));
                ImGui.Image(rawSampled, new Vector2(16, 16), new Rect(0, 0, 1, 1), new ColorFloat(1f, 1f, 1f, 1f));
                ImGui.Image((Texture?)null, new Vector2(8, 8));
                _ = ImGui.ImageButton("btn1", imageTex, new Vector2(16, 16));
                _ = ImGui.ImageButton("btn2", rawSampled, new Vector2(16, 16));
            }
            ImGui.End();
            renderer.Render();
            Assert.That(renderer.HasDrawData, Is.True);

            context.BeginFrame();
            renderer.Draw(context, offscreen);
            context.Submit();

            // Rebuild font atlas while the previous frame is recorded/pending, then verify safe deferred retirement.
            string defaultFontPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "Default.ttf");
            Assert.That(File.Exists(defaultFontPath), Is.True, $"Missing deployed test font: {defaultFontPath}");
            byte[] fontBytes = File.ReadAllBytes(defaultFontPath);
            renderer.AddFontForLanguage(fontBytes, FontLanguage.Basic);

            // Frame 2: trigger font rebuild and draw >2000 quads (forces vertex/index transient buffer pool growth).
            renderer.Begin(128, 128, 0.0f);
            ImDrawListPtr fg = ImGui.GetForegroundDrawList();
            uint red = ImGui.GetColorU32(new Vector4(1f, 0f, 0f, 1f));
            for (int i = 0; i < 2000; i++)
            {
                float x = (i % 64) * 2.0f;
                float y = (i / 64) * 2.0f;
                fg.AddRectFilled(new Vector2(x, y), new Vector2(x + 2.0f, y + 2.0f), red);
            }
            renderer.Render();

            context.BeginFrame();
            using (RenderContext.RenderScope pass = context.BeginRenderPass(new RenderingDesc
            {
                Colors = [new ColorAttachment { Target = offscreen, Load = LoadOp.Clear, Store = StoreOp.Store }],
            }))
            {
                renderer.Draw(in pass, context, new Extent2D(128, 128));
            }
            context.Submit();
            system.WaitIdle();

            // Frame 3: verify post-Wait font rebuild and secondary language merge.
            renderer.AddFontForLanguage(fontBytes, FontLanguage.Chinese);
            renderer.Begin(128, 128, 1.0f / 60.0f);
            ImGui.SetNextWindowPos(Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(128, 128));
            if (ImGui.Begin("NoGpuPanel", ImGuiWindowFlags.NoSavedSettings))
            {
                ImGui.Text("中文测试");
            }
            ImGui.End();
            renderer.Render();
            Assert.That(renderer.HasDrawData, Is.True);
            context.BeginFrame();
            renderer.Draw(context, offscreen);
            context.Submit();
            system.WaitIdle();
        }
        finally
        {
            renderer?.Dispose();
            if (imageTex != null && !imageTex.IsDisposed)
            {
                imageTex.Dispose();
            }
            if (offscreen != null && !offscreen.IsDisposed)
            {
                offscreen.Dispose();
            }
            if (rawSampled != null && !rawSampled.IsDisposed)
            {
                rawSampled.Dispose();
            }
            context.Dispose();
            shaderSystem.Dispose();
            system.Dispose();
            device.Destroy();
        }
    }

    /// <summary>
    /// Verifies <see cref="ImGUIRenderer.IsInFrame"/> tracks frame state and stays false if <see cref="ImGui.NewFrame"/> fails.
    /// </summary>
    [Test]
    [Platform("Win", Reason = "Throwing from [UnmanagedCallersOnly] across native cimgui aborts the process on Unix.")]
    public unsafe void NoGpu_IsInFrame_ResetsOnFailedNewFrameAndRenderIsSafeNoOp()
    {
        GPUDevice device = Gpu.CreateDevice(new DeviceDesc
        {
            Backend = GraphicsBackend.NoGPU,
            PipelineCacheDirectory = TestFramework.TestUtility.GetPipelineCacheDirectory(),
        });
        RenderingSystem system = new(
            device,
            textureHeapByteCount: 8 * 1024 * 1024,
            bufferHeapByteCount: 8 * 1024 * 1024,
            shaderOptions: new ShaderCompilerOptions { CacheDirectory = TestFramework.TestUtility.GetShaderCacheDirectory() });
        using ShaderSystem shaderSystem = system.CreateShaderSystem();
        Material material = CreateImGuiMaterial(shaderSystem);

        string tempIniPath = Path.Combine(Path.GetTempPath(), $"alco_imgui_test_{Guid.NewGuid():N}.ini");
        IntPtr tempIniUtf8 = Marshal.StringToHGlobalAnsi(tempIniPath);
        ImGUIRenderer? renderer = null;
        try
        {
            renderer = new ImGUIRenderer(system, material, "FrameGuardTest");
            Assert.That(renderer.IsInFrame, Is.False);
            Assert.DoesNotThrow(() => renderer.Render());

            ImGuiIOPtr io = ImGui.GetIO();
            io.NativePtr->IniFilename = (byte*)tempIniUtf8;
            io.IniSavingRate = 0.01f;

            renderer.Begin(128, 128, 1.0f / 60.0f);
            Assert.That(renderer.IsInFrame, Is.True);

            // Build a 256-level DockSpace so the next NewFrame ini-save triggers imgui.cpp:20377.
            const uint dockspaceId = 0x12345678;
            uint nodeId = ImGuiDockBuilder.AddNode(dockspaceId, ImGuiDockNodeFlags.None);
            for (int i = 0; i < 256; i++)
            {
                ImGuiDockBuilder.SplitNode(nodeId, ImGuiDir.Right, 0.4f, out _, out nodeId);
            }
            ImGuiDockBuilder.Finish(dockspaceId);

            renderer.Render();
            Assert.That(renderer.IsInFrame, Is.False);

            Assert.Throws<ImGuiNativeException>(() => renderer.Begin(128, 128, 1.0f));
            Assert.That(renderer.IsInFrame, Is.False);
            Assert.DoesNotThrow(() => renderer.Render());
        }
        finally
        {
            if (ImGui.GetCurrentContext() != IntPtr.Zero)
            {
                ImGui.GetIO().NativePtr->IniFilename = null;
            }
            renderer?.Dispose();
            Marshal.FreeHGlobal(tempIniUtf8);
            if (File.Exists(tempIniPath))
            {
                File.Delete(tempIniPath);
            }
            shaderSystem.Dispose();
            system.Dispose();
            device.Destroy();
        }
    }

    /// <summary>
    /// Verifies offscreen ImGui rendering across GPU backends: vertex colors, bindless Texture sampling, scissor clipping, and alpha blending.
    /// </summary>
    [TestCase(GraphicsBackend.Dx12)]
    [TestCase(GraphicsBackend.VulkanCompact)]
    [TestCase(GraphicsBackend.Vulkan)]
    [Category("AlcoGpu")]
    [Platform("Win")]
    public unsafe void Gpu_OffscreenRender_DrawsRectsImagesClippingAndAlphaBlend(GraphicsBackend backend)
    {
        const uint targetSize = 64;
        GPUDevice? device;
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
            Assert.Ignore($"Backend {backend} is unsupported on this host: {ex.Message}");
            return;
        }

        RenderingSystem? system = null;
        ShaderSystem? shaderSystem = null;
        RenderContext? context = null;
        Texture? target = null;
        Texture? greenTex = null;
        ImGUIRenderer? renderer = null;
        GPUHeap readback = default;
        try
        {
            system = new RenderingSystem(
                device,
                textureHeapByteCount: 8 * 1024 * 1024,
                bufferHeapByteCount: 8 * 1024 * 1024,
                shaderOptions: new ShaderCompilerOptions { CacheDirectory = TestFramework.TestUtility.GetShaderCacheDirectory() });
            shaderSystem = system.CreateShaderSystem();
            context = new RenderContext(system, frameDataByteCount: 256 * 1024);
            Material material = CreateImGuiMaterial(shaderSystem);
            renderer = new ImGUIRenderer(system, material, "GpuOffscreenTest");

            target = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(targetSize, targetSize, 1),
                Format = Format.Rgba8Unorm,
                Usage = TextureUsage.ColorAttachment | TextureUsage.TransferSource,
            });
            readback = device.CreateGPUHeap(targetSize * targetSize * 4, MemoryType.Readback);

            byte[] greenPixels = new byte[4 * 4 * 4];
            for (int i = 0; i < greenPixels.Length; i += 4)
            {
                greenPixels[i + 0] = 0;
                greenPixels[i + 1] = 255;
                greenPixels[i + 2] = 0;
                greenPixels[i + 3] = 255;
            }
            greenTex = TextureUtility.CreateTexture(system, greenPixels, 4, 4, Format.Rgba8Unorm, ImageLoadOption.DefaultUsage);

            renderer.Begin(targetSize, targetSize, 1.0f / 60.0f);
            ImDrawListPtr fg = ImGui.GetForegroundDrawList();

            // 1. Scissor clipping: draw red rect over [0..32, 0..32] clipped to [0..16, 0..32].
            fg.PushClipRect(new Vector2(0, 0), new Vector2(16, 32), false);
            fg.AddRectFilled(new Vector2(0, 0), new Vector2(32, 32), ImGui.GetColorU32(new Vector4(1f, 0f, 0f, 1f)));
            fg.PopClipRect();

            // 2. Bindless Texture sampling via ImGui.GetTextureId (no AddTexture registration).
            fg.AddImage(ImGui.GetTextureId(greenTex), new Vector2(32, 0), new Vector2(64, 32));

            // 3. Alpha blending: opaque green base at [0..32, 32..64] + 50% alpha blue overlay.
            fg.AddRectFilled(new Vector2(0, 32), new Vector2(32, 64), ImGui.GetColorU32(new Vector4(0f, 1f, 0f, 1f)));
            fg.AddRectFilled(new Vector2(0, 32), new Vector2(32, 64), ImGui.GetColorU32(new Vector4(0f, 0f, 1f, 0.5f)));

            // 4. ImGui.Image(Texture, ...) inside a borderless window covering [32..64, 32..64].
            ImGui.SetNextWindowPos(new Vector2(32, 32));
            ImGui.SetNextWindowSize(new Vector2(32, 32));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0.0f);
            ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground |
                ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoInputs |
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
            if (ImGui.Begin("ImageWindow", flags))
            {
                ImGui.Image(greenTex, new Vector2(32, 32));
            }
            ImGui.End();
            ImGui.PopStyleVar(2);

            renderer.Render();

            context.BeginFrame();
            using (context.BeginRenderPass(new RenderingDesc
            {
                Colors = [new ColorAttachment { Target = target, Load = LoadOp.Clear, Store = StoreOp.Store, Clear = new Vector4(0f, 0f, 0f, 1f) }],
            }))
            {
            }
            renderer.Draw(context, target);
            context.Barrier(Stage.ColorOutput, Access.ColorWrite, Stage.Transfer, Access.TransferRead);
            context.CopyTextureToMemory(target.GetNativeTexture(), readback.Range.GPURange);
            context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
            context.Submit();
            system.WaitIdle();

            ReadOnlySpan<byte> pixels = readback.Range.CpuSpan;
            AssertPixel(pixels, targetSize, 8, 16, 255, 0, 0, 255, "unclipped red rectangle");
            AssertPixel(pixels, targetSize, 24, 16, 0, 0, 0, 255, "scissor-clipped region remains black");
            AssertPixel(pixels, targetSize, 48, 16, 0, 255, 0, 255, "bindless green AddImage");
            AssertPixel(pixels, targetSize, 16, 48, 0, 128, 128, 255, "alpha-blended blue over green", tolerance: 3);
            AssertPixel(pixels, targetSize, 48, 48, 0, 255, 0, 255, "ImGui.Image(Texture) inside window");
        }
        finally
        {
            device.WaitIdle();
            context?.DiscardFrame();
            renderer?.Dispose();
            if (greenTex != null && !greenTex.IsDisposed)
            {
                greenTex.Dispose();
            }
            if (target != null && !target.IsDisposed)
            {
                target.Dispose();
            }
            readback.Destroy();
            context?.Dispose();
            shaderSystem?.Dispose();
            system?.Dispose();
            device.Destroy();
        }
    }

    /// <summary>
    /// Verifies that <see cref="ImGUISystem"/> composites on top of the main view before <see cref="SwapchainCaptureSystem"/>.
    /// </summary>
    [TestCase(GraphicsBackend.Dx12)]
    [TestCase(GraphicsBackend.VulkanCompact)]
    [TestCase(GraphicsBackend.Vulkan)]
    [Category("AlcoGpu")]
    [Platform("Win")]
    [Apartment(ApartmentState.STA)]
    public unsafe void Gpu_GameEngine_ImGUISystem_SwapchainCapture_CompositesOnTop(GraphicsBackend backend)
    {
        const uint width = 128;
        const uint height = 96;
        GameEngineSetting setting = new()
        {
            StopWhenError = true,
            View = new ViewSetting((int)width, (int)height, "ImGUISystem Capture Test"),
            Graphics = GraphicsSetting.Default with { Backend = backend },
        };

        RenderCaptureResult? result;
        try
        {
            using OverlayCaptureGame game = new(setting);
            game.Run();
            result = game.CaptureResult;
        }
        catch (GPUException ex) when (ex.Error == Error.Unsupported)
        {
            Assert.Ignore($"Backend {backend} is unsupported on this host: {ex.Message}");
            return;
        }

        Assert.That(result, Is.Not.Null, "Swapchain capture did not complete within 240 frames.");
        Assert.That(result!.Success, Is.True, result.Error);
        Assert.That(result.Width, Is.EqualTo((int)width));
        Assert.That(result.Height, Is.EqualTo((int)height));
        Assert.That(result.PngBytes, Is.Not.Null.And.Not.Empty);

        fixed (byte* png = result.PngBytes!)
        {
            byte* decoded = ImageDecodeUtility.DecodePng(new ReadOnlySpan<byte>(png, result.PngBytes!.Length), out int w, out int h);
            try
            {
                Assert.That(w, Is.EqualTo((int)width));
                Assert.That(h, Is.EqualTo((int)height));

                ReadOnlySpan<byte> pixels = new(decoded, w * h * 4);
                AssertPixel(pixels, (uint)w, 64, 48, 0, 255, 0, 255, "ImGui green overlay center pixel");
                AssertPixel(pixels, (uint)w, 4, 4, 0, 0, 0, 255, "cleared black background outside overlay");
            }
            finally
            {
                NativeMemory.Free(decoded);
            }
        }
    }

    private static Material CreateImGuiMaterial(ShaderSystem shaderSystem)
    {
        Shader shader = ImGUIResourceHelper.GetImGUIShader(shaderSystem);
        Material material = shader.CreateMaterial("ImGuiTestMaterial");
        material.Blend = new BlendState
        {
            Enabled = true,
            Color = new BlendComponentState
            {
                Source = BlendFactor.SourceAlpha,
                Destination = BlendFactor.OneMinusSourceAlpha,
            },
            Alpha = new BlendComponentState
            {
                Source = BlendFactor.One,
                Destination = BlendFactor.OneMinusSourceAlpha,
            },
        };
        material.Rasterization = new RasterizationState { Cull = CullMode.None };
        material.DepthStencilState = default;
        return material;
    }

    private static void AssertPixel(ReadOnlySpan<byte> rgba, uint stridePixels, uint x, uint y,
        byte r, byte g, byte b, byte a, string label, int tolerance = 2)
    {
        int offset = (int)((y * stridePixels + x) * 4);
        Assert.That(rgba[offset + 0], Is.InRange((byte)Math.Max(0, r - tolerance), (byte)Math.Min(255, r + tolerance)), $"{label} (R)");
        Assert.That(rgba[offset + 1], Is.InRange((byte)Math.Max(0, g - tolerance), (byte)Math.Min(255, g + tolerance)), $"{label} (G)");
        Assert.That(rgba[offset + 2], Is.InRange((byte)Math.Max(0, b - tolerance), (byte)Math.Min(255, b + tolerance)), $"{label} (B)");
        Assert.That(rgba[offset + 3], Is.EqualTo(a), $"{label} (A)");
    }
}
