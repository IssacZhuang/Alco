using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;

namespace Alco.World3D.Test;

/// <summary>Checks the common diffuse ray result directly against a synthetic G-buffer.</summary>
[TestFixture, NonParallelizable, Category("AlcoGpu"), Category("VulkanCompact")]
public sealed class TestDiffuseScreenRay
{
    private const int Size = 20;
    private enum Kind : uint { Unresolved, Surface, Sky, Clear, Rejected, OpenHint }
    private enum End : uint { Invalid, Horizon, Hit, Ineligible, Sky, Range, Frustum, Occluded, Budget }
    private readonly record struct Ray(Vector3 Origin, float Range, Vector3 Direction, uint Budget);
    private readonly record struct Result(Kind Kind, End Reason, float Confidence, float ClearDistance, Vector2 Uv, int2 Pixel,
        Vector3 EyeRelative, float LinearDepth, Vector3 Direction, float Resolved, Vector3 Radiance, float ResidualWeight,
        uint CellAdvances, uint DepthLoads, uint HiZLoads, uint SkyProofs);

    /// <summary>Distinguishes finite clear prefixes, proven sky, and eligible surface hits.</summary>
    [Test]
    public void VulkanCompactReturnsOnlyVerifiedScreenEvidence()
    {
        // The camera looks along +X. A front-facing wall at X=6 occupies columns [8,12); all other depths are sky.
        Ray open = new(new Vector3(4, 0.25f, 0.25f), 8, new Vector3(0.8f, 0.6f, 0), 32);
        Ray hidden = open with { Origin = new Vector3(8, -3.5f, 0.25f) };
        Ray surface = open with { Origin = new Vector3(4, -2.25f, 0.25f) };
        Ray subpixel = open with { Direction = Vector3.UnitY, Range = 1f / 32, Budget = 1 };
        const float facing = 0.015f;
        Ray grazing = new(new Vector3(6 - facing, -0.625f, 0.25f), 2, new Vector3(facing, MathF.Sqrt(1 - facing * facing), 0), 32);
        Ray[] rays = [open with { Direction = Vector3.UnitY }, open, open with { Budget = 1 }, hidden, hidden with { Range = 1 },
            surface, surface with { Origin = surface.Origin + 0.5f * Vector3.UnitY }, surface with { Origin = surface.Origin + Vector3.UnitY },
            subpixel, subpixel with { Origin = 2 * subpixel.Origin }, subpixel with { Direction = -Vector3.UnitY }, grazing, open with { Range = 0 }];
        Result[] results = Trace(rays, (x, _) => x is >= 8 and < 12 ? 1f / 6 : 0, x => x switch
        {
            8 => Half4.UnitW, 10 => new Half4(4, 2, 1, 1), _ => new Half4(7, 3, 5, 0),
        });
        Assert.Multiple(() =>
        {
            Expect(0, Kind.Clear, End.Frustum, 3.75f, 0);  // Side exit at Y=X, not sky.
            Expect(1, Kind.Sky, End.Sky, 8, 1);          // Sky UV is the vanishing point, but the eye-relative endpoint is finite.
            // After one 2-pixel tile, Y/X = 0.2 at column 12: (0.25 + 0.6t)/(4 + 0.8t) = 0.2.
            Expect(2, Kind.Unresolved, End.Budget, 1.25f, 0);
            // At column 8, Y/X = -0.2: (-3.5 + 0.6t)/(8 + 0.8t) = -0.2. The wall hides everything from its entry.
            Expect(3, Kind.Unresolved, End.Occluded, 2.5f, 0);
            Expect(4, Kind.Clear, End.Range, 1, 0);       // Same corridor: the wall beyond range invalidates only the sky proof.
            Expect(5, Kind.Surface, End.Hit, 2.5f, 1);    // Eligible black in column 8.
            Expect(6, Kind.Surface, End.Ineligible, 2.5f, 0); // Bright but ineligible in column 9; still a confident geometric hit.
            Expect(7, Kind.Surface, End.Hit, 2.5f, 1, new Vector3(4, 2, 1));
            // The two +Y segments stay in wall texel (10,9): X=4 is in front, X=8 is hidden from the origin.
            Expect(8, Kind.Clear, End.Range, subpixel.Range, 0);
            Expect(9, Kind.Unresolved, End.Occluded, 0, 0);
            Expect(10, Kind.Rejected, End.Horizon, 0, 1); // -Y is below the receiver horizon: resolved black, no clear prefix.
            // At one meter the grazing ray reaches column 10; smoothstep(0, 0.02, facing) gives 27/32 screen weight.
            float confidence = results[11].Confidence;
            Assert.That(confidence, Is.EqualTo(27f / 32).Within(0.00001f), "Grazing surface confidence");
            Expect(11, Kind.Surface, End.Hit, 1, confidence, new Vector3(4, 2, 1));
            Expect(12, Kind.Unresolved, End.Invalid, 0, 0); // No observed geometry, no clearance.
        });

        void Expect(int i, Kind kind, End reason, float meters, float resolved, Vector3 light = default)
        {
            const float tolerance = 0.0001f;
            Result s = results[i];
            Ray ray = rays[i];
            string label = $"Ray {i} ({reason})";
            Assert.That((s.Kind, s.Reason, s.Resolved, s.Radiance), Is.EqualTo((kind, reason, resolved, light)), label);
            Assert.That(s.ResidualWeight, Is.EqualTo(1f - resolved), label + " exact world-space residual");
            Assert.That(s.Direction, Is.EqualTo(ray.Direction), label);
            if (kind == Kind.Surface) // These rays first traverse free space, but may not certify the entire contact texel.
                Assert.That(s.ClearDistance, Is.Positive.And.LessThanOrEqualTo(meters + tolerance), label + " clear prefix");
            else if (meters == 0f)
                Assert.That(s.ClearDistance, Is.Zero, label + " no verified clear prefix");
            else
                Assert.That(s.ClearDistance, Is.EqualTo(meters).Within(tolerance), label + " clear prefix from biased origin");
            if (kind is Kind.Unresolved or Kind.Rejected) return;

            Vector3 endpoint = ray.Origin + ray.Direction * meters;
            Vector3 projected = kind == Kind.Sky ? ray.Direction : endpoint;
            Vector2 uv = new(0.5f + 0.5f * projected.Y / projected.X, 0.5f - 0.5f * projected.Z / projected.X);
            int2 pixel = new(Math.Min((int)(uv.X * Size), Size - 1), (int)(uv.Y * Size));
            Assert.That(s.Confidence, Is.EqualTo(reason == End.Hit ? resolved : 1f), label);
            Assert.That(Vector3.Distance(s.EyeRelative, endpoint), Is.LessThan(tolerance), label + " finite endpoint");
            Assert.That(s.LinearDepth, Is.EqualTo(endpoint.X).Within(tolerance), label);
            Assert.That(Vector2.Distance(s.Uv, uv), Is.LessThan(tolerance), label + " UV");
            Assert.That(s.Pixel, Is.EqualTo(pixel), label);
        }
    }

    /// <summary>Separates a bounded foreground gap from actual wire contact, a wall, and an unobserved exit.</summary>
    [Test]
    public void VulkanCompactBracketsForegroundWireWithoutCertifyingItsInterior()
    {
        // Cross the column-8 wire in projection at 2.5 m (view X=10); its visible face is at X=2.
        // Extending the same ray to 32 m reaches the bright X=20 wall at 15 m, in column 12.
        Ray cross = new(new Vector3(8, -3.5f, 0.25f), 32, new Vector3(0.8f, 0.6f, 0), 40);
        Ray lateral = cross with { Direction = Vector3.UnitY, Range = 7 };
        Ray[] rays = [
            cross with { Range = 8 }, cross, cross with { Origin = cross.Origin with { Z = -0.25f } },
            cross with { Origin = new Vector3(1.2f, -0.9f, 0.1f) }, // Really hits the middle of the wire at 1 m.
            cross with { Range = 3.125f }, cross with { Range = 4.02f }, // End inside / just ~0.03 px beyond the wire.
            cross with { Budget = 3 }, // Two clear tiles, then the hidden texel; no budget for the exit.
            lateral with { Origin = new Vector3(8, 6.5f, 0.25f), Range = 32 }, // Column 19 continues to the frustum edge.
            cross with { Origin = new Vector3(8, -1.2f, 0.25f) }, // Starts inside the wire projection: no near-side bracket.
            cross with { Direction = Vector3.Normalize(new Vector3(1, 0.16f, 0)) }, // Vanishing point is sky in column 11.
            lateral, lateral with { Origin = lateral.Origin with { Z = -3.6f } }, // One vs two full pixels, same path and depth.
            lateral with { Origin = lateral.Origin with { Z = -6 }, Range = 9 }, // A wire then a real 5x5 foreground panel; exits both before range.
            lateral with { Origin = new Vector3(2.02f, -0.9f, 0.1f), Range = 3 }, // Within the contact slab, not a depth-separated layer.
            cross with { Origin = new Vector3(32, -0.27f * 32 + 0.33f, 0.05f), Range = 40,
                Direction = Vector3.Normalize(new Vector3(-1, 0.27f, 0)) }, // Behind at entry, crosses X=2 inside the texel toward the eye.
            cross with { Origin = cross.Origin with { Z = 4 } }, // Hits an adjacent bright face at column 9.056: no far-side bracket.
            lateral with { Origin = lateral.Origin with { Z = 5.6f } }, // Same one-pixel width, less depth separation.
            lateral with { Origin = lateral.Origin with { Z = 7.2f }, Range = 6.3f }, // Row 1: two certified strands.
            lateral with { Origin = lateral.Origin with { Z = 7.2f }, Range = 9.2f }, // Extending the identical pencil crosses a third.
        ];
        static float DepthAt(int x, int y)
        {
            bool foreground = y switch
            {
                >= 15 => x == 8 || x is >= 11 and <= 15, // No two-sided background through the second layer at row 17.
                >= 13 => x is 8 or 9,
                >= 10 => x is >= 8 and < 12,
                < 2 => x is 8 or 11 or 14,
                _ => x == 8,
            };
            if (foreground || x == 19) return y is 2 or 3 ? 1f / 3.2f : 1f / 2;
            if (x == 9 && y is >= 4 and < 8) return 1f / 11.25f;
            return y is >= 4 and < 13 && x is 12 or 13 ? 1f / 20 : 0;
        }
        Result[] results = Trace(rays, DepthAt, x => x == 8 ? new Half4(1, 3, 2, 1) : new Half4(4, 2, 1, 1));
        Assert.Multiple(() =>
        {
            Hint(0);
            Result later = results[1];
            Expect(1, Kind.Surface, End.Hit);
            Assert.That(later.Pixel.X, Is.EqualTo(12), "distant wall texel");
            Assert.That(later.Radiance, Is.EqualTo(new Vector3(4, 2, 1)));
            Assert.That(later.Resolved, Is.Positive.And.LessThan(1f), "the hidden interval still owns residual weight");
            Assert.That(later.Resolved, Is.EqualTo(later.Confidence));
            Endpoint(1, 15);
            Unknown(2); // Four solid foreground columns; the ray really exits them before 32 m.

            Result contact = results[3];
            Assert.That((contact.Kind, contact.Reason, contact.Pixel.X, contact.Resolved, contact.Radiance),
                Is.EqualTo((Kind.Surface, End.Hit, 8, 1f, new Vector3(1, 3, 2))), "a directly struck wire is an ordinary hit");
            Assert.That(contact.ClearDistance, Is.Positive.And.LessThanOrEqualTo(1.0001f));
            Endpoint(3, 1);
            Unknown(4);
            Unknown(5);
            Unknown(6, End.Budget);
            Assert.That(results[6].CellAdvances, Is.EqualTo(rays[6].Budget));
            Unknown(7, column: 19);
            Unknown(8, column: 0);
            Hint(9);
            Hint(10);
            Hint(11);
            Assert.That(results[10].Confidence, Is.GreaterThan(results[11].Confidence), "a wider hidden interval has less support");
            Unknown(12);
            Unknown(13);
            Unknown(14);
            Unknown(15);
            Hint(16);
            Assert.That(results[16].Confidence, Is.LessThan(results[10].Confidence), "a less separated foreground layer has less support");
            Hint(17);
            Assert.That(results[17].Confidence, Is.LessThan(results[10].Confidence), "two separately bracketed gaps have less support than one");
            Hint(18);
            Assert.That(results[18].Confidence, Is.GreaterThan(0.94f).And.LessThan(results[17].Confidence),
                "strong independent certificates stay uncertain without imposing a per-wire dark band");
            for (int i = 0; i < rays.Length; ++i)
            {
                Assert.That(results[i].ResidualWeight, Is.EqualTo(1 - results[i].Resolved), $"ray {i}: exact world residual");
                Assert.That(results[i].CellAdvances, Is.LessThanOrEqualTo(rays[i].Budget), $"ray {i}: crossing a foreground gap must respect the original walk budget");
                Assert.That(results[i].SkyProofs, Is.Zero, $"ray {i}: no infinity proof across a gap");
            }
        });

        void Expect(int i, Kind kind, End end, int column = 8)
        {
            Ray r = rays[i];
            float slope = 2f * column / Size - 1;
            float entryMeters = column == 0 ? 0 : (slope * r.Origin.X - r.Origin.Y) / (r.Direction.Y - slope * r.Direction.X);
            Assert.That((results[i].Kind, results[i].Reason), Is.EqualTo((kind, end)), $"ray {i}: classification");
            Assert.That(results[i].ClearDistance, Is.EqualTo(entryMeters).Within(0.0002f), $"ray {i}: prefix ends at near side in axial meters");
        }
        void Unknown(int i, End end = End.Occluded, int column = 8)
        {
            Expect(i, Kind.Unresolved, end, column);
            Assert.That((results[i].Confidence, results[i].Resolved, results[i].Radiance, results[i].EyeRelative, results[i].LinearDepth),
                Is.EqualTo((0f, 0f, Vector3.Zero, Vector3.Zero, 0f)), $"ray {i}: no provisional contact or light without an observed exit");
        }
        void Hint(int i)
        {
            Expect(i, Kind.OpenHint, End.Occluded);
            Assert.That(results[i].Confidence, Is.Positive.And.LessThan(1f), $"ray {i}: finite Only environment weight");
            Assert.That((results[i].Resolved, results[i].Radiance), Is.EqualTo((0f, Vector3.Zero)), $"ray {i}: not verified screen coverage");
            Endpoint(i, rays[i].Range);
        }
        void Endpoint(int i, float meters)
        {
            Vector3 end = rays[i].Origin + rays[i].Direction * meters;
            Assert.That(Vector3.Distance(results[i].EyeRelative, end), Is.LessThan(0.0002f), $"ray {i}: finite endpoint");
            Assert.That(results[i].LinearDepth, Is.EqualTo(end.X).Within(0.0002f), $"ray {i}: view depth in meters");
        }
    }

    /// <summary>Tests the decoded backing depth and keeps an actually contacted, certified ineligible wire opaque.</summary>
    [Test]
    public void VulkanCompactRequiresThePencilInFrontOfTheCertifiedBacking()
    {
        Vector3 direction = Vector3.Normalize(new Vector3(0, 4, 1));
        Ray behind = new(new Vector3(8, -7, -0.4f), 13, direction, 40);
        Ray between = behind with { Origin = behind.Origin * (5f / 8), Range = behind.Range * (5f / 8) };
        Ray contact = new(new Vector3(1.2f, -1.1f, 0.3f), 8, new Vector3(0.8f, 0.6f, 0), 40);
        // Two paths with identical projected geometry. Only the middle of their 8-pixel chord has non-sky
        // backing on BOTH sides, at X=6. Neither pencil ever directly visits that background on its axial walk.
        Result[] samples = Trace([between, behind, contact], (x, y) => y is 8 or 9 ? 0.5f : x is >= 5 and <= 9 ? 1f / 6 : 0,
            _ => new Half4(7, 3, 1, 0)); // The foreground's signed certificate must not change source eligibility.
        Assert.Multiple(() =>
        {
            Assert.That((samples[0].Kind, samples[0].Reason), Is.EqualTo((Kind.OpenHint, End.Occluded)), "X=5 lies between wire and backing");
            Assert.That(samples[0].Confidence, Is.Positive.And.LessThan(1f));
            Assert.That(samples[0].ClearDistance, Is.EqualTo(0.25f / direction.Z).Within(0.0002f));
            Assert.That(Vector3.Distance(samples[0].EyeRelative, between.Origin + direction * between.Range), Is.LessThan(0.0002f));
            Assert.That((samples[1].Kind, samples[1].Reason, samples[1].Confidence), Is.EqualTo((Kind.Unresolved, End.Occluded, 0f)),
                "X=8 is behind the certified backing and cannot borrow its open suffix");
            Assert.That(samples[1].ClearDistance, Is.EqualTo(0.4f / direction.Z).Within(0.0002f), "still frozen at the FIRST wire texel");
            Assert.That((samples[2].Kind, samples[2].Reason, samples[2].Pixel.Y, samples[2].Confidence),
                Is.EqualTo((Kind.Surface, End.Ineligible, 8, 1f)), "a tagged ineligible hit is not a hole or an emitter");
            Assert.That(Vector3.Distance(samples[2].EyeRelative, contact.Origin + contact.Direction), Is.LessThan(0.0002f));
            foreach (Result s in samples)
                Assert.That((s.Radiance, s.Resolved, s.ResidualWeight, s.SkyProofs), Is.EqualTo((Vector3.Zero, 0f, 1f, 0u)));
        });
    }

    /// <summary>Uses transverse screen support for an oblique wire, not for an equally oblique broad panel.</summary>
    [Test]
    public void VulkanCompactBracketsAnObliqueWireButNotAFourPixelPanel()
    {
        Vector3 direction = Vector3.Normalize(new Vector3(0, 2, 1));
        Ray wire = new(new Vector3(8, -7, -0.4f), 9.2f, direction, 40);
        Ray panel = wire with { Origin = wire.Origin with { Z = -5 } };
        Ray shallow = wire with { Origin = wire.Origin with { Z = -0.16f }, Range = 14.2f, Direction = Vector3.Normalize(new Vector3(0, 6.5f, 1)) };
        // The wire's shallow chord is 13 pixels, longer than the 8-pixel chord through the four-row panel.
        // All three exit before range. Only actual transverse support, not a scalar axial cutoff, distinguishes them.
        Result[] samples = Trace([wire, panel, shallow], (_, y) => y is 8 or 9 or >= 12 and < 16 ? 0.5f : 0, _ => Half4.UnitW);
        Assert.Multiple(() =>
        {
            Assert.That((samples[0].Kind, samples[0].Reason), Is.EqualTo((Kind.OpenHint, End.Occluded)));
            Assert.That(samples[0].Confidence, Is.Positive.And.LessThan(1f));
            Assert.That(samples[0].ClearDistance, Is.EqualTo(0.4f / direction.Z).Within(0.0002f));
            Assert.That(Vector3.Distance(samples[0].EyeRelative, wire.Origin + direction * wire.Range), Is.LessThan(0.0002f));
            Assert.That((samples[1].Kind, samples[1].Reason, samples[1].Confidence), Is.EqualTo((Kind.Unresolved, End.Occluded, 0f)));
            Assert.That(samples[1].ClearDistance, Is.EqualTo(0.2f / direction.Z).Within(0.0002f));
            Assert.That((samples[2].Kind, samples[2].Reason), Is.EqualTo((Kind.OpenHint, End.Occluded)));
            Assert.That(samples[2].Confidence, Is.GreaterThan(0.90f).And.LessThan(samples[0].Confidence));
            Assert.That(samples[2].ClearDistance, Is.EqualTo(0.16f / shallow.Direction.Z).Within(0.0002f));
            Assert.That(Vector3.Distance(samples[2].EyeRelative, shallow.Origin + shallow.Direction * shallow.Range), Is.LessThan(0.0002f));
            foreach (Result s in samples)
            {
                Assert.That((s.Radiance, s.Resolved, s.ResidualWeight, s.SkyProofs), Is.EqualTo((Vector3.Zero, 0f, 1f, 0u)));
                Assert.That(s.CellAdvances, Is.LessThanOrEqualTo(wire.Budget));
            }
        });
    }

    private static Result[] Trace(Ray[] rays, Func<int, int, float> depthAt, Func<int, Half4> sourceAt)
    {
        GPUDevice device = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.VulkanCompact, Headless = true });
        try
        {
            using RenderingSystem system = new(device, textureHeapByteCount: 2 << 20, bufferHeapByteCount: 2 << 20, uploadStagingByteCount: 64 << 10);
            using RenderContext context = new(system, uploadByteCount: 64 << 10);
            foreach (string library in new[] { "World3DSceneData", "World3DScreenTrace" })
            {
                string file = library + ".slang";
                using StreamReader source = new(typeof(World3DView).Assembly.GetManifestResourceStream(file)!);
                system.Shaders.Compiler.RegisterVirtualModule(library, file, source.ReadToEnd());
            }
            const string module = "DiffuseScreenRayProbe";
            string path = Path.Combine(TestContext.CurrentContext.TestDirectory, "Assets", "Shaders", module + ".slang");
            Shader shader = system.Shaders.GetShaderFromSource(module, path, File.ReadAllText(path), ShaderKind.Compute);
            Material probe = shader.CreateMaterial(), sourcePass = shader.CreateMaterial();
            World3DCamera camera = new(default, Quaternion.Identity, MathF.PI / 2, 1);
            Assert.That(World3DView.TryCreate(camera, new Extent2D(Size, Size), null, out var view), Is.True);
            Result[] results = new Result[rays.Length];
            using var views = system.CreateBuffer<World3DView>([view]);
            using var inputs = system.CreateBuffer<Ray>(rays);
            using var outputs = system.CreateBuffer<Result>(results);
            probe.SetBuffer("View", views);
            probe.SetBuffer("Rays", inputs);
            probe.SetBuffer("Results", outputs);
            using Texture depth = Image("Depth", Size, Format.R32Float, depthAt);
            using Texture hiZ = Image("HiZ", Size / 2, Format.Rg32Float, (x, y) =>
            {
                float a = depthAt(2 * x, 2 * y), b = depthAt(2 * x + 1, 2 * y);
                float c = depthAt(2 * x, 2 * y + 1), d = depthAt(2 * x + 1, 2 * y + 1);
                return new Vector2(MathF.Min(MathF.Min(a, b), MathF.Min(c, d)), MathF.Max(MathF.Max(a, b), MathF.Max(c, d)));
            });
            using Texture normal = Image("Normal", Size, Format.Rgba16Float, (_, _) => Half4.Zero);
            using Texture emissive = Image("Emissive", Size, Format.Rgba16Float, (_, _) => new Half4(0, 0, 0, 0.5f)); // Oct(-X) = (0, 0.5).
            using Texture authored = Image("Source", Size, Format.Rgba16Float, (x, _) => sourceAt(x), sourcePass);
            using Texture classified = system.CreateTexture(new TextureDesc { Extent = new Extent3D(Size, Size, 1),
                Format = Format.Rgba16Float, Usage = TextureUsage.Storage | TextureUsage.Sampled });
            sourcePass.SetBuffer("View", views); // No Rays binding selects the full-pixel source producer.
            sourcePass.SetTexture("Depth", depth);
            sourcePass.SetStorageTexture("OutSource", classified);
            probe.SetTexture("Source", classified);
            system.FlushUploads();
            context.BeginFrame();
            context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Compute, Access.ShaderRead | Access.ShaderWrite);
            using (var compute = context.BeginCompute()) compute.Dispatch(sourcePass, new Extent3D(Size, Size, 1));
            context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Compute, Access.ShaderRead);
            using (var compute = context.BeginCompute()) compute.Dispatch(probe, new Extent3D((uint)rays.Length, 1, 1));
            context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Host, Access.HostRead);
            context.SubmitWithCompletion().Wait();
            outputs.GetData<Result>(results);
            return results;

            Texture Image<T>(string field, int size, Format format, Func<int, int, T> texel, Material? consumer = null) where T : unmanaged
            {
                Texture t = system.CreateTexture(new TextureDesc { Extent = new Extent3D((uint)size, (uint)size, 1),
                    Format = format, Usage = TextureUsage.Sampled | TextureUsage.TransferDestination });
                T[] pixels = Enumerable.Range(0, size * size).Select(i => texel(i % size, i / size)).ToArray();
                system.UploadTexture(t, MemoryMarshal.AsBytes(pixels.AsSpan()));
                (consumer ?? probe).SetTexture(field, t);
                return t;
            }
        }
        finally { device.Destroy(); }
    }
}
