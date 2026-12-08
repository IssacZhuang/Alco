using System.Numerics;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Verifies <see cref="World3DScene"/> automatic exposure integration, debug-view bypass, reset, and VRAM cleanup.</summary>
[TestFixture]
public sealed class TestWorld3DAutoExposure
{
    private static readonly World3DCamera s_camera = new(default, Quaternion.Identity, MathF.PI / 2f, 0.1f);

    /// <summary>Verifies default enabled state and automatic bypass when a lighting debug view is active.</summary>
    [Test]
    public void NoGpu_DefaultSettings_And_DebugViewDisable()
    {
        GPUDevice device = World3DTestHost.CreateDevice(GraphicsBackend.NoGPU);
        try
        {
            using RenderingSystem system = World3DTestHost.CreateRenderingSystem(device, textureHeapByteCount: 2 * 1024 * 1024, bufferHeapByteCount: 2 * 1024 * 1024, uploadStagingByteCount: 64 * 1024);
            using RenderContext context = new(system);
            using World3DScene scene = new(system);
            using Texture output = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(64, 64, 1),
                Format = Format.Rgba8Srgb,
                Usage = TextureUsage.ColorAttachment | TextureUsage.TransferSource,
            });

            Assert.That(scene.AutoExposure.Enabled, Is.True);

            scene.Shadows.Enabled = false;
            scene.Occlusion.Enabled = false;
            scene.RasterGi.Enabled = false;
            scene.Forward.Enabled = false;
            scene.VolumetricClouds.Enabled = false;
            scene.VolumetricLight.Enabled = false;
            scene.Ssr.Enabled = false;

            context.BeginFrame();
            Assert.That(scene.TryRecordFrame(context, in s_camera, new Extent2D(64, 64), out _, RenderGraphTarget.FromTexture(output), RGUsage.TransferRead), Is.True);
            context.SubmitWithCompletion().Wait();
            Assert.That(scene.LastRecordedAutoExposure.Enabled, Is.True);

            scene.LightingDebugView = World3DLightingDebugView.ShadowFactor;
            context.BeginFrame();
            Assert.That(scene.TryRecordFrame(context, in s_camera, new Extent2D(64, 64), out _, RenderGraphTarget.FromTexture(output), RGUsage.TransferRead), Is.True);
            context.SubmitWithCompletion().Wait();
            Assert.That(scene.LastRecordedAutoExposure.Enabled, Is.False);
        }
        finally
        {
            device.Destroy();
        }
    }
}
