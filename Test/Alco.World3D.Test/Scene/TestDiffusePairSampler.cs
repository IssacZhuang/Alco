using System.Numerics;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Measures the production screen GI directions on consecutive frames and on actual half-rate receiver visits.</summary>
[TestFixture, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
public sealed class TestDiffusePairSampler
{
    private const int Frames = 1024, Width = 4, Height = 2;
    private readonly record struct ProbeRoot(GPUBufferView Output, uint Rays);
    private const string Probe = """
        #language slang 2025
        module DiffusePairProbe;
        import Core;
        import World3DSceneData;
        import World3DRasterGiTrace;

        [GPURoot]
        public struct ProbeRoot { public GPUBufferView Output; public uint Rays; };

        [shader("compute")]
        [numthreads(4, 2, 1)]
        public void csMain(uint3 id : SV_DispatchThreadID)
        {
            ProbeRoot root = gpu_load_root<ProbeRoot>();
            uint2 cell = uint2(10u, 22u) + id.xy;
            float2 phase = diffuseScreenPhase(cell, id.z, float2(float(id.x) / 3.0, float(id.y)));
            uint2 receiver = voxel_trace_coord_to_full_pixel(cell, id.z, 1u, uint2(64u));
            uint first = ((id.z * 2u + id.y) * 4u + id.x) * root.Rays;
            for (uint i = 0u; i < root.Rays; ++i)
            {
                float3 dir = sampleDiffusePair(i, root.Rays, phase, float3(0,0,1), float3(1,0,0), float3(0,1,0));
                gpu_store(root.Output, first + i, float4(dir, float(world3d_receiver_offset(receiver))));
            }
        }
        """;

    /// <summary>Checks joint cosine-disk coverage and accumulated response to a localized emitter with black surroundings.</summary>
    /// <param name="rays">The normal or reference direction budget.</param>
    [TestCase(4), TestCase(8)]
    public void VulkanCompactDiffusePairSamplerCoversEachReceiver(int rays)
    {
        // Cosine-weighted directions are uniform in (azimuth turns, squared disk radius).
        const double azLo = 0.073, azHi = 0.367, r2Lo = 0.337, r2Hi = 0.796;
        const double integral = (azHi - azLo) * (r2Hi - r2Lo);
        double alpha = 1 - Math.Exp(-8.0 / 60); // Fixed EMA on valid visits; no renderer history or neighborhood fallback.
        const int warmup = 32;
        int rings = 2 * rays, bins = 8 * rings; // Four radial strata in each equal-area annulus, eight azimuth sectors.
        Vector4[] samples = Dispatch(rays);
        int[] spatialMasks = new int[Frames * (Width / 2)];
        double worstBias = 0, worstRmse = 0, worstRadialMoment = 0;
        for (int cell = 0; cell < Width * Height; ++cell)
        {
            int[] consecutiveBins = new int[bins], receiverBins = new int[4 * bins], visits = new int[4];
            double[] sums = new double[4], history = new double[4], squaredError = new double[4];
            Vector2[] withinMin = [Vector2.One, Vector2.One, Vector2.One, Vector2.One], withinMax = new Vector2[4];
            int phaseMask = 0;
            for (int frame = 0; frame < Frames; ++frame)
            {
                int first = (frame * Width * Height + cell) * rays;
                int owner = (int)samples[first].W; // Local full-resolution pixel returned by the production lattice.
                int hits = 0;
                double radiusSum = 0;
                for (int i = 0; i < rays; ++i)
                {
                    Vector4 d = samples[first + i];
                    double turns = Math.Atan2(d.Y, d.X) / Math.Tau;
                    if (turns < 0) ++turns;
                    double r2 = (double)d.X * d.X + (double)d.Y * d.Y;
                    if (!(r2 < 1 && d.Z > 0 && Math.Abs(r2 + d.Z * d.Z - 1) < 1e-5))
                        Assert.Fail($"Invalid hemisphere ray {i} of cell {cell}, frame {frame}: {d}");
                    int az = (int)(turns * 8), ring = (int)(r2 * rings);
                    int bin = 8 * ring + az;
                    ++consecutiveBins[bin];
                    ++receiverBins[owner * bins + bin];
                    if (i == 0) // First ray lies in the inner annulus and the positive half turn.
                    {
                        int quarters = (1 << az) | (16 << ring);
                        phaseMask |= quarters;
                        spatialMasks[frame * (Width / 2) + cell % Width / 2] |= quarters;
                    }
                    if (az == 0 && ring == 0)
                    {
                        Vector2 within = new((float)(turns * 8), (float)(r2 * rings));
                        withinMin[owner] = Vector2.Min(withinMin[owner], within);
                        withinMax[owner] = Vector2.Max(withinMax[owner], within);
                    }
                    if (turns >= azLo && turns < azHi && r2 >= r2Lo && r2 < r2Hi) ++hits;
                    radiusSum += r2;
                }
                worstRadialMoment = Math.Max(worstRadialMoment, Math.Abs(radiusSum / rays - 0.5));
                double estimate = (double)hits / rays;
                sums[owner] += estimate;
                history[owner] += alpha * (estimate - history[owner]);
                if (++visits[owner] > warmup) squaredError[owner] += Math.Pow(history[owner] - integral, 2);

                if ((frame & 3) == 3)
                {
                    Assert.That(phaseMask, Is.EqualTo(255), $"Cell {cell} reused directions in the four phases ending at {frame}.");
                    phaseMask = 0;
                }
                if ((frame & 15) == 15)
                {
                    // Full rate, or a single isolated pixel representing the half cell on every phase.
                    Assert.That(consecutiveBins, Is.All.EqualTo(1), $"Every-frame joint bins, cell {cell}, frames {frame - 15}..{frame}.");
                    Array.Clear(consecutiveBins);
                }
                if ((frame & 63) == 63)
                {
                    // Each nominal full pixel was visited 16 times. Equal marginals alone can still leave entire wedges black.
                    Assert.That(receiverBins, Is.All.EqualTo(1), $"Stride-four joint bins by receiver, cell {cell}, frames {frame - 63}..{frame}.");
                    Array.Clear(receiverBins);
                }
            }
            for (int owner = 0; owner < 4; ++owner)
            {
                Vector2 spread = withinMax[owner] - withinMin[owner];
                Assert.That(Math.Min(spread.X, spread.Y), Is.GreaterThan(0.45), $"Frozen sub-stratum in cell {cell}, receiver {owner}.");
                worstBias = Math.Max(worstBias, Math.Abs(sums[owner] / visits[owner] - integral));
                worstRmse = Math.Max(worstRmse, Math.Sqrt(squaredError[owner] / (visits[owner] - warmup)));
            }
        }
        TestContext.WriteLine($"{rays} rays, analytic sector integral {integral:F5}, worst receiver bias {worstBias:F5}, accumulated RMSE {worstRmse:F5}.");
        Assert.That(spatialMasks, Is.All.EqualTo(255), "Each 2x2 tile must retain all four angular and radial quarters on each frame.");
        Assert.That(worstRadialMoment, Is.LessThan(1e-5), "A radial gradient should not flicker even before accumulation.");
        Assert.That(worstBias, Is.LessThan(0.02));
        Assert.That(worstRmse, Is.LessThan(rays == 4 ? 0.045 : 0.033));
    }

    private static Vector4[] Dispatch(int rays)
    {
        GPUDevice device = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.VulkanCompact, Headless = true });
        try
        {
            using RenderingSystem system = new(device, textureHeapByteCount: 2 << 20, bufferHeapByteCount: 4 << 20, uploadStagingByteCount: 64 << 10);
            using RenderContext context = new(system, uploadByteCount: 64 << 10);
            foreach (string module in new[] { "World3DSceneData", "World3DAtmosphere", "World3DScreenTrace", "World3DShadowSample", "World3DVoxelCommon", "World3DRasterGiTrace" })
            {
                string file = module + ".slang";
                using StreamReader library = new(typeof(World3DScene).Assembly.GetManifestResourceStream(file)!);
                system.Shaders.Compiler.RegisterVirtualModule(module, file, library.ReadToEnd());
            }
            Shader probe = system.Shaders.GetShaderFromSource("DiffusePairProbe", "DiffusePairProbe.slang", Probe, ShaderKind.Compute);
            Vector4[] samples = new Vector4[Width * Height * Frames * rays];
            using var output = system.CreateBuffer<Vector4>(samples);
            ProbeRoot root = new(output.View, (uint)rays);
            context.BeginFrame();
            using (var compute = context.BeginCompute()) compute.Dispatch(probe, root, new Extent3D(1, 1, Frames));
            context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Host, Access.HostRead);
            context.SubmitWithCompletion().Wait();
            output.GetData<Vector4>(samples);
            return samples;
        }
        finally { device.Destroy(); }
    }
}
