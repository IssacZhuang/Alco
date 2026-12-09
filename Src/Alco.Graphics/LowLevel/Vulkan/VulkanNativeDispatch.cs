// Startup selection of native core and extension entry points shared by the Vulkan profiles.

using System.Runtime.CompilerServices;
using Vk = Vulkan;

using Alco.Graphics;

namespace Alco.Graphics.LowLevel;

internal unsafe struct VulkanNativeDispatch
{
    internal readonly delegate* unmanaged<Vk.VkQueue, uint, Vk.VkSubmitInfo2*, Vk.VkFence, Vk.VkResult> QueueSubmit2;
    internal Vk.PFN_vkVoidFunction CmdPipelineBarrier2Pointer;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkPipelineStageFlags2, Vk.VkQueryPool, uint, void> CmdWriteTimestamp2;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkRenderingInfo*, void> CmdBeginRendering;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, void> CmdEndRendering;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, uint, Vk.VkViewport*, void> CmdSetViewportWithCount;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, uint, Vk.VkRect2D*, void> CmdSetScissorWithCount;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkBool32, void> CmdSetDepthTestEnable;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkBool32, void> CmdSetDepthWriteEnable;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkCompareOp, void> CmdSetDepthCompareOp;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkBool32, void> CmdSetStencilTestEnable;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkStencilFaceFlags, Vk.VkStencilOp, Vk.VkStencilOp, Vk.VkStencilOp, Vk.VkCompareOp, void>
        CmdSetStencilOp;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkCopyBufferInfo2*, void> CmdCopyBuffer2;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkCopyBufferToImageInfo2*, void> CmdCopyBufferToImage2;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkCopyImageToBufferInfo2*, void> CmdCopyImageToBuffer2;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkCopyImageInfo2*, void> CmdCopyImage2;
    internal readonly delegate* unmanaged<Vk.VkDevice, Vk.VkDeviceBufferMemoryRequirements*, Vk.VkMemoryRequirements2*, void>
        GetDeviceBufferMemoryRequirements;
    internal readonly delegate* unmanaged<Vk.VkDevice, Vk.VkDeviceImageMemoryRequirements*, Vk.VkMemoryRequirements2*, void> GetDeviceImageMemoryRequirements;
    internal readonly delegate* unmanaged<Vk.VkDevice, Vk.VkImage, Vk.VkMemoryRequirements*, void> GetImageMemoryRequirements;
    internal readonly delegate* unmanaged<Vk.VkDevice, VkLegacyRenderPassCreateInfo2*, Vk.VkAllocationCallbacks*, Vk.VkRenderPass*, Vk.VkResult> CreateRenderPass2;
    internal readonly delegate* unmanaged<Vk.VkDevice, Vk.VkRenderPass, Vk.VkAllocationCallbacks*, void> DestroyRenderPass;
    internal readonly delegate* unmanaged<Vk.VkDevice, VkLegacyFramebufferCreateInfo*, Vk.VkAllocationCallbacks*, Vk.VkFramebuffer*, Vk.VkResult> CreateFramebuffer;
    internal readonly delegate* unmanaged<Vk.VkDevice, Vk.VkFramebuffer, Vk.VkAllocationCallbacks*, void> DestroyFramebuffer;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, VkLegacyRenderPassBeginInfo*, uint, void> CmdBeginRenderPass;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, void> CmdEndRenderPass;
    internal readonly delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkImage, Vk.VkImageLayout, Vk.VkImage, Vk.VkImageLayout, uint, VkLegacyImageResolve*, void>
        CmdResolveImage;
    internal readonly delegate* unmanaged<Vk.VkQueue, Vk.VkResult> QueueWaitIdle;

    internal VulkanNativeDispatch(
        Vk.VkInstanceApi instanceApi,
        Vk.VkDevice vkDevice,
        Vk.VkDeviceApi api,
        bool compact,
        bool hasDynamicRendering,
        bool hasMaintenance4,
        bool needQueueWaitIdle)
    {
        QueueSubmit2 = (delegate* unmanaged<Vk.VkQueue, uint, Vk.VkSubmitInfo2*, Vk.VkFence, Vk.VkResult>)
            (compact ? api.vkQueueSubmit2KHR_ptr : api.vkQueueSubmit2_ptr).Value;
        CmdPipelineBarrier2Pointer = compact ? api.vkCmdPipelineBarrier2KHR_ptr : api.vkCmdPipelineBarrier2_ptr;
        CmdWriteTimestamp2 = (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkPipelineStageFlags2, Vk.VkQueryPool, uint, void>)
            (compact ? api.vkCmdWriteTimestamp2KHR_ptr : api.vkCmdWriteTimestamp2_ptr).Value;
        CmdBeginRendering = hasDynamicRendering
            ? (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkRenderingInfo*, void>)(compact ? api.vkCmdBeginRenderingKHR_ptr : api.vkCmdBeginRendering_ptr).Value
            : null;
        CmdEndRendering = hasDynamicRendering
            ? (delegate* unmanaged<Vk.VkCommandBuffer, void>)(compact ? api.vkCmdEndRenderingKHR_ptr : api.vkCmdEndRendering_ptr).Value
            : null;
        CmdSetViewportWithCount = (delegate* unmanaged<Vk.VkCommandBuffer, uint, Vk.VkViewport*, void>)
            (compact ? api.vkCmdSetViewportWithCountEXT_ptr : api.vkCmdSetViewportWithCount_ptr).Value;
        CmdSetScissorWithCount = (delegate* unmanaged<Vk.VkCommandBuffer, uint, Vk.VkRect2D*, void>)
            (compact ? api.vkCmdSetScissorWithCountEXT_ptr : api.vkCmdSetScissorWithCount_ptr).Value;
        CmdSetDepthTestEnable = (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkBool32, void>)
            (compact ? api.vkCmdSetDepthTestEnableEXT_ptr : api.vkCmdSetDepthTestEnable_ptr).Value;
        CmdSetDepthWriteEnable = (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkBool32, void>)
            (compact ? api.vkCmdSetDepthWriteEnableEXT_ptr : api.vkCmdSetDepthWriteEnable_ptr).Value;
        CmdSetDepthCompareOp = (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkCompareOp, void>)
            (compact ? api.vkCmdSetDepthCompareOpEXT_ptr : api.vkCmdSetDepthCompareOp_ptr).Value;
        CmdSetStencilTestEnable = (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkBool32, void>)
            (compact ? api.vkCmdSetStencilTestEnableEXT_ptr : api.vkCmdSetStencilTestEnable_ptr).Value;
        CmdSetStencilOp =
            (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkStencilFaceFlags, Vk.VkStencilOp, Vk.VkStencilOp, Vk.VkStencilOp, Vk.VkCompareOp, void>)
            (compact ? api.vkCmdSetStencilOpEXT_ptr : api.vkCmdSetStencilOp_ptr).Value;
        CmdCopyBuffer2 = (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkCopyBufferInfo2*, void>)
            (compact ? api.vkCmdCopyBuffer2KHR_ptr : api.vkCmdCopyBuffer2_ptr).Value;
        CmdCopyBufferToImage2 = (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkCopyBufferToImageInfo2*, void>)
            (compact ? api.vkCmdCopyBufferToImage2KHR_ptr : api.vkCmdCopyBufferToImage2_ptr).Value;
        CmdCopyImageToBuffer2 = (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkCopyImageToBufferInfo2*, void>)
            (compact ? api.vkCmdCopyImageToBuffer2KHR_ptr : api.vkCmdCopyImageToBuffer2_ptr).Value;
        CmdCopyImage2 = (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkCopyImageInfo2*, void>)
            (compact ? api.vkCmdCopyImage2KHR_ptr : api.vkCmdCopyImage2_ptr).Value;
        GetDeviceBufferMemoryRequirements = hasMaintenance4
            ? (delegate* unmanaged<Vk.VkDevice, Vk.VkDeviceBufferMemoryRequirements*, Vk.VkMemoryRequirements2*, void>)
                (compact ? api.vkGetDeviceBufferMemoryRequirementsKHR_ptr : api.vkGetDeviceBufferMemoryRequirements_ptr).Value
            : null;
        GetDeviceImageMemoryRequirements = hasMaintenance4
            ? (delegate* unmanaged<Vk.VkDevice, Vk.VkDeviceImageMemoryRequirements*, Vk.VkMemoryRequirements2*, void>)
                (compact ? api.vkGetDeviceImageMemoryRequirementsKHR_ptr : api.vkGetDeviceImageMemoryRequirements_ptr).Value
            : null;

        GetImageMemoryRequirements = !hasMaintenance4
            ? (delegate* unmanaged<Vk.VkDevice, Vk.VkImage, Vk.VkMemoryRequirements*, void>)
                instanceApi.vkGetDeviceProcAddr(vkDevice.Handle, "vkGetImageMemoryRequirements"u8).Value
            : null;

        if (!hasDynamicRendering)
        {
            nint createRenderPass2 = (nint)instanceApi.vkGetDeviceProcAddr(vkDevice.Handle, "vkCreateRenderPass2"u8).Value;
            if (createRenderPass2 == 0)
                createRenderPass2 = (nint)instanceApi.vkGetDeviceProcAddr(vkDevice.Handle, "vkCreateRenderPass2KHR"u8).Value;
            CreateRenderPass2 = (delegate* unmanaged<Vk.VkDevice, VkLegacyRenderPassCreateInfo2*, Vk.VkAllocationCallbacks*, Vk.VkRenderPass*, Vk.VkResult>)createRenderPass2;
            DestroyRenderPass = (delegate* unmanaged<Vk.VkDevice, Vk.VkRenderPass, Vk.VkAllocationCallbacks*, void>)
                instanceApi.vkGetDeviceProcAddr(vkDevice.Handle, "vkDestroyRenderPass"u8).Value;
            CreateFramebuffer = (delegate* unmanaged<Vk.VkDevice, VkLegacyFramebufferCreateInfo*, Vk.VkAllocationCallbacks*, Vk.VkFramebuffer*, Vk.VkResult>)
                instanceApi.vkGetDeviceProcAddr(vkDevice.Handle, "vkCreateFramebuffer"u8).Value;
            DestroyFramebuffer = (delegate* unmanaged<Vk.VkDevice, Vk.VkFramebuffer, Vk.VkAllocationCallbacks*, void>)
                instanceApi.vkGetDeviceProcAddr(vkDevice.Handle, "vkDestroyFramebuffer"u8).Value;
            CmdBeginRenderPass = (delegate* unmanaged<Vk.VkCommandBuffer, VkLegacyRenderPassBeginInfo*, uint, void>)
                instanceApi.vkGetDeviceProcAddr(vkDevice.Handle, "vkCmdBeginRenderPass"u8).Value;
            CmdEndRenderPass = (delegate* unmanaged<Vk.VkCommandBuffer, void>)
                instanceApi.vkGetDeviceProcAddr(vkDevice.Handle, "vkCmdEndRenderPass"u8).Value;
            CmdResolveImage = (delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkImage, Vk.VkImageLayout, Vk.VkImage, Vk.VkImageLayout, uint, VkLegacyImageResolve*, void>)
                instanceApi.vkGetDeviceProcAddr(vkDevice.Handle, "vkCmdResolveImage"u8).Value;
        }
        else
        {
            CreateRenderPass2 = null;
            DestroyRenderPass = null;
            CreateFramebuffer = null;
            DestroyFramebuffer = null;
            CmdBeginRenderPass = null;
            CmdEndRenderPass = null;
            CmdResolveImage = null;
        }

        QueueWaitIdle = needQueueWaitIdle
            ? (delegate* unmanaged<Vk.VkQueue, Vk.VkResult>)instanceApi.vkGetDeviceProcAddr(vkDevice.Handle, "vkQueueWaitIdle"u8).Value
            : null;

        bool missingShared = QueueSubmit2 == null || CmdPipelineBarrier2Pointer == default || CmdWriteTimestamp2 == null ||
            CmdSetViewportWithCount == null || CmdSetScissorWithCount == null ||
            CmdSetDepthTestEnable == null || CmdSetDepthWriteEnable == null || CmdSetDepthCompareOp == null ||
            CmdSetStencilTestEnable == null || CmdSetStencilOp == null || CmdCopyBuffer2 == null || CmdCopyBufferToImage2 == null ||
            CmdCopyImageToBuffer2 == null || CmdCopyImage2 == null;
        bool missingDynamicRendering = hasDynamicRendering
            ? (CmdBeginRendering == null || CmdEndRendering == null)
            : (CreateRenderPass2 == null || DestroyRenderPass == null || CreateFramebuffer == null ||
               DestroyFramebuffer == null || CmdBeginRenderPass == null || CmdEndRenderPass == null || CmdResolveImage == null);
        bool missingMaintenance4 = hasMaintenance4
            ? (GetDeviceBufferMemoryRequirements == null || GetDeviceImageMemoryRequirements == null)
            : (api.vkGetBufferMemoryRequirements_ptr == default || GetImageMemoryRequirements == null);
        bool missingQueueWait = needQueueWaitIdle && QueueWaitIdle == null;

        if (missingShared || missingDynamicRendering || missingMaintenance4 || missingQueueWait)
        {
            throw compact
                ? VulkanBackend.CreationFailure(Error.Unsupported, "The driver did not provide the required Vulkan Compact KHR/EXT command entry points.")
                : VulkanBackend.CreationFailure(Error.DriverError, "The graphics driver did not provide the required core Vulkan command entry points.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly void CmdPipelineBarrier2(Vk.VkCommandBuffer commandBuffer, Vk.VkDependencyInfo* dependencyInfo)
        => ((delegate* unmanaged<Vk.VkCommandBuffer, Vk.VkDependencyInfo*, void>)CmdPipelineBarrier2Pointer.Value)(commandBuffer, dependencyInfo);
}
