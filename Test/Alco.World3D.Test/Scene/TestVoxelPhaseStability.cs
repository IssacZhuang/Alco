using System.Numerics;
using Alco.Graphics;
using Alco.Rendering;
using NUnit.Framework;

namespace Alco.World3D.Test;

public sealed partial class TestWorld3DPhase3
{
    /// <summary>Checks that half-rate diffuse GI survives unsampled phases on thin silhouettes without lighting the surface they reveal.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiPhaseStabilityOnThinSilhouettesAndDisocclusion()
    {
        const int size = 64, phases = 4, cycles = 3;
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact);
        using Texture output = harness.CreateOutput(size, size);
        Assert.That(harness.System.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        World3DScene scene = harness.Scene;
        World3DCamera camera = new(default, Quaternion.Identity, MathF.PI / 2, 0.125f);
        scene.AutoExposure.Enabled = scene.Shadows.Enabled = scene.Occlusion.Enabled = false;
        scene.Lighting = new World3DLighting { SunIntensity = 0, SkyExposure = 0, AmbientFloor = 0, StarIntensity = 0, SunDiscBrightness = 0 };
        scene.RasterGi.Resolution = 32;
        scene.RasterGi.StaticBrickPoolCapacity = 256;
        scene.RasterGi.DynamicLevelCount = 0;
        scene.RasterGi.BootstrapFullVolumeOnReset = true;
        scene.RasterGi.PropagationDecay = 0;
        scene.RasterGi.IndirectSpecularIntensity = 0;
        Assert.That(scene.TryAttachSector(out var sector), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc(), out var matte), Is.True);
        Assert.That(scene.TryRegisterMaterial(new World3DMaterialDesc { Emissive = new Vector3(1.5f, 0, 0) }, out var emitter), Is.True);

        // The only light is a voxelized red panel *behind* the camera. All visible faces use identical
        // white matte material and -X normals. At 64 m the back faces are beyond the last clipmap.
        AddFaces(-0.375f, 8, emitter, true, (0, 0, size, size, 0));
        AddFaces(64, 64, matte, false, (8, 8, 18, 32, 0), (44, 40, 1, 1, 0), (52, 44, 1, 2, 0));
        AddFaces(1, 1, matte, false, (5, 48, 12, 10, 0)); // Always visible, well-sampled exposure control.

        // Establish that the unlit backing is rasterized geometry, including the single pixel, not sky.
        scene.LightingDebugView = World3DLightingDebugView.MotionVectors;
        harness.SubmitFrame(output, camera);
        byte[] mask = Capture();
        Assert.That(Red(mask, 44, 40), Is.GreaterThan(60));
        Assert.That(Red(mask, 18, 20), Is.GreaterThan(60));
        Assert.That(Red(mask, 46, 40), Is.LessThanOrEqualTo(2));
        scene.LightingDebugView = World3DLightingDebugView.None;
        harness.SubmitFrame(output, camera);
        byte[] uncovered = Capture();

        // Two phases miss column 16 altogether. The diagonal is one raster pixel wide;
        // the 1x1 island can contribute a representative in only one phase out of four.
        WorldInstanceHandle front = AddFaces(1, 1, matte, false,
            (16, 12, 1, 24, 0), (31.5f, 12, 1, 16, 16), (44, 40, 1, 1, 0), (52, 44, 1, 2, 0));
        scene.RasterGi.Enabled = false;
        harness.SubmitFrame(output, camera); // Make the new mesh resident before checking the GI-off control.
        Assert.That(MaxChannel(Capture()), Is.LessThanOrEqualTo(1), "Same raster, emitter and exposure, with only RasterGI disabled.");
        scene.RasterGi.Enabled = true;
        byte[][] full = Measure(false);
        byte[][] half = Measure(true);

        // The last measured phase samples (44,40). On the next frame its newly exposed, same-normal
        // 1x1 backing has no current representative. Do not reset history or warm up after the removal.
        Assert.That(Red(half[^1], 44, 40), Is.GreaterThan(60), "A lit foreground history must actually precede the reveal.");
        Assert.That(scene.TryRemoveInstance(front), Is.True);
        byte[][] revealed = new byte[phases][];
        for (int i = 0; i < phases; i++)
        {
            revealed[i] = Capture();
            Assert.That(scene.LastRecordedMotionHistoryValid, Is.True, "Disocclusion must be handled with live temporal history.");
        }

        Assert.Multiple(() =>
        {
            Check("vertical strip", 16, 20);
            Check("diagonal", 38, 18);
            Check("1x1 island", 44, 40);
            Check("1x2 island, top", 52, 44);
            Check("1x2 island, bottom", 52, 45);
            Check("stationary exposure control", 11, 53);
            Check("dark backing", 18, 20, lit: false);
            Check("black sky", 46, 40, lit: false);

            foreach ((int x, int y) in new[] { (16, 20), (44, 40), (52, 44), (52, 45) })
            {
                int[] after = Array.ConvertAll(revealed, frame => Red(frame, x, y));
                Assert.That(Red(uncovered, x, y), Is.LessThanOrEqualTo(2), $"Clean backing at ({x},{y}).");
                Assert.That(after.Max(), Is.LessThanOrEqualTo(2),
                    $"Revealed ({x},{y}), starting on the first uncovered frame: [{string.Join(",", after)}] red sRGB codes.");
            }
            Assert.That(revealed.Min(frame => Red(frame, 11, 53)), Is.EqualTo(Red(full[^1], 11, 53)).Within(8),
                "The stationary control must stay lit when the foreground disappears.");
        });

        void Check(string label, int x, int y, bool lit = true)
        {
            int[] f = Array.ConvertAll(full, frame => Red(frame, x, y));
            int[] h = Array.ConvertAll(half, frame => Red(frame, x, y));
            int span = h.Max() - h.Min(), error = h.Zip(f, (a, b) => Math.Abs(a - b)).Max();
            string probe = $"{label} ({x},{y}), red sRGB: full {f.Min()}..{f.Max()}, half [{string.Join(",", h)}] " +
                $"(three cycles, phases 1,2,3,0); half span {span}, max |half-full| {error}.";
            Assert.That(f.Min(), Is.InRange(lit ? 60 : 0, lit ? 245 : 2), probe);
            Assert.That(f.Max() - f.Min(), Is.LessThanOrEqualTo(4), "Full-rate control must be stable. " + probe);
            // Comparing individual output pixels against their own full-rate FXAA footprint avoids
            // averaging a missing island into its surroundings or interpreting antialiasing as GI leakage.
            Assert.That(Math.Max(span, error), Is.LessThanOrEqualTo(8), probe);
        }

        byte[][] Measure(bool halfResolution)
        {
            scene.RasterGi.HalfResolutionTrace = halfResolution;
            for (int i = 0; i < phases * 3; i++) harness.SubmitFrame(output, camera);
            Assert.That(scene.LastRecordedRasterGi.Enabled, Is.True);
            Assert.That(scene.LastRecordedAutoExposure.Enabled, Is.False);
            byte[][] frames = new byte[cycles * phases][];
            for (int i = 0; i < frames.Length; i++) frames[i] = Capture();
            return frames;
        }

        byte[] Capture()
        {
            harness.SubmitFrame(output, camera);
            return ReadPixels(harness.System, output, size);
        }

        static int Red(byte[] frame, int x, int y) => frame[4 * (y * size + x)];

        WorldInstanceHandle AddFaces(float depth, float scale, WorldMaterialHandle material, bool voxelize,
            params (float X, int Y, int Width, int Height, int BottomOffsetX)[] quads)
        {
            List<VertexPBR> vertices = [];
            List<uint> indices = [];
            foreach (var (x, y, w, h, dx) in quads)
            {
                uint i = (uint)vertices.Count;
                vertices.AddRange([Vertex(x + dx, y + h), Vertex(x, y), Vertex(x + w, y), Vertex(x + w + dx, y + h)]);
                indices.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
            }
            Assert.That(scene.TryRegisterGeometry(new Vector3(0, -1, -1), new Vector3(0, 1, 1), out var geometry), Is.True);
            Assert.That(scene.TryQueueGeometryLod(geometry, 0, [.. vertices], [.. indices]), Is.True);
            Assert.That(scene.TryAddInstance(new World3DInstanceDesc(sector, geometry, material, TransformAt(depth, 0, 0, scale),
                AffectsGlobalIllumination: voxelize), out var handle), Is.True);
            return handle;
        }

        // At 90 degrees FOV, scaling this unit-depth face by eye depth preserves the authored pixel boundaries.
        static VertexPBR Vertex(float x, float y) => new(new Vector3(0, 2 * x / size - 1, 1 - 2 * y / size), -Vector3.UnitX, Vector2.Zero);
    }
}
