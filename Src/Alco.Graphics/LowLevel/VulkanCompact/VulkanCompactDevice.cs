// Standalone Vulkan Compact backend types, adapter selection, and memory allocation.
// External synchronization everywhere; immediate destruction; asserts for programmer errors.

using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Vk = Vulkan;
using static global::Alco.Graphics.LowLevel.VulkanCompactBackend;
using static Vulkan.Vulkan;

using Alco.Graphics.Slang;

namespace Alco.Graphics.LowLevel;

internal unsafe struct VulkanCompactBackingBuffer
{
    public Vk.VkBuffer Buffer;
    public Vk.VkDeviceMemory Memory;
    public void* Mapped;
    public ulong Address;
}

internal sealed unsafe partial class VulkanCompactGpuHeapOwner : GPUHeapOwner
{
    internal VulkanCompactDevice Device = null!;
    internal VulkanCompactBackingBuffer Backing;
}

internal sealed unsafe partial class VulkanCompactTextureHeapOwner : GPUTextureHeapOwner
{
    internal VulkanCompactDevice Device = null!;
    internal Vk.VkDeviceMemory Memory;
}

internal sealed unsafe partial class VulkanCompactTimelineSemaphore : GPUTimelineSemaphore
{
    internal VulkanCompactDevice Owner = null!;
    internal Vk.VkSemaphore Semaphore;
}

internal sealed unsafe partial class VulkanCompactTexture : GPUTexture
{
    internal VulkanCompactDevice Owner = null!;
    internal VulkanCompactSwapchain? Swapchain;
    internal Vk.VkImage Image;
    internal uint Width;
    internal uint Height;
    internal uint Depth;
    internal uint LayerCount;
    internal uint SampleCount;
    internal TextureType Type;
    internal Format Format;
    internal TextureUsage Usage;
}

internal sealed unsafe partial class VulkanCompactRenderView : GPURenderView
{
    internal VulkanCompactDevice Owner = null!;
    internal required VulkanCompactTexture Source;
    internal Vk.VkImageView View;
    internal uint Width;
    internal uint Height;
    internal uint MipLevel;
    internal uint Slice;
    internal bool SwapchainView;
}

internal sealed unsafe partial class VulkanCompactPso : GPUPipeline
{
    internal VulkanCompactDevice Owner = null!;
    internal Vk.VkPipeline Pipeline;
    internal Vk.VkPipelineBindPoint BindPoint;
}

internal sealed unsafe partial class VulkanCompactCommandBuffer : GPUCommandBuffer
{
    internal VulkanCompactDevice Owner = null!;
    internal VulkanCompactCommandBuffer? Next;
    internal Vk.VkCommandPool CommandPool;
    internal Vk.VkCommandBuffer Handle;
    internal Vk.VkQueryPool TimestampPool;
    internal ulong*[]? TimestampDestinations;
    internal ulong[]? TimestampResults;
    internal VulkanCompactSwapchain? Swapchain;
    internal uint QueueIndex;
    internal bool Submitted;
    internal GPURange BoundIndices;
    internal IndexType BoundIndexType;
    internal bool HasIndexBinding;
    internal List<Vk.VkFramebuffer>? TransientFramebuffers;
    internal VulkanCompactPendingColorResolve[]? PendingResolves;
    internal int PendingResolveCount;

    internal void DestroyTransientFramebuffers()
    {
        PendingResolveCount = 0;
        if (TransientFramebuffers == null || TransientFramebuffers.Count == 0)
            return;
        foreach (Vk.VkFramebuffer framebuffer in TransientFramebuffers)
            Owner.Dispatch.DestroyFramebuffer(Owner.VkDevice, framebuffer, null);
        TransientFramebuffers.Clear();
    }
}

internal sealed unsafe partial class VulkanCompactCommandPool : GPUCommandPool
{
    internal VulkanCompactDevice Owner = null!;
    internal Vk.VkCommandPool Handle;
    internal VulkanCompactCommandBuffer? First;
    internal VulkanCompactCommandBuffer? Last;
    internal VulkanCompactCommandBuffer? NextBuffer;
    internal uint QueueIndex;
    internal bool Timestamps;
}

internal sealed unsafe class VulkanCompactQueue
{
    internal Vk.VkQueue Handle;
    internal uint FamilyIndex;
    internal bool Timestamps;
    internal Vk.VkCommandBufferSubmitInfo* CommandSubmitInfos;
    internal Vk.VkSemaphoreSubmitInfo* WaitSubmitInfos;
    internal uint CommandSubmitCapacity;
    internal uint WaitSubmitCapacity;
}

internal sealed class VulkanCompactFeatureSupport
{
    public bool ShaderInt64;
    public bool SamplerAnisotropy;
    public bool DepthBiasClamp;
    public bool FillModeNonSolid;
    public bool IndependentBlend;
    public bool FragmentStoresAndAtomics;
    public bool VertexPipelineStoresAndAtomics;
    public bool ShaderStorageImageReadWithoutFormat;
    public bool ShaderStorageImageWriteWithoutFormat;
    public bool ShaderStorageImageExtendedFormats;
    public bool MultiDrawIndirect;
    public bool DrawIndirectFirstInstance;
    public bool ImageCubeArray;
    public bool TextureCompressionBc;
    public bool TextureCompressionAstc;
    public bool TextureCompressionEtc2;
    public bool ShaderDrawParameters;
    public bool ScalarBlockLayout;
    public bool BufferDeviceAddress;
    public bool TimelineSemaphore;
    public bool HostQueryReset;
    public bool Synchronization2;
    public bool DynamicRendering;
    public bool Maintenance4;
    public bool ExtendedDynamicState;
    public bool BindlessDescriptors;
    public bool StorageImageArrayNonUniformIndexing;
    public bool SwapchainMaintenance1;
}

internal sealed class VulkanCompactCandidate
{
    internal Vk.VkPhysicalDevice PhysicalDevice;
    internal uint[] QueueFamilies = new uint[Backend.QueueTypeCount];
    internal uint[] QueueCounts = new uint[Backend.QueueTypeCount];
    internal bool[] Timestamps = new bool[Backend.QueueTypeCount];
    internal Extent3D CopyTextureGranularity = new(1, 1, 1);
    internal Vk.VkPhysicalDeviceProperties Properties;
    internal Vk.VkPhysicalDeviceMemoryProperties MemoryProperties;
    internal bool ImageCubeArray;
    internal bool TextureCompressionBc;
    internal bool TextureCompressionAstc;
    internal bool TextureCompressionEtc2;
    internal bool KhrSwapchainMaintenance1;
    internal bool FormatFeatureFlags2;
    internal bool Maintenance4;
    internal bool DynamicRendering;
    internal bool SwapchainMaintenance1;
    internal bool ShaderInt64;
    internal bool StorageImageReadWithoutFormat;
    internal bool StorageImageArrayNonUniformIndexing;
    internal Vk.VkPhysicalDeviceVulkan12Properties Vulkan12Properties;
    internal string DeviceName = "";
    internal string[] MissingExtensions = Array.Empty<string>();
}

internal sealed unsafe partial class VulkanCompactDevice : GPUDevice
{
    private VulkanCompactDevice() : base(GraphicsBackend.VulkanCompact) { }

    internal static VulkanCompactDevice Create(DeviceDesc desc)
    {
        VulkanCompactDevice device = new();
        device.Initialize(desc);
        return device;
    }

    internal Vk.VkInstance Instance;
    internal bool InstanceCreated;
    internal Vk.VkInstanceApi InstanceApi = null!;
    internal Vk.VkDebugUtilsMessengerEXT DebugMessenger;
    internal bool DebugMessengerCreated;
    internal bool DebugMarkers;
    internal Vk.VkPhysicalDevice PhysicalDevice;
    internal Vk.VkDevice VkDevice;
    internal bool DeviceCreated;
    internal Vk.VkDeviceApi Api = null!;
    internal VulkanCompactDispatch Dispatch;
    internal VulkanCompactQueue[]? Queues;
    internal uint[] QueueFamilies = new uint[Backend.QueueTypeCount];
    internal uint QueueFamilyCount;
    internal Vk.VkPhysicalDeviceMemoryProperties MemoryProperties;
    internal Vk.VkPhysicalDeviceProperties PhysicalProperties;
    internal Vk.VkPhysicalDeviceVulkan12Properties Vulkan12Properties;
    internal ulong MaxTimelineValueDifference;
    internal ulong TextureHeapAlignment = 16;
    internal uint TextureMemoryType;
    internal bool TextureMemoryTypeValid;
    internal Vk.VkFormatFeatureFlags2[] FormatFeatures = new Vk.VkFormatFeatureFlags2[Backend.FormatCount];
    internal bool TextureCompressionEtc2;
    internal bool PresentationEnabled;
    internal bool SwapchainColorSpaceEnabled;
    internal bool Win32SurfaceEnabled;
    internal bool XlibSurfaceEnabled;
    internal bool XcbSurfaceEnabled;
    internal bool WaylandSurfaceEnabled;
    internal bool KhrSwapchainMaintenance1;
    internal int SwapchainCount;
    internal bool FormatFeatureFlags2;
    internal bool Maintenance4;
    internal bool DynamicRendering;
    internal bool SwapchainMaintenance1;
    internal bool ShaderInt64;
    internal bool StorageImageReadWithoutFormat;
    internal bool StorageImageArrayNonUniformIndexing;
    internal VulkanCompactRenderPassCache? RenderPassCache;
    internal VulkanCompactBackingBuffer BufferViewTable;
    internal BufferViewSlots? BufferViews;
    internal Vk.VkPipelineLayout ShaderLayout;
    private bool ShaderBindingStarted;

    internal CompactShaderCompat CompactCompat
    {
        get
        {
            CompactShaderCompat compat = CompactShaderCompat.None;
            if (!ShaderInt64) compat |= CompactShaderCompat.NoInt64;
            if (!StorageImageReadWithoutFormat) compat |= CompactShaderCompat.NoStorageImageReadWithoutFormat;
            if (!StorageImageArrayNonUniformIndexing) compat |= CompactShaderCompat.NoStorageImageArrayNonUniformIndexing;
            return compat;
        }
    }

    internal Vk.VkFormatFeatureFlags2 RequiredFormatFeatures(TextureUsage usage) =>
        VulkanCompactBackend.RequiredFormatFeatures(usage, FormatFeatureFlags2 && StorageImageReadWithoutFormat, FormatFeatureFlags2);

    internal bool FindMemoryType(uint bits, Vk.VkMemoryPropertyFlags required, Vk.VkMemoryPropertyFlags preferred, ulong minimumHeapSize,
        out uint output, Vk.VkMemoryPropertyFlags avoided = 0)
    {
        bool hasBest = false;
        bool bestIsAvoided = false;
        uint best = 0;
        uint bestScore = 0;
        ulong bestHeapSize = 0;
        for (uint i = 0; i < MemoryProperties.memoryTypeCount; ++i)
        {
            if ((bits & (1u << (int)i)) == 0)
                continue;
            Vk.VkMemoryPropertyFlags flags = MemoryProperties.memoryTypes[(int)i].propertyFlags;
            if ((flags & required) != required)
                continue;
            if (!Backend.IsUsableMemoryType(in MemoryProperties, i))
                continue;
            ref readonly Vk.VkMemoryHeap heap = ref MemoryProperties.memoryHeaps[(int)MemoryProperties.memoryTypes[(int)i].heapIndex];
            if (heap.size < minimumHeapSize)
                continue;
            bool isAvoided = (flags & avoided) != 0;
            uint score = (uint)BitOperations.PopCount((ulong)(flags & preferred));
            if (!hasBest || (bestIsAvoided && !isAvoided) ||
                (bestIsAvoided == isAvoided &&
                 (score > bestScore || (score == bestScore && heap.size > bestHeapSize))))
            {
                best = i;
                hasBest = true;
                bestIsAvoided = isAvoided;
                bestScore = score;
                bestHeapSize = heap.size;
            }
        }
        output = best;
        return hasBest;
    }

    internal VulkanCompactBackingBuffer CreateBackingBuffer(ulong size, Vk.VkBufferUsageFlags usage, Vk.VkMemoryPropertyFlags required,
                                                            Vk.VkMemoryPropertyFlags preferred, Vk.VkMemoryPropertyFlags avoided = 0)
    {
        VulkanCompactBackingBuffer result = default;
        bool created = false;
        try
        {
            fixed (uint* queueFamilies = QueueFamilies)
            {
                Vk.VkBufferCreateInfo bufferInfo = new()
                {
                    size = size,
                    usage = usage,
                    sharingMode = QueueFamilyCount > 1 ? Vk.VkSharingMode.Concurrent : Vk.VkSharingMode.Exclusive,
                    queueFamilyIndexCount = QueueFamilyCount,
                    pQueueFamilyIndices = queueFamilies,
                };
                Backend.CheckVk(Api.vkCreateBuffer(&bufferInfo, null, out result.Buffer), "vkCreateBuffer", size);

                Api.vkGetBufferMemoryRequirements(result.Buffer, out Vk.VkMemoryRequirements requirements);
                if (!FindMemoryType(requirements.memoryTypeBits, required, preferred, requirements.size, out uint memoryType, avoided))
                {
                    throw Backend.VkCreationFailure(Error.Unsupported,
                        $"No compatible {((required & Vk.VkMemoryPropertyFlags.HostVisible) != 0
                            ? "CPU-visible" : "device-local")} GPU memory heap can hold {requirements.size / (1024.0 * 1024.0):F2} MiB.");
                }

                Vk.VkMemoryAllocateFlagsInfo flagsInfo = new() { flags = Vk.VkMemoryAllocateFlags.DeviceAddress };
                Vk.VkMemoryAllocateInfo allocateInfo = new()
                {
                    pNext = &flagsInfo,
                    allocationSize = requirements.size,
                    memoryTypeIndex = memoryType,
                };
                string operation = (required & Vk.VkMemoryPropertyFlags.HostVisible) != 0
                    ? "vkAllocateMemory (CPU-visible GPU heap)" : "vkAllocateMemory (GPU-only heap)";
                Backend.CheckVk(Api.vkAllocateMemory(&allocateInfo, null, out result.Memory), operation, requirements.size);
                Backend.CheckVk(Api.vkBindBufferMemory(result.Buffer, result.Memory, 0), "vkBindBufferMemory", requirements.size);
            }

            if ((required & Vk.VkMemoryPropertyFlags.HostVisible) != 0)
            {
                void* mapped = null;
                Backend.CheckVk(Api.vkMapMemory(result.Memory, 0, ulong.MaxValue, 0, &mapped), "vkMapMemory", size);
                result.Mapped = mapped;
            }

            Vk.VkBufferDeviceAddressInfo addressInfo = new() { buffer = result.Buffer };
            result.Address = Api.vkGetBufferDeviceAddress(&addressInfo);
            created = true;
            return result;
        }
        finally
        {
            if (!created)
            {
                if (result.Mapped != null) Api.vkUnmapMemory(result.Memory);
                if (!result.Buffer.IsNull) Api.vkDestroyBuffer(result.Buffer, null);
                if (!result.Memory.IsNull) Api.vkFreeMemory(result.Memory, null);
            }
        }
    }

    /// <summary>Allocates a linear GPU heap on this device.</summary>
    /// <param name="size">The heap size in bytes.</param>
    /// <param name="memory">The heap's memory type.</param>
    /// <returns>The allocated heap.</returns>
    public override GPUHeap AllocateGPUHeap(ulong size, MemoryType memory)
    {
        Vk.VkMemoryPropertyFlags required = 0;
        Vk.VkMemoryPropertyFlags preferred = 0;
        Vk.VkMemoryPropertyFlags avoided = 0;
        switch (memory)
        {
            case MemoryType.CpuVisible:
                required = CpuVisibleMemoryProperties;
                break;
            case MemoryType.GpuOnly:
                required = Vk.VkMemoryPropertyFlags.DeviceLocal;
                avoided = Vk.VkMemoryPropertyFlags.HostVisible;
                break;
            case MemoryType.Readback:
                required = CpuVisibleMemoryProperties;
                preferred = Vk.VkMemoryPropertyFlags.HostCached;
                break;
            default:
                Debug.Assert(false, "createGpuHeap received an invalid memory type");
                throw Backend.VkCreationFailure(Error.Unsupported, "The requested GPU heap memory type is unsupported.");
        }

        VulkanCompactGpuHeapOwner heap = new()
        {
            Device = this,
            Backing = CreateBackingBuffer(size, UniversalBufferUsage, required, preferred, avoided),
        };
        heap.ViewIndex = BufferViews!.Allocate(heap.Backing.Address);
        if (heap.ViewIndex == 0)
        {
            if (heap.Backing.Mapped != null) Api.vkUnmapMemory(heap.Backing.Memory);
            Api.vkDestroyBuffer(heap.Backing.Buffer, null);
            Api.vkFreeMemory(heap.Backing.Memory, null);
            throw Backend.VkCreationFailure(Error.Unsupported, "The device's 65,535 backing-buffer view slots are exhausted.");
        }
        return new GPUHeap
        {
            Range = new GPUAllocation<byte>
            {
                Cpu = (byte*)heap.Backing.Mapped,
                Buffer = heap,
                SizeBytes = size,
            },
            Owner = heap,
        };
    }

    /// <summary>Releases the device after its resources have been destroyed and all submitted work has completed.</summary>
    public override void Destroy()
    {
        Debug.Assert(Volatile.Read(ref SwapchainCount) == 0, "destroy every swapchain before its device");
        if (ShaderBindingStarted)
        {
            DestroyShaderBinding();
            ShaderBindingStarted = false;
        }
        if (Queues != null)
        {
            foreach (VulkanCompactQueue queue in Queues)
            {
                NativeMemory.Free(queue.CommandSubmitInfos);
                NativeMemory.Free(queue.WaitSubmitInfos);
            }
        }
        Queues = null;
        BufferViews = null;
        if (!BufferViewTable.Memory.IsNull)
        {
            Api.vkUnmapMemory(BufferViewTable.Memory);
            Api.vkDestroyBuffer(BufferViewTable.Buffer, null);
            Api.vkFreeMemory(BufferViewTable.Memory, null);
            BufferViewTable = default;
        }
        DestroyPipelineCache();
        RenderPassCache?.Destroy();
        RenderPassCache = null;
        if (DeviceCreated) Api.vkDestroyDevice(null);
#if DEBUG
        if (InstanceCreated && DebugMessengerCreated) InstanceApi.vkDestroyDebugUtilsMessengerEXT(DebugMessenger, null);
#endif
        if (InstanceCreated) InstanceApi.vkDestroyInstance(null);
        InstanceCreated = false;
        DeviceCreated = false;
    }
}

internal static unsafe partial class VulkanCompactBackend
{
    internal const Vk.VkBufferUsageFlags UniversalBufferUsage =
        Vk.VkBufferUsageFlags.ShaderDeviceAddress | Vk.VkBufferUsageFlags.StorageBuffer |
        Vk.VkBufferUsageFlags.IndexBuffer | Vk.VkBufferUsageFlags.IndirectBuffer |
        Vk.VkBufferUsageFlags.TransferSrc | Vk.VkBufferUsageFlags.TransferDst;

    internal const Vk.VkMemoryPropertyFlags CpuVisibleMemoryProperties =
        Vk.VkMemoryPropertyFlags.DeviceLocal |
        Vk.VkMemoryPropertyFlags.HostVisible |
        Vk.VkMemoryPropertyFlags.HostCoherent;

    internal static Vk.VkFormatFeatureFlags2 RequiredFormatFeatures(TextureUsage usage,
        bool requireStorageReadWithoutFormat = true, bool requireStorageWriteWithoutFormat = true)
    {
        Vk.VkFormatFeatureFlags2 result = 0;
        if (Backend.HasFlag(usage, TextureUsage.Sampled))
            result |= Vk.VkFormatFeatureFlags2.SampledImage;
        if (Backend.HasFlag(usage, TextureUsage.Storage))
        {
            result |= Vk.VkFormatFeatureFlags2.StorageImage;
            if (requireStorageReadWithoutFormat)
                result |= Vk.VkFormatFeatureFlags2.StorageReadWithoutFormat;
            if (requireStorageWriteWithoutFormat)
                result |= Vk.VkFormatFeatureFlags2.StorageWriteWithoutFormat;
        }
        if (Backend.HasFlag(usage, TextureUsage.ColorAttachment))
            result |= Vk.VkFormatFeatureFlags2.ColorAttachment;
        if (Backend.HasFlag(usage, TextureUsage.DepthStencilAttachment))
            result |= Vk.VkFormatFeatureFlags2.DepthStencilAttachment;
        if (Backend.HasFlag(usage, TextureUsage.TransferSource))
            result |= Vk.VkFormatFeatureFlags2.TransferSrc;
        if (Backend.HasFlag(usage, TextureUsage.TransferDestination))
            result |= Vk.VkFormatFeatureFlags2.TransferDst;
        return result;
    }

    internal static Vk.VkPipelineStageFlags2 ToVkStage(Stage stages)
    {
        Vk.VkPipelineStageFlags2 result = 0;
        if (Backend.HasFlag(stages, Stage.Indirect)) result |= Vk.VkPipelineStageFlags2.DrawIndirect;
        if (Backend.HasFlag(stages, Stage.IndexInput)) result |= Vk.VkPipelineStageFlags2.IndexInput;
        if (Backend.HasFlag(stages, Stage.Vertex)) result |= Vk.VkPipelineStageFlags2.VertexShader;
        if (Backend.HasFlag(stages, Stage.Task)) result |= Vk.VkPipelineStageFlags2.TaskShaderEXT;
        if (Backend.HasFlag(stages, Stage.Mesh)) result |= Vk.VkPipelineStageFlags2.MeshShaderEXT;
        if (Backend.HasFlag(stages, Stage.DepthStencilTests)) result |= Vk.VkPipelineStageFlags2.EarlyFragmentTests | Vk.VkPipelineStageFlags2.LateFragmentTests;
        if (Backend.HasFlag(stages, Stage.Pixel)) result |= Vk.VkPipelineStageFlags2.FragmentShader;
        if (Backend.HasFlag(stages, Stage.ColorOutput)) result |= Vk.VkPipelineStageFlags2.ColorAttachmentOutput;
        if (Backend.HasFlag(stages, Stage.Compute)) result |= Vk.VkPipelineStageFlags2.ComputeShader;
        if (Backend.HasFlag(stages, Stage.Transfer)) result |= Vk.VkPipelineStageFlags2.Copy;
        if (Backend.HasFlag(stages, Stage.Host)) result |= Vk.VkPipelineStageFlags2.Host;
        if (Backend.HasFlag(stages, Stage.AllCommands)) result |= Vk.VkPipelineStageFlags2.AllCommands;
        return result;
    }

    internal static Vk.VkAccessFlags2 ToVkAccess(Access accesses)
    {
        Vk.VkAccessFlags2 result = 0;
        if (Backend.HasFlag(accesses, Access.TransferRead)) result |= Vk.VkAccessFlags2.TransferRead;
        if (Backend.HasFlag(accesses, Access.TransferWrite)) result |= Vk.VkAccessFlags2.TransferWrite;
        if (Backend.HasFlag(accesses, Access.ShaderRead))
            result |= Vk.VkAccessFlags2.ShaderStorageRead | Vk.VkAccessFlags2.ShaderSampledRead | Vk.VkAccessFlags2.UniformRead;
        if (Backend.HasFlag(accesses, Access.ShaderWrite)) result |= Vk.VkAccessFlags2.ShaderStorageWrite;
        if (Backend.HasFlag(accesses, Access.ColorRead)) result |= Vk.VkAccessFlags2.ColorAttachmentRead;
        if (Backend.HasFlag(accesses, Access.ColorWrite)) result |= Vk.VkAccessFlags2.ColorAttachmentWrite;
        if (Backend.HasFlag(accesses, Access.DepthStencilRead)) result |= Vk.VkAccessFlags2.DepthStencilAttachmentRead;
        if (Backend.HasFlag(accesses, Access.DepthStencilWrite)) result |= Vk.VkAccessFlags2.DepthStencilAttachmentWrite;
        if (Backend.HasFlag(accesses, Access.IndirectRead)) result |= Vk.VkAccessFlags2.IndirectCommandRead;
        if (Backend.HasFlag(accesses, Access.IndexRead)) result |= Vk.VkAccessFlags2.IndexRead;
        if (Backend.HasFlag(accesses, Access.HostRead)) result |= Vk.VkAccessFlags2.HostRead;
        return result;
    }

#if DEBUG
    [UnmanagedCallersOnly]
    internal static uint DebugCallback(Vk.VkDebugUtilsMessageSeverityFlagsEXT severity, Vk.VkDebugUtilsMessageTypeFlagsEXT types,
                                       Vk.VkDebugUtilsMessengerCallbackDataEXT* callbackData, void* userData)
    {
        if ((severity & (Vk.VkDebugUtilsMessageSeverityFlagsEXT.Warning | Vk.VkDebugUtilsMessageSeverityFlagsEXT.Error)) != 0 &&
            callbackData != null && callbackData->pMessage != null)
        {
            Console.Error.WriteLine($"Alco.Graphics validation: {Backend.ReadVkString(callbackData->pMessage)}");
        }
        return 0;
    }
#endif

    private static Error EnumerateDeviceExtensions(Vk.VkInstanceApi api, Vk.VkPhysicalDevice physicalDevice, Vk.VkExtensionProperties[] values, out uint count)
    {
        fixed (Vk.VkExtensionProperties* pointer = values)
        {
            uint available = (uint)values.Length;
            Vk.VkResult result = api.vkEnumerateDeviceExtensionProperties(physicalDevice, null, &available, pointer);
            count = available;
            if (result == Vk.VkResult.Incomplete)
                return Error.Unsupported;
            Backend.CheckVk(result, "vkEnumerateDeviceExtensionProperties");
            return Error.None;
        }
    }

    internal static uint EnumerateInstanceExtensions(Vk.VkExtensionProperties[] values)
    {
        fixed (Vk.VkExtensionProperties* pointer = values)
        {
            uint available = (uint)values.Length;
            Vk.VkResult result = Vk.Vulkan.vkEnumerateInstanceExtensionProperties(&available, pointer);
            if (result == Vk.VkResult.Incomplete)
                throw Backend.VkCreationFailure(Error.Unsupported, "The Vulkan instance extension list exceeds the supported capacity.");
            Backend.CheckVk(result, "vkEnumerateInstanceExtensionProperties");
            return available;
        }
    }

#if DEBUG
    internal static uint EnumerateInstanceLayers(Vk.VkLayerProperties[] values)
    {
        fixed (Vk.VkLayerProperties* pointer = values)
        {
            uint available = (uint)values.Length;
            Vk.VkResult result = Vk.Vulkan.vkEnumerateInstanceLayerProperties(&available, pointer);
            if (result == Vk.VkResult.Incomplete)
                throw Backend.VkCreationFailure(Error.Unsupported, "The Vulkan instance layer list exceeds the supported capacity.");
            Backend.CheckVk(result, "vkEnumerateInstanceLayerProperties");
            return available;
        }
    }
#endif

    private static VulkanCompactFeatureSupport QueryFeatureSupport(Vk.VkInstanceApi api, Vk.VkPhysicalDevice physicalDevice,
        bool presentation, bool includeDynamicRendering, bool includeMaintenance4, bool includeSwapchainMaintenance1)
    {
        Vk.VkPhysicalDeviceFeatures2 core = new();
        Vk.VkPhysicalDeviceVulkan11Features vulkan11 = new();
        Vk.VkPhysicalDeviceVulkan12Features vulkan12 = new();
        Vk.VkPhysicalDeviceSynchronization2Features synchronization2 = new();
        Vk.VkPhysicalDeviceDynamicRenderingFeatures dynamicRendering = new();
        Vk.VkPhysicalDeviceMaintenance4Features maintenance4 = new();
        Vk.VkPhysicalDeviceExtendedDynamicStateFeaturesEXT extendedDynamicState = new();
        Vk.VkPhysicalDeviceSwapchainMaintenance1FeaturesKHR swapchainMaintenance1 = new();
        void* tail = (presentation && includeSwapchainMaintenance1) ? &swapchainMaintenance1 : null;

        if (includeMaintenance4)
        {
            maintenance4.pNext = tail;
            tail = &maintenance4;
        }
        if (includeDynamicRendering)
        {
            dynamicRendering.pNext = tail;
            tail = &dynamicRendering;
        }
        extendedDynamicState.pNext = tail;
        synchronization2.pNext = &extendedDynamicState;
        vulkan12.pNext = &synchronization2;
        vulkan11.pNext = &vulkan12;
        core.pNext = &vulkan11;
        api.vkGetPhysicalDeviceFeatures2(physicalDevice, &core);

        return new VulkanCompactFeatureSupport
        {
            ShaderInt64 = core.features.shaderInt64,
            SamplerAnisotropy = core.features.samplerAnisotropy,
            DepthBiasClamp = core.features.depthBiasClamp,
            FillModeNonSolid = core.features.fillModeNonSolid,
            IndependentBlend = core.features.independentBlend,
            FragmentStoresAndAtomics = core.features.fragmentStoresAndAtomics,
            VertexPipelineStoresAndAtomics = core.features.vertexPipelineStoresAndAtomics,
            ShaderStorageImageReadWithoutFormat = core.features.shaderStorageImageReadWithoutFormat,
            ShaderStorageImageWriteWithoutFormat = core.features.shaderStorageImageWriteWithoutFormat,
            ShaderStorageImageExtendedFormats = core.features.shaderStorageImageExtendedFormats,
            MultiDrawIndirect = core.features.multiDrawIndirect,
            DrawIndirectFirstInstance = core.features.drawIndirectFirstInstance,
            ImageCubeArray = core.features.imageCubeArray,
            TextureCompressionBc = core.features.textureCompressionBC,
            TextureCompressionAstc = core.features.textureCompressionASTC_LDR,
            TextureCompressionEtc2 = core.features.textureCompressionETC2,
            ShaderDrawParameters = vulkan11.shaderDrawParameters,
            ScalarBlockLayout = vulkan12.scalarBlockLayout,
            BufferDeviceAddress = vulkan12.bufferDeviceAddress,
            TimelineSemaphore = vulkan12.timelineSemaphore,
            HostQueryReset = vulkan12.hostQueryReset,
            Synchronization2 = synchronization2.synchronization2,
            DynamicRendering = dynamicRendering.dynamicRendering,
            Maintenance4 = maintenance4.maintenance4,
            ExtendedDynamicState = extendedDynamicState.extendedDynamicState,
            BindlessDescriptors = core.features.shaderSampledImageArrayDynamicIndexing && core.features.shaderStorageImageArrayDynamicIndexing &&
                vulkan12.descriptorIndexing && vulkan12.runtimeDescriptorArray &&
                vulkan12.shaderSampledImageArrayNonUniformIndexing &&
                vulkan12.descriptorBindingSampledImageUpdateAfterBind && vulkan12.descriptorBindingStorageImageUpdateAfterBind &&
                vulkan12.descriptorBindingPartiallyBound && vulkan12.descriptorBindingUpdateUnusedWhilePending &&
                vulkan12.descriptorBindingVariableDescriptorCount,
            StorageImageArrayNonUniformIndexing = vulkan12.shaderStorageImageArrayNonUniformIndexing,
            SwapchainMaintenance1 = swapchainMaintenance1.swapchainMaintenance1,
        };
    }

    internal static void AppendCapabilityDiagnostic(ref StringBuilder message, string subject, string[] missingExtensions)
    {
        message.Append('\n').Append(subject).Append(": ");
        if (missingExtensions.Length == 0)
        {
            message.Append("required Vulkan 1.2, memory, shader, bindless descriptor, or presentation capabilities are unavailable.");
            return;
        }
        message.Append("missing required Vulkan extensions:");
        foreach (string name in missingExtensions)
            message.Append("\n  ").Append(name);
    }

    internal static Error InspectCandidate(Vk.VkInstanceApi api, Vk.VkPhysicalDevice physicalDevice,
        bool khrSurfaceMaintenance1, bool extSurfaceMaintenance1, DeviceDesc desc, VulkanCompactCandidate output)
    {
        bool presentation = !desc.Headless;
        Vk.VkExtensionProperties[] extensions = new Vk.VkExtensionProperties[Backend.MaxDeviceExtensions];
        Error extensionError = EnumerateDeviceExtensions(api, physicalDevice, extensions, out uint extensionCount);
        if (extensionError != Error.None)
            return extensionError;
        ReadOnlySpan<Vk.VkExtensionProperties> available = extensions.AsSpan(0, (int)extensionCount);

        bool hasDynamicRendering = Backend.HasName(available, VK_KHR_DYNAMIC_RENDERING_EXTENSION_NAME);
        bool hasMaintenance4 = Backend.HasName(available, VK_KHR_MAINTENANCE_4_EXTENSION_NAME);
        bool hasFormatFeatureFlags2 = Backend.HasName(available, VK_KHR_FORMAT_FEATURE_FLAGS_2_EXTENSION_NAME);

        List<string> missing = new();
        Backend.NoteMissingExtension(available, VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME, missing);
        Backend.NoteMissingExtension(available, VK_KHR_COPY_COMMANDS_2_EXTENSION_NAME, missing);
        Backend.NoteMissingExtension(available, VK_EXT_EXTENDED_DYNAMIC_STATE_EXTENSION_NAME, missing);
        if (presentation)
            Backend.NoteMissingExtension(available, VK_KHR_SWAPCHAIN_EXTENSION_NAME, missing);
        bool khrSwapchainMaintenance1 = khrSurfaceMaintenance1 && Backend.HasName(available, VK_KHR_SWAPCHAIN_MAINTENANCE_1_EXTENSION_NAME);
        bool extSwapchainMaintenance1 = extSurfaceMaintenance1 && Backend.HasName(available, VK_EXT_SWAPCHAIN_MAINTENANCE_1_EXTENSION_NAME);
        bool hasSwapchainMaintenance1Ext = khrSwapchainMaintenance1 || extSwapchainMaintenance1;
        if (missing.Count != 0)
        {
            output.MissingExtensions = missing.ToArray();
            return Error.Unsupported;
        }

        VulkanCompactCandidate result = new() { PhysicalDevice = physicalDevice };
        Vk.VkPhysicalDeviceVulkan12Properties vulkan12Properties = new();
        Vk.VkPhysicalDeviceProperties2 properties2 = new() { pNext = &vulkan12Properties };
        api.vkGetPhysicalDeviceProperties2(physicalDevice, &properties2);
        result.Properties = properties2.properties;
        if (result.Properties.apiVersion < Vk.VkVersion.Version_1_2)
            return Error.Unsupported;
        vulkan12Properties.pNext = null;
        result.Vulkan12Properties = vulkan12Properties;
        fixed (byte* namePointer = result.Properties.deviceName)
            result.DeviceName = Backend.ReadVkString(namePointer);

        api.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out result.MemoryProperties);
        bool cpuVisibleMemory = false;
        for (uint index = 0; index < result.MemoryProperties.memoryTypeCount; ++index)
        {
            if (Backend.IsUsableMemoryType(in result.MemoryProperties, index) &&
                (result.MemoryProperties.memoryTypes[(int)index].propertyFlags & CpuVisibleMemoryProperties) == CpuVisibleMemoryProperties)
            {
                cpuVisibleMemory = true;
                break;
            }
        }
        if (!cpuVisibleMemory) return Error.Unsupported;

        VulkanCompactFeatureSupport features = QueryFeatureSupport(api, physicalDevice, presentation,
            hasDynamicRendering, hasMaintenance4, hasSwapchainMaintenance1Ext);
        bool useDynamicRendering = hasDynamicRendering && features.DynamicRendering;
        bool useMaintenance4 = hasMaintenance4 && features.Maintenance4;
        bool useSwapchainMaintenance1 = presentation && hasSwapchainMaintenance1Ext && features.SwapchainMaintenance1;
        bool requiredFeatures =
            features.SamplerAnisotropy &&
            features.DepthBiasClamp &&
            features.FillModeNonSolid &&
            features.IndependentBlend &&
            features.FragmentStoresAndAtomics &&
            features.VertexPipelineStoresAndAtomics &&
            (features.ShaderStorageImageReadWithoutFormat || features.ShaderStorageImageExtendedFormats) &&
            features.ShaderStorageImageWriteWithoutFormat &&
            features.MultiDrawIndirect &&
            features.DrawIndirectFirstInstance &&
            features.ShaderDrawParameters &&
            features.ScalarBlockLayout &&
            features.BufferDeviceAddress &&
            features.TimelineSemaphore &&
            features.Synchronization2 &&
            (features.TextureCompressionBc || features.TextureCompressionAstc) &&
            features.ExtendedDynamicState &&
            features.BindlessDescriptors;
        if (!requiredFeatures)
            return Error.Unsupported;

        result.ImageCubeArray = features.ImageCubeArray;
        result.TextureCompressionBc = features.TextureCompressionBc;
        result.TextureCompressionAstc = features.TextureCompressionAstc;
        result.TextureCompressionEtc2 = features.TextureCompressionEtc2;
        result.KhrSwapchainMaintenance1 = khrSwapchainMaintenance1;
        result.FormatFeatureFlags2 = hasFormatFeatureFlags2;
        result.Maintenance4 = useMaintenance4;
        result.DynamicRendering = useDynamicRendering;
        result.SwapchainMaintenance1 = useSwapchainMaintenance1;
        result.ShaderInt64 = features.ShaderInt64;
        result.StorageImageReadWithoutFormat = features.ShaderStorageImageReadWithoutFormat;
        result.StorageImageArrayNonUniformIndexing = features.StorageImageArrayNonUniformIndexing;

        uint availableQueueCount;
        api.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, &availableQueueCount, null);
        if (availableQueueCount > Backend.MaxQueueFamilies)
            return Error.Unsupported;
        Vk.VkQueueFamilyProperties* queueFamilies = stackalloc Vk.VkQueueFamilyProperties[(int)Backend.MaxQueueFamilies];
        uint queueFamilyCount = availableQueueCount;
        api.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, &queueFamilyCount, queueFamilies);
        for (uint index = 0; index < queueFamilyCount; ++index)
        {
            Vk.VkQueueFamilyProperties family = queueFamilies[index];
            if (family.queueCount == 0)
                continue;
            Vk.VkQueueFlags flags = family.queueFlags;
            uint type = 0;
            if ((flags & Vk.VkQueueFlags.Graphics) != 0)
            {
                if ((flags & Vk.VkQueueFlags.Compute) == 0) continue;
            }
            else if ((flags & Vk.VkQueueFlags.Compute) != 0)
            {
                type = 1;
            }
            else if ((flags & Vk.VkQueueFlags.Transfer) != 0 &&
                     (flags & ~(Vk.VkQueueFlags.Transfer | Vk.VkQueueFlags.SparseBinding | Vk.VkQueueFlags.Protected)) == 0)
            {
                type = 2;
            }
            else
            {
                continue;
            }
            if (result.QueueCounts[type] != 0) continue;
            result.QueueFamilies[type] = index;
            result.QueueCounts[type] = family.queueCount;
            result.Timestamps[type] = desc.TimestampQueryCount != 0 && family.timestampValidBits == 64 && features.HostQueryReset;
            if (type == 2)
            {
                result.CopyTextureGranularity = new Extent3D(
                    family.minImageTransferGranularity.width,
                    family.minImageTransferGranularity.height,
                    family.minImageTransferGranularity.depth);
            }
        }
        if (result.QueueCounts[0] == 0 || (desc.DesiredComputeQueueCount != 0 && result.QueueCounts[1] == 0) ||
            (desc.DesiredCopyQueueCount != 0 && result.QueueCounts[2] == 0))
            return Error.Unsupported;

        output.PhysicalDevice = result.PhysicalDevice;
        output.QueueFamilies = result.QueueFamilies;
        output.QueueCounts = result.QueueCounts;
        output.Timestamps = result.Timestamps;
        output.CopyTextureGranularity = result.CopyTextureGranularity;
        output.Properties = result.Properties;
        output.MemoryProperties = result.MemoryProperties;
        output.ImageCubeArray = result.ImageCubeArray;
        output.TextureCompressionBc = result.TextureCompressionBc;
        output.TextureCompressionAstc = result.TextureCompressionAstc;
        output.TextureCompressionEtc2 = result.TextureCompressionEtc2;
        output.KhrSwapchainMaintenance1 = result.KhrSwapchainMaintenance1;
        output.FormatFeatureFlags2 = result.FormatFeatureFlags2;
        output.Maintenance4 = result.Maintenance4;
        output.DynamicRendering = result.DynamicRendering;
        output.SwapchainMaintenance1 = result.SwapchainMaintenance1;
        output.ShaderInt64 = result.ShaderInt64;
        output.StorageImageReadWithoutFormat = result.StorageImageReadWithoutFormat;
        output.StorageImageArrayNonUniformIndexing = result.StorageImageArrayNonUniformIndexing;
        output.Vulkan12Properties = result.Vulkan12Properties;
        output.DeviceName = result.DeviceName;
        output.MissingExtensions = result.MissingExtensions;
        return Error.None;
    }

    internal static Vk.VkFormatFeatureFlags2 OptimalFormatFeatures(Vk.VkInstanceApi api, Vk.VkPhysicalDevice physicalDevice, Format format,
        bool hasFormatFeatureFlags2)
    {
        if (!hasFormatFeatureFlags2)
        {
            Vk.VkFormatProperties2 legacyProperties = new();
            api.vkGetPhysicalDeviceFormatProperties2(physicalDevice, Backend.ToVk(format), &legacyProperties);
            return (Vk.VkFormatFeatureFlags2)(ulong)legacyProperties.formatProperties.optimalTilingFeatures;
        }
        Vk.VkFormatProperties3 properties3 = new();
        Vk.VkFormatProperties2 properties2 = new() { pNext = &properties3 };
        api.vkGetPhysicalDeviceFormatProperties2(physicalDevice, Backend.ToVk(format), &properties2);
        return properties3.optimalTilingFeatures;
    }

    internal static Vk.VkMemoryRequirements BufferMemoryRequirements(VulkanCompactDevice device, Vk.VkBufferUsageFlags usage)
    {
        fixed (uint* queueFamilies = device.QueueFamilies)
        {
            Vk.VkBufferCreateInfo bufferInfo = new()
            {
                size = 1,
                usage = usage,
                sharingMode = device.QueueFamilyCount > 1 ? Vk.VkSharingMode.Concurrent : Vk.VkSharingMode.Exclusive,
                queueFamilyIndexCount = device.QueueFamilyCount,
                pQueueFamilyIndices = queueFamilies,
            };
            if (!device.Maintenance4)
            {
                Backend.CheckVk(device.Api.vkCreateBuffer(&bufferInfo, null, out Vk.VkBuffer buffer), "vkCreateBuffer (requirements)");
                try
                {
                    device.Api.vkGetBufferMemoryRequirements(buffer, out Vk.VkMemoryRequirements legacyRequirements);
                    return legacyRequirements;
                }
                finally
                {
                    device.Api.vkDestroyBuffer(buffer, null);
                }
            }
            Vk.VkDeviceBufferMemoryRequirements requirementsInfo = new() { pCreateInfo = &bufferInfo };
            Vk.VkMemoryRequirements2 requirements = new();
            device.Dispatch.GetDeviceBufferMemoryRequirements(device.VkDevice, &requirementsInfo, &requirements);
            return requirements.memoryRequirements;
        }
    }

    internal static bool SupportsGpuHeapMemory(VulkanCompactDevice device)
    {
        Vk.VkMemoryRequirements ordinary = BufferMemoryRequirements(device, UniversalBufferUsage);
        return device.FindMemoryType(ordinary.memoryTypeBits, CpuVisibleMemoryProperties, 0, ordinary.size, out _) &&
               device.FindMemoryType(ordinary.memoryTypeBits, Vk.VkMemoryPropertyFlags.DeviceLocal, 0, ordinary.size, out _,
                   Vk.VkMemoryPropertyFlags.HostVisible);
    }

    private static bool FitsImageFormatProperties(in Vk.VkImageCreateInfo imageInfo, in Vk.VkImageFormatProperties properties) =>
        imageInfo.extent.width <= properties.maxExtent.width &&
        imageInfo.extent.height <= properties.maxExtent.height &&
        imageInfo.extent.depth <= properties.maxExtent.depth &&
        imageInfo.mipLevels <= properties.maxMipLevels &&
        imageInfo.arrayLayers <= properties.maxArrayLayers &&
        (properties.sampleCounts & imageInfo.samples) == imageInfo.samples;

    internal static bool SupportsImageCreateInfo(VulkanCompactDevice device, in Vk.VkImageCreateInfo imageInfo,
                                                 out Vk.VkImageFormatProperties propertiesOutput, bool initializing = false)
    {
        Vk.VkPhysicalDeviceImageFormatInfo2 formatInfo = new()
        {
            format = imageInfo.format,
            type = imageInfo.imageType,
            tiling = imageInfo.tiling,
            usage = imageInfo.usage,
            flags = imageInfo.flags,
        };
        Vk.VkImageFormatProperties2 properties = new();
        Vk.VkResult result = device.InstanceApi.vkGetPhysicalDeviceImageFormatProperties2(device.PhysicalDevice, &formatInfo, &properties);
        propertiesOutput = properties.imageFormatProperties;
        if (result == Vk.VkResult.ErrorFormatNotSupported)
            return false;
        if (initializing)
            Backend.CheckVk(result, "vkGetPhysicalDeviceImageFormatProperties2");
        else if (Backend.ErrorFromVk(result, "vkGetPhysicalDeviceImageFormatProperties2") != Error.None)
            return false;
        return FitsImageFormatProperties(in imageInfo, in properties.imageFormatProperties);
    }

    internal static Vk.VkMemoryRequirements ImageMemoryRequirements(VulkanCompactDevice device, Vk.VkImageCreateInfo* imageInfo)
    {
        if (!device.Maintenance4)
        {
            Backend.CheckVk(device.Api.vkCreateImage(imageInfo, null, out Vk.VkImage image), "vkCreateImage (requirements)");
            try
            {
                Vk.VkMemoryRequirements legacyRequirements = default;
                device.Dispatch.GetImageMemoryRequirements(device.VkDevice, image, &legacyRequirements);
                return legacyRequirements;
            }
            finally
            {
                device.Api.vkDestroyImage(image, null);
            }
        }
        Vk.VkDeviceImageMemoryRequirements requirementsInfo = new() { pCreateInfo = imageInfo };
        Vk.VkMemoryRequirements2 requirements = new();
        device.Dispatch.GetDeviceImageMemoryRequirements(device.VkDevice, &requirementsInfo, &requirements);
        return requirements.memoryRequirements;
    }

    private static void IncludeTextureHeapAlignment(VulkanCompactDevice device, in Vk.VkMemoryRequirements requirements)
    {
        if (requirements.alignment > device.TextureHeapAlignment)
            device.TextureHeapAlignment = requirements.alignment;
    }

    internal static bool SelectTextureMemoryType(VulkanCompactDevice device)
    {
        Vk.VkFormatFeatureFlags2 colorFeatures = device.FormatFeatures[(int)Format.Rgba8Unorm];
        if ((colorFeatures & Vk.VkFormatFeatureFlags2.SampledImage) == 0)
            return false;
        uint probe2dSize = device.PhysicalProperties.limits.maxImageDimension2D < 2048
            ? device.PhysicalProperties.limits.maxImageDimension2D
            : 2048;
        Vk.VkImageUsageFlags colorUsage = Vk.VkImageUsageFlags.Sampled;
        if ((colorFeatures & Vk.VkFormatFeatureFlags2.ColorAttachment) != 0)
            colorUsage |= Vk.VkImageUsageFlags.ColorAttachment;
        uint memoryTypeBits;
        fixed (uint* queueFamilies = device.QueueFamilies)
        {
            Vk.VkImageCreateInfo imageInfo = new()
            {
                imageType = Vk.VkImageType.Image2D,
                format = Vk.VkFormat.R8G8B8A8Unorm,
                extent = new Vk.VkExtent3D(probe2dSize, probe2dSize, 1),
                mipLevels = 1,
                arrayLayers = 1,
                samples = Vk.VkSampleCountFlags.Count1,
                tiling = Vk.VkImageTiling.Optimal,
                usage = colorUsage,
                sharingMode = device.QueueFamilyCount > 1 ? Vk.VkSharingMode.Concurrent : Vk.VkSharingMode.Exclusive,
                queueFamilyIndexCount = device.QueueFamilyCount,
                pQueueFamilyIndices = queueFamilies,
                initialLayout = Vk.VkImageLayout.Undefined,
            };
            if (!SupportsImageCreateInfo(device, in imageInfo, out _, initializing: true))
            {
                imageInfo.usage = Vk.VkImageUsageFlags.Sampled;
                if (!SupportsImageCreateInfo(device, in imageInfo, out _, initializing: true))
                    return false;
            }
            Vk.VkMemoryRequirements colorRequirements = ImageMemoryRequirements(device, &imageInfo);
            memoryTypeBits = colorRequirements.memoryTypeBits;
            IncludeTextureHeapAlignment(device, in colorRequirements);

            const TextureUsage broadTextureUsage = TextureUsage.Sampled | TextureUsage.Storage | TextureUsage.TransferDestination;
            Vk.VkFormatFeatureFlags2 broadFeatures = device.FormatFeatures[(int)Format.Rgba32Float];
            Vk.VkFormatFeatureFlags2 broadRequiredFeatures = device.RequiredFormatFeatures(broadTextureUsage);
            if ((broadFeatures & broadRequiredFeatures) == broadRequiredFeatures)
            {
                uint probe3dSize = device.PhysicalProperties.limits.maxImageDimension3D < 2048
                    ? device.PhysicalProperties.limits.maxImageDimension3D
                    : 2048;
                imageInfo.imageType = Vk.VkImageType.Image3D;
                imageInfo.format = Vk.VkFormat.R32G32B32A32Sfloat;
                imageInfo.extent = new Vk.VkExtent3D(probe3dSize, probe3dSize, probe3dSize < 4 ? probe3dSize : 4);
                imageInfo.mipLevels = 32u - (uint)BitOperations.LeadingZeroCount(probe3dSize);
                imageInfo.usage = Vk.VkImageUsageFlags.Sampled | Vk.VkImageUsageFlags.Storage | Vk.VkImageUsageFlags.TransferDst;
                if (SupportsImageCreateInfo(device, in imageInfo, out _, initializing: true))
                {
                    Vk.VkMemoryRequirements broadRequirements = ImageMemoryRequirements(device, &imageInfo);
                    IncludeTextureHeapAlignment(device, in broadRequirements);
                }
            }

            Format[] depthStencilFormats =
            [
                Format.D16Unorm, Format.D24UnormS8Uint, Format.D32Float, Format.S8Uint, Format.D32FloatS8Uint,
            ];
            Vk.VkFormatFeatureFlags2 storageFeatures = device.RequiredFormatFeatures(TextureUsage.Storage);
            foreach (Format format in depthStencilFormats)
            {
                Vk.VkFormatFeatureFlags2 features = device.FormatFeatures[(int)format];
                bool combined = Backend.HasDepthAspect(format) && Backend.HasStencilAspect(format);
                Vk.VkImageUsageFlags compatibilityUsage = 0;
                if ((features & Vk.VkFormatFeatureFlags2.SampledImage) != 0) compatibilityUsage = Vk.VkImageUsageFlags.Sampled;
                else if ((features & Vk.VkFormatFeatureFlags2.DepthStencilAttachment) != 0) compatibilityUsage = Vk.VkImageUsageFlags.DepthStencilAttachment;
                else if ((features & storageFeatures) == storageFeatures) compatibilityUsage = Vk.VkImageUsageFlags.Storage;
                else if (!combined && (features & Vk.VkFormatFeatureFlags2.TransferSrc) != 0) compatibilityUsage = Vk.VkImageUsageFlags.TransferSrc;
                else if (!combined && (features & Vk.VkFormatFeatureFlags2.TransferDst) != 0) compatibilityUsage = Vk.VkImageUsageFlags.TransferDst;
                if (compatibilityUsage == 0)
                    continue;

                imageInfo.imageType = Vk.VkImageType.Image2D;
                imageInfo.format = Backend.ToVk(format);
                imageInfo.extent = new Vk.VkExtent3D(1, 1, 1);
                imageInfo.mipLevels = 1;
                imageInfo.usage = compatibilityUsage;
                if (!SupportsImageCreateInfo(device, in imageInfo, out Vk.VkImageFormatProperties compatibilityProperties, initializing: true))
                    continue;

                imageInfo.extent = new Vk.VkExtent3D(512, 512, 1);
                if ((features & Vk.VkFormatFeatureFlags2.SampledImage) != 0 && (features & Vk.VkFormatFeatureFlags2.DepthStencilAttachment) != 0)
                    imageInfo.usage = Vk.VkImageUsageFlags.Sampled | Vk.VkImageUsageFlags.DepthStencilAttachment;

                bool supported = imageInfo.usage == compatibilityUsage
                    ? FitsImageFormatProperties(in imageInfo, in compatibilityProperties)
                    : SupportsImageCreateInfo(device, in imageInfo, out _, initializing: true);
                if (!supported && imageInfo.usage != compatibilityUsage)
                {
                    imageInfo.usage = compatibilityUsage;
                    supported = FitsImageFormatProperties(in imageInfo, in compatibilityProperties);
                }
                if (!supported)
                {
                    imageInfo.extent = new Vk.VkExtent3D(1, 1, 1);
                    imageInfo.usage = compatibilityUsage;
                }

                Vk.VkMemoryRequirements requirements = ImageMemoryRequirements(device, &imageInfo);
                memoryTypeBits &= requirements.memoryTypeBits;
                IncludeTextureHeapAlignment(device, in requirements);
            }
        }
        if (!device.FindMemoryType(memoryTypeBits, Vk.VkMemoryPropertyFlags.DeviceLocal, 0, 1, out device.TextureMemoryType,
                Vk.VkMemoryPropertyFlags.HostVisible))
        {
            return false;
        }
        device.TextureMemoryTypeValid = true;
        return true;
    }
}
