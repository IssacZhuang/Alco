// Vulkan 1.4 textures, render views, native descriptor heaps, pipeline teardown, and command pools.

using System.Diagnostics;
using Vk = Vulkan;
using static global::Alco.Graphics.LowLevel.VulkanBackend;

namespace Alco.Graphics.LowLevel;

internal static unsafe partial class VulkanBackend
{
    internal struct PreparedTexture
    {
        public Vk.VkFormat[] ViewFormats;
        public Vk.VkImageFormatListCreateInfo FormatList;
        public Vk.VkImageCreateInfo ImageInfo;
    }

    internal static void PrepareTexture(VulkanDevice device, in TextureDesc desc, ref PreparedTexture output)
    {
        output = default;
        output.ViewFormats = new Vk.VkFormat[Backend.FormatCount];
        output.FormatList = new Vk.VkImageFormatListCreateInfo();
        output.ImageInfo = new Vk.VkImageCreateInfo();

        Vk.VkImageUsageFlags usage = 0;
        if (Backend.HasFlag(desc.Usage, TextureUsage.Sampled)) usage |= Vk.VkImageUsageFlags.Sampled;
        if (Backend.HasFlag(desc.Usage, TextureUsage.Storage)) usage |= Vk.VkImageUsageFlags.Storage;
        if (Backend.HasFlag(desc.Usage, TextureUsage.ColorAttachment)) usage |= Vk.VkImageUsageFlags.ColorAttachment;
        if (Backend.HasFlag(desc.Usage, TextureUsage.DepthStencilAttachment)) usage |= Vk.VkImageUsageFlags.DepthStencilAttachment;
        if (Backend.HasFlag(desc.Usage, TextureUsage.TransferSource)) usage |= Vk.VkImageUsageFlags.TransferSrc;
        if (Backend.HasFlag(desc.Usage, TextureUsage.TransferDestination)) usage |= Vk.VkImageUsageFlags.TransferDst;

        Vk.VkImageType imageType = Backend.ToVk(desc.Type);
        Vk.VkFormat format = Backend.ToVk(desc.Format);
        Vk.VkFormatFeatureFlags2 sampledFeatures = RequiredFormatFeatures(TextureUsage.Sampled);
        Vk.VkFormatFeatureFlags2 storageFeatures = RequiredFormatFeatures(TextureUsage.Storage);
        uint viewFormatCount = 1;
        output.ViewFormats[0] = format;
        for (uint value = 0; desc.MutableFormat && value < Backend.FormatCount; ++value)
        {
            Format viewFormat = (Format)value;
            if (viewFormat == desc.Format || !Backend.CompatibleViewFormats(desc.Format, viewFormat))
                continue;
            Vk.VkFormatFeatureFlags2 viewFeatures = device.FormatFeatures[(int)value];
            bool sampled = Backend.HasFlag(desc.Usage, TextureUsage.Sampled) && (viewFeatures & sampledFeatures) == sampledFeatures;
            bool storage = Backend.HasFlag(desc.Usage, TextureUsage.Storage) && (viewFeatures & storageFeatures) == storageFeatures;
            if (!sampled && !storage)
                continue;
            Debug.Assert(viewFormatCount < Backend.FormatCount);
            output.ViewFormats[viewFormatCount++] = Backend.ToVk(viewFormat);
        }

        Vk.VkImageCreateFlags imageFlags = 0;
        if (desc.Type == TextureType.Cube || desc.Type == TextureType.CubeArray) imageFlags |= Vk.VkImageCreateFlags.CubeCompatible;
        if (viewFormatCount > 1) imageFlags |= Vk.VkImageCreateFlags.MutableFormat;

        output.FormatList.viewFormatCount = viewFormatCount;
        output.ImageInfo = new Vk.VkImageCreateInfo
        {
            flags = imageFlags,
            imageType = imageType,
            format = format,
            extent = new Vk.VkExtent3D(desc.Extent.X, desc.Extent.Y, desc.Extent.Z),
            mipLevels = desc.MipLevels,
            arrayLayers = desc.LayerCount,
            samples = (Vk.VkSampleCountFlags)desc.SampleCount,
            tiling = Vk.VkImageTiling.Optimal,
            usage = usage,
            sharingMode = device.QueueFamilyCount > 1 ? Vk.VkSharingMode.Concurrent : Vk.VkSharingMode.Exclusive,
            queueFamilyIndexCount = device.QueueFamilyCount,
            initialLayout = Vk.VkImageLayout.Undefined,
        };
    }
}

internal sealed unsafe partial class VulkanDevice
{
    /// <summary>Size and placement alignment a texture occupies in a texture heap.</summary>
    public override SizeAlign GetTextureSizeAlign(TextureDesc desc)
    {
        if (!Backend.SupportsTextureSamples(in desc)) return default;
        PreparedTexture texture = new();
        PrepareTexture(this, in desc, ref texture);
        fixed (uint* queueFamilies = QueueFamilies)
        fixed (Vk.VkFormat* viewFormats = texture.ViewFormats)
        {
            texture.FormatList.pViewFormats = viewFormats;
            texture.ImageInfo.pQueueFamilyIndices = queueFamilies;
            texture.ImageInfo.pNext = texture.FormatList.viewFormatCount > 1 ? &texture.FormatList : null;
            if (!SupportsImageCreateInfo(this, in texture.ImageInfo, out _))
            {
                Gpu.ErrorCallback?.Invoke("The GPU cannot create the requested texture format, usage, extent, or sample count.", false);
                return default;
            }
            Vk.VkMemoryRequirements requirements = ImageMemoryRequirements(this, &texture.ImageInfo);
            return new SizeAlign { Size = requirements.size, Align = requirements.alignment };
        }
    }

    /// <summary>Allocates a dedicated texture-placement heap.</summary>
    public override GPUTextureHeap CreateTextureHeap(ulong byteCount)
    {
        VulkanTextureHeapOwner owner = new() { Device = this };
        Vk.VkMemoryAllocateInfo allocateInfo = new()
        {
            allocationSize = byteCount,
            memoryTypeIndex = TextureMemoryType,
        };
        Backend.CheckVk(Api.vkAllocateMemory(&allocateInfo, null, out owner.Memory), "vkAllocateMemory (texture heap)", byteCount);
        return new GPUTextureHeap
        {
            Size = byteCount,
            Owner = owner,
        };
    }

    /// <summary>Places a texture in a heap.</summary>
    public override GPUTexture CreateTexture(TextureDesc desc, GPUTextureHeap heap, ulong offset)
    {
        VulkanTextureHeapOwner? owner = (VulkanTextureHeapOwner?)heap.Owner;
        Debug.Assert(owner != null && owner.Device == this);
        Backend.RequireTextureSamples(in desc);
        PreparedTexture texture = new();
        PrepareTexture(this, in desc, ref texture);

        VulkanTexture result = new()
        {
            Owner = this,
            Width = desc.Extent.X,
            Height = desc.Extent.Y,
            Depth = desc.Extent.Z,
            LayerCount = desc.LayerCount,
            SampleCount = desc.SampleCount,
            Type = desc.Type,
            Format = desc.Format,
            Usage = desc.Usage,
        };
        fixed (uint* queueFamilies = QueueFamilies)
        fixed (Vk.VkFormat* viewFormatPointer = texture.ViewFormats)
        {
            texture.FormatList.pViewFormats = viewFormatPointer;
            texture.ImageInfo.pQueueFamilyIndices = queueFamilies;
            texture.ImageInfo.pNext = texture.FormatList.viewFormatCount > 1 ? &texture.FormatList : null;
            if (desc.SampleCount > 1 && !SupportsImageCreateInfo(this, in texture.ImageInfo, out _))
                throw new GPUException(Error.Unsupported, "Vulkan cannot create the requested multisampled texture.");
            Backend.CheckVk(Api.vkCreateImage(&texture.ImageInfo, null, out Vk.VkImage image), "vkCreateImage");
            bool bound = false;
            try
            {
                Backend.CheckVk(Api.vkBindImageMemory(image, owner.Memory, offset), "vkBindImageMemory");
                result.Image = image;
                bound = true;
            }
            finally
            {
                if (!bound) Api.vkDestroyImage(image, null);
            }
        }
        return result;
    }

    /// <summary>Creates a command pool for the given queue.</summary>
    public override GPUCommandPool CreateCommandPool(uint queueIndex)
    {
        Debug.Assert(queueIndex < QueueCount, "createCommandPool requires an available queue index");
        VulkanCommandPool pool = new() { Owner = this, QueueIndex = queueIndex, Timestamps = Queues![queueIndex].Timestamps };
        Vk.VkCommandPoolCreateInfo poolInfo = new()
        {
            flags = Vk.VkCommandPoolCreateFlags.Transient,
            queueFamilyIndex = Queues[queueIndex].FamilyIndex,
        };
        Backend.CheckVk(Api.vkCreateCommandPool(&poolInfo, null, out pool.Handle), "vkCreateCommandPool");
        return pool;
    }
}

internal sealed unsafe partial class VulkanTextureHeapOwner
{
    internal override void Destroy()
    {
        Device.Api.vkFreeMemory(Memory, null);
    }
}

internal sealed unsafe partial class VulkanTexture
{
    /// <summary>Releases the texture after every view and GPU use have finished.</summary>
    public override void Destroy()
    {
        Debug.Assert(Swapchain == null, "swapchain textures are borrowed");
        Owner.Api.vkDestroyImage(Image, null);
    }

    /// <summary>Creates a render-target view.</summary>
    public override GPURenderView CreateRenderView(RenderViewDesc desc)
    {
        Debug.Assert(Owner != null);
        uint width = Math.Max(Width >> (int)desc.MipLevel, 1u);
        uint height = Math.Max(Height >> (int)desc.MipLevel, 1u);
        VulkanRenderView result = new()
        {
            Owner = Owner,
            Source = this,
            Width = width,
            Height = height,
            MipLevel = desc.MipLevel,
            Slice = desc.Slice,
        };
        Vk.VkImageViewCreateInfo viewInfo = new()
        {
            image = Image,
            viewType = Vk.VkImageViewType.Image2D,
            format = Backend.ToVk(Format),
            subresourceRange = new Vk.VkImageSubresourceRange(Backend.ImageAspects(Format), desc.MipLevel, 1, desc.Slice, 1),
        };
        Backend.CheckVk(Owner.Api.vkCreateImageView(&viewInfo, null, out result.View), "vkCreateImageView");
        return result;
    }
}

internal sealed unsafe partial class VulkanRenderView
{
    /// <summary>The pixel format of the underlying attachment texture.</summary>
    public override Format Format => Source.Format;

    /// <summary>The sample count of the underlying attachment texture.</summary>
    public override uint SampleCount => Source.SampleCount == 0 ? 1u : Source.SampleCount;

    /// <summary>Releases the view after no recorded or executing render pass uses it.</summary>
    public override void Destroy()
    {
        Debug.Assert(!SwapchainView, "swapchain render views are owned by their swapchain");
        Owner.Api.vkDestroyImageView(View, null);
    }
}

internal sealed unsafe partial class VulkanTextureDescriptorHeap : IStreamingTextureHeap
{
    void IStreamingTextureHeap.SetPlaceholder(uint index, uint placeholderIndex)
    {
        // Keep the real descriptor in the CPU shadow until the final upload.
        int stride = (int)Owner.HeapProperties.imageDescriptorSize;
        Descriptors.AsSpan((int)placeholderIndex * stride, stride)
            .CopyTo(new Span<byte>(Storage.Range.Cpu + (int)index * stride, stride));
    }

    void IStreamingTextureHeap.Publish(UploadQueue uploads, uint index)
    {
        int stride = (int)Owner.HeapProperties.imageDescriptorSize;
        int offset = (int)index * stride;
        uploads.UploadBuffer(Storage.Range.GPURange.Slice((ulong)offset, (ulong)stride), Descriptors.AsSpan(offset, stride));
    }

    /// <summary>Releases the heap.</summary>
    public override void Destroy()
    {
        Storage.Destroy();
        Descriptors = null;
    }

    /// <summary>Binds a texture view into one heap slot.</summary>
    public override void WriteTextureDescriptor(uint index, GPUTexture texture, TextureDescriptorType type, TextureDescriptorDesc desc)
    {
        VulkanTexture vulkanTexture = (VulkanTexture)texture;
        Debug.Assert(vulkanTexture != null && index < Capacity && Owner == vulkanTexture.Owner && vulkanTexture.Swapchain == null);
        VulkanDevice device = Owner;

        fixed (byte* descriptors = Descriptors)
        {
            Vk.VkImageViewUsageCreateInfo viewUsage;
            Vk.VkImageViewCreateInfo viewInfo = Backend.BuildVkTextureDescriptorView(
                vulkanTexture.Image, vulkanTexture.Type, vulkanTexture.Format, type, desc, &viewUsage);
            Vk.VkImageDescriptorInfoEXT imageDescriptor = new()
            {
                pView = &viewInfo,
                layout = Vk.VkImageLayout.General,
            };
            Vk.VkResourceDescriptorInfoEXT descriptorInfo = new()
            {
                type = type == TextureDescriptorType.Sampled
                    ? Vk.VkDescriptorType.SampledImage
                    : Vk.VkDescriptorType.StorageImage,
                data = new() { pImage = &imageDescriptor },
            };
            Vk.VkHostAddressRangeEXT destination = new()
            {
                address = descriptors + (ulong)index * device.HeapProperties.imageDescriptorSize,
                size = (nuint)device.HeapProperties.imageDescriptorSize,
            };
            Backend.AssertVk(device.Api.vkWriteResourceDescriptorsEXT(1, &descriptorInfo, &destination));
            Backend.NativeCopy(Storage.Range.Cpu + (ulong)index * device.HeapProperties.imageDescriptorSize, destination.address, destination.size);
        }
    }

    /// <summary>Copies heap slots into another heap.</summary>
    public override void CopyTextureDescriptors(uint sourceIndex, GPUTextureDescriptorHeap destination, uint destinationIndex, uint count)
    {
        VulkanTextureDescriptorHeap vulkanDestination = (VulkanTextureDescriptorHeap)destination;
        Debug.Assert(vulkanDestination != null && Owner == vulkanDestination.Owner);
        Debug.Assert(sourceIndex <= Capacity && count <= Capacity - sourceIndex);
        Debug.Assert(destinationIndex <= vulkanDestination.Capacity && count <= vulkanDestination.Capacity - destinationIndex);
        if (count == 0 || (this == vulkanDestination && sourceIndex == destinationIndex)) return;
        ulong stride = Owner.HeapProperties.imageDescriptorSize;
        int byteCount = (int)(count * stride);
        new Span<byte>(Descriptors, (int)(sourceIndex * stride), byteCount)
            .CopyTo(new Span<byte>(vulkanDestination.Descriptors, (int)(destinationIndex * stride), byteCount));
        fixed (byte* staging = vulkanDestination.Descriptors)
        {
            Backend.NativeCopy(vulkanDestination.Storage.Range.Cpu + destinationIndex * stride,
                staging + destinationIndex * stride, (nuint)byteCount);
        }
    }
}

internal sealed unsafe partial class VulkanSamplerDescriptorHeap
{
    /// <summary>Releases the heap.</summary>
    public override void Destroy()
    {
        Storage.Destroy();
        Descriptors = null;
    }

    /// <summary>Binds a sampler into one heap slot.</summary>
    public override void WriteSamplerDescriptor(uint index, SamplerDesc desc)
    {
        Debug.Assert(index < Capacity);
        VulkanDevice device = Owner;
        fixed (byte* descriptors = Descriptors)
        {
            Vk.VkSamplerCreateInfo samplerInfo = Backend.BuildVkSamplerInfo(desc);
            Vk.VkHostAddressRangeEXT destination = new()
            {
                address = descriptors + (ulong)index * device.HeapProperties.samplerDescriptorSize,
                size = (nuint)device.HeapProperties.samplerDescriptorSize,
            };
            Backend.AssertVk(device.Api.vkWriteSamplerDescriptorsEXT(1, &samplerInfo, &destination));
            Backend.NativeCopy(Storage.Range.Cpu + (ulong)index * device.HeapProperties.samplerDescriptorSize, destination.address, destination.size);
        }
    }

    /// <summary>Copies heap slots into another heap.</summary>
    public override void CopySamplerDescriptors(uint sourceIndex, GPUSamplerDescriptorHeap destination, uint destinationIndex, uint count)
    {
        VulkanSamplerDescriptorHeap vulkanDestination = (VulkanSamplerDescriptorHeap)destination;
        Debug.Assert(vulkanDestination != null && Owner == vulkanDestination.Owner);
        Debug.Assert(sourceIndex <= Capacity && count <= Capacity - sourceIndex);
        Debug.Assert(destinationIndex <= vulkanDestination.Capacity && count <= vulkanDestination.Capacity - destinationIndex);
        if (count == 0 || (this == vulkanDestination && sourceIndex == destinationIndex)) return;
        ulong stride = Owner.HeapProperties.samplerDescriptorSize;
        int byteCount = (int)(count * stride);
        new Span<byte>(Descriptors, (int)(sourceIndex * stride), byteCount)
            .CopyTo(new Span<byte>(vulkanDestination.Descriptors, (int)(destinationIndex * stride), byteCount));
        fixed (byte* staging = vulkanDestination.Descriptors)
        {
            Backend.NativeCopy(vulkanDestination.Storage.Range.Cpu + destinationIndex * stride,
                staging + destinationIndex * stride, (nuint)byteCount);
        }
    }
}

internal sealed unsafe partial class VulkanPso
{
    /// <summary>Releases the pipeline after no recorded or executing work uses it.</summary>
    public override void Destroy()
    {
        if (Owner != null && !Pipeline.IsNull) Owner.Api.vkDestroyPipeline(Pipeline, null);
    }
}

internal sealed unsafe partial class VulkanCommandPool
{
    /// <summary>Recycles every command buffer while leaving acquired images owned by their swapchains.</summary>
    public override void Reset()
    {
        Debug.Assert(Owner != null && !Handle.IsNull);
        for (VulkanCommandBuffer? commands = First; commands != null; commands = commands.Next)
        {
            if (commands.Swapchain != null)
            {
                commands.Swapchain.AcquireCommands = null;
                commands.Swapchain = null;
            }
            commands.Submitted = false;
            commands.TimestampCount = 0;
            commands.ResetRayQuery();
        }
        Backend.AssertVk(Owner.Api.vkResetCommandPool(Handle, Vk.VkCommandPoolResetFlags.None));
        NextBuffer = First;
    }

    /// <summary>Collects completed timestamp results for the pool's command buffers.</summary>
    public override void ReadTimestamps()
    {
        Debug.Assert(Owner != null);
        for (VulkanCommandBuffer? commands = First; commands != null; commands = commands.Next)
        {
            if (!commands.Submitted || commands.TimestampCount == 0) continue;
            fixed (ulong* results = commands.TimestampResults)
            {
                Backend.AssertVk(Owner.Api.vkGetQueryPoolResults(commands.TimestampPool, 0, commands.TimestampCount,
                    (nuint)(sizeof(ulong) * commands.TimestampCount), results, sizeof(ulong), Vk.VkQueryResultFlags.Bit64));
            }
            for (uint index = 0; index < commands.TimestampCount; ++index)
                *commands.TimestampDestinations![index] = commands.TimestampResults![index];
            commands.TimestampCount = 0;
        }
    }

    /// <summary>Begins recording a primary command buffer; end it with <see cref="GPUCommandBuffer.EndCommands"/>.</summary>
    public override GPUCommandBuffer BeginCommands()
    {
        Debug.Assert(Owner != null && !Handle.IsNull);
        VulkanCommandBuffer? commands = NextBuffer;
        bool reused = commands != null;
        if (commands == null)
        {
            commands = new VulkanCommandBuffer
            {
                Owner = Owner,
                CommandPool = Handle,
                QueueIndex = QueueIndex,
            };
            if (Timestamps)
            {
                commands.TimestampDestinations = new ulong*[Owner.TimestampQueryCount];
                commands.TimestampResults = new ulong[Owner.TimestampQueryCount];
            }
        }
        Debug.Assert(commands.Swapchain == null);
        bool began = false;
        try
        {
            if (commands.Handle.IsNull)
            {
                Vk.VkCommandBufferAllocateInfo allocateInfo = new()
                {
                    commandPool = Handle,
                    level = Vk.VkCommandBufferLevel.Primary,
                    commandBufferCount = 1,
                };
                Vk.VkCommandBuffer allocatedBuffer;
                Backend.CheckVk(Owner.Api.vkAllocateCommandBuffers(&allocateInfo, &allocatedBuffer), "vkAllocateCommandBuffers");
                commands.Handle = allocatedBuffer;
            }
            if (Timestamps && commands.TimestampPool.IsNull)
            {
                Vk.VkQueryPoolCreateInfo queryInfo = new()
                {
                    queryType = Vk.VkQueryType.Timestamp,
                    queryCount = Owner.TimestampQueryCount,
                };
                Backend.CheckVk(Owner.Api.vkCreateQueryPool(&queryInfo, null, out commands.TimestampPool), "vkCreateQueryPool");
            }
            Vk.VkCommandBufferBeginInfo beginInfo = new()
            {
                flags = Vk.VkCommandBufferUsageFlags.OneTimeSubmit,
            };
            Backend.CheckVk(Owner.Api.vkBeginCommandBuffer(commands.Handle, &beginInfo), "vkBeginCommandBuffer");
            began = true;
        }
        finally
        {
            if (!began)
            {
                // A failed begin invalidates the native buffer; keep a reused node and its query pool available for retry.
                if (!commands.Handle.IsNull) Owner.Api.vkFreeCommandBuffers(Handle, commands.Handle);
                commands.Handle = default;
                if (!reused && !commands.TimestampPool.IsNull) Owner.Api.vkDestroyQueryPool(commands.TimestampPool, null);
            }
        }
        if (reused)
        {
            NextBuffer = commands.Next;
        }
        else
        {
            if (Last != null)
                Last.Next = commands;
            else
                First = commands;
            Last = commands;
        }
        commands.TimestampCount = 0;
        commands.Submitted = false;
        commands.HasIndexBinding = false;
        if (QueueIndex < Owner.Caps.GeneralQueueCount + Owner.Caps.ComputeQueueCount)
            commands.PushAddress(sizeof(ulong), Owner.BufferViewTable.Address);
        if (!commands.TimestampPool.IsNull)
            Owner.Api.vkResetQueryPool(commands.TimestampPool, 0, Owner.TimestampQueryCount);
        return commands;
    }

    /// <summary>Releases the pool and its command buffers.</summary>
    public override void Destroy()
    {
        while (First != null)
        {
            VulkanCommandBuffer commands = First;
            if (commands.Swapchain != null)
            {
                commands.Swapchain.AcquireCommands = null;
                commands.Swapchain = null;
            }
            First = commands.Next;
            if (!commands.TimestampPool.IsNull) Owner.Api.vkDestroyQueryPool(commands.TimestampPool, null);
            commands.TimestampDestinations = null;
            commands.TimestampResults = null;
            commands.DestroyRayQuery();
        }
        Owner.Api.vkDestroyCommandPool(Handle, null);
    }
}
