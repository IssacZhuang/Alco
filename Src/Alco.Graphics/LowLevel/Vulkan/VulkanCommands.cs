// Vulkan 1.4 command recording using descriptor heaps, mesh shaders, optional device-address commands, and allocation-free submission.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vk = Vulkan;
using static global::Alco.Graphics.LowLevel.VulkanBackend;

namespace Alco.Graphics.LowLevel;

internal static unsafe partial class VulkanBackend
{
    internal static void RecordImageBarriers(VulkanDevice state, Vk.VkCommandBuffer commandBuffer, ReadOnlySpan<Vk.VkImageMemoryBarrier2> barriers)
    {
        Debug.Assert(state != null && !commandBuffer.IsNull && barriers.Length != 0);
        fixed (Vk.VkImageMemoryBarrier2* pointer = barriers)
        {
            Vk.VkDependencyInfo dependency = new()
            {
                imageMemoryBarrierCount = (uint)barriers.Length,
                pImageMemoryBarriers = pointer,
            };
            state.Api.vkCmdPipelineBarrier2(commandBuffer, &dependency);
        }
    }

    internal static void MakeHeapBindInfo(GPURange heap, ulong reservedAlignment, ulong reservedSize, ref Vk.VkBindHeapInfoEXT output)
    {
        ulong reservedOffset = Backend.AlignUp(heap.Size, reservedAlignment);
        output = new Vk.VkBindHeapInfoEXT
        {
            heapRange = new Vk.VkDeviceAddressRangeKHR
            {
                address = ((VulkanGpuHeapOwner)heap.Buffer!).Backing.Address + heap.Offset,
                size = reservedOffset + reservedSize,
            },
            reservedRangeOffset = reservedOffset,
            reservedRangeSize = reservedSize,
        };
    }

    internal static void SubmitCommands(VulkanDevice device, SubmitDesc desc, uint queueIndex, VulkanSwapchain? present = null)
    {
        Debug.Assert(queueIndex < device.QueueCount);
        VulkanQueue queue = device.Queues![queueIndex];
        VulkanTimelineSemaphore? completion = (VulkanTimelineSemaphore?)desc.Completion.Semaphore;
        Debug.Assert(completion != null && completion.Owner == device);
        uint commandCount = (uint)desc.Commands.Length + (present != null ? 1u : 0u);
        uint waitCount = (uint)desc.Waits.Length;
        for (int index = 0; index < desc.Commands.Length; ++index)
        {
            VulkanCommandBuffer commands = (VulkanCommandBuffer)desc.Commands[index];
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
            VulkanTimelineSemaphore? semaphore = (VulkanTimelineSemaphore?)point.Semaphore;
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
            VulkanCommandBuffer commands = (VulkanCommandBuffer)desc.Commands[index];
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
                semaphore = present.Context.Rendered,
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
        Backend.RequireVk(device.Api.vkQueueSubmit2(queue.Handle, 1, &submitInfo, default), "vkQueueSubmit2");
        for (int index = 0; index < desc.Commands.Length; ++index)
        {
            VulkanCommandBuffer commands = (VulkanCommandBuffer)desc.Commands[index];
            commands.Submitted = true;
            if (commands.Swapchain == null)
                continue;
            commands.Swapchain.AcquireWaitPending = false;
            commands.Swapchain.AcquireCommands = null;
            commands.Swapchain = null;
        }
    }

    internal static Vk.VkDeviceMemoryImageCopyKHR MakeTextureCopyRegion(VulkanTexture texture, TextureCopyDesc copy, GPURange memory)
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
        return new Vk.VkDeviceMemoryImageCopyKHR
        {
            addressRange = new()
            {
                address = ((VulkanGpuHeapOwner)memory.Buffer!).Backing.Address + memory.Offset,
                size = memory.Size,
            },
            addressFlags = AddressFlags,
            addressRowLength = (uint)(copy.RowPitchBytes / formatInfo.BytesPerBlock * formatInfo.BlockExtent.X),
            addressImageHeight = copy.SlicePitchBytes == 0 ? 0u : (uint)(copy.SlicePitchBytes / rowPitch * formatInfo.BlockExtent.Y),
            imageSubresource = new()
            {
                aspectMask = Backend.ImageAspects(texture.Format),
                mipLevel = copy.MipLevel,
                baseArrayLayer = copy.BaseSlice,
                layerCount = copy.SliceCount == 0 ? texture.LayerCount - copy.BaseSlice : copy.SliceCount,
            },
            imageLayout = Vk.VkImageLayout.General,
            imageOffset = new Vk.VkOffset3D((int)copy.Offset.X, (int)copy.Offset.Y, (int)copy.Offset.Z),
            imageExtent = new Vk.VkExtent3D(
                width,
                copy.Extent.Y == 0 ? mipHeight - copy.Offset.Y : copy.Extent.Y,
                copy.Extent.Z == 0 ? mipDepth - copy.Offset.Z : copy.Extent.Z),
        };
    }

    internal static Vk.VkBufferImageCopy2 BufferTextureCopyRegion(in Vk.VkDeviceMemoryImageCopyKHR region, ulong offset) => new()
    {
        bufferOffset = offset,
        bufferRowLength = region.addressRowLength,
        bufferImageHeight = region.addressImageHeight,
        imageSubresource = region.imageSubresource,
        imageOffset = region.imageOffset,
        imageExtent = region.imageExtent,
    };
}

internal sealed unsafe partial class VulkanDevice
{
    /// <summary>Submits recorded command buffers without presenting.</summary>
    public override void Submit(SubmitDesc desc, uint queueIndex = 0)
    {
        Debug.Assert(queueIndex < QueueCount, "submit requires an available queue index");
        SubmitCommands(this, desc, queueIndex);
    }
}

internal sealed unsafe partial class VulkanCommandBuffer
{
    internal void PushAddress(uint offset, ulong address)
    {
        Vk.VkPushDataInfoEXT info = new()
        {
            offset = offset,
            data = new() { address = &address, size = sizeof(ulong) },
        };
        Owner.Api.vkCmdPushDataEXT(Handle, &info);
    }

    private void BindIndices(GPURange indices, IndexType type)
    {
        if (HasIndexBinding && BoundIndices.Buffer == indices.Buffer && BoundIndices.Offset == indices.Offset &&
            BoundIndices.Size == indices.Size && BoundIndexType == type)
            return;
        VulkanGpuHeapOwner buffer = (VulkanGpuHeapOwner)indices.Buffer!;
        if (!Owner.AddressCommands)
        {
            Owner.Api.vkCmdBindIndexBuffer2(Handle, buffer.Backing.Buffer, indices.Offset, indices.Size, (Vk.VkIndexType)type);
        }
        else
        {
            Vk.VkBindIndexBuffer3InfoKHR info = new()
            {
                addressRange = new()
                {
                    address = buffer.Backing.Address + indices.Offset,
                    size = indices.Size,
                },
                addressFlags = AddressFlags,
                indexType = (Vk.VkIndexType)type,
            };
            Owner.Api.vkCmdBindIndexBuffer3KHR(Handle, &info);
        }
        BoundIndices = indices;
        BoundIndexType = type;
        HasIndexBinding = true;
    }

    private void BindRoot(GPURange root)
    {
        if (root.Buffer == null) return;
        Debug.Assert((root.Offset & 15) == 0);
        ulong address = ((VulkanGpuHeapOwner)root.Buffer).Backing.Address + root.Offset;
        PushAddress(0, address);
    }

    /// <summary>Binds the texture descriptor heap subsequent draws read bindless slots from.</summary>
    public override void SetTextureDescriptorHeap(GPUTextureDescriptorHeap heap)
    {
        VulkanTextureDescriptorHeap vulkanHeap = (VulkanTextureDescriptorHeap)heap;
        Debug.Assert(vulkanHeap != null && Owner == vulkanHeap.Owner);
        ref readonly Vk.VkPhysicalDeviceDescriptorHeapPropertiesEXT properties = ref Owner.HeapProperties;
        Vk.VkBindHeapInfoEXT bindInfo = new();
        MakeHeapBindInfo(
            vulkanHeap.Storage.Range.GPURange,
            properties.imageDescriptorAlignment > properties.bufferDescriptorAlignment
                ? properties.imageDescriptorAlignment
                : properties.bufferDescriptorAlignment,
            properties.minResourceHeapReservedRange,
            ref bindInfo);
        Owner.Api.vkCmdBindResourceHeapEXT(Handle, &bindInfo);
    }

    /// <summary>Binds the sampler descriptor heap subsequent draws read bindless slots from.</summary>
    public override void SetSamplerDescriptorHeap(GPUSamplerDescriptorHeap heap)
    {
        VulkanSamplerDescriptorHeap vulkanHeap = (VulkanSamplerDescriptorHeap)heap;
        Debug.Assert(vulkanHeap != null && Owner == vulkanHeap.Owner);
        ref readonly Vk.VkPhysicalDeviceDescriptorHeapPropertiesEXT properties = ref Owner.HeapProperties;
        Vk.VkBindHeapInfoEXT bindInfo = new();
        MakeHeapBindInfo(vulkanHeap.Storage.Range.GPURange, properties.samplerDescriptorAlignment, properties.minSamplerHeapReservedRange, ref bindInfo);
        Owner.Api.vkCmdBindSamplerHeapEXT(Handle, &bindInfo);
    }

    /// <summary>Binds a pipeline for subsequent draws and dispatches.</summary>
    public override void BindPipeline(GPUPipeline pipeline)
    {
        VulkanPso vulkanPso = (VulkanPso)pipeline;
        Debug.Assert(vulkanPso != null);
        Owner.Api.vkCmdBindPipeline(Handle, vulkanPso.BindPoint, vulkanPso.Pipeline);
    }

    /// <summary>Sets the top-left framebuffer viewport for upward-positive clip Y.</summary>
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
        Owner.Api.vkCmdSetViewportWithCount(Handle, 1, &vkViewport);
    }

    /// <summary>Sets the scissor rectangle.</summary>
    public override void SetScissor(Scissor scissor)
    {
        Vk.VkRect2D vkScissor = new(scissor.X, scissor.Y, scissor.Width, scissor.Height);
        Owner.Api.vkCmdSetScissorWithCount(Handle, 1, &vkScissor);
    }

    /// <summary>Sets depth and stencil tests for the current render pass.</summary>
    public override void SetDepthStencil(DepthStencilState state)
    {
        Owner.Api.vkCmdSetDepthTestEnable(Handle, state.DepthTest);
        if (state.DepthTest)
        {
            Owner.Api.vkCmdSetDepthWriteEnable(Handle, state.DepthWrite);
            Owner.Api.vkCmdSetDepthCompareOp(Handle, (Vk.VkCompareOp)state.DepthCompare);
        }
        Owner.Api.vkCmdSetStencilTestEnable(Handle, state.StencilTest);
        if (!state.StencilTest)
            return;

        Owner.Api.vkCmdSetStencilOp(Handle, Vk.VkStencilFaceFlags.Front,
            (Vk.VkStencilOp)state.Front.Fail, (Vk.VkStencilOp)state.Front.Pass,
            (Vk.VkStencilOp)state.Front.DepthFail, (Vk.VkCompareOp)state.Front.Compare);
        Owner.Api.vkCmdSetStencilOp(Handle, Vk.VkStencilFaceFlags.Back,
            (Vk.VkStencilOp)state.Back.Fail, (Vk.VkStencilOp)state.Back.Pass,
            (Vk.VkStencilOp)state.Back.DepthFail, (Vk.VkCompareOp)state.Back.Compare);
        Owner.Api.vkCmdSetStencilCompareMask(Handle, Vk.VkStencilFaceFlags.FrontAndBack, state.StencilReadMask);
        Owner.Api.vkCmdSetStencilWriteMask(Handle, Vk.VkStencilFaceFlags.FrontAndBack, state.StencilWriteMask);
        Owner.Api.vkCmdSetStencilReference(Handle, Vk.VkStencilFaceFlags.Front, state.Front.Reference);
        Owner.Api.vkCmdSetStencilReference(Handle, Vk.VkStencilFaceFlags.Back, state.Back.Reference);
    }

    /// <summary>Begins a dynamic render pass with the given attachments.</summary>
    public override void BeginRenderPass(GPURenderingDesc desc, RenderingFlags flags = RenderingFlags.None)
    {
        Debug.Assert(desc.Colors.Length <= Backend.MaxColorAttachments);
        VulkanRenderView? depthView = (VulkanRenderView?)desc.Depth.RenderView;
        VulkanRenderView? stencilView = (VulkanRenderView?)desc.Stencil.RenderView;
        VulkanRenderView? areaView = desc.Colors.Length != 0
            ? (VulkanRenderView?)desc.Colors[0].RenderView
            : depthView ?? stencilView;
        Debug.Assert(areaView != null, "beginRenderPass requires an attachment to determine the render area");

        Vk.VkRenderingAttachmentInfo* colorAttachments = stackalloc Vk.VkRenderingAttachmentInfo[(int)Backend.MaxColorAttachments];
        for (int index = 0; index < desc.Colors.Length; ++index)
        {
            GPUColorAttachment attachment = desc.Colors[index];
            VulkanRenderView view = (VulkanRenderView)attachment.RenderView!;
            Debug.Assert(view != null);
            VulkanRenderView? resolveView = (VulkanRenderView?)attachment.ResolveView;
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
        Owner.Api.vkCmdBeginRendering(Handle, &renderingInfo);

        SetViewport(new Viewport { Width = areaView.Width, Height = areaView.Height });
        SetScissor(new Scissor { Width = areaView.Width, Height = areaView.Height });
        SetDepthStencil(default);
    }

    /// <summary>Ends the current render pass.</summary>
    public override void EndRenderPass()
    {
        Owner.Api.vkCmdEndRendering(Handle);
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
        if (!Owner.AddressCommands)
        {
            Vk.VkBuffer buffer = ((VulkanGpuHeapOwner)arguments.Buffer!).Backing.Buffer;
            Owner.Api.vkCmdDrawIndirect(Handle, buffer, arguments.Offset, drawCount,
                stride == 0 ? (uint)sizeof(Vk.VkDrawIndirectCommand) : stride);
            return;
        }
        Vk.VkDrawIndirect2InfoKHR info = new()
        {
            addressRange = new()
            {
                address = ((VulkanGpuHeapOwner)arguments.Buffer!).Backing.Address + arguments.Offset,
                size = arguments.Size,
                stride = stride == 0 ? (ulong)sizeof(Vk.VkDrawIndirectCommand) : stride,
            },
            addressFlags = AddressFlags,
            drawCount = drawCount,
        };
        Owner.Api.vkCmdDrawIndirect2KHR(Handle, &info);
    }

    /// <summary>Records indexed draws with arguments read from GPU memory.</summary>
    public override void DrawIndexedIndirect(GPURange root, GPURange indices, IndexType type, GPURange arguments, uint drawCount = 1, uint stride = 0)
    {
        if (drawCount == 0) return;
        Debug.Assert(Owner != null);
        BindRoot(root);
        BindIndices(indices, type);
        if (!Owner.AddressCommands)
        {
            Vk.VkBuffer buffer = ((VulkanGpuHeapOwner)arguments.Buffer!).Backing.Buffer;
            Owner.Api.vkCmdDrawIndexedIndirect(Handle, buffer, arguments.Offset, drawCount,
                stride == 0 ? (uint)sizeof(Vk.VkDrawIndexedIndirectCommand) : stride);
            return;
        }
        Vk.VkDrawIndirect2InfoKHR info = new()
        {
            addressRange = new()
            {
                address = ((VulkanGpuHeapOwner)arguments.Buffer!).Backing.Address + arguments.Offset,
                size = arguments.Size,
                stride = stride == 0 ? (ulong)sizeof(Vk.VkDrawIndexedIndirectCommand) : stride,
            },
            addressFlags = AddressFlags,
            drawCount = drawCount,
        };
        Owner.Api.vkCmdDrawIndexedIndirect2KHR(Handle, &info);
    }

    /// <summary>Records a task/mesh-shading draw.</summary>
    public override void DrawMeshlets(GPURange root, Extent3D groupCount)
    {
        Debug.Assert(Owner != null);
        BindRoot(root);
        Owner.Api.vkCmdDrawMeshTasksEXT(Handle, groupCount.X, groupCount.Y, groupCount.Z);
    }

    /// <summary>Records indirect mesh-shading draws; requires <see cref="DeviceCaps.IndirectMeshDraw"/>.</summary>
    public override void DrawMeshletsIndirect(GPURange root, GPURange arguments, uint drawCount = 1, uint stride = 0)
    {
        Debug.Assert(Owner != null);
        Debug.Assert(Owner.Capabilities.IndirectMeshDraw);
        BindRoot(root);
        if (!Owner.AddressCommands)
        {
            Vk.VkBuffer buffer = ((VulkanGpuHeapOwner)arguments.Buffer!).Backing.Buffer;
            Owner.Api.vkCmdDrawMeshTasksIndirectEXT(Handle, buffer, arguments.Offset, drawCount,
                stride == 0 ? (uint)sizeof(Vk.VkDrawMeshTasksIndirectCommandEXT) : stride);
            return;
        }
        Vk.VkDrawIndirect2InfoKHR info = new()
        {
            addressRange = new()
            {
                address = ((VulkanGpuHeapOwner)arguments.Buffer!).Backing.Address + arguments.Offset,
                size = arguments.Size,
                stride = stride == 0 ? (ulong)sizeof(Vk.VkDrawMeshTasksIndirectCommandEXT) : stride,
            },
            addressFlags = AddressFlags,
            drawCount = drawCount,
        };
        Owner.Api.vkCmdDrawMeshTasksIndirect2EXT(Handle, &info);
    }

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
        if (!Owner.AddressCommands)
        {
            Vk.VkBuffer buffer = ((VulkanGpuHeapOwner)arguments.Buffer!).Backing.Buffer;
            Owner.Api.vkCmdDispatchIndirect(Handle, buffer, arguments.Offset);
            return;
        }
        Vk.VkDispatchIndirect2InfoKHR info = new()
        {
            addressRange = new()
            {
                address = ((VulkanGpuHeapOwner)arguments.Buffer!).Backing.Address + arguments.Offset,
                size = arguments.Size,
            },
            addressFlags = AddressFlags,
        };
        Owner.Api.vkCmdDispatchIndirect2KHR(Handle, &info);
    }

    /// <summary>Records a linear GPU-memory copy.</summary>
    public override void CopyMemory(GPURange source, GPURange destination)
    {
        Debug.Assert(Owner != null);
        if (!Owner.AddressCommands)
        {
            Vk.VkBufferCopy2 region = new()
            {
                srcOffset = source.Offset,
                dstOffset = destination.Offset,
                size = source.Size,
            };
            Vk.VkCopyBufferInfo2 info = new()
            {
                srcBuffer = ((VulkanGpuHeapOwner)source.Buffer!).Backing.Buffer,
                dstBuffer = ((VulkanGpuHeapOwner)destination.Buffer!).Backing.Buffer,
                regionCount = 1,
                pRegions = &region,
            };
            Owner.Api.vkCmdCopyBuffer2(Handle, &info);
            return;
        }
        Vk.VkDeviceMemoryCopyKHR memoryRegion = new()
        {
            srcRange = new()
            {
                address = ((VulkanGpuHeapOwner)source.Buffer!).Backing.Address + source.Offset,
                size = source.Size,
            },
            srcFlags = AddressFlags,
            dstRange = new()
            {
                address = ((VulkanGpuHeapOwner)destination.Buffer!).Backing.Address + destination.Offset,
                size = destination.Size,
            },
            dstFlags = AddressFlags,
        };
        Vk.VkCopyDeviceMemoryInfoKHR memoryInfo = new()
        {
            regionCount = 1,
            pRegions = &memoryRegion,
        };
        Owner.Api.vkCmdCopyMemoryKHR(Handle, &memoryInfo);
    }

    /// <summary>Records an upload into a texture region.</summary>
    public override void CopyMemoryToTexture(GPURange source, GPUTexture destination, TextureCopyDesc copy = default)
    {
        VulkanTexture vulkanDestination = (VulkanTexture)destination;
        Debug.Assert(Owner == vulkanDestination.Owner && (vulkanDestination.Swapchain == null || QueueIndex == 0));
        Vk.VkDeviceMemoryImageCopyKHR region = MakeTextureCopyRegion(vulkanDestination, copy, source);
        if (!Owner.AddressCommands)
        {
            Vk.VkBufferImageCopy2 bufferRegion = BufferTextureCopyRegion(in region, source.Offset);
            Vk.VkCopyBufferToImageInfo2 info = new()
            {
                srcBuffer = ((VulkanGpuHeapOwner)source.Buffer!).Backing.Buffer,
                dstImage = vulkanDestination.Image,
                dstImageLayout = Vk.VkImageLayout.General,
                regionCount = 1,
                pRegions = &bufferRegion,
            };
            Owner.Api.vkCmdCopyBufferToImage2(Handle, &info);
            return;
        }
        Vk.VkCopyDeviceMemoryImageInfoKHR deviceMemoryInfo = new()
        {
            image = vulkanDestination.Image,
            regionCount = 1,
            pRegions = &region,
        };
        Owner.Api.vkCmdCopyMemoryToImageKHR(Handle, &deviceMemoryInfo);
    }

    /// <summary>Records a readback from a texture region.</summary>
    public override void CopyTextureToMemory(GPUTexture source, GPURange destination, TextureCopyDesc copy = default)
    {
        VulkanTexture vulkanSource = (VulkanTexture)source;
        Debug.Assert(Owner == vulkanSource.Owner && (vulkanSource.Swapchain == null || QueueIndex == 0));
        Vk.VkDeviceMemoryImageCopyKHR region = MakeTextureCopyRegion(vulkanSource, copy, destination);
        if (!Owner.AddressCommands)
        {
            Vk.VkBufferImageCopy2 bufferRegion = BufferTextureCopyRegion(in region, destination.Offset);
            Vk.VkCopyImageToBufferInfo2 info = new()
            {
                srcImage = vulkanSource.Image,
                srcImageLayout = Vk.VkImageLayout.General,
                dstBuffer = ((VulkanGpuHeapOwner)destination.Buffer!).Backing.Buffer,
                regionCount = 1,
                pRegions = &bufferRegion,
            };
            Owner.Api.vkCmdCopyImageToBuffer2(Handle, &info);
            return;
        }
        Vk.VkCopyDeviceMemoryImageInfoKHR deviceMemoryInfo = new()
        {
            image = vulkanSource.Image,
            regionCount = 1,
            pRegions = &region,
        };
        Owner.Api.vkCmdCopyImageToMemoryKHR(Handle, &deviceMemoryInfo);
    }

    /// <summary>Records a non-overlapping texture copy outside render passes.</summary>
    public override void CopyTexture(GPUTexture source, GPUTexture destination, TextureRegionCopyDesc copy = default)
    {
        VulkanTexture vulkanSource = (VulkanTexture)source;
        VulkanTexture vulkanDestination = (VulkanTexture)destination;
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
        Owner.Api.vkCmdCopyImage2(Handle, &info);
    }

    /// <summary>Inserts an execution and memory dependency between two command scopes.</summary>
    public override void Barrier(Stage before, Access beforeAccess, Stage after, Access afterAccess)
    {
        bool inlineRayQuery = Owner.Capabilities.InlineRayQuery;
        Vk.VkMemoryBarrier2 memoryBarrier = new()
        {
            srcStageMask = ToVkStage(before, inlineRayQuery),
            srcAccessMask = ToVkAccess(beforeAccess, inlineRayQuery),
            dstStageMask = ToVkStage(after, inlineRayQuery),
            dstAccessMask = ToVkAccess(afterAccess, inlineRayQuery),
        };
        Vk.VkDependencyInfo dependency = new()
        {
            memoryBarrierCount = 1,
            pMemoryBarriers = &memoryBarrier,
        };
        Owner.Api.vkCmdPipelineBarrier2(Handle, &dependency);
    }

    /// <summary>Records a timestamp that is written to the first span element once the stage completes.</summary>
    public override void WriteTimestamp(Span<ulong> destination, Stage stage = Stage.AllCommands)
    {
        Debug.Assert(Owner != null);
        if (TimestampPool.IsNull) return;
        Debug.Assert(TimestampCount < Owner.TimestampQueryCount);
        Debug.Assert(!destination.IsEmpty);
        TimestampDestinations![TimestampCount] = (ulong*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(destination));
        Owner.Api.vkCmdWriteTimestamp2(Handle, ToVkStage(stage), TimestampPool, TimestampCount++);
    }

    /// <summary>Initializes a newly placed texture for rendering use.</summary>
    public override void InitializeTexture(GPUTexture texture)
    {
        VulkanTexture vulkanTexture = (VulkanTexture)texture;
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
