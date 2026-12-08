using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;
using TestFramework;

namespace Alco.World3D.Test;

internal static class World3DTestHost
{
    public static ShaderCompilerOptions CreateShaderOptions(
        IReadOnlyList<string>? searchPaths = null,
        ShaderFileResolver? fileResolver = null,
        ShaderPathExists? pathExists = null) =>
        searchPaths != null
            ? new ShaderCompilerOptions
            {
                SearchPaths = searchPaths,
                FileResolver = fileResolver,
                PathExists = pathExists,
                CacheDirectory = TestUtility.GetShaderCacheDirectory(),
            }
            : new ShaderCompilerOptions
            {
                FileResolver = fileResolver,
                PathExists = pathExists,
                CacheDirectory = TestUtility.GetShaderCacheDirectory(),
            };

    public static GPUDevice CreateDevice(GraphicsBackend backend, bool ignoreUnsupported = true)
    {
        if (ignoreUnsupported && backend == GraphicsBackend.Metal && !OperatingSystem.IsMacOS())
            Assert.Ignore("Metal backend requires macOS.");

        try
        {
            return Gpu.CreateDevice(new DeviceDesc
            {
                Backend = backend,
                Headless = true,
                PipelineCacheDirectory = TestUtility.GetPipelineCacheDirectory(),
            });
        }
        catch (GPUException ex) when (ignoreUnsupported && ex.Error == Error.Unsupported && backend != GraphicsBackend.NoGPU)
        {
            Assert.Ignore($"{backend} is unsupported on this host: {ex.Message}");
            throw;
        }
    }

    public static RenderingSystem CreateRenderingSystem(
        GPUDevice device,
        ulong textureHeapByteCount,
        ulong bufferHeapByteCount,
        ulong uploadStagingByteCount,
        ShaderCompilerOptions? shaderOptions = null) => new(
            device,
            textureHeapByteCount: textureHeapByteCount,
            bufferHeapByteCount: bufferHeapByteCount,
            uploadStagingByteCount: uploadStagingByteCount,
            shaderOptions: shaderOptions ?? CreateShaderOptions());

    public static TracerHarness CreateRayQueryHarnessOrIgnore(
        GraphicsBackend backend,
        World3DLightingPipelineKind pipelineKind = World3DLightingPipelineKind.Tracer)
    {
        GPUDevice device = CreateDevice(backend);
        RenderingSystem? system = null;
        RenderContext? context = null;
        World3DScene? scene = null;
        try
        {
            system = CreateRenderingSystem(device,
                textureHeapByteCount: 128ul * 1024 * 1024,
                bufferHeapByteCount: 64ul * 1024 * 1024,
                uploadStagingByteCount: 2 * 1024 * 1024);
            GraphicsBackend actualBackend = system.ActiveBackend;
            if (actualBackend != backend)
            {
                system.Dispose();
                device.Destroy();
                Assert.Ignore($"{backend} unavailable; fell back to {actualBackend}.");
            }
            if (!system.Caps.InlineRayQuery)
            {
                system.Dispose();
                device.Destroy();
                Assert.Ignore($"{backend} does not support Caps.InlineRayQuery.");
            }
            context = new RenderContext(system, frameDataByteCount: 2 * 1024 * 1024);
            scene = new World3DScene(system, pipelineKind);
            return new TracerHarness(device, system, context, scene);
        }
        catch
        {
            scene?.Dispose();
            context?.Dispose();
            system?.Dispose();
            device.Destroy();
            throw;
        }
    }
}

internal sealed class TracerHarness(GPUDevice device, RenderingSystem system, RenderContext context, World3DScene scene) : IDisposable
{
    private readonly GPUDevice _device = device;

    public RenderingSystem System { get; } = system;
    public RenderContext Context { get; } = context;
    public World3DScene Scene { get; } = scene;

    public Texture CreateOutput(int width, int height) => System.CreateTexture(new TextureDesc
    {
        Extent = new Extent3D((uint)width, (uint)height, 1),
        Format = Format.Rgba8Srgb,
        Usage = TextureUsage.ColorAttachment | TextureUsage.TransferSource,
    });

    public World3DView SubmitFrame(Texture output, World3DCamera camera)
    {
        Context.BeginFrame();
        RenderGraphTarget target = RenderGraphTarget.FromTexture(output);
        Assert.That(Scene.TryRecordFrame(Context, camera, new Extent2D(output.Extent.X, output.Extent.Y),
            out World3DView view, target, RGUsage.TransferRead, renderWorld: true, deltaTime: 1f / 30f), Is.True);
        Context.SubmitWithCompletion().Wait();
        return view;
    }

    public void Dispose()
    {
        Context.DiscardFrame();
        Scene.Dispose();
        Context.Dispose();
        System.Dispose();
        _device.Destroy();
    }
}
