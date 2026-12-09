// Built-in Slang module for modular and composed Alco.Graphics shaders (`import Core;`).

module Core;

struct GPUDrawIndexData
{
    uint Index;
};

[[vk::binding(4, 0)]] ConstantBuffer<GPUDrawIndexData> gpu_draw_index_data : register(b4);

/// Vertex stage: returns the zero-based indirect command slot, including empty slots, or zero for a direct draw.
[require(vertex)]
[ForceInline]
public uint gpu_draw_index()
{
    __target_switch
    {
    case spirv: return spirv_asm
    {
        OpCapability DrawParameters;
        result:$$uint = OpLoad builtin(DrawIndex:uint);
    };
    default: return gpu_draw_index_data.Index;
    }
}

// GPU buffer operations allow Index to vary across lanes without caller-side nonuniform annotations.
public struct GPUBufferView
{
    public uint Index;
    public uint Offset;
};

// Wrapper types distinguish descriptor indices from ordinary root constants.
public struct GPUTextureId
{
    public uint index;
};

public struct GPUSamplerId
{
    public uint index;
};

// Marks a generic root struct for composed-shader reflection (e.g. [GPURoot] struct PassRoot<T : ISurface>).
[__AttributeUsage(_AttributeTargets.Struct)]
public struct GPURootAttribute {};

[[vk::binding(0, 0)]] ByteAddressBuffer gpu_root_storage : register(t0);
#ifdef ALCO_GRAPHICS_VULKAN_COMPACT_NO_INT64
[[vk::binding(3, 0)]] StructuredBuffer<uint2> gpu_buffer_table : register(t3);

[ForceInline]
uint2 gpu_add_u64_u32(uint2 base, uint add)
{
    uint lo = base.x + add;
    uint hi = base.y + (lo < base.x ? 1u : 0u);
    return uint2(lo, hi);
}

[ForceInline]
Ptr<T> gpu_bitcast_ptr<T>(uint2 addr)
{
    return spirv_asm
    {
        OpCapability PhysicalStorageBufferAddresses;
        result:$$Ptr<T> = OpBitcast $addr;
    };
}
#else
[[vk::binding(3, 0)]] StructuredBuffer<uint64_t> gpu_buffer_table : register(t3);
#endif
#ifndef ALCO_GRAPHICS_VULKAN_COMPACT
[[vk::binding(5, 0)]] public RaytracingAccelerationStructure gpu_ray_query_scene : register(t5);
#endif

[ForceInline]
public T gpu_load_root<T>()
{
    return gpu_root_storage.Load<T>(0);
}

[ForceInline]
public T gpu_load<T>(GPUBufferView view, uint elementIndex = 0)
{
    __target_switch
    {
#ifdef ALCO_GRAPHICS_VULKAN_COMPACT_NO_INT64
    case spirv:
        return *gpu_bitcast_ptr<T>(gpu_add_u64_u32(gpu_add_u64_u32(gpu_buffer_table[view.Index], view.Offset), uint(sizeof(T)) * elementIndex));
#else
    case metal:
    case spirv:
        return ((T*)(gpu_buffer_table[view.Index] + uint64_t(view.Offset)))[elementIndex];
#endif
    default:
        ByteAddressBuffer buffer = getDescriptorFromHandle(DescriptorHandle<ByteAddressBuffer>(uint2(view.Index, 0)));
        return buffer.Load<T>(view.Offset + uint(sizeof(T)) * elementIndex);
    }
}

[ForceInline]
public void gpu_store<T>(GPUBufferView view, uint elementIndex, T value)
{
    __target_switch
    {
#ifdef ALCO_GRAPHICS_VULKAN_COMPACT_NO_INT64
    case spirv:
        *gpu_bitcast_ptr<T>(gpu_add_u64_u32(gpu_add_u64_u32(gpu_buffer_table[view.Index], view.Offset), uint(sizeof(T)) * elementIndex)) = value;
        return;
#else
    case metal:
    case spirv:
        ((T*)(gpu_buffer_table[view.Index] + uint64_t(view.Offset)))[elementIndex] = value;
        return;
#endif
    default:
        RWByteAddressBuffer buffer = getDescriptorFromHandle(DescriptorHandle<RWByteAddressBuffer>(uint2(view.Index, 0)));
        buffer.Store<T>(view.Offset + uint(sizeof(T)) * elementIndex, value);
        return;
    }
}

// The u32 atomics return the previous word at view.Offset, which must be 4-byte aligned in a writable buffer.
// They do not order other memory accesses.
[ForceInline]
public uint gpu_atomic_add_u32(GPUBufferView view, uint value)
{
    uint previous;
    __target_switch
    {
#ifdef ALCO_GRAPHICS_VULKAN_COMPACT_NO_INT64
    case spirv:
        InterlockedAdd(*gpu_bitcast_ptr<uint>(gpu_add_u64_u32(gpu_buffer_table[view.Index], view.Offset)), value, previous);
#else
    case metal:
    case spirv:
        InterlockedAdd(*((uint*)(gpu_buffer_table[view.Index] + uint64_t(view.Offset))), value, previous);
#endif
    default:
        RWByteAddressBuffer buffer = getDescriptorFromHandle(DescriptorHandle<RWByteAddressBuffer>(uint2(view.Index, 0)));
        buffer.InterlockedAdd(view.Offset, value, previous);
    }
    return previous;
}

[ForceInline]
public uint gpu_atomic_max_u32(GPUBufferView view, uint value)
{
    uint previous;
    __target_switch
    {
#ifdef ALCO_GRAPHICS_VULKAN_COMPACT_NO_INT64
    case spirv:
        InterlockedMax(*gpu_bitcast_ptr<uint>(gpu_add_u64_u32(gpu_buffer_table[view.Index], view.Offset)), value, previous);
#else
    case metal:
    case spirv:
        InterlockedMax(*((uint*)(gpu_buffer_table[view.Index] + uint64_t(view.Offset))), value, previous);
#endif
    default:
        RWByteAddressBuffer buffer = getDescriptorFromHandle(DescriptorHandle<RWByteAddressBuffer>(uint2(view.Index, 0)));
        buffer.InterlockedMax(view.Offset, value, previous);
    }
    return previous;
}

[ForceInline]
public uint gpu_atomic_min_u32(GPUBufferView view, uint value)
{
    uint previous;
    __target_switch
    {
#ifdef ALCO_GRAPHICS_VULKAN_COMPACT_NO_INT64
    case spirv:
        InterlockedMin(*gpu_bitcast_ptr<uint>(gpu_add_u64_u32(gpu_buffer_table[view.Index], view.Offset)), value, previous);
#else
    case metal:
    case spirv:
        InterlockedMin(*((uint*)(gpu_buffer_table[view.Index] + uint64_t(view.Offset))), value, previous);
#endif
    default:
        RWByteAddressBuffer buffer = getDescriptorFromHandle(DescriptorHandle<RWByteAddressBuffer>(uint2(view.Index, 0)));
        buffer.InterlockedMin(view.Offset, value, previous);
    }
    return previous;
}

[ForceInline]
public uint gpu_atomic_or_u32(GPUBufferView view, uint value)
{
    uint previous;
    __target_switch
    {
#ifdef ALCO_GRAPHICS_VULKAN_COMPACT_NO_INT64
    case spirv:
        InterlockedOr(*gpu_bitcast_ptr<uint>(gpu_add_u64_u32(gpu_buffer_table[view.Index], view.Offset)), value, previous);
#else
    case metal:
    case spirv:
        InterlockedOr(*((uint*)(gpu_buffer_table[view.Index] + uint64_t(view.Offset))), value, previous);
#endif
    default:
        RWByteAddressBuffer buffer = getDescriptorFromHandle(DescriptorHandle<RWByteAddressBuffer>(uint2(view.Index, 0)));
        buffer.InterlockedOr(view.Offset, value, previous);
    }
    return previous;
}

[ForceInline]
public uint gpu_atomic_exchange_u32(GPUBufferView view, uint value)
{
    uint previous;
    __target_switch
    {
#ifdef ALCO_GRAPHICS_VULKAN_COMPACT_NO_INT64
    case spirv:
        InterlockedExchange(*gpu_bitcast_ptr<uint>(gpu_add_u64_u32(gpu_buffer_table[view.Index], view.Offset)), value, previous);
#else
    case metal:
    case spirv:
        InterlockedExchange(*((uint*)(gpu_buffer_table[view.Index] + uint64_t(view.Offset))), value, previous);
#endif
    default:
        RWByteAddressBuffer buffer = getDescriptorFromHandle(DescriptorHandle<RWByteAddressBuffer>(uint2(view.Index, 0)));
        buffer.InterlockedExchange(view.Offset, value, previous);
    }
    return previous;
}

#ifdef ALCO_GRAPHICS_METAL
// Only the Metal branch calls this helper. Retry spurious failures, not mismatches.
[ForceInline]
uint gpu_atomic_metal_cas_u32(uint64_t address, uint expected, uint desired)
{
    __requirePrelude(R"(
inline uint alco_atomic_cas_u32(ulong address, uint expected, uint desired)
{
    device atomic_uint* dest = (device atomic_uint*)address;
    uint observed = expected;
    while (!atomic_compare_exchange_weak_explicit(dest, &observed, desired, memory_order_relaxed, memory_order_relaxed) && observed == expected) {}
    return observed;
}
)");
    __intrinsic_asm "alco_atomic_cas_u32($0, $1, $2)";
}
#endif

/// Strong compare-and-swap: stores desired only if the observed value equals expected.
[ForceInline]
public uint gpu_atomic_cas_u32(GPUBufferView view, uint expected, uint desired)
{
    uint previous;
    __target_switch
    {
#ifdef ALCO_GRAPHICS_METAL
    case metal:
        return gpu_atomic_metal_cas_u32(gpu_buffer_table[view.Index] + uint64_t(view.Offset), expected, desired);
#endif
    case spirv:
#ifdef ALCO_GRAPHICS_VULKAN_COMPACT_NO_INT64
        InterlockedCompareExchange(*gpu_bitcast_ptr<uint>(gpu_add_u64_u32(gpu_buffer_table[view.Index], view.Offset)), expected, desired, previous);
#else
        InterlockedCompareExchange(*((uint*)(gpu_buffer_table[view.Index] + uint64_t(view.Offset))), expected, desired, previous);
#endif
        break;
    default:
        RWByteAddressBuffer buffer = getDescriptorFromHandle(DescriptorHandle<RWByteAddressBuffer>(uint2(view.Index, 0)));
        buffer.InterlockedCompareExchange(view.Offset, expected, desired, previous);
        break;
    }
    return previous;
}

[ForceInline]
public GPUBufferView gpu_offset_bytes(GPUBufferView view, uint byteOffset)
{
    view.Offset += byteOffset;
    return view;
}

#ifdef ALCO_GRAPHICS_METAL

[[vk::binding(1)]] ConstantBuffer<uint64_t> gpu_texture_pool_base : register(b1);

__target_intrinsic(metal, "GPUSampler")
struct GPUSampler { uint64_t value; };
[[vk::binding(2)]] StructuredBuffer<GPUSampler> gpu_sampler_heap : register(t2);

T gpu_sampler_value<T : IOpaqueDescriptor>(GPUSampler value)
{
    __requirePrelude(R"(struct GPUSampler { sampler value; }; static_assert(sizeof(GPUSampler) == 8);)");
    __intrinsic_asm "($0.value)";
}

T gpu_texture_from_id<T : IOpaqueDescriptor>(uint64_t resource_id)
{
    __requirePrelude(R"(template<typename T> T gpu_texture_from_id(ulong id) { return *reinterpret_cast<thread T*>(&id); })");
    __intrinsic_asm "gpu_texture_from_id<$TR>($0)";
}

[ForceInline]
public T gpu_texture<T : IOpaqueDescriptor>(uint index)
{
    return gpu_texture_from_id<T>(gpu_texture_pool_base + uint64_t(index));
}

[ForceInline]
public T gpu_sampler<T : IOpaqueDescriptor = SamplerState>(uint index)
{
    return gpu_sampler_value<T>(gpu_sampler_heap[index]);
}

#else

[ForceInline]
public T gpu_texture<T : IOpaqueDescriptor>(uint index)
{
    return getDescriptorFromHandle(DescriptorHandle<T>(uint2(index, 0)));
}

[ForceInline]
public T gpu_sampler<T : IOpaqueDescriptor = SamplerState>(uint index)
{
    return getDescriptorFromHandle(DescriptorHandle<T>(uint2(index, 0)));
}

#endif

[ForceInline]
public uint gpu_nonuniform_index(uint index)
{
    __target_switch
    {
    case metal: return index;
    default: return NonUniformResourceIndex(index);
    }
}

[ForceInline]
public uint gpu_wave_prefix_count_bits(bool value)
{
    __target_switch
    {
    case metal: __intrinsic_asm "simd_prefix_exclusive_sum(uint($0))";
    default: return WavePrefixCountBits(value);
    }
}
