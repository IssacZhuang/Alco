using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;

namespace Alco.World3D.Test;

public sealed partial class TestWorld3DPhase3
{
    private const int TraceSize = 4;
    private const float Unit = 1f / 8192f;
    private const float Alpha = 0.25f;

    /// <summary>Checks both resolve channels against the same spatial fallback or reprojected pulse, including the previous half-resolution phase.</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    [Category("AlcoGpu")]
    [Category("VulkanCompact")]
    public void VulkanCompactVoxelGiResolveBlendsOnlyMatchingPreviousSurfaceTaps(bool halfResolution)
    {
        int full = halfResolution ? TraceSize * 2 : TraceSize;
        Vector4 minusZ = new(0, 0, -1, -3); // Normal and log2(1/8 reverse-Z).
        Vector4 plusY = new(0, 1, 0, -3);
        Vector4 currentDiffuse = DiffusePulse(1), currentSpecular = SpecularPulse(1);
        Vector4[] historyDiffuse = new Vector4[TraceSize * TraceSize], historySpecular = new Vector4[TraceSize * TraceSize];
        Vector4[] previousGeometry = new Vector4[historyDiffuse.Length];
        for (int y = 0; y < TraceSize; ++y)
        for (int x = 0; x < TraceSize; ++x)
        {
            int i = y * TraceSize + x;
            int label = 4 + x * 4 + y * 20;
            historyDiffuse[i] = DiffusePulse(label);
            historySpecular[i] = SpecularPulse(label);
            previousGeometry[i] = minusZ;
        }
        // At y=2 the left half held a foreground occluder; the right half had a different normal at the same depth.
        previousGeometry[2 * TraceSize] = previousGeometry[2 * TraceSize + 1] = minusZ with { W = -1 };
        previousGeometry[2 * TraceSize + 2] = previousGeometry[2 * TraceSize + 3] = plusY;
        previousGeometry[0] = plusY;

        // A phase-1 receiver at trace (2,1) is full pixel (5,3); in phase 0, taps (1,1) and
        // (2,1) sit at (3,3) and (4,3). Half a full pixel of error is observable in the history labels.
        float[] depth = new float[full * full]; // Nonrepresentative GBuffer pixels are sky and have invalid motion.
        Half4[] normals = new Half4[depth.Length];
        Half2[] motion = new Half2[depth.Length];
        Color32[] material = new Color32[depth.Length];
        SetReceiver(2, 1, -1, 0);                            // Moves in screen space and from 1/8 to 1/16 depth.
        SetReceiver(1, 2, 0, 0, 0.125f, 128);               // Occluder revealed a deeper surface with the same normal.
        SetReceiver(2, 2, 0, 0, 0.125f, 128);               // Equal depth alone does not make a history valid.
        SetReceiver(1, 1, 0, 0, 0.125f, 128);               // Valid zero motion.
        SetReceiver(0, 1, 0, 0, 0.125f, 0);                 // Invalid zero motion (e.g. explicit instance reset).
        SetReceiver(3, 1, halfResolution ? 1.75f : 1, 0);   // Offscreen; clamping to the matching border tap is wrong.
        if (halfResolution)
        {
            SetReceiver(0, 0, -1, 1.5f);                    // Equal weights on (0,0) rejected and (0,1) valid.
            SetReceiver(1, 0, 1.5f, 0);                     // Equal weights on two valid taps in a one-pixel interval.
            SetReceiver(2, 0, 0.5f, 0);                     // Equal weights on two valid taps in a three-pixel interval.
            SetReceiver(3, 0, -6, 0.375f);                  // Only 1/8 of the footprint is valid; fall back to current.
        }

        var (diffuse, specular, geometry) = ResolveHistory(full, full, halfResolution, depth, normals, motion, material,
            Enumerable.Repeat(currentDiffuse, historyDiffuse.Length).ToArray(), Enumerable.Repeat(currentSpecular, historySpecular.Length).ToArray(),
            historyDiffuse, historySpecular, previousGeometry);
        Expect(2, 1, (halfResolution ? 2 : 1, 1));
        Expect(1, 2); // Same normal, rejected depth.
        Expect(2, 2); // Same depth, rejected normal.
        Expect(1, 1, (1, 1), (0, 1), halfResolution ? 1f / 3f : 0f);
        Expect(0, 1);
        Expect(3, 1);
        if (halfResolution)
        {
            Expect(0, 0, (0, 1));             // The surviving half of the footprint must be renormalized, not darkened.
            Expect(1, 0, (1, 0), (2, 0), 0.5f);
            Expect(2, 0, (2, 0), (3, 0), 0.5f);
            Expect(3, 0);
        }
        Vector4 savedGeometry = geometry[TraceSize + 2];
        AssertVector(savedGeometry with { W = 0 }, minusZ with { W = 0 }, "Geometry stores the current surface normal");
        const float expectedLogDepth = -4f;
        float logDepthUlp = (float)Half.BitIncrement((Half)expectedLogDepth) - expectedLogDepth;
        Assert.That(savedGeometry.W, Is.EqualTo(expectedLogDepth).Within(logDepthUlp), "Geometry stores current log depth, not expected previous depth.");
        AssertVector(geometry[3 * TraceSize + 3], Vector4.Zero, "Sky must not write valid geometry");

        void SetReceiver(int x, int y, float dx, float dy, float reverseDepth = 0.0625f, byte depthCode = 192)
        {
            // These are representatives for current phase 1, not coordinates in the history textures.
            int px = halfResolution ? 2 * x + (1 - x % 2) : x;
            int py = halfResolution ? 2 * y + y % 2 : y;
            int i = py * full + px;
            depth[i] = reverseDepth;
            normals[i] = (Half4)new Vector4(0.5f, 0.5f, 0, 1);
            motion[i] = new Half2((Half)(dx / full), (Half)(dy / full));
            material[i] = new Color32(0, 255, 0, depthCode);
        }

        void Expect(int x, int y, (int X, int Y)? first = null, (int X, int Y)? second = null, float t = 0f)
        {
            Vector4 d = currentDiffuse, s = currentSpecular;
            if (first is { } tap)
            {
                (int bx, int by) = second ?? tap;
                int a = tap.Y * TraceSize + tap.X, b = by * TraceSize + bx;
                d = Vector4.Lerp(Vector4.Lerp(historyDiffuse[a], historyDiffuse[b], t), currentDiffuse, Alpha);
                s = Vector4.Lerp(Vector4.Lerp(historySpecular[a], historySpecular[b], t), currentSpecular, Alpha);
            }
            AssertVector(diffuse[y * TraceSize + x], d, $"Diffuse ({x},{y})");
            AssertVector(specular[y * TraceSize + x], s, $"Specular ({x},{y})");
        }
    }

    /// <summary>Checks light switches, equal-luminance color changes and lobe-specific history on stationary surfaces.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactVoxelGiTracksChangedLightingWithoutDiscardingStableLobes()
    {
        const int width = 48, height = 3, count = width * height;
        Half4 normal = (Half4)new Vector4(0.5f, 0.5f, 0, 1);
        var material = Enumerable.Repeat(new Color32(0, 255, 0, 128), count).ToArray();
        Vector4[] rawD = new Vector4[count], rawS = new Vector4[count], prevD = new Vector4[count], prevS = new Vector4[count];
        Vector4 stable = new(0.5f, 0.25f, 0.125f, 1);
        Vector4 noisy = stable with { X = 0.5078125f };
        Vector4 off = new(0, 0, 0, 1), on = new(1, 0.5f, 0.25f, 1);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = y * width + x;
            rawD[i] = rawS[i] = stable;
            prevD[i] = prevS[i] = noisy;
            switch (x / 6)
            {
                case 0: rawD[i] = off; prevD[i] = on; break;
                case 1: rawD[i] = on; prevD[i] = off; break;
                case 2: rawD[i] = new Vector4(0.2126f, 0.2126f, 0.2126f, 1); prevD[i] = new Vector4(1, 0, 0, 1); break;
                case 3: rawS[i] = off; prevS[i] = on; break;
                case 4: rawS[i] = on; prevS[i] = off; break;
                case 5: material[i] = new Color32(0, 0, 0, 128); break;
                case 7: rawD[i] = x % 2 == 0 ? off : on; prevD[i] = stable; break;
            }
        }
        var (diffuse, specular, _) = ResolveHistory(width, height, false, Enumerable.Repeat(0.125f, count).ToArray(),
            Enumerable.Repeat(normal, count).ToArray(), new Half2[count], material, rawD, rawS, prevD, prevS,
            Enumerable.Repeat(new Vector4(0, 0, -1, -3), count).ToArray());

        Vector4 smoothDiffuse = Vector4.Lerp(noisy, stable, Alpha);
        for (int patch = 0; patch < 7; patch++)
        {
            int i = width + patch * 6 + 2;
            Vector4 expectedD = patch < 3 ? rawD[i] : smoothDiffuse;
            Vector4 expectedS = patch is 3 or 4 ? rawS[i] : patch == 5 ? Vector4.Lerp(stable, noisy, 0.75f * 0.75f * 0.75f) : smoothDiffuse;
            Assert.That(Vector4.Distance(diffuse[i], expectedD), Is.LessThan(0.0006f), $"Diffuse, lighting patch {patch}");
            Assert.That(Vector4.Distance(specular[i], expectedS), Is.LessThan(0.0006f), $"Specular, lighting patch {patch}");
        }
        int flickerProbe = width + 44;
        // Alternating cone samples bracket the old radiance; fluctuations inside that range are not a light switch.
        Assert.That(((Vector4)diffuse[flickerProbe]).X, Is.EqualTo(0.75f * 0.5f + 0.25f * 4.5f / 7f).Within(0.001f));
    }

    private static (Half4[] Diffuse, Half4[] Specular, Half4[] Geometry) ResolveHistory(int width, int height, bool halfResolution,
        float[] depth, Half4[] normals, Half2[] motion, Color32[] material, Vector4[] rawD, Vector4[] rawS,
        Vector4[] previousD, Vector4[] previousS, Vector4[] previousGeometry)
    {
        int tw = halfResolution ? (width + 1) / 2 : width, th = halfResolution ? (height + 1) / 2 : height;
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact, textureHeapMb: 8);
        RenderingSystem system = harness.System;
        Assert.That(system.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        using Texture z = CreateVoxelInput(system, width, height, Format.R32Float, depth);
        using Texture n = CreateVoxelInput(system, width, height, Format.Rgba16Float, normals);
        using Texture mv = CreateVoxelInput(system, width, height, Format.Rg16Float, motion);
        using Texture mat = CreateVoxelInput(system, width, height, Format.Rgba8Unorm, material);
        using Texture rd = Radiance(rawD), rs = Radiance(rawS), pd = Radiance(previousD), ps = Radiance(previousS), pg = Radiance(previousGeometry);
        using Texture resultD = CreateVoxelOutput(system, tw, th), resultS = CreateVoxelOutput(system, tw, th), resultG = CreateVoxelOutput(system, tw, th);
        World3DScene.VoxelDemosaicRoot root = new(GPUTextureId.FromSampled(z), GPUTextureId.FromSampled(n), GPUTextureId.FromSampled(mv), GPUTextureId.FromSampled(mat),
            GPUTextureId.FromSampled(rd), GPUTextureId.FromSampled(rs), GPUTextureId.FromSampled(pd), GPUTextureId.FromSampled(ps), GPUTextureId.FromSampled(pg),
            GPUTextureId.FromStorage(resultD), GPUTextureId.FromStorage(resultS), GPUTextureId.FromStorage(resultG),
            (uint)tw, (uint)th, (uint)width, (uint)height, halfResolution ? 1u : 0u, 1u, Alpha);
        DispatchVoxelTestKernel(harness, "World3DVoxelDemosaic", root, tw, th);
        return (ReadVoxelOutput(system, resultD), ReadVoxelOutput(system, resultS), ReadVoxelOutput(system, resultG));

        Texture Radiance(Vector4[] pixels) => CreateVoxelInput(system, tw, th, Format.Rgba16Float, Array.ConvertAll(pixels, v => (Half4)v));
    }

    private static Texture CreateVoxelInput<T>(RenderingSystem system, int width, int height, Format format, T[] pixels) where T : unmanaged
    {
        Texture texture = system.CreateTexture(new TextureDesc
        {
            Extent = new Extent3D((uint)width, (uint)height, 1), Format = format, Usage = TextureUsage.Sampled | TextureUsage.TransferDestination,
        });
        system.UploadTexture(texture, MemoryMarshal.AsBytes(pixels.AsSpan()));
        return texture;
    }

    private static Texture CreateVoxelOutput(RenderingSystem system, int width, int height) => system.CreateTexture(new TextureDesc
    {
        Extent = new Extent3D((uint)width, (uint)height, 1), Format = Format.Rgba16Float, Usage = TextureUsage.Storage | TextureUsage.TransferSource,
    });

    private static Half4[] ReadVoxelOutput(RenderingSystem system, Texture texture)
    {
        Half4[] pixels = new Half4[texture.Desc.Extent.X * texture.Desc.Extent.Y];
        system.ReadTexture(texture, MemoryMarshal.AsBytes(pixels.AsSpan()));
        return pixels;
    }

    private static void DispatchVoxelTestKernel<T>(SceneHarness harness, string module, in T root, int width, int height) where T : unmanaged
    {
        using StreamReader source = new(typeof(World3DScene).Assembly.GetManifestResourceStream(module + ".slang")!);
        Shader shader = harness.System.Shaders.GetShaderFromSource(module, module + ".slang", source.ReadToEnd(), ShaderKind.Compute);
        harness.System.FlushUploads();
        harness.Context.BeginFrame();
        harness.Context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Compute, Access.ShaderRead | Access.ShaderWrite);
        using (RenderContext.ComputeScope compute = harness.Context.BeginCompute())
            compute.Dispatch(shader, root, new Extent3D(((uint)width + 7) / 8, ((uint)height + 7) / 8, 1));
        harness.Context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Transfer, Access.TransferRead);
        harness.Context.SubmitWithCompletion().Wait();
    }

    // Distinct, exactly representable RGB signals below the resolve's minimum clamp pad. The two lobes
    // use opposite gradients so a wrong tap or a crossed binding cannot pass merely by producing some light.
    private static Vector4 DiffusePulse(float label) => new(label * Unit, label * Unit / 2, label * Unit / 4, 1);
    private static Vector4 SpecularPulse(float label) => new((96 - label) * Unit / 4, (96 - label) * Unit, (96 - label) * Unit / 2, 0);

    private static void AssertVector(Vector4 actual, Vector4 expected, string probe) =>
        Assert.That(Vector4.Distance(actual, expected), Is.LessThan(0.00002f), $"{probe}: expected {expected}, read {actual}.");

}
