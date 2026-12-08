using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;
using TestFramework;

namespace Alco.Rendering.Test;

internal sealed class RenderingTestHost : IDisposable
{
    public GPUDevice Device { get; }
    public RenderingSystem RenderingSystem { get; }

    public RenderingTestHost(GraphicsBackend backend = GraphicsBackend.NoGPU, ulong textureHeapByteCount = 16 * 1024 * 1024)
    {
        try
        {
            Device = Gpu.CreateDevice(new DeviceDesc
            {
                Backend = backend,
                Headless = true,
                PipelineCacheDirectory = TestUtility.GetPipelineCacheDirectory(),
            });
        }
        catch (GPUException ex) when (ex.Error == Error.Unsupported)
        {
            Assert.Ignore($"Backend {backend} is unsupported on this host: {ex.Message}");
            throw;
        }
        RenderingSystem = new RenderingSystem(
            Device,
            textureHeapByteCount: textureHeapByteCount,
            shaderOptions: Utility.CreateShaderOptions());
    }

    public void Dispose()
    {
        Device.WaitIdle();
        RenderingSystem.Dispose();
        Device.Destroy();
    }
}

internal static class Utility
{
    internal static RenderingTestHost CreateRenderingSystem(
        GraphicsBackend backend = GraphicsBackend.NoGPU,
        ulong textureHeapByteCount = 16 * 1024 * 1024)
    {
        return new RenderingTestHost(backend, textureHeapByteCount);
    }

    internal static ShaderCompilerOptions CreateShaderOptions(ShaderFileResolver? fileResolver = null) => new()
    {
        FileResolver = fileResolver,
        CacheDirectory = TestUtility.GetShaderCacheDirectory(),
    };
}
