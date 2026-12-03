using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Checks the production half-rate diffuse receiver selector against full-resolution reverse-Z.</summary>
[TestFixture, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
public sealed class TestDiffuseReceiverSelection
{
    private const int Phases = 8;
    private readonly record struct Receiver(int X, int Y, float Depth);
    private readonly record struct ProbeRoot(GPUBufferView Results, GPUTextureId Depth, GPUTextureId Geometry,
        GPUTextureId Motion, GPUTextureId Material, GPUTextureId Normal);
    private readonly record struct Patch(string Label, Color32 Packed, bool KeepNominal = false,
        byte DepthCode = 128, float MotionX = 0, int PreviousOffsetX = 0, float Backing = 0.5f);

    private sealed class History(int count)
    {
        public readonly Color32[] Geometry = new Color32[count], Material = new Color32[count];
        public readonly Half2[] Motion = new Half2[count];
        public readonly Half4[] Normal = new Half4[count];
    }

    /// <summary>Checks block coverage, phase preservation on planes, and representation of isolated depth layers in one dispatch.</summary>
    [Test]
    public void VulkanCompactSelectsRealReceiversWithoutLosingIsolatedLayers()
    {
        const int Width = 33, Height = 13, TraceWidth = (Width + 1) / 2, TraceHeight = (Height + 1) / 2;
        const float near = 0.75f, far = 0.0625f;
        const int island = 6 * Width + 5, hole = 7 * Width + 14, slopeX = 20, skyX = 28;
        float[] depth = new float[Width * Height];
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
            depth[y * Width + x] = x switch
            {
                < 10 => far,
                < slopeX => near,
                < skyX => 0.25f + (x - slopeX) / 16f + y / 2048f, // Steep across columns, almost level along rows.
                _ => 0f,
            };

        // Every adjacent block around each singleton is entirely its backing layer, for both anchor directions.
        depth[island] = near;
        depth[hole] = far;
        for (int lane = 0; lane < 4; lane++) // One solid in each possible 2x2 position against sky.
            depth[(2 + 2 * lane + lane / 2) * Width + skyX + lane % 2] = (4 + lane) / 16f;
        // Two distinct positive layers in one mixed block; sky is not the far layer.
        depth[4 * Width + skyX + 2] = near;
        depth[4 * Width + skyX + 3] = depth[5 * Width + skyX + 3] = far;
        depth[7 * Width + Width - 1] = near;           // Clipped 1x2 column.
        depth[(Height - 1) * Width + Width - 2] = far; // Clipped 2x1 row.
        depth[^1] = 0.375f;                            // Clipped 1x1 corner.

        Receiver[] receivers = Dispatch(Width, Height, depth);
        int[] visits = new int[depth.Length], legacyVisits = new int[depth.Length], traced = new int[Phases];
        int nonempty = 0;
        for (int by = 0; by < TraceHeight; by++)
        for (int bx = 0; bx < TraceWidth; bx++)
        {
            int x0 = bx * 2, y0 = by * 2, x1 = Math.Min(x0 + 1, Width - 1), y1 = Math.Min(y0 + 1, Height - 1);
            float min = float.MaxValue, max = 0;
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                float z = depth[y * Width + x];
                min = Math.Min(min, z);
                max = Math.Max(max, z);
            }
            if (max > 0) nonempty++;
            bool flat = min == max && min > 0;
            bool insideSlope = x0 > slopeX && x1 < skyX - 1 && y0 > 0 && y1 < Height - 1;
            for (int phase = 0; phase < Phases; phase++)
            {
                Receiver r = receivers[(phase * TraceHeight + by) * TraceWidth + bx];
                string label = $"Phase {phase}, block ({bx},{by}), receiver {r}";
                Assert.That(r.X, Is.InRange(x0, x1), label);
                Assert.That(r.Y, Is.InRange(y0, y1), label);
                int pixel = r.Y * Width + r.X;
                Assert.That(r.Depth, Is.EqualTo(depth[pixel]), label + ": returned depth must belong to the chosen pixel.");
                Assert.That(r.Depth > 0, Is.EqualTo(max > 0), label + ": only empty blocks may return sky.");
                visits[pixel]++;
                if (r.Depth > 0) traced[phase]++;

                // The old lattice alternates sides in adjacent blocks; X advances every frame, Y every other frame.
                int nx = Math.Min(x0 + (bx + phase) % 2, x1), ny = Math.Min(y0 + (by + phase / 2) % 2, y1);
                legacyVisits[ny * Width + nx]++;
                if (flat || insideSlope)
                    Assert.That((r.X, r.Y), Is.EqualTo((nx, ny)), label + ": a continuous plane must retain the old phase.");
            }
        }

        TestContext.WriteLine($"{TraceWidth * TraceHeight} trace cells per phase, {nonempty} nonempty. " +
            $"Near island: {visits[island]}/{Phases} (legacy {legacyVisits[island]}); far hole: {visits[hole]}/{Phases} (legacy {legacyVisits[hole]}).");
        Assert.Multiple(() =>
        {
            Assert.That(traced, Is.All.EqualTo(nonempty), "One surface receiver per nonempty trace cell per phase.");
            Assert.That(visits[island], Is.GreaterThan(legacyVisits[island]), "A one-pixel near island on a far plane.");
            Assert.That(visits[hole], Is.GreaterThan(legacyVisits[hole]), "A one-pixel far hole in a near plane.");
        });
    }

    /// <summary>Checks all nominal receivers on a two-row affine plane without vertical neighbors to confirm its slope.</summary>
    [Test]
    public void VulkanCompactKeepsEveryNominalReceiverOnATwoRowSlope()
    {
        const int width = 6, height = 2;
        float[] depth = new float[width * height];
        // Every horizontal mate agrees with the nominal row. There is no vertical mate or third row to sample.
        Array.Fill(depth, 0.5f, 0, width);
        Array.Fill(depth, 0.55f, width, width);
        Receiver[] receivers = Dispatch(width, height, depth);
        Assert.Multiple(() =>
        {
            for (int phase = 0; phase < Phases; phase++)
            {
                ReadOnlySpan<int> xs = phase % 2 == 0 ? [0, 3, 4] : [1, 2, 5];
                int y = phase / 2 % 2;
                for (int bx = 0; bx < xs.Length; bx++)
                {
                    int x = xs[bx];
                    Assert.That(receivers[phase * xs.Length + bx], Is.EqualTo(new Receiver(x, y, depth[y * width + x])),
                        $"Phase {phase}, block ({bx},0) must keep the nominal pixel and its depth.");
                }
            }
        });
    }

    /// <summary>Checks when the missing layer's nearest previous receiver can stand in for a new trace.</summary>
    [Test]
    public void VulkanCompactKeepsSolidNominalOnlyWithUsableMissingLayerHistory()
    {
        const int height = 4;
        const float layer = 0.125f;
        // Oct(+X) and log2(1/8) packed as depth code 385, split across B and the low six bits of A.
        Color32 fresh = new(255, 128, 129, 1);
        Patch[] patches =
        [
            new("Offscreen, not the matching left border", fresh, MotionX: -1.75f, PreviousOffsetX: -1),
            new("Blank geometry control", default),
            new("Fresh far hole", fresh, KeepNominal: true),
            new("Age one near island", fresh with { A = 65 }, KeepNominal: true, Backing: 0.0625f),
            // At +9/16 px the right texel is nearest. Material 192 expects twice the current depth (code 257).
            new("Moved, age two, changed depth", fresh with { B = 1, A = 129 }, KeepNominal: true,
                DepthCode: 192, MotionX: 0.5625f, PreviousOffsetX: 1),
            new("Expired age three", fresh with { A = 193 }),
            new("Material reset", fresh, DepthCode: 0),
            new("Zero material is not a two-stop depth drop", fresh with { A = 2 }, DepthCode: 0),
            new("Wrong normal (+Z)", fresh with { R = 128 }),
            new("Wrong previous depth", fresh, DepthCode: 192),
            new("Only the non-nearest tap matches", fresh, MotionX: 0.5625f),
            new("Nominal sky with a warm solid", fresh, Backing: 0),
        ];
        int width = 4 * patches.Length;
        float[] depth = new float[width * height];
        History history = new(depth.Length);
        for (int i = 0; i < patches.Length; i++)
        {
            Patch patch = patches[i];
            int x = 4 * i, p = 2 * width + x + 1;
            for (int y = 0; y < height; y++) Array.Fill(depth, patch.Backing, y * width + x, 4);
            depth[p] = layer;
            history.Normal[p] = new Half4(1, 0.5f, 0.5f, 0.5f);
            history.Material[p].A = patch.DepthCode;
            history.Motion[p] = new Half2(patch.MotionX / width, 0f);
            history.Geometry[p + patch.PreviousOffsetX] = patch.Packed;
        }

        Receiver[] receivers = Dispatch(width, height, depth, history);
        // Phase zero, block (2i,1): nominal (4i,3) and both mates are on the backing; (4i+1,2) alone is on the other layer.
        for (int i = 0; i < patches.Length; i++)
        {
            Patch patch = patches[i];
            Receiver expected = patch.KeepNominal ? new(4 * i, 3, patch.Backing) : new(4 * i + 1, 2, layer);
            Assert.That(receivers[width / 2 + 2 * i], Is.EqualTo(expected), patch.Label);
        }
    }

    private static Receiver[] Dispatch(int width, int height, float[] depth, History? history = null)
    {
        GPUDevice device = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.VulkanCompact, Headless = true });
        try
        {
            using RenderingSystem system = new(device, textureHeapByteCount: 2 << 20, bufferHeapByteCount: 2 << 20, uploadStagingByteCount: 64 << 10);
            using RenderContext context = new(system, uploadByteCount: 64 << 10);
            const string common = "World3DSceneData", module = "DiffuseReceiverProbe";
            using StreamReader library = new(typeof(World3DView).Assembly.GetManifestResourceStream(common + ".slang")!);
            system.Shaders.Compiler.RegisterVirtualModule(common, common + ".slang", library.ReadToEnd());
            string path = Path.Combine(TestContext.CurrentContext.TestDirectory, "Assets", "Shaders", module + ".slang");
            Shader probe = system.Shaders.GetShaderFromSource(module, path, File.ReadAllText(path), ShaderKind.Compute);

            using Texture input = Upload(Format.R32Float, depth);
            using Texture? geometry = history is null ? null : Upload(Format.Rgba8Unorm, history.Geometry);
            using Texture? motion = history is null ? null : Upload(Format.Rg16Float, history.Motion);
            using Texture? material = history is null ? null : Upload(Format.Rgba8Unorm, history.Material);
            using Texture? normal = history is null ? null : Upload(Format.Rgba16Float, history.Normal);
            int traceWidth = (width + 1) / 2, traceHeight = (height + 1) / 2;
            Receiver[] results = new Receiver[traceWidth * traceHeight * Phases];
            Array.Fill(results, new Receiver(-1, -1, -1)); // Even an unwritten sky cell must fail the bounds check.
            using var output = system.CreateBuffer<Receiver>(results);
            // FromSampled(null) is the invalid descriptor, not a material's default white texture.
            ProbeRoot root = new(output.View, GPUTextureId.FromSampled(input), GPUTextureId.FromSampled(geometry),
                GPUTextureId.FromSampled(motion), GPUTextureId.FromSampled(material), GPUTextureId.FromSampled(normal));

            system.FlushUploads();
            context.BeginFrame();
            context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Compute, Access.ShaderRead);
            using (var compute = context.BeginCompute()) compute.Dispatch(probe, root, new Extent3D((uint)traceWidth, (uint)traceHeight, Phases));
            context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Host, Access.HostRead);
            context.SubmitWithCompletion().Wait();
            output.GetData<Receiver>(results);
            return results;

            Texture Upload<T>(Format format, T[] pixels) where T : unmanaged
            {
                Texture texture = system.CreateTexture(new TextureDesc { Extent = new Extent3D((uint)width, (uint)height, 1),
                    Format = format, Usage = TextureUsage.Sampled | TextureUsage.TransferDestination });
                system.UploadTexture(texture, MemoryMarshal.AsBytes(pixels.AsSpan()));
                return texture;
            }
        }
        finally { device.Destroy(); }
    }
}
