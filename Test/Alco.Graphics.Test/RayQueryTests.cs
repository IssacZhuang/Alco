// Hardware inline ray query tests across Vulkan Heap, D3D12 DXR 1.1, Metal 4, and VulkanCompact unsupported verification.

using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics.LowLevel;
using NUnit.Framework;
using Buffer = Alco.Graphics.Buffer;

namespace Alco.Graphics.Test;

/// <summary>Validates Phase 0 inline ray query functionality, barriers, compaction, updates, and RenderGraph integration.</summary>
[TestFixture]
[NonParallelizable]
[Category("RayQuery")]
public sealed unsafe class RayQueryTests
{
    private const string ClosestHitShaderSource = """
        import Core;

        [GPURoot]
        struct TraceRoot
        {
            GPUBufferView Output;
            float3 RayOrigin;
            float TMax;
            uint RayMask;
            uint Pad0;
        };

        struct TraceResult
        {
            uint Hit;
            float RayT;
            float BaryU;
            float BaryV;
            uint InstanceId;
            uint InstanceIndex;
            uint GeometryIndex;
            uint Pad;
        };

        [shader("compute")]
        [numthreads(1, 1, 1)]
        void csMain()
        {
            TraceRoot root = gpu_load_root<TraceRoot>();
            RayDesc ray;
            ray.Origin = root.RayOrigin;
            ray.Direction = float3(0.0, 0.0, 1.0);
            ray.TMin = 0.001;
            ray.TMax = root.TMax;

            RayQuery<RAY_FLAG_NONE> q;
            q.TraceRayInline(gpu_ray_query_scene, RAY_FLAG_NONE, root.RayMask, ray);
            while (q.Proceed())
            {
            }

            TraceResult res;
            if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
            {
                float2 bary = q.CommittedTriangleBarycentrics();
                res.Hit = 1u;
                res.RayT = q.CommittedRayT();
                res.BaryU = bary.x;
                res.BaryV = bary.y;
                res.InstanceId = q.CommittedInstanceID();
                res.InstanceIndex = q.CommittedInstanceIndex();
                res.GeometryIndex = q.CommittedGeometryIndex();
            }
            else
            {
                res.Hit = 0u;
                res.RayT = -1.0;
                res.BaryU = 0.0;
                res.BaryV = 0.0;
                res.InstanceId = 0u;
                res.InstanceIndex = 0u;
                res.GeometryIndex = 0u;
            }
            res.Pad = 0u;
            gpu_store(root.Output, 0, res);
        }
        """;

    private const string AnyHitShaderSource = """
        import Core;

        [GPURoot]
        struct AnyHitRoot
        {
            GPUBufferView Output;
            float3 RayOrigin;
            float TMax;
        };

        struct TraceResult
        {
            uint Hit;
            float RayT;
            uint GeometryIndex;
            uint Pad;
        };

        [shader("compute")]
        [numthreads(1, 1, 1)]
        void csMain()
        {
            AnyHitRoot root = gpu_load_root<AnyHitRoot>();
            RayDesc ray;
            ray.Origin = root.RayOrigin;
            ray.Direction = float3(0.0, 0.0, 1.0);
            ray.TMin = 0.001;
            ray.TMax = root.TMax;

            RayQuery<RAY_FLAG_NONE> q;
            q.TraceRayInline(gpu_ray_query_scene, RAY_FLAG_NONE, 0xFF, ray);
            while (q.Proceed())
            {
                if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && q.CandidateGeometryIndex() != 0u)
                    q.CommitNonOpaqueTriangleHit();
            }

            TraceResult res;
            if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
            {
                res.Hit = 1u;
                res.RayT = q.CommittedRayT();
                res.GeometryIndex = q.CommittedGeometryIndex();
            }
            else
            {
                res.Hit = 0u;
                res.RayT = -1.0;
                res.GeometryIndex = 0xFFFFFFFFu;
            }
            res.Pad = 0u;
            gpu_store(root.Output, 0, res);
        }
        """;

    private const string GraphicsRayQueryShaderSource = """
        import Core;

        [GPURoot]
        struct GfxRayRoot
        {
            float3 RayOrigin;
            float TMax;
        };

        struct VsOut
        {
            float4 Pos : SV_Position;
        };

        [shader("vertex")]
        VsOut vsMain(uint vertexId : SV_VertexID)
        {
            float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
            VsOut o;
            o.Pos = float4(uv * 2.0 - 1.0, 0.0, 1.0);
            return o;
        }

        [shader("pixel")]
        float4 psMain() : SV_Target0
        {
            GfxRayRoot root = gpu_load_root<GfxRayRoot>();
            RayDesc ray;
            ray.Origin = root.RayOrigin;
            ray.Direction = float3(0.0, 0.0, 1.0);
            ray.TMin = 0.001;
            ray.TMax = root.TMax;

            RayQuery<RAY_FLAG_NONE> q;
            q.TraceRayInline(gpu_ray_query_scene, RAY_FLAG_NONE, 0xFF, ray);
            while (q.Proceed())
            {
            }

            return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT
                ? float4(0.0, 1.0, 0.25, 1.0)
                : float4(1.0, 0.0, 0.0, 1.0);
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct TraceRoot
    {
        public GPUBufferView Output;
        public Vector3 RayOrigin;
        public float TMax;
        public uint RayMask;
        public uint Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TraceResult
    {
        public uint Hit;
        public float RayT;
        public float BaryU;
        public float BaryV;
        public uint InstanceId;
        public uint InstanceIndex;
        public uint GeometryIndex;
        public uint Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AnyHitRoot
    {
        public GPUBufferView Output;
        public Vector3 RayOrigin;
        public float TMax;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AnyHitResult
    {
        public uint Hit;
        public float RayT;
        public uint GeometryIndex;
        public uint Pad;
    }

    private static (GPUDevice Device, RenderingSystem System, RenderContext Context) CreateRayQueryEnvOrIgnore(GraphicsBackend backend)
    {
        GPUDevice device;
        try
        {
            device = Gpu.CreateDevice(new DeviceDesc
            {
                Backend = backend,
                Headless = true,
                PipelineCacheDirectory = TestFramework.TestUtility.GetPipelineCacheDirectory(),
            });
        }
        catch (GPUException ex) when (ex.Error == Error.Unsupported)
        {
            Assert.Ignore($"Backend {backend} is unavailable on this host: {ex.Message}");
            throw;
        }

        if (device.ActiveBackend != backend)
        {
            device.Destroy();
            Assert.Ignore($"Requested {backend} fell back cleanly, skipping hardware RayQuery test for {backend}.");
        }

        if (!device.Caps.InlineRayQuery)
        {
            device.Destroy();
            Assert.Ignore($"{backend} device '{device.Caps.DeviceName}' does not expose InlineRayQuery.");
        }

        RenderingSystem system = new(
            device,
            textureHeapByteCount: 2 * 1024 * 1024,
            bufferHeapByteCount: 2 * 1024 * 1024,
            shaderOptions: new ShaderCompilerOptions { CacheDirectory = TestFramework.TestUtility.GetShaderCacheDirectory() });
        RenderContext context = new(system);
        return (device, system, context);
    }

    private static void DisposeEnv(GPUDevice device, RenderingSystem system, RenderContext context)
    {
        device.WaitIdle();
        context.Dispose();
        system.Tick();
        Assert.That(system.GetMemoryStats().LiveAccelerationStructures, Is.EqualTo(0u), "All BLAS/TLAS wrappers must be released.");
        system.Dispose();
        device.Destroy();
    }

    private static TraceResult DispatchTraceAndReadback(
        RenderingSystem system,
        RenderContext context,
        Shader shader,
        Tlas scene,
        Vector3 rayOrigin,
        float tMax = 100.0f,
        uint rayMask = 0xFFu)
    {
        Buffer output = system.CreateBuffer((ulong)sizeof(TraceResult), MemoryType.GpuOnly);
        Buffer readback = system.CreateBuffer((ulong)sizeof(TraceResult), MemoryType.Readback);
        try
        {
            context.BeginFrame();
            using (var compute = context.BeginCompute())
            {
                compute.SetRayQueryScene(scene);
                TraceRoot rootData = new()
                {
                    Output = output.View,
                    RayOrigin = rayOrigin,
                    TMax = tMax,
                    RayMask = rayMask,
                };
                compute.Dispatch(shader, rootData, new Extent3D(1, 1, 1));
            }
            context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Transfer, Access.TransferRead);
            context.CopyBuffer(output.Slice(), readback.Slice());
            context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
            context.Submit();
            context.Wait();

            TraceResult result = default;
            readback.GetData(MemoryMarshal.CreateSpan(ref result, 1));
            return result;
        }
        finally
        {
            readback.Dispose();
            output.Dispose();
        }
    }

    /// <summary>Verifies closest-hit triangle distance, barycentrics, miss rays, and zero-leak cleanup.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [TestCase(GraphicsBackend.Metal)]
    public void RayQuery_SingleTriangleClosestHit_ReturnsExpectedHitAndMiss(GraphicsBackend backend)
    {
        (GPUDevice device, RenderingSystem system, RenderContext context) = CreateRayQueryEnvOrIgnore(backend);
        try
        {
            Shader shader = system.Shaders.GetShaderFromSource("rq_closest", "rq_closest.slang", ClosestHitShaderSource);
            Vector3[] vertices = [new(-1.0f, -1.0f, 2.0f), new(3.0f, -1.0f, 2.0f), new(-1.0f, 3.0f, 2.0f)];
            uint[] indices = [0u, 1u, 2u];
            Buffer vbo = system.CreateBuffer<Vector3>(vertices);
            Buffer ibo = system.CreateBuffer<uint>(indices);

            BlasGeometry[] geoms =
            [
                new BlasGeometry
                {
                    Positions = vbo.Slice(),
                    PositionStride = (uint)sizeof(Vector3),
                    VertexCount = 3,
                    Indices = ibo.Slice(),
                    IndexType = IndexType.UInt32,
                    TriangleCount = 1,
                    Opaque = true,
                },
            ];

            Blas blas = system.CreateBlas(geoms);
            TlasInstanceDesc[] instances = [new TlasInstanceDesc { Blas = blas, Transform = Matrix4x4.Identity, InstanceId = 7 }];
            Tlas tlas = system.CreateTlas(instances);
            Buffer outBuf = system.CreateBuffer((ulong)sizeof(TraceResult), MemoryType.GpuOnly);
            Buffer rb = system.CreateBuffer((ulong)sizeof(TraceResult), MemoryType.Readback);

            try
            {
                context.BeginFrame();
                context.BuildBlas(blas, geoms);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.AccelerationStructureBuild, Access.AccelerationStructureRead);
                context.BuildTlas(tlas, instances);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.Compute | Stage.AccelerationStructureBuild, Access.ShaderRead | Access.AccelerationStructureRead);
                using (var compute = context.BeginCompute())
                {
                    compute.SetRayQueryScene(tlas);
                    compute.Dispatch(shader, new TraceRoot
                    {
                        Output = outBuf.View,
                        RayOrigin = new Vector3(0.25f, 0.25f, 0.0f),
                        TMax = 20.0f,
                        RayMask = 0xFFu,
                    }, new Extent3D(1, 1, 1));
                }

                context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Transfer, Access.TransferRead);
                context.CopyBuffer(outBuf.Slice(), rb.Slice());
                context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
                context.Submit();
                context.Wait();

                TraceResult hit = default;
                rb.GetData(MemoryMarshal.CreateSpan(ref hit, 1));
                Assert.That(hit.Hit, Is.EqualTo(1u));
                Assert.That(hit.RayT, Is.EqualTo(2.0f).Within(1e-3f));
                Assert.That(hit.BaryU, Is.EqualTo(0.3125f).Within(1e-3f));
                Assert.That(hit.BaryV, Is.EqualTo(0.3125f).Within(1e-3f));
                Assert.That(hit.InstanceId, Is.EqualTo(7u));

                TraceResult miss = DispatchTraceAndReadback(system, context, shader, tlas, new Vector3(10.0f, 10.0f, 0.0f));
                Assert.That(miss.Hit, Is.EqualTo(0u));
            }
            finally
            {
                rb.Dispose();
                outBuf.Dispose();
                tlas.DestroyImmediate();
                blas.DestroyImmediate();
                vbo.Dispose();
                ibo.Dispose();
            }
        }
        finally
        {
            DisposeEnv(device, system, context);
        }
    }

    /// <summary>Verifies non-opaque AnyHit candidate loop rejecting front geometry 0 and accepting opaque rear geometry 1.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [TestCase(GraphicsBackend.Metal)]
    public void RayQuery_NonOpaqueAnyHit_RejectsFrontTriangleAndAcceptsRear(GraphicsBackend backend)
    {
        (GPUDevice device, RenderingSystem system, RenderContext context) = CreateRayQueryEnvOrIgnore(backend);
        try
        {
            Shader shader = system.Shaders.GetShaderFromSource("rq_anyhit", "rq_anyhit.slang", AnyHitShaderSource);
            Vector3[] vFront = [new(-2.0f, -2.0f, 1.0f), new(4.0f, -2.0f, 1.0f), new(-2.0f, 4.0f, 1.0f)];
            Vector3[] vRear = [new(-2.0f, -2.0f, 3.0f), new(4.0f, -2.0f, 3.0f), new(-2.0f, 4.0f, 3.0f)];
            ushort[] idx = [0, 1, 2];

            Buffer vbFront = system.CreateBuffer<Vector3>(vFront);
            Buffer vbRear = system.CreateBuffer<Vector3>(vRear);
            Buffer ib = system.CreateBuffer<ushort>(idx);

            BlasGeometry[] geoms =
            [
                new BlasGeometry
                {
                    Positions = vbFront.Slice(),
                    PositionStride = (uint)sizeof(Vector3),
                    VertexCount = 3,
                    Indices = ib.Slice(),
                    IndexType = IndexType.UInt16,
                    TriangleCount = 1,
                    Opaque = false,
                },
                new BlasGeometry
                {
                    Positions = vbRear.Slice(),
                    PositionStride = (uint)sizeof(Vector3),
                    VertexCount = 3,
                    Indices = ib.Slice(),
                    IndexType = IndexType.UInt16,
                    TriangleCount = 1,
                    Opaque = true,
                },
            ];

            Blas blas = system.CreateBlas(geoms);
            TlasInstanceDesc[] instances = [new TlasInstanceDesc { Blas = blas, Transform = Matrix4x4.Identity }];
            Tlas tlas = system.CreateTlas(instances);
            Buffer outBuf = system.CreateBuffer((ulong)sizeof(AnyHitResult), MemoryType.GpuOnly);
            Buffer readback = system.CreateBuffer((ulong)sizeof(AnyHitResult), MemoryType.Readback);

            try
            {
                context.BeginFrame();
                context.BuildBlas(blas, geoms);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.AccelerationStructureBuild, Access.AccelerationStructureRead);
                context.BuildTlas(tlas, instances);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.Compute | Stage.AccelerationStructureBuild, Access.ShaderRead | Access.AccelerationStructureRead);
                using (var compute = context.BeginCompute())
                {
                    compute.SetRayQueryScene(tlas);
                    compute.Dispatch(shader, new AnyHitRoot
                    {
                        Output = outBuf.View,
                        RayOrigin = new Vector3(0.0f, 0.0f, 0.0f),
                        TMax = 20.0f,
                    }, new Extent3D(1, 1, 1));
                }
                context.Barrier(Stage.Compute, Access.ShaderWrite, Stage.Transfer, Access.TransferRead);
                context.CopyBuffer(outBuf.Slice(), readback.Slice());
                context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
                context.Submit();
                context.Wait();

                AnyHitResult res = default;
                readback.GetData(MemoryMarshal.CreateSpan(ref res, 1));
                Assert.That(res.Hit, Is.EqualTo(1u));
                Assert.That(res.GeometryIndex, Is.EqualTo(1u));
                Assert.That(res.RayT, Is.EqualTo(3.0f).Within(1e-3f));
            }
            finally
            {
                readback.Dispose();
                outBuf.Dispose();
                tlas.DestroyImmediate();
                blas.DestroyImmediate();
                vbFront.Dispose();
                vbRear.Dispose();
                ib.Dispose();
            }
        }
        finally
        {
            DisposeEnv(device, system, context);
        }
    }

    /// <summary>Verifies 24-bit InstanceId, instance visibility masks, and row-vector Matrix4x4 transforms.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [TestCase(GraphicsBackend.Metal)]
    public void RayQuery_MultiInstanceTransformMaskAndId_ResolvesNearestMatchingInstance(GraphicsBackend backend)
    {
        (GPUDevice device, RenderingSystem system, RenderContext context) = CreateRayQueryEnvOrIgnore(backend);
        try
        {
            Shader shader = system.Shaders.GetShaderFromSource("rq_inst", "rq_inst.slang", ClosestHitShaderSource);
            Vector3[] vertices = [new(0.0f, 0.0f, 0.0f), new(2.0f, 0.0f, 0.0f), new(0.0f, 2.0f, 0.0f)];
            uint[] indices = [0u, 1u, 2u];
            Buffer vbo = system.CreateBuffer<Vector3>(vertices);
            Buffer ibo = system.CreateBuffer<uint>(indices);
            BlasGeometry[] geoms =
            [
                new BlasGeometry
                {
                    Positions = vbo.Slice(),
                    PositionStride = (uint)sizeof(Vector3),
                    VertexCount = 3,
                    Indices = ibo.Slice(),
                    IndexType = IndexType.UInt32,
                    TriangleCount = 1,
                    Opaque = true,
                },
            ];

            Blas blas = system.CreateBlas(geoms);
            TlasInstanceDesc[] instances =
            [
                new TlasInstanceDesc
                {
                    Blas = blas,
                    Transform = Matrix4x4.CreateTranslation(0.0f, 0.0f, 1.0f),
                    InstanceId = 0x123456u,
                    Mask = 0x01,
                },
                new TlasInstanceDesc
                {
                    Blas = blas,
                    Transform = Matrix4x4.CreateTranslation(0.0f, 0.0f, 4.0f),
                    InstanceId = 0xABCDEFu,
                    Mask = 0x02,
                },
                new TlasInstanceDesc
                {
                    Blas = blas,
                    Transform = Matrix4x4.CreateScale(2.0f) * Matrix4x4.CreateTranslation(-0.5f, -0.5f, 2.5f),
                    InstanceId = 0x654321u,
                    Mask = 0x06,
                },
            ];
            Tlas tlas = system.CreateTlas(instances);

            try
            {
                context.BeginFrame();
                context.BuildBlas(blas, geoms);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.AccelerationStructureBuild, Access.AccelerationStructureRead);
                context.BuildTlas(tlas, instances);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.Compute | Stage.AccelerationStructureBuild, Access.ShaderRead | Access.AccelerationStructureRead);
                context.Submit();
                context.Wait();

                TraceResult mask2Hit = DispatchTraceAndReadback(system, context, shader, tlas,
                    new Vector3(0.25f, 0.25f, 0.0f), rayMask: 0x02u);
                Assert.That(mask2Hit.Hit, Is.EqualTo(1u));
                Assert.That(mask2Hit.InstanceIndex, Is.EqualTo(2u));
                Assert.That(mask2Hit.InstanceId, Is.EqualTo(0x654321u));
                Assert.That(mask2Hit.RayT, Is.EqualTo(2.5f).Within(1e-3f));

                TraceResult mask1Hit = DispatchTraceAndReadback(system, context, shader, tlas,
                    new Vector3(0.25f, 0.25f, 0.0f), rayMask: 0x01u);
                Assert.That(mask1Hit.Hit, Is.EqualTo(1u));
                Assert.That(mask1Hit.InstanceIndex, Is.EqualTo(0u));
                Assert.That(mask1Hit.InstanceId, Is.EqualTo(0x123456u));
                Assert.That(mask1Hit.RayT, Is.EqualTo(1.0f).Within(1e-3f));
            }
            finally
            {
                tlas.DestroyImmediate();
                blas.DestroyImmediate();
                vbo.Dispose();
                ibo.Dispose();
            }
        }
        finally
        {
            DisposeEnv(device, system, context);
        }
    }

    /// <summary>Verifies async compacted-size query, readback, compact copy, and tracing the compacted BLAS.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [TestCase(GraphicsBackend.Metal)]
    public void RayQuery_BlasCompaction_CompactsAndTracesWithoutLoss(GraphicsBackend backend)
    {
        (GPUDevice device, RenderingSystem system, RenderContext context) = CreateRayQueryEnvOrIgnore(backend);
        if (!device.Caps.AccelerationStructureCompaction)
        {
            DisposeEnv(device, system, context);
            Assert.Ignore($"{backend} does not advertise AccelerationStructureCompaction.");
        }

        try
        {
            Shader shader = system.Shaders.GetShaderFromSource("rq_compact", "rq_compact.slang", ClosestHitShaderSource);
            const int quads = 32;
            Vector3[] vertices = new Vector3[quads * 3];
            uint[] indices = new uint[quads * 3];
            for (int i = 0; i < quads; ++i)
            {
                float z = 3.0f + i * 0.25f;
                int vBase = i * 3;
                vertices[vBase + 0] = new(-1.0f, -1.0f, z);
                vertices[vBase + 1] = new(3.0f, -1.0f, z);
                vertices[vBase + 2] = new(-1.0f, 3.0f, z);
                indices[vBase + 0] = (uint)(vBase + 0);
                indices[vBase + 1] = (uint)(vBase + 1);
                indices[vBase + 2] = (uint)(vBase + 2);
            }

            Buffer vbo = system.CreateBuffer<Vector3>(vertices);
            Buffer ibo = system.CreateBuffer<uint>(indices);
            BlasGeometry[] geoms =
            [
                new BlasGeometry
                {
                    Positions = vbo.Slice(),
                    PositionStride = (uint)sizeof(Vector3),
                    VertexCount = (uint)vertices.Length,
                    Indices = ibo.Slice(),
                    IndexType = IndexType.UInt32,
                    TriangleCount = quads,
                    Opaque = true,
                },
            ];

            Blas sourceBlas = system.CreateBlas(geoms, AccelerationStructureBuildFlags.AllowCompaction);
            Buffer gpuSize = system.CreateBuffer(sizeof(ulong), MemoryType.GpuOnly);
            Buffer readbackSize = system.CreateBuffer(sizeof(ulong), MemoryType.Readback);
            Blas? compactedBlas = null;
            Tlas? tlas = null;

            try
            {
                context.BeginFrame();
                context.BuildBlas(sourceBlas, geoms);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.AccelerationStructureBuild, Access.AccelerationStructureRead);
                context.WriteAccelerationStructureCompactedSize(sourceBlas, gpuSize.Slice());
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.Transfer, Access.TransferRead);
                context.CopyBuffer(gpuSize.Slice(), readbackSize.Slice());
                context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
                context.Submit();
                context.Wait();

                ulong compactedBytes = 0;
                readbackSize.GetData(MemoryMarshal.CreateSpan(ref compactedBytes, 1));
                Assert.That(compactedBytes, Is.GreaterThan(0ul).And.LessThanOrEqualTo(sourceBlas.SizeBytes));

                compactedBlas = system.CreateBlas(compactedBytes);
                TlasInstanceDesc[] instances = [new TlasInstanceDesc { Blas = compactedBlas, Transform = Matrix4x4.Identity, InstanceId = 99 }];
                tlas = system.CreateTlas(instances);

                context.BeginFrame();
                context.CopyCompactedAccelerationStructure(sourceBlas, compactedBlas);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.AccelerationStructureBuild, Access.AccelerationStructureRead);
                context.BuildTlas(tlas, instances);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.Compute | Stage.AccelerationStructureBuild, Access.ShaderRead | Access.AccelerationStructureRead);
                context.Submit();
                context.Wait();

                TraceResult hit = DispatchTraceAndReadback(system, context, shader, tlas, new Vector3(0.0f, 0.0f, 0.0f));
                Assert.That(hit.Hit, Is.EqualTo(1u));
                Assert.That(hit.InstanceId, Is.EqualTo(99u));
                Assert.That(hit.RayT, Is.EqualTo(3.0f).Within(1e-3f));
            }
            finally
            {
                tlas?.DestroyImmediate();
                compactedBlas?.DestroyImmediate();
                readbackSize.Dispose();
                gpuSize.Dispose();
                sourceBlas.DestroyImmediate();
                vbo.Dispose();
                ibo.Dispose();
            }
        }
        finally
        {
            DisposeEnv(device, system, context);
        }
    }

    /// <summary>Verifies incremental TLAS refit (AllowUpdate) moving an instance from (0,0,2) to (10,0,3).</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [TestCase(GraphicsBackend.Metal)]
    public void RayQuery_TlasUpdate_MovesInstanceWithoutRebuild(GraphicsBackend backend)
    {
        (GPUDevice device, RenderingSystem system, RenderContext context) = CreateRayQueryEnvOrIgnore(backend);
        if (!device.Caps.AccelerationStructureUpdate)
        {
            DisposeEnv(device, system, context);
            Assert.Ignore($"{backend} does not advertise AccelerationStructureUpdate.");
        }

        try
        {
            Shader shader = system.Shaders.GetShaderFromSource("rq_tlas_upd", "rq_tlas_upd.slang", ClosestHitShaderSource);
            Vector3[] vertices = [new(-1.0f, -1.0f, 0.0f), new(3.0f, -1.0f, 0.0f), new(-1.0f, 3.0f, 0.0f)];
            uint[] indices = [0u, 1u, 2u];
            Buffer vbo = system.CreateBuffer<Vector3>(vertices);
            Buffer ibo = system.CreateBuffer<uint>(indices);
            BlasGeometry[] geoms =
            [
                new BlasGeometry
                {
                    Positions = vbo.Slice(),
                    PositionStride = (uint)sizeof(Vector3),
                    VertexCount = 3,
                    Indices = ibo.Slice(),
                    IndexType = IndexType.UInt32,
                    TriangleCount = 1,
                    Opaque = true,
                },
            ];

            Blas blas = system.CreateBlas(geoms);
            TlasInstanceDesc[] initial = [new TlasInstanceDesc { Blas = blas, Transform = Matrix4x4.CreateTranslation(0.0f, 0.0f, 2.0f), InstanceId = 5 }];
            TlasInstanceDesc[] updated = [new TlasInstanceDesc { Blas = blas, Transform = Matrix4x4.CreateTranslation(10.0f, 0.0f, 3.0f), InstanceId = 5 }];
            Tlas tlas = system.CreateTlas(initial, AccelerationStructureBuildFlags.AllowUpdate);

            try
            {
                context.BeginFrame();
                context.BuildBlas(blas, geoms);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.AccelerationStructureBuild, Access.AccelerationStructureRead);
                context.BuildTlas(tlas, initial);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.Compute | Stage.AccelerationStructureBuild, Access.ShaderRead | Access.AccelerationStructureRead);
                context.Submit();
                context.Wait();

                Assert.That(DispatchTraceAndReadback(system, context, shader, tlas, new Vector3(0.0f, 0.0f, 0.0f)).RayT,
                    Is.EqualTo(2.0f).Within(1e-3f));
                Assert.That(DispatchTraceAndReadback(system, context, shader, tlas, new Vector3(10.0f, 0.0f, 0.0f)).Hit,
                    Is.EqualTo(0u));

                context.BeginFrame();
                context.Barrier(Stage.Compute | Stage.AccelerationStructureBuild, Access.None,
                    Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite);
                context.UpdateTlas(tlas, updated);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.Compute | Stage.AccelerationStructureBuild, Access.ShaderRead | Access.AccelerationStructureRead);
                context.Submit();
                context.Wait();

                Assert.That(DispatchTraceAndReadback(system, context, shader, tlas, new Vector3(0.0f, 0.0f, 0.0f)).Hit,
                    Is.EqualTo(0u));
                TraceResult movedHit = DispatchTraceAndReadback(system, context, shader, tlas, new Vector3(10.0f, 0.0f, 0.0f));
                Assert.That(movedHit.Hit, Is.EqualTo(1u));
                Assert.That(movedHit.RayT, Is.EqualTo(3.0f).Within(1e-3f));
            }
            finally
            {
                tlas.DestroyImmediate();
                blas.DestroyImmediate();
                vbo.Dispose();
                ibo.Dispose();
            }
        }
        finally
        {
            DisposeEnv(device, system, context);
        }
    }

    /// <summary>Verifies incremental BLAS vertex refit (AllowUpdate) followed by TLAS refit and updated intersection distance.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [TestCase(GraphicsBackend.Metal)]
    public void RayQuery_BlasUpdate_MovesVerticesInPlaceAndUpdatesTlas(GraphicsBackend backend)
    {
        (GPUDevice device, RenderingSystem system, RenderContext context) = CreateRayQueryEnvOrIgnore(backend);
        if (!device.Caps.AccelerationStructureUpdate)
        {
            DisposeEnv(device, system, context);
            Assert.Ignore($"{backend} does not advertise AccelerationStructureUpdate.");
        }

        try
        {
            Shader shader = system.Shaders.GetShaderFromSource("rq_blas_upd", "rq_blas_upd.slang", ClosestHitShaderSource);
            Vector3[] verts0 = [new(-1.0f, -1.0f, 2.0f), new(3.0f, -1.0f, 2.0f), new(-1.0f, 3.0f, 2.0f)];
            Vector3[] verts1 = [new(-1.0f, -1.0f, 5.0f), new(3.0f, -1.0f, 5.0f), new(-1.0f, 3.0f, 5.0f)];
            uint[] indices = [0u, 1u, 2u];
            Buffer vbo = system.CreateBuffer<Vector3>(verts0);
            Buffer ibo = system.CreateBuffer<uint>(indices);
            BlasGeometry[] geoms =
            [
                new BlasGeometry
                {
                    Positions = vbo.Slice(),
                    PositionStride = (uint)sizeof(Vector3),
                    VertexCount = 3,
                    Indices = ibo.Slice(),
                    IndexType = IndexType.UInt32,
                    TriangleCount = 1,
                    Opaque = true,
                },
            ];

            Blas blas = system.CreateBlas(geoms, AccelerationStructureBuildFlags.AllowUpdate);
            TlasInstanceDesc[] instances = [new TlasInstanceDesc { Blas = blas, Transform = Matrix4x4.Identity, InstanceId = 12 }];
            Tlas tlas = system.CreateTlas(instances, AccelerationStructureBuildFlags.AllowUpdate);

            try
            {
                context.BeginFrame();
                context.BuildBlas(blas, geoms);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.AccelerationStructureBuild, Access.AccelerationStructureRead);
                context.BuildTlas(tlas, instances);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.Compute | Stage.AccelerationStructureBuild, Access.ShaderRead | Access.AccelerationStructureRead);
                context.Submit();
                context.Wait();

                Assert.That(DispatchTraceAndReadback(system, context, shader, tlas, Vector3.Zero).RayT,
                    Is.EqualTo(2.0f).Within(1e-3f));

                context.BeginFrame();
                BufferSlice uploadedVerts = context.UploadTransient<Vector3>(verts1);
                context.CopyBuffer(uploadedVerts, vbo.Slice());
                context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.AccelerationStructureBuild, Access.AccelerationStructureRead);
                context.UpdateBlas(blas, geoms);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.AccelerationStructureBuild, Access.AccelerationStructureRead);
                context.UpdateTlas(tlas, instances);
                context.Barrier(Stage.AccelerationStructureBuild, Access.AccelerationStructureWrite,
                    Stage.Compute | Stage.AccelerationStructureBuild, Access.ShaderRead | Access.AccelerationStructureRead);
                context.Submit();
                context.Wait();

                Assert.That(DispatchTraceAndReadback(system, context, shader, tlas, Vector3.Zero).RayT,
                    Is.EqualTo(5.0f).Within(1e-3f));
            }
            finally
            {
                tlas.DestroyImmediate();
                blas.DestroyImmediate();
                vbo.Dispose();
                ibo.Dispose();
            }
        }
        finally
        {
            DisposeEnv(device, system, context);
        }
    }

    /// <summary>Verifies RenderGraph BLAS -> TLAS -> Compute and RenderScope pixel ray query passes end-to-end.</summary>
    [TestCase(GraphicsBackend.Vulkan)]
    [TestCase(GraphicsBackend.Dx12)]
    [TestCase(GraphicsBackend.Metal)]
    public void RayQuery_RenderGraphAndGraphics_SynchronizesEndToEndWithoutLeaks(GraphicsBackend backend)
    {
        (GPUDevice device, RenderingSystem system, RenderContext context) = CreateRayQueryEnvOrIgnore(backend);
        try
        {
            Shader csShader = system.Shaders.GetShaderFromSource("rq_rg_cs", "rq_rg_cs.slang", ClosestHitShaderSource);
            Shader gfxShader = system.Shaders.GetShaderFromSource("rq_rg_gfx", "rq_rg_gfx.slang", GraphicsRayQueryShaderSource,
                ShaderKind.Graphics);
            Material gfxMaterial = gfxShader.CreateMaterial();
            Vector3 gfxOrigin = Vector3.Zero;
            float gfxTMax = 50.0f;
            gfxMaterial.SetData("RayOrigin", ref gfxOrigin);
            gfxMaterial.SetData("TMax", ref gfxTMax);

            Vector3[] vertices = [new(-1.0f, -1.0f, 4.0f), new(3.0f, -1.0f, 4.0f), new(-1.0f, 3.0f, 4.0f)];
            uint[] indices = [0u, 1u, 2u];
            Buffer vbo = system.CreateBuffer<Vector3>(vertices);
            Buffer ibo = system.CreateBuffer<uint>(indices);
            BlasGeometry[] geoms =
            [
                new BlasGeometry
                {
                    Positions = vbo.Slice(),
                    PositionStride = (uint)sizeof(Vector3),
                    VertexCount = 3,
                    Indices = ibo.Slice(),
                    IndexType = IndexType.UInt32,
                    TriangleCount = 1,
                    Opaque = true,
                },
            ];

            Blas blas = system.CreateBlas(geoms);
            TlasInstanceDesc[] instances = [new TlasInstanceDesc { Blas = blas, Transform = Matrix4x4.Identity, InstanceId = 42 }];
            Tlas tlas = system.CreateTlas(instances);

            Texture colorOut = system.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(4, 4, 1),
                Format = Format.Rgba8Unorm,
                Usage = TextureUsage.ColorAttachment | TextureUsage.TransferSource,
            });
            Buffer computeOut = system.CreateBuffer((ulong)sizeof(TraceResult), MemoryType.GpuOnly);
            Buffer rbCompute = system.CreateBuffer((ulong)sizeof(TraceResult), MemoryType.Readback);
            Buffer rbPixel = system.CreateBuffer(4 * 4 * 4, MemoryType.Readback);
            RenderGraph graph = new(system, new Extent2D(4, 4), "RayQueryE2E");

            RGAccelerationStructure rgBlas = graph.ImportAccelerationStructure(blas, "blas");
            RGAccelerationStructure rgTlas = graph.ImportAccelerationStructure(tlas, "tlas");
            RGBuffer rgComputeOut = graph.ImportBuffer(computeOut, "cs_out", RGUsage.TransferRead);
            RGTexture rgColor = graph.ImportTexture(colorOut, "gfx_out", RGUsage.TransferRead);

            graph.Use(new GraphRayQueryNode(csShader, gfxMaterial, geoms, instances,
                rgBlas, rgTlas, rgComputeOut, rgColor));

            Span<byte> rgba = stackalloc byte[4 * 4 * 4];
            try
            {
                for (int frame = 0; frame < 2; ++frame)
                {
                    context.BeginFrame();
                    graph.Execute(context);
                    context.CopyBuffer(computeOut.Slice(), rbCompute.Slice());
                    context.CopyTextureToBuffer(colorOut, rbPixel.Slice());
                    context.Barrier(Stage.Transfer, Access.TransferWrite, Stage.Host, Access.HostRead);
                    context.Submit();
                    context.Wait();

                    TraceResult csRes = default;
                    rbCompute.GetData(MemoryMarshal.CreateSpan(ref csRes, 1));
                    Assert.That(csRes.Hit, Is.EqualTo(1u));
                    Assert.That(csRes.InstanceId, Is.EqualTo(42u));
                    Assert.That(csRes.RayT, Is.EqualTo(4.0f).Within(1e-3f));

                    rbPixel.GetData<byte>(rgba);
                    Assert.That(rgba[0], Is.EqualTo(0));
                    Assert.That(rgba[1], Is.EqualTo(255));
                    Assert.That(rgba[3], Is.EqualTo(255));
                }
            }
            finally
            {
                graph.Dispose();
                rbPixel.Dispose();
                rbCompute.Dispose();
                computeOut.Dispose();
                colorOut.Dispose();
                tlas.DestroyImmediate();
                blas.DestroyImmediate();
                vbo.Dispose();
                ibo.Dispose();
            }
        }
        finally
        {
            DisposeEnv(device, system, context);
        }
    }

    /// <summary>Verifies VulkanCompact leaves InlineRayQuery disabled and throws Error.Unsupported on AS calls.</summary>
    [Test]
    public void RayQuery_VulkanCompact_ReportsUnsupported()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            Assert.Ignore("VulkanCompact backend is only available on Windows/Linux.");

        GPUDevice device;
        try
        {
            device = Gpu.CreateDevice(new DeviceDesc { Backend = GraphicsBackend.VulkanCompact, Headless = true });
        }
        catch (GPUException ex) when (ex.Error == Error.Unsupported)
        {
            Assert.Ignore($"VulkanCompact backend unavailable on this host: {ex.Message}");
            return;
        }

        GPUCommandPool? pool = null;
        try
        {
            Assert.That(device.ActiveBackend, Is.EqualTo(GraphicsBackend.VulkanCompact));
            Assert.That(device.Caps.InlineRayQuery, Is.False);
            Assert.That(device.Caps.AccelerationStructureUpdate, Is.False);
            Assert.That(device.Caps.AccelerationStructureCompaction, Is.False);

            Assert.That(Assert.Throws<GPUException>(() => device.GetBlasBuildSizes([]))!.Error, Is.EqualTo(Error.Unsupported));
            Assert.That(Assert.Throws<GPUException>(() => device.GetTlasBuildSizes([]))!.Error, Is.EqualTo(Error.Unsupported));
            Assert.That(Assert.Throws<GPUException>(() => device.CreateBlas(256))!.Error, Is.EqualTo(Error.Unsupported));
            Assert.That(Assert.Throws<GPUException>(() => device.CreateTlas(256))!.Error, Is.EqualTo(Error.Unsupported));

            pool = device.CreateCommandPool(0);
            GPUCommandBuffer cmd = pool.BeginCommands();
            Assert.That(Assert.Throws<GPUException>(() => cmd.SetRayQueryScene(null))!.Error, Is.EqualTo(Error.Unsupported));
            cmd.EndCommands();
        }
        finally
        {
            pool?.Destroy();
            device.Destroy();
        }
    }

    private sealed class GraphRayQueryNode(
        Shader csShader,
        Material gfxMaterial,
        BlasGeometry[] geoms,
        TlasInstanceDesc[] instances,
        RGAccelerationStructure blas,
        RGAccelerationStructure tlas,
        RGBuffer computeOut,
        RGTexture colorOut) : IRenderGraphNode
    {
        public void Setup(RenderGraphBuilder builder)
        {
            RenderGraphPassBuilder pBlas = builder.AddPass("BuildBlas", 0);
            pBlas.Write(blas, RGUsage.AccelerationStructureWrite);

            RenderGraphPassBuilder pTlas = builder.AddPass("BuildTlas", 1);
            pTlas.Read(blas, RGUsage.AccelerationStructureRead);
            pTlas.Write(tlas, RGUsage.AccelerationStructureWrite);

            RenderGraphPassBuilder pCompute = builder.AddPass("TraceCompute", 2);
            pCompute.Read(tlas, RGUsage.ComputeRead);
            pCompute.Write(computeOut, RGUsage.ComputeWrite);

            RenderGraphPassBuilder pPixel = builder.AddPass("TracePixel", 3);
            pPixel.Read(tlas, RGUsage.PixelRead);
            pPixel.Write(colorOut, RGUsage.ColorAttachmentWrite);
            pPixel.ProducesOutput();
        }

        public void Execute(in RenderGraphContext context, int passId)
        {
            switch (passId)
            {
                case 0:
                    context.RenderContext.BuildBlas(context.GetBlas(blas), geoms);
                    break;
                case 1:
                    context.RenderContext.BuildTlas(context.GetTlas(tlas), instances);
                    break;
                case 2:
                    using (var compute = context.RenderContext.BeginCompute())
                    {
                        compute.SetRayQueryScene(context.GetTlas(tlas));
                        compute.Dispatch(csShader, new TraceRoot
                        {
                            Output = context.GetBuffer(computeOut).View,
                            RayOrigin = Vector3.Zero,
                            TMax = 50.0f,
                            RayMask = 0xFFu,
                        }, new Extent3D(1, 1, 1));
                    }
                    break;
                case 3:
                    using (var render = context.BeginRenderPass(colorOut, LoadOp.Clear, StoreOp.Store))
                    {
                        render.SetViewport(new Viewport { Width = 4, Height = 4, MaxDepth = 1 });
                        render.SetScissor(new Scissor { Width = 4, Height = 4 });
                        render.SetRayQueryScene(context.GetTlas(tlas));
                        render.Draw(gfxMaterial, 3);
                    }
                    break;
            }
        }
    }
}
