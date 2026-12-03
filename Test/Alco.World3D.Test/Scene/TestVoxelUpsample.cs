using System.Numerics;
using Alco.Graphics;
using NUnit.Framework;

namespace Alco.World3D.Test;

public sealed partial class TestWorld3DPhase3
{
    /// <summary>Checks current-phase GI reconstruction on an odd viewport, including sloped surfaces, thin silhouettes, and sky.</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [NonParallelizable]
    [Category("AlcoGpu")]
    [Category("VulkanCompact")]
    public void VulkanCompactRasterGiUpsampleUsesCurrentRepresentativesAndRejectsForeignLight(int phase)
    {
        const int width = 9, height = 7, halfWidth = 5, halfHeight = 4;
        int gx = phase & 1, gy = phase >> 1;
        // Full pixel centers for each phase, tabulated independently of the shader, including the clipped last block.
        int[] xs = gx == 0 ? [0, 3, 4, 7, 8] : [1, 2, 5, 6, 8];
        int[] ys = gy == 0 ? [0, 3, 4, 6] : [1, 2, 5, 6];
        int x0 = xs[gx], y0 = ys[gy]; // Lower corner of a 3-by-3-pixel interval.
        Half4[] halfD = new Half4[halfWidth * halfHeight], halfS = new Half4[halfD.Length];
        for (int i = 0; i < halfD.Length; ++i)
        {
            // Permute unique, exactly representable labels: smoothing a representative cannot hide in a linear ramp.
            float tag = (1 + i * 7 % halfD.Length) / 32f;
            halfD[i] = new Half4(1 + tag, tag, 1 - tag, tag / 2);
            halfS[i] = new Half4(1 - tag, 1 + tag / 2, tag / 2, 1 - tag / 2);
        }

        float[] depth = Enumerable.Repeat(0.125f, width * height).ToArray();
        Half4[] normals = Enumerable.Repeat(new Half4(0.5f, 0.5f, 1, 0.5f), depth.Length).ToArray();
        Half4[] emissive = Enumerable.Repeat(new Half4(0, 0, 0, 0.5f), depth.Length).ToArray(); // +Z oct = (0.5, 0.5).
        depth[(y0 + 1) * width + x0 + 1] = 0.75f;                       // Foreground, same normal as the bright plane.
        normals[(y0 + 1) * width + x0 + 2] = new Half4(1, 0.5f, 0.5f, 1); // Side face, same depth as the plane.
        depth[(y0 + 2) * width + x0 + 2] = 0;                           // Sky between representatives.
        for (int dx = 0; dx <= 3; ++dx)
            depth[(height - 1) * width + x0 + dx] += dx / 32f; // Steep but affine reverse-Z on the last row.
        if (phase == 1)
        {
            // Only half tap (0,1), at full (1,3), belongs to this thin surface.
            foreach (int i in new[] { 3 * width + 1, 2 * width + 1, 3 * width + 3 })
            {
                normals[i] = new Half4(0.5f, 1, 0.5f, 0.5f);
                emissive[i] = Half4.UnitW; // +Y oct = (0.5, 1).
            }
        }

        var (diffuse, specular, geometry) = RunVoxelUpsample(width, height, phase, depth, normals, emissive, halfD, halfS, new Half4[halfD.Length]);

        for (int y = 0; y < ys.Length; ++y)
        for (int x = 0; x < xs.Length; ++x)
            Expect(xs[x], ys[y], halfD[y * halfWidth + x], halfS[y * halfWidth + x]);
        Expect(0, 0, halfD[0], halfS[0]); // Clamp when the first representative is inset.
        ExpectBlend(x0 + 1, y0 + 2, gx, gy, 1f / 3, 2f / 3);
        ExpectBlend(x0 + 2, height - 1, gx, halfHeight - 2, 2f / 3, 1); // Both sloped taps must survive, not just the nearest.
        ExpectBlend(width - 1, y0 + 1, halfWidth - 2, gy, 1, 1f / 3);
        if (gx == 1) ExpectBlend(width - 2, height - 1, halfWidth - 2, halfHeight - 2, 0.5f, 1);
        if (gy == 0) ExpectBlend(width - 1, height - 2, halfWidth - 2, halfHeight - 2, 1, 0.5f);
        Expect(x0 + 1, y0 + 1, Vector4.Zero, Vector4.Zero);
        Expect(x0 + 2, y0 + 1, Vector4.Zero, Vector4.Zero);
        Expect(x0 + 2, y0 + 2, Vector4.UnitW, Vector4.Zero);
        AssertReceiverGeometry(geometry[y0 * width + x0], PackedReceiver(128, 128, 385), "First-frame +Z plane");
        Assert.That(geometry[(y0 + 2) * width + x0 + 2], Is.EqualTo(default(Color32)), "Sky must clear previous geometry.");
        if (phase == 1)
        {
            Expect(1, 2, halfD[halfWidth], halfS[halfWidth], 1f / 512); // Renormalize the sole compatible weighted tap.
            Expect(3, 3, halfD[halfWidth], halfS[halfWidth]); // Outside the footprint; only the receiver block's left neighbor matches.
        }

        void ExpectBlend(int px, int py, int hx, int hy, float tx, float ty)
        {
            int i = hy * halfWidth + hx;
            Vector4 Blend(Half4[] taps) => Vector4.Lerp(Vector4.Lerp(taps[i], taps[i + 1], tx),
                Vector4.Lerp(taps[i + halfWidth], taps[i + halfWidth + 1], tx), ty);
            // RGBA16F store: each of the four channels is below 2, so their combined rounding error is at most 2^-9.
            Expect(px, py, Blend(halfD), Blend(halfS), 1f / 512);
        }

        void Expect(int px, int py, Vector4 d, Vector4 s, float tolerance = 0)
        {
            int i = py * width + px;
            Assert.That(Vector4.Distance(diffuse[i], d), Is.LessThanOrEqualTo(tolerance), $"Diffuse ({px},{py}): expected {d}, read {diffuse[i]}.");
            Assert.That(Vector4.Distance(specular[i], s), Is.LessThanOrEqualTo(tolerance), $"Specular ({px},{py}): expected {s}, read {specular[i]}.");
        }
    }

    /// <summary>Checks exact receivers, skewed interpolation weights and clipped borders against a forced trace map.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiUpsampleInterpolatesMappedReceiversOnAnOddGrid()
    {
        const int size = 5, count = size * size;
        byte[] offsets = [0, 3, 0, 2, 0, 2, 1, 1, 0];
        (int X, int Y)[] receivers = [(0, 0), (3, 1), (4, 0), (0, 3), (2, 2), (4, 3), (1, 4), (3, 4), (4, 4)];
        // The first four bracketing taps write separate channels, so every weight is observable.
        Half4[] halfD = [Half4.UnitX, Half4.UnitY, Half4.One, Half4.UnitZ, Half4.UnitW, new(1, 0, 1, 0), new(1, 1, 0, 0), new(0, 1, 1, 0), new(0, 0, 1, 1)];
        Half4[] halfS = Array.ConvertAll(halfD, v => new Half4(v.W, v.X, v.Y, v.Z));
        var (diffuse, specular, _) = RunVoxelUpsample(size, size, 3, Enumerable.Repeat(0.125f, count).ToArray(),
            Enumerable.Repeat(new Half4(0.5f, 0.5f, 1, 0.5f), count).ToArray(), Enumerable.Repeat(new Half4(0, 0, 0, 0.5f), count).ToArray(),
            halfD, halfS, new Half4[offsets.Length], receiverOffsets: offsets);

        for (int i = 0; i < receivers.Length; ++i)
            Expect(receivers[i].X, receivers[i].Y, halfD[i], 0);
        // At X=1 the two rows cross Y=1/3 and 5/2, with horizontal fractions 1/3 and 1/2.
        Expect(1, 1, new Vector4(6, 3, 2, 2) / 13);
        Expect(1, 2, new Vector4(2, 1, 5, 5) / 13);
        Expect(4, 1, Vector4.Lerp(halfD[2], halfD[5], 1f / 3));
        Expect(2, 4, Vector4.Lerp(halfD[6], halfD[7], 0.5f));

        void Expect(int x, int y, Vector4 d, float tolerance = 0.001f)
        {
            Vector4 s = new(d.W, d.X, d.Y, d.Z);
            Assert.That(Vector4.Distance(diffuse[y * size + x], d), Is.LessThanOrEqualTo(tolerance), $"Mapped diffuse ({x},{y})");
            Assert.That(Vector4.Distance(specular[y * size + x], s), Is.LessThanOrEqualTo(tolerance), $"Mapped specular ({x},{y})");
        }
    }

    /// <summary>Checks one-dimensional mapped reconstruction when a whole axis has only one receiver.</summary>
    [TestCase(5, 1), TestCase(1, 5), NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiUpsampleClampsDegenerateMappedGrids(int width, int height)
    {
        byte[] offsets = width == 1 ? [2, 2, 0] : [1, 1, 0]; // Receivers at 1, 3, 4 along the long axis.
        Half4[] taps = [Half4.UnitX, Half4.UnitY, Half4.UnitZ];
        var (diffuse, specular, _) = RunVoxelUpsample(width, height, 0, Enumerable.Repeat(0.125f, 5).ToArray(),
            Enumerable.Repeat(new Half4(0.5f, 0.5f, 1, 0.5f), 5).ToArray(), Enumerable.Repeat(new Half4(0, 0, 0, 0.5f), 5).ToArray(),
            taps, taps, new Half4[taps.Length], receiverOffsets: offsets);
        Half4[] expected = [taps[0], taps[0], new(0.5f, 0.5f, 0, 0), taps[1], taps[2]];
        Assert.That(diffuse, Is.EqualTo(expected));
        Assert.That(specular, Is.EqualTo(expected));
    }

    /// <summary>Checks that opposite receiver tilts modulate each lobe's RGB without changing alpha or lighting a rejected surface.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiUpsampleAppliesNormalResponseOnlyToMatchingSurfaces()
    {
        // Phase zero samples the four corners. All carry the same radiance, +Z normal and response.
        const int size = 4, positive = size + 1, negative = size + 2, nearer = 2 * size + 1, farther = 2 * size + 2, side = 1;
        float[] depth = Enumerable.Repeat(0.125f, size * size).ToArray();
        Half4[] normals = Enumerable.Repeat(new Half4(0.5f, 0.5f, 1, 0.5f), depth.Length).ToArray();
        Half4[] emissive = Enumerable.Repeat(new Half4(0, 0, 0, 0.5f), depth.Length).ToArray(); // +Z oct = (0.5, 0.5).
        normals[positive] = normals[nearer] = new Half4(0.625f, 0.5f, 1, 0.5f);
        normals[negative] = normals[farther] = new Half4(0.375f, 0.5f, 1, 0.5f);
        depth[nearer] = 0.5f;
        depth[farther] = 0.03125f;
        normals[side] = new Half4(1, 0.5f, 0.5f, 1);
        Vector4 sourceD = new(0.5f, 0.25f, 0.125f, 0.25f), sourceS = new(0.25f, 0.5f, 0.125f, 0.5f);
        var (diffuse, specular, _) = RunVoxelUpsample(size, size, 0, depth, normals, emissive,
            Taps(sourceD), Taps(sourceS), Taps(new Half4(1, 0, -0.5f, 0)));

        ExpectDirection(positive, 1);
        ExpectDirection(negative, -1);
        foreach (int pixel in new[] { nearer, farther, side })
        {
            Assert.That(diffuse[pixel], Is.EqualTo(Half4.Zero), $"Rejected diffuse at pixel {pixel}.");
            Assert.That(specular[pixel], Is.EqualTo(Half4.Zero), $"Rejected specular at pixel {pixel}.");
        }

        static Half4[] Taps(Half4 value) => [value, value, value, value];

        void ExpectDirection(int pixel, int sign)
        {
            Vector4 d = diffuse[pixel], s = specular[pixel];
            Assert.That(sign * (d.X - sourceD.X), Is.GreaterThan(0f), $"Diffuse should follow the receiver tilt at pixel {pixel}.");
            Assert.That(sign * (s.Y - sourceS.Y), Is.LessThan(0f), $"The negative specular slope should reverse the contrast at pixel {pixel}.");
            Assert.That(d.W, Is.EqualTo(sourceD.W).Within(1f / 1024), "Diffuse visibility must not be modulated.");
            Assert.That(s.W, Is.EqualTo(sourceS.W).Within(1f / 1024), "Specular alpha must not be modulated.");
        }
    }

    /// <summary>Checks the one-pixel specular horizon on both sides of a bevel before blending already-attenuated history.</summary>
    /// <param name="phase">The half-rate representative phase.</param>
    [TestCase(0), TestCase(1), TestCase(2), TestCase(3)]
    [NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiUpsampleFiltersSpecularHorizonBeforeHistory(int phase)
    {
        const int size = 12, count = size * size, islandX = 9, islandY = 2, island = islandY * size + islandX;
        Half4 sourceD = new(0.5f, 0.25f, 0.125f, 0.625f);
        Vector4 sourceS = new(0.75f, 0.5f, 0.25f, 0.375f);
        float[] depth = new float[count];
        Half4[] normals = new Half4[count], emissive = new Half4[count];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            var (z, tilt, face) = Surface(x, y);
            int i = y * size + x;
            depth[i] = z;
            // Shading is normalize(0, tilt, 1). All faces have oct X=0.5 and nonnegative Z; both encodings are exact in FP16.
            normals[i] = new Half4(0.5f, (1 + tilt) * 0.5f, 1, 0.5f);
            emissive[i] = new Half4(0, 0, 0, 0.5f + 0.5f * face.Y / (MathF.Abs(face.Y) + face.Z));
        }

        // Each aligned 2x2 block has one traced and three reconstructed receivers in every phase.
        // Rows 2-3 are cold. Rows 4-5 have full spatial support and valid, rough, stationary history.
        float crossWeight = 0.75f * MathF.Pow(16f / 17, 6); // cos(+Z, bevel)^12 = (4/sqrt(17))^12.
        UpsampleHistory history = new(count, default);
        for (int y = 4; y <= 5; y++)
        for (int x = 4; x <= 5; x++)
        {
            int i = y * size + x;
            history.Geometry[i] = PackedReceiver(128, x == 4 ? (byte)128 : (byte)153, 385);
            history.Diffuse[i] = sourceD;
            history.Specular[i] = CurrentSpecular(x, y) + new Vector4(1f / 32, -1f / 32, 1f / 128, 0.5f);
        }
        history.Geometry[island] = PackedReceiver(128, 128, 129);
        history.Diffuse[island] = sourceD;
        history.Specular[island] = CurrentSpecular(islandX, islandY) with { W = 0.875f };

        var (diffuse, specular, geometry) = RunVoxelUpsample(size, size, phase, depth, normals, emissive,
            Enumerable.Repeat(sourceD, count / 4).ToArray(), Enumerable.Repeat((Half4)sourceS, count / 4).ToArray(),
            new Half4[count / 4], history, fov: MathF.PI / 2);
        for (int y = 2; y <= 5; y++)
        for (int x = 4; x <= 5; x++)
        {
            Vector4 expected = CurrentSpecular(x, y);
            // At full confidence R/G hit the two attenuated bounds (constant taps, 0.015 pad). B proves history was not discarded.
            if (y >= 4)
                expected += (1 - Alpha) * new Vector4(0.015f, -0.015f, 1f / 128, 0);
            Expect(x, y, expected);
        }
        // Only phase 3 traces (9,2). On the three unsupported phases preserve even the old alpha, with no second horizon factor.
        Expect(islandX, islandY, phase == 3 ? CurrentSpecular(islandX, islandY) : history.Specular[island]);
        AssertReceiverGeometry(geometry[island], PackedReceiver(128, 128, 129, phase == 3 ? 0 : 1), "Isolated receiver age");

        static (float Depth, float Tilt, Vector3 Face) Surface(int x, int y)
        {
            if (x == islandX && y == islandY) return (0.5f, 0, Vector3.UnitY);
            if (y < 2) return (0.25f, 0, Vector3.UnitZ);                     // Bright, different depth next to the cold block.
            if (x == 3 && y == 3) return (0.125f, -0.875f, -Vector3.UnitY); // Bright, same depth but incompatible shading normal.
            return x < 5 ? (0.125f, 0, Vector3.UnitY) : (0.125f, 0.25f, new Vector3(0, 7, 1));
        }

        Vector4 CurrentSpecular(int x, int y)
        {
            var center = Surface(x, y);
            float sum = 0, weights = 0;
            for (int ty = y - 1; ty <= y + 1; ty++)
            for (int tx = x - 1; tx <= x + 1; tx++)
            {
                var tap = Surface(tx, ty);
                if (tap.Depth != center.Depth || tap.Tilt < 0) continue; // The stray facet has cosine 8/sqrt(113) < 0.8 with +Z.
                // Square 90-degree camera: screen-right is +X, screen-down is +Y. No shader matrices or trace coordinates in the reference.
                Vector3 incident = Vector3.Normalize(new Vector3((2f * tx + 1) / size - 1, (2f * ty + 1) / size - 1, -1));
                Vector3 reflection = Vector3.Reflect(incident, Vector3.Normalize(new Vector3(0, tap.Tilt, 1)));
                float h = Math.Clamp(1 + 1.3f * Vector3.Dot(reflection, Vector3.Normalize(tap.Face)), 0, 1);
                float w = tx == x && ty == y ? 1 : tap.Tilt == center.Tilt ? 0.75f : crossWeight;
                sum += w * h * h;
                weights += w;
            }
            float horizon = sum / weights;
            return sourceS * new Vector4(horizon, horizon, horizon, 1);
        }

        void Expect(int x, int y, Vector4 expected)
        {
            int i = y * size + x;
            const float tolerance = 1f / 1024; // RGBA16F input history and output rounding; below the smallest retained RGB tag.
            Assert.That(Vector4.Distance(diffuse[i], sourceD), Is.LessThan(tolerance), $"Phase {phase} diffuse/visibility ({x},{y}): read {diffuse[i]}.");
            Assert.That(Vector4.Distance(specular[i], expected), Is.LessThan(tolerance), $"Phase {phase} specular RGBA ({x},{y}): expected {expected}, read {specular[i]}.");
        }
    }

    /// <summary>Checks full-pixel reprojection and per-tap rejection after current-phase spatial reconstruction.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiUpsampleReprojectsOnTheFullPixelGrid()
    {
        const int size = 8, half = 4, depthCode = 257; // reverse-Z 1/4, log2 = -2.
        float[] depth = Enumerable.Repeat(0.25f, size * size).ToArray();
        // Shading normal +Z, geometry normal +X. The chosen response makes current gains 3/4 and 9/8.
        var normals = Enumerable.Repeat(new Half4(0.5f, 0.5f, 1, 1), depth.Length).ToArray();
        var emissive = Enumerable.Repeat(new Half4(0, 0, 0, 0.5f), depth.Length).ToArray();
        var response = Enumerable.Repeat(new Half4(0.25f, 0, -0.125f, 0), half * half).ToArray();
        Half4[] halfD = new Half4[half * half], halfS = new Half4[halfD.Length];
        for (int y = 0; y < half; y++)
        for (int x = 0; x < half; x++)
        {
            halfD[y * half + x] = DiffusePulse(TraceLabel(x, y));
            halfS[y * half + x] = SpecularPulse(TraceLabel(x, y));
        }
        Color32 plane = PackedReceiver(128, 128, depthCode);
        UpsampleHistory history = new(depth.Length, plane);
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            history.Diffuse[y * size + x] = DiffusePulse(Past(x, y));
            history.Specular[y * size + x] = SpecularPulse(Past(x, y));
        }

        Move(4, 2, -3, -1, 192); // Nonrepresentative (4,2) was full pixel (1,1) at twice the reverse-Z.
        history.Geometry[size + 1] = PackedReceiver(128, 128, 129);
        history.Geometry[2 * size + 2] = PackedReceiver(128, 255, depthCode); // +Y, same depth.
        history.Geometry[2 * size + 3] = PackedReceiver(128, 128, 129);       // +Z, wrong depth.
        history.Material[2 * size + 5].A = 0;                                // Explicit reset, despite zero motion.
        history.Geometry[2 * size + 6] = PackedReceiver(128, 128, 0, 2);      // Invalid depth even with nonzero age and matching normal.
        history.Material[2 * size + 6].A = 255;                               // Expected previous log depth near zero.
        Move(7, 2, 0.5f, 0);                                                 // Exactly outside the right edge.

        history.Geometry[0] = PackedReceiver(128, 128, depthCode + 3);
        history.Geometry[1] = PackedReceiver(128, 128, depthCode + 4);
        history.Geometry[2] = PackedReceiver(167, 128, depthCode); // Decoded dot with +Z = 0.9115, inside the packed normal guard.
        history.Geometry[3] = PackedReceiver(168, 128, depthCode); // 0.9056: passes the unquantized 0.9 cutoff, not the packed one.
        history.Geometry[4] = PackedReceiver(128, 128, 513);       // Would match an invalid material code decoded as a -2-stop delta.
        history.Material[4].A = 0;

        history.Geometry[5 * size + 5] = history.Geometry[6 * size + 4] = history.Geometry[6 * size + 5] = default;
        Move(0, 5, 4.5f, 0.5f);  // (4,5) is the sole surviving tap, with exactly 1/4 weight.
        Move(1, 5, 3.75f, 0.5f); // Same footprint, only 1/8 valid.
        Move(0, 6, 1.25f, -1.5f); // Four valid previous full pixels at (1.25,4.5).
        history.Geometry[4 * size + 7] = default;
        Move(2, 6, 4.5f, -2.5f); // Three different full pixels survive at (6.5,3.5).

        var (diffuse, specular, geometry) = RunVoxelUpsample(size, size, 1, depth, normals, emissive, halfD, halfS, response, history);
        // Fractional trace coordinates for phase 1: representatives x={1,2,5,6}, y={0,3,4,7}.
        float[] traceX = [0, 0, 1, 4f / 3, 5f / 3, 2, 3, 3], traceY = [0, 1f / 3, 2f / 3, 1, 2, 7f / 3, 8f / 3, 3];
        Expect(4, 2, Past(1, 1));
        Expect(6, 4, Past(6, 4)); // Zero motion on a current representative still accumulates.
        Expect(2, 2); Expect(3, 2); Expect(5, 2); Expect(6, 2); Expect(7, 2);
        Expect(0, 0, Past(0, 0)); Expect(1, 0); Expect(2, 0, Past(2, 0)); Expect(3, 0); Expect(4, 0);
        Expect(0, 5, Past(4, 5)); Expect(1, 5);
        Expect(0, 6, (3 * Past(1, 4) + Past(2, 4) + 3 * Past(1, 5) + Past(2, 5)) / 8);
        Expect(2, 6, (Past(6, 3) + Past(7, 3) + Past(6, 4)) / 3);

        static float TraceLabel(float x, float y) => 8 + 2 * x + 3 * y;
        static float Past(int x, int y) => 24 + (17 * (size * y + x) % (size * size)) * 0.5f;

        void Move(int x, int y, float dx, float dy, byte materialCode = 128)
        {
            history.Motion[y * size + x] = new Half2(dx / size, dy / size);
            history.Material[y * size + x].A = materialCode;
        }

        void Expect(int x, int y, float? historyLabel = null)
        {
            // Linear trace labels make the current two-dimensional interpolation analytic, independently of reprojection.
            float label = TraceLabel(traceX[x], traceY[y]);
            Vector4 d = DiffusePulse(label) * new Vector4(0.75f, 0.75f, 0.75f, 1), s = SpecularPulse(label) * 1.125f;
            if (historyLabel is { } previous)
            {
                d = Vector4.Lerp(DiffusePulse(previous), d, Alpha);
                s = Vector4.Lerp(SpecularPulse(previous), s, Alpha);
            }
            int i = y * size + x;
            AssertVector(diffuse[i], d, $"Full-grid diffuse ({x},{y})");
            AssertVector(specular[i], s, $"Full-grid specular ({x},{y})");
            AssertReceiverGeometry(geometry[i], plane, $"Current receiver ({x},{y})");
        }
    }

    /// <summary>Checks phase variation at representatives, light switches and roughness-specific specular retention in both history modes.</summary>
    [TestCase(false), TestCase(true), NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiUpsampleSeparatesLightingChangesAndSpecularRoughness(bool interleavedDiffuse)
    {
        const int patchWidth = 8, height = 4;
        const float keep = 1 - Alpha;
        Vector4 dark = new(0, 0, 0, 0.5f), lit = new(1, 0.5f, 0.25f, 0.5f);
        Vector4 stableD = new(0.5f, 0.25f, 0.125f, 0.5f), oldD = stableD with { X = 0.5078125f, W = 0.5078125f };
        Vector4 stableS = new(0.125f, 0.25f, 0.5f, 0.25f), oldS = stableS with { Z = 0.5078125f, W = 0.875f };
        (Vector4 D, Vector4 PriorD, Vector4 S, Vector4 PriorS, byte Roughness, float KeepD, float KeepS)[] patches =
        [
            (dark, lit with { W = oldD.W }, stableS, oldS, 255, 0, keep), // Diffuse switches off, visibility still accumulates.
            (lit, dark, stableS, oldS, 255, 0, keep),                     // Diffuse switches on.
            (new(0.2126f, 0.2126f, 0.2126f, 1), Vector4.UnitX with { W = 1 }, stableS, oldS, 255, 0, keep), // Same luminance, different color.
            (stableD, oldD, dark, lit, 255, keep, 0),                     // Specular switches off.
            (stableD, oldD, lit, dark, 255, keep, 0),                     // Specular switches on.
            (stableD, oldD, stableS, oldS, 255, keep, keep),
            (stableD, oldD, stableS, oldS, 0, keep, keep * keep * keep),
        ];
        int width = patchWidth * patches.Length, count = width * height;
        UpsampleHistory history = new(count, PackedReceiver(128, 128, 385));
        Half4[] halfD = new Half4[count / 4], halfS = new Half4[halfD.Length];
        for (int i = 0; i < count; i++)
        {
            var patch = patches[i % width / patchWidth];
            history.Diffuse[i] = patch.PriorD;
            history.Specular[i] = patch.PriorS;
            history.Material[i].G = patch.Roughness;
        }
        for (int i = 0; i < halfD.Length; i++)
        {
            var patch = patches[i % (width / 2) / (patchWidth / 2)];
            halfD[i] = patch.D;
            halfS[i] = patch.S;
        }
        // Adjacent phase-zero representatives: same amplitude change, but the second used to be a nearer occluder.
        int representative = 5 * patchWidth + 3;
        history.Diffuse[representative] = history.Diffuse[representative + 1] = PhaseSample(stableD);
        history.Specular[representative] = PhaseSample(stableS);
        history.Geometry[representative + 1] = PackedReceiver(128, 128, 129);
        history.Diffuse[3] = new Half4(1f / 128, 0, 0, dark.W); // Too dim to trip the legacy light-switch threshold.
        var (diffuse, specular, _) = RunVoxelUpsample(width, height, 0, Enumerable.Repeat(0.125f, count).ToArray(),
            Enumerable.Repeat(new Half4(0.5f, 0.5f, 1, 0.5f), count).ToArray(), Enumerable.Repeat(new Half4(0, 0, 0, 0.5f), count).ToArray(),
            halfD, halfS, new Half4[halfD.Length], history, interleavedDiffuse: interleavedDiffuse);
        Assert.That(Vector4.Distance(diffuse[representative], ExpectedPhaseBlend(stableD, interleavedDiffuse)), Is.LessThan(0.0006f), "Single-tap diffuse history");
        Assert.That(Vector4.Distance(specular[representative], ExpectedPhaseBlend(stableS, false)), Is.LessThan(0.0006f), "Specular must keep its original clamp");
        AssertVector(diffuse[representative + 1], stableD, "Disoccluded representative must not reuse the same phase fluctuation");
        AssertVector(diffuse[3], interleavedDiffuse ? dark : Vector4.Lerp(dark, history.Diffuse[3], keep), "Extinguished single-tap diffuse");
        for (int p = 0; p < patches.Length; p++)
        {
            var patch = patches[p];
            int i = width + p * patchWidth + 3; // A nonrepresentative receiver wholly inside the constant patch.
            Vector4 d = Vector4.Lerp(patch.D, patch.PriorD, patch.KeepD) with { W = patch.D.W + keep * (patch.PriorD.W - patch.D.W) };
            Vector4 s = Vector4.Lerp(patch.S, patch.PriorS, patch.KeepS) with { W = patch.S.W };
            Assert.That(Vector4.Distance(diffuse[i], d), Is.LessThan(0.0006f), $"Diffuse lighting patch {p}, including visibility");
            Assert.That(Vector4.Distance(specular[i], s), Is.LessThan(0.0006f), $"Specular lighting patch {p}, including current alpha");
        }
    }

    /// <summary>Checks that lobe disagreement affects retention only on a compatible receiver with unchanged lighting.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiUpsampleUsesLobeVarianceOnlyOnValidHistory()
    {
        const int width = 32, height = 4, count = width * height;
        Vector4 current = new(0.25f, 0, 0, 0.5f), previous = new(0.375f, 0, 0, 0.5f);
        UpsampleHistory history = new(count, PackedReceiver(128, 128, 385));
        Array.Fill(history.Diffuse, (Half4)previous);
        history.Material[width + 12].A = 0;
        history.Diffuse[width + 13] = new Half4(0, 0.5f, 0, 0.5f);
        float[] tags = [0, -1, 1, 2]; // Quiet/noisy Only, then quiet/noisy Hybrid.
        Half4[] spec = new Half4[count / 4];
        for (int i = 0; i < spec.Length; i++) spec[i] = new Half4(0, 0, 0, tags[i % (width / 2) / 4]);
        var (d, s, _) = RunVoxelUpsample(width, height, 0, Enumerable.Repeat(0.125f, count).ToArray(),
            Enumerable.Repeat(new Half4(0.5f, 0.5f, 1, 0.5f), count).ToArray(), Enumerable.Repeat(new Half4(0, 0, 0, 0.5f), count).ToArray(),
            Enumerable.Repeat((Half4)current, spec.Length).ToArray(), spec, new Half4[spec.Length], history, interleavedDiffuse: true);
        for (int patch = 0; patch < tags.Length; patch++)
        {
            int i = width + 3 + patch * 8;
            float keep = (patch & 1) == 0 ? 1 - Alpha : MathF.Pow(1 - Alpha, 0.25f);
            Assert.That((float)d[i].X, Is.EqualTo(Vector4.Lerp(current, previous, keep).X).Within(0.0005));
            Assert.That((float)s[i].W, Is.EqualTo(patch < 2 ? 0f : 1f), "Noise metadata must never reach the resolved specular channel.");
        }
        AssertVector(d[width + 12], current, "No retention on a newly visible noisy receiver");
        AssertVector(d[width + 13], current, "High variance must not keep the old light color");
    }

    /// <summary>Checks mapped surface gating, edge rescue and coverage-weighted history at the full-resolution destination.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiUpsampleUsesMappedSupportForRescueAndHistory()
    {
        const int width = 8, height = 4, count = width * height;
        const int moving = width + 1, previous = width + 7, expired = 2 * width + 1, rescue = width + 5, hole = 2 * width + 6, outside = 3 * width + 3;
        // Actual receivers, row-major: (0,0) (3,1) (5,0) (6,0); (0,3) (2,2) (4,3) (7,2).
        byte[] offsets = [0, 3, 1, 0, 2, 0, 2, 1];
        float[] depth = Enumerable.Repeat(0.125f, count).ToArray();
        Half4[] normals = Enumerable.Repeat(new Half4(0.5f, 0.5f, 1, 0.5f), count).ToArray();
        Half4[] emissive = Enumerable.Repeat(new Half4(0, 0, 0, 0.5f), count).ToArray();
        depth[width + 3] = depth[outside] = 0.25f;           // Same normal, different depth.
        normals[3 * width] = new Half4(0.5f, 1, 0.5f, 0.5f); // Same depth, incompatible normal.
        emissive[3 * width] = Half4.UnitW;
        depth[rescue] = depth[6] = 0.5f;
        depth[hole] = 0.75f; // A former nominal representative, with no actual trace on its new surface.
        Half4[] halfD = new Half4[offsets.Length], halfS = new Half4[offsets.Length];
        for (int i = 0; i < offsets.Length; ++i)
        {
            halfD[i] = DiffusePulse(8 + 8 * i);
            halfS[i] = SpecularPulse(8 + 8 * i);
        }

        UpsampleHistory history = new(count, default);
        history.Motion[moving] = new Half2(6f / width, 0);
        history.Geometry[previous] = PackedReceiver(128, 128, 385, 1);
        history.Geometry[expired] = PackedReceiver(128, 128, 385, 3);
        history.Geometry[rescue] = history.Geometry[hole] = PackedReceiver(128, 128, 385); // Stale depth, matching normal.
        Array.Fill(history.Diffuse, (Half4)DiffusePulse(80));
        Array.Fill(history.Specular, (Half4)(SpecularPulse(80) with { W = 1 }));
        var (diffuse, specular, geometry) = RunVoxelUpsample(width, height, 3, depth, normals, emissive,
            halfD, halfS, new Half4[offsets.Length], history, receiverOffsets: offsets);

        // At (1,1), labels 8 and 48 survive with weights 6/13 and 2/13. Only that coverage updates the moving receiver.
        float current = (6 * 8 + 2 * 48) / 8f;
        Expect(moving, 80 + (current - 80) * (8f / 13 * Alpha), PackedReceiver(128, 128, 385, 2));
        Expect(expired, (2 * 8 + 5 * 48) / 7f, PackedReceiver(128, 128, 385)); // Age 3 cannot carry partial support again.
        // (5,1) weights are (5/8, 0, 1/4, 1/8). The zero-weight right neighbor is inside their bounding box and is the only match.
        Expect(rescue, 32, PackedReceiver(128, 128, 129));
        Expect(outside, 16, PackedReceiver(128, 128, 257)); // Only the block above matches, at actual (3,1) rather than nominal (2,1).
        Assert.That(diffuse[hole], Is.EqualTo(Half4.Zero));
        Assert.That(specular[hole], Is.EqualTo(Half4.Zero));
        Assert.That(geometry[hole], Is.EqualTo(default(Color32)), "A disoccluded hole must not seed history.");

        void Expect(int pixel, float label, Color32 packed)
        {
            Vector4 d = diffuse[pixel];
            AssertVector(d with { W = 1 }, DiffusePulse(label), $"Mapped support diffuse RGB at {pixel}");
            // Renormalizing the surviving 7/13 weight can store unit visibility one FP16 step below 1.
            float minVisibility = pixel == expired ? 1f - 1f / 2048 : 1f;
            Assert.That(d.W, Is.InRange(minVisibility, 1f), $"Mapped diffuse visibility at {pixel}");
            AssertVector(specular[pixel], SpecularPulse(label), $"Mapped support specular at {pixel}");
            AssertReceiverGeometry(geometry[pixel], packed, $"Mapped receiver at {pixel}");
        }
    }

    /// <summary>Checks coverage-weighted edge reconstruction and bounds the reuse of incomplete footprints to the same receiver.</summary>
    [Test, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
    public void VulkanCompactRasterGiUpsampleBoundsHistoryOnlyHolesAndClearsDisocclusions()
    {
        const int width = 8, height = 4, count = width * height, thinCode = 8578;
        const int fresh = width + 1, twiceMissed = width + 2, expired = width + 3, wrongDepth = width + 4, wrongNormal = width + 5;
        const int reset = width + 6, mixed = 2 * width + 2, previousFresh = 2 * width + 6, sky = 2 * width + 7;
        // Fractional log depth rounds up; its high code byte (33) must survive next to the two age bits.
        float[] depth = Enumerable.Repeat(MathF.Pow(2f, -67f - 0.75f / 128), count).ToArray();
        var normals = Enumerable.Repeat(new Half4(0.5f, 0.5f, 0, 0.5f), count).ToArray(); // -Z thin surface over a +X wall.
        var emissive = Enumerable.Repeat(new Half4(0, 0, 0, 0.5f), count).ToArray();
        foreach (int y in new[] { 0, 3 })
        foreach (int x in new[] { 0, 3, 4, 7 }) // All phase-zero traces (including every fallback candidate) are on the wall.
        {
            depth[y * width + x] = 0.5f;
            normals[y * width + x] = new Half4(1, 0.5f, 0.5f, 1);
        }
        depth[sky] = 0;
        var halfD = Enumerable.Repeat(new Half4(2, 0.5f, 0.75f, 1), width * height / 4).ToArray();
        var halfS = Enumerable.Repeat(new Half4(0.5f, 2, 0.25f, 0.5f), halfD.Length).ToArray();
        UpsampleHistory history = new(count, PackedReceiver(255, 255, thinCode));
        for (int i = 0; i < count; i++)
        {
            float tag = (i + 1) / 64f;
            history.Diffuse[i] = new Half4(0.5f + tag, 0.25f, tag, 0.375f);
            history.Specular[i] = new Half4(tag, 0.75f - tag, 0.25f, 0.625f);
        }
        history.Motion[fresh] = new Half2(5f / width, 1f / height); // (1,1) was (6,2), age zero.
        history.Geometry[twiceMissed] = PackedReceiver(255, 255, thinCode, 2);
        history.Geometry[expired] = PackedReceiver(255, 255, thinCode, 3);
        history.Geometry[wrongDepth] = PackedReceiver(255, 255, 129);
        history.Geometry[wrongNormal] = PackedReceiver(128, 255, thinCode);
        history.Material[reset].A = 0;
        history.Motion[mixed] = new Half2(0.5f / width, -1f / height); // Half the footprint has age 2; the other half is expired.
        // On the bottom row the bracket at x=5,6 has one bright wall tap (x=4) and one sky tap (x=7).
        // Only x=5 has previous lighting for this surface; x=6 must fall back to the current wall tap.
        const int edge = 3 * width + 5;
        depth[edge] = depth[edge + 1] = 0.5f;
        normals[edge] = normals[edge + 1] = normals[0];
        depth[edge + 2] = 0;
        history.Geometry[edge] = PackedReceiver(255, 128, 129, 2);

        // The representative at (0,0) now has support. Age 3 is still eligible for a normal blend, and must be reset to 0.
        halfD[0] = DiffusePulse(16); halfS[0] = SpecularPulse(16);
        history.Diffuse[0] = DiffusePulse(48); history.Specular[0] = SpecularPulse(48);
        history.Geometry[0] = PackedReceiver(255, 128, 129, 3);

        var (diffuse, specular, geometry) = RunVoxelUpsample(width, height, 0, depth, normals, emissive, halfD, halfS, new Half4[halfD.Length], history);
        ExpectCarry(fresh, previousFresh, 1);
        ExpectCarry(twiceMissed, twiceMissed, 3);
        ExpectCarry(mixed, twiceMissed, 3);
        const float edgeWeight = (2f / 3f) * Alpha;
        Vector4 edgeD = Vector4.Lerp(history.Diffuse[edge], halfD[6], edgeWeight);
        Vector4 edgeS = Vector4.Lerp(history.Specular[edge], halfS[6], edgeWeight) with { W = ((Vector4)halfS[6]).W };
        Assert.That(Vector4.Distance(diffuse[edge], edgeD), Is.LessThan(0.001f), "Only the covered two thirds supply new diffuse");
        Assert.That(Vector4.Distance(specular[edge], edgeS), Is.LessThan(0.001f), "Only the covered two thirds supply new specular");
        AssertReceiverGeometry(geometry[edge], PackedReceiver(255, 128, 129, 3), "One-sided footprint age");
        AssertVector(diffuse[edge + 1], halfD[6], "Disoccluded edge must use its matching spatial diffuse tap");
        AssertVector(specular[edge + 1], halfS[6], "Disoccluded edge must use its matching spatial specular tap");
        foreach (int pixel in new[] { expired, wrongDepth, wrongNormal, reset, sky })
        {
            AssertVector(diffuse[pixel], pixel == sky ? Vector4.UnitW : Vector4.Zero, $"No carried diffuse at {pixel}");
            AssertVector(specular[pixel], Vector4.Zero, $"No carried specular at {pixel}");
            Assert.That(geometry[pixel], Is.EqualTo(default(Color32)), $"Pixel {pixel} must not seed another frame's history.");
        }
        AssertVector(diffuse[0], Vector4.Lerp(history.Diffuse[0], halfD[0], Alpha), "Recovered diffuse");
        AssertVector(specular[0], Vector4.Lerp(history.Specular[0], halfS[0], Alpha), "Recovered specular");
        AssertReceiverGeometry(geometry[0], PackedReceiver(255, 128, 129), "Recovered receiver");

        void ExpectCarry(int pixel, int previous, int age)
        {
            AssertVector(diffuse[pixel], history.Diffuse[previous], $"History-only diffuse at {pixel}");
            AssertVector(specular[pixel], history.Specular[previous], $"History-only specular at {pixel}");
            AssertReceiverGeometry(geometry[pixel], PackedReceiver(255, 255, thinCode, age), $"History-only receiver at {pixel}");
        }
    }

    private sealed class UpsampleHistory(int count, Color32 surface)
    {
        public readonly Half2[] Motion = new Half2[count];
        public readonly Color32[] Material = Enumerable.Repeat(new Color32(0, 255, 0, 128), count).ToArray();
        public readonly Half4[] Diffuse = new Half4[count];
        public readonly Half4[] Specular = new Half4[count];
        public readonly Color32[] Geometry = Enumerable.Repeat(surface, count).ToArray();
    }

    private static Color32 PackedReceiver(byte octX, byte octY, int depthCode, int age = 0) =>
        new(octX, octY, (byte)(depthCode & 255), (byte)((depthCode >> 8) | (age << 6)));

    private static void AssertReceiverGeometry(Color32 actual, Color32 expected, string probe)
    {
        Assert.That((actual.B, actual.A), Is.EqualTo((expected.B, expected.A)), $"{probe}: packed depth and miss age");
        // Oct coordinates at a UNORM half-step can round to either adjacent byte.
        Assert.That((int)actual.R, Is.EqualTo((int)expected.R).Within(1), $"{probe}: oct X");
        Assert.That((int)actual.G, Is.EqualTo((int)expected.G).Within(1), $"{probe}: oct Y");
    }

    private static (Half4[] Diffuse, Half4[] Specular, Color32[] Geometry) RunVoxelUpsample(int width, int height, int phase, float[] depth,
        Half4[] normals, Half4[] emissive, Half4[] halfD, Half4[] halfS, Half4[] response, UpsampleHistory? history = null, float fov = 1e-9f,
        bool interleavedDiffuse = false, byte[]? receiverOffsets = null)
    {
        int halfWidth = (width + 1) / 2, halfHeight = (height + 1) / 2;
        float alpha = history is null ? 1f : Alpha;
        history ??= new UpsampleHistory(depth.Length, PackedReceiver(128, 128, 385));
        using SceneHarness harness = new(GraphicsBackend.VulkanCompact, textureHeapMb: 8);
        RenderingSystem system = harness.System;
        Assert.That(system.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        // This exact rotation sends +X to -Z. The default near-parallel rays keep axis-aligned grazing horizons at 1 in FP32.
        World3DCamera eye = new(default, new Quaternion(0.5f, 0.5f, -0.5f, 0.5f), fov, 0.125f);
        Assert.That(World3DView.TryCreate(eye, new Extent2D((uint)width, (uint)height), null, out var view), Is.True);
        using var views = system.CreateBuffer<World3DView>([view]);
        using Texture depthTex = CreateVoxelInput(system, width, height, Format.R32Float, depth);
        using Texture normalTex = CreateVoxelInput(system, width, height, Format.Rgba16Float, normals);
        using Texture emissiveTex = CreateVoxelInput(system, width, height, Format.Rgba16Float, emissive);
        using Texture halfDiffuse = CreateVoxelInput(system, halfWidth, halfHeight, Format.Rgba16Float, halfD);
        using Texture halfSpecular = CreateVoxelInput(system, halfWidth, halfHeight, Format.Rgba16Float, halfS);
        using Texture normalResponse = CreateVoxelInput(system, halfWidth, halfHeight, Format.Rgba16Float, response);
        using Texture? offsets = receiverOffsets is null ? null : CreateVoxelInput(system, halfWidth, halfHeight, Format.R8Uint, receiverOffsets);
        using Texture motion = CreateVoxelInput(system, width, height, Format.Rg16Float, history.Motion);
        using Texture material = CreateVoxelInput(system, width, height, Format.Rgba8Unorm, history.Material);
        using Texture prevD = CreateVoxelInput(system, width, height, Format.Rgba16Float, history.Diffuse);
        using Texture prevS = CreateVoxelInput(system, width, height, Format.Rgba16Float, history.Specular);
        using Texture prevG = CreateVoxelInput(system, width, height, Format.Rgba8Unorm, history.Geometry);
        using Texture outD = CreateVoxelOutput(system, width, height), outS = CreateVoxelOutput(system, width, height);
        using Texture outG = CreateVoxelInput(system, width, height, Format.Rgba8Unorm,
            Enumerable.Repeat(PackedReceiver(255, 255, 129, 3), depth.Length).ToArray(), TextureUsage.Storage | TextureUsage.TransferSource);
        RasterGiUpsampleRoot root = new(
            GPUTextureId.FromSampled(depthTex), GPUTextureId.FromSampled(normalTex), GPUTextureId.FromSampled(halfDiffuse), GPUTextureId.FromSampled(halfSpecular),
            GPUTextureId.FromStorage(outD), GPUTextureId.FromStorage(outS), (uint)width, (uint)height, (uint)halfWidth, (uint)halfHeight, (uint)phase,
            GPUTextureId.FromSampled(emissiveTex), GPUTextureId.FromSampled(normalResponse), GPUTextureId.FromSampled(motion), GPUTextureId.FromSampled(material),
            GPUTextureId.FromSampled(prevD), GPUTextureId.FromSampled(prevS), GPUTextureId.FromSampled(prevG), GPUTextureId.FromStorage(outG), alpha, views.View,
            interleavedDiffuse ? 1u : 0u, GPUTextureId.FromSampled(offsets), GPUTextureId.Invalid, GPUTextureId.Invalid);
        DispatchVoxelTestKernel(harness, "World3DRasterGiUpsample", root, width, height);
        return (ReadVoxelOutput<Half4>(system, outD), ReadVoxelOutput<Half4>(system, outS), ReadVoxelOutput<Color32>(system, outG));
    }
}
