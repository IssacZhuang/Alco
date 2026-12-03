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
    private enum Kind : uint { Unresolved, Surface, Sky, Clear, Rejected }
    private enum End : uint { Invalid, Horizon, Hit, Ineligible, Sky, Range, Frustum, Occluded, Budget }
    private readonly record struct Ray(Vector3 Origin, float Range, Vector3 Direction, uint Budget);
    private readonly record struct Result(Kind Kind, End Reason, float Confidence, float ClearDistance, Vector2 Uv, int2 Pixel,
        Vector3 EyeRelative, float LinearDepth, Vector3 Direction, float Resolved, Vector3 Radiance, float ResidualWeight);

    /// <summary>Distinguishes finite prefixes, proven sky and eligible surface hits using a single GPU dispatch.</summary>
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
        Result[] results = Trace(rays);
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

    private static Result[] Trace(Ray[] rays)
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
            Material probe = system.Shaders.GetShaderFromSource(module, path, File.ReadAllText(path), ShaderKind.Compute).CreateMaterial();
            World3DCamera camera = new(default, Quaternion.Identity, MathF.PI / 2, 1);
            Assert.That(World3DView.TryCreate(camera, new Extent2D(Size, Size), null, out var view), Is.True);
            Result[] results = new Result[rays.Length];
            using var views = system.CreateBuffer<World3DView>([view]);
            using var inputs = system.CreateBuffer<Ray>(rays);
            using var outputs = system.CreateBuffer<Result>(results);
            probe.SetBuffer("View", views);
            probe.SetBuffer("Rays", inputs);
            probe.SetBuffer("Results", outputs);
            static float Depth(int x) => x is >= 8 and < 12 ? 1f / 6 : 0;
            using Texture depth = Columns("Depth", Size, Format.R32Float, Depth);
            // The stripe is tile aligned, so both min and max in the only HiZ mip equal the first child's depth.
            using Texture hiZ = Columns("HiZ", Size / 2, Format.Rg32Float, x => new Vector2(Depth(2 * x)));
            using Texture normal = Columns("Normal", Size, Format.Rgba16Float, _ => Half4.Zero);
            using Texture emissive = Columns("Emissive", Size, Format.Rgba16Float, _ => new Half4(0, 0, 0, 0.5f)); // Oct(-X) = (0, 0.5).
            using Texture sourceTex = Columns("Source", Size, Format.Rgba16Float, x => x switch
            {
                8 => Half4.UnitW, 10 => new Half4(4, 2, 1, 1), _ => new Half4(7, 3, 5, 0),
            });
            system.FlushUploads();
            context.BeginFrame();
            context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Compute, Access.ShaderRead);
            using (var compute = context.BeginCompute()) compute.Dispatch(probe, new Extent3D((uint)rays.Length, 1, 1));
            context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Host, Access.HostRead);
            context.SubmitWithCompletion().Wait();
            outputs.GetData<Result>(results);
            return results;

            Texture Columns<T>(string field, int size, Format format, Func<int, T> column) where T : unmanaged
            {
                Texture t = system.CreateTexture(new TextureDesc { Extent = new Extent3D((uint)size, (uint)size, 1),
                    Format = format, Usage = TextureUsage.Sampled | TextureUsage.TransferDestination });
                T[] pixels = Enumerable.Range(0, size * size).Select(i => column(i % size)).ToArray();
                system.UploadTexture(t, MemoryMarshal.AsBytes(pixels.AsSpan()));
                probe.SetTexture(field, t);
                return t;
            }
        }
        finally { device.Destroy(); }
    }
}
