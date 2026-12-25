using System.Security.Cryptography;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Kern.Compiler;

public abstract class IlEmitter
{
    private static readonly Assembly runtimeContract = Assembly.Load("System.Runtime");
    private static readonly Assembly collectionsContract = Assembly.Load("System.Collections");
    private const string CorePublicKeyTokenHex = "B03F5F7F11D50A3A";

    protected readonly MetadataBuilder metadata = new();
    private readonly Dictionary<AssemblyKey, AssemblyReferenceHandle> assemblyReferences = new();
    private readonly Dictionary<TypeKey, TypeReferenceHandle> typeReferences = new();
    private readonly Dictionary<SlotType, TypeSpecificationHandle> typeSpecifications = new();
    private readonly Dictionary<(EntityHandle, string, string), MemberReferenceHandle> genericMemberRefs = new();
    private readonly Dictionary<(Type, FieldInfo), MemberReferenceHandle> fieldReferences = new();
    private readonly Dictionary<(Type, ConstructorInfo), MemberReferenceHandle> constructorReferences = new();
    private readonly Dictionary<(Type, MethodInfo), MemberReferenceHandle> methodReferences = new();
    private readonly Dictionary<(SlotType, string), MemberReferenceHandle> nullableMembers = new();
    private readonly BlobBuilder bodies = new();
    private readonly MethodBodyStreamEncoder bodyEncoder;
    private readonly BlobHandle voidSignature;
    private BlobHandle constructorSignature;
    private MemberReferenceHandle objectConstructor;
    private TypeReferenceHandle nullableTypeDefRef;
    private MethodDefinitionHandle nullableByteCtor;
    private MethodDefinitionHandle nullableByteArrayCtor;
    private MethodDefinitionHandle nullableContextByteCtor;
    private MethodDefinitionHandle isByRefLikeCtor;
    private MethodDefinitionHandle isReadOnlyCtor;
    private MethodDefinitionHandle constAttrCtor;
    private MethodDefinitionHandle extensionAttrCtor;
    private bool nullableAttributesEmitted;
    private bool isByRefLikeEmitted;
    private bool isReadOnlyEmitted;
    private bool constAttrEmitted;
    private bool extensionAttrEmitted;

    private readonly List<(EntityHandle Parent, byte[] Flags)> pendingNullableAttributes = [];
    private readonly List<(EntityHandle Parent, byte Flag)> pendingNullableContextAttributes = [];
    private readonly List<EntityHandle> pendingIsByRefLike = [];
    private readonly List<EntityHandle> pendingIsReadOnly = [];
    private readonly List<EntityHandle> pendingConstAttributes = [];
    private readonly List<EntityHandle> pendingExtensionAttributes = [];
    private readonly List<(EntityHandle Parent, EntityHandle Constructor, BlobHandle Value)> pendingCustomAttributes = [];

    protected void RecordCustomAttribute(EntityHandle parent, EntityHandle ctor, BlobBuilder blob) =>
        pendingCustomAttributes.Add((parent, ctor, metadata.GetOrAddBlob(blob)));
    private readonly List<(EntityHandle Owner, int Index, string Name, GenericParameterAttributes Attributes, SlotType[] Constraints)> pendingGenericParams = [];

    private readonly record struct AssemblyKey(string Name, Version? Version, string? Culture, string? PublicKeyToken);
    private readonly record struct TypeKey(AssemblyKey Assembly, string Namespace, string Name, string? DeclaringFullName);

    protected IlEmitter(string assemblyName, bool library)
        : this(assemblyName, library, customDefaultModule: false)
    {
    }

    protected IlEmitter(string assemblyName, bool library, bool customDefaultModule, Version? assemblyVersion = null, Guid? moduleVersionId = null)
    {
        bodyEncoder = new MethodBodyStreamEncoder(bodies);
        metadata.AddModule(0, metadata.GetOrAddString(assemblyName + ".dll"), metadata.GetOrAddGuid(moduleVersionId ?? Guid.Empty), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(assemblyName), assemblyVersion ?? new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);

        var firstField = MetadataTokens.FieldDefinitionHandle(1);
        var firstMethod = MetadataTokens.MethodDefinitionHandle(1);
        metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default, firstField, firstMethod);
        voidSignature = MethodSignature(null, []);
        if (!customDefaultModule)
        {
            var moduleAttributes = TypeAttributes.Abstract | TypeAttributes.Sealed;
            metadata.AddTypeDefinition(library ? moduleAttributes | TypeAttributes.Public : moduleAttributes,
                library ? metadata.GetOrAddString("Kern") : default, metadata.GetOrAddString(library ? assemblyName : "<KernProgram>"),
                ReferenceType(typeof(object)), firstField, firstMethod);
        }
    }

    protected TypeDefinitionHandle GetNextTypeDefinition(int offset = 0) =>
        MetadataTokens.TypeDefinitionHandle(metadata.GetRowCount(TableIndex.TypeDef) + offset + 1);

    protected TypeDefinitionHandle DefineStaticClass(string? @namespace, string name, bool isPublic, MethodDefinitionHandle firstMethod, FieldDefinitionHandle firstField)
    {
        var attributes = TypeAttributes.Abstract | TypeAttributes.Sealed | (isPublic ? TypeAttributes.Public : TypeAttributes.NotPublic);
        var ns = string.IsNullOrEmpty(@namespace) ? default : metadata.GetOrAddString(@namespace);
        return metadata.AddTypeDefinition(attributes, ns, metadata.GetOrAddString(name), ReferenceType(typeof(object)), firstField, firstMethod);
    }

    protected TypeDefinitionHandle DefineAggregate(string name, MethodDefinitionHandle firstMethod, FieldDefinitionHandle firstField,
        EntityHandle baseType, bool isStruct, bool isPublic, string? @namespace = null, DeclarationModifiers modifiers = DeclarationModifiers.None)
    {
        var ns = string.IsNullOrEmpty(@namespace) ? default : metadata.GetOrAddString(@namespace);
        var extends = baseType.IsNil ? ReferenceType(isStruct ? typeof(ValueType) : typeof(object)) : baseType;
        var attributes = TypeVisibility(isPublic);
        if (isStruct)
            attributes |= TypeAttributes.Sealed | TypeAttributes.SequentialLayout;
        if (modifiers.HasFlag(DeclarationModifiers.Abstract))
            attributes |= TypeAttributes.Abstract;
        if (modifiers.HasFlag(DeclarationModifiers.Sealed))
            attributes |= TypeAttributes.Sealed;
        return metadata.AddTypeDefinition(attributes,
            ns, metadata.GetOrAddString(name), extends, firstField, firstMethod);
    }

    private static TypeAttributes TypeVisibility(bool isPublic) =>
        isPublic ? TypeAttributes.Public : TypeAttributes.NotPublic;

    protected TypeDefinitionHandle DefineInterface(string name, MethodDefinitionHandle firstMethod, FieldDefinitionHandle firstField,
        bool isPublic, string? @namespace = null)
    {
        var ns = string.IsNullOrEmpty(@namespace) ? default : metadata.GetOrAddString(@namespace);
        return metadata.AddTypeDefinition(TypeVisibility(isPublic) | TypeAttributes.Interface | TypeAttributes.Abstract,
            ns, metadata.GetOrAddString(name), default, firstField, firstMethod);
    }

    protected void ImplementInterface(TypeDefinitionHandle type, EntityHandle contract) =>
        metadata.AddInterfaceImplementation(type, contract);

    protected void DefineEnum(string name, TypeDefinitionHandle definition, MethodDefinitionHandle firstMethod,
        FieldDefinitionHandle firstField, IReadOnlyDictionary<string, long> members, PrimitiveTypeCode underlying, bool isPublic, string? @namespace = null)
    {
        var ns = string.IsNullOrEmpty(@namespace) ? default : metadata.GetOrAddString(@namespace);
        metadata.AddTypeDefinition(TypeVisibility(isPublic) | TypeAttributes.Sealed, ns, metadata.GetOrAddString(name),
            ReferenceType(typeof(Enum)), firstField, firstMethod);
        DefineField("value__", new SlotType(underlying, default),
            FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName);
        var enumSlot = new SlotType(default, definition, IsValueType: true);
        foreach (var (member, value) in members)
        {
            var field = DefineField(member, enumSlot,
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
            object constant = underlying switch
            {
                PrimitiveTypeCode.SByte => unchecked((sbyte)value),
                PrimitiveTypeCode.Byte => unchecked((byte)value),
                PrimitiveTypeCode.Int16 => unchecked((short)value),
                PrimitiveTypeCode.UInt16 => unchecked((ushort)value),
                PrimitiveTypeCode.Int32 => unchecked((int)value),
                PrimitiveTypeCode.UInt32 => unchecked((uint)value),
                PrimitiveTypeCode.Int64 => value,
                PrimitiveTypeCode.UInt64 => unchecked((ulong)value),
                _ => throw new InvalidOperationException("Invalid enum underlying type."),
            };
            metadata.AddConstant(field, constant);
        }
    }

    protected FieldDefinitionHandle DefineField(string name, SlotType type, FieldAttributes access)
    {
        var signature = new BlobBuilder();
        EncodeSlot(new BlobEncoder(signature).FieldSignature(), type);
        return metadata.AddFieldDefinition(access, metadata.GetOrAddString(name), metadata.GetOrAddBlob(signature));
    }

    protected void RecordNullableAttribute(EntityHandle parent, byte[] flags)
    {
        if (flags.Length > 0)
            pendingNullableAttributes.Add((parent, flags));
    }

    protected void RecordNullableContextAttribute(EntityHandle parent, byte flag) =>
        pendingNullableContextAttributes.Add((parent, flag));

    private readonly List<(EntityHandle Target, int Length)> pendingInlineArrayAttributes = new();
    private readonly BlobBuilder managedResources = new();
    private MemberReferenceHandle inlineArrayCtor;

    protected void RecordInlineArrayAttribute(EntityHandle target, int length) =>
        pendingInlineArrayAttributes.Add((target, length));

    protected void AddEmbeddedResource(string name, byte[] data)
    {
        var offset = (uint)managedResources.Count;
        managedResources.WriteInt32(data.Length);
        managedResources.WriteBytes(data);
        metadata.AddManifestResource(ManifestResourceAttributes.Public, metadata.GetOrAddString(name), default, offset);
    }

    protected void RecordIsByRefLike(EntityHandle target) => pendingIsByRefLike.Add(target);
    protected void RecordIsReadOnly(EntityHandle target) => pendingIsReadOnly.Add(target);
    protected void RecordConstAttribute(EntityHandle target) => pendingConstAttributes.Add(target);
    protected void RecordExtensionAttribute(EntityHandle target) => pendingExtensionAttributes.Add(target);

    protected void RecordGenericParameter(EntityHandle owner, int index, string name,
        GenericParameterAttributes attributes, SlotType[] constraints) =>
        pendingGenericParams.Add((owner, index, name, attributes, constraints));

    protected void CallBaseConstructor(InstructionEncoder il, EntityHandle baseConstructor)
    {
        if (!baseConstructor.IsNil)
        {
            il.Call(baseConstructor);
            return;
        }

        if (objectConstructor.IsNil)
            objectConstructor = metadata.AddMemberReference(ReferenceType(typeof(object)), metadata.GetOrAddString(".ctor"),
                ParameterlessConstructorSignature());

        il.Call(objectConstructor);
    }

    protected TypeReferenceHandle ReferenceType(Type type)
    {
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
            type = type.GetGenericTypeDefinition();

        if (type.IsNested && type.DeclaringType is { } declaring)
        {
            var declaringHandle = ReferenceType(declaring);
            var key = new TypeKey(GetAssemblyKey(ResolveExportAssembly(type)), "", type.Name, declaring.FullName);
            if (!typeReferences.TryGetValue(key, out var nestedRef))
            {
                nestedRef = metadata.AddTypeReference(declaringHandle, default, metadata.GetOrAddString(type.Name));
                typeReferences.Add(key, nestedRef);
            }
            return nestedRef;
        }

        var definingAssembly = ResolveExportAssembly(type);
        var assemblyKey = GetAssemblyKey(definingAssembly);
        var ns = type.Namespace ?? "";
        var typeKey = new TypeKey(assemblyKey, ns, type.Name, null);
        if (typeReferences.TryGetValue(typeKey, out var typeReference))
            return typeReference;

        var assemblyReference = ReferenceAssembly(definingAssembly, assemblyKey);
        var typeNamespace = ns.Length == 0 ? default : metadata.GetOrAddString(ns);
        typeReference = metadata.AddTypeReference(assemblyReference, typeNamespace, metadata.GetOrAddString(type.Name));
        typeReferences.Add(typeKey, typeReference);
        return typeReference;
    }

    private static Assembly ResolveExportAssembly(Type type)
    {
        var assembly = type.Assembly;
        var name = assembly.GetName();
        if (name.Name == "System.Private.CoreLib" ||
            (name.Name == "System.Runtime" && TokenHex(name) == CorePublicKeyTokenHex))
        {
            if (type.FullName is { } full)
            {
                if (runtimeContract.GetType(full) is not null)
                    return runtimeContract;
                if (collectionsContract.GetType(full) is not null)
                    return collectionsContract;
            }
            return runtimeContract;
        }
        return assembly;
    }

    private static AssemblyKey GetAssemblyKey(Assembly assembly)
    {
        var name = assembly.GetName();
        var culture = string.IsNullOrEmpty(name.CultureName) ? null : name.CultureName;
        return new AssemblyKey(name.Name!, name.Version, culture, TokenHex(name));
    }

    private static string? TokenHex(AssemblyName name)
    {
        var token = name.GetPublicKeyToken();
        return token is { Length: > 0 } ? Convert.ToHexString(token) : null;
    }

    private AssemblyReferenceHandle ReferenceAssembly(Assembly assembly, AssemblyKey key)
    {
        if (assemblyReferences.TryGetValue(key, out var handle))
            return handle;

        var name = assembly.GetName();
        var culture = key.Culture is null ? default : metadata.GetOrAddString(key.Culture);
        var token = name.GetPublicKeyToken();
        handle = metadata.AddAssemblyReference(metadata.GetOrAddString(key.Name), name.Version ?? new Version(0, 0, 0, 0),
            culture, token is { Length: > 0 } ? metadata.GetOrAddBlob(token) : default, 0, default);
        assemblyReferences.Add(key, handle);
        return handle;
    }

    protected MemberReferenceHandle ReferenceField(FieldInfo field, SlotType? receiverSlot = null)
    {
        var declaring = field.DeclaringType!;
        var key = (declaring, field);
        if (receiverSlot is null && fieldReferences.TryGetValue(key, out var reference))
            return reference;

        var parent = receiverSlot is { GenericArguments.Length: > 0 } spec
            ? (EntityHandle)ReferenceTypeSpecification(spec)
            : ReferenceType(declaring);
        var openField = declaring.IsGenericType && !declaring.IsGenericTypeDefinition
            ? declaring.GetGenericTypeDefinition().GetField(field.Name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static) ?? field
            : field;
        var signature = new BlobBuilder();
        EncodeClrType(new BlobEncoder(signature).FieldSignature(), openField.FieldType);
        reference = metadata.AddMemberReference(parent, metadata.GetOrAddString(field.Name),
            metadata.GetOrAddBlob(signature));
        if (receiverSlot is null)
            fieldReferences.Add(key, reference);
        return reference;
    }

    protected MemberReferenceHandle ReferenceConstructor(ConstructorInfo constructor, SlotType? receiverSlot = null)
    {
        var declaring = constructor.DeclaringType!;
        var key = (declaring, constructor);
        if (receiverSlot is null && constructorReferences.TryGetValue(key, out var reference))
            return reference;

        var parent = receiverSlot is { GenericArguments.Length: > 0 } spec
            ? (EntityHandle)ReferenceTypeSpecification(spec)
            : ReferenceType(declaring);
        var openCtor = FindOpenConstructor(constructor);
        var parameters = openCtor.GetParameters();
        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature(isInstanceMethod: true)
            .Parameters(parameters.Length, out var returnType, out var paramEncoder);
        returnType.Void();
        foreach (var parameter in parameters)
            EncodeClrType(paramEncoder.AddParameter().Type(), parameter.ParameterType);

        reference = metadata.AddMemberReference(parent, metadata.GetOrAddString(".ctor"),
            metadata.GetOrAddBlob(signature));
        if (receiverSlot is null)
            constructorReferences.Add(key, reference);
        return reference;
    }

    protected MemberReferenceHandle ReferenceMethod(MethodInfo method, SlotType? receiverSlot = null)
    {
        if (method.IsGenericMethod && !method.IsGenericMethodDefinition)
            method = method.GetGenericMethodDefinition();
        var declaring = method.DeclaringType!;
        var key = (declaring, method);
        if (receiverSlot is null && methodReferences.TryGetValue(key, out var reference))
            return reference;

        var parent = receiverSlot is { GenericArguments.Length: > 0 } spec
            ? (EntityHandle)ReferenceTypeSpecification(spec)
            : ReferenceType(declaring);
        var openMethod = FindOpenMethod(method);
        var parameters = openMethod.GetParameters();
        var genericParamCount = openMethod.IsGenericMethodDefinition ? openMethod.GetGenericArguments().Length : 0;
        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature(isInstanceMethod: !openMethod.IsStatic, genericParameterCount: genericParamCount)
            .Parameters(parameters.Length, out var returnType, out var paramEncoder);
        if (IsClrVoid(openMethod.ReturnType))
            returnType.Void();
        else
            EncodeClrType(returnType.Type(), openMethod.ReturnType);
        foreach (var parameter in parameters)
            EncodeClrType(paramEncoder.AddParameter().Type(), parameter.ParameterType);

        reference = metadata.AddMemberReference(parent, metadata.GetOrAddString(openMethod.Name),
            metadata.GetOrAddBlob(signature));
        if (receiverSlot is null)
            methodReferences.Add(key, reference);
        return reference;
    }

    protected MemberReferenceHandle ReferenceMemberOnTypeSpec(SlotType ownerSpec, string name, bool isInstance,
        int genericParamCount, IReadOnlyList<ParameterSlot> parameters, SlotType? result)
    {
        var specHandle = ReferenceTypeSpecification(ownerSpec);
        var paramKey = string.Join(",", parameters.Select(p => FormatSlotKey(p.Type)));
        var sigKey = $"{isInstance}:{genericParamCount}:({paramKey})->{(result is { } r ? FormatSlotKey(r) : "void")}";
        var key = ((EntityHandle)specHandle, name, sigKey);
        if (!genericMemberRefs.TryGetValue(key, out var handle))
        {
            var sig = DefinedMethodSignature(parameters, result, isInstance, genericParamCount);
            handle = metadata.AddMemberReference(specHandle, metadata.GetOrAddString(name), sig);
            genericMemberRefs.Add(key, handle);
        }
        return handle;
    }

    protected MemberReferenceHandle ReferenceFieldOnTypeSpec(SlotType ownerSpec, string name, SlotType fieldType)
    {
        var specHandle = ReferenceTypeSpecification(ownerSpec);
        var key = ((EntityHandle)specHandle, "F:" + name, FormatSlotKey(fieldType));
        if (!genericMemberRefs.TryGetValue(key, out var handle))
        {
            var sig = new BlobBuilder();
            EncodeSlot(new BlobEncoder(sig).FieldSignature(), fieldType);
            handle = metadata.AddMemberReference(specHandle, metadata.GetOrAddString(name), metadata.GetOrAddBlob(sig));
            genericMemberRefs.Add(key, handle);
        }
        return handle;
    }

    private static string FormatSlotKey(SlotType s)
    {
        var args = s.GenericArguments is { Length: > 0 } ga
            ? "<" + string.Join(",", ga.Select(FormatSlotKey)) + ">"
            : "";
        var ranks = s.ArrayRanks is null ? "" : "[" + string.Join(",", s.ArrayRanks) + "]";
        return $"{(int)s.Primitive}:{MetadataTokens.GetToken(s.Handle):X8}:{s.IsValueType}:{s.ArrayDepth}{ranks}:{s.IsNullableValueType}:{s.IsByRef}:{s.TypeParameterIndex}:{s.MethodParameterIndex}{args}";
    }

    protected MethodSpecificationHandle ReferenceMethodSpecification(EntityHandle method, ReadOnlySpan<SlotType> typeArguments)
    {
        var blob = new BlobBuilder();
        var encoder = new BlobEncoder(blob).MethodSpecificationSignature(typeArguments.Length);
        foreach (var arg in typeArguments)
            EncodeSlot(encoder.AddArgument(), arg);
        return metadata.AddMethodSpecification(method, metadata.GetOrAddBlob(blob));
    }

    private static ConstructorInfo FindOpenConstructor(ConstructorInfo constructor)
    {
        var declaring = constructor.DeclaringType!;
        if (!declaring.IsGenericType || declaring.IsGenericTypeDefinition)
            return constructor;
        var def = declaring.GetGenericTypeDefinition();
        var targetParams = constructor.GetParameters();
        foreach (var candidate in def.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            var candParams = candidate.GetParameters();
            if (candParams.Length != targetParams.Length)
                continue;
            if (candidate.MetadataToken == constructor.MetadataToken)
                return candidate;
        }
        return constructor;
    }

    private static MethodInfo FindOpenMethod(MethodInfo method)
    {
        var declaring = method.DeclaringType!;
        if (!declaring.IsGenericType || declaring.IsGenericTypeDefinition)
            return method;
        var def = declaring.GetGenericTypeDefinition();
        foreach (var candidate in def.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
        {
            if (candidate.MetadataToken == method.MetadataToken)
                return candidate;
        }
        return method;
    }

    protected MemberReferenceHandle ReferenceNullableConstructor(SlotType inner) =>
        GetNullableMember(inner, ".ctor", () =>
        {
            var sig = new BlobBuilder();
            new BlobEncoder(sig).MethodSignature(isInstanceMethod: true)
                .Parameters(1, out var ret, out var p);
            ret.Void();
            p.AddParameter().Type().GenericTypeParameter(0);
            return metadata.GetOrAddBlob(sig);
        });

    protected MemberReferenceHandle ReferenceNullableHasValue(SlotType inner) =>
        GetNullableMember(inner, "get_HasValue", () =>
        {
            var sig = new BlobBuilder();
            new BlobEncoder(sig).MethodSignature(isInstanceMethod: true)
                .Parameters(0, out var ret, out _);
            ret.Type().Boolean();
            return metadata.GetOrAddBlob(sig);
        });

    protected MemberReferenceHandle ReferenceNullableValue(SlotType inner) =>
        GetNullableMember(inner, "get_Value", () =>
        {
            var sig = new BlobBuilder();
            new BlobEncoder(sig).MethodSignature(isInstanceMethod: true)
                .Parameters(0, out var ret, out _);
            ret.Type().GenericTypeParameter(0);
            return metadata.GetOrAddBlob(sig);
        });

    protected MemberReferenceHandle ReferenceNullableGetValueOrDefault(SlotType inner, bool withDefault) =>
        GetNullableMember(inner, withDefault ? "GetValueOrDefault#1" : "GetValueOrDefault#0", () =>
        {
            var sig = new BlobBuilder();
            new BlobEncoder(sig).MethodSignature(isInstanceMethod: true)
                .Parameters(withDefault ? 1 : 0, out var ret, out var p);
            ret.Type().GenericTypeParameter(0);
            if (withDefault)
                p.AddParameter().Type().GenericTypeParameter(0);
            return metadata.GetOrAddBlob(sig);
        }, "GetValueOrDefault");

    private MemberReferenceHandle GetNullableMember(SlotType inner, string keyName, Func<BlobHandle> buildSignature, string? memberName = null)
    {
        var key = (inner, keyName);
        if (nullableMembers.TryGetValue(key, out var handle))
            return handle;

        var nullableSlot = inner with { IsNullableValueType = true, ArrayDepth = 0, IsByRef = false };
        var spec = ReferenceTypeSpecification(nullableSlot);
        handle = metadata.AddMemberReference(spec, metadata.GetOrAddString(memberName ?? keyName), buildSignature());
        nullableMembers.Add(key, handle);
        return handle;
    }

    protected void CallVirtual(InstructionEncoder il, EntityHandle method, EntityHandle constrainedType = default)
    {
        if (!constrainedType.IsNil)
        {
            il.OpCode(ILOpCode.Constrained);
            il.Token(constrainedType);
        }

        il.OpCode(ILOpCode.Callvirt);
        il.Token(method);
    }

    protected void LoadString(InstructionEncoder il, string value) => il.LoadString(metadata.GetOrAddUserString(value));

    protected readonly record struct SlotType(
        PrimitiveTypeCode Primitive,
        EntityHandle Handle,
        bool IsValueType = false,
        int ArrayDepth = 0,
        bool IsNullableValueType = false,
        bool IsByRef = false,
        int? TypeParameterIndex = null,
        int? MethodParameterIndex = null,
        SlotType[]? GenericArguments = null,
        int[]? ArrayRanks = null)
    {
        public bool Equals(SlotType other)
        {
            if (Primitive != other.Primitive || Handle != other.Handle || IsValueType != other.IsValueType ||
                ArrayDepth != other.ArrayDepth || IsNullableValueType != other.IsNullableValueType ||
                IsByRef != other.IsByRef || TypeParameterIndex != other.TypeParameterIndex ||
                MethodParameterIndex != other.MethodParameterIndex ||
                !(ArrayRanks ?? []).SequenceEqual(other.ArrayRanks ?? []))
                return false;
            var a = GenericArguments?.Length ?? 0;
            var b = other.GenericArguments?.Length ?? 0;
            if (a != b) return false;
            for (var i = 0; i < a; i++)
                if (!GenericArguments![i].Equals(other.GenericArguments![i])) return false;
            return true;
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Primitive);
            hash.Add(Handle);
            hash.Add(IsValueType);
            hash.Add(ArrayDepth);
            hash.Add(IsNullableValueType);
            hash.Add(IsByRef);
            hash.Add(TypeParameterIndex);
            hash.Add(MethodParameterIndex);
            if (ArrayRanks is not null)
                foreach (var rank in ArrayRanks)
                    hash.Add(rank);
            if (GenericArguments is not null)
                foreach (var arg in GenericArguments)
                    hash.Add(arg);
            return hash.ToHashCode();
        }
    }

    protected readonly record struct ParameterSlot(string Name, SlotType Type,
        ParameterAttributes Attributes = ParameterAttributes.None, object? DefaultValue = null, bool IsParams = false);

    protected TypeSpecificationHandle ReferenceTypeSpecification(SlotType type)
    {
        var key = type with { IsByRef = false };
        if (!typeSpecifications.TryGetValue(key, out var reference))
        {
            var signature = new BlobBuilder();
            EncodeSlot(new BlobEncoder(signature).TypeSpecificationSignature(), key);
            reference = metadata.AddTypeSpecification(metadata.GetOrAddBlob(signature));
            typeSpecifications.Add(key, reference);
        }
        return reference;
    }

    protected EntityHandle GetSlotToken(SlotType slot)
    {
        if (slot.ArrayDepth > 0 || slot.IsNullableValueType || slot.GenericArguments is { Length: > 0 } ||
            slot.TypeParameterIndex is not null || slot.MethodParameterIndex is not null)
            return ReferenceTypeSpecification(slot);
        if (!slot.Handle.IsNil)
            return slot.Handle;
        return ReferencePrimitiveType(slot.Primitive);
    }

    protected TypeReferenceHandle ReferencePrimitiveType(PrimitiveTypeCode primitive) =>
        ReferenceType(primitive switch
        {
            PrimitiveTypeCode.Boolean => typeof(bool),
            PrimitiveTypeCode.Char => typeof(char),
            PrimitiveTypeCode.SByte => typeof(sbyte),
            PrimitiveTypeCode.Byte => typeof(byte),
            PrimitiveTypeCode.Int16 => typeof(short),
            PrimitiveTypeCode.UInt16 => typeof(ushort),
            PrimitiveTypeCode.Int32 => typeof(int),
            PrimitiveTypeCode.UInt32 => typeof(uint),
            PrimitiveTypeCode.Int64 => typeof(long),
            PrimitiveTypeCode.UInt64 => typeof(ulong),
            PrimitiveTypeCode.Single => typeof(float),
            PrimitiveTypeCode.Double => typeof(double),
            PrimitiveTypeCode.IntPtr => typeof(IntPtr),
            PrimitiveTypeCode.UIntPtr => typeof(UIntPtr),
            PrimitiveTypeCode.String => typeof(string),
            PrimitiveTypeCode.Object => typeof(object),
            _ => throw new InvalidOperationException($"Unsupported CLR primitive '{primitive}'."),
        });

    protected (MethodDefinitionHandle Method, ParameterHandle ReturnParameter, ParameterHandle[] Parameters) DefineMethod(
        string name, InstructionEncoder il, int maxStack, IReadOnlyList<SlotType> locals,
        MethodAttributes attributes, IReadOnlyList<ParameterSlot> parameters, SlotType? result, int genericParamCount = 0)
    {
        StandaloneSignatureHandle localSignature = default;
        if (locals.Count != 0)
        {
            var signature = new BlobBuilder();
            var encoder = new BlobEncoder(signature).LocalVariableSignature(locals.Count);
            foreach (var type in locals)
                EncodeSlot(encoder.AddVariable().Type(), type);

            localSignature = metadata.AddStandaloneSignature(metadata.GetOrAddBlob(signature));
        }

        var bodyOffset = bodyEncoder.AddMethodBody(il, maxStack: maxStack, localVariablesSignature: localSignature);
        var handles = AddMethod(name, attributes, parameters, result, bodyOffset, genericParamCount);
        if (!localSignature.IsNil)
            localSignatures.Add(handles.Method, localSignature);
        return handles;
    }

    private readonly Dictionary<MethodDefinitionHandle, StandaloneSignatureHandle> localSignatures = new();
    protected StandaloneSignatureHandle GetLocalSignature(MethodDefinitionHandle method) => localSignatures.GetValueOrDefault(method);

    protected (MethodDefinitionHandle Method, ParameterHandle ReturnParameter, ParameterHandle[] Parameters) DefineImportedMethod(
        string name, MethodAttributes attributes, IReadOnlyList<ParameterSlot> parameters, SlotType? result,
        string library, string entryPoint, MethodImportAttributes import, bool preserveSig)
    {
        var handles = AddMethod(name, attributes | MethodAttributes.PinvokeImpl, parameters, result, -1, 0,
            preserveSig ? MethodImplAttributes.PreserveSig : MethodImplAttributes.IL);
        if (!nativeModules.TryGetValue(library, out var module))
        {
            module = metadata.AddModuleReference(metadata.GetOrAddString(library));
            nativeModules.Add(library, module);
        }
        metadata.AddMethodImport(handles.Method, import, metadata.GetOrAddString(entryPoint), module);
        return handles;
    }

    private readonly Dictionary<string, ModuleReferenceHandle> nativeModules = new(StringComparer.Ordinal);

    protected (MethodDefinitionHandle Method, ParameterHandle ReturnParameter, ParameterHandle[] Parameters) DefineAbstractMethod(
        string name, MethodAttributes attributes, IReadOnlyList<ParameterSlot> parameters, SlotType? result, int genericParamCount) =>
        AddMethod(name, attributes | MethodAttributes.Abstract | MethodAttributes.Virtual, parameters, result, -1, genericParamCount);

    protected (MethodDefinitionHandle Method, ParameterHandle ReturnParameter, ParameterHandle[] Parameters) DefineInterfaceMethod(
        string name, IReadOnlyList<ParameterSlot> parameters, SlotType? result, int genericParamCount = 0) =>
        AddMethod(name, MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual |
            MethodAttributes.NewSlot | MethodAttributes.HideBySig, parameters, result, bodyOffset: -1, genericParamCount);

    private (MethodDefinitionHandle Method, ParameterHandle ReturnParameter, ParameterHandle[] Parameters) AddMethod(
        string name, MethodAttributes attributes, IReadOnlyList<ParameterSlot> parameters, SlotType? result, int bodyOffset, int genericParamCount,
        MethodImplAttributes implementation = MethodImplAttributes.IL)
    {
        var firstParameter = MetadataTokens.ParameterHandle(metadata.GetRowCount(TableIndex.Param) + 1);
        var returnParameter = metadata.AddParameter(ParameterAttributes.None, default, 0);
        var paramHandles = parameters.Count == 0 ? [] : new ParameterHandle[parameters.Count];
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            paramHandles[i] = metadata.AddParameter(parameter.Attributes, metadata.GetOrAddString(parameter.Name), i + 1);
            if (parameter.Attributes.HasFlag(ParameterAttributes.HasDefault))
                metadata.AddConstant(paramHandles[i], parameter.DefaultValue);
            if (parameter.IsParams)
            {
                var ctor = typeof(ParamArrayAttribute).GetConstructor(Type.EmptyTypes)!;
                var blob = new BlobBuilder();
                blob.WriteUInt16(1);
                blob.WriteUInt16(0);
                RecordCustomAttribute(paramHandles[i], ReferenceConstructor(ctor), blob);
            }
        }

        var instance = (attributes & MethodAttributes.Static) == 0;
        var methodHandle = metadata.AddMethodDefinition(attributes, implementation, metadata.GetOrAddString(name),
            DefinedMethodSignature(parameters, result, instance, genericParamCount), bodyOffset, firstParameter);
        return (methodHandle, returnParameter, paramHandles);
    }

    private void EncodeSlot(SignatureTypeEncoder encoder, SlotType type)
    {
        if (type.IsByRef)
        {
            var sig = encoder.Builder;
            sig.WriteByte((byte)SignatureTypeCode.ByReference);
            type = type with { IsByRef = false };
        }
        var shapes = new Stack<(ArrayShapeEncoder Encoder, int Rank)>();
        for (var i = type.ArrayDepth - 1; i >= 0; i--)
            encoder = BeginArrayLayer(encoder, type.ArrayRanks?[i] ?? 1, shapes);
        EncodeSlotElement(encoder, type);
        foreach (var (shape, rank) in shapes)
            shape.Shape(rank, [], []);
    }

    private void EncodeSlotElement(SignatureTypeEncoder encoder, SlotType type)
    {
        if (type.TypeParameterIndex is { } tpIdx)
        {
            encoder.GenericTypeParameter(tpIdx);
            return;
        }
        if (type.MethodParameterIndex is { } mpIdx)
        {
            encoder.GenericMethodTypeParameter(mpIdx);
            return;
        }
        if (type.IsNullableValueType)
        {
            var args = encoder.GenericInstantiation(ReferenceNullableDefinition(), 1, isValueType: true);
            EncodeSlot(args.AddArgument(), type with { ArrayDepth = 0, ArrayRanks = null, IsNullableValueType = false, IsByRef = false });
            return;
        }
        if (type.GenericArguments is { Length: > 0 } genericArgs)
        {
            var args = encoder.GenericInstantiation(type.Handle, genericArgs.Length, type.IsValueType);
            foreach (var arg in genericArgs)
                EncodeSlot(args.AddArgument(), arg);
            return;
        }
        EncodeLeaf(encoder, type);
    }

    private static SignatureTypeEncoder BeginArrayLayer(SignatureTypeEncoder encoder, int rank,
        Stack<(ArrayShapeEncoder Encoder, int Rank)> shapes, bool vector = true)
    {
        if (rank == 1 && vector)
            return encoder.SZArray();
        encoder.Array(out var element, out var shape);
        shapes.Push((shape, rank));
        return element;
    }

    protected PropertyDefinitionHandle DefineProperty(string name, bool instance, IReadOnlyList<ParameterSlot> parameters, SlotType result)
    {
        var blob = new BlobBuilder();
        new BlobEncoder(blob).PropertySignature(instance).Parameters(parameters.Count, out var returns, out var args);
        EncodeSlot(returns.Type(), result);
        foreach (var parameter in parameters)
            EncodeSlot(args.AddParameter().Type(), parameter.Type);
        return metadata.AddProperty(PropertyAttributes.None, metadata.GetOrAddString(name), metadata.GetOrAddBlob(blob));
    }

    private static void EncodeLeaf(SignatureTypeEncoder encoder, SlotType type)
    {
        if (type.Handle.IsNil)
            encoder.PrimitiveType(type.Primitive);
        else
            encoder.Type(type.Handle, type.IsValueType);
    }

    private void EncodeClrType(SignatureTypeEncoder encoder, Type type)
    {
        if (type.IsByRef && type.GetElementType() is { } byRefInner)
        {
            encoder.Builder.WriteByte((byte)SignatureTypeCode.ByReference);
            EncodeClrType(encoder, byRefInner);
            return;
        }

        var shapes = new Stack<(ArrayShapeEncoder Encoder, int Rank)>();
        while (type.IsArray && type.GetElementType() is { } element)
        {
            encoder = BeginArrayLayer(encoder, type.GetArrayRank(), shapes, type.IsSZArray);
            type = element;
        }
        EncodeClrElement(encoder, type);
        foreach (var (shape, rank) in shapes)
            shape.Shape(rank, [], []);
    }

    private void EncodeClrElement(SignatureTypeEncoder encoder, Type type)
    {
        if (type.IsGenericParameter)
        {
            if (type.IsGenericMethodParameter)
                encoder.GenericMethodTypeParameter(type.GenericParameterPosition);
            else
                encoder.GenericTypeParameter(type.GenericParameterPosition);
            return;
        }

        if (type.IsGenericType)
        {
            var def = type.IsGenericTypeDefinition ? type : type.GetGenericTypeDefinition();
            var args = type.GetGenericArguments();
            var inst = encoder.GenericInstantiation(ReferenceType(def), args.Length, def.IsValueType);
            foreach (var arg in args)
                EncodeClrType(inst.AddArgument(), arg);
            return;
        }

        if (TryGetClrPrimitiveCode(type) is { } code)
        {
            encoder.PrimitiveType(code);
            return;
        }

        encoder.Type(ReferenceType(type), type.IsValueType);
    }

    private static PrimitiveTypeCode? TryGetClrPrimitiveCode(Type type)
    {
        var name = type.Assembly.GetName();
        var isCore = name.Name == "System.Private.CoreLib" ||
            (name.Name == "System.Runtime" && TokenHex(name) == CorePublicKeyTokenHex);
        if (!isCore)
            return null;
        return type.FullName switch
        {
            "System.Boolean" => PrimitiveTypeCode.Boolean,
            "System.Char" => PrimitiveTypeCode.Char,
            "System.SByte" => PrimitiveTypeCode.SByte,
            "System.Byte" => PrimitiveTypeCode.Byte,
            "System.Int16" => PrimitiveTypeCode.Int16,
            "System.UInt16" => PrimitiveTypeCode.UInt16,
            "System.Int32" => PrimitiveTypeCode.Int32,
            "System.UInt32" => PrimitiveTypeCode.UInt32,
            "System.Int64" => PrimitiveTypeCode.Int64,
            "System.UInt64" => PrimitiveTypeCode.UInt64,
            "System.Single" => PrimitiveTypeCode.Single,
            "System.Double" => PrimitiveTypeCode.Double,
            "System.String" => PrimitiveTypeCode.String,
            "System.Object" => PrimitiveTypeCode.Object,
            "System.IntPtr" => PrimitiveTypeCode.IntPtr,
            "System.UIntPtr" => PrimitiveTypeCode.UIntPtr,
            _ => null,
        };
    }

    private static bool IsClrVoid(Type type)
    {
        var name = type.Assembly.GetName();
        var isCore = name.Name == "System.Private.CoreLib" ||
            (name.Name == "System.Runtime" && TokenHex(name) == CorePublicKeyTokenHex);
        return isCore && type.FullName == "System.Void";
    }

    private TypeReferenceHandle ReferenceNullableDefinition()
    {
        if (nullableTypeDefRef.IsNil)
            nullableTypeDefRef = ReferenceType(typeof(Nullable<>));
        return nullableTypeDefRef;
    }

    private void FinalizeGenericParameters()
    {
        if (pendingGenericParams.Count == 0)
            return;

        // ECMA-335 requires GenericParam sorted by (Owner coded index, Number).
        pendingGenericParams.Sort(static (a, b) =>
        {
            var cmp = CodedIndex.TypeOrMethodDef(a.Owner).CompareTo(CodedIndex.TypeOrMethodDef(b.Owner));
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var constraints = new List<(GenericParameterHandle Param, EntityHandle Constraint)>();
        foreach (var (owner, index, name, attributes, list) in pendingGenericParams)
        {
            var paramHandle = metadata.AddGenericParameter(owner, attributes, metadata.GetOrAddString(name), index);
            foreach (var constraint in list)
                constraints.Add((paramHandle, GetSlotToken(constraint)));
        }

        foreach (var (paramHandle, constraintHandle) in constraints)
            metadata.AddGenericParameterConstraint(paramHandle, constraintHandle);
    }

    protected void FinalizeCustomAttributes()
    {
        var hasNullable = pendingNullableAttributes.Count > 0 || pendingNullableContextAttributes.Count > 0;
        var hasByRefLike = pendingIsByRefLike.Count > 0;
        var hasReadOnly = pendingIsReadOnly.Count > 0;
        var hasConst = pendingConstAttributes.Count > 0;
        var hasExtension = pendingExtensionAttributes.Count > 0;
        if (!hasNullable && !hasByRefLike && !hasReadOnly && !hasConst && !hasExtension && pendingCustomAttributes.Count == 0)
            return;

        if (hasNullable && !nullableAttributesEmitted)
        {
            EmitNullableAttributeDefinitions();
            nullableAttributesEmitted = true;
        }
        if (hasByRefLike && !isByRefLikeEmitted)
        {
            isByRefLikeCtor = EmitMarkerAttribute("System.Runtime.CompilerServices", "IsByRefLikeAttribute");
            isByRefLikeEmitted = true;
        }
        if (hasReadOnly && !isReadOnlyEmitted)
        {
            isReadOnlyCtor = EmitMarkerAttribute("System.Runtime.CompilerServices", "IsReadOnlyAttribute");
            isReadOnlyEmitted = true;
        }
        if (hasConst && !constAttrEmitted)
        {
            constAttrCtor = EmitMarkerAttribute("Kern.Runtime.CompilerServices", "ConstAttribute", isPublic: true);
            constAttrEmitted = true;
        }
        if (hasExtension && !extensionAttrEmitted)
        {
            extensionAttrCtor = EmitMarkerAttribute("System.Runtime.CompilerServices", "ExtensionAttribute");
            extensionAttrEmitted = true;
        }

        var emptyBlob = metadata.GetOrAddBlob(new byte[] { 1, 0, 0, 0 });
        var entries = new List<(int SortKey, EntityHandle Parent, EntityHandle Ctor, BlobHandle Blob)>(
            pendingNullableAttributes.Count + pendingNullableContextAttributes.Count +
            pendingIsByRefLike.Count + pendingIsReadOnly.Count + pendingConstAttributes.Count + pendingExtensionAttributes.Count);

        foreach (var (parent, ctor, value) in pendingCustomAttributes)
            entries.Add((CodedIndex.HasCustomAttribute(parent), parent, ctor, value));

        foreach (var (parent, flags) in pendingNullableAttributes)
        {
            var blob = new BlobBuilder();
            blob.WriteUInt16(1);
            MethodDefinitionHandle ctor;
            if (flags.Length == 1)
            {
                blob.WriteByte(flags[0]);
                ctor = nullableByteCtor;
            }
            else
            {
                blob.WriteInt32(flags.Length);
                foreach (var flag in flags)
                    blob.WriteByte(flag);
                ctor = nullableByteArrayCtor;
            }
            blob.WriteUInt16(0);
            entries.Add((CodedIndex.HasCustomAttribute(parent), parent, ctor, metadata.GetOrAddBlob(blob)));
        }

        foreach (var (parent, flag) in pendingNullableContextAttributes)
        {
            var blob = new BlobBuilder();
            blob.WriteUInt16(1);
            blob.WriteByte(flag);
            blob.WriteUInt16(0);
            entries.Add((CodedIndex.HasCustomAttribute(parent), parent, nullableContextByteCtor, metadata.GetOrAddBlob(blob)));
        }

        foreach (var target in pendingIsByRefLike)
            entries.Add((CodedIndex.HasCustomAttribute(target), target, isByRefLikeCtor, emptyBlob));
        foreach (var target in pendingIsReadOnly)
            entries.Add((CodedIndex.HasCustomAttribute(target), target, isReadOnlyCtor, emptyBlob));
        foreach (var target in pendingConstAttributes)
            entries.Add((CodedIndex.HasCustomAttribute(target), target, constAttrCtor, emptyBlob));
        foreach (var target in pendingExtensionAttributes)
            entries.Add((CodedIndex.HasCustomAttribute(target), target, extensionAttrCtor, emptyBlob));

        if (pendingInlineArrayAttributes.Count > 0)
        {
            if (inlineArrayCtor.IsNil)
            {
                var attrType = ReferenceType(typeof(System.Runtime.CompilerServices.InlineArrayAttribute));
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: true)
                    .Parameters(1, out var retEnc, out var paramEnc);
                retEnc.Void();
                paramEnc.AddParameter().Type().Int32();
                inlineArrayCtor = metadata.AddMemberReference(attrType, metadata.GetOrAddString(".ctor"),
                    metadata.GetOrAddBlob(sig));
            }
            foreach (var (target, length) in pendingInlineArrayAttributes)
            {
                var blob = new BlobBuilder();
                blob.WriteUInt16(1);
                blob.WriteInt32(length);
                blob.WriteUInt16(0);
                entries.Add((CodedIndex.HasCustomAttribute(target), target, inlineArrayCtor, metadata.GetOrAddBlob(blob)));
            }
        }

        entries.Sort(static (a, b) => a.SortKey.CompareTo(b.SortKey));
        foreach (var (_, parent, ctor, blob) in entries)
            metadata.AddCustomAttribute(parent, ctor, blob);
    }

    private MethodDefinitionHandle EmitMarkerAttribute(string @namespace, string name, bool isPublic = false)
    {
        var attributeBase = ReferenceType(typeof(Attribute));
        var attributeCtorSig = new BlobBuilder();
        new BlobEncoder(attributeCtorSig).MethodSignature(isInstanceMethod: true)
            .Parameters(0, out var r0, out _);
        r0.Void();
        var attributeCtor = metadata.AddMemberReference(attributeBase, metadata.GetOrAddString(".ctor"),
            metadata.GetOrAddBlob(attributeCtorSig));

        var firstField = MetadataTokens.FieldDefinitionHandle(metadata.GetRowCount(TableIndex.Field) + 1);
        var firstMethod = MetadataTokens.MethodDefinitionHandle(metadata.GetRowCount(TableIndex.MethodDef) + 1);
        var attrs = (isPublic ? TypeAttributes.Public : TypeAttributes.NotPublic) | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit;
        metadata.AddTypeDefinition(attrs, metadata.GetOrAddString(@namespace), metadata.GetOrAddString(name),
            attributeBase, firstField, firstMethod);

        var il = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
        il.LoadArgument(0);
        il.Call(attributeCtor);
        il.OpCode(ILOpCode.Ret);
        return DefineMethod(".ctor", il, 1, [],
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            [], null).Method;
    }

    private void EmitNullableAttributeDefinitions()
    {
        var attributeBase = ReferenceType(typeof(Attribute));
        var attributeCtorSig = new BlobBuilder();
        new BlobEncoder(attributeCtorSig).MethodSignature(isInstanceMethod: true)
            .Parameters(0, out var r0, out _);
        r0.Void();
        var attributeCtor = metadata.AddMemberReference(attributeBase, metadata.GetOrAddString(".ctor"),
            metadata.GetOrAddBlob(attributeCtorSig));

        var byteArraySlot = new SlotType(PrimitiveTypeCode.Byte, default, ArrayDepth: 1);
        var byteSlot = new SlotType(PrimitiveTypeCode.Byte, default);

        var firstNullableField = MetadataTokens.FieldDefinitionHandle(metadata.GetRowCount(TableIndex.Field) + 1);
        var firstNullableMethod = MetadataTokens.MethodDefinitionHandle(metadata.GetRowCount(TableIndex.MethodDef) + 1);
        metadata.AddTypeDefinition(
            TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            metadata.GetOrAddString("System.Runtime.CompilerServices"),
            metadata.GetOrAddString("NullableAttribute"),
            attributeBase, firstNullableField, firstNullableMethod);
        var flagsField = DefineField("NullableFlags", byteArraySlot, FieldAttributes.Public | FieldAttributes.InitOnly);

        var il1 = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
        il1.LoadArgument(0);
        il1.Call(attributeCtor);
        il1.LoadArgument(0);
        il1.LoadConstantI4(1);
        il1.OpCode(ILOpCode.Newarr);
        il1.Token(ReferencePrimitiveType(PrimitiveTypeCode.Byte));
        il1.OpCode(ILOpCode.Dup);
        il1.LoadConstantI4(0);
        il1.LoadArgument(1);
        il1.OpCode(ILOpCode.Stelem_i1);
        il1.OpCode(ILOpCode.Stfld);
        il1.Token(flagsField);
        il1.OpCode(ILOpCode.Ret);
        nullableByteCtor = DefineMethod(".ctor", il1, 5, [],
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            [new ParameterSlot("flag", byteSlot)], null).Method;

        var il2 = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
        il2.LoadArgument(0);
        il2.Call(attributeCtor);
        il2.LoadArgument(0);
        il2.LoadArgument(1);
        il2.OpCode(ILOpCode.Stfld);
        il2.Token(flagsField);
        il2.OpCode(ILOpCode.Ret);
        nullableByteArrayCtor = DefineMethod(".ctor", il2, 2, [],
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            [new ParameterSlot("flags", byteArraySlot)], null).Method;

        var firstContextField = MetadataTokens.FieldDefinitionHandle(metadata.GetRowCount(TableIndex.Field) + 1);
        var firstContextMethod = MetadataTokens.MethodDefinitionHandle(metadata.GetRowCount(TableIndex.MethodDef) + 1);
        metadata.AddTypeDefinition(
            TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            metadata.GetOrAddString("System.Runtime.CompilerServices"),
            metadata.GetOrAddString("NullableContextAttribute"),
            attributeBase, firstContextField, firstContextMethod);
        var flagField = DefineField("Flag", byteSlot, FieldAttributes.Public | FieldAttributes.InitOnly);

        var il3 = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
        il3.LoadArgument(0);
        il3.Call(attributeCtor);
        il3.LoadArgument(0);
        il3.LoadArgument(1);
        il3.OpCode(ILOpCode.Stfld);
        il3.Token(flagField);
        il3.OpCode(ILOpCode.Ret);
        nullableContextByteCtor = DefineMethod(".ctor", il3, 2, [],
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            [new ParameterSlot("flag", byteSlot)], null).Method;
    }

    protected BlobBuilder BuildAssembly(MethodDefinitionHandle entryPoint, string? assemblyName = null, PortableSymbols? symbols = null)
    {
        FinalizeGenericParameters();
        FinalizeCustomAttributes();
        var image = new BlobBuilder();
        var header = entryPoint.IsNil ? PEHeaderBuilder.CreateLibraryHeader() : PEHeaderBuilder.CreateExecutableHeader();
        var debugDirectory = new DebugDirectoryBuilder();
        debugDirectory.AddReproducibleEntry();
        if (symbols is not null)
            symbols.Build(metadata.GetRowCounts(), entryPoint, assemblyName!, debugDirectory);
        new ManagedPEBuilder(header, new MetadataRootBuilder(metadata), bodies,
            managedResources: managedResources.Count > 0 ? managedResources : null,
            debugDirectoryBuilder: debugDirectory,
            entryPoint: entryPoint, deterministicIdProvider: DeterministicContentId).Serialize(image);
        return image;
    }

    internal static BlobContentId DeterministicContentId(IEnumerable<Blob> blobs)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var blob in blobs)
            hash.AppendData(blob.GetBytes().AsSpan());
        return BlobContentId.FromHash(hash.GetHashAndReset());
    }

    private BlobHandle ParameterlessConstructorSignature()
    {
        if (constructorSignature.IsNil)
            constructorSignature = MethodSignature(null, [], instance: true);

        return constructorSignature;
    }

    private BlobHandle DefinedMethodSignature(IReadOnlyList<ParameterSlot> parameters, SlotType? result, bool instance, int genericParamCount = 0)
    {
        if (parameters.Count == 0 && result is null && genericParamCount == 0)
            return instance ? ParameterlessConstructorSignature() : voidSignature;

        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature(isInstanceMethod: instance, genericParameterCount: genericParamCount)
            .Parameters(parameters.Count, out var returnType, out var encoder);
        if (result is { } type)
            EncodeSlot(returnType.Type(), type);
        else
            returnType.Void();
        foreach (var parameter in parameters)
            EncodeSlot(encoder.AddParameter().Type(), parameter.Type);

        return metadata.GetOrAddBlob(signature);
    }

    private BlobHandle MethodSignature(PrimitiveTypeCode? result, ReadOnlySpan<PrimitiveTypeCode> parameterTypes, bool instance = false)
    {
        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature(isInstanceMethod: instance)
            .Parameters(parameterTypes.Length, out var returnType, out var parameters);
        if (result is { } type)
            returnType.Type().PrimitiveType(type);
        else
            returnType.Void();

        foreach (var parameter in parameterTypes)
            parameters.AddParameter().Type().PrimitiveType(parameter);

        return metadata.GetOrAddBlob(signature);
    }
}
