// Vulkan Compact command recording, descriptor-set binding, barriers, and queue submission.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vk = Vulkan;
using static global::Alco.Graphics.LowLevel.VulkanCompactBackend;

namespace Alco.Graphics.LowLevel;

internal static unsafe partial class VulkanCompactBackend
{
    internal static void RecordImageBarriers(VulkanCompactDevice state, Vk.VkCommandBuffer commandBuffer, ReadOnlySpan<Vk.VkImageMemoryBarrier2> barriers)
    {
        Debug.Assert(state != null && !commandBuffer.IsNull && barriers.Length != 0);
        fixed (Vk.VkImageMemoryBarrier2* pointer = barriers)
        {
            Vk.VkDependencyInfo dependency = new()
            {
                imageMemoryBarrierCount = (uint)barriers.Length,
                pImageMemoryBarriers = pointer,
            };
            state.Dispatch.CmdPipelineBarrier2(commandBuffer, &dependency);
        }
    }

    internal static void SubmitCommands(VulkanCompactDevice device, SubmitDesc desc, uint queueIndex, VulkanCompactSwapchain? present = null)
    {
        Debug.Assert(queueIndex < device.QueueCount);
        VulkanCompactQueue queue = device.Queues![queueIndex];
        VulkanCompactTimelineSemaphore? completion = (VulkanCompactTimelineSemaphore?)desc.Completion.Semaphore;
        Debug.Assert(completion != null && completion.Owner == device);
        uint commandCount = (uint)desc.Commands.Length + (present != null ? 1u : 0u);
        uint waitCount = (uint)desc.Waits.Length;
        for (int index = 0; index < desc.Commands.Length; ++index)
        {
            VulkanCompactCommandBuffer commands = (VulkanCompactCommandBuffer)desc.Commands[index];
            Debug.Assert(commands.Owner == device && !commands.Submitted &&
                device.Queues[commands.QueueIndex].FamilyIndex == queue.FamilyIndex);
            if (commands.Swapchain == null)
                continue;
            Debug.Assert(queueIndex == 0 && commands.Swapchain.Owner == device && commands.Swapchain.Acquired &&
                commands.Swapchain.AcquireWaitPending && commands.Swapchain.AcquireCommands == commands);
            ++waitCount;
        }
        if (commandCount > queue.CommandSubmitCapacity)
        {
            queue.CommandSubmitCapacity = Math.Max(commandCount, Math.Max(4u, queue.CommandSubmitCapacity * 2));
            queue.CommandSubmitInfos = (Vk.VkCommandBufferSubmitInfo*)NativeMemory.Realloc(queue.CommandSubmitInfos,
                (nuint)queue.CommandSubmitCapacity * (nuint)sizeof(Vk.VkCommandBufferSubmitInfo));
        }
        if (waitCount > queue.WaitSubmitCapacity)
        {
            queue.WaitSubmitCapacity = Math.Max(waitCount, Math.Max(4u, queue.WaitSubmitCapacity * 2));
            queue.WaitSubmitInfos = (Vk.VkSemaphoreSubmitInfo*)NativeMemory.Realloc(queue.WaitSubmitInfos,
                (nuint)queue.WaitSubmitCapacity * (nuint)sizeof(Vk.VkSemaphoreSubmitInfo));
        }
        for (int index = 0; index < desc.Waits.Length; ++index)
        {
            TimelinePoint point = desc.Waits[index];
            VulkanCompactTimelineSemaphore? semaphore = (VulkanCompactTimelineSemaphore?)point.Semaphore;
            Debug.Assert(semaphore != null && semaphore.Owner == device);
            queue.WaitSubmitInfos[index] = new Vk.VkSemaphoreSubmitInfo
            {
                semaphore = semaphore.Semaphore,
                value = point.Value,
                stageMask = Vk.VkPipelineStageFlags2.AllCommands,
            };
        }
        uint waitIndex = (uint)desc.Waits.Length;
        for (int index = 0; index < desc.Commands.Length; ++index)
        {
            VulkanCompactCommandBuffer commands = (VulkanCompactCommandBuffer)desc.Commands[index];
            queue.CommandSubmitInfos[index] = new Vk.VkCommandBufferSubmitInfo { commandBuffer = commands.Handle, deviceMask = 1 };
            if (commands.Swapchain != null)
            {
                queue.WaitSubmitInfos[waitIndex++] = new Vk.VkSemaphoreSubmitInfo
                {
                    semaphore = commands.Swapchain.Context!.Acquired,
                    stageMask = Vk.VkPipelineStageFlags2.AllCommands,
                };
            }
        }
        Vk.VkSemaphoreSubmitInfo* signals = stackalloc Vk.VkSemaphoreSubmitInfo[3];
        signals[0] = new Vk.VkSemaphoreSubmitInfo
        {
            semaphore = completion.Semaphore,
            value = desc.Completion.Value,
            stageMask = Vk.VkPipelineStageFlags2.AllCommands,
        };
        uint signalCount = 1;
        if (present != null)
        {
            Debug.Assert(queueIndex == 0 && present.Owner == device && present.Context != null);
            queue.CommandSubmitInfos[desc.Commands.Length] = new Vk.VkCommandBufferSubmitInfo
            {
                commandBuffer = present.Context.Tail,
                deviceMask = 1,
            };
            signals[signalCount++] = new Vk.VkSemaphoreSubmitInfo
            {
                semaphore = present.CurrentRenderedSemaphore,
                stageMask = Vk.VkPipelineStageFlags2.AllCommands,
            };
            ulong value = present.NextRetirementValue();
            signals[signalCount++] = new Vk.VkSemaphoreSubmitInfo
            {
                semaphore = present.RenderRetirement,
                value = value,
                stageMask = Vk.VkPipelineStageFlags2.AllCommands,
            };
            present.Context.RetirementValue = value;
        }
        Vk.VkSubmitInfo2 submitInfo = new()
        {
            waitSemaphoreInfoCount = waitCount,
            pWaitSemaphoreInfos = queue.WaitSubmitInfos,
            commandBufferInfoCount = commandCount,
            pCommandBufferInfos = queue.CommandSubmitInfos,
            signalSemaphoreInfoCount = signalCount,
            pSignalSemaphoreInfos = signals,
        };
        Backend.RequireVk(device.Dispatch.QueueSubmit2(queue.Handle, 1, &submitInfo, default), "vkQueueSubmit2");
        for (int index = 0; index < desc.Commands.Length; ++index)
        {
            VulkanCompactCommandBuffer commands = (VulkanCompactCommandBuffer)desc.Commands[index];
            commands.Submitted = true;
            if (commands.Swapchain == null)
                continue;
            commands.Swapchain.AcquireWaitPending = false;
            commands.Swapchain.AcquireCommands = null;
            commands.Swapchain = null;
        }
    }

    internal static Vk.VkBufferImageCopy2 MakeBufferTextureCopyRegion(VulkanCompactTexture texture, TextureCopyDesc copy, ulong bufferOffset)
    {
        uint mipWidth = Math.Max(texture.Width >> (int)copy.MipLevel, 1u);
        uint mipHeight = Math.Max(texture.Height >> (int)copy.MipLevel, 1u);
        uint mipDepth = Math.Max(texture.Depth >> (int)copy.MipLevel, 1u);
        Backend.AssertTextureCopyRegion(texture.Format, new Extent3D(mipWidth, mipHeight, mipDepth), copy.Offset, copy.Extent);

        uint width = copy.Extent.X == 0 ? mipWidth - copy.Offset.X : copy.Extent.X;
        TextureFormatInfo formatInfo = Gpu.GetTextureFormatInfo(texture.Format);
        ulong rowPitch = copy.RowPitchBytes == 0
            ? Backend.DivideUp(width, formatInfo.BlockExtent.X) * formatInfo.BytesPerBlock
            : copy.RowPitchBytes;
        Debug.Assert(copy.SlicePitchBytes == 0 || rowPitch != 0, "slice pitch conversion requires a non-zero row pitch");
        return new Vk.VkBufferImageCopy2
        {
            bufferOffset = bufferOffset,
            bufferRowLength = (uint)(copy.RowPitchBytes / formatInfo.BytesPerBlock * formatInfo.BlockExtent.X),
            bufferImageHeight = copy.SlicePitchBytes == 0 ? 0u : (uint)(copy.SlicePitchBytes / rowPitch * formatInfo.BlockExtent.Y),
            imageSubresource = new()
            {
                aspectMask = Backend.ImageAspects(texture.Format),
                mipLevel = copy.MipLevel,
                baseArrayLayer = copy.BaseSlice,
                layerCount = copy.SliceCount == 0 ? texture.LayerCount - copy.BaseSlice : copy.SliceCount,
            },
            imageOffset = new Vk.VkOffset3D((int)copy.Offset.X, (int)copy.Offset.Y, (int)copy.Offset.Z),
            imageExtent = new Vk.VkExtent3D(
                width,
                copy.Extent.Y == 0 ? mipHeight - copy.Offset.Y : copy.Extent.Y,
                copy.Extent.Z == 0 ? mipDepth - copy.Offset.Z : copy.Extent.Z),
        };
    }
}

internal sealed unsafe partial class VulkanCompactDevice
{
    /// <summary>Submits recorded command buffers without presenting.</summary>
    /// <param name="desc">The resource or operation description.</param>
    /// <param name="queueIndex">The queue index.</param>
    public override void Submit(SubmitDesc desc, uint queueIndex = 0)
    {
        Debug.Assert(queueIndex < QueueCount, "submit requires an available queue index");
        SubmitCommands(this, desc, queueIndex);
    }
}

internal sealed unsafe partial class VulkanCompactCommandBuffer
{
    internal void PushAddress(uint offset, ulong address)
    {
        Owner.Api.vkCmdPushConstants(Handle, Owner.ShaderLayout, VulkanCompactDevice.BindingStages, offset, sizeof(ulong), &address);
    }

    private void BindIndices(GPURange indices, IndexType type)
    {
        if (HasIndexBinding && BoundIndices.Buffer == indices.Buffer && BoundIndices.Offset == indices.Offset &&
            BoundIndices.Size == indices.Size && BoundIndexType == type)
            return;
        VulkanCompactGpuHeapOwner buffer = (VulkanCompactGpuHeapOwner)indices.Buffer!;
        Owner.Api.vkCmdBindIndexBuffer(Handle, buffer.Backing.Buffer, indices.Offset, (Vk.VkIndexType)type);
        BoundIndices = indices;
        BoundIndexType = type;
        HasIndexBinding = true;
    }

    private void BindRoot(GPURange root)
    {
        if (root.Buffer == null) return;
        Debug.Assert((root.Offset & 15) == 0);
        ulong address = ((VulkanCompactGpuHeapOwner)root.Buffer).Backing.Address + root.Offset;
        PushAddress(0, address);
    }

    private void BindSets(uint firstSet, uint count, Vk.VkDescriptorSet* sets)
    {
        Debug.Assert(QueueIndex < Owner.Caps.GeneralQueueCount + Owner.Caps.ComputeQueueCount);
        if (QueueIndex < Owner.Caps.GeneralQueueCount)
            Owner.Api.vkCmdBindDescriptorSets(Handle, Vk.VkPipelineBindPoint.Graphics, Owner.ShaderLayout, firstSet, count, sets, 0, null);
        Owner.Api.vkCmdBindDescriptorSets(Handle, Vk.VkPipelineBindPoint.Compute, Owner.ShaderLayout, firstSet, count, sets, 0, null);
    }

    /// <summary>Binds the texture descriptor heap for subsequent draws and dispatches.</summary>
    /// <param name="heap">The texture descriptor heap.</param>
    public override void SetTextureDescriptorHeap(GPUTextureDescriptorHeap heap)
    {
        VulkanCompactTextureDescriptorHeap textures = (VulkanCompactTextureDescriptorHeap)heap;
        Debug.Assert(textures.Owner == Owner);
        Vk.VkDescriptorSet* sets = stackalloc Vk.VkDescriptorSet[2] { textures.SampledSet, textures.StorageSet };
        BindSets(1, 2, sets);
        if (!Owner.StorageImageReadWithoutFormat)
            PushAddress(2 * sizeof(ulong), textures.FormatTagBuffer.Address);
    }

    /// <summary>Binds the sampler descriptor heap for subsequent draws and dispatches.</summary>
    /// <param name="heap">The sampler descriptor heap.</param>
    public override void SetSamplerDescriptorHeap(GPUSamplerDescriptorHeap heap)
    {
        VulkanCompactSamplerDescriptorHeap samplers = (VulkanCompactSamplerDescriptorHeap)heap;
        Debug.Assert(samplers.Owner == Owner);
        Vk.VkDescriptorSet set = samplers.Set;
        BindSets(3, 1, &set);
    }

    /// <summary>Binds a pipeline for subsequent draws and dispatches.</summary>
    /// <param name="pipeline">The pipeline to bind.</param>
    public override void BindPipeline(GPUPipeline pipeline)
    {
        VulkanCompactPso vulkanPso = (VulkanCompactPso)pipeline;
        Debug.Assert(vulkanPso != null);
        Owner.Api.vkCmdBindPipeline(Handle, vulkanPso.BindPoint, vulkanPso.Pipeline);
    }

    /// <summary>Sets the top-left framebuffer viewport for upward-positive clip Y.</summary>
    /// <param name="viewport">The viewport rectangle and depth range.</param>
    public override void SetViewport(Viewport viewport)
    {
        Vk.VkViewport vkViewport = new()
        {
            x = viewport.X,
            y = viewport.Y + viewport.Height,
            width = viewport.Width,
            height = -viewport.Height,
            minDepth = viewport.MinDepth,
            maxDepth = viewport.MaxDepth,
        };
        Owner.Dispatch.CmdSetViewportWithCount(Handle, 1, &vkViewport);
    }

    /// <summary>Sets the scissor rectangle.</summary>
    /// <param name="scissor">The scissor rectangle.</param>
    public override void SetScissor(Scissor scissor)
    {
        Vk.VkRect2D vkScissor = new(scissor.X, scissor.Y, scissor.Width, scissor.Height);
        Owner.Dispatch.CmdSetScissorWithCount(Handle, 1, &vkScissor);
    }

    /// <summary>Sets depth and stencil tests for the current render pass.</summary>
    /// <param name="state">The depth and stencil state.</param>
    public override void SetDepthStencil(DepthStencilState state)
    {
        Owner.Dispatch.CmdSetDepthTestEnable(Handle, state.DepthTest);
        if (state.DepthTest)
        {
            Owner.Dispatch.CmdSetDepthWriteEnable(Handle, state.DepthWrite);
            Owner.Dispatch.CmdSetDepthCompareOp(Handle, (Vk.VkCompareOp)state.DepthCompare);
        }
        Owner.Dispatch.CmdSetStencilTestEnable(Handle, state.StencilTest);
        if (!state.StencilTest)
            return;

        Owner.Dispatch.CmdSetStencilOp(Handle, Vk.VkStencilFaceFlags.Front,
            (Vk.VkStencilOp)state.Front.Fail, (Vk.VkStencilOp)state.Front.Pass,
            (Vk.VkStencilOp)state.Front.DepthFail, (Vk.VkCompareOp)state.Front.Compare);
        Owner.Dispatch.CmdSetStencilOp(Handle, Vk.VkStencilFaceFlags.Back,
            (Vk.VkStencilOp)state.Back.Fail, (Vk.VkStencilOp)state.Back.Pass,
            (Vk.VkStencilOp)state.Back.DepthFail, (Vk.VkCompareOp)state.Back.Compare);
        Owner.Api.vkCmdSetStencilCompareMask(Handle, Vk.VkStencilFaceFlags.FrontAndBack, state.StencilReadMask);
        Owner.Api.vkCmdSetStencilWriteMask(Handle, Vk.VkStencilFaceFlags.FrontAndBack, state.StencilWriteMask);
        Owner.Api.vkCmdSetStencilReference(Handle, Vk.VkStencilFaceFlags.Front, state.Front.Reference);
        Owner.Api.vkCmdSetStencilReference(Handle, Vk.VkStencilFaceFlags.Back, state.Back.Reference);
    }

    /// <summary>Begins a render pass with the given attachments.</summary>
    /// <param name="desc">The resource or operation description.</param>
    /// <param name="flags">The rendering behavior flags.</param>
    public override void BeginRenderPass(GPURenderingDesc desc, RenderingFlags flags = RenderingFlags.None)
    {
        Debug.Assert(desc.Colors.Length <= Backend.MaxColorAttachments);
        VulkanCompactRenderView? depthView = (VulkanCompactRenderView?)desc.Depth.RenderView;
        VulkanCompactRenderView? stencilView = (VulkanCompactRenderView?)desc.Stencil.RenderView;
        VulkanCompactRenderView? areaView = desc.Colors.Length != 0
            ? (VulkanCompactRenderView?)desc.Colors[0].RenderView
            : depthView ?? stencilView;
        Debug.Assert(areaView != null, "beginRenderPass requires an attachment to determine the render area");

        for (int index = 0; index < desc.Colors.Length; ++index)
        {
            GPUColorAttachment attachment = desc.Colors[index];
            VulkanCompactRenderView? view = (VulkanCompactRenderView?)attachment.RenderView;
            Debug.Assert(view != null);
            VulkanCompactRenderView? resolveView = (VulkanCompactRenderView?)attachment.ResolveView;
            if (resolveView != null)
            {
                Debug.Assert(view.Source.SampleCount == 4 && resolveView.Source.SampleCount == 1,
                    "color resolve requires a four-sample source and single-sample target");
                Debug.Assert(resolveView.Source.Format == view.Source.Format && Backend.SupportsColorResolve(view.Source.Format),
                    "resolve views match the attachment format and require a supported resolve format");
                Debug.Assert(Backend.IsColorResolveTarget(resolveView.Source.Type, resolveView.Source.Usage),
                    "resolve targets are 2D color attachments without storage usage");
                Debug.Assert(view.Width == areaView.Width && view.Height == areaView.Height &&
                    resolveView.Width == areaView.Width && resolveView.Height == areaView.Height, "resolve views match the render area");
                Debug.Assert(flags == RenderingFlags.None, "color resolve does not support pass continuation");
            }
        }

        if (Owner.DynamicRendering)
        {
            Vk.VkRenderingAttachmentInfo* colorAttachments = stackalloc Vk.VkRenderingAttachmentInfo[(int)Backend.MaxColorAttachments];
            for (int index = 0; index < desc.Colors.Length; ++index)
            {
                GPUColorAttachment attachment = desc.Colors[index];
                VulkanCompactRenderView view = (VulkanCompactRenderView)attachment.RenderView!;
                VulkanCompactRenderView? resolveView = (VulkanCompactRenderView?)attachment.ResolveView;
                Vk.VkClearColorValue clear = new();
                clear.float32[0] = attachment.Clear.X;
                clear.float32[1] = attachment.Clear.Y;
                clear.float32[2] = attachment.Clear.Z;
                clear.float32[3] = attachment.Clear.W;
                colorAttachments[index] = new Vk.VkRenderingAttachmentInfo
                {
                    imageView = view.View,
                    imageLayout = Vk.VkImageLayout.General,
                    resolveMode = resolveView != null ? Vk.VkResolveModeFlags.Average : Vk.VkResolveModeFlags.None,
                    resolveImageView = resolveView != null ? resolveView.View : default,
                    resolveImageLayout = Vk.VkImageLayout.General,
                    loadOp = (Vk.VkAttachmentLoadOp)attachment.Load,
                    storeOp = (Vk.VkAttachmentStoreOp)attachment.Store,
                    clearValue = new Vk.VkClearValue { color = clear },
                };
            }

            Vk.VkRenderingAttachmentInfo depthAttachment = new()
            {
                imageView = depthView != null ? depthView.View : default,
                imageLayout = Vk.VkImageLayout.General,
                loadOp = (Vk.VkAttachmentLoadOp)desc.Depth.Load,
                storeOp = (Vk.VkAttachmentStoreOp)desc.Depth.Store,
                clearValue = new Vk.VkClearValue { depthStencil = new Vk.VkClearDepthStencilValue(desc.Depth.Clear, 0) },
            };
            Vk.VkRenderingAttachmentInfo stencilAttachment = new()
            {
                imageView = stencilView != null ? stencilView.View : default,
                imageLayout = Vk.VkImageLayout.General,
                loadOp = (Vk.VkAttachmentLoadOp)desc.Stencil.Load,
                storeOp = (Vk.VkAttachmentStoreOp)desc.Stencil.Store,
                clearValue = new Vk.VkClearValue { depthStencil = new Vk.VkClearDepthStencilValue(0, desc.Stencil.Clear) },
            };
            Vk.VkRenderingInfo renderingInfo = new()
            {
                flags = (Vk.VkRenderingFlags)flags,
                renderArea = new Vk.VkRect2D(0, 0, areaView.Width, areaView.Height),
                layerCount = 1,
                colorAttachmentCount = (uint)desc.Colors.Length,
                pColorAttachments = colorAttachments,
                pDepthAttachment = depthView != null ? &depthAttachment : null,
                pStencilAttachment = stencilView != null ? &stencilAttachment : null,
            };
            Owner.Dispatch.CmdBeginRendering(Handle, &renderingInfo);
        }
        else
        {
            BeginLegacyRenderPass(this, desc, flags, areaView);
        }

        SetViewport(new Viewport { Width = areaView.Width, Height = areaView.Height });
        SetScissor(new Scissor { Width = areaView.Width, Height = areaView.Height });
        SetDepthStencil(default);
    }

    /// <summary>Ends the current render pass.</summary>
    public override void EndRenderPass()
    {
        if (Owner.DynamicRendering)
            Owner.Dispatch.CmdEndRendering(Handle);
        else
            EndLegacyRenderPass(this);
    }

    /// <summary>Records a non-indexed draw.</summary>
    public override void Draw(GPURange root, uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0)
    {
        BindRoot(root);
        Owner.Api.vkCmdDraw(Handle, vertexCount, instanceCount, firstVertex, firstInstance);
    }

    /// <summary>Records an indexed draw.</summary>
    public override void DrawIndexed(GPURange root, GPURange indices, IndexType type, uint indexCount, uint instanceCount = 1,
                                     uint firstIndex = 0, int vertexOffset = 0, uint firstInstance = 0)
    {
        Debug.Assert(Owner != null);
        BindRoot(root);
        BindIndices(indices, type);
        Owner.Api.vkCmdDrawIndexed(Handle, indexCount, instanceCount, firstIndex, vertexOffset, firstInstance);
    }

    /// <summary>Records draws with arguments read from GPU memory.</summary>
    public override void DrawIndirect(GPURange root, GPURange arguments, uint drawCount = 1, uint stride = 0)
    {
        if (drawCount == 0) return;
        Debug.Assert(Owner != null);
        BindRoot(root);
        Vk.VkBuffer buffer = ((VulkanCompactGpuHeapOwner)arguments.Buffer!).Backing.Buffer;
        Owner.Api.vkCmdDrawIndirect(Handle, buffer, arguments.Offset, drawCount,
            stride == 0 ? (uint)sizeof(Vk.VkDrawIndirectCommand) : stride);
    }

    /// <summary>Records indexed draws with arguments read from GPU memory.</summary>
    public override void DrawIndexedIndirect(GPURange root, GPURange indices, IndexType type, GPURange arguments, uint drawCount = 1, uint stride = 0)
    {
        if (drawCount == 0) return;
        Debug.Assert(Owner != null);
        BindRoot(root);
        BindIndices(indices, type);
        Vk.VkBuffer buffer = ((VulkanCompactGpuHeapOwner)arguments.Buffer!).Backing.Buffer;
        Owner.Api.vkCmdDrawIndexedIndirect(Handle, buffer, arguments.Offset, drawCount,
            stride == 0 ? (uint)sizeof(Vk.VkDrawIndexedIndirectCommand) : stride);
    }

    /// <summary>Rejects mesh draws, which the compact backend does not support.</summary>
    public override void DrawMeshlets(GPURange root, Extent3D groupCount) =>
        throw new GPUException(Error.Unsupported, "vulkan-compact does not support mesh shaders.");

    /// <summary>Rejects indirect mesh draws, which the compact backend does not support.</summary>
    public override void DrawMeshletsIndirect(GPURange root, GPURange arguments, uint drawCount = 1, uint stride = 0) =>
        throw new GPUException(Error.Unsupported, "vulkan-compact does not support mesh shaders.");

    /// <summary>Records a compute dispatch.</summary>
    public override void Dispatch(GPURange root, Extent3D groupCount)
    {
        BindRoot(root);
        Owner.Api.vkCmdDispatch(Handle, groupCount.X, groupCount.Y, groupCount.Z);
    }

    /// <summary>Records a compute dispatch with arguments read from GPU memory.</summary>
    public override void DispatchIndirect(GPURange root, GPURange arguments)
    {
        Debug.Assert(Owner != null);
        BindRoot(root);
        Vk.VkBuffer buffer = ((VulkanCompactGpuHeapOwner)arguments.Buffer!).Backing.Buffer;
        Owner.Api.vkCmdDispatchIndirect(Handle, buffer, arguments.Offset);
    }

    /// <summary>Records a linear GPU-memory copy.</summary>
    public override void CopyMemory(GPURange source, GPURange destination)
    {
        Debug.Assert(Owner != null);
        Vk.VkBufferCopy2 region = new()
        {
            srcOffset = source.Offset,
            dstOffset = destination.Offset,
            size = source.Size,
        };
        Vk.VkCopyBufferInfo2 info = new()
        {
            srcBuffer = ((VulkanCompactGpuHeapOwner)source.Buffer!).Backing.Buffer,
            dstBuffer = ((VulkanCompactGpuHeapOwner)destination.Buffer!).Backing.Buffer,
            regionCount = 1,
            pRegions = &region,
        };
        Owner.Dispatch.CmdCopyBuffer2(Handle, &info);
    }

    /// <summary>Records an upload into a texture region.</summary>
    public override void CopyMemoryToTexture(GPURange source, GPUTexture destination, TextureCopyDesc copy = default)
    {
        VulkanCompactTexture vulkanDestination = (VulkanCompactTexture)destination;
        Debug.Assert(Owner == vulkanDestination.Owner && (vulkanDestination.Swapchain == null || QueueIndex == 0));
        Vk.VkBufferImageCopy2 bufferRegion = MakeBufferTextureCopyRegion(vulkanDestination, copy, source.Offset);
        Vk.VkCopyBufferToImageInfo2 info = new()
        {
            srcBuffer = ((VulkanCompactGpuHeapOwner)source.Buffer!).Backing.Buffer,
            dstImage = vulkanDestination.Image,
            dstImageLayout = Vk.VkImageLayout.General,
            regionCount = 1,
            pRegions = &bufferRegion,
        };
        Owner.Dispatch.CmdCopyBufferToImage2(Handle, &info);
    }

    /// <summary>Records a readback from a texture region.</summary>
    public override void CopyTextureToMemory(GPUTexture source, GPURange destination, TextureCopyDesc copy = default)
    {
        VulkanCompactTexture vulkanSource = (VulkanCompactTexture)source;
        Debug.Assert(Owner == vulkanSource.Owner && (vulkanSource.Swapchain == null || QueueIndex == 0));
        Vk.VkBufferImageCopy2 bufferRegion = MakeBufferTextureCopyRegion(vulkanSource, copy, destination.Offset);
        Vk.VkCopyImageToBufferInfo2 info = new()
        {
            srcImage = vulkanSource.Image,
            srcImageLayout = Vk.VkImageLayout.General,
            dstBuffer = ((VulkanCompactGpuHeapOwner)destination.Buffer!).Backing.Buffer,
            regionCount = 1,
            pRegions = &bufferRegion,
        };
        Owner.Dispatch.CmdCopyImageToBuffer2(Handle, &info);
    }

    /// <summary>Records a non-overlapping texture copy outside render passes.</summary>
    public override void CopyTexture(GPUTexture source, GPUTexture destination, TextureRegionCopyDesc copy = default)
    {
        VulkanCompactTexture vulkanSource = (VulkanCompactTexture)source;
        VulkanCompactTexture vulkanDestination = (VulkanCompactTexture)destination;
        Debug.Assert(vulkanSource.Owner == Owner && vulkanDestination.Owner == Owner);
        Debug.Assert((vulkanSource.Swapchain == null && vulkanDestination.Swapchain == null) || QueueIndex == 0);
        Debug.Assert(vulkanSource.Format == vulkanDestination.Format && vulkanSource.Type == vulkanDestination.Type);
        Extent3D mipExtent = new()
        {
            X = Math.Max(vulkanSource.Width >> (int)copy.SourceMipLevel, 1u),
            Y = Math.Max(vulkanSource.Height >> (int)copy.SourceMipLevel, 1u),
            Z = Math.Max(vulkanSource.Depth >> (int)copy.SourceMipLevel, 1u),
        };
        Debug.Assert(mipExtent.X == Math.Max(vulkanDestination.Width >> (int)copy.DestinationMipLevel, 1u) &&
            mipExtent.Y == Math.Max(vulkanDestination.Height >> (int)copy.DestinationMipLevel, 1u) &&
            mipExtent.Z == Math.Max(vulkanDestination.Depth >> (int)copy.DestinationMipLevel, 1u));
        Backend.AssertTextureCopyRegion(vulkanSource.Format, mipExtent, copy.SourceOffset, copy.Extent);
        Backend.AssertTextureCopyRegion(vulkanDestination.Format, mipExtent, copy.DestinationOffset, copy.Extent);
        uint slices = copy.SliceCount == 0 ? vulkanSource.LayerCount - copy.SourceBaseSlice : copy.SliceCount;
        Vk.VkImageCopy2 region = new()
        {
            srcSubresource = new()
            {
                aspectMask = Backend.ImageAspects(vulkanSource.Format),
                mipLevel = copy.SourceMipLevel,
                baseArrayLayer = copy.SourceBaseSlice,
                layerCount = slices,
            },
            srcOffset = new() { x = (int)copy.SourceOffset.X, y = (int)copy.SourceOffset.Y, z = (int)copy.SourceOffset.Z },
            dstSubresource = new()
            {
                aspectMask = Backend.ImageAspects(vulkanDestination.Format),
                mipLevel = copy.DestinationMipLevel,
                baseArrayLayer = copy.DestinationBaseSlice,
                layerCount = slices,
            },
            dstOffset = new() { x = (int)copy.DestinationOffset.X, y = (int)copy.DestinationOffset.Y, z = (int)copy.DestinationOffset.Z },
            extent = new()
            {
                width = copy.Extent.X == 0 ? mipExtent.X - copy.SourceOffset.X : copy.Extent.X,
                height = copy.Extent.Y == 0 ? mipExtent.Y - copy.SourceOffset.Y : copy.Extent.Y,
                depth = copy.Extent.Z == 0 ? mipExtent.Z - copy.SourceOffset.Z : copy.Extent.Z,
            },
        };
        Vk.VkCopyImageInfo2 info = new()
        {
            srcImage = vulkanSource.Image,
            srcImageLayout = Vk.VkImageLayout.General,
            dstImage = vulkanDestination.Image,
            dstImageLayout = Vk.VkImageLayout.General,
            regionCount = 1,
            pRegions = &region,
        };
        Owner.Dispatch.CmdCopyImage2(Handle, &info);
    }

    /// <summary>Inserts an execution and memory dependency between two command scopes.</summary>
    public override void Barrier(Stage before, Access beforeAccess, Stage after, Access afterAccess)
    {
        Vk.VkMemoryBarrier2 memoryBarrier = new()
        {
            srcStageMask = ToVkStage(before),
            srcAccessMask = ToVkAccess(beforeAccess),
            dstStageMask = ToVkStage(after),
            dstAccessMask = ToVkAccess(afterAccess),
        };
        Vk.VkDependencyInfo dependency = new()
        {
            memoryBarrierCount = 1,
            pMemoryBarriers = &memoryBarrier,
        };
        Owner.Dispatch.CmdPipelineBarrier2(Handle, &dependency);
    }

    /// <summary>Records a timestamp that is written to the first span element once the stage completes.</summary>
    public override void WriteTimestamp(Span<ulong> destination, Stage stage = Stage.AllCommands)
    {
        Debug.Assert(Owner != null);
        if (TimestampPool.IsNull) return;
        Debug.Assert(TimestampCount < Owner.TimestampQueryCount);
        Debug.Assert(!destination.IsEmpty);
        TimestampDestinations![TimestampCount] = (ulong*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(destination));
        Owner.Dispatch.CmdWriteTimestamp2(Handle, ToVkStage(stage), TimestampPool, TimestampCount++);
    }

    /// <summary>Initializes a newly placed texture for rendering use.</summary>
    public override void InitializeTexture(GPUTexture texture)
    {
        VulkanCompactTexture vulkanTexture = (VulkanCompactTexture)texture;
        Debug.Assert(vulkanTexture != null && Owner == vulkanTexture.Owner && vulkanTexture.Swapchain == null);
        Vk.VkImageMemoryBarrier2 imageBarrier = new()
        {
            srcStageMask = Vk.VkPipelineStageFlags2.AllCommands,
            dstStageMask = Vk.VkPipelineStageFlags2.AllCommands,
            dstAccessMask = Vk.VkAccessFlags2.MemoryRead | Vk.VkAccessFlags2.MemoryWrite,
            oldLayout = Vk.VkImageLayout.Undefined,
            newLayout = Vk.VkImageLayout.General,
            srcQueueFamilyIndex = Backend.VkQueueFamilyIgnored,
            dstQueueFamilyIndex = Backend.VkQueueFamilyIgnored,
            image = vulkanTexture.Image,
            subresourceRange = new Vk.VkImageSubresourceRange
            {
                aspectMask = Backend.ImageAspects(vulkanTexture.Format),
                levelCount = Backend.VkRemainingMipLevels,
                layerCount = Backend.VkRemainingArrayLayers,
            },
        };
        RecordImageBarriers(Owner, Handle, new ReadOnlySpan<Vk.VkImageMemoryBarrier2>(in imageBarrier));
    }

    /// <summary>Opens a named debug group nesting all commands until the matching end.</summary>
    public override void BeginDebugGroup(ReadOnlySpan<char> name)
    {
        if (!Owner.DebugMarkers) return;
        int capacity = System.Text.Encoding.UTF8.GetMaxByteCount(name.Length) + 1;
        byte* utf8 = stackalloc byte[capacity];
        utf8[System.Text.Encoding.UTF8.GetBytes(name, new Span<byte>(utf8, capacity - 1))] = 0;
        Vk.VkDebugUtilsLabelEXT info = new() { pLabelName = utf8 };
        Owner.InstanceApi.vkCmdBeginDebugUtilsLabelEXT(Handle, &info);
    }

    /// <summary>Closes the innermost open debug group.</summary>
    public override void EndDebugGroup()
    {
        if (!Owner.DebugMarkers) return;
        Owner.InstanceApi.vkCmdEndDebugUtilsLabelEXT(Handle);
    }

    /// <summary>Inserts a standalone debug marker at the current position.</summary>
    public override void InsertDebugMarker(ReadOnlySpan<char> name)
    {
        if (!Owner.DebugMarkers) return;
        int capacity = System.Text.Encoding.UTF8.GetMaxByteCount(name.Length) + 1;
        byte* utf8 = stackalloc byte[capacity];
        utf8[System.Text.Encoding.UTF8.GetBytes(name, new Span<byte>(utf8, capacity - 1))] = 0;
        Vk.VkDebugUtilsLabelEXT info = new() { pLabelName = utf8 };
        Owner.InstanceApi.vkCmdInsertDebugUtilsLabelEXT(Handle, &info);
    }

    /// <summary>Finishes recording for submission through GPUDevice.Submit or GPUDevice.SubmitAndPresent.</summary>
    public override void EndCommands()
    {
        Backend.RequireVk(Owner.Api.vkEndCommandBuffer(Handle), "vkEndCommandBuffer");
    }
}
