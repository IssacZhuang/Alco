// Vulkan 1.0/1.2 render pass, framebuffer, and MSAA resolve fallback for Vulkan Compact when VK_KHR_dynamic_rendering is unavailable.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Vk = Vulkan;

namespace Alco.Graphics.LowLevel;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct VkLegacyAttachmentDescription2
{
    public Vk.VkStructureType sType;
    public void* pNext;
    public uint flags;
    public Vk.VkFormat format;
    public Vk.VkSampleCountFlags samples;
    public Vk.VkAttachmentLoadOp loadOp;
    public Vk.VkAttachmentStoreOp storeOp;
    public Vk.VkAttachmentLoadOp stencilLoadOp;
    public Vk.VkAttachmentStoreOp stencilStoreOp;
    public Vk.VkImageLayout initialLayout;
    public Vk.VkImageLayout finalLayout;

    public VkLegacyAttachmentDescription2() => sType = (Vk.VkStructureType)1000109000;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct VkLegacyAttachmentReference2
{
    public Vk.VkStructureType sType;
    public void* pNext;
    public uint attachment;
    public Vk.VkImageLayout layout;
    public Vk.VkImageAspectFlags aspectMask;

    public VkLegacyAttachmentReference2() => sType = (Vk.VkStructureType)1000109001;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct VkLegacySubpassDescription2
{
    public Vk.VkStructureType sType;
    public void* pNext;
    public uint flags;
    public Vk.VkPipelineBindPoint pipelineBindPoint;
    public uint viewMask;
    public uint inputAttachmentCount;
    public VkLegacyAttachmentReference2* pInputAttachments;
    public uint colorAttachmentCount;
    public VkLegacyAttachmentReference2* pColorAttachments;
    public VkLegacyAttachmentReference2* pResolveAttachments;
    public VkLegacyAttachmentReference2* pDepthStencilAttachment;
    public uint preserveAttachmentCount;
    public uint* pPreserveAttachments;

    public VkLegacySubpassDescription2() => sType = (Vk.VkStructureType)1000109002;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct VkLegacySubpassDependency2
{
    public Vk.VkStructureType sType;
    public void* pNext;
    public uint srcSubpass;
    public uint dstSubpass;
    public uint srcStageMask;
    public uint dstStageMask;
    public uint srcAccessMask;
    public uint dstAccessMask;
    public Vk.VkDependencyFlags dependencyFlags;
    public int viewOffset;

    public VkLegacySubpassDependency2() => sType = (Vk.VkStructureType)1000109003;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct VkLegacyRenderPassCreateInfo2
{
    public Vk.VkStructureType sType;
    public void* pNext;
    public uint flags;
    public uint attachmentCount;
    public VkLegacyAttachmentDescription2* pAttachments;
    public uint subpassCount;
    public VkLegacySubpassDescription2* pSubpasses;
    public uint dependencyCount;
    public VkLegacySubpassDependency2* pDependencies;
    public uint correlatedViewMaskCount;
    public uint* pCorrelatedViewMasks;

    public VkLegacyRenderPassCreateInfo2() => sType = (Vk.VkStructureType)1000109004;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct VkLegacyFramebufferCreateInfo
{
    public Vk.VkStructureType sType;
    public void* pNext;
    public uint flags;
    public Vk.VkRenderPass renderPass;
    public uint attachmentCount;
    public Vk.VkImageView* pAttachments;
    public uint width;
    public uint height;
    public uint layers;

    public VkLegacyFramebufferCreateInfo() => sType = (Vk.VkStructureType)37;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct VkLegacyRenderPassBeginInfo
{
    public Vk.VkStructureType sType;
    public void* pNext;
    public Vk.VkRenderPass renderPass;
    public Vk.VkFramebuffer framebuffer;
    public Vk.VkRect2D renderArea;
    public uint clearValueCount;
    public Vk.VkClearValue* pClearValues;

    public VkLegacyRenderPassBeginInfo() => sType = (Vk.VkStructureType)43;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkLegacyImageResolve
{
    public Vk.VkImageSubresourceLayers srcSubresource;
    public Vk.VkOffset3D srcOffset;
    public Vk.VkImageSubresourceLayers dstSubresource;
    public Vk.VkOffset3D dstOffset;
    public Vk.VkExtent3D extent;
}

internal readonly struct VulkanCompactPendingColorResolve(
    Vk.VkImage srcImage,
    uint srcMipLevel,
    uint srcSlice,
    Vk.VkImage dstImage,
    uint dstMipLevel,
    uint dstSlice,
    uint width,
    uint height)
{
    public readonly Vk.VkImage SrcImage = srcImage;
    public readonly uint SrcMipLevel = srcMipLevel;
    public readonly uint SrcSlice = srcSlice;
    public readonly Vk.VkImage DstImage = dstImage;
    public readonly uint DstMipLevel = dstMipLevel;
    public readonly uint DstSlice = dstSlice;
    public readonly uint Width = width;
    public readonly uint Height = height;
}

internal readonly struct VulkanCompactRenderPassKey(
    byte colorCount,
    byte sampleCount,
    Format depthStencilFormat,
    byte depthLoadOp,
    byte depthStoreOp,
    byte stencilLoadOp,
    byte stencilStoreOp,
    ulong colorFormatsPacked,
    ulong colorLoadStorePacked) : IEquatable<VulkanCompactRenderPassKey>
{
    public readonly byte ColorCount = colorCount;
    public readonly byte SampleCount = sampleCount;
    public readonly Format DepthStencilFormat = depthStencilFormat;
    public readonly byte DepthLoadOp = depthLoadOp;
    public readonly byte DepthStoreOp = depthStoreOp;
    public readonly byte StencilLoadOp = stencilLoadOp;
    public readonly byte StencilStoreOp = stencilStoreOp;
    public readonly ulong ColorFormatsPacked = colorFormatsPacked;
    public readonly ulong ColorLoadStorePacked = colorLoadStorePacked;

    internal static VulkanCompactRenderPassKey ForPipeline(ReadOnlySpan<ColorTargetDesc> colorTargets, Format depthFormat, Format stencilFormat, uint sampleCount)
    {
        ulong formatsPacked = 0;
        ulong loadStorePacked = 0;
        byte loadStoreDefault = (byte)(((byte)LoadOp.Load & 0xF) | (((byte)StoreOp.Store & 0xF) << 4));
        for (int index = 0; index < colorTargets.Length; ++index)
        {
            formatsPacked |= (ulong)(byte)colorTargets[index].Format << (index * 8);
            loadStorePacked |= (ulong)loadStoreDefault << (index * 8);
        }
        Format depthStencilFormat = depthFormat != Format.Undefined ? depthFormat : stencilFormat;
        return new VulkanCompactRenderPassKey(
            (byte)colorTargets.Length,
            (byte)sampleCount,
            depthStencilFormat,
            (byte)LoadOp.Load,
            (byte)StoreOp.Store,
            (byte)LoadOp.Load,
            (byte)StoreOp.Store,
            formatsPacked,
            loadStorePacked);
    }

    public bool Equals(VulkanCompactRenderPassKey other) =>
        ColorCount == other.ColorCount &&
        SampleCount == other.SampleCount &&
        DepthStencilFormat == other.DepthStencilFormat &&
        DepthLoadOp == other.DepthLoadOp &&
        DepthStoreOp == other.DepthStoreOp &&
        StencilLoadOp == other.StencilLoadOp &&
        StencilStoreOp == other.StencilStoreOp &&
        ColorFormatsPacked == other.ColorFormatsPacked &&
        ColorLoadStorePacked == other.ColorLoadStorePacked;

    public override bool Equals(object? obj) => obj is VulkanCompactRenderPassKey other && Equals(other);

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(ColorCount);
        hash.Add(SampleCount);
        hash.Add(DepthStencilFormat);
        hash.Add(DepthLoadOp);
        hash.Add(DepthStoreOp);
        hash.Add(StencilLoadOp);
        hash.Add(StencilStoreOp);
        hash.Add(ColorFormatsPacked);
        hash.Add(ColorLoadStorePacked);
        return hash.ToHashCode();
    }
}

internal sealed unsafe class VulkanCompactRenderPassCache(VulkanCompactDevice owner)
{
    private const uint SubpassExternal = ~0u;
    private const uint StageEarlyFragmentTests = 0x00000100u;
    private const uint StageLateFragmentTests = 0x00000200u;
    private const uint StageColorAttachmentOutput = 0x00000400u;
    private const uint StageAllCommands = 0x00010000u;
    private const uint AccessColorRead = 0x00000080u;
    private const uint AccessColorWrite = 0x00000100u;
    private const uint AccessDepthStencilRead = 0x00000200u;
    private const uint AccessDepthStencilWrite = 0x00000400u;
    private const uint AccessMemoryRead = 0x00008000u;
    private const uint AccessMemoryWrite = 0x00010000u;

    private readonly VulkanCompactDevice _owner = owner;
    private readonly Lock _sync = new();
    private readonly Dictionary<VulkanCompactRenderPassKey, Vk.VkRenderPass> _passes = new();

    internal Vk.VkRenderPass GetOrCreate(in VulkanCompactRenderPassKey key)
    {
        lock (_sync)
        {
            if (_passes.TryGetValue(key, out Vk.VkRenderPass existing))
                return existing;

            int maxAttachments = (int)Backend.MaxColorAttachments + 1;
            VkLegacyAttachmentDescription2* attachments = stackalloc VkLegacyAttachmentDescription2[maxAttachments];
            VkLegacyAttachmentReference2* colorRefs = stackalloc VkLegacyAttachmentReference2[(int)Backend.MaxColorAttachments];
            Vk.VkSampleCountFlags samples = (Vk.VkSampleCountFlags)key.SampleCount;

            for (int index = 0; index < key.ColorCount; ++index)
            {
                Format format = (Format)(byte)(key.ColorFormatsPacked >> (index * 8));
                byte loadStore = (byte)(key.ColorLoadStorePacked >> (index * 8));
                attachments[index] = new VkLegacyAttachmentDescription2
                {
                    format = Backend.ToVk(format),
                    samples = samples,
                    loadOp = (Vk.VkAttachmentLoadOp)(loadStore & 0xF),
                    storeOp = (Vk.VkAttachmentStoreOp)((loadStore >> 4) & 0xF),
                    stencilLoadOp = Vk.VkAttachmentLoadOp.DontCare,
                    stencilStoreOp = Vk.VkAttachmentStoreOp.DontCare,
                    initialLayout = Vk.VkImageLayout.General,
                    finalLayout = Vk.VkImageLayout.General,
                };
                colorRefs[index] = new VkLegacyAttachmentReference2
                {
                    attachment = (uint)index,
                    layout = Vk.VkImageLayout.General,
                    aspectMask = Vk.VkImageAspectFlags.Color,
                };
            }

            uint attachmentCount = key.ColorCount;
            VkLegacyAttachmentReference2 depthRef = default;
            bool hasDepthStencil = key.DepthStencilFormat != Format.Undefined;
            if (hasDepthStencil)
            {
                attachments[attachmentCount] = new VkLegacyAttachmentDescription2
                {
                    format = Backend.ToVk(key.DepthStencilFormat),
                    samples = samples,
                    loadOp = (Vk.VkAttachmentLoadOp)key.DepthLoadOp,
                    storeOp = (Vk.VkAttachmentStoreOp)key.DepthStoreOp,
                    stencilLoadOp = (Vk.VkAttachmentLoadOp)key.StencilLoadOp,
                    stencilStoreOp = (Vk.VkAttachmentStoreOp)key.StencilStoreOp,
                    initialLayout = Vk.VkImageLayout.General,
                    finalLayout = Vk.VkImageLayout.General,
                };
                depthRef = new VkLegacyAttachmentReference2
                {
                    attachment = attachmentCount,
                    layout = Vk.VkImageLayout.General,
                    aspectMask = Backend.ImageAspects(key.DepthStencilFormat),
                };
                ++attachmentCount;
            }

            VkLegacySubpassDescription2 subpass = new()
            {
                pipelineBindPoint = Vk.VkPipelineBindPoint.Graphics,
                colorAttachmentCount = key.ColorCount,
                pColorAttachments = key.ColorCount > 0 ? colorRefs : null,
                pDepthStencilAttachment = hasDepthStencil ? &depthRef : null,
            };

            uint stage = 0;
            uint access = 0;
            if (key.ColorCount > 0)
            {
                stage |= StageColorAttachmentOutput;
                access |= AccessColorRead | AccessColorWrite;
            }
            if (hasDepthStencil)
            {
                stage |= StageEarlyFragmentTests | StageLateFragmentTests;
                access |= AccessDepthStencilRead | AccessDepthStencilWrite;
            }

            VkLegacySubpassDependency2* dependencies = stackalloc VkLegacySubpassDependency2[2];
            uint dependencyCount = 0;
            if (stage != 0)
            {
                dependencies[0] = new VkLegacySubpassDependency2
                {
                    srcSubpass = SubpassExternal,
                    dstSubpass = 0,
                    srcStageMask = stage,
                    dstStageMask = stage,
                    srcAccessMask = AccessMemoryWrite,
                    dstAccessMask = access,
                };
                dependencies[1] = new VkLegacySubpassDependency2
                {
                    srcSubpass = 0,
                    dstSubpass = SubpassExternal,
                    srcStageMask = stage,
                    dstStageMask = StageAllCommands,
                    srcAccessMask = access,
                    dstAccessMask = AccessMemoryRead | AccessMemoryWrite,
                };
                dependencyCount = 2;
            }

            VkLegacyRenderPassCreateInfo2 createInfo = new()
            {
                attachmentCount = attachmentCount,
                pAttachments = attachmentCount > 0 ? attachments : null,
                subpassCount = 1,
                pSubpasses = &subpass,
                dependencyCount = dependencyCount,
                pDependencies = dependencyCount > 0 ? dependencies : null,
            };

            Vk.VkRenderPass renderPass = default;
            Backend.CheckVk(_owner.Dispatch.CreateRenderPass2(_owner.VkDevice, &createInfo, null, &renderPass), "vkCreateRenderPass2");
            _passes[key] = renderPass;
            return renderPass;
        }
    }

    internal void Destroy()
    {
        lock (_sync)
        {
            foreach (Vk.VkRenderPass renderPass in _passes.Values)
            {
                if (!renderPass.IsNull)
                    _owner.Dispatch.DestroyRenderPass(_owner.VkDevice, renderPass, null);
            }
            _passes.Clear();
        }
    }
}

internal static unsafe partial class VulkanCompactBackend
{
    private const Vk.VkPipelineStageFlags2 AllTransferStage = (Vk.VkPipelineStageFlags2)0x1000UL;

    internal static void BeginLegacyRenderPass(VulkanCompactCommandBuffer commands, GPURenderingDesc desc, RenderingFlags flags, VulkanCompactRenderView areaView)
    {
        VulkanCompactDevice device = commands.Owner;
        int maxAttachments = (int)Backend.MaxColorAttachments + 1;
        Vk.VkImageView* attachmentViews = stackalloc Vk.VkImageView[maxAttachments];
        Vk.VkClearValue* clearValues = stackalloc Vk.VkClearValue[maxAttachments];

        commands.PendingResolveCount = 0;
        bool resuming = (flags & RenderingFlags.Resuming) != 0;
        bool suspending = (flags & RenderingFlags.Suspending) != 0;

        byte colorCount = (byte)desc.Colors.Length;
        ulong colorFormatsPacked = 0;
        ulong colorLoadStorePacked = 0;
        for (int index = 0; index < colorCount; ++index)
        {
            GPUColorAttachment attachment = desc.Colors[index];
            VulkanCompactRenderView view = (VulkanCompactRenderView)attachment.RenderView!;
            VulkanCompactRenderView? resolveView = (VulkanCompactRenderView?)attachment.ResolveView;
            LoadOp loadOp = resuming ? LoadOp.Load : attachment.Load;
            StoreOp storeOp = (suspending || resolveView != null) ? StoreOp.Store : attachment.Store;

            colorFormatsPacked |= (ulong)(byte)view.Format << (index * 8);
            byte loadStoreByte = (byte)(((byte)loadOp & 0xF) | (((byte)storeOp & 0xF) << 4));
            colorLoadStorePacked |= (ulong)loadStoreByte << (index * 8);

            attachmentViews[index] = view.View;
            Vk.VkClearColorValue clear = new();
            clear.float32[0] = attachment.Clear.X;
            clear.float32[1] = attachment.Clear.Y;
            clear.float32[2] = attachment.Clear.Z;
            clear.float32[3] = attachment.Clear.W;
            clearValues[index] = new Vk.VkClearValue { color = clear };

            if (resolveView != null)
            {
                commands.PendingResolves ??= new VulkanCompactPendingColorResolve[(int)Backend.MaxColorAttachments];
                commands.PendingResolves[commands.PendingResolveCount++] = new VulkanCompactPendingColorResolve(
                    view.Source.Image,
                    view.MipLevel,
                    view.Slice,
                    resolveView.Source.Image,
                    resolveView.MipLevel,
                    resolveView.Slice,
                    areaView.Width,
                    areaView.Height);
            }
        }

        VulkanCompactRenderView? depthView = (VulkanCompactRenderView?)desc.Depth.RenderView;
        VulkanCompactRenderView? stencilView = (VulkanCompactRenderView?)desc.Stencil.RenderView;
        VulkanCompactRenderView? depthStencilView = depthView ?? stencilView;
        Debug.Assert(depthView == null || stencilView == null || depthView.Source == stencilView.Source);

        uint attachmentCount = colorCount;
        Format depthStencilFormat = Format.Undefined;
        LoadOp depthLoadOp = LoadOp.Load;
        StoreOp depthStoreOp = StoreOp.Store;
        LoadOp stencilLoadOp = LoadOp.Load;
        StoreOp stencilStoreOp = StoreOp.Store;
        if (depthStencilView != null)
        {
            depthStencilFormat = depthStencilView.Format;
            depthLoadOp = depthView != null ? (resuming ? LoadOp.Load : desc.Depth.Load) : LoadOp.Load;
            depthStoreOp = depthView != null ? (suspending ? StoreOp.Store : desc.Depth.Store) : StoreOp.Store;
            stencilLoadOp = stencilView != null ? (resuming ? LoadOp.Load : desc.Stencil.Load) : LoadOp.Load;
            stencilStoreOp = stencilView != null ? (suspending ? StoreOp.Store : desc.Stencil.Store) : StoreOp.Store;
            attachmentViews[attachmentCount] = depthStencilView.View;
            clearValues[attachmentCount] = new Vk.VkClearValue
            {
                depthStencil = new Vk.VkClearDepthStencilValue(desc.Depth.Clear, desc.Stencil.Clear),
            };
            ++attachmentCount;
        }

        VulkanCompactRenderPassKey key = new(
            colorCount,
            (byte)areaView.SampleCount,
            depthStencilFormat,
            (byte)depthLoadOp,
            (byte)depthStoreOp,
            (byte)stencilLoadOp,
            (byte)stencilStoreOp,
            colorFormatsPacked,
            colorLoadStorePacked);
        Vk.VkRenderPass renderPass = device.RenderPassCache!.GetOrCreate(in key);

        VkLegacyFramebufferCreateInfo fbInfo = new()
        {
            renderPass = renderPass,
            attachmentCount = attachmentCount,
            pAttachments = attachmentCount > 0 ? attachmentViews : null,
            width = areaView.Width,
            height = areaView.Height,
            layers = 1,
        };
        Vk.VkFramebuffer framebuffer = default;
        Backend.CheckVk(device.Dispatch.CreateFramebuffer(device.VkDevice, &fbInfo, null, &framebuffer), "vkCreateFramebuffer");
        commands.TransientFramebuffers ??= [];
        commands.TransientFramebuffers.Add(framebuffer);

        VkLegacyRenderPassBeginInfo beginInfo = new()
        {
            renderPass = renderPass,
            framebuffer = framebuffer,
            renderArea = new Vk.VkRect2D(0, 0, areaView.Width, areaView.Height),
            clearValueCount = attachmentCount,
            pClearValues = attachmentCount > 0 ? clearValues : null,
        };
        device.Dispatch.CmdBeginRenderPass(commands.Handle, &beginInfo, 0);
    }

    internal static void EndLegacyRenderPass(VulkanCompactCommandBuffer commands)
    {
        VulkanCompactDevice device = commands.Owner;
        device.Dispatch.CmdEndRenderPass(commands.Handle);
        if (commands.PendingResolveCount == 0)
            return;

        Vk.VkMemoryBarrier2 preResolve = new()
        {
            srcStageMask = Vk.VkPipelineStageFlags2.ColorAttachmentOutput,
            srcAccessMask = Vk.VkAccessFlags2.ColorAttachmentWrite,
            dstStageMask = AllTransferStage,
            dstAccessMask = Vk.VkAccessFlags2.TransferRead,
        };
        Vk.VkDependencyInfo preDependency = new() { memoryBarrierCount = 1, pMemoryBarriers = &preResolve };
        device.Dispatch.CmdPipelineBarrier2(commands.Handle, &preDependency);

        for (int index = 0; index < commands.PendingResolveCount; ++index)
        {
            VulkanCompactPendingColorResolve resolve = commands.PendingResolves![index];
            VkLegacyImageResolve region = new()
            {
                srcSubresource = new Vk.VkImageSubresourceLayers
                {
                    aspectMask = Vk.VkImageAspectFlags.Color,
                    mipLevel = resolve.SrcMipLevel,
                    baseArrayLayer = resolve.SrcSlice,
                    layerCount = 1,
                },
                dstSubresource = new Vk.VkImageSubresourceLayers
                {
                    aspectMask = Vk.VkImageAspectFlags.Color,
                    mipLevel = resolve.DstMipLevel,
                    baseArrayLayer = resolve.DstSlice,
                    layerCount = 1,
                },
                extent = new Vk.VkExtent3D(resolve.Width, resolve.Height, 1),
            };
            device.Dispatch.CmdResolveImage(
                commands.Handle,
                resolve.SrcImage,
                Vk.VkImageLayout.General,
                resolve.DstImage,
                Vk.VkImageLayout.General,
                1,
                &region);
        }

        Vk.VkMemoryBarrier2 postResolve = new()
        {
            srcStageMask = AllTransferStage,
            srcAccessMask = Vk.VkAccessFlags2.TransferWrite,
            dstStageMask = Vk.VkPipelineStageFlags2.ColorAttachmentOutput,
            dstAccessMask = Vk.VkAccessFlags2.ColorAttachmentWrite,
        };
        Vk.VkDependencyInfo postDependency = new() { memoryBarrierCount = 1, pMemoryBarriers = &postResolve };
        device.Dispatch.CmdPipelineBarrier2(commands.Handle, &postDependency);
        commands.PendingResolveCount = 0;
    }
}
