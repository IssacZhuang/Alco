// Metal backend part 2: texture heaps and textures, render views, descriptor heaps, pipelines, command pools, and the depth-state cache.

using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Mtl = Metal;

using Alco.Graphics;

namespace Alco.Graphics.LowLevel;

internal sealed unsafe partial class MetalGpuHeapOwner : GPUHeapOwner
{
    internal MetalDevice Device = null!;
    internal Mtl.MTLHeap Heap;
    internal Mtl.MTLBuffer Buffer;
    internal ulong Address;

    internal override void Destroy()
    {
        using Mtl.NSAutoreleasePool pool = new();
        Device.BufferViews!.Free(ViewIndex);
        MetalBackend.RemoveResident(Device, Device.ShaderValidation ? (Mtl.MTLAllocation)(Mtl.MTLResource)Buffer : (Mtl.MTLAllocation)Heap);
        Buffer.Dispose();
        Heap.Dispose();
    }
}

internal sealed unsafe partial class MetalTextureHeapOwner : GPUTextureHeapOwner
{
    internal MetalDevice Device = null!;
    internal Mtl.MTLHeap Heap;

    internal override void Destroy()
    {
        using Mtl.NSAutoreleasePool pool = new();
        if (!Device.ShaderValidation) MetalBackend.RemoveResident(Device, Heap);
        Heap.Dispose();
    }
}

internal sealed unsafe partial class MetalTexture : GPUTexture
{
    private readonly record struct TextureViewKey(
        Mtl.MTLPixelFormat PixelFormat,
        Mtl.MTLTextureType TextureType,
        uint BaseMip,
        uint MipCount,
        uint BaseLayer,
        uint LayerCount);

    private struct CachedTextureView
    {
        public TextureViewKey Key;
        public Mtl.MTLTexture View;
        public ulong Id;
    }

    internal MetalDevice Owner = null!;
    internal Mtl.MTLTexture Native;
    internal TextureDesc Desc;
    internal MetalSwapchain? Swapchain;
    private List<CachedTextureView>? OwnedViews;

    /// <summary>Returns the GPU resource ID for a descriptor view, creating and caching a texture view only when needed.</summary>
    public ulong GetDescriptorResourceId(TextureDescriptorType type, in TextureDescriptorDesc desc)
    {
        Mtl.MTLPixelFormat baseFormat = MetalInterop.PixelFormat(Desc.Format);
        Mtl.MTLPixelFormat pixelFormat = desc.Format == Format.Undefined ? baseFormat : MetalInterop.PixelFormat(desc.Format);
        if (desc.Aspect == TextureAspect.Stencil && Desc.Format == Format.D32FloatS8Uint)
            pixelFormat = Mtl.MTLPixelFormat.X32Stencil8;
        Mtl.MTLTextureType baseType = Native.TextureType;
        Mtl.MTLTextureType textureType = baseType;
        if (type == TextureDescriptorType.Storage && (textureType == Mtl.MTLTextureType.Cube || textureType == Mtl.MTLTextureType.CubeArray))
            textureType = Mtl.MTLTextureType.Type2DArray;
        uint mipCount = desc.MipCount != 0 ? desc.MipCount : Desc.MipLevels - desc.BaseMip;
        uint layerCount = desc.LayerCount != 0 ? desc.LayerCount : Desc.LayerCount - desc.BaseLayer;

        if (pixelFormat == baseFormat && textureType == baseType &&
            desc.BaseMip == 0 && mipCount == Desc.MipLevels &&
            desc.BaseLayer == 0 && layerCount == Desc.LayerCount)
        {
            ulong nativeId = Native.GpuResourceID._impl;
            Debug.Assert(nativeId != 0);
            return nativeId;
        }

        TextureViewKey key = new(pixelFormat, textureType, desc.BaseMip, mipCount, desc.BaseLayer, layerCount);
        lock (Owner.TextureViewsLock)
        {
            if (OwnedViews != null)
            {
                for (int i = 0; i < OwnedViews.Count; ++i)
                    if (OwnedViews[i].Key == key) return OwnedViews[i].Id;
            }
            Mtl.NSRange levels = new() { location = desc.BaseMip, length = mipCount };
            Mtl.NSRange slices = new() { location = desc.BaseLayer, length = layerCount };
            Mtl.MTLTexture view = Native.NewTextureView(pixelFormat, textureType, levels, slices);
            if (view.NativePtr == 0) throw MetalBackend.CreationFailure(default, "texture descriptor view");
            if (Owner.ShaderValidation) MetalBackend.AddResident(Owner, view);
            ulong viewId = view.GpuResourceID._impl;
            Debug.Assert(viewId != 0);
            (OwnedViews ??= []).Add(new CachedTextureView { Key = key, View = view, Id = viewId });
            return viewId;
        }
    }

    /// <summary>Creates a render-target view.</summary>
    /// <param name="desc">The attachment mip level and slice.</param>
    /// <returns>The render view.</returns>
    public override GPURenderView CreateRenderView(RenderViewDesc desc)
    {
        using Mtl.NSAutoreleasePool pool = new();
        return new MetalRenderView
        {
            Owner = Owner,
            Source = this,
            Texture = new Mtl.MTLTexture(MetalInterop.retain(Native.NativePtr)),
            Swapchain = Swapchain,
            Mip = desc.MipLevel,
            Slice = desc.Slice,
        };
    }

    /// <summary>Releases the texture after every view and GPU use have finished.</summary>
    public override void Destroy()
    {
        using Mtl.NSAutoreleasePool pool = new();
        Debug.Assert(Swapchain == null, "swapchain textures are borrowed");
        if (OwnedViews != null)
        {
            for (int i = 0; i < OwnedViews.Count; ++i)
            {
                Mtl.MTLTexture view = OwnedViews[i].View;
                if (Owner.ShaderValidation) MetalBackend.RemoveResident(Owner, view);
                view.Dispose();
            }
            OwnedViews = null;
        }
        if (Owner.ShaderValidation) MetalBackend.RemoveResident(Owner, Native);
        Native.Dispose();
    }
}

internal sealed unsafe partial class MetalRenderView : GPURenderView
{
    internal MetalDevice Owner = null!;
    internal required MetalTexture Source;
    internal Mtl.MTLTexture Texture;
    internal uint Mip;
    internal uint Slice;
    internal MetalSwapchain? Swapchain;
    internal bool SwapchainView;

    internal Extent2D Extent => new(Math.Max((uint)Texture.Width >> (int)Mip, 1u), Math.Max((uint)Texture.Height >> (int)Mip, 1u));

    /// <summary>The pixel format of the underlying attachment texture.</summary>
    public override Format Format => Swapchain != null ? Swapchain.CurrentFormat : Source.Desc.Format;

    /// <summary>The sample count of the underlying attachment texture.</summary>
    public override uint SampleCount => Source.Desc.SampleCount == 0 ? 1u : Source.Desc.SampleCount;

    /// <summary>Releases an owned view after every render pass use has finished; swapchain views are borrowed.</summary>
    public override void Destroy()
    {
        using Mtl.NSAutoreleasePool pool = new();
        Debug.Assert(!SwapchainView, "swapchain render views are borrowed");
        Texture.Dispose();
    }
}

internal sealed unsafe partial class MetalTextureDescriptorHeap : GPUTextureDescriptorHeap, IStreamingTextureHeap
{
    private readonly MetalDevice Owner;
    private readonly GPUHeap ResourceIds;
    private Dictionary<uint, ulong>? DeferredIds;

    /// <summary>Creates a descriptor heap backed by a GPU table of texture resource IDs.</summary>
    public MetalTextureDescriptorHeap(MetalDevice owner, uint capacity, GPUHeap resourceIds)
    {
        Owner = owner;
        Capacity = capacity;
        ResourceIds = resourceIds;
    }

    /// <summary>Owning Metal device.</summary>
    public MetalDevice Device => Owner;

    /// <summary>GPU address of the shader-visible texture IDs.</summary>
    public ulong ResourceIdsAddress => ((MetalGpuHeapOwner)ResourceIds.Owner!).Address;

    private ulong* Ids => (ulong*)ResourceIds.Range.Cpu;

    void IStreamingTextureHeap.SetPlaceholder(uint index, uint placeholderIndex)
    {
        Debug.Assert(index < Capacity && placeholderIndex < Capacity);
        ulong actualId = Ids[index];
        ulong placeholderId = Ids[placeholderIndex];
        Debug.Assert(actualId != 0 && placeholderId != 0);
        (DeferredIds ??= [])[index] = actualId;
        Ids[index] = placeholderId;
    }

    void IStreamingTextureHeap.Publish(UploadQueue uploads, uint index)
    {
        // Earlier frames can still read this slot. Order the ID change with the final texel upload on the GPU.
        Debug.Assert(index < Capacity);
        ulong id = 0;
        bool found = DeferredIds != null && DeferredIds.Remove(index, out id);
        Debug.Assert(found && id != 0);
        uploads.UploadBuffer(ResourceIds.Range.GPURange.Slice((ulong)index * sizeof(ulong), sizeof(ulong)),
            MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in id)));
    }

    /// <summary>Releases the descriptor heap.</summary>
    public override void Destroy()
    {
        using Mtl.NSAutoreleasePool pool = new();
        DeferredIds?.Clear();
        ResourceIds.Destroy();
    }

    /// <summary>Binds a texture view into one heap slot.</summary>
    /// <param name="index">The destination slot.</param>
    /// <param name="texture">The owned texture to bind.</param>
    /// <param name="type">The descriptor access type.</param>
    /// <param name="desc">The texture view description.</param>
    public override void WriteTextureDescriptor(uint index, GPUTexture texture, TextureDescriptorType type, TextureDescriptorDesc desc)
    {
        MetalTexture metalTexture = (MetalTexture)texture;
        using Mtl.NSAutoreleasePool pool = new();
        Debug.Assert(index < Capacity && metalTexture.Owner == Owner && metalTexture.Swapchain == null);
        DeferredIds?.Remove(index);
        Ids[index] = metalTexture.GetDescriptorResourceId(type, in desc);
    }

    /// <summary>Copies heap slots into another heap.</summary>
    public override void CopyTextureDescriptors(uint sourceIndex, GPUTextureDescriptorHeap destination, uint destinationIndex, uint count)
    {
        MetalTextureDescriptorHeap destinationHeap = (MetalTextureDescriptorHeap)destination;
        Debug.Assert(Owner == destinationHeap.Owner && sourceIndex + count <= Capacity && destinationIndex + count <= destinationHeap.Capacity);
        if (count == 0 || (this == destinationHeap && sourceIndex == destinationIndex)) return;
        bool backwards = this == destinationHeap && destinationIndex > sourceIndex;
        for (uint n = 0; n < count; ++n)
        {
            uint i = backwards ? count - 1 - n : n;
            uint src = sourceIndex + i;
            uint dst = destinationIndex + i;
            destinationHeap.Ids[dst] = Ids[src];
            if (DeferredIds != null && DeferredIds.TryGetValue(src, out ulong deferredId))
                (destinationHeap.DeferredIds ??= [])[dst] = deferredId;
            else
                destinationHeap.DeferredIds?.Remove(dst);
        }
    }
}

internal sealed unsafe partial class MetalSamplerDescriptorHeap : GPUSamplerDescriptorHeap
{
    internal MetalDevice Owner = null!;
    internal Mtl.MTLBuffer Buffer;
    internal Mtl.MTLSamplerState[] Samplers = Array.Empty<Mtl.MTLSamplerState>();

    /// <summary>Releases the descriptor heap.</summary>
    public override void Destroy()
    {
        using Mtl.NSAutoreleasePool pool = new();
        for (uint i = 0; i < Capacity; ++i) Samplers[i].Dispose();
        MetalBackend.RemoveResident(Owner, Buffer);
        Buffer.Dispose();
    }

    /// <summary>Binds a sampler into one heap slot.</summary>
    public override void WriteSamplerDescriptor(uint index, SamplerDesc desc)
    {
        using Mtl.NSAutoreleasePool pool = new();
        Debug.Assert(index < Capacity);
        Mtl.MTLSamplerDescriptor sampler = new();
        sampler.MinFilter = desc.MinFilter == Filter.Linear ? Mtl.MTLSamplerMinMagFilter.Linear : Mtl.MTLSamplerMinMagFilter.Nearest;
        sampler.MagFilter = desc.MagFilter == Filter.Linear ? Mtl.MTLSamplerMinMagFilter.Linear : Mtl.MTLSamplerMinMagFilter.Nearest;
        sampler.MipFilter = desc.MipFilter == Filter.Linear ? Mtl.MTLSamplerMipFilter.Linear : Mtl.MTLSamplerMipFilter.Nearest;
        sampler.SAddressMode = MetalInterop.AddressMode(desc.AddressU);
        sampler.TAddressMode = MetalInterop.AddressMode(desc.AddressV);
        sampler.RAddressMode = MetalInterop.AddressMode(desc.AddressW);
        sampler.MaxAnisotropy = (uint)(desc.Anisotropic ? 4 : 1);
        sampler.CompareFunction = desc.CompareEnabled ? (Mtl.MTLCompareFunction)desc.Compare : Mtl.MTLCompareFunction.Never;
        sampler.SupportArgumentBuffers = true;
        Mtl.MTLSamplerState state = Owner.MtlDevice.NewSamplerState(sampler);
        sampler.Dispose();
        Debug.Assert(state.NativePtr != 0);
        Samplers[index].Dispose();
        Samplers[index] = state;
        ((Mtl.MTLResourceID*)Buffer.Contents)[index] = state.GpuResourceID;
    }

    /// <summary>Copies heap slots into another heap.</summary>
    public override void CopySamplerDescriptors(uint sourceIndex, GPUSamplerDescriptorHeap destination, uint destinationIndex, uint count)
    {
        MetalSamplerDescriptorHeap destinationHeap = (MetalSamplerDescriptorHeap)destination;
        using Mtl.NSAutoreleasePool pool = new();
        Debug.Assert(Owner == destinationHeap.Owner && sourceIndex + count <= Capacity && destinationIndex + count <= destinationHeap.Capacity);
        if (count == 0 || (this == destinationHeap && sourceIndex == destinationIndex)) return;
        bool backwards = this == destinationHeap && destinationIndex > sourceIndex;
        for (uint n = 0; n < count; ++n)
        {
            uint i = backwards ? count - 1 - n : n;
            Mtl.MTLSamplerState state = new(MetalInterop.retain(Samplers[sourceIndex + i].NativePtr));
            destinationHeap.Samplers[destinationIndex + i].Dispose();
            destinationHeap.Samplers[destinationIndex + i] = state;
            Mtl.MTLResourceID resourceId = state.NativePtr != 0 ? state.GpuResourceID : default;
            ((Mtl.MTLResourceID*)destinationHeap.Buffer.Contents)[destinationIndex + i] = resourceId;
        }
    }
}

internal sealed unsafe partial class MetalPso : GPUPipeline
{
    internal MetalDevice Owner = null!;
    internal Mtl.MTLRenderPipelineState Render;
    internal Mtl.MTLComputePipelineState Compute;
    internal RasterizationState Rasterization;
    internal Mtl.MTLPrimitiveType PrimitiveType;
    internal Mtl.MTLSize Threads;
    internal Mtl.MTLSize ObjectThreads;
    internal bool Mesh;

    /// <summary>Releases the pipeline after every recorded and executing use has finished.</summary>
    public override void Destroy()
    {
        using Mtl.NSAutoreleasePool pool = new();
        if (Render.NativePtr != 0) MetalBackend.RemoveResident(Owner, Render);
        if (Compute.NativePtr != 0) MetalBackend.RemoveResident(Owner, Compute);
        Render.Dispose();
        Compute.Dispose();
    }
}

internal sealed unsafe partial class MetalCommandPool : GPUCommandPool
{
    internal MetalDevice Owner = null!;
    internal MetalCommandBuffer? First;
    internal MetalCommandBuffer? Last;
    internal MetalCommandBuffer? NextBuffer;
    internal MetalQueueKind Kind;
    internal uint QueueIndex;
    internal DepthStateChunk DepthStates = null!;

    private static bool SameStencil(in StencilFaceState a, in StencilFaceState b) =>
        a.Compare == b.Compare && a.Fail == b.Fail && a.Pass == b.Pass && a.DepthFail == b.DepthFail;

    private static bool SameDepth(in DepthStencilState a, in DepthStencilState b) =>
        a.DepthTest == b.DepthTest && a.DepthWrite == b.DepthWrite && a.DepthCompare == b.DepthCompare && a.StencilTest == b.StencilTest &&
        a.StencilReadMask == b.StencilReadMask && a.StencilWriteMask == b.StencilWriteMask &&
        SameStencil(in a.Front, in b.Front) && SameStencil(in a.Back, in b.Back);

    private static void StencilDescriptor(Mtl.MTLStencilDescriptor descriptor, in StencilFaceState face, in DepthStencilState state)
    {
        descriptor.StencilCompareFunction = (Mtl.MTLCompareFunction)face.Compare;
        descriptor.StencilFailureOperation = (Mtl.MTLStencilOperation)face.Fail;
        descriptor.DepthFailureOperation = (Mtl.MTLStencilOperation)face.DepthFail;
        descriptor.DepthStencilPassOperation = (Mtl.MTLStencilOperation)face.Pass;
        descriptor.ReadMask = state.StencilReadMask;
        descriptor.WriteMask = state.StencilWriteMask;
    }

    internal Mtl.MTLDepthStencilState DepthState(in DepthStencilState state, bool creating = false)
    {
        MetalDevice device = Owner;
        ref DepthStateChunk chunk = ref DepthStates;
        while (chunk != null)
        {
            for (uint i = 0; i < chunk.Count; ++i)
                if (SameDepth(in chunk.Entries[(int)i].Desc, in state)) return chunk.Entries[(int)i].State;
            if (chunk.Count < 64) break;
            chunk = ref chunk.Next;
        }
        if (chunk == null) chunk = new DepthStateChunk();
        Mtl.MTLDepthStencilDescriptor descriptor = new();
        descriptor.DepthCompareFunction = state.DepthTest ? (Mtl.MTLCompareFunction)state.DepthCompare : Mtl.MTLCompareFunction.Always;
        descriptor.IsDepthWriteEnabled = state.DepthWrite && state.DepthTest;
        if (state.StencilTest)
        {
            Mtl.MTLStencilDescriptor front = new();
            Mtl.MTLStencilDescriptor back = new();
            StencilDescriptor(front, in state.Front, in state);
            StencilDescriptor(back, in state.Back, in state);
            descriptor.FrontFaceStencil = front;
            descriptor.BackFaceStencil = back;
            front.Dispose();
            back.Dispose();
        }
        Mtl.MTLDepthStencilState result = device.MtlDevice.NewDepthStencilState(descriptor);
        descriptor.Dispose();
        if (result.NativePtr == 0)
        {
            if (creating) throw MetalBackend.CreationFailure(default, "command pool depth state");
            Backend.RequireError(Error.DriverError, "Metal depth state");
        }
        chunk.Entries[chunk.Count++] = new MetalDepthStateEntry { Desc = state, State = result };
        return result;
    }

    /// <summary>Recycles every command buffer while leaving acquired images owned by their swapchains.</summary>
    public override void Reset()
    {
        using Mtl.NSAutoreleasePool autorelease = new();
        for (MetalCommandBuffer? commands = First; commands != null; commands = commands.Next)
            commands.ResetRecording();
        NextBuffer = First;
    }

    /// <summary>Releases the pool and its command buffers.</summary>
    public override void Destroy()
    {
        using Mtl.NSAutoreleasePool autorelease = new();
        Reset();
        for (MetalCommandBuffer? commands = First; commands != null;)
        {
            MetalCommandBuffer? next = commands.Next;
            commands.DestroyContext();
            commands = next;
        }
        for (DepthStateChunk chunk = DepthStates; chunk != null;)
        {
            DepthStateChunk next = chunk.Next;
            for (uint i = 0; i < chunk.Count; ++i) chunk.Entries[(int)i].State.Dispose();
            chunk = next;
        }
    }
}

internal sealed unsafe partial class MetalCommandBuffer : GPUCommandBuffer
{
    public readonly MetalDevice Owner;
    public readonly MetalCommandPool Pool;
    public readonly NativeCommandBuffer NativeBuffers;
    public MetalCommandBuffer? Next;
    public uint NativeCount;
    public MetalTimestampSlot[]? Timestamps;
    public Mtl.MTLSharedEvent Retirement;
    public ulong RetirementValue;
    public bool Recording;
    public bool Ended;
    public bool UsesSwapchain;
    public MetalSwapchain? AcquiredSwapchain;
    private readonly Mtl.MTL4ArgumentTable Arguments;
    private readonly Mtl.MTL4RenderPassDescriptor Pass;
    private Mtl.MTL4CommandBuffer Commands;
    private NativeCommandBuffer Native;
    private ulong RootAddress;
    private Mtl.MTL4ComputeCommandEncoder Compute;
    private Mtl.MTL4RenderCommandEncoder Render;
    private uint ColorResolveMask;
    private MetalPso? Pipeline;

    /// <summary>Creates the command buffer and its reusable recording state.</summary>
    public MetalCommandBuffer(MetalCommandPool pool)
    {
        Pool = pool;
        Owner = pool.Owner;
        NativeBuffers = Native = new NativeCommandBuffer(Owner.MtlDevice);
        try
        {
            using Mtl.MTL4ArgumentTableDescriptor descriptor = new() { MaxBufferBindCount = MetalInterop.ArgRayQuerySceneIndex + 1, InitializeBindings = true };
            if (descriptor.NativePtr == 0) throw MetalBackend.CreationFailure(default, "command argument table descriptor");
            Mtl.NSError error = default;
            Arguments = Owner.MtlDevice.NewArgumentTable(descriptor, ref error);
            if (Arguments.NativePtr == 0) throw MetalBackend.CreationFailure(error, "command argument table");
            Pass = new Mtl.MTL4RenderPassDescriptor();
            if (Pass.NativePtr == 0) throw MetalBackend.CreationFailure(default, "command render pass descriptor");
            if (Owner.TimestampQueryCount == 0) return;
            Timestamps = new MetalTimestampSlot[Owner.TimestampQueryCount];
            Owner.AllocateTimestamps(Timestamps);
        }
        catch (GPUException)
        {
            DestroyContext();
            throw;
        }
    }
}

internal sealed unsafe partial class MetalDevice : GPUDevice
{
    private static Mtl.MTLTextureDescriptor TextureDescriptor(in TextureDesc desc)
    {
        Mtl.MTLTextureDescriptor result = new();
        result.TextureType = desc.SampleCount > 1
            ? desc.Type == TextureType.TwoDArray ? Mtl.MTLTextureType.Type2DMultisampleArray : Mtl.MTLTextureType.Type2DMultisample
            : MetalInterop.MtlTextureType(desc.Type);
        result.PixelFormat = MetalInterop.PixelFormat(desc.Format);
        result.Width = desc.Extent.X;
        result.Height = desc.Extent.Y;
        result.Depth = desc.Extent.Z;
        result.MipmapLevelCount = desc.MipLevels;
        result.ArrayLength = desc.Type == TextureType.CubeArray ? desc.LayerCount / 6 :
                             desc.Type == TextureType.TwoDArray ? desc.LayerCount : 1;
        result.SampleCount = desc.SampleCount;
        result.StorageMode = Mtl.MTLStorageMode.Private;
        result.HazardTrackingMode = Mtl.MTLHazardTrackingMode.Untracked;
        result.Usage = Mtl.MTLTextureUsage.Unknown;
        if (Backend.HasFlag(desc.Usage, TextureUsage.Sampled)) result.Usage |= Mtl.MTLTextureUsage.ShaderRead;
        if (Backend.HasFlag(desc.Usage, TextureUsage.Storage)) result.Usage |= Mtl.MTLTextureUsage.ShaderRead | Mtl.MTLTextureUsage.ShaderWrite;
        if (Backend.HasFlag(desc.Usage, TextureUsage.ColorAttachment) || Backend.HasFlag(desc.Usage, TextureUsage.DepthStencilAttachment))
            result.Usage |= Mtl.MTLTextureUsage.RenderTarget;
        if (desc.MutableFormat || Gpu.GetTextureFormatInfo(desc.Format).Stencil) result.Usage |= Mtl.MTLTextureUsage.PixelFormatView;
        return result;
    }

    /// <summary>Returns the texture size and placement alignment in a texture heap.</summary>
    public override SizeAlign GetTextureSizeAlign(TextureDesc desc)
    {
        if (!Backend.SupportsTextureSamples(in desc)) return default;
        using Mtl.NSAutoreleasePool pool = new();
        if (!SupportsTextureFormat(desc.Format, desc.Usage))
        {
            MetalInterop.ReportError(default, "unsupported texture format or usage");
            return default;
        }
        Mtl.MTLTextureDescriptor descriptor = TextureDescriptor(desc);
        Mtl.MTLSizeAndAlign result = MtlDevice.HeapTextureSizeAndAlign(descriptor);
        descriptor.Dispose();
        if (result.size == 0 || result.align == 0)
        {
            MetalInterop.ReportError(default, "texture memory requirements");
            return default;
        }
        Debug.Assert(Capabilities.TextureHeapAlignment % result.align == 0);
        return new SizeAlign { Size = result.size, Align = result.align };
    }

    /// <summary>Places a texture in a heap.</summary>
    /// <param name="desc">The texture description.</param>
    /// <param name="heap">The backing texture heap.</param>
    /// <param name="offset">The aligned placement offset in bytes.</param>
    /// <returns>The texture.</returns>
    public override GPUTexture CreateTexture(TextureDesc desc, GPUTextureHeap heap, ulong offset)
    {
        Backend.RequireTextureSamples(in desc);
        if (!SupportsTextureFormat(desc.Format, desc.Usage))
            throw MetalBackend.CreationFailure(default, $"unsupported texture format {desc.Format} or usage {desc.Usage}", Error.Unsupported);
        MetalTextureHeapOwner owner = (MetalTextureHeapOwner)heap.Owner!;
        using Mtl.NSAutoreleasePool pool = new();
        Debug.Assert(heap.Owner != null && owner.Device == this);
        using Mtl.MTLTextureDescriptor descriptor = TextureDescriptor(desc);
        if (descriptor.NativePtr == 0) throw MetalBackend.CreationFailure(default, "texture descriptor");
        Mtl.MTLTexture texture = owner.Heap.NewTexture(descriptor, offset);
        if (texture.NativePtr == 0) throw MetalBackend.CreationFailure(default, "texture");
        if (ShaderValidation) MetalBackend.AddResident(this, texture);
        return new MetalTexture { Owner = this, Native = texture, Desc = desc };
    }

    /// <summary>Creates a bindless texture descriptor heap.</summary>
    /// <param name="capacity">The number of descriptor slots.</param>
    /// <returns>The descriptor heap.</returns>
    public override GPUTextureDescriptorHeap CreateTextureDescriptorHeap(uint capacity)
    {
        // Avoid MTLTextureViewPool: macOS 26.5.1 (25F80) AGXMetalG16G corrupts device texture lookups when a view pool is allocated.
        using Mtl.NSAutoreleasePool pool = new();
        ulong byteCount = (ulong)capacity * sizeof(ulong);
        GPUHeap resourceIds = CreateGPUHeap(byteCount);
        NativeMemory.Clear(resourceIds.Range.Cpu, (nuint)byteCount);
        return new MetalTextureDescriptorHeap(this, capacity, resourceIds);
    }

    /// <summary>Creates a sampler descriptor heap.</summary>
    /// <param name="capacity">The number of descriptor slots.</param>
    /// <returns>The descriptor heap.</returns>
    public override GPUSamplerDescriptorHeap CreateSamplerDescriptorHeap(uint capacity)
    {
        using Mtl.NSAutoreleasePool pool = new();
        MetalSamplerDescriptorHeap result = new() { Owner = this, Capacity = capacity };
        result.Buffer = MtlDevice.NewBuffer((ulong)capacity * (ulong)sizeof(Mtl.MTLResourceID), Mtl.MTLResourceOptions.ResourceStorageModeShared);
        if (result.Buffer.NativePtr == 0) throw MetalBackend.CreationFailure(default, "sampler descriptor heap");
        result.Samplers = new Mtl.MTLSamplerState[capacity];
        NativeMemory.Fill((void*)result.Buffer.Contents, (nuint)(capacity * sizeof(Mtl.MTLResourceID)), 0);
        MetalBackend.AddResident(this, result.Buffer);
        return result;
    }

    private Mtl.MTL4LibraryFunctionDescriptor ShaderFunction(ShaderStage stage)
    {
        if (stage.Code.IsEmpty) return default;
        using Mtl.MTLLibrary library = ShaderLibrary(stage.Code, stage.EntryPoint);
        Mtl.MTL4LibraryFunctionDescriptor function = new() { Library = library, Name = stage.EntryPoint };
        if (function.NativePtr == 0) throw MetalBackend.CreationFailure(default, $"shader function descriptor for {stage.EntryPoint}");
        return function;
    }

    private static void ColorTargets(Mtl.MTL4RenderPipelineColorAttachmentDescriptorArray attachments, ReadOnlySpan<ColorTargetDesc> targets)
    {
        for (int i = 0; i < targets.Length; ++i)
        {
            Mtl.MTL4RenderPipelineColorAttachmentDescriptor attachment = attachments.Object((ulong)i);
            attachment.PixelFormat = MetalInterop.PixelFormat(targets[i].Format);
            attachment.WriteMask = (Mtl.MTLColorWriteMask)((((targets[i].WriteMask & 1) << 3) | ((targets[i].WriteMask & 2) << 1) |
                                                             ((targets[i].WriteMask & 4) >> 1) | ((targets[i].WriteMask & 8) >> 3)));
            attachment.BlendingState = targets[i].Blend.Enabled ? Mtl.MTL4BlendState.Enabled : Mtl.MTL4BlendState.Disabled;
            attachment.SourceRGBBlendFactor = MetalInterop.BlendFactor(targets[i].Blend.Color.Source);
            attachment.DestinationRGBBlendFactor = MetalInterop.BlendFactor(targets[i].Blend.Color.Destination);
            attachment.RgbBlendOperation = (Mtl.MTLBlendOperation)targets[i].Blend.Color.Operation;
            attachment.SourceAlphaBlendFactor = MetalInterop.BlendFactor(targets[i].Blend.Alpha.Source);
            attachment.DestinationAlphaBlendFactor = MetalInterop.BlendFactor(targets[i].Blend.Alpha.Destination);
            attachment.AlphaBlendOperation = (Mtl.MTLBlendOperation)targets[i].Blend.Alpha.Operation;
        }
    }

    /// <summary>Builds a vertex/pixel pipeline.</summary>
    /// <param name="desc">The shaders, output formats, rasterization state and vertex assembly mode.</param>
    /// <returns>The graphics pipeline.</returns>
    public override GPUPipeline CreateGraphicsPipeline(GraphicsPipelineDesc desc)
    {
        Backend.RequireRasterSamples(desc.SampleCount, desc.ColorTargets, desc.DepthFormat, desc.StencilFormat);
        Debug.Assert(!desc.Vertex.Code.IsEmpty, "Graphics PSOs require a vertex stage");
        using Mtl.NSAutoreleasePool pool = new();
        using Mtl.MTL4LibraryFunctionDescriptor vertex = ShaderFunction(desc.Vertex);
        using Mtl.MTL4LibraryFunctionDescriptor pixel = ShaderFunction(desc.Pixel);
        using Mtl.MTL4RenderPipelineDescriptor pipeline = new()
        {
            VertexFunctionDescriptor = vertex,
            FragmentFunctionDescriptor = pixel,
            InputPrimitiveTopology = MetalInterop.PrimitiveTopologyClass(desc.Topology),
            RasterSampleCount = desc.SampleCount,
        };
        if (pipeline.NativePtr == 0) throw MetalBackend.CreationFailure(default, "graphics pipeline descriptor");
        pipeline.EnableIndirectCommandBuffers();
        ColorTargets(pipeline.ColorAttachments, desc.ColorTargets);
        Mtl.NSError error = default;
        Mtl.MTLRenderPipelineState state = MtlCompiler.NewRenderPipelineState(pipeline, PipelineTaskOptions, ref error);
        if (state.NativePtr == 0) throw MetalBackend.CreationFailure(error, "graphics pipeline");
        if (PipelineSerializer.NativePtr != 0) Volatile.Write(ref PipelineCacheDirty, true);
        MetalBackend.AddResident(this, state);
        return new MetalPso
        {
            Owner = this,
            Render = state,
            Rasterization = desc.Rasterization,
            PrimitiveType = MetalInterop.PrimitiveType(desc.Topology),
        };
    }

    /// <summary>Builds a task/mesh/pixel pipeline.</summary>
    /// <param name="desc">The shaders, output formats, rasterization state and threadgroup dimensions.</param>
    /// <returns>The mesh pipeline.</returns>
    public override GPUPipeline CreateMeshPipeline(MeshPipelineDesc desc)
    {
        Backend.RequireRasterSamples(desc.SampleCount, desc.ColorTargets, desc.DepthFormat, desc.StencilFormat);
        Debug.Assert(!desc.Mesh.Code.IsEmpty, "Mesh PSOs require a mesh stage");
        using Mtl.NSAutoreleasePool pool = new();
        using Mtl.MTL4LibraryFunctionDescriptor task = ShaderFunction(desc.Task);
        using Mtl.MTL4LibraryFunctionDescriptor mesh = ShaderFunction(desc.Mesh);
        using Mtl.MTL4LibraryFunctionDescriptor pixel = ShaderFunction(desc.Pixel);
        Mtl.MTL4MeshRenderPipelineDescriptor pipeline = new()
        {
            ObjectFunctionDescriptor = task,
            MeshFunctionDescriptor = mesh,
            FragmentFunctionDescriptor = pixel,
            RequiredThreadsPerMeshThreadgroup = MetalInterop.MetalSize(desc.Mesh.ThreadgroupSize),
            RasterSampleCount = desc.SampleCount,
        };
        try
        {
            if (pipeline.NativePtr == 0) throw MetalBackend.CreationFailure(default, "mesh pipeline descriptor");
            if (task.NativePtr != 0) pipeline.RequiredThreadsPerObjectThreadgroup = MetalInterop.MetalSize(desc.Task.ThreadgroupSize);
            ColorTargets(pipeline.ColorAttachments, desc.ColorTargets);
            Mtl.NSError error = default;
            Mtl.MTLRenderPipelineState state = MtlCompiler.NewRenderPipelineState(pipeline, PipelineTaskOptions, ref error);
            if (state.NativePtr == 0) throw MetalBackend.CreationFailure(error, "mesh pipeline");
            if (PipelineSerializer.NativePtr != 0) Volatile.Write(ref PipelineCacheDirty, true);
            MetalBackend.AddResident(this, state);
            return new MetalPso
            {
                Owner = this,
                Render = state,
                Rasterization = desc.Rasterization,
                Threads = MetalInterop.MetalSize(desc.Mesh.ThreadgroupSize),
                ObjectThreads = MetalInterop.MetalSize(desc.Task.ThreadgroupSize),
                Mesh = true,
            };
        }
        finally
        {
            pipeline.Dispose();
        }
    }

    /// <summary>Builds a compute pipeline.</summary>
    /// <param name="compute">The compute shader and its threadgroup dimensions.</param>
    /// <returns>The compute pipeline.</returns>
    public override GPUPipeline CreateComputePipeline(ShaderStage compute)
    {
        Debug.Assert(!compute.Code.IsEmpty, "Compute PSOs require a compute stage");
        using Mtl.NSAutoreleasePool pool = new();
        using Mtl.MTL4LibraryFunctionDescriptor function = ShaderFunction(compute);
        using Mtl.MTL4ComputePipelineDescriptor descriptor = new()
        {
            ComputeFunctionDescriptor = function,
            RequiredThreadsPerThreadgroup = MetalInterop.MetalSize(compute.ThreadgroupSize),
        };
        if (descriptor.NativePtr == 0) throw MetalBackend.CreationFailure(default, "compute pipeline descriptor");
        Mtl.NSError error = default;
        Mtl.MTLComputePipelineState state = MtlCompiler.NewComputePipelineState(descriptor, PipelineTaskOptions, ref error);
        if (state.NativePtr == 0) throw MetalBackend.CreationFailure(error, "compute pipeline");
        if (PipelineSerializer.NativePtr != 0) Volatile.Write(ref PipelineCacheDirty, true);
        MetalBackend.AddResident(this, state);
        return new MetalPso { Owner = this, Compute = state, Threads = MetalInterop.MetalSize(compute.ThreadgroupSize) };
    }

    internal void AllocateTimestamps(MetalTimestampSlot[] slots)
    {
        uint allocated = 0;
        for (;;)
        {
            CounterPage head = Volatile.Read(ref CounterPages);
            uint published = 0;
            for (CounterPage page = head; page != null; page = page.Next)
            {
                ++published;
                for (uint word = 0; word < 64; ++word)
                {
                    ulong occupied = Volatile.Read(ref page.occupied[(int)word]);
                    while (occupied != ~0ul)
                    {
                        ulong available = ~occupied;
                        ulong claim = 0;
                        for (uint i = allocated; i < TimestampQueryCount && available != 0; ++i)
                        {
                            claim |= 1ul << BitOperations.TrailingZeroCount(available);
                            available &= available - 1;
                        }
                        ulong observed = Interlocked.CompareExchange(ref page.occupied[(int)word], occupied | claim, occupied);
                        if (observed != occupied)
                        {
                            occupied = observed;
                            continue;
                        }
                        while (claim != 0)
                        {
                            uint bit = (uint)BitOperations.TrailingZeroCount(claim);
                            slots[allocated++] = new MetalTimestampSlot { Heap = page.Heap, Page = page, Index = word * 64 + bit };
                            claim &= claim - 1;
                        }
                        if (allocated == TimestampQueryCount) return;
                        break;
                    }
                }
            }
            if (Volatile.Read(ref CounterPages) != head) continue;
            int pageCount = Volatile.Read(ref CounterPageCount);
            if (pageCount == 32)
            {
                if (published != 32) continue;
                throw MetalBackend.CreationFailure(default, "timestamp storage capacity exhausted");
            }
            if (Interlocked.CompareExchange(ref CounterPageCount, pageCount + 1, pageCount) != pageCount) continue;
            if (Volatile.Read(ref CounterPages) != head)
            {
                Interlocked.Decrement(ref CounterPageCount);
                continue;
            }
            CounterPage created = new();
            try
            {
                using Mtl.MTL4CounterHeapDescriptor counters = new() { Type = Mtl.MTL4CounterHeapType.Timestamp, Count = 4096 };
                if (counters.NativePtr == 0) throw MetalBackend.CreationFailure(default, "timestamp storage descriptor");
                Mtl.NSError error = default;
                created.Heap = MtlDevice.NewCounterHeap(counters, ref error);
                if (created.Heap.NativePtr == 0) throw MetalBackend.CreationFailure(error, "timestamp storage");
            }
            catch (GPUException)
            {
                created.Heap.Dispose();
                Interlocked.Decrement(ref CounterPageCount);
                throw;
            }
            // Reserve the count before creation and re-verify the page list; every published page was retained at creation.
            CounterPage observedHead = head;
            for (;;)
            {
                created.Next = observedHead;
                CounterPage exchanged = Interlocked.CompareExchange(ref CounterPages, created, observedHead);
                if (exchanged == observedHead) break;
                observedHead = exchanged;
            }
        }
    }

    /// <summary>Creates a command pool for the given queue.</summary>
    /// <param name="queueIndex">The queue the pool records commands for.</param>
    /// <returns>The command pool.</returns>
    public override GPUCommandPool CreateCommandPool(uint queueIndex)
    {
        using Mtl.NSAutoreleasePool pool = new();
        Debug.Assert(queueIndex < Capabilities.QueueCount);
        MetalCommandPool commandPool = new() { Owner = this, Kind = MtlQueues[queueIndex].Kind, QueueIndex = queueIndex };
        try
        {
            commandPool.DepthState(default, true);
            for (uint compare = 0; compare < 8; ++compare)
                for (uint write = 0; write < 2; ++write)
                    commandPool.DepthState(new DepthStencilState { DepthTest = true, DepthWrite = write != 0, DepthCompare = (CompareOp)compare }, true);
            return commandPool;
        }
        catch (GPUException)
        {
            commandPool.Destroy();
            throw;
        }
    }
}
