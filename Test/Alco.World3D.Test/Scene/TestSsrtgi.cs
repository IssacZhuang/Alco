using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Alco.Graphics;
using NUnit.Framework;

namespace Alco.World3D.Test;

public sealed partial class TestWorld3DPhase3
{
    private const int SsrtgiSize = 128;
    private static readonly World3DCamera s_ssrtgiCamera = new(new(0, 0, 0.95), Quaternion.Identity, MathF.PI / 2, 0.1f);
    private static readonly (int X0, int X1, int Y0, int Y1) s_ssrtgiShelfPatch = (44, 84, 40, 48);

    /// <summary>Checks the named readback fields against the twenty consecutive GPU counter slots.</summary>
    [Test, Category("NoGPU")]
    public void NoGpuSsrtgiWork_MatchesCounterBufferLayout()
    {
        uint[] slots = Enumerable.Range(1, 20).Select(i => (uint)i).ToArray();
        Assert.That(Unsafe.SizeOf<World3DSsrtgiWork>(), Is.EqualTo(slots.Length * sizeof(uint)));
        var work = MemoryMarshal.Read<World3DSsrtgiWork>(MemoryMarshal.AsBytes(slots.AsSpan()));
        uint[] decoded =
        [
            work.Receivers, work.ScreenReceivers, work.HemisphereRejected, work.MarchedRays, work.FullSurfaceHits,
            work.PartialSurfaceHits, work.IneligibleSurfaceHits, work.FrustumExits, work.BudgetExits, work.SkyProofs,
            work.SkyHits, work.HiZLoads, work.DepthLoads, work.PlaneTests, work.ScreenFallbackCones, work.DirectVoxelCones,
            work.ClearRays, work.InvalidRays, work.OccludedRays, work.CellAdvances,
        ];
        Assert.That(decoded, Is.EqualTo(slots));
    }

    /// <summary>Checks opt-in, submission lifetime, and four-direction Only work without requiring a coverage view.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_WorkRequiresAnOptedInSubmission()
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        ConfigureSsrtgi(harness, reference: false);
        World3DScene scene = harness.Scene;
        var gi = scene.RasterGi;
        gi.SsrtgiOnly = true;
        // Tilt the shading normal toward +X without tilting the floor. Both below-horizon directions
        // and verified sky are now common, and neither may count as an unresolved voxel fallback.
        Assert.That(scene.TryCreateTexture(new TextureDesc { Extent = new(1, 1, 1), Format = Format.Rg8Unorm },
            [240, 128], out var tilted), Is.True);
        AddSsrtgiFloor(scene, new World3DMaterialDesc { NormalTexture = tilted });
        Assert.That(gi.SsrtgiWorkDiagnostics, Is.False);
        scene.LightingDebugView = World3DLightingDebugView.SsrtgiCoverage;
        harness.SubmitFrame(output, s_ssrtgiCamera); // Make the floor resident.
        harness.SubmitFrame(output, s_ssrtgiCamera);
        Assert.That(scene.TryReadSsrtgiCoverage(out float weight), Is.True);
        Assert.That(weight, Is.Positive);
        Assert.That(scene.TryReadSsrtgiWork(out _), Is.False, "Coverage must not enable work collection.");

        gi.SsrtgiWorkDiagnostics = true;
        scene.LightingDebugView = World3DLightingDebugView.None;
        harness.RecordFrame(output, s_ssrtgiCamera);
        Assert.That(scene.TryReadSsrtgiWork(out _), Is.False, "Recording is not submission.");
        harness.Context.DiscardFrame();
        Assert.That(scene.TryReadSsrtgiWork(out _), Is.False, "A discarded trace cannot publish counters.");
        World3DSsrtgiWork work = SubmitSsrtgiWork(harness, output, 4);
        Assert.That(scene.TryReadSsrtgiCoverage(out _), Is.False, "Work collection must not enable the coverage view.");
        Assert.That(work.Receivers, Is.InRange(1u, (uint)(SsrtgiSize * SsrtgiSize - 1)), "Sky pixels are not receivers.");
        Assert.That(work.HemisphereRejected, Is.Positive);
        Assert.That(work.SkyHits, Is.Positive);
        Assert.That(work.FrustumExits, Is.Positive);
        Assert.That(work.ScreenFallbackCones, Is.Zero, "Even a real frustum miss cannot run a voxel cone in Only.");
        Assert.That(work.DirectVoxelCones, Is.Zero);

        gi.SsrtgiWorkDiagnostics = false;
        harness.SubmitFrame(output, s_ssrtgiCamera);
        Assert.That(scene.TryReadSsrtgiWork(out _), Is.False, "Do not return stale work from the last diagnostic frame.");
    }

    /// <summary>Checks eight-direction Hybrid cone calls, including fractional black hits, rejected sources, and bypassed screen tracing.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_HybridWorkCountsConeCallsNotUncoveredWeight()
    {
        const uint directions = 8;
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        ConfigureSsrtgi(harness, reference: true);
        World3DScene scene = harness.Scene;
        WorldInstanceHandle wall = BuildSsrtgiCorner(scene, Vector3.Zero, dynamicWall: true);
        var gi = scene.RasterGi;
        gi.SsrtgiOnly = false;
        gi.SsrtgiWorkDiagnostics = true;
        scene.LightingDebugView = World3DLightingDebugView.SsrtgiCoverage;
        harness.SubmitFrame(output, s_ssrtgiCamera);
        World3DSsrtgiWork hit = SubmitSsrtgiWork(harness, output, directions);
        Assert.That(scene.TryReadSsrtgiCoverage(out float weight), Is.True);
        Assert.That(hit.Receivers, Is.EqualTo((uint)(SsrtgiSize * SsrtgiSize)), "The floor and wall fill this one full-rate frame.");
        Assert.That(hit.ScreenReceivers, Is.EqualTo(hit.Receivers), "The nearby corner is entirely within screening range.");
        Assert.That(hit.InvalidRays, Is.Positive, "Biasing the front wall toward the eye puts its outermost rays outside the frustum before marching.");
        Assert.That(hit.FullSurfaceHits, Is.Positive, "A fully supported black surface is a hit.");
        Assert.That(hit.PartialSurfaceHits, Is.Positive, "Grazing/edge hits must retain their partial confidence.");
        Assert.That(hit.HiZLoads, Is.Positive);
        Assert.That(hit.DepthLoads, Is.Positive);
        Assert.That(hit.PlaneTests, Is.Positive);
        Assert.That(hit.CellAdvances, Is.Positive);
        Assert.That(hit.DirectVoxelCones, Is.Zero);

        uint fullyResolved = hit.FullSurfaceHits + hit.HemisphereRejected + hit.SkyHits;
        uint attempted = hit.ScreenReceivers * directions;
        Assert.That(hit.ScreenFallbackCones, Is.EqualTo(attempted - fullyResolved), "Each partial hit still invokes one diffuse cone.");
        double resolvedWeightInRays = (double)weight * attempted;
        Assert.That(resolvedWeightInRays, Is.GreaterThan(fullyResolved).And.LessThan(fullyResolved + hit.PartialSurfaceHits),
            $"Coverage sums fractional weights; it is not the fraction of avoided calls. weight={weight:R}, work={hit}");

        // The floor already opts out as a source. Opt out the wall without changing any depth or normals.
        Assert.That(scene.TryGetInstance(wall, out var desc), Is.True);
        Assert.That(scene.TryUpdateInstance(wall, desc with { AffectsGlobalIllumination = false }), Is.True);
        World3DSsrtgiWork excluded = SubmitSsrtgiWork(harness, output, directions);
        Assert.That(scene.TryReadSsrtgiCoverage(out float excludedWeight), Is.True);
        Assert.That(excludedWeight, Is.Zero);
        Assert.That(excluded.FullSurfaceHits + excluded.PartialSurfaceHits, Is.Zero);
        Assert.That(excluded.IneligibleSurfaceHits, Is.Positive, "Rejected surfaces must not be reclassified as partial hits.");
        Assert.That(excluded.ScreenFallbackCones, Is.EqualTo(attempted), "Zero coverage coexists with real traversal and fallback work.");

        var direct = new World3DSsrtgiWork { Receivers = hit.Receivers, DirectVoxelCones = 5u * hit.Receivers };
        gi.SsrtgiEnabled = false;
        Assert.That(SubmitSsrtgiWork(harness, output, directions), Is.EqualTo(direct), "Legacy diffuse traces five direct cones per receiver.");
        gi.SsrtgiEnabled = true;
        gi.SsrtgiMaxDistanceMeters = 0.05f; // Less than eight pixel footprints even on the nearest floor.
        Assert.That(SubmitSsrtgiWork(harness, output, directions), Is.EqualTo(direct), "Screened-out receivers have no marcher loads or screen fallback calls.");
    }

    /// <summary>Checks screen-only emissive color transfer to a different, non-emitting surface with no other Hi-Z consumer.</summary>
    [TestCase(false, false), TestCase(true, true), NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_VisibleEmitterColorsReceiverWithoutVoxelOrSsr(bool half, bool reference)
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        World3DScene scene = harness.Scene;
        ConfigureSsrtgi(harness, half, reference);
        // Dynamic wall + zero dynamic voxel levels: the legacy voxel tracer cannot see this emitter.
        WorldInstanceHandle emitter = BuildSsrtgiCorner(scene, new Vector3(0.65f, 0, 0), dynamicWall: true);
        var gi = scene.RasterGi;
        gi.SsrtgiEnabled = false;
        byte[] fused = Capture(World3DLightingDebugView.None, 2);
        Assert.That(SsrtgiWall(fused).R, Is.GreaterThan(50), "The source itself remains visible in the fused path.");
        Assert.That(SsrtgiFloor(fused).R, Is.LessThanOrEqualTo(1), "Without screen tracing the white floor must be unlit.");

        gi.SsrtgiEnabled = true;
        gi.SsrtgiOnly = true;
        var diffuse = SsrtgiFloor(Capture(World3DLightingDebugView.GiDiffuse, 4));
        Assert.That(diffuse.R, Is.GreaterThan(Math.Max(diffuse.G, diffuse.B) + 12), $"Only screen diffuse can tint this floor: {diffuse}.");
        var final = SsrtgiFloor(Capture(World3DLightingDebugView.None));
        Assert.That(final.R, Is.GreaterThan(Math.Max(final.G, final.B) + 10), $"The screen bounce must also reach final composition: {final}.");
        Assert.That(scene.LastRecordedSsr.Enabled || scene.LastRecordedForward.Enabled || scene.LastRecordedOcclusion.Enabled, Is.False);
        var coverage = SsrtgiFloor(Capture(World3DLightingDebugView.SsrtgiCoverage));
        Assert.That(scene.TryReadSsrtgiCoverage(out float weight), Is.True);
        Assert.That(weight, Is.InRange(0.001f, 1f));
        Assert.That(coverage.R, Is.GreaterThan(10), $"Expected geometric hits on the floor, not merely on the source: {coverage}.");
        Assert.That(coverage.G, Is.EqualTo(coverage.R).Within(2));
        Assert.That(coverage.B, Is.EqualTo(coverage.R).Within(2));

        // This changes source eligibility only. The wall is still drawn and still emissive.
        Assert.That(scene.TryGetInstance(emitter, out var wall), Is.True);
        Assert.That(scene.TryUpdateInstance(emitter, wall with { AffectsGlobalIllumination = false }), Is.True);
        var excluded = SsrtgiFloor(Capture(World3DLightingDebugView.GiRawDiffuseTrace));
        Assert.That(excluded.R, Is.LessThanOrEqualTo(1), $"Ineligible wall still fed screen radiance: {excluded}.");
        Capture(World3DLightingDebugView.SsrtgiCoverage);
        Assert.That(scene.TryReadSsrtgiCoverage(out float excludedWeight), Is.True);
        Assert.That(excludedWeight, Is.Zero, "Both visible surfaces now opt out as sources, but are still receivers.");
        Assert.That(SsrtgiWall(Capture(World3DLightingDebugView.None)).R, Is.EqualTo(SsrtgiWall(fused).R).Within(2));

        byte[] Capture(World3DLightingDebugView view, int frames = 1) => CaptureSsrtgi(harness, output, s_ssrtgiCamera, view, frames);
    }

    /// <summary>Checks that a sky-lit, non-emitting floor transfers its paint color to the white underside of a shelf.</summary>
    [TestCase(true), TestCase(false), NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_SkyLitDiffusePaintColorsAnotherSurface(bool only)
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        ConfigureSsrtgi(harness);
        World3DScene scene = harness.Scene;
        scene.RasterGi.SsrtgiOnly = only;
        WorldMaterialHandle paint = BuildSsrtgiPaintScene(scene);
        var dark = SsrtgiShelf(Capture(World3DLightingDebugView.GiDiffuse, 4));

        EnableSsrtgiDaylight(scene);
        var red = SsrtgiShelf(Capture(World3DLightingDebugView.GiDiffuse, 12));
        byte[] redFinal = Capture(World3DLightingDebugView.None);
        var floor = SsrtgiFloor(redFinal);

        // Change only diffuse reflectance. Depth, exposure, hemisphere visibility and both normals stay fixed.
        Assert.That(scene.TryUpdateMaterial(paint, new World3DMaterialDesc { BaseColor = new(0, 1, 0, 1) }), Is.True);
        scene.ResetMotionVectorHistory(); // Compare converged states, not retention of the old paint.
        var green = SsrtgiShelf(Capture(World3DLightingDebugView.GiDiffuse, 12));
        byte[] greenFinal = Capture(World3DLightingDebugView.None);
        var redShelf = SsrtgiShelf(redFinal);
        var greenShelf = SsrtgiShelf(greenFinal);

        // Keep the sky bright but make every floor hit absorbing. The -Z receiver cannot see the upper sky directly.
        Assert.That(scene.TryUpdateMaterial(paint, new World3DMaterialDesc { BaseColor = new(0, 0, 0, 1) }), Is.True);
        scene.ResetMotionVectorHistory();
        var black = SsrtgiShelf(Capture(World3DLightingDebugView.GiDiffuse, 12));
        TestContext.WriteLine($"Only={only}, mean sRGB: floor={floor}; shelf diffuse dark={dark}, red={red}, green={green}, black={black}; " +
            $"shelf final red={redShelf}, green={greenShelf}; diffuse paint deltas R={red.R - green.R:F2}, G={green.G - red.G:F2}.");
        Assert.Multiple(() =>
        {
            Assert.That(Math.Max(dark.R, Math.Max(dark.G, dark.B)), Is.LessThanOrEqualTo(1), "Paint alone must not emit light.");
            Assert.That(floor.R, Is.GreaterThan(Math.Max(floor.G, floor.B) + 20), $"The sky must actually light the red floor: {floor}.");
            Assert.That(red.R, Is.GreaterThan(green.R + 12), $"Incident red on the shelf did not follow the red floor: red={red}, green={green}.");
            Assert.That(green.G, Is.GreaterThan(red.G + 12), $"Incident green did not follow the green floor: red={red}, green={green}.");
            Assert.That(redShelf.R, Is.GreaterThan(greenShelf.R + 10), $"Red transfer was lost in final lighting: red={redShelf}, green={greenShelf}.");
            Assert.That(greenShelf.G, Is.GreaterThan(redShelf.G + 10), $"Green transfer was lost in final lighting: red={redShelf}, green={greenShelf}.");
            Assert.That(Math.Max(black.R, Math.Max(black.G, black.B)), Is.LessThan(2 + 0.25 * Math.Min(red.R, green.G)),
                $"A black first hit must not inherit the environment behind it: black={black}, red={red}, green={green}.");
        });

        byte[] Capture(World3DLightingDebugView view, int frames = 1) => CaptureSsrtgi(harness, output, s_ssrtgiCamera, view, frames);
    }

    /// <summary>Checks that contact with a black wall and then an overhead cover occlude the sky on the same floor, locally.</summary>
    [TestCase(true), TestCase(false), NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_VisibleContactAndCoverReduceAmbientVisibility(bool only)
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        ConfigureSsrtgi(harness);
        World3DScene scene = harness.Scene;
        scene.RasterGi.SsrtgiOnly = only;
        EnableSsrtgiDaylight(scene);
        World3DInstanceDesc floor = AddSsrtgiFloor(scene, new World3DMaterialDesc());
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { BaseColor = new(0, 0, 0, 1) }, out var black), Is.True);
        // No dynamic voxel levels: neither shape can darken Hybrid via the clipmap or cast a direct shadow.
        World3DInstanceDesc blocker = floor with { Material = black, Dynamic = true, AffectsGlobalIllumination = true };
        var open = Measure();
        AddSsrtgiBox(scene, blocker, new(2.125, 1.25, 0.75), new(0.125f, 1.25f, 0.75f));
        var contact = Measure();
        AddSsrtgiBox(scene, blocker, new(1.50, 1.25, 1.55), new(0.75f, 1.25f, 0.10f));
        var covered = Measure();

        Assert.Multiple(() =>
        {
            Check("directional visibility", open.Visibility, contact.Visibility, covered.Visibility, 70);
            Check("indirect diffuse", open.Diffuse, contact.Diffuse, covered.Diffuse, 40);
        });

        static void Check(string signal, (double Right, double Left) open, (double Right, double Left) contact,
            (double Right, double Left) covered, double minOpen)
        {
            string readings = $"{signal}, (right, left) sRGB: open={open}, wall={contact}, wall+cover={covered}.";
            double rightLoss = open.Right - contact.Right, leftLoss = open.Left - contact.Left;
            TestContext.WriteLine($"{readings} Contact losses: right={rightLoss:F2}, left={leftLoss:F2}; added cover loss={contact.Right - covered.Right:F2}.");
            Assert.That(Math.Min(open.Right, open.Left), Is.GreaterThan(minOpen), readings);
            Assert.That(rightLoss, Is.GreaterThan(6), "The floor near the contact must darken. " + readings);
            Assert.That(rightLoss - leftLoss, Is.GreaterThan(5), "A global visibility multiplier cannot reproduce the local contact. " + readings);
            Assert.That(covered.Right, Is.LessThan(contact.Right - 3), "Blocking additional overhead directions must further occlude this receiver. " + readings);
        }

        ((double Right, double Left) Visibility, (double Right, double Left) Diffuse) Measure()
        {
            scene.ResetMotionVectorHistory();
            byte[] visibility = CaptureSsrtgi(harness, output, s_ssrtgiCamera, World3DLightingDebugView.GiVisibility, 8);
            byte[] diffuse = CaptureSsrtgi(harness, output, s_ssrtgiCamera, World3DLightingDebugView.GiDiffuse);
            return (Probe(visibility), Probe(diffuse));
        }

        // Both patches lie on z=0 at x=1.54..1.76, 0.24..0.46 m in front of the wall (seam at row 94.4).
        // Only the +Y (right) patch is directly in front of the wall and under the cover; -Y is the matched control.
        static (double Right, double Left) Probe(byte[] pixels) => (AverageRegionLuma(pixels, SsrtgiSize, 86, 104, 98, 104),
            AverageRegionLuma(pixels, SsrtgiSize, 24, 42, 98, 104));
    }

    /// <summary>Checks that open sky lights a front-facing cutout even where its smooth vertex normal points away from the camera.</summary>
    [TestCase(true), TestCase(false), NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_HybridLightsOpenCutoutWithSmoothNormals(bool half)
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        ConfigureSsrtgi(harness, half, reference: false);
        World3DScene scene = harness.Scene;
        scene.RasterGi.SsrtgiOnly = false;
        World3DInstanceDesc floor = AddSsrtgiFloor(scene, new World3DMaterialDesc(), source: true);
        AddSsrtgiLeafCard(scene, floor);

        // Both patches are on the same +Z triangle plane, with equal normal elevation. Only the right
        // patch has N.V < 0. Both have unobstructed *upward* directions; no ray below the plane needs sky.
        const int towardX = 36, awayX = 84, gapX = 60;
        var night = Measure(World3DLightingDebugView.GiDiffuse, 4);
        EnableSsrtgiDaylight(scene);
        scene.ResetMotionVectorHistory();
        var diffuse = Measure(World3DLightingDebugView.GiDiffuse, 12);
        var raw = Measure(World3DLightingDebugView.GiRawDiffuseTrace);
        var visibility = Measure(World3DLightingDebugView.GiVisibility);
        var final = Measure(World3DLightingDebugView.None);
        TestContext.WriteLine($"Half={half}, mean sRGB G (toward, away, floor through gap): night={night}, sky raw={raw}, " +
            $"diffuse={diffuse}, visibility={visibility}, final={final}.");

        // Label the same pixels independently of GI: opposite low lamps distinguish the authored normals,
        // and only the floor emits blue. These sources were absent for all daylight measurements.
        scene.RasterGi.Enabled = false;
        scene.Lighting = scene.Lighting with { SkyExposure = 0 };
        scene.SetPointLights([new(new(0, 0, 0.5), Vector3.UnitX, 4, 5), new(new(3.5, 0, 0.5), Vector3.UnitY, 4, 5)]);
        Assert.That(scene.TryUpdateMaterial(floor.Material, new World3DMaterialDesc { Emissive = Vector3.UnitZ }), Is.True);
        byte[] labels = CaptureSsrtgi(harness, output, s_ssrtgiCamera, World3DLightingDebugView.None);
        var toward = Patch(labels, towardX);
        var away = Patch(labels, awayX);
        var gap = Patch(labels, gapX);
        TestContext.WriteLine($"Direct/emissive labels RGB: toward={toward}, away={away}, gap={gap}.");
        Assert.Multiple(() =>
        {
            Assert.That(toward.R, Is.GreaterThan(Math.Max(toward.G, toward.B) + 20), "The camera-leaning leaf must see the red lamp.");
            Assert.That(away.G, Is.GreaterThan(Math.Max(away.R, away.B) + 20), "The away-leaning leaf must see the green lamp, not the blue floor.");
            Assert.That(gap.B, Is.GreaterThan(Math.Max(gap.R, gap.G) + 20), "The alpha slit must show the blue floor, not a leaf or sky.");
            Assert.That(Math.Max(night.Toward, Math.Max(night.Away, night.Gap)), Is.LessThanOrEqualTo(1), "Neither surface emits in the GI measurement.");
            foreach (var (signal, sample) in new[] { ("raw", raw), ("diffuse", diffuse), ("visibility", visibility), ("final", final) })
            {
                Assert.That(Math.Min(sample.Toward, sample.Gap), Is.GreaterThan(70), $"{signal}: the control leaf and visible floor must be lit: {sample}.");
                // Compare patch averages; individual directions may legitimately hit the ground.
                Assert.That(sample.Away, Is.GreaterThan(0.8 * sample.Toward), $"{signal}: the away-leaning leaf lost open sky: {sample}.");
            }
        });

        (double Toward, double Away, double Gap) Measure(World3DLightingDebugView view, int frames = 1)
        {
            byte[] pixels = CaptureSsrtgi(harness, output, s_ssrtgiCamera, view, frames);
            return (Patch(pixels, towardX).G, Patch(pixels, awayX).G, Patch(pixels, gapX).G);
        }

        // Rows 88..95 intersect the card at world X=1.42..1.83. The mirrored leaf ROIs have
        // |Y|=0.46..0.79, the gap ROI |Y|<0.11; all are well inside their respective alpha texels.
        static (double R, double G, double B) Patch(byte[] pixels, int x) => AverageRegionRgb(pixels, SsrtgiSize, x, x + 8, 88, 96);
    }

    /// <summary>Checks that verified free space can receive directional skylight even when no sky pixel is in view.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_ScreenOnlyResolvesOpenSkyWithoutDomePixels()
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        ConfigureSsrtgi(harness);
        World3DScene scene = harness.Scene;
        scene.RasterGi.SsrtgiOnly = true;
        scene.RasterGi.SsrtgiMaxDistanceMeters = 0.8f;
        AddSsrtgiFloor(scene, new World3DMaterialDesc());
        EnableSsrtgiDaylight(scene);
        // At z=3 m, the entire footprint is within the 16 m floor. Many 0.8 m upward rays from its
        // central patch project in front of known floor depth for their entire length, not off the image.
        World3DCamera camera = LookAt(new(0, 0, 3), Vector3.Zero) with { Fov = 1.15f };
        byte[] mask = CaptureSsrtgi(harness, output, camera, World3DLightingDebugView.MotionVectors, 3);
        Assert.That(mask.Where((_, i) => i % 4 == 0).Min(), Is.GreaterThan(60), "Zero-motion geometry, not sky, must fill the frame.");
        double visibility = Probe(World3DLightingDebugView.GiVisibility);
        double daylight = Probe(World3DLightingDebugView.GiDiffuse);
        scene.Lighting = scene.Lighting with { SkyExposure = 0 };
        scene.ResetMotionVectorHistory();
        double night = Probe(World3DLightingDebugView.GiDiffuse);
        TestContext.WriteLine($"Floor-filled frame, mean sRGB: visibility={visibility:F2}, daylight={daylight:F2}, dark sky={night:F2}.");
        Assert.Multiple(() =>
        {
            Assert.That(visibility, Is.GreaterThan(65), $"Known free directions on the open floor were rejected: {visibility:F1}.");
            Assert.That(daylight, Is.GreaterThan(35), $"Screen-only daylight cannot require a literal depth-zero sky texel: {daylight:F1}.");
            Assert.That(night, Is.LessThanOrEqualTo(1), $"Clear space is not a constant light source: {night:F1}.");
        });

        double Probe(World3DLightingDebugView view) => AverageRegionLuma(CaptureSsrtgi(harness, output, camera, view, 4),
            SsrtgiSize, 44, 84, 44, 84);
    }

    /// <summary>Checks temporal noise on a lit half-rate bounce with stationary and subpixel-translating cameras.</summary>
    [TestCase(false), TestCase(true), NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_HalfRateSkyBounceStaysStableAcrossSubpixelMotion(bool emissiveControl)
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        ConfigureSsrtgi(harness, half: true, reference: false);
        World3DScene scene = harness.Scene;
        scene.RasterGi.SsrtgiOnly = true;
        WorldMaterialHandle floor = BuildSsrtgiPaintScene(scene);
        // The all-dark-sky emissive control gives both old and new renderers a nonzero signal on exactly the same raster.
        if (emissiveControl)
            Assert.That(scene.TryUpdateMaterial(floor, new World3DMaterialDesc { BaseColor = new(1, 0, 0, 1), Emissive = new(0.16f, 0, 0) }), Is.True);
        else
            EnableSsrtgiDaylight(scene);
        byte[] previous = CaptureSsrtgi(harness, output, s_ssrtgiCamera, World3DLightingDebugView.GiDiffuse, 16);
        var stationary = Measure(moving: false);
        var subpixel = Measure(moving: true);
        Assert.Multiple(() =>
        {
            Check("static", stationary);
            Check("moving", subpixel);
        });

        static void Check(string camera, (double MinTint, double MeanDelta, double MaxRms) stats)
        {
            Assert.That(stats.MinTint, Is.GreaterThan(20), $"A dark or neutral shelf cannot demonstrate stable {camera} color transfer.");
            Assert.That(stats.MeanDelta, Is.LessThan(1), $"Mean per-pixel frame change on the {camera} lit shelf must stay below one sRGB code.");
            Assert.That(stats.MaxRms, Is.LessThan(2 + 0.15 * stats.MinTint), $"{camera} red RMS flicker relative to lit signal: {stats}.");
        }

        (double MinTint, double MeanDelta, double MaxRms) Measure(bool moving)
        {
            const int frames = 16; // Four complete cycles of the 2x2 half-rate sampling lattice.
            var (x0, x1, y0, y1) = s_ssrtgiShelfPatch;
            int area = (x1 - x0) * (y1 - y0);
            int[] changes = new int[frames * area];
            double minTint = double.MaxValue, totalTint = 0, maxRms = 0;
            for (int frame = 0; frame < frames; frame++)
            {
                // At the shelf this lateral step is at most 0.44 pixel, well inside the flat face.
                double y = !moving ? 0 : (frame % 2 == 0 ? 0.006 : -0.006);
                var camera = s_ssrtgiCamera with { Eye = s_ssrtgiCamera.Eye with { Y = y } };
                byte[] current = CaptureSsrtgi(harness, output, camera, World3DLightingDebugView.GiDiffuse);
                Assert.That(scene.LastRecordedMotionHistoryValid, Is.True, $"Frame {frame} must not be treated as a camera cut.");
                var shelf = SsrtgiShelf(current);
                double tint = shelf.R - Math.Max(shelf.G, shelf.B);
                minTint = Math.Min(minTint, tint);
                totalTint += tint;
                int sample = area * frame, sumSquared = 0;
                for (int row = y0; row < y1; row++)
                    for (int x = x0; x < x1; x++)
                    {
                        int i = 4 * (row * SsrtgiSize + x);
                        int delta = Math.Abs(current[i] - previous[i]); // Take magnitudes before averaging so opposite flicker cannot cancel.
                        changes[sample++] = delta;
                        sumSquared += delta * delta;
                    }
                maxRms = Math.Max(maxRms, Math.Sqrt((double)sumSquared / area));
                previous = current;
            }
            Array.Sort(changes);
            double meanTint = totalTint / frames, meanDelta = changes.Average();
            string relative = meanTint >= 1 ? $"{maxRms / meanTint:P1}" : "n/a (dark)";
            TestContext.WriteLine($"{(emissiveControl ? "emissive" : "sky-lit paint")}, {(moving ? "subpixel" : "static")}: " +
                $"shelf tint min/mean={minTint:F2}/{meanTint:F2}, per-pixel |delta R| mean/p95={meanDelta:F2}/{changes[(changes.Length - 1) * 95 / 100]}, " +
                $"worst frame RMS={maxRms:F2} sRGB codes ({relative} of mean tint).");
            return (minTint, meanDelta, maxRms);
        }
    }

    /// <summary>Checks a camera turn to a floor-only footprint: screen traces miss while an offscreen emitter still lights the same floor through voxels.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_OffscreenEmitterFallsBackOnlyInHybrid()
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        World3DScene scene = harness.Scene;
        ConfigureSsrtgi(harness);
        WorldInstanceHandle emitter = BuildSsrtgiCorner(scene, new Vector3(1.5f, 0, 0), dynamicWall: false);
        scene.GpuProfilingEnabled = true;
        var gi = scene.RasterGi;
        gi.PropagationDecay = 0.5f;
        gi.SsrtgiOnly = true;
        var near = SsrtgiFloor(CaptureSsrtgi(harness, output, s_ssrtgiCamera, World3DLightingDebugView.GiDiffuse, 3));
        Assert.That(near.R, Is.GreaterThan(near.G + 12), "Before turning, the visible emitter must contribute via screen GI.");

        // All four frustum corners land on the floor at x < 1.9; the emitter begins at x = 2.
        World3DCamera floorOnly = LookAt(new(1.60f, 0, 1.1f), new(1.60f, 0, 0)) with { Fov = 0.45f };
        CaptureSsrtgi(harness, output, floorOnly, World3DLightingDebugView.SsrtgiCoverage);
        Assert.That(scene.TryReadSsrtgiCoverage(out float weight), Is.True);
        Assert.That(weight, Is.Zero, "Offscreen emitter or a self-hit was credited as a screen hit.");
        Assert.That(FloorRed(), Is.LessThanOrEqualTo(1), "Only must not substitute voxel, RSM or sky on a miss.");

        gi.SsrtgiEnabled = false; // Only remains true: it must be ignored on the legacy voxel path.
        HashSet<string> off = CompletedPasses();
        Assert.That(off, Does.Not.Contain("World3D.DeferredDirect"));
        double voxel = FloorRed();
        Assert.That(voxel, Is.GreaterThan(12), "A real voxel-only reference must see the red emitter outside the frustum.");
        gi.SsrtgiEnabled = true;
        gi.SsrtgiOnly = false;
        HashSet<string> hybridPasses = CompletedPasses();
        Assert.That(hybridPasses, Does.Contain("World3D.DeferredDirect").And.Contain("World3D.Voxel.InjectStatic"));
        double hybrid = FloorRed();
        Assert.That(hybrid, Is.GreaterThan(Math.Max(12, voxel * 0.35)), $"Misses lost the voxel bounce: legacy={voxel:F1}, hybrid={hybrid:F1}.");
        gi.SsrtgiOnly = true;
        Assert.That(FloorRed(), Is.LessThanOrEqualTo(1), "The first Only frame must not retain the previous Hybrid fallback.");

        // Edit the emitter while Only is active. Sparse pages must track the edit, but no volume lighting is required yet.
        Assert.That(scene.TryGetInstance(emitter, out var wall), Is.True);
        Assert.That(scene.TryUpdateMaterial(wall.Material, new World3DMaterialDesc { Emissive = new Vector3(0, 0, 1.5f) }), Is.True);
        HashSet<string> only = CompletedPasses();
        Assert.That(only, Does.Contain("World3D.DeferredDirect").And.Contain("World3D.Voxel.ResetEvict").And.Contain("World3D.Voxel.ReclaimEmpty"));
        Assert.That(only.Where(name => name.StartsWith("World3D.Voxel.Inject", StringComparison.Ordinal) ||
            name.StartsWith("World3D.Voxel.Prop", StringComparison.Ordinal) || name.StartsWith("World3D.Voxel.Mip", StringComparison.Ordinal) ||
            name.StartsWith("World3D.Voxel.ClearVol", StringComparison.Ordinal)), Is.Empty, "Only must not build voxel radiance.");
        gi.SsrtgiOnly = false;
        Assert.That(CompletedPasses(), Does.Contain("World3D.Voxel.InjectStatic"));
        var rebuilt = AverageRegionRgb(ReadPixels(harness.System, output, SsrtgiSize), SsrtgiSize, 40, 88, 40, 88);
        Assert.That(rebuilt.B, Is.GreaterThan(rebuilt.R + 12), $"Hybrid reused stale red voxel radiance instead of the edited blue emitter: {rebuilt}.");

        double FloorRed() => AverageRegionRgb(
            CaptureSsrtgi(harness, output, floorOnly, World3DLightingDebugView.GiDiffuse), SsrtgiSize, 40, 88, 40, 88).R;

        HashSet<string> CompletedPasses()
        {
            harness.RecordFrame(output, floorOnly);
            ulong first = harness.Context.CurrentFrameId;
            harness.Context.Submit();
            for (int i = 0; i < 3; i++) harness.SubmitFrame(output, floorOnly);
            Assert.That(scene.GpuPassReportFrame, Is.InRange(first, first + 3), "A previous mode's timestamp report cannot establish which passes ran.");
            var names = scene.GpuPassReports.ToArray().Select(pass => pass.Name).ToHashSet(StringComparer.Ordinal);
            Assert.That(names, Does.Contain("World3D.DeferredLighting"), "The report must reach final lighting, beyond the voxel passes being checked.");
            return names;
        }
    }

    /// <summary>Checks that a geometrically valid black hit suppresses radiance from the hidden voxel emitter behind it.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_BlackHitDoesNotFallBackToBrightVoxels()
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        World3DScene scene = harness.Scene;
        ConfigureSsrtgi(harness);
        WorldInstanceHandle screenWall = BuildSsrtgiCorner(scene, Vector3.Zero, dynamicWall: true);
        Assert.That(scene.TryGetInstance(screenWall, out var wall), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Emissive = new Vector3(0, 0, 0.75f) }, out var blue), Is.True);
        // Slightly smaller static blue wall behind the dark front wall: present in voxels, fully hidden from the camera.
        AddWall(scene, wall.Sector, wall.Geometry, blue, Vector3.Zero, 2.45f, 0, 1.75f, 0.15f, 4f, 1.8f);
        Assert.That(scene.TryUpdateInstance(screenWall, wall with { AffectsGlobalIllumination = false }), Is.True);
        scene.RasterGi.SsrtgiOnly = false;
        Capture(World3DLightingDebugView.SsrtgiCoverage, 3);
        Assert.That(scene.TryReadSsrtgiCoverage(out float miss), Is.True);
        Assert.That(miss, Is.Zero);
        double missBlue = MeanRawBlue();
        Assert.That(missBlue, Is.GreaterThan(12), "Uncovered directions must see the hidden blue voxel emitter.");

        // Identical depth, screen color, voxel field, and ray mode. Only the alpha/eligibility of the black source changes.
        Assert.That(scene.TryUpdateInstance(screenWall, wall), Is.True);
        var coverage = SsrtgiFloor(Capture(World3DLightingDebugView.SsrtgiCoverage));
        Assert.That(scene.TryReadSsrtgiCoverage(out float hit), Is.True);
        Assert.That(hit, Is.GreaterThan(0.001f), "Black is a hit, not a missing bounce source.");
        Assert.That(coverage.R, Is.GreaterThan(10), "The measured receiver patch must see the black wall.");
        double hitBlue = MeanRawBlue();
        Assert.That(hitBlue, Is.LessThan(missBlue - 5), $"Covered directions added voxel blue despite a black hit: miss={missBlue:F1}, hit={hitBlue:F1}.");
        scene.RasterGi.SsrtgiOnly = true;
        Assert.That(SsrtgiFloor(Capture(World3DLightingDebugView.GiDiffuse)).B, Is.LessThanOrEqualTo(1));

        double MeanRawBlue()
        {
            double sum = 0;
            for (int i = 0; i < 4; i++) sum += SsrtgiFloor(Capture(World3DLightingDebugView.GiRawDiffuseTrace)).B;
            return sum / 4;
        }
        byte[] Capture(World3DLightingDebugView view, int frames = 1) => CaptureSsrtgi(harness, output, s_ssrtgiCamera, view, frames);
    }

    /// <summary>Checks that an ineligible point light still shades direct surfaces but never enters screen bounce, and that split composition preserves direct and emissive light.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_PointLightEligibilityDoesNotAlterDirectComposition()
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        World3DScene scene = harness.Scene;
        ConfigureSsrtgi(harness);
        BuildSsrtgiCorner(scene, new Vector3(0.15f, 0, 0), dynamicWall: true);
        World3DPointLight light = new(new(1.35, 0, 0.85), Vector3.UnitY, 4f, 3f) { AffectsGlobalIllumination = false };
        scene.SetPointLights([light]);
        var gi = scene.RasterGi;
        gi.SsrtgiOnly = true;
        var excluded = SsrtgiFloor(Capture(World3DLightingDebugView.GiRawDiffuseTrace, 3));
        Assert.That(excluded.R, Is.GreaterThan(10), "Emissive screen transfer must work in the negative point-light control.");
        Assert.That(excluded.G, Is.LessThanOrEqualTo(1), $"Direct-only green point light leaked into screen GI: {excluded}.");
        scene.SetPointLights([light with { AffectsGlobalIllumination = true }]);
        var included = SsrtgiFloor(Capture(World3DLightingDebugView.GiRawDiffuseTrace));
        Assert.That(included.G, Is.GreaterThan(excluded.G + 10), $"An eligible direct-lit wall must bounce green: {included}.");

        // Suppress indirect at composition, not the direct-source prepass. Red = material emission, green = direct lamp.
        gi.IndirectDiffuseIntensity = 0;
        gi.SsrtgiEnabled = false;
        var fused = SsrtgiWall(Capture(World3DLightingDebugView.None));
        Assert.That(Math.Min(fused.R, fused.G), Is.GreaterThan(20), $"Both legacy light terms must be present: {fused}.");
        gi.SsrtgiEnabled = true;
        CheckDirect("split, screen-only");
        gi.SsrtgiOnly = false;
        CheckDirect("split, hybrid");
        gi.Enabled = false;
        gi.SsrtgiOnly = true;
        CheckDirect("GI disabled ignores Only");

        void CheckDirect(string mode)
        {
            var actual = SsrtgiWall(Capture(World3DLightingDebugView.None));
            Assert.That(actual.R, Is.EqualTo(fused.R).Within(2), $"{mode}: emissive differs from legacy ({fused}, {actual}).");
            Assert.That(actual.G, Is.EqualTo(fused.G).Within(2), $"{mode}: direct differs from legacy ({fused}, {actual}).");
        }
        byte[] Capture(World3DLightingDebugView view, int frames = 1) => CaptureSsrtgi(harness, output, s_ssrtgiCamera, view, frames);
    }

    /// <summary>Checks the first reconstructed frame after changing trace range or disabling screen GI, with deliberately retainable low radiance.</summary>
    [TestCase(false), TestCase(true), NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactSsrtgi_ModeChangesDoNotLeakLightingHistory(bool half)
    {
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(SsrtgiSize, SsrtgiSize);
        World3DScene scene = harness.Scene;
        ConfigureSsrtgi(harness, half);
        var gi = scene.RasterGi;
        gi.SsrtgiOnly = true;
        gi.TemporalBlendSpeed = 0.25f;
        // Keep the incoming signal below normal lighting-change rejection; amplify only the final debug display.
        gi.IndirectDiffuseIntensity = 3f;
        BuildSsrtgiCorner(scene, new Vector3(0.025f, 0, 0), dynamicWall: true);
        Assert.That(FloorRed(6), Is.GreaterThan(6), "A lit history must precede the range change.");
        gi.SsrtgiMaxDistanceMeters = 0.05f; // White floor probe is over 0.25 m away from the emitter.
        Assert.That(FloorRed(), Is.LessThanOrEqualTo(1), "Shrinking range leaked the old long-ray result on the first frame.");
        Assert.That(scene.LastRecordedMotionHistoryValid, Is.True, "A camera cut must not be what erased history.");
        gi.SsrtgiMaxDistanceMeters = 3f;
        Assert.That(FloorRed(6), Is.GreaterThan(6), "The floor must regain screen-only lighting before disabling it.");
        gi.SsrtgiEnabled = false;
        Assert.That(FloorRed(), Is.LessThanOrEqualTo(1), "Disabling SSRTGI leaked the lit screen-only result into legacy voxels.");

        double FloorRed(int frames = 1) => SsrtgiFloor(CaptureSsrtgi(harness, output, s_ssrtgiCamera, World3DLightingDebugView.GiDiffuse, frames)).R;
    }

    private static World3DSsrtgiWork SubmitSsrtgiWork(SceneHarness harness, Texture output, uint directions)
    {
        harness.SubmitFrame(output, s_ssrtgiCamera);
        Assert.That(harness.Scene.TryReadSsrtgiWork(out World3DSsrtgiWork work), Is.True);
        Assert.That(work.Receivers, Is.Positive);
        Assert.That(work.ScreenReceivers, Is.LessThanOrEqualTo(work.Receivers));
        Assert.That(work.HemisphereRejected + work.MarchedRays + work.InvalidRays, Is.EqualTo(directions * work.ScreenReceivers),
            "Only rays past the hemisphere and valid-geometry guards enter the finite span.");
        Assert.That(work.MarchedRays, Is.EqualTo(work.FullSurfaceHits + work.PartialSurfaceHits + work.IneligibleSurfaceHits +
            work.SkyHits + work.ClearRays + work.BudgetExits + work.OccludedRays), "Each marched ray has exactly one terminal result.");
        Assert.That(work.FrustumExits, Is.LessThanOrEqualTo(work.ClearRays), "Clipping is a reason for a finite clear exit, not another ray.");
        Assert.That(work.SkyProofs, Is.InRange(work.SkyHits, work.ClearRays + work.SkyHits), "Only a verified finite span can start a sky proof.");
        return work;
    }

    private static void ConfigureSsrtgi(SceneHarness harness, bool half = false, bool reference = true)
    {
        Assert.That(harness.System.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        World3DScene scene = harness.Scene;
        scene.Occlusion.Enabled = scene.Shadows.Enabled = scene.Shadows.Rsm.Enabled = false;
        scene.Lighting = new World3DLighting
        {
            SunIntensity = 0, SkyExposure = 0, AmbientFloor = 0, NightFloor = 0, StarIntensity = 0, SunDiscBrightness = 0,
        };
        var gi = scene.RasterGi;
        gi.Enabled = gi.SsrtgiEnabled = true;
        gi.SsrtgiReference = reference;
        gi.SsrtgiMaxDistanceMeters = 3f;
        gi.HalfResolutionTrace = half;
        gi.Resolution = 32;
        gi.StaticBrickPoolCapacity = 256;
        gi.DynamicLevelCount = 0;
        gi.BootstrapFullVolumeOnReset = true;
        gi.PropagationDecay = gi.IndirectSpecularIntensity = 0;
    }

    private static void EnableSsrtgiDaylight(World3DScene scene)
    {
        // Atmospheric scattering is independent of direct sun intensity. Desaturate the filtered sky so
        // only the paint can change the hue of the bounce; keep the ambient floor, stars and solar disc off.
        scene.Lighting = scene.Lighting with { SkyExposure = 1, AmbientSaturation = 0 };
        scene.SetPointLights([]);
    }

    private static World3DInstanceDesc AddSsrtgiFloor(World3DScene scene, World3DMaterialDesc material, bool source = false)
    {
        Assert.That(scene.TryAttachSector(out var sector), Is.True);
        Assert.That(scene.TryRegisterGeometry(s_boxMin, s_boxMax, out var geometry), Is.True);
        Assert.That(scene.TryQueueGeometryLod(geometry, 0, s_boxVertices, s_boxIndices), Is.True);
        Assert.That(scene.TryRegisterMaterial(material, out var paint), Is.True);
        // An opted-out floor still receives GI. When used as a source, keep it out of the voxel field.
        World3DInstanceDesc floor = new(sector, geometry, paint,
            new World3DTransform(new(0, 0, -0.125), Quaternion.Identity, new(8, 8, 0.125f)), Dynamic: source, AffectsGlobalIllumination: source);
        Assert.That(scene.TryAddInstance(floor, out _), Is.True);
        return floor;
    }

    private static WorldInstanceHandle AddSsrtgiBox(World3DScene scene, World3DInstanceDesc box, World3DPosition center, Vector3 halfExtents)
    {
        Assert.That(scene.TryAddInstance(box with { Transform = new(center, Quaternion.Identity, halfExtents) }, out var handle), Is.True);
        return handle;
    }

    private static void AddSsrtgiLeafCard(World3DScene scene, World3DInstanceDesc floor)
    {
        TextureDesc texture = new() { Extent = new(3, 1, 1), Format = Format.Rgba8Unorm };
        Assert.That(scene.TryCreateTexture(texture, [255, 255, 255, 255, 255, 255, 255, 0, 255, 255, 255, 255], out var alpha), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc
        {
            AlphaMode = World3DAlphaMode.Mask, BaseColorTexture = alpha, Sampler = World3DMaterialSampler.NearestClamp,
        }, out var leaf), Is.True);

        Vector3 min = new(-1, -1, 0), max = new(1, 1, 0);
        Vector3 toward = Vector3.Normalize(new(-2, 0, 1)), away = Vector3.Normalize(new(2, 0, 1));
        Assert.That(scene.TryRegisterGeometry(min, max, out var card), Is.True);
        Assert.That(scene.TryQueueGeometryLod(card, 0,
            [new(min, toward, Vector2.Zero), new(new(1, -1, 0), toward, Vector2.UnitY),
             new(max, away, Vector2.One), new(new(-1, 1, 0), away, Vector2.UnitX)], [0, 1, 2, 0, 2, 3]), Is.True);
        // One-sided +Z winding; the alpha slit is |world Y| < 1/3. Like the floor, this card is
        // eligible for screen hits but absent from the dynamic clipmap, so voxels cannot fill its slit.
        Assert.That(scene.TryAddInstance(floor with { Geometry = card, Material = leaf, Transform = TransformAt(2, 0, 0.25) }, out _), Is.True);
    }

    private static WorldMaterialHandle BuildSsrtgiPaintScene(World3DScene scene)
    {
        World3DInstanceDesc floor = AddSsrtgiFloor(scene, new World3DMaterialDesc { BaseColor = new(1, 0, 0, 1) }, source: true);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc(), out var white), Is.True);
        // The -Z white receiver cannot see the upper sky. The +Z floor can; it is the only eligible
        // material in the image and is absent from voxels. Neither material contains emission.
        AddSsrtgiBox(scene, floor with { Material = white, AffectsGlobalIllumination = false }, new(2.25, 0, 1.725), new(0.9f, 1.25f, 0.125f));
        return floor.Material;
    }

    private static WorldInstanceHandle BuildSsrtgiCorner(World3DScene scene, Vector3 emission, bool dynamicWall)
    {
        World3DInstanceDesc floor = AddSsrtgiFloor(scene, new World3DMaterialDesc());
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Emissive = emission }, out var source), Is.True);
        return AddSsrtgiBox(scene, floor with { Material = source, Dynamic = dynamicWall, AffectsGlobalIllumination = true },
            new(2.125, 0, 2), new(0.125f, 5, 2.125f));
    }

    private static byte[] CaptureSsrtgi(SceneHarness harness, Texture output, World3DCamera camera, World3DLightingDebugView view, int frames = 1)
    {
        harness.Scene.LightingDebugView = view;
        for (int i = 0; i < frames; i++) harness.SubmitFrame(output, camera);
        return ReadPixels(harness.System, output, SsrtgiSize);
    }

    // At 90° FOV the wall/floor seam projects to row 94.4. This patch is wholly on the white floor (x = 1.43..1.72 m).
    private static (double R, double G, double B) SsrtgiFloor(byte[] pixels) => AverageRegionRgb(pixels, SsrtgiSize, 40, 88, 99, 107);
    private static (double R, double G, double B) SsrtgiWall(byte[] pixels) => AverageRegionRgb(pixels, SsrtgiSize, 48, 80, 50, 72);

    // Bottom face at z=1.6, x=1.35..3.15 projects to rows 33..51. The patch is several pixels inside all four edges.
    private static (double R, double G, double B) SsrtgiShelf(byte[] pixels)
    {
        var (x0, x1, y0, y1) = s_ssrtgiShelfPatch;
        return AverageRegionRgb(pixels, SsrtgiSize, x0, x1, y0, y1);
    }
}
