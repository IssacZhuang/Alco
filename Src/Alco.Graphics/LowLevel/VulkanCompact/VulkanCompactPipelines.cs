// Vulkan 1.2 pipelines using shader modules, a shared descriptor-set layout, and optional legacy render-pass fallback.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Vk = Vulkan;

namespace Alco.Graphics.LowLevel;

internal sealed unsafe partial class VulkanCompactDevice
{
    /// <summary>Builds a vertex/pixel pipeline from compact SPIR-V stages.</summary>
    /// <param name="desc">The graphics pipeline description.</param>
    /// <returns>The graphics pipeline.</returns>
    public override GPUPipeline CreateGraphicsPipeline(GraphicsPipelineDesc desc)
    {
        Vk.VkPipelineShaderStageCreateInfo* stages = stackalloc Vk.VkPipelineShaderStageCreateInfo[2];
        stages[0] = CreateStage(desc.Vertex, Vk.VkShaderStageFlags.Vertex);
        stages[1] = default;
        try
        {
            bool hasPixel = !desc.Pixel.Code.IsEmpty;
            if (hasPixel) stages[1] = CreateStage(desc.Pixel, Vk.VkShaderStageFlags.Fragment);
            return CreateRasterPso(stages, hasPixel ? 2u : 1u, desc.ColorTargets, desc.DepthFormat,
                desc.StencilFormat, desc.Rasterization, desc.Topology, desc.SampleCount);
        }
        finally
        {
            DestroyStage(stages[1]);
            DestroyStage(stages[0]);
        }
    }

    /// <summary>Rejects mesh pipelines, which the compact backend does not support.</summary>
    /// <param name="desc">The requested mesh pipeline.</param>
    /// <returns>No pipeline is created.</returns>
    public override GPUPipeline CreateMeshPipeline(MeshPipelineDesc desc) =>
        throw new GPUException(Error.Unsupported, "vulkan-compact does not support mesh pipelines.");

    /// <summary>Builds a compute pipeline from a compact SPIR-V stage.</summary>
    /// <param name="compute">The compute shader stage.</param>
    /// <returns>The compute pipeline.</returns>
    public override GPUPipeline CreateComputePipeline(ShaderStage compute)
    {
        Vk.VkComputePipelineCreateInfo info = new()
        {
            stage = CreateStage(compute, Vk.VkShaderStageFlags.Compute),
            layout = ShaderLayout,
            basePipelineIndex = -1,
        };
        Vk.VkPipeline pipeline = default;
        try
        {
            Backend.CheckVk(Api.vkCreateComputePipelines(PipelineCache, 1, &info, null, &pipeline), "vkCreateComputePipelines");
            if (!PipelineCache.IsNull) Volatile.Write(ref PipelineCacheDirty, true);
            VulkanCompactPso result = new() { Owner = this, Pipeline = pipeline, BindPoint = Vk.VkPipelineBindPoint.Compute };
            pipeline = default;
            return result;
        }
        finally
        {
            if (!pipeline.IsNull) Api.vkDestroyPipeline(pipeline, null);
            DestroyStage(info.stage);
        }
    }

    private VulkanCompactPso CreateRasterPso(Vk.VkPipelineShaderStageCreateInfo* stages, uint stageCount,
        ReadOnlySpan<ColorTargetDesc> colorTargets, Format depthFormat, Format stencilFormat,
        RasterizationState rasterizationState, PrimitiveTopology topology, uint sampleCount)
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
        Vk.VkRenderPass legacyRenderPass = default;
        if (!DynamicRendering)
        {
            VulkanCompactRenderPassKey passKey = VulkanCompactRenderPassKey.ForPipeline(colorTargets, depthFormat, stencilFormat, sampleCount);
            legacyRenderPass = RenderPassCache!.GetOrCreate(in passKey);
        }
        Vk.VkGraphicsPipelineCreateInfo psoInfo = new()
        {
            pNext = DynamicRendering ? &renderingInfo : null,
            stageCount = stageCount,
            pStages = stages,
            pVertexInputState = &vertexInput,
            pInputAssemblyState = &inputAssembly,
            pViewportState = &viewportState,
            pRasterizationState = &rasterization,
            pMultisampleState = &multisample,
            pDepthStencilState = &depthStencil,
            pColorBlendState = &colorBlend,
            pDynamicState = &dynamicState,
            layout = ShaderLayout,
            renderPass = legacyRenderPass,
            subpass = 0,
            basePipelineIndex = -1,
        };
        VulkanCompactPso result = new()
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

    private Vk.VkPipelineShaderStageCreateInfo CreateStage(ShaderStage stage, Vk.VkShaderStageFlags kind)
    {
        Backend.AssertSpirv(stage.Code);
        fixed (byte* code = stage.Code)
        {
            uint* words = (uint*)code;
            int wordCount = stage.Code.Length / sizeof(uint);
            if (wordCount < 5 || words[1] > 0x00010500)
                throw new GPUException(Error.Unsupported, "vulkan-compact requires Vulkan 1.2 SPIR-V (1.5 or earlier).");
            if (!ShaderInt64 || !StorageImageReadWithoutFormat || !StorageImageArrayNonUniformIndexing)
                AssertSupportedCapabilities(words, wordCount);
            Vk.VkShaderModuleCreateInfo info = new() { codeSize = (nuint)stage.Code.Length, pCode = words };
            Backend.CheckVk(Api.vkCreateShaderModule(&info, null, out Vk.VkShaderModule module), "vkCreateShaderModule");
            return new Vk.VkPipelineShaderStageCreateInfo
            {
                module = module,
                stage = kind,
                pName = Backend.AllocateUtf8(stage.EntryPoint),
            };
        }
    }

    private void AssertSupportedCapabilities(uint* words, int wordCount)
    {
        int index = 5;
        while (index < wordCount)
        {
            uint header = words[index];
            int count = (int)(header >> 16);
            ushort opcode = (ushort)header;
            if (count == 0 || index + count > wordCount || opcode != 17)
                break;
            uint capability = words[index + 1];
            if (capability == 11 && !ShaderInt64)
                throw new GPUException(Error.Unsupported, "Shader requires SPIR-V Int64 capability, which this device does not support.");
            if (capability == 55 && !StorageImageReadWithoutFormat)
                throw new GPUException(Error.Unsupported, "Shader requires StorageImageReadWithoutFormat capability, which this device does not support.");
            if (capability == 5309 && !StorageImageArrayNonUniformIndexing)
                throw new GPUException(Error.Unsupported, "Shader requires StorageImageArrayNonUniformIndexing capability, which this device does not support.");
            index += count;
        }
    }

    private void DestroyStage(Vk.VkPipelineShaderStageCreateInfo stage)
    {
        if (!stage.module.IsNull) Api.vkDestroyShaderModule(stage.module, null);
        NativeMemory.Free(stage.pName);
    }
}
