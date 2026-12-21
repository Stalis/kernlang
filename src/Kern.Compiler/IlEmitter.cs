using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Kern.Compiler;

public abstract class IlEmitter
{
    private static readonly Assembly runtimeContract = Assembly.Load("System.Runtime");
    private const string CorePublicKeyTokenHex = "B03F5F7F11D50A3A";

    private readonly MetadataBuilder metadata = new();
    private readonly Dictionary<AssemblyKey, AssemblyReferenceHandle> assemblyReferences = new();
    private readonly Dictionary<TypeKey, TypeReferenceHandle> typeReferences = new();
    private readonly Dictionary<SlotType, TypeSpecificationHandle> typeSpecifications = new();
    private readonly Dictionary<FieldInfo, MemberReferenceHandle> fieldReferences = new();
    private readonly Dictionary<ConstructorInfo, MemberReferenceHandle> constructorReferences = new();
    private readonly Dictionary<MethodInfo, MemberReferenceHandle> methodReferences = new();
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
    private bool nullableAttributesEmitted;
    private readonly List<(EntityHandle Parent, byte[] Flags)> pendingNullableAttributes = [];
    private readonly List<(EntityHandle Parent, byte Flag)> pendingNullableContextAttributes = [];

    private readonly record struct AssemblyKey(string Name, Version? Version, string? Culture, string? PublicKeyToken);
    private readonly record struct TypeKey(AssemblyKey Assembly, string Namespace, string Name, string? DeclaringFullName);

    protected IlEmitter(string assemblyName, bool library)
    {
        bodyEncoder = new MethodBodyStreamEncoder(bodies);
        metadata.AddModule(0, metadata.GetOrAddString(assemblyName + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(assemblyName), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);

        var firstField = MetadataTokens.FieldDefinitionHandle(1);
        var firstMethod = MetadataTokens.MethodDefinitionHandle(1);
        metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default, firstField, firstMethod);
        voidSignature = MethodSignature(null, []);
        var moduleAttributes = TypeAttributes.Abstract | TypeAttributes.Sealed;
        if (library)
        {
            metadata.AddTypeDefinition(moduleAttributes | TypeAttributes.Public,
                metadata.GetOrAddString("Kern"), metadata.GetOrAddString(assemblyName),
                ReferenceType(typeof(object)), firstField, firstMethod);
        }
        else
        {
            metadata.AddTypeDefinition(moduleAttributes, default, metadata.GetOrAddString("<KernProgram>"),
                ReferenceType(typeof(object)), firstField, firstMethod);
        }
    }

    protected IlEmitter(string assemblyName, bool library, bool customDefaultModule)
    {
        bodyEncoder = new MethodBodyStreamEncoder(bodies);
        metadata.AddModule(0, metadata.GetOrAddString(assemblyName + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(assemblyName), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);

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

    protected int GetCurrentFieldCount() => metadata.GetRowCount(TableIndex.Field);
    protected int GetCurrentMethodCount() => metadata.GetRowCount(TableIndex.MethodDef);

    protected void DefineStaticClass(string? @namespace, string name, bool isPublic, MethodDefinitionHandle firstMethod, FieldDefinitionHandle firstField)
    {
        var attributes = TypeAttributes.Abstract | TypeAttributes.Sealed | (isPublic ? TypeAttributes.Public : TypeAttributes.NotPublic);
        var ns = string.IsNullOrEmpty(@namespace) ? default : metadata.GetOrAddString(@namespace);
        metadata.AddTypeDefinition(attributes, ns, metadata.GetOrAddString(name), ReferenceType(typeof(object)), firstField, firstMethod);
    }

    protected TypeDefinitionHandle DefineAggregate(string name, MethodDefinitionHandle firstMethod, FieldDefinitionHandle firstField,
        EntityHandle baseType, bool isStruct, string? @namespace = null)
    {
        var ns = string.IsNullOrEmpty(@namespace) ? default : metadata.GetOrAddString(@namespace);
        var extends = baseType.IsNil ? ReferenceType(isStruct ? typeof(ValueType) : typeof(object)) : baseType;
        return metadata.AddTypeDefinition(
            isStruct ? TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout : TypeAttributes.Public,
            ns, metadata.GetOrAddString(name), extends, firstField, firstMethod);
    }

    protected TypeDefinitionHandle DefineInterface(string name, MethodDefinitionHandle firstMethod, FieldDefinitionHandle firstField,
        string? @namespace = null)
    {
        var ns = string.IsNullOrEmpty(@namespace) ? default : metadata.GetOrAddString(@namespace);
        return metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract,
            ns, metadata.GetOrAddString(name), default, firstField, firstMethod);
    }

    protected void ImplementInterface(TypeDefinitionHandle type, EntityHandle contract) =>
        metadata.AddInterfaceImplementation(type, contract);

    protected void DefineEnum(string name, TypeDefinitionHandle definition, MethodDefinitionHandle firstMethod,
        FieldDefinitionHandle firstField, IReadOnlyDictionary<string, int> members, string? @namespace = null)
    {
        var ns = string.IsNullOrEmpty(@namespace) ? default : metadata.GetOrAddString(@namespace);
        metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Sealed, ns, metadata.GetOrAddString(name),
            ReferenceType(typeof(Enum)), firstField, firstMethod);
        DefineField("value__", new SlotType(PrimitiveTypeCode.Int32, default),
            FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName);
        var enumSlot = new SlotType(default, definition, IsValueType: true);
        foreach (var (member, value) in members)
        {
            var field = DefineField(member, enumSlot,
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
            metadata.AddConstant(field, value);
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
            return runtimeContract;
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

    protected MemberReferenceHandle ReferenceField(FieldInfo field)
    {
        if (fieldReferences.TryGetValue(field, out var reference))
            return reference;

        var signature = new BlobBuilder();
        EncodeClrType(new BlobEncoder(signature).FieldSignature(), field.FieldType);
        reference = metadata.AddMemberReference(ReferenceType(field.DeclaringType!), metadata.GetOrAddString(field.Name),
            metadata.GetOrAddBlob(signature));
        fieldReferences.Add(field, reference);
        return reference;
    }

    protected MemberReferenceHandle ReferenceConstructor(ConstructorInfo constructor)
    {
        if (constructorReferences.TryGetValue(constructor, out var reference))
            return reference;

        var parameters = constructor.GetParameters();
        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature(isInstanceMethod: true)
            .Parameters(parameters.Length, out var returnType, out var paramEncoder);
        returnType.Void();
        foreach (var parameter in parameters)
            EncodeClrType(paramEncoder.AddParameter().Type(), parameter.ParameterType);

        reference = metadata.AddMemberReference(ReferenceType(constructor.DeclaringType!), metadata.GetOrAddString(".ctor"),
            metadata.GetOrAddBlob(signature));
        constructorReferences.Add(constructor, reference);
        return reference;
    }

    protected MemberReferenceHandle ReferenceMethod(MethodInfo method)
    {
        if (methodReferences.TryGetValue(method, out var reference))
            return reference;

        var parameters = method.GetParameters();
        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature(isInstanceMethod: !method.IsStatic)
            .Parameters(parameters.Length, out var returnType, out var paramEncoder);
        if (IsClrVoid(method.ReturnType))
            returnType.Void();
        else
            EncodeClrType(returnType.Type(), method.ReturnType);
        foreach (var parameter in parameters)
            EncodeClrType(paramEncoder.AddParameter().Type(), parameter.ParameterType);

        reference = metadata.AddMemberReference(ReferenceType(method.DeclaringType!), metadata.GetOrAddString(method.Name),
            metadata.GetOrAddBlob(signature));
        methodReferences.Add(method, reference);
        return reference;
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
        }, withDefault ? "GetValueOrDefault" : "GetValueOrDefault");

    private MemberReferenceHandle GetNullableMember(SlotType inner, string keyName, Func<BlobHandle> buildSignature, string? memberName = null)
    {
        var key = (inner, keyName);
        if (nullableMembers.TryGetValue(key, out var handle))
            return handle;

        var nullableSlot = inner with { IsNullableValueType = true, ArrayDepth = 0 };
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

    protected readonly record struct SlotType(PrimitiveTypeCode Primitive, EntityHandle Handle, bool IsValueType = false,
        int ArrayDepth = 0, bool IsNullableValueType = false);
    protected readonly record struct ParameterSlot(string Name, SlotType Type);

    protected TypeSpecificationHandle ReferenceTypeSpecification(SlotType type)
    {
        if (!typeSpecifications.TryGetValue(type, out var reference))
        {
            var signature = new BlobBuilder();
            EncodeSlot(new BlobEncoder(signature).TypeSpecificationSignature(), type);
            reference = metadata.AddTypeSpecification(metadata.GetOrAddBlob(signature));
            typeSpecifications.Add(type, reference);
        }
        return reference;
    }

    protected EntityHandle GetSlotToken(SlotType slot)
    {
        if (slot.ArrayDepth > 0 || slot.IsNullableValueType)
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
            PrimitiveTypeCode.String => typeof(string),
            PrimitiveTypeCode.Object => typeof(object),
            _ => throw new InvalidOperationException($"Unsupported CLR primitive '{primitive}'."),
        });

    protected (MethodDefinitionHandle Method, ParameterHandle ReturnParameter, ParameterHandle[] Parameters) DefineMethod(
        string name, InstructionEncoder il, int maxStack, IReadOnlyList<SlotType> locals,
        MethodAttributes attributes, IReadOnlyList<ParameterSlot> parameters, SlotType? result)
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
        return AddMethod(name, attributes, parameters, result, bodyOffset);
    }

    protected (MethodDefinitionHandle Method, ParameterHandle ReturnParameter, ParameterHandle[] Parameters) DefineInterfaceMethod(
        string name, IReadOnlyList<ParameterSlot> parameters, SlotType? result) =>
        AddMethod(name, MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual |
            MethodAttributes.NewSlot | MethodAttributes.HideBySig, parameters, result, bodyOffset: -1);

    private (MethodDefinitionHandle Method, ParameterHandle ReturnParameter, ParameterHandle[] Parameters) AddMethod(
        string name, MethodAttributes attributes, IReadOnlyList<ParameterSlot> parameters, SlotType? result, int bodyOffset)
    {
        var firstParameter = MetadataTokens.ParameterHandle(metadata.GetRowCount(TableIndex.Param) + 1);
        var returnParameter = metadata.AddParameter(ParameterAttributes.None, default, 0);
        var paramHandles = parameters.Count == 0 ? [] : new ParameterHandle[parameters.Count];
        for (var i = 0; i < parameters.Count; i++)
            paramHandles[i] = metadata.AddParameter(ParameterAttributes.None, metadata.GetOrAddString(parameters[i].Name), i + 1);

        var instance = (attributes & MethodAttributes.Static) == 0;
        var methodHandle = metadata.AddMethodDefinition(attributes, MethodImplAttributes.IL, metadata.GetOrAddString(name),
            DefinedMethodSignature(parameters, result, instance), bodyOffset, firstParameter);
        return (methodHandle, returnParameter, paramHandles);
    }

    private void EncodeSlot(SignatureTypeEncoder encoder, SlotType type)
    {
        for (var i = 0; i < type.ArrayDepth; i++)
            encoder = encoder.SZArray();
        if (type.IsNullableValueType)
        {
            var args = encoder.GenericInstantiation(ReferenceNullableDefinition(), 1, isValueType: true);
            EncodeLeaf(args.AddArgument(), type);
            return;
        }
        EncodeLeaf(encoder, type);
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
        while (type.IsArray && type.GetElementType() is { } element)
        {
            encoder = encoder.SZArray();
            type = element;
        }

        if (NullableMetadata.IsNullableValueType(type))
        {
            var inner = type.GetGenericArguments()[0];
            var args = encoder.GenericInstantiation(ReferenceNullableDefinition(), 1, isValueType: true);
            EncodeClrType(args.AddArgument(), inner);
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

    protected void FinalizeNullableAttributes()
    {
        if (pendingNullableAttributes.Count == 0 && pendingNullableContextAttributes.Count == 0)
            return;

        if (!nullableAttributesEmitted)
        {
            EmitNullableAttributeDefinitions();
            nullableAttributesEmitted = true;
        }

        // ECMA-335 requires CustomAttribute rows to be sorted by Parent coded index.
        var entries = new List<(int SortKey, EntityHandle Parent, MethodDefinitionHandle Ctor, byte[] Blob)>(
            pendingNullableAttributes.Count + pendingNullableContextAttributes.Count);

        foreach (var (parent, flags) in pendingNullableAttributes)
        {
            var blob = new BlobBuilder();
            blob.WriteUInt16(1); // prolog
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
            blob.WriteUInt16(0); // NumNamed
            entries.Add((CodedIndex.HasCustomAttribute(parent), parent, ctor, blob.ToArray()));
        }

        foreach (var (parent, flag) in pendingNullableContextAttributes)
        {
            var blob = new BlobBuilder();
            blob.WriteUInt16(1); // prolog
            blob.WriteByte(flag);
            blob.WriteUInt16(0); // NumNamed
            entries.Add((CodedIndex.HasCustomAttribute(parent), parent, nullableContextByteCtor, blob.ToArray()));
        }

        entries.Sort(static (a, b) => a.SortKey.CompareTo(b.SortKey));
        foreach (var (_, parent, ctor, bytes) in entries)
            metadata.AddCustomAttribute(parent, ctor, metadata.GetOrAddBlob(bytes));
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

    protected BlobBuilder BuildAssembly(MethodDefinitionHandle entryPoint)
    {
        FinalizeNullableAttributes();
        var image = new BlobBuilder();
        var header = entryPoint.IsNil ? PEHeaderBuilder.CreateLibraryHeader() : PEHeaderBuilder.CreateExecutableHeader();
        new ManagedPEBuilder(header, new MetadataRootBuilder(metadata), bodies,
            entryPoint: entryPoint).Serialize(image);
        return image;
    }

    private BlobHandle ParameterlessConstructorSignature()
    {
        if (constructorSignature.IsNil)
            constructorSignature = MethodSignature(null, [], instance: true);

        return constructorSignature;
    }

    private BlobHandle DefinedMethodSignature(IReadOnlyList<ParameterSlot> parameters, SlotType? result, bool instance)
    {
        if (parameters.Count == 0 && result is null)
            return instance ? ParameterlessConstructorSignature() : voidSignature;

        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature(isInstanceMethod: instance)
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
