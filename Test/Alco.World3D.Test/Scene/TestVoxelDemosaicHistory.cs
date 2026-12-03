using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;

namespace Alco.World3D.Test;

public sealed partial class TestWorld3DPhase3
{
    private const float Unit = 1f / 8192f;
    private const float Alpha = 0.25f;
    private static readonly Half4 UntouchedGeometry = new(-7, 2, 3, 4);

    /// <summary>Checks full-rate demosaic history and its spatial fallback against known previous surface taps.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiResolveBlendsOnlyMatchingPreviousSurfaceTaps()
    {
        const int size = 4;
        Vector4 minusZ = new(0, 0, -1, -3); // Normal and log2(1/8 reverse-Z).
        Vector4 plusY = new(0, 1, 0, -3);
        Vector4 currentDiffuse = DiffusePulse(1), currentSpecular = SpecularPulse(1);
        Vector4[] historyDiffuse = new Vector4[size * size], historySpecular = new Vector4[size * size];
        Vector4[] previousGeometry = new Vector4[historyDiffuse.Length];
        for (int y = 0; y < size; ++y)
        for (int x = 0; x < size; ++x)
        {
            int i = y * size + x;
            int label = 4 + x * 4 + y * 20;
            historyDiffuse[i] = DiffusePulse(label);
            historySpecular[i] = SpecularPulse(label);
            previousGeometry[i] = minusZ;
        }
        // At y=2 the left half held a foreground occluder; the right half had a different normal at the same depth.
        previousGeometry[2 * size] = previousGeometry[2 * size + 1] = minusZ with { W = -1 };
        previousGeometry[2 * size + 2] = previousGeometry[2 * size + 3] = plusY;
        // The full RGBA16F path keeps its original depth/normal gates, not the packed receiver's tighter guards.
        // Straddle the cutoff by one FP16 ULP; the GPU's log2(depth) need not be exactly -3.
        previousGeometry[0] = minusZ with { W = -3f - 15f / 512 };
        previousGeometry[1] = minusZ with { W = -3f - 17f / 512 };
        previousGeometry[2] = Tilted(0.90625f);
        previousGeometry[3] = Tilted(0.8984375f);
        historyDiffuse[size + 1].W = 0.9921875f;
        historySpecular[size + 1].W = 1;

        float[] depth = new float[size * size];
        Half4[] normals = new Half4[depth.Length];
        Half2[] motion = new Half2[depth.Length];
        Color32[] material = new Color32[depth.Length];
        SetReceiver(2, 1, -1, 0.0625f, 192); // Moves in screen space and from 1/8 to 1/16 reverse-Z.
        SetReceiver(1, 2, 0, 0.125f, 128);   // Occluder revealed a deeper surface with the same normal.
        SetReceiver(2, 2, 0, 0.125f, 128);   // Equal depth alone does not make a history valid.
        SetReceiver(1, 1, 0, 0.125f, 128);   // Valid zero motion.
        SetReceiver(0, 1, 0, 0.125f, 0);     // Invalid zero motion (e.g. explicit instance reset).
        SetReceiver(3, 1, 1, 0.0625f, 192);  // Offscreen; clamping to the matching border tap is wrong.
        for (int x = 0; x < size; x++) SetReceiver(x, 0, 0, 0.125f, 128);

        var (diffuse, specular, geometry) = ResolveHistory(size, size, false, depth, normals, motion, material,
            Enumerable.Repeat(currentDiffuse, historyDiffuse.Length).ToArray(), Enumerable.Repeat(currentSpecular, historySpecular.Length).ToArray(),
            historyDiffuse, historySpecular, previousGeometry);
        Expect(2, 1, (1, 1));
        Expect(1, 2);
        Expect(2, 2);
        Expect(1, 1, (1, 1));
        Expect(0, 1);
        Expect(3, 1);
        Expect(0, 0, (0, 0)); Expect(1, 0);
        Expect(2, 0, (2, 0)); Expect(3, 0);
        Vector4 savedGeometry = geometry[size + 2];
        AssertVector(savedGeometry with { W = 0 }, minusZ with { W = 0 }, "Geometry stores the current surface normal");
        const float expectedLogDepth = -4f;
        float logDepthUlp = (float)Half.BitIncrement((Half)expectedLogDepth) - expectedLogDepth;
        Assert.That(savedGeometry.W, Is.EqualTo(expectedLogDepth).Within(logDepthUlp), "Geometry stores current log depth, not expected previous depth.");
        AssertVector(geometry[3 * size + 3], Vector4.Zero, "Sky must not write valid geometry");

        static Vector4 Tilted(float cosine) => new(MathF.Sqrt(1 - cosine * cosine), 0, -cosine, -3);

        void SetReceiver(int x, int y, float dx, float reverseDepth, byte depthCode)
        {
            int i = y * size + x;
            depth[i] = reverseDepth;
            normals[i] = new Half4(0.5f, 0.5f, 0, 1);
            motion[i] = new Half2(dx / size, 0f);
            material[i] = new Color32(0, 255, 0, depthCode);
        }

        void Expect(int x, int y, (int X, int Y)? tap = null)
        {
            Vector4 d = currentDiffuse, s = currentSpecular;
            if (tap is { } previous)
            {
                int i = previous.Y * size + previous.X;
                d = Vector4.Lerp(historyDiffuse[i], currentDiffuse, Alpha);
                s = Vector4.Lerp(historySpecular[i], currentSpecular, Alpha) with { W = currentSpecular.W };
            }
            AssertVector(diffuse[y * size + x], d, $"Diffuse ({x},{y})");
            AssertVector(specular[y * size + x], s, $"Specular ({x},{y})");
        }
    }

    /// <summary>Verifies that half-rate demosaic filters only current trace samples and leaves geometry untouched.</summary>
    /// <param name="displaced">Uses explicit receiver positions that disagree with the nominal frame phase.</param>
    [TestCase(false), TestCase(true), NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiHalfDemosaicIsSpatialOnly(bool displaced)
    {
        // Actual receivers are x = 1, 2, 5, 6, 9, 10, 13, 14. Valid, contrasting history is bound deliberately.
        const int width = 16;
        float[] depth = Enumerable.Repeat(0.125f, width).ToArray();
        depth[5] = 0;
        Array.Fill(depth, 0.1328125f, 10, width - 10); // Two constant planes: a 6.25% step at 9|10, with no corroborating slope.
        Vector4 darkD = new(0, 0, 0, 0.25f), darkS = new(0, 0, 0, 0.5f);
        Vector4 brightD = new(8, 4, 16, 0.875f), brightS = new(4, 16, 8, 0.75f);
        Vector4[] rawD = [DiffusePulse(8), DiffusePulse(32), DiffusePulse(48), darkD, darkD, brightD, brightD, brightD];
        Vector4[] rawS = [SpecularPulse(8), SpecularPulse(32), SpecularPulse(48), darkS, darkS, brightS, brightS, brightS];
        var (diffuse, specular, geometry) = ResolveHistory(width, 1, true, depth,
            Enumerable.Repeat(new Half4(0.5f, 0.5f, 0, 1), width).ToArray(), new Half2[width],
            Enumerable.Repeat(new Color32(0, 255, 0, 128), width).ToArray(), rawD, rawS,
            Enumerable.Repeat(DiffusePulse(64), width).ToArray(), Enumerable.Repeat(SpecularPulse(64), width).ToArray(),
            Enumerable.Repeat(new Vector4(0, 0, -1, -3), width).ToArray(),
            receiverOffsets: displaced ? [1, 0, 1, 0, 1, 0, 1, 0] : null, frameIndex: displaced ? 0u : 1u);

        // At x=2 the three left taps weigh 3*0.75; the center column weighs 1+2*0.75.
        float spatialLabel = (2.25f * 8 + 2.5f * 32) / 4.75f;
        AssertVector(diffuse[1], DiffusePulse(spatialLabel), "Half spatial diffuse");
        AssertVector(specular[1], SpecularPulse(spatialLabel), "Half spatial specular");
        AssertVector(diffuse[2], Vector4.UnitW, "Half sky diffuse");
        AssertVector(specular[2], Vector4.Zero, "Half sky specular");
        AssertVector(diffuse[4], darkD, "Diffuse on the valid black side at x=9, including visibility");
        AssertVector(specular[4], darkS, "Specular on the valid black side at x=9, including alpha");
        AssertVector(diffuse[5], brightD, "Diffuse on the lit side at x=10");
        AssertVector(specular[5], brightS, "Specular on the lit side at x=10");
        Assert.That(geometry, Is.All.EqualTo(UntouchedGeometry), "Neither surface nor sky may write geometry in half-rate demosaic.");
    }

    /// <summary>Checks light switches, color changes and same-surface diffuse variation in both history modes.</summary>
    [TestCase(false), TestCase(true), NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiTracksChangedLightingWithoutDiscardingStableLobes(bool interleavedDiffuse)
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
                case 6: prevD[i] = PhaseSample(stable); break;
                case 7: rawD[i] = x % 2 == 0 ? off : on; prevD[i] = stable; break;
            }
        }
        var (diffuse, specular, _) = ResolveHistory(width, height, false, Enumerable.Repeat(0.125f, count).ToArray(),
            Enumerable.Repeat(normal, count).ToArray(), new Half2[count], material, rawD, rawS, prevD, prevS,
            Enumerable.Repeat(new Vector4(0, 0, -1, -3), count).ToArray(), interleavedDiffuse);

        Vector4 smoothDiffuse = Vector4.Lerp(noisy, stable, Alpha);
        for (int patch = 0; patch < 7; patch++)
        {
            int i = width + patch * 6 + 2;
            Vector4 expectedD = patch switch { < 3 => rawD[i], 6 => ExpectedPhaseBlend(stable, interleavedDiffuse), _ => smoothDiffuse };
            Vector4 expectedS = patch is 3 or 4 ? rawS[i] : patch == 5 ? Vector4.Lerp(stable, noisy, 0.75f * 0.75f * 0.75f) : smoothDiffuse;
            Assert.That(Vector4.Distance(diffuse[i], expectedD), Is.LessThan(0.0006f), $"Diffuse, lighting patch {patch}");
            Assert.That(Vector4.Distance(specular[i], expectedS), Is.LessThan(0.0006f), $"Specular, lighting patch {patch}");
        }
        int flickerProbe = width + 44;
        // Alternating cone samples bracket the old radiance; fluctuations inside that range are not a light switch.
        Assert.That(((Vector4)diffuse[flickerProbe]).X, Is.EqualTo(0.75f * 0.5f + 0.25f * 4.5f / 7f).Within(0.001f));
    }

    // A 16 -> 25 amplitude ratio gives a relative difference of 9/25, exactly halfway up the legacy confidence ramp.
    private static Vector4 PhaseSample(Vector4 current) => (current * (25f / 16)) with { W = current.W };

    private static Vector4 ExpectedPhaseBlend(Vector4 current, bool interleavedDiffuse) => interleavedDiffuse
        ? Vector4.Lerp(current, PhaseSample(current), 1 - Alpha)
        : current + new Vector4(0.015f, 0.015f, 0.015f, 0) * (0.5f * (1 - Alpha));

    private static (Half4[] Diffuse, Half4[] Specular, Half4[] Geometry) ResolveHistory(int width, int height, bool halfResolution,
        float[] depth, Half4[] normals, Half2[] motion, Color32[] material, Vector4[] rawD, Vector4[] rawS,
        Vector4[] previousD, Vector4[] previousS, Vector4[] previousGeometry, bool interleavedDiffuse = false,
        byte[]? receiverOffsets = null, uint frameIndex = 1)
    {
        int tw = halfResolution ? (width + 1) / 2 : width, th = halfResolution ? (height + 1) / 2 : height;
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact, textureHeapMb: 8);
        RenderingSystem system = harness.System;
        Assert.That(system.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        using Texture z = CreateVoxelInput(system, width, height, Format.R32Float, depth);
        using Texture n = CreateVoxelInput(system, width, height, Format.Rgba16Float, normals);
        using Texture mv = CreateVoxelInput(system, width, height, Format.Rg16Float, motion);
        using Texture mat = CreateVoxelInput(system, width, height, Format.Rgba8Unorm, material);
        using Texture rd = Radiance(tw, th, rawD), rs = Radiance(tw, th, rawS);
        using Texture pd = Radiance(width, height, previousD), ps = Radiance(width, height, previousS), pg = Radiance(width, height, previousGeometry);
        using Texture resultD = CreateVoxelOutput(system, tw, th), resultS = CreateVoxelOutput(system, tw, th);
        using Texture resultG = CreateVoxelInput(system, tw, th, Format.Rgba16Float, Enumerable.Repeat(UntouchedGeometry, tw * th).ToArray(),
            TextureUsage.Storage | TextureUsage.TransferSource);
        using Texture? emissive = halfResolution ? CreateVoxelInput(system, width, height, Format.Rgba16Float,
            Enumerable.Repeat(Half4.UnitW, depth.Length).ToArray()) : null;
        using Texture? normalResponse = halfResolution ? CreateVoxelOutput(system, tw, th) : null;
        using Texture? offsets = receiverOffsets == null ? null : CreateVoxelInput(system, tw, th, Format.R8Uint, receiverOffsets);
        RasterGiDemosaicRoot root = new(GPUTextureId.FromSampled(z), GPUTextureId.FromSampled(n), GPUTextureId.FromSampled(mv), GPUTextureId.FromSampled(mat),
            GPUTextureId.FromSampled(rd), GPUTextureId.FromSampled(rs), GPUTextureId.FromSampled(pd), GPUTextureId.FromSampled(ps), GPUTextureId.FromSampled(pg),
            GPUTextureId.FromStorage(resultD), GPUTextureId.FromStorage(resultS), GPUTextureId.FromStorage(resultG),
            (uint)tw, (uint)th, (uint)width, (uint)height, halfResolution ? 1u : 0u, frameIndex, Alpha,
            GPUTextureId.FromSampled(emissive), GPUTextureId.FromStorage(normalResponse), interleavedDiffuse ? 1u : 0u, GPUTextureId.FromSampled(offsets),
            GPUTextureId.Invalid, GPUTextureId.Invalid);
        DispatchVoxelTestKernel(harness, "World3DRasterGiDemosaic", root, tw, th);
        return (ReadVoxelOutput<Half4>(system, resultD), ReadVoxelOutput<Half4>(system, resultS), ReadVoxelOutput<Half4>(system, resultG));

        Texture Radiance(int w, int h, Vector4[] pixels) => CreateVoxelInput(system, w, h, Format.Rgba16Float, Array.ConvertAll(pixels, v => (Half4)v));
    }

    private static Texture CreateVoxelInput<T>(RenderingSystem system, int width, int height, Format format, T[] pixels,
        TextureUsage usage = TextureUsage.Sampled) where T : unmanaged
    {
        Texture texture = system.CreateTexture(new TextureDesc
        {
            Extent = new Extent3D((uint)width, (uint)height, 1), Format = format, Usage = usage | TextureUsage.TransferDestination,
        });
        system.UploadTexture(texture, MemoryMarshal.AsBytes(pixels.AsSpan()));
        return texture;
    }

    private static Texture CreateVoxelOutput(RenderingSystem system, int width, int height) => system.CreateTexture(new TextureDesc
    {
        Extent = new Extent3D((uint)width, (uint)height, 1), Format = Format.Rgba16Float, Usage = TextureUsage.Storage | TextureUsage.TransferSource,
    });

    private static T[] ReadVoxelOutput<T>(RenderingSystem system, Texture texture) where T : unmanaged
    {
        T[] pixels = new T[texture.Desc.Extent.X * texture.Desc.Extent.Y];
        system.ReadTexture(texture, MemoryMarshal.AsBytes(pixels.AsSpan()));
        return pixels;
    }

    private static void DispatchVoxelTestKernel<T>(SceneHarness harness, string module, in T root, int width, int height) where T : unmanaged
    {
        var shaders = harness.System.Shaders;
        const string common = "World3DVoxelCommon";
        using StreamReader library = new(typeof(World3DScene).Assembly.GetManifestResourceStream(common + ".slang")!);
        shaders.Compiler.RegisterVirtualModule(common, common + ".slang", library.ReadToEnd());
        using StreamReader source = new(typeof(World3DScene).Assembly.GetManifestResourceStream(module + ".slang")!);
        Shader shader = shaders.GetShaderFromSource(module, module + ".slang", source.ReadToEnd(), ShaderKind.Compute);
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
