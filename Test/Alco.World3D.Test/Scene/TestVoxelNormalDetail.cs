using System.Numerics;
using Alco.Graphics;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

public sealed partial class TestWorld3DPhase3
{
    /// <summary>Checks normal-map contrast, temporal stability and flat-wall brightness under indirect light at both trace resolutions.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiRetainsResolvableNormalMapContrast()
    {
        const int size = 100, period = 10;
        const int left = 10, right = 90, patternTop = 30, patternBottom = 90;
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(size, size);
        Assert.That(harness.System.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        World3DScene scene = harness.Scene;
        scene.Occlusion.Enabled = scene.Shadows.Enabled = false;
        scene.RasterGi.Resolution = 32;
        scene.RasterGi.StaticBrickPoolCapacity = 256;
        scene.RasterGi.DynamicLevelCount = 0;
        scene.RasterGi.IndirectSpecularIntensity = 0;

        // Constant bright upper hemisphere, black ground. No sun, local lights, emitter, or voxelized blocker.
        World3DLighting sky = new()
        {
            DirectionToSun = -Vector3.UnitZ, SunIntensity = 0, SunRadianceScale = 0, AmbientFloor = 0,
            NightFloor = 1, AmbientSaturation = 0, StarIntensity = 0, SunDiscBrightness = 0,
        };
        World3DCamera camera = new(default, Quaternion.Identity, MathF.PI / 2, 0.125f);
        // At 4 m, this 8 m face fills the square viewport. Each normal texel maps to one screen row;
        // the top 20 rows are flat, then smooth corrugations alternate skyward/groundward every five pixels.
        byte[] rg = new byte[size * 2];
        for (int y = 0; y < size; y++)
        {
            float up = y < 20 ? 0 : 0.16f * MathF.Sin(MathF.Tau * (y + 0.5f) / period);
            rg[2 * y] = 128;
            rg[2 * y + 1] = (byte)MathF.Round(127.5f * (1 - up)); // Bitangent is -Z.
        }
        Assert.That(scene.TryCreateTexture(new TextureDesc { Extent = new Extent3D(1, size, 1), Format = Format.Rg8Unorm }, rg, out var normal), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            BaseColor = new Vector4(0.5f, 0.5f, 0.5f, 1), NormalTexture = normal, Sampler = World3DMaterialSampler.LinearClamp,
        }, out var wall), Is.True);
        Assert.That(scene.TryAttachSector(out var sector), Is.True);
        Assert.That(scene.TryRegisterGeometry(new Vector3(0, -1, -1), new Vector3(0, 1, 1), out var quad), Is.True);
        Assert.That(scene.TryQueueGeometryLod(quad, 0, [Vertex(0, 1), Vertex(0, 0), Vertex(1, 0), Vertex(1, 1)], [0, 1, 2, 0, 2, 3]), Is.True);
        Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, quad, wall, TransformAt(4, 0, 0, 4), AffectsGlobalIllumination: false), out _), Is.True);

        var full = Measure(false, out double fullDeltaRms);
        var half = Measure(true, out double halfDeltaRms);
        Assert.Multiple(() =>
        {
            Assert.That(halfDeltaRms, Is.LessThanOrEqualTo(fullDeltaRms + 1.5),
                $"Corrugated wall, per-pixel frame-to-frame luma RMS: full {fullDeltaRms:F3}, half {halfDeltaRms:F3} sRGB codes.");
            for (int phase = 0; phase < 4; phase++)
            {
                var f = full[phase];
                var h = half[phase];
                string probe = $"Phase {phase}, full/half: flat {f.Flat:F1}/{h.Flat:F1}, corrugated mean {f.PatternMean:F1}/{h.PatternMean:F1}, skyward minus groundward {f.Contrast:F1}/{h.Contrast:F1} (sRGB codes).";
                Assert.That(f.Flat, Is.InRange(20.0, 230.0), probe);
                Assert.That(h.Flat, Is.EqualTo(f.Flat).Within(4.0), probe);
                Assert.That(h.PatternMean, Is.EqualTo(f.PatternMean).Within(4.0), probe);
                Assert.That(f.Contrast, Is.GreaterThan(8.0), "The full-resolution control must resolve the authored slopes. " + probe);
                // Five half-resolution samples per period; allow substantial filtering, but not a mostly flat wall.
                Assert.That(h.Contrast, Is.InRange(0.60 * f.Contrast, 1.40 * f.Contrast), probe);
            }
        });

        static VertexPBR Vertex(float u, float v) => new(new Vector3(0, 2 * u - 1, 1 - 2 * v),
            -Vector3.UnitX, new Vector2(u, v), new Vector4(Vector3.UnitY, 1));

        (double Flat, double PatternMean, double Contrast)[] Measure(bool halfResolution, out double deltaRms)
        {
            scene.RasterGi.HalfResolutionTrace = halfResolution;
            scene.Lighting = sky;
            // Exposure drift from reapplying a normal gain to history can take several phase cycles to appear.
            for (int i = 0; i < 32; i++) harness.SubmitFrame(output, camera);
            Assert.That(scene.LastRecordedRasterGi.Enabled, Is.True);
            var result = new (double Flat, double PatternMean, double Contrast)[4];
            byte[]? previous = null;
            double sumSquared = 0;
            for (int phase = 0; phase < result.Length; phase++)
            {
                harness.SubmitFrame(output, camera);
                byte[] px = ReadPixels(harness.System, output, size);
                if (previous != null) sumSquared += SquaredLumaDeltas(previous, px);
                previous = px;
                double Mean(int y0, int y1) => AverageRegionLuma(px, size, left, right, y0, y1);
                double contrast = 0;
                for (int y = patternTop; y < patternBottom; y += period)
                    contrast += Mean(y, y + period / 2) - Mean(y + period / 2, y + period);
                result[phase] = (Mean(5, 15), Mean(patternTop, patternBottom), contrast / ((patternBottom - patternTop) / period));
            }
            deltaRms = Math.Sqrt(sumSquared / ((result.Length - 1) * (right - left) * (patternBottom - patternTop)));

            // Same rasterization, with all incident light removed. Reset history to isolate this exposure.
            scene.Lighting = sky with { SkyExposure = 0 };
            scene.ResetMotionVectorHistory();
            harness.SubmitFrame(output, camera);
            Assert.That(MaxChannel(ReadPixels(harness.System, output, size)), Is.LessThanOrEqualTo(1), $"Black environment, half={halfResolution}.");
            return result;
        }

        // Square each pixel's change before averaging: opposite fluctuations cancel in the region mean.
        static double SquaredLumaDeltas(byte[] a, byte[] b)
        {
            double sum = 0;
            for (int y = patternTop; y < patternBottom; y++)
            for (int x = left; x < right; x++)
            {
                int i = 4 * (y * size + x);
                double delta = 0.2126 * (b[i] - a[i]) + 0.7152 * (b[i + 1] - a[i + 1]) + 0.0722 * (b[i + 2] - a[i + 2]);
                sum += delta * delta;
            }
            return sum;
        }
    }
}
