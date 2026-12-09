using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Kern.Compiler;

public abstract class IlEmitter
{
    private static readonly Assembly runtimeContract = Assembly.Load("System.Runtime");

    private readonly MetadataBuilder metadata = new();
    private readonly Dictionary<Assembly, AssemblyReferenceHandle> assemblyReferences = new();
    private readonly Dictionary<Type, TypeReferenceHandle> typeReferences = new();
    private readonly Dictionary<SlotType, TypeSpecificationHandle> arrayReferences = new();
    private readonly BlobBuilder bodies = new();
    private readonly MethodBodyStreamEncoder bodyEncoder;
    private readonly BlobHandle voidSignature;
    private BlobHandle constructorSignature;
    private MemberReferenceHandle objectConstructor;

    protected IlEmitter(string assemblyName, bool library)
    {
        bodyEncoder = new MethodBodyStreamEncoder(bodies);
        metadata.AddModule(0, metadata.GetOrAddString(assemblyName + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(assemblyName), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);

        var firstField = MetadataTokens.FieldDefinitionHandle(1);
        var firstMethod = MetadataTokens.MethodDefinitionHandle(1);
        metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default, firstField, firstMethod);
        var moduleAttributes = TypeAttributes.Abstract | TypeAttributes.Sealed;
        metadata.AddTypeDefinition(library ? moduleAttributes | TypeAttributes.Public : moduleAttributes,
            library ? metadata.GetOrAddString("Kern") : default, metadata.GetOrAddString(library ? assemblyName : "<KernProgram>"),
            ReferenceType(typeof(object)), firstField, firstMethod);
        voidSignature = MethodSignature(null, []);
    }

    protected TypeDefinitionHandle GetNextTypeDefinition(int offset) =>
        MetadataTokens.TypeDefinitionHandle(metadata.GetRowCount(TableIndex.TypeDef) + offset + 1);

    protected void DefineAggregate(string name, MethodDefinitionHandle firstMethod, FieldDefinitionHandle firstField,
        TypeDefinitionHandle baseType, bool isStruct) =>
        metadata.AddTypeDefinition(isStruct ? TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout : TypeAttributes.Public,
            default, metadata.GetOrAddString(name),
            baseType.IsNil ? ReferenceType(isStruct ? typeof(ValueType) : typeof(object)) : (EntityHandle)baseType, firstField, firstMethod);

    protected void DefineInterface(string name, MethodDefinitionHandle firstMethod, FieldDefinitionHandle firstField) =>
        metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract,
            default, metadata.GetOrAddString(name), default, firstField, firstMethod);

    protected void ImplementInterface(TypeDefinitionHandle type, TypeDefinitionHandle contract) =>
        metadata.AddInterfaceImplementation(type, contract);

    protected void DefineEnum(string name, TypeDefinitionHandle definition, MethodDefinitionHandle firstMethod,
        FieldDefinitionHandle firstField, IReadOnlyDictionary<string, int> members)
    {
        metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Sealed, default, metadata.GetOrAddString(name),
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

    protected void CallBaseConstructor(InstructionEncoder il, MethodDefinitionHandle baseConstructor)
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
        if (typeReferences.TryGetValue(type, out var typeReference))
            return typeReference;

        // Export CLR base types through the contract assembly used by .NET reference packs.
        var definingAssembly = type == typeof(object) || type == typeof(ValueType) || type == typeof(Enum)
            ? runtimeContract : type.Assembly;
        if (!assemblyReferences.TryGetValue(definingAssembly, out var assemblyReference))
        {
            var assembly = definingAssembly.GetName();
            var culture = string.IsNullOrEmpty(assembly.CultureName) ? default : metadata.GetOrAddString(assembly.CultureName);
            var token = assembly.GetPublicKeyToken();
            assemblyReference = metadata.AddAssemblyReference(metadata.GetOrAddString(assembly.Name!), assembly.Version!, culture,
                token is { Length: > 0 } ? metadata.GetOrAddBlob(token) : default, 0, default);
            assemblyReferences.Add(definingAssembly, assemblyReference);
        }

        var typeNamespace = string.IsNullOrEmpty(type.Namespace) ? default : metadata.GetOrAddString(type.Namespace);
        typeReference = metadata.AddTypeReference(assemblyReference, typeNamespace, metadata.GetOrAddString(type.Name));
        typeReferences.Add(type, typeReference);
        return typeReference;
    }

    protected MemberReferenceHandle ReferenceMethod(MethodInfo method, PrimitiveTypeCode? result, ReadOnlySpan<PrimitiveTypeCode> parameters) =>
        metadata.AddMemberReference(ReferenceType(method.DeclaringType!), metadata.GetOrAddString(method.Name),
            MethodSignature(result, parameters, instance: !method.IsStatic));

    protected void CallVirtual(InstructionEncoder il, EntityHandle method, Type? constrainedType = null)
    {
        if (constrainedType is not null)
        {
            il.OpCode(ILOpCode.Constrained);
            il.Token(ReferenceType(constrainedType));
        }

        il.OpCode(ILOpCode.Callvirt);
        il.Token(method);
    }

    protected void LoadString(InstructionEncoder il, string value) => il.LoadString(metadata.GetOrAddUserString(value));

    protected readonly record struct SlotType(PrimitiveTypeCode Primitive, TypeDefinitionHandle Definition, bool IsValueType = false,
        int ArrayDepth = 0);
    protected readonly record struct ParameterSlot(string Name, SlotType Type);

    protected TypeSpecificationHandle ReferenceArrayType(SlotType type)
    {
        if (!arrayReferences.TryGetValue(type, out var reference))
        {
            var signature = new BlobBuilder();
            EncodeSlot(new BlobEncoder(signature).TypeSpecificationSignature(), type);
            reference = metadata.AddTypeSpecification(metadata.GetOrAddBlob(signature));
            arrayReferences.Add(type, reference);
        }
        return reference;
    }

    protected void DefineMethod(string name, InstructionEncoder il, int maxStack, IReadOnlyList<SlotType> locals,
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
        AddMethod(name, attributes, parameters, result, bodyOffset);
    }

    protected void DefineInterfaceMethod(string name, IReadOnlyList<ParameterSlot> parameters, SlotType? result) =>
        AddMethod(name, MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual |
            MethodAttributes.NewSlot | MethodAttributes.HideBySig, parameters, result, bodyOffset: -1);

    private void AddMethod(string name, MethodAttributes attributes, IReadOnlyList<ParameterSlot> parameters, SlotType? result, int bodyOffset)
    {
        var firstParameter = MetadataTokens.ParameterHandle(metadata.GetRowCount(TableIndex.Param) + 1);
        for (var i = 0; i < parameters.Count; i++)
            metadata.AddParameter(ParameterAttributes.None, metadata.GetOrAddString(parameters[i].Name), i + 1);

        var instance = (attributes & MethodAttributes.Static) == 0;
        metadata.AddMethodDefinition(attributes, MethodImplAttributes.IL, metadata.GetOrAddString(name),
            DefinedMethodSignature(parameters, result, instance), bodyOffset, firstParameter);
    }

    private static void EncodeSlot(SignatureTypeEncoder encoder, SlotType type)
    {
        for (var i = 0; i < type.ArrayDepth; i++)
            encoder = encoder.SZArray();
        if (type.Definition.IsNil)
            encoder.PrimitiveType(type.Primitive);
        else
            encoder.Type(type.Definition, type.IsValueType);
    }

    protected BlobBuilder BuildAssembly(MethodDefinitionHandle entryPoint)
    {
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
