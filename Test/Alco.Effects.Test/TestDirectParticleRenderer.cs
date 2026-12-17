using System.Numerics;
using Alco.Graphics;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.Effects.Test;

/// <summary>
/// Unit tests verifying <see cref="DirectParticleRenderer2D"/>, <see cref="DirectParticleRenderer3D"/>,
/// and their RenderGraph nodes on <see cref="GraphicsBackend.NoGPU"/>.
/// </summary>
public sealed class TestDirectParticleRenderer
{
    private sealed class RecordingModule(string parameterName, float value) : IParticleMaterialModule
    {
        public int Calls { get; private set; }

        public void ConfigureMaterial(Material material)
        {
            Calls++;
            float v = value;
            if (material.Root.Find(parameterName) != null)
            {
                material.SetData(parameterName, ref v);
            }
        }
    }

    /// <summary>Tests style capacity limits, default depth states, depth-write tracking, and style reset for 2D and 3D.</summary>
    [Test]
    public void StyleLifecycleAndDepthDefaultsMatchDimensionConventions()
    {
        var default2D = new DirectParticleStyleDesc2D();
        var default3D = new DirectParticleStyleDesc3D();
        Assert.Multiple(() =>
        {
            Assert.That(default2D.Blend, Is.EqualTo(BlendState.PremultipliedAlpha));
            Assert.That(default2D.Depth, Is.EqualTo(DepthStencilState.Read));
            Assert.That(default3D.Blend, Is.EqualTo(BlendState.PremultipliedAlpha));
            Assert.That(default3D.Depth, Is.EqualTo(DepthStencilState.ReadReverseZ));
        });

        using var host = new EffectsTestHost(GraphicsBackend.NoGPU);
        using var r2D = new DirectParticleRenderer2D(host.RenderingSystem, host.Shaders, particleCapacity: 16, styleCapacity: 2);
        using var r3D = new DirectParticleRenderer3D(host.RenderingSystem, host.Shaders, particleCapacity: 16, styleCapacity: 2);

        Assert.That(r2D.TryRegisterStyle(default2D, out uint s2D0), Is.True);
        Assert.That(r2D.HasDepthWritingStyles, Is.False);
        Assert.That(r2D.TryRegisterStyle(new DirectParticleStyleDesc2D { Depth = DepthStencilState.Write }, out uint s2D1), Is.True);
        Assert.That(r2D.HasDepthWritingStyles, Is.True);
        Assert.That(r2D.TryRegisterStyle(default2D, out _), Is.False);
        Assert.That(s2D0, Is.EqualTo(0u));
        Assert.That(s2D1, Is.EqualTo(1u));

        Assert.That(r3D.TryRegisterStyle(default3D, out uint s3D0), Is.True);
        Assert.That(r3D.HasDepthWritingStyles, Is.False);
        Assert.That(r3D.TryRegisterStyle(new DirectParticleStyleDesc3D { Depth = DepthStencilState.WriteReverseZ }, out uint s3D1), Is.True);
        Assert.That(r3D.HasDepthWritingStyles, Is.True);
        Assert.That(r3D.TryRegisterStyle(default3D, out _), Is.False);
        Assert.That(s3D0, Is.EqualTo(0u));
        Assert.That(s3D1, Is.EqualTo(1u));

        r2D.SetStyleCustomData(s2D0, 3.5f);
        r3D.SetStyleCustomData(s3D0, 3.5f);

        r2D.ResetStyles();
        r3D.ResetStyles();
        Assert.Multiple(() =>
        {
            Assert.That(r2D.HasDepthWritingStyles, Is.False);
            Assert.That(r3D.HasDepthWritingStyles, Is.False);
            Assert.That(r2D.TryRegisterStyle(default2D, out uint s2DAfter), Is.True);
            Assert.That(s2DAfter, Is.EqualTo(0u));
            Assert.That(r3D.TryRegisterStyle(default3D, out uint s3DAfter), Is.True);
            Assert.That(s3DAfter, Is.EqualTo(0u));
        });
    }

    /// <summary>Tests stable particle slot allocation, exhaustion, and recycling for both 2D and 3D renderers.</summary>
    [Test]
    public void ParticleSlotPoolAllocatesExhaustsAndRecycles()
    {
        using var host = new EffectsTestHost(GraphicsBackend.NoGPU);
        using var r2D = new DirectParticleRenderer2D(host.RenderingSystem, host.Shaders, particleCapacity: 2, styleCapacity: 2);
        using var r3D = new DirectParticleRenderer3D(host.RenderingSystem, host.Shaders, particleCapacity: 2, styleCapacity: 2);

        Assert.That(r2D.TryAllocateParticleSlot(out uint a2), Is.True);
        Assert.That(r2D.TryAllocateParticleSlot(out uint b2), Is.True);
        Assert.That(a2, Is.Not.EqualTo(b2));
        Assert.That(r2D.TryAllocateParticleSlot(out _), Is.False);
        r2D.FreeParticleSlot(a2);
        Assert.That(r2D.TryAllocateParticleSlot(out uint c2), Is.True);
        Assert.That(c2, Is.EqualTo(a2));

        Assert.That(r3D.TryAllocateParticleSlot(out uint a3), Is.True);
        Assert.That(r3D.TryAllocateParticleSlot(out uint b3), Is.True);
        Assert.That(a3, Is.Not.EqualTo(b3));
        Assert.That(r3D.TryAllocateParticleSlot(out _), Is.False);
        r3D.FreeParticleSlot(b3);
        Assert.That(r3D.TryAllocateParticleSlot(out uint c3), Is.True);
        Assert.That(c3, Is.EqualTo(b3));
    }

    /// <summary>Tests bindless cross-texture batching and separation by blend or depth state in 2D and 3D.</summary>
    [Test]
    public void BindlessStylesCoalesceAndSplitBatchesConsistently2DAnd3D()
    {
        using var host = new EffectsTestHost(GraphicsBackend.NoGPU);
        using Image red = host.CreateSolidImage(255, 0, 0, 255);
        using Image green = host.CreateSolidImage(0, 255, 0, 255);
        using var r2D = new DirectParticleRenderer2D(host.RenderingSystem, host.Shaders, particleCapacity: 16, styleCapacity: 8);
        using var r3D = new DirectParticleRenderer3D(host.RenderingSystem, host.Shaders, particleCapacity: 16, styleCapacity: 8);

        Assert.That(r2D.TryRegisterStyle(new DirectParticleStyleDesc2D { SpriteTexture = red.Texture }, out uint s2Red), Is.True);
        Assert.That(r2D.TryRegisterStyle(new DirectParticleStyleDesc2D { SpriteTexture = green.Texture }, out uint s2Green), Is.True);
        Assert.That(r2D.TryRegisterStyle(new DirectParticleStyleDesc2D { SpriteTexture = green.Texture, Blend = BlendState.Additive }, out uint s2Add), Is.True);

        Assert.That(r3D.TryRegisterStyle(new DirectParticleStyleDesc3D { SpriteTexture = red.Texture }, out uint s3Red), Is.True);
        Assert.That(r3D.TryRegisterStyle(new DirectParticleStyleDesc3D { SpriteTexture = green.Texture }, out uint s3Green), Is.True);
        Assert.That(r3D.TryRegisterStyle(new DirectParticleStyleDesc3D { SpriteTexture = green.Texture, Blend = BlendState.Additive }, out uint s3Add), Is.True);

        var p2 = new GpuParticle2D { Position = Vector2.Zero, Scale = Vector2.One, StartScale = Vector2.One, Color = ColorFloat.White, StartColor = ColorFloat.White, Lifetime = 1f, Duration = 1f };
        var p3 = new GpuParticle3D { Position = Vector3.Zero, Size = 1f, StartSize = 1f, Color = ColorFloat.White, StartColor = ColorFloat.White, Lifetime = 1f, Duration = 1f };

        var context = new RenderContext(host.RenderingSystem);
        try
        {
            r2D.BeginFrame();
            r2D.SubmitParticle(s2Red, 0, in p2);
            r2D.SubmitParticle(s2Green, 1, in p2);
            r3D.BeginFrame();
            r3D.SubmitParticle(s3Red, 0, in p3);
            r3D.SubmitParticle(s3Green, 1, in p3);

            context.BeginFrame();
            r2D.Upload(context);
            r3D.Upload(context);
            context.DiscardFrame();

            Assert.Multiple(() =>
            {
                Assert.That(r2D.SubmittedInstanceCount, Is.EqualTo(2));
                Assert.That(r2D.DrawBatchCount, Is.EqualTo(1));
                Assert.That(r3D.SubmittedInstanceCount, Is.EqualTo(2));
                Assert.That(r3D.DrawBatchCount, Is.EqualTo(1));
            });

            r2D.BeginFrame();
            r2D.SubmitParticle(s2Red, 0, in p2);
            r2D.SubmitParticle(s2Add, 1, in p2);
            r3D.BeginFrame();
            r3D.SubmitParticle(s3Red, 0, in p3);
            r3D.SubmitParticle(s3Add, 1, in p3);

            context.BeginFrame();
            r2D.Upload(context);
            r3D.Upload(context);
            context.DiscardFrame();

            Assert.Multiple(() =>
            {
                Assert.That(r2D.DrawBatchCount, Is.EqualTo(2));
                Assert.That(r3D.DrawBatchCount, Is.EqualTo(2));
            });
        }
        finally
        {
            context.Dispose();
        }
    }

    /// <summary>Tests material module registration, refresh, and unregistration for both 2D and 3D direct renderers.</summary>
    [Test]
    public void MaterialModulesConfigureExistingAndFutureStyles2DAnd3D()
    {
        using var host = new EffectsTestHost(GraphicsBackend.NoGPU);
        using var r2D = new DirectParticleRenderer2D(host.RenderingSystem, host.Shaders, particleCapacity: 16, styleCapacity: 8);
        using var r3D = new DirectParticleRenderer3D(host.RenderingSystem, host.Shaders, particleCapacity: 16, styleCapacity: 8);

        var mat = new MaterialAsset
        {
            Name = "direct-dissolve",
            Surface = ShaderModule.FromExternal("TestParticleSurface"),
            Parameters = new Dictionary<string, ShaderValue>
            {
                ["edgeWidth"] = 0.2f,
                ["noiseScale"] = 1.5f,
                ["edgeColor"] = new Vector3(1f, 0.4f, 0f),
            },
        };

        Assert.That(r2D.TryRegisterStyle(new DirectParticleStyleDesc2D { Material = mat }, out _), Is.True);
        Assert.That(r3D.TryRegisterStyle(new DirectParticleStyleDesc3D { Material = mat }, out _), Is.True);

        var mod2D = new RecordingModule("Material.edgeWidth", 0.5f);
        var mod3D = new RecordingModule("Material.edgeWidth", 0.5f);

        IDisposable handle2D = r2D.AddMaterialModule(mod2D);
        IDisposable handle3D = r3D.AddMaterialModule(mod3D);
        Assert.That(mod2D.Calls, Is.EqualTo(1));
        Assert.That(mod3D.Calls, Is.EqualTo(1));

        r2D.RefreshMaterialModules();
        r3D.RefreshMaterialModules();
        Assert.That(mod2D.Calls, Is.EqualTo(2));
        Assert.That(mod3D.Calls, Is.EqualTo(2));

        handle2D.Dispose();
        handle3D.Dispose();
        Assert.That(r2D.TryRegisterStyle(new DirectParticleStyleDesc2D { Material = mat, Blend = BlendState.Additive }, out _), Is.True);
        Assert.That(r3D.TryRegisterStyle(new DirectParticleStyleDesc3D { Material = mat, Blend = BlendState.Additive }, out _), Is.True);
        Assert.That(mod2D.Calls, Is.EqualTo(2));
        Assert.That(mod3D.Calls, Is.EqualTo(2));
    }

    /// <summary>Tests 2D and 3D direct particle RenderGraph nodes execute headless and allocate zero bytes in steady state.</summary>
    [Test]
    public void RenderGraphDirectNodesExecuteAndAllocateZeroSteadyState()
    {
        using var host = new EffectsTestHost(GraphicsBackend.NoGPU);
        using var r2D = new DirectParticleRenderer2D(host.RenderingSystem, host.Shaders, particleCapacity: 32, styleCapacity: 4);
        using var r3D = new DirectParticleRenderer3D(host.RenderingSystem, host.Shaders, particleCapacity: 32, styleCapacity: 4);

        Assert.That(r2D.TryRegisterStyle(new DirectParticleStyleDesc2D { Depth = DepthStencilState.Write }, out uint s2D), Is.True);
        Assert.That(r3D.TryRegisterStyle(new DirectParticleStyleDesc3D { Depth = DepthStencilState.WriteReverseZ }, out uint s3D), Is.True);

        var cam2D = new Camera2D { Size = new Vector2(10f, 10f), Near = -10f, Far = 10f };
        var cam3D = new CameraPerspective { FieldOfView = MathF.PI / 2f, AspectRatio = 1f, Near = 0.1f, Far = 100f };
        Texture color = host.CreateColorTarget(64, 64);
        Texture depth = host.CreateDepthTarget(64, 64);
        var context = new RenderContext(host.RenderingSystem);
        var graph = new RenderGraph(host.RenderingSystem, new Extent2D(64, 64), "direct_effects_test_rg");
        try
        {
            graph.Use(new RGNode_DirectParticleRender2D(r2D, cam2D, colorLoadOp: LoadOp.Clear, depthTextureProvider: () => depth));
            graph.Use(new RGNode_DirectParticleRender3D(r3D, cam3D, colorLoadOp: LoadOp.Load, depthTextureProvider: () => depth));

            // Headless default output must not throw.
            context.BeginFrame();
            graph.Execute(context, output: default, deltaTime: 1f / 60f);
            context.Submit();
            host.RenderingSystem.WaitIdle();

            var p2 = new GpuParticle2D { Position = Vector2.Zero, Scale = Vector2.One, StartScale = Vector2.One, Color = ColorFloat.White, StartColor = ColorFloat.White, Lifetime = 1f, Duration = 1f };
            var p3 = new GpuParticle3D { Position = Vector3.Zero, Size = 1f, StartSize = 1f, Color = ColorFloat.White, StartColor = ColorFloat.White, Lifetime = 1f, Duration = 1f };

            RenderGraphTarget target = RenderGraphTarget.FromTexture(color);
            for (int i = 0; i < 32; i++)
            {
                r2D.BeginFrame();
                r2D.SubmitParticle(s2D, 0, in p2);
                r3D.BeginFrame();
                r3D.SubmitParticle(s3D, 0, in p3);
                context.BeginFrame();
                graph.Execute(context, target, deltaTime: 1f / 60f);
                context.Submit();
                host.RenderingSystem.WaitIdle();
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                r2D.BeginFrame();
                r2D.SubmitParticle(s2D, 0, in p2);
                r3D.BeginFrame();
                r3D.SubmitParticle(s3D, 0, in p3);
                context.BeginFrame();
                graph.Execute(context, target, deltaTime: 1f / 60f);
                context.Submit();
                host.RenderingSystem.WaitIdle();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(allocated, Is.Zero, $"Direct particle RenderGraph nodes allocated {allocated} B over 100 frames.");
        }
        finally
        {
            graph.Dispose();
            context.Dispose();
            depth.Dispose();
            color.Dispose();
        }
    }
}

/// <summary>
/// End-to-end GPU readback tests verifying <see cref="DirectParticleRenderer2D"/> and <see cref="DirectParticleRenderer3D"/>
/// rendering, bindless batching, color/size over-life curves, and discarded-frame upload recovery.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("AlcoGpu")]
public sealed class TestDirectParticleGpuReadback
{
    /// <summary>Tests 2D direct particle rendering with bindless textures and discarded-frame style recovery on GPU.</summary>
    [Test]
    public void DirectParticle2DUploadAndRenderSurvivesDiscardFrameOnGpu()
    {
        using EffectsTestHost host = EffectsTestHost.CreateGpu();
        using Image red = host.CreateSolidImage(255, 0, 0, 255);
        using Image green = host.CreateSolidImage(0, 255, 0, 255);
        using var renderer = new DirectParticleRenderer2D(host.RenderingSystem, host.Shaders, particleCapacity: 16, styleCapacity: 4);

        var styleRed = new DirectParticleStyleDesc2D
        {
            SpriteTexture = red.Texture,
            Blend = BlendState.Opaque,
            Depth = DepthStencilState.None,
            BaseParams = new EmitterParams2D { Tint = ColorFloat.White },
        };
        var styleGreen = new DirectParticleStyleDesc2D
        {
            SpriteTexture = green.Texture,
            Blend = BlendState.Opaque,
            Depth = DepthStencilState.None,
            BaseParams = new EmitterParams2D { Tint = ColorFloat.White },
        };

        Assert.That(renderer.TryRegisterStyle(in styleRed, out uint redSlot), Is.True);
        Assert.That(renderer.TryRegisterStyle(in styleGreen, out uint greenSlot), Is.True);

        var leftParticle = new GpuParticle2D
        {
            Position = new Vector2(-2f, 0f),
            Scale = new Vector2(2f, 2f),
            StartScale = new Vector2(2f, 2f),
            Color = ColorFloat.White,
            StartColor = ColorFloat.White,
            Lifetime = 1f,
            Duration = 1f,
        };
        var rightParticle = new GpuParticle2D
        {
            Position = new Vector2(2f, 0f),
            Scale = new Vector2(2f, 2f),
            StartScale = new Vector2(2f, 2f),
            Color = ColorFloat.White,
            StartColor = ColorFloat.White,
            Lifetime = 1f,
            Duration = 1f,
        };

        var camera = new CameraData2D { Size = new Vector2(8f, 8f), Near = -10f, Far = 10f };
        Texture target = host.CreateColorTarget(64, 64);
        var context = new RenderContext(host.RenderingSystem);
        try
        {
            // First frame uploads style params then discards before GPU submission.
            renderer.BeginFrame();
            renderer.SubmitParticle(redSlot, 0, in leftParticle);
            renderer.SubmitParticle(greenSlot, 1, in rightParticle);
            context.BeginFrame();
            renderer.Upload(context);
            context.DiscardFrame();

            // Second frame must re-upload the discarded style params and render both quads in one batch.
            renderer.BeginFrame();
            renderer.SubmitParticle(redSlot, 0, in leftParticle);
            renderer.SubmitParticle(greenSlot, 1, in rightParticle);
            context.BeginFrame();
            renderer.Upload(context);
            Assert.That(renderer.DrawBatchCount, Is.EqualTo(1));

            var passDesc = new RenderingDesc
            {
                Colors = [new ColorAttachment { Target = target, Load = LoadOp.Clear, Store = StoreOp.Store, Clear = Vector4.Zero }],
            };
            using (var render = context.BeginRenderPass(passDesc, new RenderPassSignature([Format.Rgba8Unorm])))
            {
                render.SetViewport(new Viewport { Width = 64, Height = 64 });
                render.SetScissor(new Scissor { Width = 64, Height = 64 });
                renderer.Render(context, in render, camera);
            }
            byte[] pixels = host.ReadBackRgba8AndSubmit(context, target, 64, 64);

            int leftIdx = (32 * 64 + 16) * 4;
            int rightIdx = (32 * 64 + 48) * 4;
            int centerIdx = (32 * 64 + 32) * 4;
            Assert.Multiple(() =>
            {
                Assert.That(pixels[leftIdx + 0], Is.GreaterThan((byte)200), "Left 2D direct particle must paint red after DiscardFrame recovery.");
                Assert.That(pixels[leftIdx + 1], Is.EqualTo((byte)0));
                Assert.That(pixels[rightIdx + 1], Is.GreaterThan((byte)200), "Right 2D direct particle must paint green.");
                Assert.That(pixels[rightIdx + 0], Is.EqualTo((byte)0));
                Assert.That(pixels[centerIdx + 3], Is.EqualTo((byte)0), "Center gap must stay clear.");
            });
        }
        finally
        {
            context.Dispose();
            target.Dispose();
        }
    }

    /// <summary>Tests 3D direct billboard rendering with distinct bindless textures, color gradient, size curve, and DiscardFrame recovery on GPU.</summary>
    [Test]
    public void DirectParticle3DUploadAndRenderBillboardsOnGpu()
    {
        using EffectsTestHost host = EffectsTestHost.CreateGpu();
        using Image white = host.CreateSolidImage(255, 255, 255, 255);
        using Image green = host.CreateSolidImage(0, 255, 0, 255);
        using var renderer = new DirectParticleRenderer3D(host.RenderingSystem, host.Shaders, particleCapacity: 16, styleCapacity: 4);

        var blueGradientStyle = new DirectParticleStyleDesc3D
        {
            SpriteTexture = white.Texture,
            Blend = BlendState.Opaque,
            Depth = DepthStencilState.None,
            ColorGradient =
            [
                new ParticleColorKey { Time = 0f, Color = new ColorFloat(0f, 0f, 1f, 1f) },
                new ParticleColorKey { Time = 1f, Color = new ColorFloat(0f, 0f, 1f, 1f) },
            ],
            SizeCurve =
            [
                new ParticleScalarKey { Time = 0f, Value = 2f },
                new ParticleScalarKey { Time = 1f, Value = 2f },
            ],
            BaseParams = new EmitterParams3D
            {
                Tint = ColorFloat.White,
                Life = new Vector4(1f, 1f, 0f, 0f),
            },
        };
        var greenStyle = new DirectParticleStyleDesc3D
        {
            SpriteTexture = green.Texture,
            Blend = BlendState.Opaque,
            Depth = DepthStencilState.None,
            BaseParams = new EmitterParams3D
            {
                Tint = ColorFloat.White,
                Life = new Vector4(1f, 1f, 0f, 0f),
            },
        };

        Assert.That(renderer.TryRegisterStyle(in blueGradientStyle, out uint blueSlot), Is.True);
        Assert.That(renderer.TryRegisterStyle(in greenStyle, out uint greenSlot), Is.True);

        // Engine 3D coordinates: camera at (-4, 0, 0) looks along +X; +Y is right, +Z is up.
        // At x=0 (distance 4, FOV 90 deg), visible Y span is [-4, +4].
        // y=-2 projects to column 16/64 (left); y=+2 projects to column 48/64 (right).
        var leftBlue = new GpuParticle3D
        {
            Position = new Vector3(0f, -2f, 0f),
            Size = 0.5f,
            StartSize = 1f, // multiplied by SizeCurve=2 -> size 2.0
            Color = ColorFloat.Black, // overridden by ColorGradient -> blue
            StartColor = ColorFloat.White,
            Lifetime = 0.5f,
            Duration = 1f,
        };
        var rightGreen = new GpuParticle3D
        {
            Position = new Vector3(0f, 2f, 0f),
            Size = 2f,
            StartSize = 2f,
            Color = ColorFloat.White,
            StartColor = ColorFloat.White,
            Lifetime = 0.5f,
            Duration = 1f,
        };

        var camera = new CameraDataPerspective
        {
            Transform = new Transform3D(new Vector3(-4f, 0f, 0f)),
            Fov = MathF.PI / 2f,
            AspectRatio = 1f,
            Near = 0.1f,
            Far = 50f,
        };

        Texture target = host.CreateColorTarget(64, 64);
        var context = new RenderContext(host.RenderingSystem);
        try
        {
            // Discard first frame to verify 3D style dirty recovery too.
            renderer.BeginFrame();
            renderer.SubmitParticle(blueSlot, 0, in leftBlue);
            renderer.SubmitParticle(greenSlot, 1, in rightGreen);
            context.BeginFrame();
            renderer.Upload(context);
            context.DiscardFrame();

            renderer.BeginFrame();
            renderer.SubmitParticle(blueSlot, 0, in leftBlue);
            renderer.SubmitParticle(greenSlot, 1, in rightGreen);
            context.BeginFrame();
            renderer.Upload(context);
            Assert.That(renderer.DrawBatchCount, Is.EqualTo(1));

            var passDesc = new RenderingDesc
            {
                Colors = [new ColorAttachment { Target = target, Load = LoadOp.Clear, Store = StoreOp.Store, Clear = Vector4.Zero }],
            };
            using (var render = context.BeginRenderPass(passDesc, new RenderPassSignature([Format.Rgba8Unorm])))
            {
                render.SetViewport(new Viewport { Width = 64, Height = 64 });
                render.SetScissor(new Scissor { Width = 64, Height = 64 });
                renderer.Render(context, in render, camera);
            }
            byte[] pixels = host.ReadBackRgba8AndSubmit(context, target, 64, 64);

            int leftIdx = (32 * 64 + 16) * 4;
            int rightIdx = (32 * 64 + 48) * 4;
            int centerIdx = (32 * 64 + 32) * 4;
            Assert.Multiple(() =>
            {
                Assert.That(pixels[leftIdx + 2], Is.GreaterThan((byte)200), "Left 3D billboard must evaluate color gradient to blue.");
                Assert.That(pixels[leftIdx + 0], Is.EqualTo((byte)0));
                Assert.That(pixels[leftIdx + 3], Is.EqualTo((byte)255));
                Assert.That(pixels[rightIdx + 1], Is.GreaterThan((byte)200), "Right 3D billboard must sample green texture in the same batch.");
                Assert.That(pixels[rightIdx + 0], Is.EqualTo((byte)0));
                Assert.That(pixels[rightIdx + 3], Is.EqualTo((byte)255));
                Assert.That(pixels[centerIdx + 3], Is.EqualTo((byte)0), "Center gap must stay clear.");
            });
        }
        finally
        {
            context.Dispose();
            target.Dispose();
        }
    }
}
