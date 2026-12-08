using System.Numerics;
using System.Threading;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;
using SDL3;
using TestFramework;

using static SDL3.SDL3;

namespace Alco.Engine.Test;

/// <summary>
/// Verifies that actual SDL window closure releases its engine-owned swapchain and keeps the device usable.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("AlcoGpu")]
[Platform("Win")]
[Apartment(ApartmentState.STA)]
public sealed class TestSdl3WindowLifecycle
{
    /// <summary>
    /// Closes an unpresented window, then exercises presentation and reconfiguration on the same device.
    /// </summary>
    /// <param name="backend">The graphics backend used for the real SDL surfaces.</param>
    [TestCase(GraphicsBackend.Auto)]
    [TestCase(GraphicsBackend.Dx12)]
    [TestCase(GraphicsBackend.VulkanCompact)]
    [TestCase(GraphicsBackend.Vulkan)]
    public void CloseUnpresentedWindowReleasesOwnedResourcesAndKeepsDeviceUsable(GraphicsBackend backend)
    {
        List<string> errors = [];

        SDL_SetMainReady();
        GPUDevice? device = null;
        RenderingSystem? rendering = null;
        Sdl3Platform? platform = null;
        try
        {
            Assert.That((bool)SDL_Init(SDL_InitFlags.Video), Is.True, SDL_GetError());
            try
            {
                device = Gpu.CreateDevice(new DeviceDesc
                {
                    Backend = backend,
                    Headless = false,
                    PipelineCacheDirectory = TestUtility.GetPipelineCacheDirectory(),
                });
            }
            catch (GPUException ex) when (ex.Error == Error.Unsupported)
            {
                Assert.Ignore($"Backend {backend} is unsupported on this host: {ex.Message}");
                return;
            }
            Gpu.SetErrorCallback((message, _) => errors.Add(message));
            rendering = new RenderingSystem(
                device,
                textureHeapByteCount: 4 * 1024 * 1024,
                bufferHeapByteCount: 1 * 1024 * 1024,
                shaderOptions: new ShaderCompilerOptions { CacheDirectory = TestUtility.GetShaderCacheDirectory() });
            platform = new Sdl3Platform();

            var first = (Sdl3Window)platform.CreateView(device, new ViewSetting(128, 96, "SDL close regression") { VSync = true });
            Assert.That(first.Swapchain!.Format, Is.EqualTo(Format.Bgra8Unorm));
            SDL_WindowID firstId = SDL_GetWindowID(first.NativeWindow);
            RenderContext firstContext = new(rendering);
            try
            {
                firstContext.BeginFrame();
                SwapchainFrame firstFrame = firstContext.Acquire(first.Swapchain!);
                Assert.That(firstFrame.RenderView, Is.Not.Null);
                firstContext.DiscardFrame();
            }
            finally
            {
                firstContext.Dispose();
            }

            platform.CloseView(first);

            Assert.That(first.IsDisposed, Is.True);
            Assert.That(SDL_GetWindowFromID(firstId).IsNull, Is.True);
            Assert.DoesNotThrow(first.Dispose);

            var second = (Sdl3Window)platform.CreateView(device, new ViewSetting(128, 96, "SDL replacement regression") { VSync = true });
            SDL_WindowID secondId = SDL_GetWindowID(second.NativeWindow);
            GPUSwapchain swapchain = second.Swapchain!;
            Assert.That(swapchain.Format, Is.EqualTo(Format.Bgra8Unorm));
            Assert.That(swapchain.VSync, Is.True);
            Extent2D initialExtent = swapchain.DrawableExtent;
            GPUHeap readback = device.AllocateGPUHeap(512, MemoryType.Readback);
            try
            {
                using RenderContext context = new(rendering);
                bool timestamps = device.Caps.TimestampPeriodNs > 0;
                RenderFrames(context, swapchain, readback, new Vector4(1, 0, 0, 1), timestamps);

                if (swapchain.TrySetVSync(false, out Error error))
                {
                    Assert.That(swapchain.VSync, Is.False);
                    RenderFrames(context, swapchain, readback, new Vector4(0, 1, 0, 1), timestamps);
                }
                else
                {
                    Assert.That(error, Is.EqualTo(Error.Unsupported));
                    Assert.That(swapchain.VSync, Is.True);
                }

                Assert.That(swapchain.TryResize(default, out error), Is.True, error.ToString());
                Assert.That(swapchain.DrawableExtent, Is.EqualTo(default(Extent2D)));
                context.BeginFrame();
                Assert.That(context.Acquire(swapchain).RenderView, Is.Null);
                context.DiscardFrame();

                second.Size = new uint2(160, 112);
                Assert.That((bool)SDL_SyncWindow(second.NativeWindow), Is.True, SDL_GetError());
                Assert.That((bool)SDL_GetWindowSizeInPixels(second.NativeWindow, out int width, out int height), Is.True, SDL_GetError());
                Extent2D resized = new((uint)width, (uint)height);
                Assert.That(resized, Is.Not.EqualTo(initialExtent));
                Assert.That(swapchain.TryResize(resized, out error), Is.True, error.ToString());
                Assert.That(swapchain.DrawableExtent, Is.EqualTo(resized));
                Assert.That(swapchain.TrySetVSync(true, out error), Is.True, error.ToString());
                Assert.That(swapchain.VSync, Is.True);
                RenderFrames(context, swapchain, readback, new Vector4(0, 0, 1, 1), timestamps);

                platform.CloseView(second);
                Assert.That(SDL_GetWindowFromID(secondId).IsNull, Is.True);
            }
            finally
            {
                readback.Destroy();
            }

            Assert.That(errors, Is.Empty);
        }
        finally
        {
            device?.WaitIdle();
            platform?.Dispose();
            rendering?.Dispose();
            device?.Destroy();
            Gpu.SetErrorCallback(null);
            SDL_Quit();
        }
    }

    private static unsafe void RenderFrames(RenderContext context, GPUSwapchain swapchain, GPUHeap readback, Vector4 clear, bool timestamps)
    {
        const int frameCount = 6;
        Span<ulong> ticks = stackalloc ulong[frameCount];
        ticks.Clear();
        Extent2D extent = swapchain.DrawableExtent;
        try
        {
            for (int i = 0; i < frameCount; ++i)
            {
                SDL_PumpEvents();
                context.BeginFrame();
                SwapchainFrame frame = context.Acquire(swapchain);
                Assert.That(frame.RenderView, Is.Not.Null);
                Assert.That(frame.Extent, Is.EqualTo(extent));
                ColorAttachment color = new()
                {
                    Target = LowLevelGraphicsExtensions.FromRenderView(frame.RenderView!, frame.Extent),
                    Load = LoadOp.Clear,
                    Store = StoreOp.Store,
                    Clear = clear,
                };
                RenderingDesc pass = new() { Colors = [color] };
                using (context.BeginRenderPass(pass, [swapchain.Format]))
                {
                }

                if (i == frameCount - 1)
                {
                    context.Barrier(Stage.ColorOutput, Access.ColorWrite, Stage.Transfer, Access.TransferRead);
                    context.CopyTextureToMemory(frame.Texture!, readback.Range.GPURange, new TextureCopyDesc
                    {
                        Offset = new Extent3D(extent.X - 1, extent.Y - 1, 0),
                        Extent = new Extent3D(1, 1, 1),
                    });
                    context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
                }

                if (timestamps)
                    context.WriteTimestamp(ticks.Slice(i, 1));
                GPUCommandBuffer commands = context.CommandsBetweenScopes;
                context.SubmitAndPresent(swapchain);
                if (swapchain is D3D12Swapchain dxgi)
                    Assert.That(((D3D12CommandBuffer)commands).RetirementValue, Is.LessThan(dxgi.LastFrameValue));
            }
        }
        finally
        {
            context.Wait();
        }

        if (timestamps)
        {
            for (int i = 0; i < frameCount; ++i)
                Assert.That(ticks[i], Is.GreaterThan(0UL), $"Frame {i} timestamp was not collected.");
        }
        byte[] expected = [(byte)(clear.Z * 255), (byte)(clear.Y * 255), (byte)(clear.X * 255), (byte)(clear.W * 255)];
        Assert.That(new ReadOnlySpan<byte>(readback.Range.Cpu, expected.Length).ToArray(), Is.EqualTo(expected));
    }
}
