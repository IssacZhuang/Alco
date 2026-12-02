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
    public void VulkanCompactVoxelGiUpsampleUsesCurrentRepresentativesAndRejectsForeignLight(int phase)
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
        Half4[] normals = Enumerable.Repeat(new Half4(0.5f, 0.5f, 1, 1), depth.Length).ToArray();
        depth[(y0 + 1) * width + x0 + 1] = 0.75f;                       // Foreground, same normal as the bright plane.
        normals[(y0 + 1) * width + x0 + 2] = new Half4(1, 0.5f, 0.5f, 1); // Side face, same depth as the plane.
        depth[(y0 + 2) * width + x0 + 2] = 0;                           // Sky between representatives.
        for (int dx = 0; dx <= 3; ++dx)
            depth[(height - 1) * width + x0 + dx] += dx / 32f; // Steep but affine reverse-Z on the last row.
        if (phase == 1)
        {
            // Only half tap (0,1), at full (1,3), belongs to this thin surface.
            Half4 thin = new(0.5f, 1, 0.5f, 1);
            normals[3 * width + 1] = normals[2 * width + 1] = normals[3 * width + 3] = thin;
        }

        using SceneHarness harness = new(GraphicsBackend.VulkanCompact, textureHeapMb: 8);
        RenderingSystem system = harness.System;
        Assert.That(system.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
        using Texture depthTex = CreateVoxelInput(system, width, height, Format.R32Float, depth);
        using Texture normalTex = CreateVoxelInput(system, width, height, Format.Rgba16Float, normals);
        using Texture halfDiffuse = CreateVoxelInput(system, halfWidth, halfHeight, Format.Rgba16Float, halfD);
        using Texture halfSpecular = CreateVoxelInput(system, halfWidth, halfHeight, Format.Rgba16Float, halfS);
        using Texture outD = CreateVoxelOutput(system, width, height), outS = CreateVoxelOutput(system, width, height);
        World3DScene.VoxelUpsampleRoot root = new(
            GPUTextureId.FromSampled(depthTex), GPUTextureId.FromSampled(normalTex), GPUTextureId.FromSampled(halfDiffuse), GPUTextureId.FromSampled(halfSpecular),
            GPUTextureId.FromStorage(outD), GPUTextureId.FromStorage(outS), width, height, halfWidth, halfHeight, (uint)phase, 0);
        DispatchVoxelTestKernel(harness, "World3DVoxelUpsample", root, width, height);
        Half4[] diffuse = ReadVoxelOutput(system, outD), specular = ReadVoxelOutput(system, outS);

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
}
