using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Kern.Compiler;

public sealed partial class KernIlEmitter
{
    private readonly Dictionary<BoundRoutine, BoundProperty> accessorProperties = new();
    private readonly Dictionary<BoundProperty, FieldDefinitionHandle> backingFields = new();
    private readonly Dictionary<BoundProperty, PropertyDefinitionHandle> properties = new();
    private readonly Dictionary<BoundRoutine, ParameterHandle> returnParameters = new();
    private readonly Dictionary<BoundVariable, ParameterHandle> attributeParameters = new(ReferenceEqualityComparer.Instance);

    private static bool HasBackingField(BoundProperty property) =>
        property.Getter?.IsAutoAccessor == true || property.Setter?.IsAutoAccessor == true;

    private IEnumerable<BoundRoutine> AggregateMethods(BoundAggregate type)
    {
        foreach (var method in type.Methods.Concat(type.LambdaMethods))
            if (!lambdaEnvironments.ContainsKey(method))
                yield return method;
        foreach (var property in type.Properties)
        {
            if (property.Getter is { } getter)
            {
                accessorProperties.TryAdd(getter, property);
                yield return getter;
            }
            if (property.Setter is { } setter)
            {
                accessorProperties.TryAdd(setter, property);
                yield return setter;
            }
        }
    }

    private void RecordParameterHandles(BoundRoutine routine, ParameterHandle returns, ParameterHandle[] parameters)
    {
        returnParameters.Add(routine, returns);
        for (var i = 0; i < parameters.Length; i++)
            attributeParameters[routine.Parameters[i]] = parameters[i];
    }

    private MemberReferenceHandle ReferenceOpenOwnerField(BoundAggregate owner, string name, SlotType fieldType) =>
        ReferenceFieldOnTypeSpec(MakeOpenGenericSlot(owner), name, fieldType);

    private void EmitAutoAccessor(BoundRoutine routine, InstructionEncoder il)
    {
        var property = accessorProperties[routine];
        var getter = routine == property.Getter;
        EntityHandle field = backingFields[property];
        if (property.Owner.TypeParameters.Count > 0)
            field = ReferenceOpenOwnerField(property.Owner, $"<{property.Name}>k__BackingField", ToSlot(property.Type));
        if (!property.IsStatic)
            il.LoadArgument(0);
        if (!getter)
            il.LoadArgument(property.IsStatic ? 0 : 1);
        il.OpCode(getter
            ? property.IsStatic ? ILOpCode.Ldsfld : ILOpCode.Ldfld
            : property.IsStatic ? ILOpCode.Stsfld : ILOpCode.Stfld);
        il.Token(field);
        il.OpCode(ILOpCode.Ret);
        var attributes = MemberAccess(routine.Visibility) | MethodAttributes.SpecialName | MethodAttributes.HideBySig |
            (routine.IsStatic ? MethodAttributes.Static : 0);
        var (handle, returns, parameters) = DefineMethod(routine.Name, il, 2, [], attributes, GetParameters(routine),
            getter ? ToSlot(property.Type) : null);
        EmitRoutineNullableMetadata(routine, returns, parameters);
        RecordParameterHandles(routine, returns, parameters);
    }

    private static MethodAttributes MemberAccess(MemberVisibility visibility) => visibility switch
    {
        MemberVisibility.Protected => MethodAttributes.Family,
        MemberVisibility.Private => MethodAttributes.Private,
        MemberVisibility.Internal => MethodAttributes.Assembly,
        _ => MethodAttributes.Public,
    };

    private void EmitDeclarationMetadata(BoundProgram program, IReadOnlyList<BoundModule> modules)
    {
        foreach (var module in modules)
        {
            foreach (var owner in module.Aggregates)
            {
                if (owner.Properties.Count > 0)
                {
                    var first = MetadataTokens.PropertyDefinitionHandle(metadata.GetRowCount(TableIndex.Property) + 1);
                    metadata.AddPropertyMap(types[owner], first);
                }
                foreach (var property in owner.Properties)
                {
                    var handle = DefineProperty(property.Parameters.Count == 0 ? property.Name : "Item", !property.IsStatic,
                        property.Parameters.Select(parameter => new ParameterSlot(parameter.Name, ToSlot(parameter.Type))).ToArray(),
                        ToSlot(property.Type));
                    properties.Add(property, handle);
                    EmitNullableMetadata(handle, property.Type);
                    if (property.Getter is { } getter)
                        metadata.AddMethodSemantics(handle, MethodSemanticsAttributes.Getter, methods[getter]);
                    if (property.Setter is { } setter)
                        metadata.AddMethodSemantics(handle, MethodSemanticsAttributes.Setter, methods[setter]);
                }
                if (owner.Properties.Any(property => property.Parameters.Count != 0))
                {
                    var ctor = typeof(DefaultMemberAttribute).GetConstructor([typeof(string)])!;
                    var blob = new BlobBuilder();
                    blob.WriteUInt16(1);
                    blob.WriteSerializedString("Item");
                    blob.WriteUInt16(0);
                    RecordCustomAttribute(types[owner], ReferenceConstructor(ctor), blob);
                }
                foreach (var method in owner.Methods)
                    if (method.ExplicitInterface is { } contract)
                        EmitExplicitImplementation(owner, method, contract);
            }
        }

        foreach (var module in modules)
            foreach (var contract in module.Interfaces)
                foreach (var parent in contract.Bases.Select(GetTypeToken).OrderBy(CodedIndex.TypeDefOrRefOrSpec))
                    ImplementInterface(interfaceTypes[contract], parent);

        foreach (var attribute in program.Attributes)
        {
            if (attribute.Constructor.DeclaringType?.FullName == "System.Runtime.InteropServices.DllImportAttribute")
                continue;
            var target = attribute.Symbol switch
            {
                BoundAggregate owner => (EntityHandle)types[owner],
                BoundEnum type => enumTypes[type],
                BoundInterface type => interfaceTypes[type],
                BoundField field => fields[field],
                BoundProperty property => properties[property],
                BoundRoutine routine when attribute.Target == AttributeTargets.ReturnValue => returnParameters[routine],
                BoundRoutine routine => methods[routine],
                BoundVariable variable => attributeParameters[variable],
                _ => throw new CompilationException("Unsupported attribute target."),
            };
            RecordCustomAttribute(target, ReferenceConstructor(attribute.Constructor), SerializeAttribute(attribute));
        }
    }

    private void EmitExplicitImplementation(BoundAggregate owner, BoundRoutine method, KernType contract)
    {
        EntityHandle declaration;
        if (method.ExplicitKernMethod is { } signature)
            declaration = contract.IsGenericInstance
                ? ReferenceMemberOnTypeSpec(ToSlot(contract), signature.Name, true, signature.TypeParameters.Count,
                    GetParameters(signature), signature.Result.IsVoid ? null : ToSlot(signature.Result))
                : methods[signature];
        else if (method.ExplicitClrMethod is { } imported)
            declaration = ReferenceMethod(imported, contract.IsGenericInstance ? ToSlot(contract) : null);
        else
            throw new CompilationException("Unresolved explicit interface implementation.");
        metadata.AddMethodImplementation(types[owner], methods[method], declaration);
    }

    private void EmitNativeRoutine(BoundRoutine routine, BoundPInvoke import)
    {
        // ImplMap stores the runtime interop flags rather than a DllImport custom attribute blob.
        var flags = 0x0100; // Winapi
        var preserveSig = true;
        foreach (var item in import.Attribute.Named)
        {
            var value = AttributeConstant(item.Value);
            var enabled = value is true;
            switch (item.Member.Name)
            {
                case "EntryPoint": break;
                case "ExactSpelling": if (enabled) flags |= 0x0001; break;
                case "CharSet": flags = (flags & ~0x0006) | ((Convert.ToInt32(value) - 1) << 1 & 0x0006); break;
                case "SetLastError": if (enabled) flags |= 0x0040; break;
                case "CallingConvention": flags = (flags & ~0x0700) | (Convert.ToInt32(value) << 8 & 0x0700); break;
                case "BestFitMapping": flags |= enabled ? 0x0010 : 0x0020; break;
                case "ThrowOnUnmappableChar": flags |= enabled ? 0x1000 : 0x2000; break;
                case "PreserveSig": preserveSig = enabled; break;
            }
        }
        var (_, returns, parameters) = DefineImportedMethod(routine.Name, MemberAccess(routine.Visibility) | MethodAttributes.Static |
            MethodAttributes.HideBySig, GetParameters(routine), routine.Result.IsVoid ? null : ToSlot(routine.Result),
            import.Library, import.EntryPoint, (MethodImportAttributes)flags, preserveSig);
        EmitRoutineNullableMetadata(routine, returns, parameters);
        RecordParameterHandles(routine, returns, parameters);
    }

    private static BlobBuilder SerializeAttribute(BoundAttributeApplication attribute)
    {
        var blob = new BlobBuilder();
        blob.WriteUInt16(1);
        var parameters = attribute.Constructor.GetParameters();
        for (var i = 0; i < parameters.Length; i++)
            WriteAttributeValue(blob, parameters[i].ParameterType, attribute.Positional[i]);
        blob.WriteUInt16(checked((ushort)attribute.Named.Count));
        foreach (var (member, value) in attribute.Named)
        {
            var type = member is FieldInfo field ? field.FieldType : ((PropertyInfo)member).PropertyType;
            blob.WriteByte(member is FieldInfo ? (byte)0x53 : (byte)0x54);
            WriteAttributeType(blob, type);
            blob.WriteSerializedString(member.Name);
            WriteAttributeValue(blob, type, value);
        }
        return blob;
    }

    private static void WriteAttributeType(BlobBuilder blob, Type type)
    {
        if (type.IsArray)
        {
            blob.WriteByte(0x1D);
            WriteAttributeType(blob, type.GetElementType()!);
        }
        else if (type.IsEnum)
        {
            blob.WriteByte(0x55);
            blob.WriteSerializedString(type.AssemblyQualifiedName);
        }
        else
            blob.WriteByte(type.FullName switch
            {
                "System.Boolean" => 2, "System.Char" => 3, "System.SByte" => 4, "System.Byte" => 5,
                "System.Int16" => 6, "System.UInt16" => 7, "System.Int32" => 8, "System.UInt32" => 9,
                "System.Int64" => 10, "System.UInt64" => 11, "System.Single" => 12, "System.Double" => 13,
                "System.String" => 14, "System.Type" => 0x50, "System.Object" => 0x51,
                _ => throw new CompilationException($"Unsupported attribute argument type '{type}'."),
            });
    }

    private static void WriteAttributeValue(BlobBuilder blob, Type type, BoundExpression value)
    {
        if (value is BoundConversion { Kind: ConversionKind.Identity } conversion)
            value = conversion.Operand;
        if (type.IsArray)
        {
            if (value is BoundNull)
            {
                blob.WriteInt32(-1);
                return;
            }
            if (value is not BoundArrayLiteral array)
                throw new CompilationException("Expected a constant attribute array.");
            blob.WriteInt32(array.Elements.Count);
            foreach (var element in array.Elements)
                WriteAttributeValue(blob, type.GetElementType()!, element);
            return;
        }
        if (type.FullName == "System.Object")
        {
            var boxed = value is BoundBox box ? box.Value : value;
            var actual = boxed.Type.Enum is not null
                ? throw new CompilationException("Boxed Kern enum attribute arguments require a CLR enum declaration.")
                : boxed is BoundNull ? typeof(string) : boxed.Type.ClrType ?? boxed.Type.ClrPrimitive;
            WriteAttributeType(blob, actual);
            WriteAttributeValue(blob, actual, boxed);
            return;
        }

        var constant = AttributeConstant(value);
        if (type.IsEnum)
            type = type.GetEnumUnderlyingType();
        switch (type.FullName)
        {
            case "System.Boolean": blob.WriteByte(Convert.ToBoolean(constant) ? (byte)1 : (byte)0); break;
            case "System.Char": blob.WriteUInt16(Convert.ToChar(constant)); break;
            case "System.SByte": blob.WriteSByte(Convert.ToSByte(constant)); break;
            case "System.Byte": blob.WriteByte(Convert.ToByte(constant)); break;
            case "System.Int16": blob.WriteInt16(Convert.ToInt16(constant)); break;
            case "System.UInt16": blob.WriteUInt16(Convert.ToUInt16(constant)); break;
            case "System.Int32": blob.WriteInt32(Convert.ToInt32(constant)); break;
            case "System.UInt32": blob.WriteUInt32(Convert.ToUInt32(constant)); break;
            case "System.Int64": blob.WriteInt64(Convert.ToInt64(constant)); break;
            case "System.UInt64": blob.WriteUInt64(Convert.ToUInt64(constant)); break;
            case "System.Single": blob.WriteSingle(Convert.ToSingle(constant)); break;
            case "System.Double": blob.WriteDouble(Convert.ToDouble(constant)); break;
            case "System.String":
            case "System.Type": blob.WriteSerializedString((string?)constant); break;
            default: throw new CompilationException($"Unsupported attribute argument type '{type}'.");
        }
    }

    private static object? AttributeConstant(BoundExpression value)
    {
        if (value is BoundClrFieldPlace { Field.IsLiteral: true } field)
            return field.Field.GetRawConstantValue();
        if (value is BoundNegation { Operand: BoundInteger integer })
            value = integer with { Value = -integer.Value };
        if (value is BoundNegation { Operand: BoundReal real })
            value = real with { Value = -real.Value };
        if (TryGetMetadataDefault(value, out var constant))
            return constant;
        throw new CompilationException("Expected a CLR attribute constant.");
    }
}
