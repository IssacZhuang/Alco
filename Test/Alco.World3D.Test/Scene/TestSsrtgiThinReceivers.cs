using System.Numerics;
using Alco.Graphics;
using NUnit.Framework;

namespace Alco.World3D.Test;

public sealed partial class TestWorld3DPhase3
{
    /// <summary>Checks the light on the backing surface, not on the silhouette of a suspended foreground wire.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_ProjectedWireDoesNotCutOffTheFloorBehindIt()
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        ConfigureSsrtgi(harness, half: true, reference: false);
        World3DScene scene = harness.Scene;
        scene.RasterGi.SsrtgiOnly = true;
        scene.RasterGi.SsrtgiMaxDistanceMeters = 32;
        scene.Lighting = scene.Lighting with { DirectionToSun = -Vector3.UnitZ, SunRadianceScale = 0, NightFloor = 0.5f, SkyExposure = 1, AmbientSaturation = 0 };
        World3DInstanceDesc floor = AddSsrtgiFloor(scene, new World3DMaterialDesc());
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = new(0, 0, 0, 1) }, out var black), Is.True);
        World3DInstanceDesc blocker = floor with { Material = black, Dynamic = true, AffectsGlobalIllumination = true };
        World3DCamera camera = LookAt(new(0, 0, 3), Vector3.Zero) with { Fov = MathF.PI / 2 };
        var open = Measure();
        // At 1 m from the eye this is exactly one raster column (64). Both probes are floor pixels, not wire pixels.
        WorldInstanceHandle wire = AddSsrtgiBox(scene, blocker, new(0.5 / 64, 0, 2 - 1.0 / 2048), new(0.49f / 64, 1.05f, 1f / 2048));
        var thin = Measure();
        Assert.That(scene.TryRemoveInstance(wire), Is.True);
        AddSsrtgiBox(scene, blocker, new(0.5 / 64, 0, 2 - 1.0 / 2048), new(6f / 64, 1.05f, 1f / 2048));
        var solid = Measure();
        double thinLoss = open.Near - thin.Near, solidLoss = open.Near - solid.Near;
        TestContext.WriteLine($"Foreground over the same floor (near, control) open={open}, wire={thin}, panel={solid}; losses {thinLoss:F2}/{solidLoss:F2} sRGB.");
        Assert.Multiple(() =>
        {
            Assert.That(open.Near, Is.GreaterThan(75));
            Assert.That(solidLoss, Is.GreaterThan(4), "A broad opaque foreground is not evidence of open space.");
            Assert.That(thinLoss, Is.LessThan(0.60 * solidLoss), "A wire must not cast the screen-space shadow of a solid panel across the backing floor.");
            Assert.That(thin.Control, Is.EqualTo(open.Control).Within(4), "Do not brighten the whole floor to compensate for the wire.");
        });

        (double Near, double Control) Measure()
        {
            scene.ResetMotionVectorHistory();
            CaptureSsrtgi(harness, output, camera, World3DLightingDebugView.GiDiffuse, 16);
            double near = 0, control = 0;
            for (int phase = 0; phase < 16; phase++)
            {
                byte[] pixels = CaptureSsrtgi(harness, output, camera, World3DLightingDebugView.GiDiffuse);
                near += AverageRegionLuma(pixels, SsrtgiSize, 51, 55, 40, 88) + AverageRegionLuma(pixels, SsrtgiSize, 74, 78, 40, 88);
                control += AverageRegionLuma(pixels, SsrtgiSize, 8, 16, 40, 88) + AverageRegionLuma(pixels, SsrtgiSize, 112, 120, 40, 88);
            }
            return (near / 32, control / 32);
        }
    }

    /// <summary>Checks four-direction half-rate GI on newly visible one-pixel receivers, their exposed backing, and a floor contact.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_HalfRateRepresentsNewThinReceiversWithoutBleeding()
    {
        const int phases = 4, top = 24, height = 16, tipOffset = 9, tipY = 32;
        const int thinPixels = height + 1;
        var full = Replay(halfRate: false);
        var half = Replay(halfRate: true);
        int[] missedRail = new int[phases], missedTip = new int[phases];
        int minFull = 255, fullDrift = 0, bleed = 0, fullReveal = 0, halfReveal = 0;
        for (int phase = 0; phase < phases; phase++)
        {
            int origin = RailX(phase);
            for (int y = top - 2; y < top + height + 2; y++)
            for (int dx = -2; dx <= tipOffset + 2; dx++)
            {
                int x = origin + dx;
                int f = Red(full.Images[phase], x, y), h = Red(half.Images[phase], x, y);
                bool rail = dx == 0 && y >= top && y < top + height;
                bool tip = dx == tipOffset && y == tipY;
                if (!rail && !tip)
                {
                    // FXAA can legitimately brighten an immediately adjacent wall pixel. Compare its own full-rate footprint.
                    bleed = Math.Max(bleed, h - f);
                    continue;
                }
                minFull = Math.Min(minFull, f);
                fullDrift = Math.Max(fullDrift, Math.Abs(f - Red(full.Images[0], RailX(0) + dx, y)));
                if (4 * h < 3 * f)
                    (rail ? missedRail : missedTip)[phase]++;
                fullReveal = Math.Max(fullReveal, Red(full.Images[phase + 1], x, y));
                halfReveal = Math.Max(halfReveal, Red(half.Images[phase + 1], x, y));
            }
        }

        // Over all four phases the default lattice traces each thin pixel once. Two phases miss the entire rail;
        // three miss the isolated tip. No neighboring default tap can reconstruct either one in those phases.
        int missed = missedRail.Sum() + missedTip.Sum(), fixedGridMissed = 2 * height + 3;
        var fFloor = Floor(full.Images);
        var hFloor = Floor(half.Images);
        double fLoss = fFloor.Open - fFloor.Contact, hLoss = hFloor.Open - hFloor.Contact;
        TestContext.WriteLine($"Thin representatives per frame (full/half): [{string.Join(",", full.Selected)}] / [{string.Join(",", half.Selected)}]; " +
            $"half total {half.Selected.Sum()} vs {thinPixels} fixed-grid. Missed (<75% of own full sRGB) rail [{string.Join(",", missedRail)}], " +
            $"tip [{string.Join(",", missedTip)}]; recovered {phases * thinPixels - missed}/{phases * thinPixels}, net {fixedGridMissed - missed} vs fixed-grid.");
        TestContext.WriteLine($"Full thin min/phase drift {minFull}/{fullDrift}; max adjacent excess {bleed}, first revealed wall full/half {fullReveal}/{halfReveal}. " +
            $"Mean floor (open, contact) full={fFloor}, half={hFloor}; contact loss {fLoss:F2}/{hLoss:F2} sRGB codes.");
        Assert.Multiple(() =>
        {
            Assert.That(full.Selected, Is.All.EqualTo(thinPixels), "The full-rate work delta must independently verify the authored one-pixel raster.");
            Assert.That(minFull, Is.GreaterThan(50), "Every reference rail and tip pixel must receive visible diffuse GI.");
            Assert.That(fullDrift, Is.LessThanOrEqualTo(4), "A phase-dependent full-rate signal would confound selection with angular noise.");
            Assert.That(half.Selected, Is.All.InRange(0, height / 2 + 1), "Each occupied 2x2 block can supply at most one actual receiver.");
            Assert.That(half.Selected.Sum(), Is.GreaterThan(thinPixels), "Some thin receivers must be traced even when the fixed grid would miss them.");
            Assert.That(missedRail.Sum(), Is.LessThanOrEqualTo(height), "Recover at least three quarters of the newly visible rail pixel-frames.");
            Assert.That(missedTip.Sum(), Is.LessThan(3), "Recover the isolated tip in more than its single default phase.");
            Assert.That(bleed, Is.LessThanOrEqualTo(8), "Do not buy thin coverage by lighting adjacent backing pixels.");
            Assert.That(Math.Max(fullReveal, halfReveal), Is.LessThanOrEqualTo(2), "The first exposed wall frame must not retain the previous thin receiver.");
            Assert.That(fLoss, Is.GreaterThan(6), "Full-rate diffuse must actually resolve a local contact shadow.");
            Assert.That(hFloor.Open, Is.EqualTo(fFloor.Open).Within(5), "The matched open floor must retain its exposure.");
            Assert.That(hLoss, Is.EqualTo(fLoss).Within(Math.Max(3, 0.45 * fLoss)), "Half rate must preserve the near-wall diffuse loss.");
        });

        // Both locations have the same 2x2 and alternating-block parity but disjoint reconstruction footprints.
        static int RailX(int phase) => (phase & 1) == 0 ? 32 : 64;
        static int Red(byte[] pixels, int x, int y) => pixels[4 * (y * SsrtgiSize + x)];
        static (double Open, double Contact) Floor(byte[][] frames) => (
            frames.Take(phases).Average(p => AverageRegionLuma(p, SsrtgiSize, 24, 42, 97, 102)),
            frames.Take(phases).Average(p => AverageRegionLuma(p, SsrtgiSize, 86, 104, 97, 102)));

        static (byte[][] Images, int[] Selected) Replay(bool halfRate)
        {
            using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
            using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
            ConfigureSsrtgi(harness, half: halfRate, reference: false); // Four directions at BOTH rates.
            World3DScene scene = harness.Scene;
            scene.RasterGi.SsrtgiOnly = scene.RasterGi.SsrtgiWorkDiagnostics = true;
            scene.RasterGi.SsrtgiMaxDistanceMeters = 1;
            scene.LightingDebugView = World3DLightingDebugView.GiDiffuse;
            // Constant upper sky, no direct light or emitters. Every open direction on the near face is clear,
            // so the analytic unoccluded diffuse is independent of which four directions were sampled.
            scene.Lighting = scene.Lighting with { DirectionToSun = -Vector3.UnitZ, SunRadianceScale = 0, NightFloor = 0.5f, SkyExposure = 1, AmbientSaturation = 0 };
            World3DInstanceDesc floor = AddSsrtgiFloor(scene, new World3DMaterialDesc());
            // Same material and -X face normal as the rail. At 64 m a pixel is 1 m wide: a 1 m screen-only
            // range is below the screening footprint, so this real receiver returns zero diffuse (not sky).
            AddSsrtgiBox(scene, floor, new(64.125, 0, s_ssrtgiCamera.Eye.Z), new(0.125f, 65, 65));
            Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = new(0, 0, 0, 1) }, out var black), Is.True);
            AddSsrtgiBox(scene, floor with { Material = black, AffectsGlobalIllumination = true, Dynamic = true },
                new(2.125, 1.25, 0.75), new(0.125f, 1.25f, 0.75f)); // Floor/wall seam at row 94.4, right side only.

            for (int i = 0; i < phases; i++) harness.SubmitFrame(output, s_ssrtgiCamera); // Residency and contact history.
            int[] backingOnly = new int[phases], selected = new int[phases];
            for (int phase = 0; phase < phases; phase++) backingOnly[phase] = CountScreenReceivers();
            byte[][] images = new byte[phases + 1][];
            for (int phase = 0; phase < phases; phase++)
            {
                int x = RailX(phase);
                WorldInstanceHandle rail = AddStrip(x, top, height), tip = AddStrip(x + tipOffset, tipY, 1);
                // Only the near pixels can add screen receivers to the same-phase backing-only count.
                selected[phase] = CountScreenReceivers() - backingOnly[phase];
                images[phase] = ReadPixels(harness.System, output, SsrtgiSize);
                // Fresh instances next frame: no valid rail history can fill holes; the wall keeps its real history.
                Assert.That(scene.TryRemoveInstance(rail), Is.True);
                Assert.That(scene.TryRemoveInstance(tip), Is.True);
            }
            images[^1] = CaptureSsrtgi(harness, output, s_ssrtgiCamera, World3DLightingDebugView.GiDiffuse);
            Assert.That(scene.LastRecordedMotionHistoryValid, Is.True);
            return (images, selected);

            int CountScreenReceivers()
            {
                World3DSsrtgiWork work = SubmitSsrtgiWork(harness, output, 4);
                int side = halfRate ? SsrtgiSize / 2 : SsrtgiSize;
                Assert.That(work.Receivers, Is.EqualTo((uint)(side * side)), "The opaque backing fills every trace cell at the fixed rate.");
                Assert.That(scene.LastRecordedMotionHistoryValid, Is.True, "Reveals must not use a camera-history reset.");
                return (int)work.ScreenReceivers;
            }

            WorldInstanceHandle AddStrip(int x, int y, int rows)
            {
                // Project the existing box's front face at 1 m onto exact pixel boundaries. The back face shifts <0.1 pixel.
                const float pixel = 2f / SsrtgiSize, halfDepth = 1f / 2048;
                return AddSsrtgiBox(scene, floor, new(1 + halfDepth, (x + 0.5) * pixel - 1, s_ssrtgiCamera.Eye.Z + 1 - (y + rows * 0.5) * pixel),
                    new(halfDepth, pixel / 2, rows * pixel / 2));
            }
        }
    }
}
