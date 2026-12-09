// Vulkan Compact device initialization, format support queries, timeline semaphores, and heap teardown.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Vk = Vulkan;
using static global::Alco.Graphics.LowLevel.VulkanCompactBackend;
using static Vulkan.Vulkan;

using Alco.Graphics.Slang;

namespace Alco.Graphics.LowLevel;

internal sealed unsafe partial class VulkanCompactDevice
{
    private void Initialize(DeviceDesc desc)
    {
        Debug.Assert(desc.DesiredQueueCount != 0, "createDevice requires at least one queue");
        Vk.VkVersion requiredVersion = Vk.VkVersion.Version_1_2;

        Backend.CheckVk(Vk.Vulkan.EnsureInitialized(), "vkInitialize");

        uint loaderVersion = Vk.VkVersion.Version_1_0;
        if (Vk.Vulkan.vkEnumerateInstanceVersion_ptr != default)
            Backend.CheckVk(Vk.Vulkan.vkEnumerateInstanceVersion(&loaderVersion), "vkEnumerateInstanceVersion");
        if (new Vk.VkVersion(loaderVersion) < requiredVersion)
        {
            throw Backend.VkCreationFailure(Error.Unsupported,
                $"Vulkan {requiredVersion.Major}.{requiredVersion.Minor} or newer is required. Update the graphics driver.");
        }

        TimestampQueryCount = desc.TimestampQueryCount;
        PresentationEnabled = !desc.Headless;
        bool initialized = false;
        try
        {
            Initialize(this, desc, requiredVersion);
            initialized = true;
        }
        finally
        {
            if (!initialized) Destroy();
        }
    }

    private static void Initialize(VulkanCompactDevice device, DeviceDesc desc, Vk.VkVersion requiredVersion)
    {
        bool presentation = device.PresentationEnabled;
        Vk.VkExtensionProperties[] instanceExtensions = new Vk.VkExtensionProperties[Backend.MaxInstanceExtensions];
        uint instanceExtensionCount = EnumerateInstanceExtensions(instanceExtensions);
        ReadOnlySpan<Vk.VkExtensionProperties> instanceAvailable = instanceExtensions.AsSpan(0, (int)instanceExtensionCount);

        device.SwapchainColorSpaceEnabled = presentation && Backend.HasName(instanceAvailable, VK_EXT_SWAPCHAIN_COLOR_SPACE_EXTENSION_NAME);
        device.Win32SurfaceEnabled = presentation && OperatingSystem.IsWindows() && Backend.HasName(instanceAvailable, VK_KHR_WIN32_SURFACE_EXTENSION_NAME);
        device.XlibSurfaceEnabled = presentation && OperatingSystem.IsLinux() && Backend.HasName(instanceAvailable, VK_KHR_XLIB_SURFACE_EXTENSION_NAME);
        device.XcbSurfaceEnabled = presentation && OperatingSystem.IsLinux() && Backend.HasName(instanceAvailable, VK_KHR_XCB_SURFACE_EXTENSION_NAME);
        device.WaylandSurfaceEnabled = presentation && OperatingSystem.IsLinux() && Backend.HasName(instanceAvailable, VK_KHR_WAYLAND_SURFACE_EXTENSION_NAME);
        bool khrSurfaceMaintenance1 = presentation && Backend.HasName(instanceAvailable, VK_KHR_SURFACE_MAINTENANCE_1_EXTENSION_NAME);
        bool extSurfaceMaintenance1 = presentation && Backend.HasName(instanceAvailable, VK_EXT_SURFACE_MAINTENANCE_1_EXTENSION_NAME);
        bool hasGetSurfaceCapabilities2 = presentation && Backend.HasName(instanceAvailable, VK_KHR_GET_SURFACE_CAPABILITIES_2_EXTENSION_NAME);
        if (!hasGetSurfaceCapabilities2)
        {
            khrSurfaceMaintenance1 = false;
            extSurfaceMaintenance1 = false;
        }
        if (presentation)
        {
            List<string> missing = new();
            Backend.NoteMissingExtension(instanceAvailable, VK_KHR_SURFACE_EXTENSION_NAME, missing);
            if (OperatingSystem.IsWindows() && !device.Win32SurfaceEnabled)
                missing.Add("VK_KHR_win32_surface");
            if (!device.Win32SurfaceEnabled && !device.XlibSurfaceEnabled && !device.XcbSurfaceEnabled && !device.WaylandSurfaceEnabled)
                missing.Add("a supported Win32, Xlib, Xcb, or Wayland surface extension");
            if (khrSurfaceMaintenance1 || extSurfaceMaintenance1)
                Backend.NoteMissingExtension(instanceAvailable, VK_KHR_GET_SURFACE_CAPABILITIES_2_EXTENSION_NAME, missing);
            if (missing.Count != 0)
            {
                StringBuilder message = new("Cannot initialize Vulkan presentation.");
                AppendCapabilityDiagnostic(ref message, "Vulkan instance", missing.ToArray());
                throw Backend.VkCreationFailure(Error.Unsupported, message.ToString());
            }
        }

        bool debugUtilsAvailable = Backend.HasName(instanceAvailable, VK_EXT_DEBUG_UTILS_EXTENSION_NAME);
#if DEBUG
        Vk.VkLayerProperties[] layers = new Vk.VkLayerProperties[Backend.MaxInstanceLayers];
        uint layerCount = EnumerateInstanceLayers(layers);
        ReadOnlySpan<Vk.VkLayerProperties> layerAvailable = layers.AsSpan(0, (int)layerCount);
        bool validationAvailable = Environment.GetEnvironmentVariable("ALCO_GRAPHICS_VALIDATION") == "1" &&
                                   Backend.HasLayerName(layerAvailable, "VK_LAYER_KHRONOS_validation"u8);
#endif

        byte* nameStorage = stackalloc byte[(int)(12 * VK_MAX_EXTENSION_NAME_SIZE)];
        byte** enabledInstanceExtensions = stackalloc byte*[12];
        int instanceNameCursor = 0;
        uint enabledInstanceExtensionCount = 0;
        if (debugUtilsAvailable)
            enabledInstanceExtensions[enabledInstanceExtensionCount++] =
                Backend.CopyExtensionName(VK_EXT_DEBUG_UTILS_EXTENSION_NAME, nameStorage, ref instanceNameCursor);
        if (presentation)
        {
            if (device.SwapchainColorSpaceEnabled)
                enabledInstanceExtensions[enabledInstanceExtensionCount++] =
                    Backend.CopyExtensionName(VK_EXT_SWAPCHAIN_COLOR_SPACE_EXTENSION_NAME, nameStorage, ref instanceNameCursor);
            enabledInstanceExtensions[enabledInstanceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_SURFACE_EXTENSION_NAME, nameStorage, ref instanceNameCursor);
            if (device.Win32SurfaceEnabled)
                enabledInstanceExtensions[enabledInstanceExtensionCount++] =
                    Backend.CopyExtensionName(VK_KHR_WIN32_SURFACE_EXTENSION_NAME, nameStorage, ref instanceNameCursor);
            if (device.XlibSurfaceEnabled)
                enabledInstanceExtensions[enabledInstanceExtensionCount++] =
                    Backend.CopyExtensionName(VK_KHR_XLIB_SURFACE_EXTENSION_NAME, nameStorage, ref instanceNameCursor);
            if (device.XcbSurfaceEnabled)
                enabledInstanceExtensions[enabledInstanceExtensionCount++] =
                    Backend.CopyExtensionName(VK_KHR_XCB_SURFACE_EXTENSION_NAME, nameStorage, ref instanceNameCursor);
            if (device.WaylandSurfaceEnabled)
                enabledInstanceExtensions[enabledInstanceExtensionCount++] =
                    Backend.CopyExtensionName(VK_KHR_WAYLAND_SURFACE_EXTENSION_NAME, nameStorage, ref instanceNameCursor);
            if (hasGetSurfaceCapabilities2)
                enabledInstanceExtensions[enabledInstanceExtensionCount++] =
                    Backend.CopyExtensionName(VK_KHR_GET_SURFACE_CAPABILITIES_2_EXTENSION_NAME, nameStorage, ref instanceNameCursor);
            if (khrSurfaceMaintenance1)
                enabledInstanceExtensions[enabledInstanceExtensionCount++] =
                    Backend.CopyExtensionName(VK_KHR_SURFACE_MAINTENANCE_1_EXTENSION_NAME, nameStorage, ref instanceNameCursor);
            if (extSurfaceMaintenance1)
                enabledInstanceExtensions[enabledInstanceExtensionCount++] =
                    Backend.CopyExtensionName(VK_EXT_SURFACE_MAINTENANCE_1_EXTENSION_NAME, nameStorage, ref instanceNameCursor);
        }

        byte* applicationName = Backend.utf8("Alco application", stackalloc byte[64]);
        byte* engineName = Backend.utf8("Alco.Graphics", stackalloc byte[32]);
        Vk.VkApplicationInfo appInfo = new()
        {
            pApplicationName = applicationName,
            pEngineName = engineName,
            apiVersion = requiredVersion,
        };
        byte** enabledLayers = null;
#if DEBUG
        byte* validationLayer = Backend.utf8("VK_LAYER_KHRONOS_validation", stackalloc byte[64]);
        if (validationAvailable)
            enabledLayers = &validationLayer;
#endif
        Vk.VkInstanceCreateInfo instanceInfo = new()
        {
            pApplicationInfo = &appInfo,
            enabledLayerCount = enabledLayers != null ? 1u : 0u,
            ppEnabledLayerNames = enabledLayers,
            enabledExtensionCount = enabledInstanceExtensionCount,
            ppEnabledExtensionNames = enabledInstanceExtensions,
        };
        Backend.CheckVk(Vk.Vulkan.vkCreateInstance(&instanceInfo, null, out device.Instance), "vkCreateInstance");
        device.InstanceCreated = true;
        device.InstanceApi = Vk.Vulkan.GetApi(device.Instance);
        device.DebugMarkers = debugUtilsAvailable;

#if DEBUG
        if (debugUtilsAvailable)
        {
            if (device.InstanceApi.vkCreateDebugUtilsMessengerEXT_ptr == default || device.InstanceApi.vkDestroyDebugUtilsMessengerEXT_ptr == default)
                throw Backend.VkCreationFailure(Error.DriverError, "The graphics driver did not provide the enabled Vulkan debug messenger commands.");
            Vk.VkDebugUtilsMessengerCreateInfoEXT debugInfo = new()
            {
                messageSeverity = Vk.VkDebugUtilsMessageSeverityFlagsEXT.Warning | Vk.VkDebugUtilsMessageSeverityFlagsEXT.Error,
                messageType = Vk.VkDebugUtilsMessageTypeFlagsEXT.General | Vk.VkDebugUtilsMessageTypeFlagsEXT.Validation |
                              Vk.VkDebugUtilsMessageTypeFlagsEXT.Performance,
                pfnUserCallback = &DebugCallback,
            };
            Backend.CheckVk(device.InstanceApi.vkCreateDebugUtilsMessengerEXT(&debugInfo, null, out Vk.VkDebugUtilsMessengerEXT messenger),
                "vkCreateDebugUtilsMessengerEXT");
            device.DebugMessenger = messenger;
            device.DebugMessengerCreated = true;
        }
#endif

        Vk.VkPhysicalDevice[] physicalDevices = new Vk.VkPhysicalDevice[Backend.MaxPhysicalDevices];
        uint physicalDeviceCount;
        fixed (Vk.VkPhysicalDevice* pointer = physicalDevices)
        {
            physicalDeviceCount = (uint)physicalDevices.Length;
            Vk.VkResult result = device.InstanceApi.vkEnumeratePhysicalDevices(&physicalDeviceCount, pointer);
            if (result == Vk.VkResult.Incomplete)
                throw Backend.VkCreationFailure(Error.Unsupported, "The Vulkan physical device list exceeds the supported capacity.");
            Backend.CheckVk(result, "vkEnumeratePhysicalDevices");
        }

        VulkanCompactCandidate? selected = null;
        StringBuilder candidateDiagnostics = new("No compatible GPU found.");
        for (uint index = 0; index < physicalDeviceCount; ++index)
        {
            Vk.VkPhysicalDevice physicalDevice = physicalDevices[index];
            VulkanCompactCandidate candidate = new();
            Error error = InspectCandidate(device.InstanceApi, physicalDevice, khrSurfaceMaintenance1, extSurfaceMaintenance1, desc, candidate);
            if (error == Error.Unsupported)
            {
                string name = candidate.DeviceName.Length != 0
                    ? candidate.DeviceName
                    : Backend.PhysicalDeviceName(device.InstanceApi, physicalDevice);
                AppendCapabilityDiagnostic(ref candidateDiagnostics, name, candidate.MissingExtensions);
                continue;
            }
            Debug.Assert(error == Error.None);
            if (selected == null || candidate.Properties.deviceType == Vk.VkPhysicalDeviceType.DiscreteGpu)
                selected = candidate;
            if (candidate.Properties.deviceType == Vk.VkPhysicalDeviceType.DiscreteGpu)
                break;
        }
        if (selected == null)
            throw Backend.VkCreationFailure(Error.Unsupported, candidateDiagnostics.ToString());

        device.PhysicalDevice = selected.PhysicalDevice;
        device.PhysicalProperties = selected.Properties;
        device.Vulkan12Properties = selected.Vulkan12Properties;
        device.MaxTimelineValueDifference = selected.Vulkan12Properties.maxTimelineSemaphoreValueDifference;
        device.MemoryProperties = selected.MemoryProperties;
        device.KhrSwapchainMaintenance1 = selected.KhrSwapchainMaintenance1;
        device.FormatFeatureFlags2 = selected.FormatFeatureFlags2;
        device.Maintenance4 = selected.Maintenance4;
        device.DynamicRendering = selected.DynamicRendering;
        device.SwapchainMaintenance1 = selected.SwapchainMaintenance1;
        device.ShaderInt64 = selected.ShaderInt64;
        device.StorageImageReadWithoutFormat = selected.StorageImageReadWithoutFormat;
        device.StorageImageArrayNonUniformIndexing = selected.StorageImageArrayNonUniformIndexing;
        for (int value = 0; value < Backend.FormatCount; ++value)
            device.FormatFeatures[value] = OptimalFormatFeatures(device.InstanceApi, device.PhysicalDevice, (Format)value, device.FormatFeatureFlags2);

        Vk.VkPhysicalDeviceFeatures2 enabledFeatures = new();
        Vk.VkPhysicalDeviceVulkan11Features enabledVulkan11 = new();
        Vk.VkPhysicalDeviceVulkan12Features enabledVulkan12 = new();
        Vk.VkPhysicalDeviceSynchronization2Features synchronization2 = new() { synchronization2 = true };
        Vk.VkPhysicalDeviceDynamicRenderingFeatures dynamicRendering = new() { dynamicRendering = true };
        Vk.VkPhysicalDeviceMaintenance4Features maintenance4 = new() { maintenance4 = true };
        Vk.VkPhysicalDeviceExtendedDynamicStateFeaturesEXT extendedDynamicState = new() { extendedDynamicState = true };
        Vk.VkPhysicalDeviceSwapchainMaintenance1FeaturesKHR enabledSwapchainMaintenance1 = new() { swapchainMaintenance1 = true };
        void* compactTail = (presentation && selected.SwapchainMaintenance1) ? &enabledSwapchainMaintenance1 : null;
        if (selected.Maintenance4)
        {
            maintenance4.pNext = compactTail;
            compactTail = &maintenance4;
        }
        if (selected.DynamicRendering)
        {
            dynamicRendering.pNext = compactTail;
            compactTail = &dynamicRendering;
        }
        extendedDynamicState.pNext = compactTail;
        synchronization2.pNext = &extendedDynamicState;
        enabledVulkan12.pNext = &synchronization2;
        enabledVulkan11.pNext = &enabledVulkan12;
        enabledFeatures.pNext = &enabledVulkan11;

        enabledFeatures.features.shaderSampledImageArrayDynamicIndexing = true;
        enabledFeatures.features.shaderStorageImageArrayDynamicIndexing = true;
        enabledVulkan12.descriptorIndexing = true;
        enabledVulkan12.runtimeDescriptorArray = true;
        enabledVulkan12.shaderSampledImageArrayNonUniformIndexing = true;
        enabledVulkan12.shaderStorageImageArrayNonUniformIndexing = selected.StorageImageArrayNonUniformIndexing;
        enabledVulkan12.descriptorBindingSampledImageUpdateAfterBind = true;
        enabledVulkan12.descriptorBindingStorageImageUpdateAfterBind = true;
        enabledVulkan12.descriptorBindingPartiallyBound = true;
        enabledVulkan12.descriptorBindingUpdateUnusedWhilePending = true;
        enabledVulkan12.descriptorBindingVariableDescriptorCount = true;

        device.TextureCompressionEtc2 = selected.TextureCompressionEtc2;
        enabledFeatures.features.imageCubeArray = selected.ImageCubeArray;
        enabledFeatures.features.samplerAnisotropy = true;
        enabledFeatures.features.shaderInt64 = selected.ShaderInt64;
        enabledFeatures.features.depthBiasClamp = true;
        enabledFeatures.features.fillModeNonSolid = true;
        enabledFeatures.features.independentBlend = true;
        enabledFeatures.features.textureCompressionBC = selected.TextureCompressionBc;
        enabledFeatures.features.textureCompressionASTC_LDR = selected.TextureCompressionAstc;
        enabledFeatures.features.textureCompressionETC2 = selected.TextureCompressionEtc2;
        enabledFeatures.features.fragmentStoresAndAtomics = true;
        enabledFeatures.features.vertexPipelineStoresAndAtomics = true;
        enabledFeatures.features.shaderStorageImageReadWithoutFormat = selected.StorageImageReadWithoutFormat;
        enabledFeatures.features.shaderStorageImageWriteWithoutFormat = true;
        enabledFeatures.features.shaderStorageImageExtendedFormats = !selected.StorageImageReadWithoutFormat;
        enabledFeatures.features.multiDrawIndirect = true;
        enabledFeatures.features.drawIndirectFirstInstance = true;
        enabledVulkan11.shaderDrawParameters = true;
        enabledVulkan12.scalarBlockLayout = true;
        enabledVulkan12.timelineSemaphore = true;
        enabledVulkan12.hostQueryReset = selected.Timestamps[0] || selected.Timestamps[1] || selected.Timestamps[2];
        enabledVulkan12.bufferDeviceAddress = true;

        uint[] requestedCounts = [desc.DesiredQueueCount, desc.DesiredComputeQueueCount, desc.DesiredCopyQueueCount];
        uint[] queueCounts = new uint[Backend.QueueTypeCount];
        for (uint type = 0; type < Backend.QueueTypeCount; ++type)
        {
            queueCounts[type] = requestedCounts[type] < selected.QueueCounts[type] ? requestedCounts[type] : selected.QueueCounts[type];
            device.QueueCount += queueCounts[type];
        }
        device.Queues = new VulkanCompactQueue[device.QueueCount];
        for (uint index = 0; index < device.QueueCount; ++index)
            device.Queues[index] = new VulkanCompactQueue();
        float* queuePriorities = stackalloc float[(int)device.QueueCount];
        for (uint index = 0; index < device.QueueCount; ++index)
            queuePriorities[index] = 1.0f;
        Vk.VkDeviceQueueCreateInfo* queueInfos = stackalloc Vk.VkDeviceQueueCreateInfo[(int)Backend.QueueTypeCount];
        uint firstQueue = 0;
        for (uint type = 0; type < Backend.QueueTypeCount; ++type)
        {
            if (queueCounts[type] == 0) continue;
            device.QueueFamilies[device.QueueFamilyCount] = selected.QueueFamilies[type];
            queueInfos[device.QueueFamilyCount++] = new Vk.VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = selected.QueueFamilies[type],
                queueCount = queueCounts[type],
                pQueuePriorities = queuePriorities + firstQueue,
            };
            firstQueue += queueCounts[type];
        }

        const int maxDeviceExtensionCount = 12;
        byte* deviceNameStorage = stackalloc byte[(int)(maxDeviceExtensionCount * VK_MAX_EXTENSION_NAME_SIZE)];
        byte** enabledDeviceExtensions = stackalloc byte*[maxDeviceExtensionCount];
        int deviceNameCursor = 0;
        uint enabledDeviceExtensionCount = 0;
        enabledDeviceExtensions[enabledDeviceExtensionCount++] =
            Backend.CopyExtensionName(VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        if (selected.DynamicRendering)
            enabledDeviceExtensions[enabledDeviceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_DYNAMIC_RENDERING_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        enabledDeviceExtensions[enabledDeviceExtensionCount++] =
            Backend.CopyExtensionName(VK_KHR_COPY_COMMANDS_2_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        if (selected.Maintenance4)
            enabledDeviceExtensions[enabledDeviceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_MAINTENANCE_4_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        if (selected.FormatFeatureFlags2)
            enabledDeviceExtensions[enabledDeviceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_FORMAT_FEATURE_FLAGS_2_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        enabledDeviceExtensions[enabledDeviceExtensionCount++] =
            Backend.CopyExtensionName(VK_EXT_EXTENDED_DYNAMIC_STATE_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        if (presentation)
        {
            enabledDeviceExtensions[enabledDeviceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_SWAPCHAIN_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
            if (selected.SwapchainMaintenance1)
                enabledDeviceExtensions[enabledDeviceExtensionCount++] = Backend.CopyExtensionName(
                    selected.KhrSwapchainMaintenance1 ? VK_KHR_SWAPCHAIN_MAINTENANCE_1_EXTENSION_NAME : VK_EXT_SWAPCHAIN_MAINTENANCE_1_EXTENSION_NAME,
                    deviceNameStorage, ref deviceNameCursor);
        }

        Vk.VkDeviceCreateInfo deviceInfo = new()
        {
            pNext = &enabledFeatures,
            queueCreateInfoCount = device.QueueFamilyCount,
            pQueueCreateInfos = queueInfos,
            enabledExtensionCount = enabledDeviceExtensionCount,
            ppEnabledExtensionNames = enabledDeviceExtensions,
        };
        Backend.CheckVk(device.InstanceApi.vkCreateDevice(device.PhysicalDevice, &deviceInfo, null, out device.VkDevice), "vkCreateDevice");
        device.DeviceCreated = true;
        device.Api = Vk.Vulkan.GetApi(device.Instance, device.VkDevice);
        device.Dispatch = new VulkanCompactDispatch(device.InstanceApi, device.VkDevice, device.Api,
            device.DynamicRendering, device.Maintenance4, presentation && !device.SwapchainMaintenance1);
        if (!device.DynamicRendering)
            device.RenderPassCache = new VulkanCompactRenderPassCache(device);
        uint firstCreatedQueue = 0;
        for (uint type = 0; type < Backend.QueueTypeCount; ++type)
        {
            for (uint index = 0; index < queueCounts[type]; ++index)
            {
                VulkanCompactQueue queue = device.Queues[firstCreatedQueue++];
                queue.FamilyIndex = selected.QueueFamilies[type];
                queue.Timestamps = selected.Timestamps[type];
                device.Api.vkGetDeviceQueue(queue.FamilyIndex, index, out queue.Handle);
            }
        }
        if (!SupportsGpuHeapMemory(device) || !SelectTextureMemoryType(device))
            throw Backend.VkCreationFailure(Error.Unsupported, "Required Vulkan device, memory, or display capabilities are unavailable.");

        if (presentation && (device.Api.vkCreateSwapchainKHR_ptr == default || device.Api.vkAcquireNextImageKHR_ptr == default ||
            device.Api.vkQueuePresentKHR_ptr == default || (selected.SwapchainMaintenance1 && (selected.KhrSwapchainMaintenance1
                ? device.Api.vkReleaseSwapchainImagesKHR_ptr == default : device.Api.vkReleaseSwapchainImagesEXT_ptr == default))))
        {
            throw Backend.VkCreationFailure(Error.DriverError, "The graphics driver did not provide the enabled Vulkan presentation commands.");
        }

        device.InitializePipelineCache(desc.PipelineCacheDirectory);

        device.BufferViewTable = device.CreateBackingBuffer(BufferViewSlots.Capacity * sizeof(ulong),
            Vk.VkBufferUsageFlags.ShaderDeviceAddress | Vk.VkBufferUsageFlags.StorageBuffer, CpuVisibleMemoryProperties, 0);
        NativeMemory.Clear(device.BufferViewTable.Mapped, BufferViewSlots.Capacity * sizeof(ulong));
        device.BufferViews = new BufferViewSlots((ulong*)device.BufferViewTable.Mapped);

        fixed (byte* namePointer = device.PhysicalProperties.deviceName)
        {
            device.Capabilities = new DeviceCaps
            {
                DeviceName = Backend.ReadVkString(namePointer),
                QueueCount = device.QueueCount,
                GeneralQueueCount = queueCounts[0],
                ComputeQueueCount = queueCounts[1],
                CopyQueueCount = queueCounts[2],
                CopyTextureGranularity = selected.CopyTextureGranularity,
                MaxPushDataSize = uint.MaxValue,
                TextureHeapAlignment = device.TextureHeapAlignment,
                TimestampPeriodNs = selected.Properties.limits.timestampPeriod,
                SubTexelPrecisionBits = selected.Properties.limits.subTexelPrecisionBits,
                TextureCompressionBc = selected.TextureCompressionBc,
                TextureCompressionAstc = selected.TextureCompressionAstc,
                StorageInputOutput16 = false,
                IndirectMeshDraw = false,
                MaxIndirectDrawCount = device.PhysicalProperties.limits.maxDrawIndirectCount,
                InlineRayQuery = false,
                AccelerationStructureUpdate = false,
                AccelerationStructureCompaction = false,
            };
        }
        device.ShaderBindingStarted = true;
        device.InitializeShaderBinding();
    }

    /// <summary>Returns whether textures of the given format and usage can be created.</summary>
    /// <param name="format">The texture format.</param>
    /// <param name="usage">The required texture usage.</param>
    /// <returns>Whether the requested textures are supported.</returns>
    public override bool SupportsTextureFormat(Format format, TextureUsage usage)
    {
        Debug.Assert((uint)format < Backend.FormatCount && Backend.HasValidTextureUsageBits(usage));

        TextureFormatInfo info = Gpu.GetTextureFormatInfo(format);
        if ((info.Depth || info.Stencil) && Backend.HasFlag(usage, TextureUsage.ColorAttachment))
            return false;
        if (!info.Depth && !info.Stencil && Backend.HasFlag(usage, TextureUsage.DepthStencilAttachment))
            return false;
        if (info.Depth && info.Stencil && (Backend.HasFlag(usage, TextureUsage.TransferSource) || Backend.HasFlag(usage, TextureUsage.TransferDestination)))
            return false;
        switch (Backend.FormatCompression(format))
        {
            case TextureCompression.None: break;
            case TextureCompression.Etc2:
                if (!TextureCompressionEtc2) return false;
                break;
            case TextureCompression.Astc:
                if (!Capabilities.TextureCompressionAstc) return false;
                break;
            case TextureCompression.Bc:
                if (!Capabilities.TextureCompressionBc) return false;
                break;
        }

        if (!StorageImageReadWithoutFormat && Backend.HasFlag(usage, TextureUsage.Storage) &&
            SpirvCompactBindings.StorageImageFormatId(format) == 0)
            return false;

        Vk.VkFormatFeatureFlags2 available = FormatFeatures[(int)format];
        Vk.VkFormatFeatureFlags2 required = RequiredFormatFeatures(usage);
        return (available & required) == required;
    }

    /// <summary>Creates a timeline semaphore.</summary>
    /// <param name="initialValue">The initial timeline value.</param>
    /// <returns>The semaphore.</returns>
    public override GPUTimelineSemaphore CreateTimelineSemaphore(ulong initialValue = 0)
    {
        Vk.VkSemaphoreTypeCreateInfo timelineInfo = new() { semaphoreType = Vk.VkSemaphoreType.Timeline, initialValue = initialValue };
        Vk.VkSemaphoreCreateInfo createInfo = new() { pNext = &timelineInfo };
        VulkanCompactTimelineSemaphore result = new() { Owner = this };
        Backend.CheckVk(Api.vkCreateSemaphore(&createInfo, null, out result.Semaphore), "vkCreateSemaphore (timeline)");
        return result;
    }

    /// <summary>Blocks until every submitted command has completed.</summary>
    public override void WaitIdle()
    {
        Backend.RequireVk(Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
    }
}

internal sealed unsafe partial class VulkanCompactTimelineSemaphore
{
    /// <summary>Releases the semaphore.</summary>
    public override void Destroy()
    {
        Owner.Api.vkDestroySemaphore(Semaphore, null);
    }

    /// <summary>The latest completed value signaled by the GPU.</summary>
    public override ulong CompletedValue
    {
        get
        {
            Debug.Assert(Owner != null && !Semaphore.IsNull, "timelineCompletedValue received an invalid semaphore");
            ulong value;
            Backend.AssertVk(Owner.Api.vkGetSemaphoreCounterValue(Semaphore, &value));
            return value;
        }
    }

    internal override void Wait(ulong value)
    {
        Debug.Assert(Owner != null && !Semaphore.IsNull, "waitTimeline requires a live timeline semaphore");
        Vk.VkSemaphore handle = Semaphore;
        Vk.VkSemaphoreWaitInfo waitInfo = new()
        {
            semaphoreCount = 1,
            pSemaphores = &handle,
            pValues = &value,
        };
        Backend.AssertVk(Owner.Api.vkWaitSemaphores(&waitInfo, ulong.MaxValue));
    }
}

internal sealed unsafe partial class VulkanCompactGpuHeapOwner
{
    internal override void Destroy()
    {
        Debug.Assert(Device != null);
        if (ViewIndex != 0) Device.BufferViews!.Free(ViewIndex);
        Vk.VkDeviceApi vk = Device.Api;
        VulkanCompactBackingBuffer backing = Backing;
        if (backing.Mapped != null) vk.vkUnmapMemory(backing.Memory);
        vk.vkDestroyBuffer(backing.Buffer, null);
        vk.vkFreeMemory(backing.Memory, null);
    }
}
