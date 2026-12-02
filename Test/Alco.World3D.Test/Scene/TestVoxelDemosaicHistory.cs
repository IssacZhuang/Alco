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

        using SceneHarness harness = new(GraphicsBackend.VulkanCompact, textureHeapMb: 8);
        RenderingSystem system = harness.System;
        Assert.That(system.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        const string module = "World3DVoxelDemosaic";
        using StreamReader source = new(typeof(World3DScene).Assembly.GetManifestResourceStream(module + ".slang")!);
        Shader shader = system.Shaders.GetShaderFromSource(module, module + ".slang", source.ReadToEnd(), ShaderKind.Compute);

        using Texture depthTex = Input(full, Format.R32Float, depth);
        using Texture normalTex = Input(full, Format.Rgba16Float, normals);
        using Texture motionTex = Input(full, Format.Rg16Float, motion);
        using Texture materialTex = Input(full, Format.Rgba8Unorm, material);
        using Texture rawD = Input(TraceSize, Format.Rgba16Float, Enumerable.Repeat((Half4)currentDiffuse, historyDiffuse.Length).ToArray());
        using Texture rawS = Input(TraceSize, Format.Rgba16Float, Enumerable.Repeat((Half4)currentSpecular, historySpecular.Length).ToArray());
        using Texture prevD = Input(TraceSize, Format.Rgba16Float, Array.ConvertAll(historyDiffuse, v => (Half4)v));
        using Texture prevS = Input(TraceSize, Format.Rgba16Float, Array.ConvertAll(historySpecular, v => (Half4)v));
        using Texture prevG = Input(TraceSize, Format.Rgba16Float, Array.ConvertAll(previousGeometry, v => (Half4)v));
        using Texture outD = Output(), outS = Output(), nextD = Output(), nextS = Output(), nextG = Output();
        World3DScene.VoxelDemosaicRoot root = new(
            GPUTextureId.FromSampled(depthTex), GPUTextureId.FromSampled(normalTex), GPUTextureId.FromSampled(motionTex), GPUTextureId.FromSampled(materialTex),
            GPUTextureId.FromSampled(rawD), GPUTextureId.FromSampled(rawS), GPUTextureId.FromSampled(prevD), GPUTextureId.FromSampled(prevS), GPUTextureId.FromSampled(prevG),
            GPUTextureId.FromStorage(outD), GPUTextureId.FromStorage(outS), GPUTextureId.FromStorage(nextD), GPUTextureId.FromStorage(nextS), GPUTextureId.FromStorage(nextG),
            TraceSize, TraceSize, (uint)full, (uint)full, halfResolution ? 1u : 0u, 1u, Alpha);
        system.FlushUploads();
        harness.Context.BeginFrame();
        harness.Context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Compute, Access.ShaderRead | Access.ShaderWrite);
        using (RenderContext.ComputeScope compute = harness.Context.BeginCompute())
            compute.Dispatch(shader, root, new Extent3D(1, 1, 1));
        harness.Context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Transfer, Access.TransferRead);
        harness.Context.SubmitWithCompletion().Wait();

        Half4[] diffuse = Read(outD), specular = Read(outS), geometry = Read(nextG);
        Assert.That(Read(nextD), Is.EqualTo(diffuse), "Next diffuse history must contain the actual resolve.");
        Assert.That(Read(nextS), Is.EqualTo(specular), "Next specular history must contain the actual resolve.");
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
            material[i] = new Color32(0, 0, 0, depthCode);
        }

        Texture Input<T>(int size, Format format, T[] pixels) where T : unmanaged
        {
            Texture texture = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D((uint)size, (uint)size, 1), Format = format, Usage = TextureUsage.Sampled | TextureUsage.TransferDestination,
            });
            system.UploadTexture(texture, MemoryMarshal.AsBytes(pixels.AsSpan()));
            return texture;
        }
        Texture Output() => system.CreateTexture(new TextureDesc
        {
            Extent = new Extent3D(TraceSize, TraceSize, 1), Format = Format.Rgba16Float, Usage = TextureUsage.Storage | TextureUsage.TransferSource,
        });
        Half4[] Read(Texture texture)
        {
            Half4[] pixels = new Half4[TraceSize * TraceSize];
            system.ReadTexture(texture, MemoryMarshal.AsBytes(pixels.AsSpan()));
            return pixels;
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

    // Distinct, exactly representable RGB signals below the resolve's minimum clamp pad. The two lobes
    // use opposite gradients so a wrong tap or a crossed binding cannot pass merely by producing some light.
    private static Vector4 DiffusePulse(float label) => new(label * Unit, label * Unit / 2, label * Unit / 4, 1);
    private static Vector4 SpecularPulse(float label) => new((96 - label) * Unit / 4, (96 - label) * Unit, (96 - label) * Unit / 2, 0);

    private static void AssertVector(Vector4 actual, Vector4 expected, string probe) =>
        Assert.That(Vector4.Distance(actual, expected), Is.LessThan(0.00002f), $"{probe}: expected {expected}, read {actual}.");

}
