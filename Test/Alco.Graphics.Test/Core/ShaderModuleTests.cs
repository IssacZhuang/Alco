using System.Text;
using Alco.Graphics.LowLevel;
using NUnit.Framework;

namespace Alco.Graphics.Test;

/// <summary>
/// Unit tests for <see cref="ShaderModule"/> identity, normalization, lazy source loading,
/// transitive import registration, and <see cref="ShaderSystem"/> cache isolation.
/// </summary>
[TestFixture]
public sealed class ShaderModuleTests
{
    /// <summary>Verifies name normalization strips whitespace, optional <c>.slang</c> suffixes, and replaces hyphens.</summary>
    [Test]
    public void NormalizeName_StripsExtensionTrimsAndReplacesHyphens()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ShaderModule.NormalizeName("  My-Custom-Shader.slang  "), Is.EqualTo("My_Custom_Shader"));
            Assert.That(ShaderModule.NormalizeName("PlainModule"), Is.EqualTo("PlainModule"));
            Assert.That(ShaderModule.FromExternal("Test-Module.slang").Name, Is.EqualTo("Test_Module"));
            Assert.That(ShaderModule.FromExternal("Test-Module.slang").VirtualPath, Is.EqualTo("Test_Module.slang"));
            Assert.Throws<ArgumentException>(() => ShaderModule.NormalizeName("   "));
            Assert.Throws<ArgumentException>(() => ShaderModule.NormalizeName(".slang"));
        });
    }

    /// <summary>
    /// Verifies same-name in-memory modules with different source text compare unequal and receive
    /// distinct interned <see cref="Shader"/> entries in <see cref="ShaderSystem"/> without clobbering.
    /// </summary>
    [Test]
    public void FromSource_SameNameDifferentContent_HaveDistinctEqualityAndShaderSystemEntries()
    {
        const string sourceA = """
            import Core;
            [GPURoot] struct RootA { GPUBufferView Out; float ScaleA; };
            [shader("compute")] [numthreads(1, 1, 1)]
            void csMain() { RootA r = gpu_load_root<RootA>(); gpu_store(r.Out, 0u, r.ScaleA); }
            """;

        const string sourceB = """
            import Core;
            [GPURoot] struct RootB { GPUBufferView Out; float4 ColorB; };
            [shader("compute")] [numthreads(1, 1, 1)]
            void csMain() { RootB r = gpu_load_root<RootB>(); gpu_store(r.Out, 0u, r.ColorB); }
            """;

        ShaderModule modA1 = ShaderModule.FromSource("DynamicCompute", sourceA);
        ShaderModule modA2 = ShaderModule.FromSource("DynamicCompute", sourceA);
        ShaderModule modB = ShaderModule.FromSource("DynamicCompute", sourceB);

        Assert.Multiple(() =>
        {
            Assert.That(modA1, Is.EqualTo(modA2));
            Assert.That(modA1.GetHashCode(), Is.EqualTo(modA2.GetHashCode()));
            Assert.That(modA1, Is.Not.EqualTo(modB));
            Assert.That(modA1.SourceKind, Is.EqualTo(ShaderModuleSourceKind.InMemory));
        });

        GPUDevice device = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.NoGPU });
        RenderingSystem system = new(device, textureHeapByteCount: 1024 * 1024, bufferHeapByteCount: 1024 * 1024);
        try
        {
            Shader shaderA1 = system.Shaders.GetShader(modA1);
            Shader shaderB = system.Shaders.GetShader(modB);
            Shader shaderA2 = system.Shaders.GetShader(modA2);

            Assert.Multiple(() =>
            {
                Assert.That(shaderA2, Is.SameAs(shaderA1));
                Assert.That(shaderB, Is.Not.SameAs(shaderA1));
                Assert.That(shaderA1.Root.Find("ScaleA"), Is.Not.Null);
                Assert.That(shaderA1.Root.Find("ColorB"), Is.Null);
                Assert.That(shaderB.Root.Find("ColorB"), Is.Not.Null);
                Assert.That(shaderB.Root.Find("ScaleA"), Is.Null);
            });
        }
        finally
        {
            system.Dispose();
            device.Destroy();
        }
    }

    /// <summary>Verifies declared <see cref="ShaderModule.Imports"/> are transitively auto-registered during compilation.</summary>
    [Test]
    public void TransitiveImports_AreAutoRegisteredDuringCompile()
    {
        ShaderModule leaf = ShaderModule.FromSource("TransitiveLeaf", """
            module TransitiveLeaf;
            public float LeafGain() { return 2.5; }
            """);

        ShaderModule middle = ShaderModule.FromSource("TransitiveMiddle", """
            module TransitiveMiddle;
            import TransitiveLeaf;
            public float MidGain() { return LeafGain() * 2.0; }
            """, imports: [leaf]);

        ShaderModule entry = ShaderModule.FromSource("TransitiveEntry", """
            module TransitiveEntry;
            import Core;
            import TransitiveMiddle;

            [GPURoot]
            struct EntryRoot
            {
                GPUBufferView Output;
            };

            [shader("compute")]
            [numthreads(1, 1, 1)]
            void csMain()
            {
                EntryRoot root = gpu_load_root<EntryRoot>();
                gpu_store(root.Output, 0u, MidGain());
            }
            """, imports: [middle]);

        using ShaderCompiler compiler = new(ShaderTarget.SpirvCompact, new ShaderCompilerOptions { SearchPaths = [] });
        CompiledShader compiled = compiler.Compile(entry, ShaderPipelineKind.Compute);

        Assert.That(compiled.Stages, Has.Count.EqualTo(1));
        Assert.That(compiled.Reflection.Root?.Find("Output"), Is.Not.Null);
    }

    /// <summary>Verifies <see cref="ShaderModule.FromProvider"/> reads lazily and strips UTF-8 BOM bytes.</summary>
    [Test]
    public void FromProvider_ReadsLazilyAndStripsUtf8Bom()
    {
        int readCount = 0;
        const string source = "module BomProbe;";
        byte[] bomBytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(source)];

        ShaderModule module = ShaderModule.FromProvider(
            "Bom-Probe",
            "Shaders\\Bom-Probe.slang",
            () =>
            {
                readCount++;
                return bomBytes;
            });

        Assert.Multiple(() =>
        {
            Assert.That(readCount, Is.EqualTo(0), "Constructing a provider module must not eagerly read bytes.");
            Assert.That(module.Name, Is.EqualTo("Bom_Probe"));
            Assert.That(module.VirtualPath, Is.EqualTo("Shaders/Bom-Probe.slang"));
            Assert.That(module.SourceKind, Is.EqualTo(ShaderModuleSourceKind.Asset));
        });

        Assert.That(module.TryGetSource(out ReadOnlyMemory<byte> utf8, out ReadOnlyMemory<byte> sha), Is.True);
        Assert.That(readCount, Is.EqualTo(1));
        Assert.That(Encoding.UTF8.GetString(utf8.Span), Is.EqualTo(source));
        Assert.That(sha.Length, Is.EqualTo(32));

        Assert.That(module.TryGetSourceText(out string text), Is.True);
        Assert.That(text, Is.EqualTo(source));
    }
}
