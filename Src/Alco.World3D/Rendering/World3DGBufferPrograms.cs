using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Rendering;
using GpuBuffer = Alco.Graphics.Buffer;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private sealed class GBufferPrograms : IDisposable
    {
        private readonly SurfaceProgramCache<World3DGBufferRoot> _gbuffer;
        private readonly SurfaceProgramCache<World3DShadowDrawRoot> _shadow;
        private readonly SurfaceProgramCache<World3DRsmDrawRoot> _rsm;

        /// <summary>Prewarms standard deferred, shadow, and RSM variants.</summary>
        public GBufferPrograms(RenderingSystem system)
        {
            ShaderSystem shaders = system.Shaders;
            _gbuffer = new SurfaceProgramCache<World3DGBufferRoot>(shaders, AlcoWorld3DShaders.GBufferTemplate, DepthStencilState.WriteReverseZ);
            _shadow = new SurfaceProgramCache<World3DShadowDrawRoot>(shaders, AlcoWorld3DShaders.ShadowDepthTemplate, DepthStencilState.Write);
            _rsm = new SurfaceProgramCache<World3DRsmDrawRoot>(shaders, AlcoWorld3DShaders.RsmTemplate, DepthStencilState.Write);

            _gbuffer.WarmStandard();
            _shadow.WarmStandard();
            _rsm.WarmStandard();
        }

        /// <summary>Records one GBuffer indirect draw packet for a bucket chunk.</summary>
        public void Draw(RenderContext.RenderScope pass, ShaderModule? surfaceModule, bool alphaTest, CullMode cull,
            GPUBufferView directory, GPUBufferView views, GPUBufferView drawRefs, GpuBuffer geometryPage,
            uint firstDraw, BufferSlice args, uint count, float roughnessScale, in GBufferMotionHistory history)
        {
            Material material = _gbuffer.GetMaterial(surfaceModule ?? AlcoWorld3DShaders.PbrStandard, alphaTest, cull);
            World3DGBufferRoot root = new(directory, views, drawRefs, geometryPage.View, firstDraw, 0,
                history.Slots.View, history.Poses.View, history.PreviousViewPlusOne, roughnessScale);
            pass.DrawIndexedIndirect(material, in root, material.DepthStencilState, geometryPage.Slice(), IndexType.UInt32, args, count);
        }

        /// <summary>Records one shadow-depth indirect draw packet for a shadow view.</summary>
        public void DrawShadow(RenderContext.RenderScope pass, ShaderModule? surfaceModule, bool alphaTest, CullMode cull,
            GPUBufferView directory, GPUBufferView views, GPUBufferView drawRefs, GpuBuffer geometryPage,
            uint firstDraw, BufferSlice args, uint count, uint viewIndex)
        {
            Material material = _shadow.GetMaterial(surfaceModule ?? AlcoWorld3DShaders.PbrStandard, alphaTest, cull);
            World3DShadowDrawRoot root = new(directory, views, drawRefs, geometryPage.View, firstDraw, viewIndex);
            pass.DrawIndexedIndirect(material, in root, material.DepthStencilState, geometryPage.Slice(), IndexType.UInt32, args, count);
        }

        /// <summary>Records one RSM indirect draw packet for an RSM capture pass.</summary>
        public void DrawRsm(RenderContext.RenderScope pass, ShaderModule? surfaceModule, bool alphaTest, CullMode cull,
            GPUBufferView directory, GPUBufferView views, GPUBufferView drawRefs, GpuBuffer geometryPage,
            uint firstDraw, BufferSlice args, uint count, uint viewIndex,
            Vector4 sunDirectionAndIntensity, Vector4 sunColorAndPadding)
        {
            Material material = _rsm.GetMaterial(surfaceModule ?? AlcoWorld3DShaders.PbrStandard, alphaTest, cull);
            World3DRsmDrawRoot root = new(directory, views, drawRefs, geometryPage.View, firstDraw, viewIndex, 0, 0,
                sunDirectionAndIntensity, sunColorAndPadding);
            pass.DrawIndexedIndirect(material, in root, material.DepthStencilState, geometryPage.Slice(), IndexType.UInt32, args, count);
        }

        /// <summary>Releases cached materials; the shader system owns the composed shaders.</summary>
        public void Dispose()
        {
            _gbuffer.Dispose();
            _shadow.Dispose();
            _rsm.Dispose();
        }

        private sealed class SurfaceProgramCache<TRoot>(ShaderSystem shaders, ShaderModule templateModule, DepthStencilState depthStencil)
            : IDisposable where TRoot : unmanaged
        {
            private readonly ShaderSystem _shaders = shaders;
            private readonly ShaderModule _templateModule = templateModule;
            private readonly DepthStencilState _depthStencil = depthStencil;
            private readonly Dictionary<(ShaderModule SurfaceModule, bool AlphaTest, CullMode Cull), Material> _materials = [];

            public void WarmStandard()
            {
                GetMaterial(AlcoWorld3DShaders.PbrStandard, alphaTest: false, CullMode.CounterClockwise);
                GetMaterial(AlcoWorld3DShaders.PbrStandard, alphaTest: true, CullMode.CounterClockwise);
            }

            public Material GetMaterial(ShaderModule surfaceModule, bool alphaTest, CullMode cull)
            {
                var key = (surfaceModule, alphaTest, cull);
                if (_materials.TryGetValue(key, out Material? material))
                    return material;

                Shader shader = _shaders.Compose(_templateModule, surfaceModule, ShaderKind.Graphics);
                material = shader.CreateMaterial($"{shader.Name}:{(alphaTest ? "Mask" : "Opaque")}:{cull}", alphaTest);
                ValidateRoot<TRoot>(material.Reflection.Root
                    ?? throw new InvalidOperationException($"{material.Name} did not reflect a root layout."));
                material.Rasterization = new RasterizationState { Cull = cull, Fill = FillMode.Solid };
                material.DepthStencilState = _depthStencil;
                _materials.Add(key, material);
                return material;
            }

            public void Dispose() => _materials.Clear();
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private readonly record struct World3DGBufferRoot(
        [field: FieldOffset(0)] GPUBufferView Directory,
        [field: FieldOffset(8)] GPUBufferView Views,
        [field: FieldOffset(16)] GPUBufferView DrawRefs,
        [field: FieldOffset(24)] GPUBufferView PayloadPage,
        [field: FieldOffset(32)] uint FirstDraw,
        [field: FieldOffset(36)] uint ViewIndex,
        [field: FieldOffset(40)] GPUBufferView MotionSlots,
        [field: FieldOffset(48)] GPUBufferView MotionPoses,
        [field: FieldOffset(56)] uint PreviousViewPlusOne,
        [field: FieldOffset(60)] float RoughnessScale);

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private readonly record struct World3DShadowDrawRoot(
        [field: FieldOffset(0)] GPUBufferView Directory,
        [field: FieldOffset(8)] GPUBufferView Views,
        [field: FieldOffset(16)] GPUBufferView DrawRefs,
        [field: FieldOffset(24)] GPUBufferView PayloadPage,
        [field: FieldOffset(32)] uint FirstDraw,
        [field: FieldOffset(36)] uint ViewIndex);

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    private readonly record struct World3DRsmDrawRoot(
        [field: FieldOffset(0)] GPUBufferView Directory,
        [field: FieldOffset(8)] GPUBufferView Views,
        [field: FieldOffset(16)] GPUBufferView DrawRefs,
        [field: FieldOffset(24)] GPUBufferView PayloadPage,
        [field: FieldOffset(32)] uint FirstDraw,
        [field: FieldOffset(36)] uint ViewIndex,
        [field: FieldOffset(40)] uint Reserved0,
        [field: FieldOffset(44)] uint Reserved1,
        [field: FieldOffset(48)] Vector4 SunDirectionAndIntensity,
        [field: FieldOffset(64)] Vector4 SunColorAndPadding);
}
