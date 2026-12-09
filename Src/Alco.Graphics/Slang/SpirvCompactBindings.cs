// Lowers Slang compiler bindless bindings and optional compact compatibility fallbacks to Vulkan 1.2 SPIR-V 1.5.

using System.Runtime.InteropServices;
using Alco.Graphics;

namespace Alco.Graphics.Slang;

[Flags]
internal enum CompactShaderCompat : byte
{
    None = 0,
    NoInt64 = 1 << 0,
    NoStorageImageReadWithoutFormat = 1 << 1,
    NoStorageImageArrayNonUniformIndexing = 1 << 2,
}

internal sealed class SpirvCompactBindings
{
    internal const int LoweringVersion = 1;

    private const int HeaderWords = 5;
    private const uint Int64 = 11, StorageImageExtendedFormats = 49, StorageImageReadWithoutFormat = 55;
    private const uint StorageImageArrayNonUniformIndexing = 5309, PhysicalStorageBufferAddresses = 5347, PhysicalStorageBuffer64 = 5348;
    private const uint UniformConstant = 0, PushConstant = 9, StorageBuffer = 12, PhysicalStorageBuffer = 5349;
    private const uint Block = 2, ArrayStride = 6, NonWritable = 24, Binding = 33, DescriptorSet = 34, Offset = 35, NonUniform = 5300, Aligned = 2;
    private const uint VariablePointersStorageBuffer = 4441, VariablePointers = 4442, UntypedPointersKhr = 4473, DescriptorHeapExt = 5128;
    private const uint MeshShadingNv = 5266, MeshShadingExt = 5283, BindlessTextureNv = 5390;

    private static readonly uint[] FloatCandidateFormats = [1, 2, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    private static readonly uint[] UIntCandidateFormats = [30, 31, 32, 33, 35, 36, 37, 38, 39];
    private static readonly uint[] SIntCandidateFormats = [21, 22, 23, 24, 25, 26, 27, 28, 29];

    private enum Op : ushort
    {
        Name = 5, Line = 8, MemoryModel = 14, EntryPoint = 15, Capability = 17, TypeInt = 21, TypeFloat = 22, TypeVector = 23,
        TypeMatrix = 24, TypeImage = 25, TypeSampler = 26, TypeArray = 28, TypeRuntimeArray = 29, TypeStruct = 30,
        TypePointer = 32, Constant = 43, ConstantNull = 46, Function = 54, FunctionParameter = 55, FunctionEnd = 56,
        FunctionCall = 57, Variable = 59, Load = 61, Store = 62, CopyMemory = 63, CopyMemorySized = 64, AccessChain = 65,
        InBoundsAccessChain = 66, PtrAccessChain = 67, ArrayLength = 68, InBoundsPtrAccessChain = 70, Decorate = 71,
        MemberDecorate = 72, VectorShuffle = 79, CompositeExtract = 81, CopyObject = 83, ImageRead = 98, ConvertUToPtr = 120,
        Bitcast = 124, Select = 169, Phi = 245, SelectionMerge = 247, Label = 248, Branch = 249, Switch = 251,
        NoLine = 317, ImageSparseRead = 320,
    }

    private enum Resource : byte { Other, Root, Table, SampledImage, StorageImage, Sampler }

    private enum ScalarKind : byte { Other, Float32, UInt32, SInt32 }

    private struct Id
    {
        public Resource Resource;
        public ScalarKind Scalar;
        public byte VectorCount;
        public uint Set;
        public uint BindingPlusOne;
        public bool ReadOnly;
        public bool NonUniform;
        public uint Type;
        public uint Alignment;
        public uint PhysicalType;
        public uint FunctionBase;
    }

    private readonly record struct ImageTypeKey(uint SampledType, uint Dim, uint Depth, uint Arrayed, uint Ms, uint Sampled, uint Format);

    private readonly record struct StorageImageOrigin(uint VarId, uint IndexId, uint ImageTypeId, bool PtrNonUniform, bool ValNonUniform);

    private sealed class TypedStorageVariant
    {
        public uint FormatId;
        public uint ImageTypeId;
        public bool IsNewImageType;
        public uint RuntimeArrayTypeId;
        public uint ArrayPtrTypeId;
        public uint ImagePtrTypeId;
        public uint VariableId;
    }

    private sealed class TypedStorageFamily
    {
        public ImageTypeKey BaseKey;
        public required TypedStorageVariant[] Variants;
    }

    private sealed class RewrittenRead
    {
        public StorageImageOrigin Origin;
        public required TypedStorageFamily Family;
        public uint Vec4TypeId;
        public uint OrigResultTypeId;
        public uint OrigResultId;
        public uint[]? CasePtrIds;
        public uint[]? CaseValIds;
    }

    private readonly Id[] _ids;
    private readonly string _entryPoint;
    private readonly bool _noInt64;
    private readonly bool _noStorageReadWithoutFormat;
    private readonly bool _noStorageArrayNonUniform;
    private readonly List<uint> _newPhysicalPointees = [];
    private readonly List<uint> _functionBuffers = [];
    private readonly List<uint> _output = [];
    private readonly Dictionary<uint, ImageTypeKey> _imageTypeKeys = [];
    private readonly Dictionary<ImageTypeKey, uint> _existingImageTypes = [];
    private readonly Dictionary<uint, uint> _vec4Types = [];
    private readonly List<(uint Vec4TypeId, uint ElemTypeId)> _newVec4Types = [];
    private readonly Dictionary<uint, uint> _vec4Nulls = [];
    private readonly Dictionary<uint, uint> _valueTypes = [];
    private readonly Dictionary<uint, (uint VarId, uint IndexId, bool PtrNonUniform)> _storagePtrOrigins = [];
    private readonly Dictionary<uint, StorageImageOrigin> _storageValOrigins = [];
    private readonly Dictionary<ImageTypeKey, TypedStorageFamily> _storageFamilies = [];
    private readonly List<TypedStorageFamily> _storageFamilyOrder = [];
    private readonly Dictionary<uint, RewrittenRead> _rewrittenReads = [];
    private readonly List<uint> _nonUniformDecorations = [];
    private readonly Dictionary<uint, uint> _blockExitLabels = [];

    private uint _nextId;
    private uint _uint32;
    private uint _uint64;
    private uint _uvec2;
    private uint _constZeroU32;
    private bool _hasInt64;
    private bool _hasPhysicalAddresses;
    private bool _hasRawBuffers;
    private bool _hasCapStorageReadWithoutFormat;
    private bool _hasCapStorageExtendedFormats;
    private bool _hasCapStorageArrayNonUniform;
    private bool _hasUnknownStorageReads;
    private uint _pushVariable;
    private uint _pushAddressType;
    private uint _rootMember;
    private uint _tableMember;
    private uint _tagTableMember;
    private uint _tagArrayType;
    private uint _tagBlockType;
    private uint _tagBlockPtrType;
    private uint _tagElemPtrType;
    private uint _functionTagBase;
    private bool _needsTagBaseInFunction;

    private SpirvCompactBindings(uint bound, string entryPoint, CompactShaderCompat compat)
    {
        _ids = new Id[bound];
        _entryPoint = entryPoint;
        _nextId = bound;
        _noInt64 = (compat & CompactShaderCompat.NoInt64) != 0;
        _noStorageReadWithoutFormat = (compat & CompactShaderCompat.NoStorageImageReadWithoutFormat) != 0;
        _noStorageArrayNonUniform = (compat & CompactShaderCompat.NoStorageImageArrayNonUniformIndexing) != 0;
    }

    internal static uint StorageImageFormatId(Format format) => format switch
    {
        Format.Rgba32Float => 1,
        Format.Rgba16Float => 2,
        Format.R32Float => 3,
        Format.Rgba8Unorm => 4,
        Format.Rg32Float => 6,
        Format.Rg16Float => 7,
        Format.Rg11b10Float => 8,
        Format.R16Float => 9,
        Format.Rgba16Unorm => 10,
        Format.Rgb10a2Unorm => 11,
        Format.Rg16Unorm => 12,
        Format.Rg8Unorm => 13,
        Format.R16Unorm => 14,
        Format.R8Unorm => 15,
        Format.Rgba32Uint => 30,
        Format.Rgba16Uint => 31,
        Format.Rgba8Uint => 32,
        Format.R32Uint => 33,
        Format.Rg32Uint => 35,
        Format.Rg16Uint => 36,
        Format.Rg8Uint => 37,
        Format.R16Uint => 38,
        Format.R8Uint => 39,
        _ => 0,
    };

    internal static byte[] Lower(byte[] code, string entryPoint, CompactShaderCompat compat = CompactShaderCompat.None)
    {
        Span<uint> words = MemoryMarshal.Cast<byte, uint>(code.AsSpan());
        if (code.Length % sizeof(uint) != 0 || words.Length < HeaderWords || words[0] != 0x07230203 || words[1] != 0x00010500 || words[3] == 0)
            throw new ShaderCompilationException($"Vulkan Compact shader '{entryPoint}' requires SPIR-V 1.5.");

        SpirvCompactBindings lowering = new(words[3], entryPoint, compat);
        lowering.ScanModule(words[HeaderWords..]);
        if (lowering._noStorageReadWithoutFormat)
            lowering.PlanStorageImageReads(words[HeaderWords..]);

        bool stripCap55 = lowering._noStorageReadWithoutFormat && lowering._hasCapStorageReadWithoutFormat;
        if (!lowering._hasRawBuffers && !lowering._hasUnknownStorageReads && !stripCap55)
        {
            lowering.RemapDescriptorSets(words[HeaderWords..]);
            return code;
        }

        if (lowering._hasRawBuffers)
            lowering.PlanPhysicalPointers(words[HeaderWords..]);
        return lowering.EmitModule(words);
    }

    private void ScanModule(ReadOnlySpan<uint> remaining)
    {
        while (!remaining.IsEmpty)
        {
            ReadOnlySpan<uint> instruction = Next(ref remaining, out Op op);
            switch (op)
            {
                case Op.Capability:
                    _hasInt64 |= instruction[1] == Int64;
                    _hasPhysicalAddresses |= instruction[1] == PhysicalStorageBufferAddresses;
                    _hasCapStorageReadWithoutFormat |= instruction[1] == StorageImageReadWithoutFormat;
                    _hasCapStorageExtendedFormats |= instruction[1] == StorageImageExtendedFormats;
                    _hasCapStorageArrayNonUniform |= instruction[1] == StorageImageArrayNonUniformIndexing;
                    if (instruction[1] is VariablePointersStorageBuffer or VariablePointers or UntypedPointersKhr or DescriptorHeapExt or
                        MeshShadingNv or MeshShadingExt or BindlessTextureNv)
                        throw Unsupported($"SPIR-V capability {instruction[1]} is outside the compact binding profile.");
                    break;
                case Op.Decorate:
                    ref Id decorated = ref _ids[instruction[1]];
                    if (instruction[2] == DescriptorSet) decorated.Set = instruction[3];
                    else if (instruction[2] == Binding) decorated.BindingPlusOne = instruction[3] + 1;
                    else if (instruction[2] == NonWritable) decorated.ReadOnly = true;
                    else if (instruction[2] == NonUniform) decorated.NonUniform = true;
                    break;
                case Op.TypeInt:
                    _ids[instruction[1]].Alignment = instruction[2] / 8;
                    if (instruction[2] == 32)
                    {
                        _ids[instruction[1]].Scalar = instruction[3] == 0 ? ScalarKind.UInt32 : ScalarKind.SInt32;
                        if (instruction[3] == 0) _uint32 = instruction[1];
                    }
                    else if (instruction[2] == 64 && instruction[3] == 0)
                    {
                        _uint64 = instruction[1];
                    }
                    break;
                case Op.TypeFloat:
                    _ids[instruction[1]].Alignment = instruction[2] / 8;
                    if (instruction[2] == 32) _ids[instruction[1]].Scalar = ScalarKind.Float32;
                    break;
                case Op.TypeImage:
                    if (instruction[3] < 5 && instruction[7] is 1 or 2)
                        _ids[instruction[1]].Resource = instruction[7] == 1 ? Resource.SampledImage : Resource.StorageImage;
                    if (instruction.Length >= 9)
                    {
                        ImageTypeKey key = new(instruction[2], instruction[3], instruction[4], instruction[5], instruction[6], instruction[7], instruction[8]);
                        _imageTypeKeys[instruction[1]] = key;
                        _existingImageTypes[key] = instruction[1];
                    }
                    break;
                case Op.TypeSampler:
                    _ids[instruction[1]].Resource = Resource.Sampler;
                    break;
                case Op.TypeRuntimeArray:
                    _ids[instruction[1]].Type = instruction[2];
                    goto case Op.TypeArray;
                case Op.TypeVector:
                    _ids[instruction[1]].Type = instruction[2];
                    _ids[instruction[1]].VectorCount = (byte)instruction[3];
                    _ids[instruction[1]].Alignment = _ids[instruction[2]].Alignment;
                    if (instruction[2] == _uint32 && instruction[3] == 2) _uvec2 = instruction[1];
                    if (instruction[3] == 4) _vec4Types[instruction[2]] = instruction[1];
                    break;
                case Op.TypeMatrix:
                case Op.TypeArray:
                    _ids[instruction[1]].Alignment = _ids[instruction[2]].Alignment;
                    break;
                case Op.TypeStruct:
                    ref uint alignment = ref _ids[instruction[1]].Alignment;
                    foreach (uint member in instruction[2..]) alignment = Math.Max(alignment, _ids[member].Alignment);
                    break;
                case Op.TypePointer:
                    _ids[instruction[1]].Type = instruction[3];
                    if (instruction[2] == PhysicalStorageBuffer)
                        _ids[instruction[3]].PhysicalType = instruction[1];
                    break;
                case Op.Variable:
                    uint id = instruction[2];
                    ref Id variable = ref _ids[id];
                    if (instruction[3] == PushConstant)
                        throw Unsupported("The push-constant block is reserved for root and buffer-table addresses.");
                    if (variable.BindingPlusOne == 0) break;
                    if (variable.Set == 1 && instruction[3] == UniformConstant)
                    {
                        uint array = _ids[instruction[1]].Type;
                        Resource resource = _ids[_ids[array].Type].Resource;
                        if ((variable.BindingPlusOne, resource) is (1, Resource.Sampler) or (3, Resource.SampledImage) or (4, Resource.StorageImage))
                        {
                            variable.Resource = resource;
                            break;
                        }
                    }
                    if (variable.Set == 0 && instruction[3] == StorageBuffer && variable.ReadOnly && variable.BindingPlusOne is 1 or 4)
                    {
                        variable.Resource = variable.BindingPlusOne == 1 ? Resource.Root : Resource.Table;
                        variable.Type = instruction[1];
                        _hasRawBuffers = true;
                        break;
                    }
                    throw Unsupported($"Descriptor set {variable.Set}, binding {variable.BindingPlusOne - 1} is not supported by the compact binding ABI.");
                case Op.Function:
                    goto Done;
            }
        }
    Done:
        if (_noInt64 && (_hasInt64 || _uint64 != 0))
            throw Unsupported("Shader requires shaderInt64, which is unavailable on this device.");
        if (_noStorageArrayNonUniform && _hasCapStorageArrayNonUniform)
            throw Unsupported("Shader requires shaderStorageImageArrayNonUniformIndexing, which is unavailable on this device.");
    }

    private void PlanStorageImageReads(ReadOnlySpan<uint> remaining)
    {
        bool inFunctions = false;
        while (!remaining.IsEmpty)
        {
            ReadOnlySpan<uint> instruction = Next(ref remaining, out Op op);
            if (op == Op.Function)
            {
                inFunctions = true;
                continue;
            }
            if (!inFunctions) continue;

            switch (op)
            {
                case Op.AccessChain or Op.InBoundsAccessChain when instruction.Length == 5 && _ids[instruction[3]].Resource == Resource.StorageImage:
                    _storagePtrOrigins[instruction[2]] = (instruction[3], instruction[4], _ids[instruction[2]].NonUniform || _ids[instruction[4]].NonUniform);
                    break;
                case Op.Load when instruction.Length >= 4:
                    _valueTypes[instruction[2]] = instruction[1];
                    if (_storagePtrOrigins.TryGetValue(instruction[3], out (uint VarId, uint IndexId, bool PtrNonUniform) ptrOrigin))
                    {
                        _storageValOrigins[instruction[2]] = new StorageImageOrigin(
                            ptrOrigin.VarId, ptrOrigin.IndexId, instruction[1], ptrOrigin.PtrNonUniform, _ids[instruction[2]].NonUniform);
                    }
                    break;
                case Op.CopyObject when instruction.Length >= 4:
                    _valueTypes[instruction[2]] = instruction[1];
                    if (_storagePtrOrigins.TryGetValue(instruction[3], out var copiedPtr))
                        _storagePtrOrigins[instruction[2]] = copiedPtr;
                    if (_storageValOrigins.TryGetValue(instruction[3], out StorageImageOrigin copiedVal))
                    {
                        _storageValOrigins[instruction[2]] = copiedVal with
                        {
                            ValNonUniform = copiedVal.ValNonUniform || _ids[instruction[2]].NonUniform,
                        };
                    }
                    break;
                case Op.Phi or Op.FunctionParameter or Op.Select when instruction.Length >= 3:
                    _valueTypes[instruction[2]] = instruction[1];
                    break;
                case Op.ImageSparseRead when instruction.Length >= 4:
                    if (!_valueTypes.TryGetValue(instruction[3], out uint sparseType) ||
                        !_imageTypeKeys.TryGetValue(sparseType, out ImageTypeKey sparseKey) ||
                        sparseKey.Format == 0)
                    {
                        throw Unsupported("Sparse read from an Unknown-format storage image is unsupported without shaderStorageImageReadWithoutFormat.");
                    }
                    break;
                case Op.ImageRead when instruction.Length >= 5:
                    if (_valueTypes.TryGetValue(instruction[3], out uint imageType) &&
                        _imageTypeKeys.TryGetValue(imageType, out ImageTypeKey imageKey) &&
                        imageKey.Format != 0)
                    {
                        break;
                    }
                    if (!_storageValOrigins.TryGetValue(instruction[3], out StorageImageOrigin origin))
                        throw Unsupported("Cannot lower an Unknown-format storage image read whose descriptor index cannot be traced locally.");
                    if (!_imageTypeKeys.TryGetValue(origin.ImageTypeId, out ImageTypeKey baseKey))
                        throw Unsupported("Storage image read references an unrecognized image type.");

                    uint[] candidateFormats = _ids[baseKey.SampledType].Scalar switch
                    {
                        ScalarKind.Float32 => FloatCandidateFormats,
                        ScalarKind.UInt32 => UIntCandidateFormats,
                        ScalarKind.SInt32 => SIntCandidateFormats,
                        _ => throw Unsupported("Storage image read uses an unsupported sampled scalar type for typed lowering."),
                    };

                    TypedStorageFamily family = GetOrCreateStorageFamily(baseKey, candidateFormats);
                    if (!_vec4Types.TryGetValue(baseKey.SampledType, out uint vec4Type))
                    {
                        vec4Type = _nextId++;
                        _vec4Types[baseKey.SampledType] = vec4Type;
                        _newVec4Types.Add((vec4Type, baseKey.SampledType));
                    }
                    if (!_vec4Nulls.ContainsKey(vec4Type))
                        _vec4Nulls[vec4Type] = _nextId++;
                    if (_constZeroU32 == 0)
                        _constZeroU32 = _nextId++;

                    uint origResultType = instruction[1];
                    uint origResultId = instruction[2];
                    if (origResultType != vec4Type)
                    {
                        bool validScalar = origResultType == baseKey.SampledType && _ids[origResultType].VectorCount == 0;
                        bool validSubVec = _ids[origResultType].Type == baseKey.SampledType && _ids[origResultType].VectorCount is 2 or 3;
                        if (!validScalar && !validSubVec)
                            throw Unsupported("Storage image read result type does not match the image sampled type.");
                    }

                    uint[]? casePtrIds = null;
                    uint[]? caseValIds = null;
                    if (origin.PtrNonUniform || origin.ValNonUniform)
                    {
                        casePtrIds = new uint[family.Variants.Length];
                        caseValIds = new uint[family.Variants.Length];
                        for (int i = 0; i < family.Variants.Length; i++)
                        {
                            casePtrIds[i] = _nextId++;
                            caseValIds[i] = _nextId++;
                            if (origin.PtrNonUniform) _nonUniformDecorations.Add(casePtrIds[i]);
                            if (origin.ValNonUniform) _nonUniformDecorations.Add(caseValIds[i]);
                        }
                    }

                    if (!_hasUnknownStorageReads)
                    {
                        _hasUnknownStorageReads = true;
                        _tagArrayType = _nextId++;
                        _tagBlockType = _nextId++;
                        _tagBlockPtrType = _nextId++;
                        _tagElemPtrType = _nextId++;
                        _tagTableMember = _nextId++;
                    }

                    _rewrittenReads[origResultId] = new RewrittenRead
                    {
                        Origin = origin,
                        Family = family,
                        Vec4TypeId = vec4Type,
                        OrigResultTypeId = origResultType,
                        OrigResultId = origResultId,
                        CasePtrIds = casePtrIds,
                        CaseValIds = caseValIds,
                    };
                    break;
            }
        }
    }

    private TypedStorageFamily GetOrCreateStorageFamily(ImageTypeKey baseKey, uint[] formats)
    {
        ImageTypeKey canonicalBase = baseKey with { Format = 0 };
        if (_storageFamilies.TryGetValue(canonicalBase, out TypedStorageFamily? existing))
            return existing;

        TypedStorageVariant[] variants = new TypedStorageVariant[formats.Length];
        for (int i = 0; i < formats.Length; i++)
        {
            uint formatId = formats[i];
            ImageTypeKey typedKey = canonicalBase with { Format = formatId };
            bool isNewImageType = false;
            if (!_existingImageTypes.TryGetValue(typedKey, out uint imageTypeId))
            {
                imageTypeId = _nextId++;
                _existingImageTypes[typedKey] = imageTypeId;
                isNewImageType = true;
            }
            variants[i] = new TypedStorageVariant
            {
                FormatId = formatId,
                ImageTypeId = imageTypeId,
                IsNewImageType = isNewImageType,
                RuntimeArrayTypeId = _nextId++,
                ArrayPtrTypeId = _nextId++,
                ImagePtrTypeId = _nextId++,
                VariableId = _nextId++,
            };
        }

        TypedStorageFamily created = new() { BaseKey = canonicalBase, Variants = variants };
        _storageFamilies[canonicalBase] = created;
        _storageFamilyOrder.Add(created);
        return created;
    }

    private void PlanPhysicalPointers(ReadOnlySpan<uint> remaining)
    {
        for (uint id = 1; id < _ids.Length; ++id)
        {
            if (IsRawBuffer(id)) PlanPhysicalType(_ids[_ids[id].Type].Type);
        }

        while (!remaining.IsEmpty)
        {
            ReadOnlySpan<uint> instruction = Next(ref remaining, out Op op);
            if (op is Op.AccessChain or Op.InBoundsAccessChain && IsRawBuffer(instruction[3]))
            {
                uint pointee = _ids[instruction[1]].Type;
                uint alignment = _ids[pointee].Alignment;
                if (alignment == 0) throw Unsupported("Cannot determine the scalar alignment of a root or buffer-table load.");
                _ids[instruction[2]].Alignment = alignment;
                PlanPhysicalType(pointee);
            }
            else if ((op is Op.AccessChain or Op.InBoundsAccessChain or Op.PtrAccessChain or Op.InBoundsPtrAccessChain or Op.ArrayLength or Op.CopyObject &&
                      IsRawPointer(instruction[3])) ||
                     (op is Op.Store or Op.CopyMemory or Op.CopyMemorySized && (IsRawPointer(instruction[1]) || IsRawPointer(instruction[2]))))
                throw Unsupported("Unsupported access to a root or buffer-table pointer.");
            else if (op == Op.FunctionCall)
            {
                foreach (uint argument in instruction[4..])
                {
                    if (IsRawPointer(argument)) throw Unsupported("A root or buffer-table pointer cannot escape to another function.");
                }
            }
        }
    }

    private bool IsRawBuffer(uint id) => _ids[id].Resource is Resource.Root or Resource.Table;

    private bool IsRawPointer(uint id) => IsRawBuffer(id) || _ids[id].Alignment != 0;

    private void PlanPhysicalType(uint pointee)
    {
        if (_ids[pointee].PhysicalType != 0) return;
        _ids[pointee].PhysicalType = _nextId++;
        _newPhysicalPointees.Add(pointee);
    }

    private uint EmittedSet(uint id) => _ids[id].Resource switch
    {
        Resource.Sampler => 3,
        Resource.StorageImage => 2,
        _ => _ids[id].Set,
    };

    private void RemapDescriptorSets(Span<uint> words)
    {
        for (int i = 0; i < words.Length; i += (int)(words[i] >> 16))
        {
            Op op = (Op)words[i];
            if (op == Op.Function) break;
            if (op == Op.Decorate && words[i + 2] == DescriptorSet) words[i + 3] = EmittedSet(words[i + 1]);
        }
    }

    private byte[] EmitModule(ReadOnlySpan<uint> words)
    {
        bool needsPushBlock = _hasRawBuffers || _hasUnknownStorageReads;
        _output.EnsureCapacity(words.Length + 512);
        _output.AddRange(words[..HeaderWords]);
        if (needsPushBlock && !_hasPhysicalAddresses) Emit(Op.Capability, PhysicalStorageBufferAddresses);
        if (needsPushBlock && !_noInt64 && !_hasInt64) Emit(Op.Capability, Int64);
        if (_hasUnknownStorageReads && !_hasCapStorageExtendedFormats) Emit(Op.Capability, StorageImageExtendedFormats);

        uint pushBlock = needsPushBlock ? _nextId++ : 0;
        if (needsPushBlock) _pushVariable = _nextId++;

        bool pendingDecorations = needsPushBlock;
        bool pendingGlobals = needsPushBlock;
        bool seenFirstLabel = false;
        bool pendingFunctionBases = false;
        uint currentOrigLabel = 0;
        ReadOnlySpan<uint> remaining = words[HeaderWords..];
        while (!remaining.IsEmpty)
        {
            ReadOnlySpan<uint> instruction = Next(ref remaining, out Op op);
            if (pendingDecorations && (op is Op.Decorate or Op.MemberDecorate || ((ushort)op is >= 19 and <= 59)))
            {
                EmitDecorations(pushBlock);
                pendingDecorations = false;
            }
            if (pendingFunctionBases && seenFirstLabel && op is not (Op.Variable or Op.Line or Op.NoLine))
            {
                EmitFunctionBases();
                pendingFunctionBases = false;
            }

            switch (op)
            {
                case Op.Capability when _noStorageReadWithoutFormat && instruction[1] == StorageImageReadWithoutFormat:
                    continue;
                case Op.MemoryModel:
                    if (needsPushBlock)
                    {
                        if (instruction[1] is not (0 or PhysicalStorageBuffer64)) throw Unsupported("Unsupported SPIR-V addressing model.");
                        Emit(Op.MemoryModel, PhysicalStorageBuffer64, instruction[2]);
                        continue;
                    }
                    break;
                case Op.EntryPoint:
                    EmitEntryPoint(instruction, needsPushBlock);
                    continue;
                case Op.Decorate:
                    if (IsRawBuffer(instruction[1])) continue;
                    if (instruction[2] == DescriptorSet)
                    {
                        Emit(Op.Decorate, instruction[1], DescriptorSet, EmittedSet(instruction[1]));
                        continue;
                    }
                    break;
                case Op.Name when IsRawBuffer(instruction[1]):
                case Op.Variable when IsRawBuffer(instruction[2]):
                    continue;
                case Op.Function:
                    if (pendingDecorations)
                    {
                        EmitDecorations(pushBlock);
                        pendingDecorations = false;
                    }
                    if (pendingGlobals)
                    {
                        EmitGlobals(pushBlock);
                        pendingGlobals = false;
                    }
                    PlanFunctionBases(remaining);
                    seenFirstLabel = false;
                    pendingFunctionBases = _functionBuffers.Count != 0 || _needsTagBaseInFunction;
                    currentOrigLabel = 0;
                    break;
                case Op.Label:
                    seenFirstLabel = true;
                    currentOrigLabel = instruction[1];
                    break;
                case Op.FunctionEnd:
                    foreach (uint id in _functionBuffers) _ids[id].FunctionBase = 0;
                    _functionBuffers.Clear();
                    _functionTagBase = 0;
                    _needsTagBaseInFunction = false;
                    currentOrigLabel = 0;
                    break;
                case Op.AccessChain or Op.InBoundsAccessChain when IsRawBuffer(instruction[3]):
                    _output.Add(instruction[0]);
                    _output.Add(_ids[_ids[instruction[1]].Type].PhysicalType);
                    _output.Add(instruction[2]);
                    _output.Add(_ids[instruction[3]].FunctionBase);
                    _output.AddRange(instruction[4..]);
                    continue;
                case Op.Load:
                    if (IsRawBuffer(instruction[3])) throw Unsupported("A root or buffer-table block cannot be loaded as a whole.");
                    uint alignment = _ids[instruction[3]].Alignment;
                    if (alignment == 0) break;
                    if (instruction.Length != 4) throw Unsupported("Unexpected SPIR-V memory operands on a root or buffer-table load.");
                    Emit(Op.Load, instruction[1], instruction[2], instruction[3], Aligned, alignment);
                    continue;
                case Op.ImageRead when _hasUnknownStorageReads && _rewrittenReads.TryGetValue(instruction[2], out RewrittenRead? rewrite):
                    EmitTypedImageRead(rewrite, instruction, currentOrigLabel);
                    continue;
            }
            _output.AddRange(instruction);
        }

        if (_blockExitLabels.Count != 0)
            RemapPhiPredecessors();

        _output[3] = _nextId;
        return MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_output)).ToArray();
    }

    private void EmitDecorations(uint pushBlock)
    {
        Emit(Op.Decorate, pushBlock, Block);
        Emit(Op.MemberDecorate, pushBlock, 0, Offset, 0);
        Emit(Op.MemberDecorate, pushBlock, 1, Offset, 8);
        if (_hasUnknownStorageReads)
        {
            Emit(Op.MemberDecorate, pushBlock, 2, Offset, 16);
            Emit(Op.Decorate, _tagArrayType, ArrayStride, 4);
            Emit(Op.Decorate, _tagBlockType, Block);
            Emit(Op.MemberDecorate, _tagBlockType, 0, Offset, 0);
            Emit(Op.MemberDecorate, _tagBlockType, 0, NonWritable);
            foreach (TypedStorageFamily family in _storageFamilyOrder)
            {
                foreach (TypedStorageVariant variant in family.Variants)
                {
                    Emit(Op.Decorate, variant.VariableId, DescriptorSet, 2);
                    Emit(Op.Decorate, variant.VariableId, Binding, 3);
                    Emit(Op.Decorate, variant.VariableId, NonWritable);
                }
            }
            foreach (uint nonUniformId in _nonUniformDecorations)
                Emit(Op.Decorate, nonUniformId, NonUniform);
        }
    }

    private void EmitEntryPoint(ReadOnlySpan<uint> instruction, bool needsPushBlock)
    {
        int namesEnd = 3;
        while ((instruction[namesEnd++] & 0xff000000) != 0) { }
        int outputStart = _output.Count;
        _output.AddRange(instruction[..namesEnd]);
        foreach (uint id in instruction[namesEnd..])
        {
            if (!IsRawBuffer(id)) _output.Add(id);
        }
        if (needsPushBlock)
            _output.Add(_pushVariable);
        if (_hasUnknownStorageReads)
        {
            foreach (TypedStorageFamily family in _storageFamilyOrder)
            {
                foreach (TypedStorageVariant variant in family.Variants)
                    _output.Add(variant.VariableId);
            }
        }
        _output[outputStart] = ((uint)(_output.Count - outputStart) << 16) | (uint)Op.EntryPoint;
    }

    private void EmitGlobals(uint pushBlock)
    {
        if (_uint32 == 0) Emit(Op.TypeInt, _uint32 = _nextId++, 32, 0);
        uint addrType;
        if (_noInt64)
        {
            if (_uvec2 == 0) Emit(Op.TypeVector, _uvec2 = _nextId++, _uint32, 2);
            addrType = _uvec2;
        }
        else
        {
            if (_uint64 == 0) Emit(Op.TypeInt, _uint64 = _nextId++, 64, 0);
            addrType = _uint64;
        }

        foreach ((uint vec4TypeId, uint elemTypeId) in _newVec4Types)
            Emit(Op.TypeVector, vec4TypeId, elemTypeId, 4);
        foreach ((uint vec4TypeId, uint nullId) in _vec4Nulls)
            Emit(Op.ConstantNull, vec4TypeId, nullId);
        if (_hasUnknownStorageReads)
            Emit(Op.Constant, _uint32, _constZeroU32, 0);

        foreach (uint pointee in _newPhysicalPointees) Emit(Op.TypePointer, _ids[pointee].PhysicalType, PhysicalStorageBuffer, pointee);

        if (_hasUnknownStorageReads)
        {
            Emit(Op.TypeRuntimeArray, _tagArrayType, _uint32);
            Emit(Op.TypeStruct, _tagBlockType, _tagArrayType);
            Emit(Op.TypePointer, _tagBlockPtrType, PhysicalStorageBuffer, _tagBlockType);
            Emit(Op.TypePointer, _tagElemPtrType, PhysicalStorageBuffer, _uint32);
        }

        uint pushBlockType = _nextId++;
        _pushAddressType = _nextId++;
        _rootMember = _nextId++;
        _tableMember = _nextId++;
        if (_hasUnknownStorageReads)
            Emit(Op.TypeStruct, pushBlock, addrType, addrType, addrType);
        else
            Emit(Op.TypeStruct, pushBlock, addrType, addrType);
        Emit(Op.TypePointer, pushBlockType, PushConstant, pushBlock);
        Emit(Op.TypePointer, _pushAddressType, PushConstant, addrType);
        Emit(Op.Constant, _uint32, _rootMember, 0);
        Emit(Op.Constant, _uint32, _tableMember, 1);
        if (_hasUnknownStorageReads)
            Emit(Op.Constant, _uint32, _tagTableMember, 2);
        Emit(Op.Variable, pushBlockType, _pushVariable, PushConstant);

        if (_hasUnknownStorageReads)
        {
            foreach (TypedStorageFamily family in _storageFamilyOrder)
            {
                ImageTypeKey k = family.BaseKey;
                foreach (TypedStorageVariant variant in family.Variants)
                {
                    if (variant.IsNewImageType)
                        Emit(Op.TypeImage, variant.ImageTypeId, k.SampledType, k.Dim, k.Depth, k.Arrayed, k.Ms, k.Sampled, variant.FormatId);
                    Emit(Op.TypeRuntimeArray, variant.RuntimeArrayTypeId, variant.ImageTypeId);
                    Emit(Op.TypePointer, variant.ArrayPtrTypeId, UniformConstant, variant.RuntimeArrayTypeId);
                    Emit(Op.TypePointer, variant.ImagePtrTypeId, UniformConstant, variant.ImageTypeId);
                    Emit(Op.Variable, variant.ArrayPtrTypeId, variant.VariableId, UniformConstant);
                }
            }
        }
    }

    private void PlanFunctionBases(ReadOnlySpan<uint> remaining)
    {
        while (!remaining.IsEmpty)
        {
            ReadOnlySpan<uint> instruction = Next(ref remaining, out Op op);
            if (op == Op.FunctionEnd) break;
            if (op is Op.AccessChain or Op.InBoundsAccessChain)
            {
                uint id = instruction[3];
                if (!IsRawBuffer(id) || _ids[id].FunctionBase != 0) continue;
                _ids[id].FunctionBase = _nextId++;
                _functionBuffers.Add(id);
            }
            else if (_hasUnknownStorageReads && op == Op.ImageRead && _rewrittenReads.ContainsKey(instruction[2]))
            {
                _needsTagBaseInFunction = true;
                if (_functionTagBase == 0) _functionTagBase = _nextId++;
            }
        }
    }

    private void EmitFunctionBases()
    {
        uint addrType = _noInt64 ? _uvec2 : _uint64;
        Op convertOp = _noInt64 ? Op.Bitcast : Op.ConvertUToPtr;

        // Slang can alias one raw root with several block types; each uses the same pushed address.
        uint root = 0;
        uint table = 0;
        foreach (uint id in _functionBuffers)
        {
            ref Id buffer = ref _ids[id];
            bool isRoot = buffer.Resource == Resource.Root;
            ref uint address = ref (isRoot ? ref root : ref table);
            if (address == 0)
            {
                uint pointer = _nextId++;
                address = _nextId++;
                Emit(Op.AccessChain, _pushAddressType, pointer, _pushVariable, isRoot ? _rootMember : _tableMember);
                Emit(Op.Load, addrType, address, pointer);
            }
            Emit(convertOp, _ids[_ids[buffer.Type].Type].PhysicalType, buffer.FunctionBase, address);
        }

        if (_functionTagBase != 0)
        {
            uint ptr = _nextId++;
            uint address = _nextId++;
            Emit(Op.AccessChain, _pushAddressType, ptr, _pushVariable, _tagTableMember);
            Emit(Op.Load, addrType, address, ptr);
            Emit(convertOp, _tagBlockPtrType, _functionTagBase, address);
        }
    }

    private void EmitTypedImageRead(RewrittenRead rewrite, ReadOnlySpan<uint> instruction, uint currentOrigLabel)
    {
        uint coord = instruction[4];
        ReadOnlySpan<uint> extraOperands = instruction.Length > 5 ? instruction[5..] : ReadOnlySpan<uint>.Empty;

        uint tagPtr = _nextId++;
        uint tag = _nextId++;
        Emit(Op.AccessChain, _tagElemPtrType, tagPtr, _functionTagBase, _constZeroU32, rewrite.Origin.IndexId);
        Emit(Op.Load, _uint32, tag, tagPtr, Aligned, 4);

        uint mergeLabel = _nextId++;
        uint defaultLabel = _nextId++;
        int caseCount = rewrite.Family.Variants.Length;
        uint[] caseLabels = new uint[caseCount];
        uint[] readVals = new uint[caseCount];
        uint[] switchOperands = new uint[2 + caseCount * 2];
        switchOperands[0] = tag;
        switchOperands[1] = defaultLabel;
        for (int i = 0; i < caseCount; i++)
        {
            caseLabels[i] = _nextId++;
            readVals[i] = _nextId++;
            switchOperands[2 + i * 2] = rewrite.Family.Variants[i].FormatId;
            switchOperands[2 + i * 2 + 1] = caseLabels[i];
        }

        Emit(Op.SelectionMerge, mergeLabel, 0);
        Emit(Op.Switch, switchOperands);

        Emit(Op.Label, defaultLabel);
        Emit(Op.Branch, mergeLabel);

        for (int i = 0; i < caseCount; i++)
        {
            TypedStorageVariant variant = rewrite.Family.Variants[i];
            uint ptrId = rewrite.CasePtrIds != null ? rewrite.CasePtrIds[i] : _nextId++;
            uint imgVal = rewrite.CaseValIds != null ? rewrite.CaseValIds[i] : _nextId++;
            Emit(Op.Label, caseLabels[i]);
            Emit(Op.AccessChain, variant.ImagePtrTypeId, ptrId, variant.VariableId, rewrite.Origin.IndexId);
            Emit(Op.Load, variant.ImageTypeId, imgVal, ptrId);

            uint wordCount = (uint)(5 + extraOperands.Length);
            _output.Add((wordCount << 16) | (uint)Op.ImageRead);
            _output.Add(rewrite.Vec4TypeId);
            _output.Add(readVals[i]);
            _output.Add(imgVal);
            _output.Add(coord);
            _output.AddRange(extraOperands);

            Emit(Op.Branch, mergeLabel);
        }

        Emit(Op.Label, mergeLabel);
        uint phiResult = rewrite.OrigResultTypeId == rewrite.Vec4TypeId ? rewrite.OrigResultId : _nextId++;
        uint[] phiOperands = new uint[2 + (1 + caseCount) * 2];
        phiOperands[0] = rewrite.Vec4TypeId;
        phiOperands[1] = phiResult;
        phiOperands[2] = _vec4Nulls[rewrite.Vec4TypeId];
        phiOperands[3] = defaultLabel;
        for (int i = 0; i < caseCount; i++)
        {
            phiOperands[4 + i * 2] = readVals[i];
            phiOperands[4 + i * 2 + 1] = caseLabels[i];
        }
        Emit(Op.Phi, phiOperands);

        if (rewrite.OrigResultTypeId != rewrite.Vec4TypeId)
        {
            byte vectorCount = _ids[rewrite.OrigResultTypeId].VectorCount;
            if (vectorCount == 0)
                Emit(Op.CompositeExtract, rewrite.OrigResultTypeId, rewrite.OrigResultId, phiResult, 0);
            else if (vectorCount == 2)
                Emit(Op.VectorShuffle, rewrite.OrigResultTypeId, rewrite.OrigResultId, phiResult, phiResult, 0, 1);
            else if (vectorCount == 3)
                Emit(Op.VectorShuffle, rewrite.OrigResultTypeId, rewrite.OrigResultId, phiResult, phiResult, 0, 1, 2);
            else
                throw Unsupported($"Unexpected OpImageRead vector component count {vectorCount}.");
        }

        if (currentOrigLabel != 0)
            _blockExitLabels[currentOrigLabel] = mergeLabel;
    }

    private void RemapPhiPredecessors()
    {
        int pos = HeaderWords;
        while (pos < _output.Count)
        {
            uint header = _output[pos];
            int wc = (int)(header >> 16);
            Op op = (Op)(header & 0xFFFF);
            if (op == Op.Phi)
            {
                for (int k = 4; k < wc; k += 2)
                {
                    if (_blockExitLabels.TryGetValue(_output[pos + k], out uint remapped))
                        _output[pos + k] = remapped;
                }
            }
            pos += wc;
        }
    }

    private ReadOnlySpan<uint> Next(ref ReadOnlySpan<uint> remaining, out Op op)
    {
        uint header = remaining[0];
        op = (Op)header;
        int count = (int)(header >> 16);
        if (count == 0 || count > remaining.Length) throw Unsupported("Invalid SPIR-V instruction length.");
        ReadOnlySpan<uint> instruction = remaining[..count];
        remaining = remaining[count..];
        return instruction;
    }

    private void Emit(Op op, params ReadOnlySpan<uint> operands)
    {
        _output.Add(((uint)(operands.Length + 1) << 16) | (uint)op);
        _output.AddRange(operands);
    }

    private ShaderCompilationException Unsupported(string reason) => new($"Vulkan Compact shader '{_entryPoint}': {reason}");
}
