// Vulkan 1.4 device initialization, format support queries, timeline semaphores, and heap teardown.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Vk = Vulkan;
using static global::Alco.Graphics.LowLevel.VulkanBackend;
using static Vulkan.Vulkan;

namespace Alco.Graphics.LowLevel;

internal sealed unsafe partial class VulkanDevice
{
    private void Initialize(DeviceDesc desc)
    {
        Debug.Assert(desc.DesiredQueueCount != 0, "createDevice requires at least one queue");
        Vk.VkVersion requiredVersion = Vk.VkVersion.Version_1_4;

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

    private static void Initialize(VulkanDevice device, DeviceDesc desc, Vk.VkVersion requiredVersion)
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
            Backend.NoteMissingExtension(instanceAvailable, VK_KHR_GET_SURFACE_CAPABILITIES_2_EXTENSION_NAME, missing);
            if (!khrSurfaceMaintenance1 && !extSurfaceMaintenance1)
                missing.Add("VK_KHR_surface_maintenance1 or VK_EXT_surface_maintenance1");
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
        // Validation builds that predate VK_EXT_descriptor_heap crash inside vkCreateGraphicsPipelines as soon as a
        // shader-descriptor mapping covers a live resource, so the layer is opt-in via ALCO_GRAPHICS_VALIDATION=1.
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

        VulkanCandidate? selected = null;
        StringBuilder candidateDiagnostics = new("No compatible GPU found.");
        for (uint index = 0; index < physicalDeviceCount; ++index)
        {
            Vk.VkPhysicalDevice physicalDevice = physicalDevices[index];
            VulkanCandidate candidate = new();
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
        device.HeapProperties = selected.HeapProperties;
        device.MaxTimelineValueDifference = selected.Vulkan12Properties.maxTimelineSemaphoreValueDifference;
        device.MemoryProperties = selected.MemoryProperties;
        device.KhrSwapchainMaintenance1 = selected.KhrSwapchainMaintenance1;
        for (int value = 0; value < Backend.FormatCount; ++value)
            device.FormatFeatures[value] = OptimalFormatFeatures(device.InstanceApi, device.PhysicalDevice, (Format)value);

        Vk.VkPhysicalDeviceFeatures2 enabledFeatures = new();
        Vk.VkPhysicalDeviceVulkan11Features enabledVulkan11 = new();
        Vk.VkPhysicalDeviceVulkan12Features enabledVulkan12 = new();
        Vk.VkPhysicalDeviceVulkan13Features enabledVulkan13 = new() { synchronization2 = true, dynamicRendering = true, maintenance4 = true };
        Vk.VkPhysicalDeviceVulkan14Features enabledVulkan14 = new() { maintenance5 = true };
        Vk.VkPhysicalDeviceDescriptorHeapFeaturesEXT enabledDescriptorHeap = new() { descriptorHeap = true };
        Vk.VkPhysicalDeviceDeviceAddressCommandsFeaturesKHR enabledAddressCommands = new() { deviceAddressCommands = true };
        Vk.VkPhysicalDeviceShaderUntypedPointersFeaturesKHR enabledUntypedPointers = new() { shaderUntypedPointers = true };
        Vk.VkPhysicalDeviceUnifiedImageLayoutsFeaturesKHR enabledUnifiedImageLayouts = new() { unifiedImageLayouts = true };
        Vk.VkPhysicalDeviceMeshShaderFeaturesEXT enabledMeshShader = new() { taskShader = true, meshShader = true };
        bool rayQueryRequested = selected.InlineRayQuery;
        Vk.VkPhysicalDeviceAccelerationStructureFeaturesKHR enabledAccelerationStructure = new() { accelerationStructure = true };
        Vk.VkPhysicalDeviceRayQueryFeaturesKHR enabledRayQuery = new() { rayQuery = true };
        Vk.VkPhysicalDeviceSwapchainMaintenance1FeaturesKHR enabledSwapchainMaintenance1 = new() { swapchainMaintenance1 = true };
        void* presentationFeatures = presentation ? &enabledSwapchainMaintenance1 : null;

        enabledFeatures.pNext = &enabledVulkan11;
        enabledVulkan11.pNext = &enabledVulkan12;
        enabledVulkan12.pNext = &enabledVulkan13;
        enabledVulkan13.pNext = &enabledVulkan14;
        enabledVulkan14.pNext = &enabledDescriptorHeap;
        enabledDescriptorHeap.pNext = selected.AddressCommands ? &enabledAddressCommands : (void*)&enabledUntypedPointers;
        enabledAddressCommands.pNext = &enabledUntypedPointers;
        enabledUntypedPointers.pNext = selected.UnifiedImageLayouts ? &enabledUnifiedImageLayouts : (void*)&enabledMeshShader;
        enabledUnifiedImageLayouts.pNext = &enabledMeshShader;
        enabledMeshShader.pNext = rayQueryRequested ? &enabledAccelerationStructure : presentationFeatures;
        enabledAccelerationStructure.pNext = &enabledRayQuery;
        enabledRayQuery.pNext = presentationFeatures;

        enabledFeatures.features.shaderInt16 = true;
        enabledVulkan11.storageBuffer16BitAccess = true;
        enabledVulkan11.storagePushConstant16 = true;
        enabledVulkan11.storageInputOutput16 = selected.StorageInputOutput16;
        enabledVulkan12.shaderFloat16 = true;

        device.TextureCompressionEtc2 = selected.TextureCompressionEtc2;
        enabledFeatures.features.imageCubeArray = selected.ImageCubeArray;
        enabledFeatures.features.samplerAnisotropy = true;
        enabledFeatures.features.shaderInt64 = true;
        enabledFeatures.features.depthBiasClamp = true;
        enabledFeatures.features.fillModeNonSolid = true;
        enabledFeatures.features.independentBlend = true;
        enabledFeatures.features.textureCompressionBC = selected.TextureCompressionBc;
        enabledFeatures.features.textureCompressionASTC_LDR = selected.TextureCompressionAstc;
        enabledFeatures.features.textureCompressionETC2 = selected.TextureCompressionEtc2;
        enabledFeatures.features.fragmentStoresAndAtomics = true;
        enabledFeatures.features.vertexPipelineStoresAndAtomics = true;
        enabledFeatures.features.shaderStorageImageReadWithoutFormat = true;
        enabledFeatures.features.shaderStorageImageWriteWithoutFormat = true;
        enabledFeatures.features.multiDrawIndirect = true;
        enabledFeatures.features.drawIndirectFirstInstance = true;
        enabledVulkan11.shaderDrawParameters = true;
        enabledVulkan12.scalarBlockLayout = true;
        enabledVulkan12.timelineSemaphore = true;
        enabledVulkan12.hostQueryReset = selected.Timestamps[0] || selected.Timestamps[1] || selected.Timestamps[2] || rayQueryRequested;
        enabledVulkan12.bufferDeviceAddress = true;

        uint[] requestedCounts = [desc.DesiredQueueCount, desc.DesiredComputeQueueCount, desc.DesiredCopyQueueCount];
        uint[] queueCounts = new uint[Backend.QueueTypeCount];
        for (uint type = 0; type < Backend.QueueTypeCount; ++type)
        {
            queueCounts[type] = requestedCounts[type] < selected.QueueCounts[type] ? requestedCounts[type] : selected.QueueCounts[type];
            device.QueueCount += queueCounts[type];
        }
        device.Queues = new VulkanQueue[device.QueueCount];
        for (uint index = 0; index < device.QueueCount; ++index)
            device.Queues[index] = new VulkanQueue();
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
            Backend.CopyExtensionName(VK_EXT_DESCRIPTOR_HEAP_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        if (selected.AddressCommands)
            enabledDeviceExtensions[enabledDeviceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_DEVICE_ADDRESS_COMMANDS_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        enabledDeviceExtensions[enabledDeviceExtensionCount++] =
            Backend.CopyExtensionName(VK_KHR_SHADER_UNTYPED_POINTERS_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        if (selected.UnifiedImageLayouts)
            enabledDeviceExtensions[enabledDeviceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_UNIFIED_IMAGE_LAYOUTS_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        enabledDeviceExtensions[enabledDeviceExtensionCount++] =
            Backend.CopyExtensionName(VK_EXT_MESH_SHADER_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        if (rayQueryRequested)
        {
            enabledDeviceExtensions[enabledDeviceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_ACCELERATION_STRUCTURE_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
            enabledDeviceExtensions[enabledDeviceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_DEFERRED_HOST_OPERATIONS_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
            enabledDeviceExtensions[enabledDeviceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_RAY_QUERY_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
        }
        if (presentation)
        {
            enabledDeviceExtensions[enabledDeviceExtensionCount++] =
                Backend.CopyExtensionName(VK_KHR_SWAPCHAIN_EXTENSION_NAME, deviceNameStorage, ref deviceNameCursor);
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
        if (!HasCore13EntryPoints(device.Api))
            throw Backend.VkCreationFailure(Error.DriverError, "The graphics driver did not provide the required core Vulkan command entry points.");

        uint firstCreatedQueue = 0;
        for (uint type = 0; type < Backend.QueueTypeCount; ++type)
        {
            for (uint index = 0; index < queueCounts[type]; ++index)
            {
                VulkanQueue queue = device.Queues[firstCreatedQueue++];
                queue.FamilyIndex = selected.QueueFamilies[type];
                queue.Timestamps = selected.Timestamps[type];
                device.Api.vkGetDeviceQueue(queue.FamilyIndex, index, out queue.Handle);
            }
        }
        if (!SupportsGpuHeapMemory(device) || !SelectTextureMemoryType(device))
            throw Backend.VkCreationFailure(Error.Unsupported, "Required Vulkan device, memory, or display capabilities are unavailable.");

        if (device.Api.vkWriteSamplerDescriptorsEXT_ptr == default || device.Api.vkWriteResourceDescriptorsEXT_ptr == default ||
            device.Api.vkCmdBindSamplerHeapEXT_ptr == default || device.Api.vkCmdBindResourceHeapEXT_ptr == default ||
            device.Api.vkCmdPushDataEXT_ptr == default || device.Api.vkCmdDrawMeshTasksEXT_ptr == default)
        {
            throw Backend.VkCreationFailure(Error.DriverError, "The graphics driver did not provide the required Vulkan command entry points.");
        }
        if (selected.AddressCommands)
        {
            if (device.Api.vkCmdBindIndexBuffer3KHR_ptr == default || device.Api.vkCmdDrawIndirect2KHR_ptr == default ||
                device.Api.vkCmdDrawIndexedIndirect2KHR_ptr == default || device.Api.vkCmdDispatchIndirect2KHR_ptr == default ||
                device.Api.vkCmdDrawMeshTasksIndirect2EXT_ptr == default || device.Api.vkCmdCopyMemoryKHR_ptr == default ||
                device.Api.vkCmdCopyMemoryToImageKHR_ptr == default || device.Api.vkCmdCopyImageToMemoryKHR_ptr == default)
            {
                throw Backend.VkCreationFailure(Error.DriverError, "The graphics driver did not provide the enabled Vulkan device address commands.");
            }
        }
        else if (device.Api.vkCmdDrawMeshTasksIndirectEXT_ptr == default)
        {
            throw Backend.VkCreationFailure(Error.DriverError, "The graphics driver did not provide vkCmdDrawMeshTasksIndirectEXT.");
        }
        device.AddressCommands = selected.AddressCommands;

        if (presentation && (device.Api.vkCreateSwapchainKHR_ptr == default || device.Api.vkAcquireNextImageKHR_ptr == default ||
            device.Api.vkQueuePresentKHR_ptr == default || (selected.KhrSwapchainMaintenance1
                ? device.Api.vkReleaseSwapchainImagesKHR_ptr == default : device.Api.vkReleaseSwapchainImagesEXT_ptr == default)))
        {
            throw Backend.VkCreationFailure(Error.DriverError, "The graphics driver did not provide the enabled Vulkan presentation commands.");
        }

        device.InitializePipelineCache(desc.PipelineCacheDirectory);

        device.BufferViewTable = device.CreateBackingBuffer(BufferViewSlots.Capacity * sizeof(ulong),
            Vk.VkBufferUsageFlags.ShaderDeviceAddress | Vk.VkBufferUsageFlags.StorageBuffer, CpuVisibleMemoryProperties, 0);
        NativeMemory.Clear(device.BufferViewTable.mapped, BufferViewSlots.Capacity * sizeof(ulong));
        device.BufferViews = new BufferViewSlots((ulong*)device.BufferViewTable.mapped);

        bool inlineRayQuery = rayQueryRequested && HasRayQueryEntryPoints(device) && SupportsRayQueryHeapMemory(device);
        if (inlineRayQuery)
            device.RayQueryProperties = selected.RayQueryProperties;

        Vk.VkPhysicalDeviceDescriptorHeapPropertiesEXT heapProperties = device.HeapProperties;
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
                MaxPushDataSize = heapProperties.maxPushDataSize,
                TextureHeapAlignment = device.TextureHeapAlignment,
                TimestampPeriodNs = selected.Properties.limits.timestampPeriod,
                SubTexelPrecisionBits = selected.Properties.limits.subTexelPrecisionBits,
                TextureCompressionBc = selected.TextureCompressionBc,
                TextureCompressionAstc = selected.TextureCompressionAstc,
                StorageInputOutput16 = selected.StorageInputOutput16,
                IndirectMeshDraw = true,
                MaxIndirectDrawCount = device.PhysicalProperties.limits.maxDrawIndirectCount,
                InlineRayQuery = inlineRayQuery,
                AccelerationStructureUpdate = inlineRayQuery,
                AccelerationStructureCompaction = inlineRayQuery,
                TextureDescriptorHeapCapacity = Math.Min(Backend.BindlessTextureDescriptorCapacity,
                    (uint)((heapProperties.maxResourceHeapSize - heapProperties.minResourceHeapReservedRange) / heapProperties.imageDescriptorSize)),
                SamplerDescriptorHeapCapacity = Math.Min(Backend.BindlessSamplerDescriptorCapacity,
                    (uint)((heapProperties.maxSamplerHeapSize - heapProperties.minSamplerHeapReservedRange) / heapProperties.samplerDescriptorSize)),
            };
        }
    }

    /// <summary>Returns whether textures of the given format and usage can be created.</summary>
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

        Vk.VkFormatFeatureFlags2 available = FormatFeatures[(int)format];
        Vk.VkFormatFeatureFlags2 required = RequiredFormatFeatures(usage);
        return (available & required) == required;
    }

    /// <summary>Creates a timeline semaphore.</summary>
    public override GPUTimelineSemaphore CreateTimelineSemaphore(ulong initialValue = 0)
    {
        Vk.VkSemaphoreTypeCreateInfo timelineInfo = new() { semaphoreType = Vk.VkSemaphoreType.Timeline, initialValue = initialValue };
        Vk.VkSemaphoreCreateInfo createInfo = new() { pNext = &timelineInfo };
        VulkanTimelineSemaphore result = new() { Owner = this };
        Backend.CheckVk(Api.vkCreateSemaphore(&createInfo, null, out result.Semaphore), "vkCreateSemaphore (timeline)");
        return result;
    }

    /// <summary>Blocks until every submitted command has completed.</summary>
    public override void WaitIdle()
    {
        Backend.RequireVk(Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
    }
}

internal sealed unsafe partial class VulkanTimelineSemaphore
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

internal sealed unsafe partial class VulkanGpuHeapOwner
{
    internal override void Destroy()
    {
        Debug.Assert(Device != null);
        if (ViewIndex != 0) Device.BufferViews!.Free(ViewIndex);
        Vk.VkDeviceApi vk = Device.Api;
        VulkanBackingBuffer backing = Backing;
        if (backing.mapped != null) vk.vkUnmapMemory(backing.Memory);
        vk.vkDestroyBuffer(backing.Buffer, null);
        vk.vkFreeMemory(backing.Memory, null);
    }
}
