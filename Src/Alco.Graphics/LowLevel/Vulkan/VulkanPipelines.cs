// Vulkan 1.4 descriptor-heap factories and dynamic-rendering graphics, mesh, and compute pipelines.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Vk = Vulkan;

namespace Alco.Graphics.LowLevel;

internal sealed unsafe partial class VulkanDevice
{
    private static uint BufferMappings(Vk.VkDescriptorSetAndBindingMappingEXT* mappings, bool inlineRayQuery)
    {
        mappings[0] = new Vk.VkDescriptorSetAndBindingMappingEXT
        {
            bindingCount = 1,
            resourceMask = Vk.VkSpirvResourceTypeFlagsEXT.UniformBuffer | Vk.VkSpirvResourceTypeFlagsEXT.ReadOnlyStorageBuffer,
            source = Vk.VkDescriptorMappingSourceEXT.PushAddress,
        };
        mappings[1] = new Vk.VkDescriptorSetAndBindingMappingEXT
        {
            firstBinding = 3,
            bindingCount = 1,
            resourceMask = Vk.VkSpirvResourceTypeFlagsEXT.ReadOnlyStorageBuffer,
            source = Vk.VkDescriptorMappingSourceEXT.PushAddress,
            sourceData = new Vk.VkDescriptorMappingSourceDataEXT { pushAddressOffset = 8 },
        };
        if (!inlineRayQuery)
            return 2;
        mappings[2] = new Vk.VkDescriptorSetAndBindingMappingEXT
        {
            descriptorSet = Backend.RayQuerySet,
            firstBinding = Backend.RayQueryBinding,
            bindingCount = 1,
            resourceMask = Vk.VkSpirvResourceTypeFlagsEXT.AccelerationStructure,
            source = Vk.VkDescriptorMappingSourceEXT.PushAddress,
            sourceData = new Vk.VkDescriptorMappingSourceDataEXT { pushAddressOffset = 16 },
        };
        return 3;
    }

    private VulkanPso CreateRasterPso(Vk.VkPipelineShaderStageCreateInfo* stages, uint stageCount,
        Vk.VkPipelineCreateFlags2CreateInfo* flagsInfo, ReadOnlySpan<ColorTargetDesc> colorTargets, Format depthFormat, Format stencilFormat,
        RasterizationState rasterizationState, PrimitiveTopology topology, bool mesh, uint sampleCount)
    {
        Backend.RequireRasterSamples(sampleCount, colorTargets, depthFormat, stencilFormat);
        Debug.Assert(colorTargets.Length <= Backend.MaxColorAttachments);

        Vk.VkPipelineVertexInputStateCreateInfo vertexInput = new();
        Vk.VkPipelineInputAssemblyStateCreateInfo inputAssembly = new()
        {
            topology = Backend.ToVk(topology),
            primitiveRestartEnable = topology is PrimitiveTopology.LineStrip or PrimitiveTopology.TriangleStrip,
        };
        Vk.VkPipelineViewportStateCreateInfo viewportState = new();
        Vk.VkPipelineRasterizationStateCreateInfo rasterization = new()
        {
            polygonMode = rasterizationState.Fill == FillMode.Wireframe ? Vk.VkPolygonMode.Line : Vk.VkPolygonMode.Fill,
            cullMode = rasterizationState.Cull switch
            {
                CullMode.Clockwise => Vk.VkCullModeFlags.Back,
                CullMode.CounterClockwise => Vk.VkCullModeFlags.Front,
                _ => Vk.VkCullModeFlags.None,
            },
            frontFace = Vk.VkFrontFace.CounterClockwise,
            depthBiasEnable = rasterizationState.DepthBiasConstant != 0.0f ||
                              rasterizationState.DepthBiasClamp != 0.0f ||
                              rasterizationState.DepthBiasSlope != 0.0f,
            depthBiasConstantFactor = rasterizationState.DepthBiasConstant,
            depthBiasClamp = rasterizationState.DepthBiasClamp,
            depthBiasSlopeFactor = rasterizationState.DepthBiasSlope,
            lineWidth = 1.0f,
        };
        Vk.VkPipelineMultisampleStateCreateInfo multisample = new()
        {
            rasterizationSamples = (Vk.VkSampleCountFlags)sampleCount,
        };
        Vk.VkPipelineDepthStencilStateCreateInfo depthStencil = new();
        Vk.VkPipelineColorBlendAttachmentState* colorAttachments = stackalloc Vk.VkPipelineColorBlendAttachmentState[(int)Backend.MaxColorAttachments];
        for (int index = 0; index < colorTargets.Length; ++index)
        {
            ColorTargetDesc target = colorTargets[index];
            colorAttachments[index] = new Vk.VkPipelineColorBlendAttachmentState
            {
                blendEnable = target.Blend.Enabled,
                srcColorBlendFactor = Backend.ToVk(target.Blend.Color.Source),
                dstColorBlendFactor = Backend.ToVk(target.Blend.Color.Destination),
                colorBlendOp = (Vk.VkBlendOp)target.Blend.Color.Operation,
                srcAlphaBlendFactor = Backend.ToVk(target.Blend.Alpha.Source),
                dstAlphaBlendFactor = Backend.ToVk(target.Blend.Alpha.Destination),
                alphaBlendOp = (Vk.VkBlendOp)target.Blend.Alpha.Operation,
                colorWriteMask = (Vk.VkColorComponentFlags)target.WriteMask,
            };
        }
        Vk.VkPipelineColorBlendStateCreateInfo colorBlend = new()
        {
            attachmentCount = (uint)colorTargets.Length,
            pAttachments = colorTargets.Length != 0 ? colorAttachments : null,
        };
        Vk.VkDynamicState* dynamicStates = stackalloc Vk.VkDynamicState[10]
        {
            Vk.VkDynamicState.ViewportWithCount,
            Vk.VkDynamicState.ScissorWithCount,
            Vk.VkDynamicState.DepthTestEnable,
            Vk.VkDynamicState.DepthWriteEnable,
            Vk.VkDynamicState.DepthCompareOp,
            Vk.VkDynamicState.StencilTestEnable,
            Vk.VkDynamicState.StencilOp,
            Vk.VkDynamicState.StencilCompareMask,
            Vk.VkDynamicState.StencilWriteMask,
            Vk.VkDynamicState.StencilReference,
        };
        Vk.VkPipelineDynamicStateCreateInfo dynamicState = new()
        {
            dynamicStateCount = 10,
            pDynamicStates = dynamicStates,
        };
        Vk.VkFormat* colorFormats = stackalloc Vk.VkFormat[(int)Backend.MaxColorAttachments];
        for (int index = 0; index < colorTargets.Length; ++index)
            colorFormats[index] = Backend.ToVk(colorTargets[index].Format);
        Vk.VkPipelineRenderingCreateInfo renderingInfo = new()
        {
            colorAttachmentCount = (uint)colorTargets.Length,
            pColorAttachmentFormats = colorTargets.Length != 0 ? colorFormats : null,
            depthAttachmentFormat = Backend.ToVk(depthFormat),
            stencilAttachmentFormat = Backend.ToVk(stencilFormat),
        };
        flagsInfo->pNext = &renderingInfo;
        Vk.VkGraphicsPipelineCreateInfo psoInfo = new()
        {
            pNext = flagsInfo,
            stageCount = stageCount,
            pStages = stages,
            pVertexInputState = mesh ? null : &vertexInput,
            pInputAssemblyState = mesh ? null : &inputAssembly,
            pViewportState = &viewportState,
            pRasterizationState = &rasterization,
            pMultisampleState = &multisample,
            pDepthStencilState = &depthStencil,
            pColorBlendState = &colorBlend,
            pDynamicState = &dynamicState,
            subpass = 0,
            basePipelineIndex = -1,
        };
        VulkanPso result = new()
        {
            Owner = this,
            BindPoint = Vk.VkPipelineBindPoint.Graphics,
        };
        Vk.VkPipeline pipeline = default;
        try
        {
            Backend.CheckVk(Api.vkCreateGraphicsPipelines(PipelineCache, 1, &psoInfo, null, &pipeline), "vkCreateGraphicsPipelines");
            if (!PipelineCache.IsNull) Volatile.Write(ref PipelineCacheDirty, true);
            result.Pipeline = pipeline;
            pipeline = default;
            return result;
        }
        finally
        {
            if (!pipeline.IsNull) Api.vkDestroyPipeline(pipeline, null);
        }
    }

    private VulkanPso CreateHeapRasterPso(ShaderStage firstStage, ShaderStage pixel, ReadOnlySpan<ColorTargetDesc> colorTargets,
        Format depthFormat, Format stencilFormat, RasterizationState rasterizationState,
        PrimitiveTopology topology, bool mesh, ShaderStage task, uint sampleCount)
    {
        Backend.AssertSpirv(firstStage.Code);
        if (task.Code.Length != 0) Backend.AssertSpirv(task.Code);
        if (pixel.Code.Length != 0) Backend.AssertSpirv(pixel.Code);

        fixed (byte* taskCode = task.Code, firstStageCode = firstStage.Code, pixelCode = pixel.Code)
        {
            byte* taskName = task.Code.Length != 0 ? Backend.AllocateUtf8(task.EntryPoint) : null;
            byte* firstStageName = Backend.AllocateUtf8(firstStage.EntryPoint);
            byte* pixelName = pixel.Code.Length != 0 ? Backend.AllocateUtf8(pixel.EntryPoint) : null;
            Vk.VkShaderModuleCreateInfo taskModuleInfo = new()
            {
                codeSize = (nuint)task.Code.Length,
                pCode = (uint*)taskCode,
            };
            Vk.VkShaderModuleCreateInfo firstStageModuleInfo = new()
            {
                codeSize = (nuint)firstStage.Code.Length,
                pCode = (uint*)firstStageCode,
            };
            Vk.VkShaderModuleCreateInfo pixelModuleInfo = new()
            {
                codeSize = (nuint)pixel.Code.Length,
                pCode = (uint*)pixelCode,
            };
            Vk.VkDescriptorSetAndBindingMappingEXT* mappings = stackalloc Vk.VkDescriptorSetAndBindingMappingEXT[3];
            uint mappingCount = BufferMappings(mappings, Capabilities.InlineRayQuery);
            Vk.VkShaderDescriptorSetAndBindingMappingInfoEXT taskMapping = new() { pNext = &taskModuleInfo, mappingCount = mappingCount, pMappings = mappings };
            Vk.VkShaderDescriptorSetAndBindingMappingInfoEXT firstStageMapping = new()
            {
                pNext = &firstStageModuleInfo,
                mappingCount = mappingCount,
                pMappings = mappings,
            };
            Vk.VkShaderDescriptorSetAndBindingMappingInfoEXT pixelMapping = new() { pNext = &pixelModuleInfo, mappingCount = mappingCount, pMappings = mappings };
            Vk.VkPipelineShaderStageCreateInfo* stages = stackalloc Vk.VkPipelineShaderStageCreateInfo[3];
            stages[0] = new Vk.VkPipelineShaderStageCreateInfo
            {
                pNext = &taskMapping,
                stage = Vk.VkShaderStageFlags.TaskEXT,
                pName = taskName,
            };
            stages[1] = new Vk.VkPipelineShaderStageCreateInfo
            {
                pNext = &firstStageMapping,
                stage = mesh ? Vk.VkShaderStageFlags.MeshEXT : Vk.VkShaderStageFlags.Vertex,
                pName = firstStageName,
            };
            stages[2] = new Vk.VkPipelineShaderStageCreateInfo
            {
                pNext = &pixelMapping,
                stage = Vk.VkShaderStageFlags.Fragment,
                pName = pixelName,
            };
            Vk.VkPipelineCreateFlags2CreateInfo flagsInfo = new() { flags = Vk.VkPipelineCreateFlags2.DescriptorHeapEXT };
            try
            {
                return CreateRasterPso(task.Code.Length != 0 ? &stages[0] : &stages[1],
                    1u + (task.Code.Length != 0 ? 1u : 0u) + (pixel.Code.Length != 0 ? 1u : 0u), &flagsInfo,
                    colorTargets, depthFormat, stencilFormat, rasterizationState, topology, mesh, sampleCount);
            }
            finally
            {
                NativeMemory.Free(taskName);
                NativeMemory.Free(firstStageName);
                NativeMemory.Free(pixelName);
            }
        }
    }

    /// <summary>Creates a bindless texture descriptor heap.</summary>
    public override GPUTextureDescriptorHeap CreateTextureDescriptorHeap(uint capacity)
    {
        Debug.Assert(capacity != 0);
        return new VulkanTextureDescriptorHeap
        {
            Owner = this,
            Capacity = capacity,
            Descriptors = new byte[(nint)((ulong)capacity * HeapProperties.imageDescriptorSize)],
            Storage = AllocateDescriptorHeap((ulong)capacity * HeapProperties.imageDescriptorSize, VulkanDescriptorHeapType.Texture),
        };
    }

    /// <summary>Creates a sampler descriptor heap.</summary>
    public override GPUSamplerDescriptorHeap CreateSamplerDescriptorHeap(uint capacity)
    {
        Debug.Assert(capacity != 0);
        return new VulkanSamplerDescriptorHeap
        {
            Owner = this,
            Capacity = capacity,
            Descriptors = new byte[(nint)((ulong)capacity * HeapProperties.samplerDescriptorSize)],
            Storage = AllocateDescriptorHeap((ulong)capacity * HeapProperties.samplerDescriptorSize, VulkanDescriptorHeapType.Sampler),
        };
    }

    /// <summary>Builds a vertex/pixel pipeline.</summary>
    public override GPUPipeline CreateGraphicsPipeline(GraphicsPipelineDesc desc) =>
        CreateHeapRasterPso(desc.Vertex, desc.Pixel, desc.ColorTargets, desc.DepthFormat,
            desc.StencilFormat, desc.Rasterization, desc.Topology, false, default, desc.SampleCount);

    /// <summary>Builds a task/mesh/pixel pipeline.</summary>
    public override GPUPipeline CreateMeshPipeline(MeshPipelineDesc desc) =>
        CreateHeapRasterPso(desc.Mesh, desc.Pixel, desc.ColorTargets, desc.DepthFormat,
            desc.StencilFormat, desc.Rasterization, default, true, desc.Task, desc.SampleCount);

    /// <summary>Builds a compute pipeline.</summary>
    public override GPUPipeline CreateComputePipeline(ShaderStage compute)
    {
        Backend.AssertSpirv(compute.Code);

        fixed (byte* computeCode = compute.Code)
        {
            byte* entryPoint = Backend.AllocateUtf8(compute.EntryPoint);
            Vk.VkShaderModuleCreateInfo moduleInfo = new()
            {
                codeSize = (nuint)compute.Code.Length,
                pCode = (uint*)computeCode,
            };
            Vk.VkDescriptorSetAndBindingMappingEXT* mappings = stackalloc Vk.VkDescriptorSetAndBindingMappingEXT[3];
            uint mappingCount = BufferMappings(mappings, Capabilities.InlineRayQuery);
            Vk.VkShaderDescriptorSetAndBindingMappingInfoEXT mappingInfo = new() { pNext = &moduleInfo, mappingCount = mappingCount, pMappings = mappings };
            Vk.VkPipelineShaderStageCreateInfo stage = new()
            {
                pNext = &mappingInfo,
                stage = Vk.VkShaderStageFlags.Compute,
                pName = entryPoint,
            };
            Vk.VkPipelineCreateFlags2CreateInfo flagsInfo = new()
            {
                flags = Vk.VkPipelineCreateFlags2.DescriptorHeapEXT,
            };
            Vk.VkComputePipelineCreateInfo psoInfo = new()
            {
                pNext = &flagsInfo,
                stage = stage,
                basePipelineIndex = -1,
            };
            VulkanPso result = new()
            {
                Owner = this,
                BindPoint = Vk.VkPipelineBindPoint.Compute,
            };
            Vk.VkPipeline pipeline = default;
            try
            {
                Backend.CheckVk(Api.vkCreateComputePipelines(PipelineCache, 1, &psoInfo, null, &pipeline), "vkCreateComputePipelines");
                if (!PipelineCache.IsNull) Volatile.Write(ref PipelineCacheDirty, true);
                result.Pipeline = pipeline;
                pipeline = default;
                return result;
            }
            finally
            {
                if (!pipeline.IsNull) Api.vkDestroyPipeline(pipeline, null);
                NativeMemory.Free(entryPoint);
            }
        }
    }
}
