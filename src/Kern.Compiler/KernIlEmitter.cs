using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Kern.Compiler;

public sealed partial class KernIlEmitter : IlEmitter
{
    private readonly Dictionary<BoundRoutine, MethodDefinitionHandle> methods = new();
    private readonly Dictionary<BoundAggregate, TypeDefinitionHandle> types = new();
    private readonly Dictionary<(KernType ElementType, int Length), TypeDefinitionHandle> inlineArrayTypes = new();
    private readonly Dictionary<(KernType ElementType, int Length), FieldDefinitionHandle> inlineArrayFields = new();
    private readonly Dictionary<BoundEnum, TypeDefinitionHandle> enumTypes = new();
    private readonly Dictionary<BoundInterface, TypeDefinitionHandle> interfaceTypes = new();
    private readonly Dictionary<BoundField, FieldDefinitionHandle> fields = new();
    private readonly Dictionary<BoundModule, (string? Namespace, string TypeName, bool IsPublic)> moduleTypes = new();
    private readonly string assemblyName;
    private readonly bool library;

    private KernIlEmitter(string assemblyName, bool library, Version? assemblyVersion, Guid mvid, PortableSymbols? symbols = null)
        : base(assemblyName, library, customDefaultModule: true, assemblyVersion, mvid)

    {
        this.assemblyName = assemblyName;
        this.library = library;
        this.symbols = symbols;
    }

    private readonly PortableSymbols? symbols;

    public static BlobBuilder Emit(BoundProgram program, string assemblyName, Version? assemblyVersion = null) =>
        EmitCore(program, assemblyName, assemblyVersion, null).Image;

    public static KernEmission EmitWithSymbols(BoundProgram program, string assemblyName,
        IReadOnlyList<KernDebugDocument> documents, Version? assemblyVersion = null) =>
        EmitCore(program, assemblyName, assemblyVersion, new PortableSymbols(documents));

    private static KernEmission EmitCore(BoundProgram program, string assemblyName, Version? assemblyVersion, PortableSymbols? symbols)
    {
        // Derive the module identity from the PE without debug links, independently of source paths.
        var library = program.EntryPoint is null;
        var canonical = new KernIlEmitter(assemblyName, library, assemblyVersion, Guid.Empty).EmitProgram(program);
        var mvid = DeterministicContentId(canonical.GetBlobs()).Guid;
        var image = new KernIlEmitter(assemblyName, library, assemblyVersion, mvid, symbols).EmitProgram(program);
        return new KernEmission(image, symbols?.Image);
    }

    private BlobBuilder EmitProgram(BoundProgram program)
    {
        var modules = program.Modules.Count > 0
            ? program.Modules
            : [new BoundModule(null, program.Functions, program.Aggregates, program.Enums, program.Interfaces)];

        PlanClosures(modules);

        bool ShouldEmitModuleFunction(BoundRoutine function) =>
            !lambdaEnvironments.ContainsKey(function) && !function.IsComptime && !function.IsValueGenericTemplate;

        // Reserve TypeDef and MethodDef rows in exact emission order, including forward references.
        var nextType = 0;
        var nextMethod = 1;
        foreach (var module in modules)
        {
            var typeName = module.Name is null
                ? (library ? assemblyName : "<KernProgram>")
                : (module.Aggregates.Any(t => t.Name == "Module") ||
                   module.Enums.Any(t => t.Name == "Module") ||
                   module.Interfaces.Any(t => t.Name == "Module") ? "__Module" : "Module");
            var ns = module.Name is null ? (library ? "Kern" : null) : module.Name;
            var isPublic = module.Functions.Any(function => function.Visibility == MemberVisibility.Public && ShouldEmitModuleFunction(function));
            moduleTypes.Add(module, (ns, typeName, isPublic));
            nextType++;
            foreach (var function in module.Functions.Where(ShouldEmitModuleFunction))
                methods.Add(function, MetadataTokens.MethodDefinitionHandle(nextMethod++));
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Aggregates)
            {
                if (type.IsValueGenericTemplate)
                    continue;
                types.Add(type, GetNextTypeDefinition(nextType++));
                var ctors = type.Constructors.Count > 0 ? type.Constructors : [type.Constructor];
                foreach (var ctor in ctors)
                    methods.Add(ctor, MetadataTokens.MethodDefinitionHandle(nextMethod++));
                foreach (var method in AggregateMethods(type))
                    methods.Add(method, MetadataTokens.MethodDefinitionHandle(nextMethod++));
            }
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Enums)
                enumTypes.Add(type, GetNextTypeDefinition(nextType++));
        }

        var firstInterfaceMethod = nextMethod;
        foreach (var inlineArr in program.InlineArrays)
        {
            inlineArrayTypes[(inlineArr.ElementType, inlineArr.Length)] = GetNextTypeDefinition(nextType++);
        }

        foreach (var module in modules)
        {
            foreach (var contract in module.Interfaces)
            {
                interfaceTypes.Add(contract, GetNextTypeDefinition(nextType++));
                var ifaceMethods = contract.AllMethods.Count > 0 ? contract.AllMethods : contract.Methods.Values.ToArray();
                foreach (var method in ifaceMethods)
                    methods.Add(method, MetadataTokens.MethodDefinitionHandle(nextMethod++));
            }
        }

        ReserveClosureTypes(ref nextType, ref nextMethod);

        // Emit TypeDefs: module static classes first (matching reserved row order).
        var methodCursor = 1;
        var firstField = 1;
        foreach (var module in modules)
        {
            var (ns, typeName, isPublic) = moduleTypes[module];
            var moduleHandle = DefineStaticClass(ns, typeName, isPublic, MetadataTokens.MethodDefinitionHandle(methodCursor),
                MetadataTokens.FieldDefinitionHandle(firstField));
            if (module.Functions.Any(f => f.IsExtension))
                RecordExtensionAttribute(moduleHandle);
            methodCursor += module.Functions.Count(ShouldEmitModuleFunction);
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Aggregates)
            {
                if (type.IsValueGenericTemplate)
                    continue;
                EntityHandle baseHandle = type.BaseType is { IsGenericInstance: true } bt
                    ? GetTypeToken(bt)
                    : type.BaseClass is { } parent
                        ? types[parent]
                        : type.ClrBaseClass is { } clrParent ? GetClrBaseHandle(clrParent, type.BaseType) : default;
                var firstCtor = type.Constructors.Count > 0 ? type.Constructors[0] : type.Constructor;
                var typeHandle = DefineAggregate(type.ClrName, methods[firstCtor], MetadataTokens.FieldDefinitionHandle(firstField),
                    baseHandle, type.IsStruct, type.Visibility == MemberVisibility.Public, type.Namespace, type.Modifiers);
                if (type.IsRefStruct)
                    RecordIsByRefLike(typeHandle);
                if (type.Modifiers.HasFlag(DeclarationModifiers.Readonly))
                    RecordIsReadOnly(typeHandle);
                EmitGenericParameters(typeHandle, type.TypeParameters);
                firstField += type.Fields.Count + type.Properties.Count(HasBackingField);
            }
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Aggregates)
            {
                if (type.IsValueGenericTemplate)
                    continue;
                foreach (var field in type.Fields)
                {
                    var access = field.Visibility switch
                    {
                        MemberVisibility.Public => FieldAttributes.Public,
                        MemberVisibility.Protected => FieldAttributes.Family,
                        MemberVisibility.Internal => FieldAttributes.Assembly,
                        _ => FieldAttributes.Private,
                    };
                    if (field.IsStatic)
                        access |= FieldAttributes.Static;
                    if (field.IsInitOnly)
                        access |= FieldAttributes.InitOnly;
                    var handle = DefineField(field.Name, ToSlot(field.Type), access);
                    fields.Add(field, handle);
                    EmitNullableMetadata(handle, field.Type);
                    if (field.Type.IsConst || field.IsInitOnly)
                        RecordConstAttribute(handle);
                }
                foreach (var property in type.Properties.Where(HasBackingField))
                {
                    var attributes = FieldAttributes.Private | (property.IsStatic ? FieldAttributes.Static : 0);
                    var backing = DefineField($"<{property.Name}>k__BackingField", ToSlot(property.Type), attributes);
                    backingFields.Add(property, backing);
                }
            }
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Enums)
            {
                DefineEnum(type.Name, enumTypes[type], MetadataTokens.MethodDefinitionHandle(firstInterfaceMethod),
                    MetadataTokens.FieldDefinitionHandle(firstField), type.Members, type.Underlying, type.Visibility == MemberVisibility.Public, type.Namespace);
                firstField += 1 + type.Members.Count;
            }
        }

        var interfaceMethodRow = firstInterfaceMethod;
        foreach (var inlineArr in program.InlineArrays)
        {
            var inlineHandle = DefineAggregate(inlineArr.Name, MetadataTokens.MethodDefinitionHandle(firstInterfaceMethod),
                MetadataTokens.FieldDefinitionHandle(firstField), default, isStruct: true, isPublic: false,
                @namespace: null, DeclarationModifiers.None);
            inlineArrayTypes[(inlineArr.ElementType, inlineArr.Length)] = inlineHandle;
            RecordInlineArrayAttribute(inlineHandle, inlineArr.Length);
            inlineArrayFields[(inlineArr.ElementType, inlineArr.Length)] =
                DefineField("_element0", ToSlot(inlineArr.ElementType), FieldAttributes.Assembly);
            firstField += 1;
        }

        foreach (var module in modules)
        {
            foreach (var contract in module.Interfaces)
            {
                var ifaceMethods = contract.AllMethods.Count > 0 ? contract.AllMethods : contract.Methods.Values.ToArray();
                var ifaceHandle = DefineInterface(contract.ClrName, MetadataTokens.MethodDefinitionHandle(interfaceMethodRow),
                    MetadataTokens.FieldDefinitionHandle(firstField), contract.Visibility == MemberVisibility.Public, contract.Namespace);
                EmitGenericParameters(ifaceHandle, contract.TypeParameters);
                interfaceMethodRow += ifaceMethods.Count;
            }
        }

        DefineClosureTypes(firstField);

        foreach (var module in modules)
        {
            foreach (var type in module.Aggregates)
            {
                if (type.IsValueGenericTemplate)
                    continue;
                var impls = new List<EntityHandle>();
                if (type.InterfaceTypes.Count > 0)
                {
                    foreach (var contractType in type.InterfaceTypes)
                        impls.Add(GetTypeToken(contractType));
                }
                else
                {
                    foreach (var contract in type.Interfaces)
                        impls.Add(interfaceTypes[contract]);
                }
                if (type.ClrInterfaceTypes.Count > 0)
                {
                    foreach (var clrContractType in type.ClrInterfaceTypes)
                        impls.Add(GetTypeToken(clrContractType));
                }
                else
                {
                    foreach (var clrContract in type.ClrInterfaces)
                        impls.Add(ReferenceType(clrContract));
                }

                foreach (var handle in impls.OrderBy(CodedIndex.TypeDefOrRefOrSpec))
                    ImplementInterface(types[type], handle);
            }
        }

        foreach (var module in modules)
        {
            foreach (var function in module.Functions.Where(ShouldEmitModuleFunction))
                EmitRoutine(function);
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Aggregates)
            {
                if (type.IsValueGenericTemplate)
                    continue;
                var ctors = type.Constructors.Count > 0 ? type.Constructors : [type.Constructor];
                foreach (var ctor in ctors)
                    EmitRoutine(ctor);
                foreach (var method in AggregateMethods(type))
                    EmitRoutine(method);
            }
        }

        foreach (var module in modules)
        {
            foreach (var contract in module.Interfaces)
            {
                var ifaceMethods = contract.AllMethods.Count > 0 ? contract.AllMethods : contract.Methods.Values.ToArray();
                foreach (var method in ifaceMethods)
                {
                    var (handle, retParam, paramHandles) = DefineInterfaceMethod(method.Name, GetParameters(method),
                        method.Result.IsVoid ? null : ToSlot(method.Result), method.TypeParameters.Count);
                    EmitGenericParameters(handle, method.TypeParameters);
                    EmitRoutineNullableMetadata(method, retParam, paramHandles);
                    RecordParameterHandles(method, retParam, paramHandles);
                    if (method.IsConst)
                        RecordConstAttribute(handle);
                }
            }
        }

        EmitClosureRoutines();
        EmitDeclarationMetadata(program, modules);
        if (ComptimeMetadata.Serialize(program) is { } comptimeBlob)
            AddEmbeddedResource(ComptimeMetadata.ResourceName, comptimeBlob);

        return BuildAssembly(program.EntryPoint is { } entryPoint ? methods[entryPoint] : default, assemblyName, symbols);
    }

    private EntityHandle GetClrBaseHandle(Type clrParent, KernType? baseType) =>
        baseType is { IsGenericInstance: true } bt ? GetTypeToken(bt) : ReferenceType(clrParent);

    private void EmitGenericParameters(EntityHandle owner, IReadOnlyList<BoundTypeParameter> typeParameters)
    {
        foreach (var tp in typeParameters)
        {
            var attrs = tp.Variance switch
            {
                Variance.Out => GenericParameterAttributes.Covariant,
                Variance.In => GenericParameterAttributes.Contravariant,
                _ => GenericParameterAttributes.None,
            };
            if (tp.RequireClass)
                attrs |= GenericParameterAttributes.ReferenceTypeConstraint;
            if (tp.RequireStruct)
                attrs |= GenericParameterAttributes.NotNullableValueTypeConstraint | GenericParameterAttributes.DefaultConstructorConstraint;
            if (tp.RequireNew)
                attrs |= GenericParameterAttributes.DefaultConstructorConstraint;

            var constraints = new SlotType[tp.Constraints.Count];
            for (var i = 0; i < tp.Constraints.Count; i++)
                constraints[i] = ToSlot(tp.Constraints[i]);
            RecordGenericParameter(owner, tp.Position, tp.Name, attrs, constraints);
        }
    }

    private void EmitNullableMetadata(EntityHandle target, KernType type)
    {
        if (type.IsVoid || type.IsByRef || type.TypeParameter is not null || (type.IsValueType && type.ArrayDepth == 0))
            return;

        if (type.ArrayDepth == 0)
        {
            if (type.GenericArguments.Count == 0)
                RecordNullableAttribute(target, [type.IsNullable ? (byte)2 : (byte)1]);
            else
            {
                var list = new List<byte> { type.IsNullable ? (byte)2 : (byte)1 };
                CollectGenericNullabilityFlags(type, list);
                RecordNullableAttribute(target, list.ToArray());
            }
            return;
        }

        var flags = new byte[type.ArrayDepth + 1];
        flags[0] = type.IsNullable ? (byte)2 : (byte)1;
        var layers = type.GetArrayLayers();
        for (var i = 1; i < type.ArrayDepth; i++)
            flags[i] = layers[type.ArrayDepth - i - 1].IsNullable ? (byte)2 : (byte)1;
        var leaf = type.LeafType;
        flags[type.ArrayDepth] = leaf.IsValueType ? (byte)0 : (leaf.IsNullable ? (byte)2 : (byte)1);
        var nested = flags.ToList();
        CollectGenericNullabilityFlags(leaf, nested);
        RecordNullableAttribute(target, nested.ToArray());
    }

    private static void CollectGenericNullabilityFlags(KernType type, List<byte> flags)
    {
        foreach (var arg in type.GenericArguments)
        {
            if (arg.IsValueType && arg.ArrayDepth == 0)
                flags.Add(0);
            else
                flags.Add(arg.IsNullable ? (byte)2 : (byte)1);
            if (arg.GenericArguments.Count > 0)
                CollectGenericNullabilityFlags(arg, flags);
        }
    }

    private void EmitRoutineNullableMetadata(BoundRoutine routine, ParameterHandle retParam, ParameterHandle[] paramHandles)
    {
        if (!routine.Result.IsVoid)
        {
            EmitNullableMetadata(retParam, routine.Result);
            if (routine.Result.IsConst)
                RecordConstAttribute(retParam);
        }
        for (var i = 0; i < routine.Parameters.Count; i++)
        {
            EmitNullableMetadata(paramHandles[i], routine.Parameters[i].Type);
            if (routine.Parameters[i].Type.IsConst)
                RecordConstAttribute(paramHandles[i]);
            if (routine.Parameters[i].ParameterModifier == ParameterModifier.In)
                RecordIsReadOnly(paramHandles[i]);
        }
    }

    private void EmitRoutine(BoundRoutine routine)
    {
        activeRoutine = routine;
        symbols?.BeginRoutine(routine);
        genericClosureContext = lambdaEnvironments.GetValueOrDefault(routine);
        if (routine.PInvoke is { } import)
        {
            EmitNativeRoutine(routine, import);
            return;
        }
        var il = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
        var locals = new List<SlotType>(routine.Locals.Count);
        foreach (var variable in routine.Locals)
            locals.Add(ToSlot(variable.Type));

        if (routine.IsAutoAccessor)
        {
            EmitAutoAccessor(routine, il);
            return;
        }

        var parameters = GetParameters(routine);

        var result = routine.Result.IsVoid ? (SlotType?)null : ToSlot(routine.Result);
        var context = new StatementContext(locals, result);
        statementSite = (context, null, 0);
        var maxStack = InitClosureLocals(il, routine, locals);
        if (routine.IsConstructor)
        {
            if (routine.Owner is { IsStruct: true } valueType)
            {
                il.LoadArgument(0);
                il.OpCode(ILOpCode.Initobj);
                if (valueType.TypeParameters.Count > 0)
                {
                    var tpSlots = new SlotType[valueType.TypeParameters.Count];
                    for (var i = 0; i < tpSlots.Length; i++)
                        tpSlots[i] = new SlotType(default, default, valueType.TypeParameters[i].RequireStruct, TypeParameterIndex: i);
                    il.Token(ReferenceTypeSpecification(new SlotType(default, types[valueType], IsValueType: true, GenericArguments: tpSlots)));
                }
                else
                {
                    il.Token(types[valueType]);
                }
                maxStack = Math.Max(maxStack, 1);
            }
            else
            {
                if (routine.BaseArguments.Any(HasProtectedExpression))
                {
                    var slots = new List<int>();
                    foreach (var argument in routine.BaseArguments)
                    {
                        maxStack = Math.Max(maxStack, EmitExpression(il, argument, locals));
                        var slot = AddTemporary(locals, argument.Type);
                        il.StoreLocal(slot);
                        slots.Add(slot);
                    }
                    il.LoadArgument(0);
                    foreach (var slot in slots)
                        il.LoadLocal(slot);
                    maxStack = Math.Max(maxStack, slots.Count + 1);
                }
                else
                {
                    il.LoadArgument(0);
                    maxStack = Math.Max(maxStack, EmitArguments(il, routine.BaseArguments, locals, 1));
                }
                var parent = routine.Owner!.BaseClass;
                var targetBaseCtor = routine.BaseConstructor ?? parent?.Constructor;
                EntityHandle baseCtor = targetBaseCtor is not null
                    ? GetBaseConstructorHandle(routine.Owner.BaseType, targetBaseCtor)
                    : routine.BaseClrConstructor is { } clrCtor
                        ? ReferenceConstructor(clrCtor, routine.Owner.BaseType is { IsGenericInstance: true } bt ? ToSlot(bt) : null)
                        : default;
                CallBaseConstructor(il, baseCtor);
            }
        }

        maxStack = Math.Max(maxStack, EmitStatements(il, routine.Body, context, null, 0));
        if (context.ReturnLabel is { } returnLabel)
        {
            il.MarkLabel(returnLabel);
            if (context.ReturnSlot is { } slot)
                il.LoadLocal(slot);
            il.OpCode(ILOpCode.Ret);
        }
        else if (FallsThrough(routine.Body))
        {
            il.OpCode(ILOpCode.Ret);
        }

        var attributes = routine.Visibility switch
        {
            MemberVisibility.Protected => MethodAttributes.Family,
            MemberVisibility.Private => MethodAttributes.Private,
            MemberVisibility.Internal => MethodAttributes.Assembly,
            _ => MethodAttributes.Public,
        };
        if (routine.IsConstructor || routine.IsTypeInitializer)
            attributes |= MethodAttributes.SpecialName | MethodAttributes.RTSpecialName;
        if (routine.IsOperator || accessorProperties.ContainsKey(routine))
            attributes |= MethodAttributes.SpecialName;
        if (routine.ExplicitInterface is not null)
            attributes |= MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot;
        if (routine.Modifiers.HasFlag(DeclarationModifiers.Sealed))
            attributes |= MethodAttributes.Final;
        var isLambdaInstance = genericClosureContext is LambdaEnvironment;
        attributes |= routine.IsStatic && !isLambdaInstance ? MethodAttributes.Static : MethodAttributes.HideBySig;
        if (isLambdaInstance)
            attributes = (attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Assembly;
        var generics = isLambdaInstance ? [] : routine.TypeParameters;
        attributes |= routine.Dispatch switch
        {
            MethodDispatch.Virtual => MethodAttributes.Virtual | MethodAttributes.NewSlot,
            MethodDispatch.Override => MethodAttributes.Virtual,
            // An implicit interface implementation needs a CLR slot without becoming overridable in Kern.
            _ when routine.ImplementsInterfaceMethod || routine.ImplementsClrInterfaceMethod
                => MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Final,
            _ => 0,
        };

        var (methodHandle, retParam, paramHandles) = routine.IsAbstract
            ? DefineAbstractMethod(routine.Name, attributes, parameters, result, generics.Count)
            : DefineMethod(routine.Name, il, maxStack, locals, attributes, parameters, result, generics.Count);
        EmitGenericParameters(methodHandle, generics);
        EmitRoutineNullableMetadata(routine, retParam, paramHandles);
        RecordParameterHandles(routine, retParam, paramHandles);
        if (!routine.IsAbstract)
            symbols?.EndRoutine(methodHandle, GetLocalSignature(methodHandle));
        if (routine.IsConst)
        {
            RecordConstAttribute(methodHandle);
            if (routine.Owner is { IsStruct: true })
                RecordIsReadOnly(methodHandle);
        }
        if (routine.IsExtension)
            RecordExtensionAttribute(methodHandle);
        genericClosureContext = null;
    }

    private EntityHandle GetBaseConstructorHandle(KernType? baseType, BoundRoutine ctor)
    {
        if (baseType is { IsGenericInstance: true } bt && ctor.Owner is { TypeParameters.Count: > 0 })
        {
            var openParams = GetParameters(ctor);
            return ReferenceMemberOnTypeSpec(ToSlot(bt), ".ctor", isInstance: true, 0, openParams, null);
        }
        return methods[ctor];
    }

    private static bool TryGetMetadataDefault(BoundExpression expression, out object? value)
    {
        value = expression switch
        {
            BoundInteger number => (number.Type.Enum?.Underlying ?? number.Type.Primitive) switch
            {
                PrimitiveTypeCode.Boolean => number.Value != 0,
                PrimitiveTypeCode.Char => (char)number.Value,
                PrimitiveTypeCode.SByte => (sbyte)number.Value,
                PrimitiveTypeCode.Byte => (byte)number.Value,
                PrimitiveTypeCode.Int16 => (short)number.Value,
                PrimitiveTypeCode.UInt16 => (ushort)number.Value,
                PrimitiveTypeCode.Int32 => (int)number.Value,
                PrimitiveTypeCode.UInt32 => (uint)number.Value,
                PrimitiveTypeCode.UInt64 => (ulong)number.Value,
                _ => number.Value,
            },
            BoundReal real when real.Type.Primitive == PrimitiveTypeCode.Single => (float)real.Value,
            BoundReal real => real.Value,
            BoundString text => text.Value,
            _ => null,
        };
        return value is not null || expression is BoundNull;
    }

    private ParameterSlot[] GetParameters(BoundRoutine routine)
    {
        ParameterSlot[] parameters = routine.Parameters.Count == 0 ? [] : new ParameterSlot[routine.Parameters.Count];
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = routine.Parameters[i];
            var attributes = parameter.ParameterModifier switch
            {
                ParameterModifier.In => ParameterAttributes.In,
                ParameterModifier.Out => ParameterAttributes.Out,
                _ => ParameterAttributes.None,
            };
            object? defaultValue = null;
            if (parameter.DefaultValue is { } value)
            {
                attributes |= ParameterAttributes.Optional;
                if (TryGetMetadataDefault(value, out defaultValue))
                    attributes |= ParameterAttributes.HasDefault;
            }
            parameters[i] = new ParameterSlot(parameter.Name, ToSlot(parameter.Type), attributes, defaultValue,
                parameter.ParameterModifier == ParameterModifier.Params);
        }
        return parameters;
    }

    private readonly record struct LoopLabels(LabelHandle Check, LabelHandle Exit, int ProtectedDepth);

    private sealed class StatementContext(List<SlotType> locals, SlotType? result)
    {
        public List<SlotType> Locals { get; } = locals;
        public LabelHandle? ReturnLabel { get; set; }
        public SlotType? Result { get; } = result;
        public int? ReturnSlot { get; set; }
    }

    private static bool FallsThrough(IReadOnlyList<BoundStatement> statements) =>
        statements.Count == 0 || statements[^1].FallsThrough;

    private int EmitStatements(InstructionEncoder il, IReadOnlyList<BoundStatement> statements, StatementContext context,
        LoopLabels? loop, int protectedDepth)
    {
        var stack = 0;
        if (lexicalFrames.TryGetValue(statements, out var frame))
        {
            AllocateFrame(il, frame);
            stack = 1;
        }
        List<(LabelHandle TryStart, BoundBlock Cleanup)>? deferred = null;
        var startOffset = il.Offset;
        foreach (var statement in statements)
        {
            if (statement is BoundDefer registration)
            {
                symbols?.Mark(il.Offset, registration.Span);
            }
            if (statement is BoundDefer registrationMarker)
            {
                // A preceding branch may target this offset, but only fallthrough may enter the try region.
                il.OpCode(ILOpCode.Nop);
                var start = il.DefineLabel();
                il.MarkLabel(start);
                (deferred ??= []).Add((start, registrationMarker.Body));
                protectedDepth++;
            }
            else
            {
                stack = Math.Max(stack, EmitStatement(il, statement, context, loop, protectedDepth));
            }
        }

        if (deferred is null)
        {
            RecordLocalScope(statements, startOffset, il.Offset);
            return stack;
        }

        var fallsThrough = FallsThrough(statements);
        for (var i = deferred.Count - 1; i >= 0; i--)
        {
            var (tryStart, cleanup) = deferred[i];
            var handlerStart = il.DefineLabel();
            var end = il.DefineLabel();
            if (fallsThrough)
                il.Branch(ILOpCode.Leave, end);
            il.MarkLabel(handlerStart);
            stack = Math.Max(stack, EmitStatements(il, cleanup.Statements, context, null, protectedDepth));
            il.OpCode(ILOpCode.Endfinally);
            il.MarkLabel(end);
            il.ControlFlowBuilder!.AddFinallyRegion(tryStart, handlerStart, handlerStart, end);
            protectedDepth--;
        }
        RecordLocalScope(statements, startOffset, il.Offset);
        return stack;
    }

    private void RecordLocalScope(IReadOnlyList<BoundStatement> statements, int start, int end)
    {
        if (symbols is null || end <= start)
            return;
        var variables = statements.OfType<BoundDeclaration>().Select(declaration => declaration.Variable)
            .Where(variable => !variable.Name.StartsWith('<') && !capturedVariables.ContainsKey(variable)).ToArray();
        if (variables.Length > 0)
            symbols.Scope(start, end, variables);
    }

    private int EmitStatement(InstructionEncoder il, BoundStatement statement, StatementContext context, LoopLabels? loop, int protectedDepth)
    {
        if (statement is not BoundBlock &&
            statement is not BoundDeclaration { Variable.Name: ['<', ..] })
            symbols?.Mark(il.Offset, statement.Span);
        var saved = statementSite;
        statementSite = (context, loop, protectedDepth);
        try { return EmitStatementCore(il, statement, context, loop, protectedDepth); }
        finally { statementSite = saved; }
    }

    private int EmitStatementCore(InstructionEncoder il, BoundStatement statement, StatementContext context, LoopLabels? loop, int protectedDepth)
    {
        var locals = context.Locals;
        switch (statement)
        {
            case BoundDeclaration declaration:
                var initializerStack = EmitExpression(il, declaration.Value, locals);
                StoreBoundVariable(il, declaration.Variable, locals);
                return Math.Max(initializerStack, capturedVariables.ContainsKey(declaration.Variable) ? 2 : 0);
            case BoundAssignment { Target: BoundDeref deref } assignment:
            {
                var stack = EmitOperands(il, [new Operand(deref.Reference), new Operand(assignment.Value)], locals);
                EmitStoreIndirect(il, deref.Type);
                return stack;
            }
            case BoundAssignment { Target: BoundVariablePlace variable } assignment:
                if (variable.Variable.Type.IsByRef && assignment.Value.Type.IsByRef)
                {
                    var refAssignStack = EmitExpression(il, assignment.Value, locals);
                    il.StoreLocal(variable.Variable.Ordinal);
                    return refAssignStack;
                }
                if (variable.Variable.Type.IsByRef)
                {
                    var stack = EmitOperands(il, [new Operand(variable), new Operand(assignment.Value)], locals);
                    EmitStoreIndirect(il, variable.Variable.Type.WithoutByRef);
                    return stack;
                }
                var valueStack = EmitExpression(il, assignment.Value, locals);
                StoreBoundVariable(il, variable.Variable, locals);
                return Math.Max(valueStack, capturedVariables.ContainsKey(variable.Variable) ? 2 : 0);
            case BoundAssignment { Target: BoundStaticFieldPlace field } assignment:
                var staticStack = EmitExpression(il, assignment.Value, locals);
                il.OpCode(ILOpCode.Stsfld);
                il.Token(GetStaticFieldToken(field));
                return staticStack;
            case BoundAssignment { Target: BoundFieldPlace field } assignment:
                var receiverStack = EmitCallInputs(il, field.Receiver, [assignment.Value], locals, IsValueTypeReceiver(field.Receiver.Type));
                il.OpCode(ILOpCode.Stfld);
                il.Token(GetKernFieldToken(field.Receiver.Type, field.Field));
                return receiverStack;
            case BoundAssignment { Target: BoundClrFieldPlace clrField } assignment:
                if (clrField.Receiver is null)
                {
                    var staticValStack = EmitExpression(il, assignment.Value, locals);
                    il.OpCode(ILOpCode.Stsfld);
                    il.Token(ReferenceField(clrField.Field));
                    return staticValStack;
                }
                var clrReceiverSlot = clrField.Receiver.Type.IsGenericInstance ? ToSlot(clrField.Receiver.Type) : (SlotType?)null;
                var clrReceiverStack = EmitCallInputs(il, clrField.Receiver, [assignment.Value], locals, IsValueTypeReceiver(clrField.Receiver.Type));
                il.OpCode(ILOpCode.Stfld);
                il.Token(ReferenceField(clrField.Field, clrReceiverSlot));
                return clrReceiverStack;
            case BoundAssignment { Target: BoundIndex element } assignment:
                if (element.Receiver.Type.IsFixedArray)
                {
                    var addrStack = EmitFixedArrayElementAddress(il, element, locals);
                    var valStack = EmitExpression(il, assignment.Value, locals);
                    il.OpCode(ILOpCode.Stobj);
                    il.Token(GetTypeToken(element.Type));
                    return Math.Max(addrStack, 1 + valStack);
                }
                var indexStack = EmitOperands(il, [new Operand(element.Receiver), new Operand(element.Index, OperandKind.ArrayInteger),
                    new Operand(assignment.Value)], locals);
                il.OpCode(ILOpCode.Stelem);
                il.Token(GetTypeToken(element.Type));
                return indexStack;
            case BoundAssignment { Target: BoundMultiIndex element } assignment:
                return EmitRectangularIndex(il, element, locals, value: assignment.Value);
            case BoundThrow raised:
                if (raised.Exception is not { } exception)
                {
                    il.OpCode(ILOpCode.Rethrow);
                    return 0;
                }
                var exceptionStack = EmitExpression(il, exception, locals);
                il.OpCode(ILOpCode.Throw);
                return exceptionStack;
            case BoundExpressionStatement expression:
                var expressionStack = EmitExpression(il, expression.Expression, locals);
                if (!expression.Expression.Type.IsVoid)
                    il.OpCode(ILOpCode.Pop);
                return expressionStack;
            case BoundReturn exit:
                var returnStack = exit.Value is null ? 0 : EmitExpression(il, exit.Value, locals);
                if (protectedDepth == 0)
                {
                    il.OpCode(ILOpCode.Ret);
                }
                else
                {
                    if (context.Result is { } result)
                    {
                        if (context.ReturnSlot is null)
                        {
                            context.ReturnSlot = locals.Count;
                            locals.Add(result);
                        }
                        il.StoreLocal(context.ReturnSlot.Value);
                    }
                    il.Branch(ILOpCode.Leave, context.ReturnLabel ??= il.DefineLabel());
                }
                return returnStack;
            case BoundBlock block:
                return EmitStatements(il, block.Statements, context, loop, protectedDepth);
            case BoundIf branch:
                return EmitIf(il, branch, context, loop, protectedDepth);
            case BoundWhile cycle:
                return EmitWhile(il, cycle, context, protectedDepth);
            case BoundLoopJump jump:
                var target = loop!.Value;
                il.Branch(protectedDepth == target.ProtectedDepth ? ILOpCode.Br : ILOpCode.Leave,
                    jump.IsBreak ? target.Exit : target.Check);
                return 0;
            default:
                throw new InvalidOperationException("Unknown bound statement.");
        }
    }

    private void EmitStoreIndirect(InstructionEncoder il, KernType elementType)
    {
        if (elementType.TypeParameter is not null || elementType.IsValueType && elementType.Primitive == default)
        {
            il.OpCode(ILOpCode.Stobj);
            il.Token(GetTypeToken(elementType));
            return;
        }
        if (elementType.IsReferenceType || elementType.ArrayDepth > 0)
        {
            il.OpCode(ILOpCode.Stind_ref);
            return;
        }
        if (elementType.IsNullableValueType)
        {
            il.OpCode(ILOpCode.Stobj);
            il.Token(GetTypeToken(elementType));
            return;
        }
        il.OpCode(elementType.Primitive switch
        {
            PrimitiveTypeCode.Boolean or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte => ILOpCode.Stind_i1,
            PrimitiveTypeCode.Char or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 => ILOpCode.Stind_i2,
            PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 => ILOpCode.Stind_i4,
            PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => ILOpCode.Stind_i8,
            PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => ILOpCode.Stind_i,
            PrimitiveTypeCode.Single => ILOpCode.Stind_r4,
            PrimitiveTypeCode.Double => ILOpCode.Stind_r8,
            _ => ILOpCode.Stind_ref,
        });
    }

    private void EmitLoadIndirect(InstructionEncoder il, KernType elementType)
    {
        if (elementType.TypeParameter is not null || (elementType.IsValueType && elementType.Primitive == default) || elementType.IsNullableValueType)
        {
            il.OpCode(ILOpCode.Ldobj);
            il.Token(GetTypeToken(elementType));
            return;
        }
        if (elementType.IsReferenceType || elementType.ArrayDepth > 0)
        {
            il.OpCode(ILOpCode.Ldind_ref);
            return;
        }
        il.OpCode(elementType.Primitive switch
        {
            PrimitiveTypeCode.Boolean => ILOpCode.Ldind_u1,
            PrimitiveTypeCode.SByte => ILOpCode.Ldind_i1,
            PrimitiveTypeCode.Byte => ILOpCode.Ldind_u1,
            PrimitiveTypeCode.Char => ILOpCode.Ldind_u2,
            PrimitiveTypeCode.Int16 => ILOpCode.Ldind_i2,
            PrimitiveTypeCode.UInt16 => ILOpCode.Ldind_u2,
            PrimitiveTypeCode.Int32 => ILOpCode.Ldind_i4,
            PrimitiveTypeCode.UInt32 => ILOpCode.Ldind_u4,
            PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => ILOpCode.Ldind_i8,
            PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => ILOpCode.Ldind_i,
            PrimitiveTypeCode.Single => ILOpCode.Ldind_r4,
            PrimitiveTypeCode.Double => ILOpCode.Ldind_r8,
            _ => ILOpCode.Ldind_ref,
        });
    }

    private int EmitIf(InstructionEncoder il, BoundIf branch, StatementContext context, LoopLabels? loop, int protectedDepth)
    {
        var alternate = il.DefineLabel();
        var stack = EmitExpression(il, branch.Condition, context.Locals);
        il.Branch(ILOpCode.Brfalse, alternate);
        stack = Math.Max(stack, EmitStatements(il, branch.Body.Statements, context, loop, protectedDepth));
        var skipAlternative = branch.Alternative is not null && branch.Body.FallsThrough;
        var end = skipAlternative ? il.DefineLabel() : default;
        if (skipAlternative)
            il.Branch(ILOpCode.Br, end);
        il.MarkLabel(alternate);
        if (branch.Alternative is { } alternative)
            stack = Math.Max(stack, EmitStatement(il, alternative, context, loop, protectedDepth));
        if (skipAlternative)
            il.MarkLabel(end);
        return stack;
    }

    private int EmitWhile(InstructionEncoder il, BoundWhile cycle, StatementContext context, int protectedDepth)
    {
        var loop = new LoopLabels(il.DefineLabel(), il.DefineLabel(), protectedDepth);
        il.MarkLabel(loop.Check);
        var stack = 0;
        if (!cycle.IsUnconditional)
        {
            stack = EmitExpression(il, cycle.Condition, context.Locals);
            il.Branch(ILOpCode.Brfalse, loop.Exit);
        }
        stack = Math.Max(stack, EmitStatements(il, cycle.Body.Statements, context, loop, protectedDepth));
        if (cycle.Body.FallsThrough)
            il.Branch(ILOpCode.Br, loop.Check);
        il.MarkLabel(loop.Exit);
        return stack;
    }

    private int EmitExpression(InstructionEncoder il, BoundExpression expression, List<SlotType> locals)
    {
        switch (expression)
        {
            case BoundSequence sequence:
            {
                var stack = 0;
                foreach (var declaration in sequence.Locals)
                {
                    stack = Math.Max(stack, EmitExpression(il, declaration.Value, locals));
                    il.StoreLocal(declaration.Variable.Ordinal);
                }
                return Math.Max(stack, EmitExpression(il, sequence.Value, locals));
            }
            case BoundTypeTest test:
                return EmitTypeTest(il, test, locals);
            case BoundMatch match:
                return EmitMatch(il, match, locals);
            case BoundTry attempt:
                return EmitTry(il, attempt, locals);
            case BoundMultiIndex index:
                return EmitRectangularIndex(il, index, locals);
            case BoundNewRectangularArray rectangular:
                return EmitRectangularCreation(il, rectangular, locals);
            case BoundRef refExpr:
                return EmitAddress(il, refExpr.Place, locals);
            case BoundDeref deref:
            {
                var stack = EmitExpression(il, deref.Reference, locals);
                EmitLoadIndirect(il, deref.Type);
                return stack;
            }
            case BoundVariablePlace variable:
                LoadVariable(il, variable.Variable);
                return 1;
            case BoundStaticFieldPlace field:
                il.OpCode(ILOpCode.Ldsfld);
                il.Token(GetStaticFieldToken(field));
                return 1;
            case BoundFieldPlace field:
                return EmitField(il, field, locals);
            case BoundClrFieldPlace clrField:
                return EmitClrField(il, clrField, locals);
            case BoundArrayLiteral literal:
            {
                var stack = 1;
                il.LoadConstantI4(literal.Elements.Count);
                il.OpCode(ILOpCode.Newarr);
                il.Token(GetTypeToken(literal.Type.ElementType));
                var arraySlot = AddTemporary(locals, literal.Type);
                il.StoreLocal(arraySlot);
                for (var i = 0; i < literal.Elements.Count; i++)
                {
                    var value = literal.Elements[i];
                    stack = Math.Max(stack, EmitExpression(il, value, locals));
                    var elementSlot = AddTemporary(locals, value.Type);
                    il.StoreLocal(elementSlot);
                    il.LoadLocal(arraySlot);
                    il.LoadConstantI4(i);
                    il.LoadLocal(elementSlot);
                    il.OpCode(ILOpCode.Stelem);
                    il.Token(GetTypeToken(literal.Type.ElementType));
                    stack = Math.Max(stack, 3);
                }
                il.LoadLocal(arraySlot);
                return stack;
            }
            case BoundNewArray array:
                var lengthStack = EmitArrayInteger(il, array.Length, locals);
                il.OpCode(ILOpCode.Newarr);
                il.Token(GetTypeToken(array.Type.ElementType));
                return lengthStack;
            case BoundIndex element:
                return EmitIndex(il, element, locals, ILOpCode.Ldelem);
            case BoundArrayLength length:
                var arrayStack = EmitExpression(il, length.Receiver, locals);
                il.OpCode(ILOpCode.Ldlen);
                il.OpCode(ILOpCode.Conv_i8);
                return arrayStack;
            case BoundSelf self:
                il.LoadArgument(0);
                if (self.Type.Aggregate is { IsStruct: true } valueType)
                {
                    il.OpCode(ILOpCode.Ldobj);
                    il.Token(GetTypeToken(self.Type));
                }
                return 1;
            case BoundNull nullExpr:
                if (nullExpr.Type.IsNullableValueType)
                {
                    var slot = locals.Count;
                    locals.Add(ToSlot(nullExpr.Type));
                    il.LoadLocalAddress(slot);
                    il.OpCode(ILOpCode.Initobj);
                    il.Token(GetTypeToken(nullExpr.Type));
                    il.LoadLocal(slot);
                }
                else
                {
                    il.OpCode(ILOpCode.Ldnull);
                }
                return 1;
            case BoundInteger integer:
                if ((integer.Type.Enum?.Underlying ?? integer.Type.Primitive) is PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64)
                    il.LoadConstantI8(integer.Value);
                else
                    il.LoadConstantI4(unchecked((int)integer.Value));
                return 1;
            case BoundDecimal literal:
            {
                var bits = decimal.GetBits(literal.Value);
                il.LoadConstantI4(bits[0]);
                il.LoadConstantI4(bits[1]);
                il.LoadConstantI4(bits[2]);
                il.LoadConstantI4(bits[3] < 0 ? 1 : 0);
                il.LoadConstantI4((bits[3] >> 16) & 0xFF);
                var ctor = typeof(decimal).GetConstructor([typeof(int), typeof(int), typeof(int), typeof(bool), typeof(byte)])!;
                il.OpCode(ILOpCode.Newobj);
                il.Token(ReferenceConstructor(ctor));
                return 5;
            }
            case BoundBitwiseNot inverted:
            {
                var stack = EmitExpression(il, inverted.Operand, locals);
                il.OpCode(ILOpCode.Not);
                EmitSubWordTruncate(il, inverted.Type.Primitive);
                return stack;
            }
            case BoundReal real:
                if (real.Type.Primitive == PrimitiveTypeCode.Single)
                    il.LoadConstantR4((float)real.Value);
                else
                    il.LoadConstantR8(real.Value);
                return 1;
            case BoundString text:
                LoadString(il, text.Value);
                return 1;
            case BoundNegation negation:
                return EmitNegation(il, negation, locals);
            case BoundLogicalNot logicalNot:
                var booleanStack = EmitExpression(il, logicalNot.Operand, locals);
                EmitLogicalNot(il);
                return Math.Max(booleanStack, 2);
            case BoundBinary binary:
                return EmitBinary(il, binary, locals);
            case BoundStructLiteral literal:
            {
                var slot = locals.Count;
                locals.Add(ToSlot(literal.Type));
                il.LoadLocalAddress(slot);
                il.OpCode(ILOpCode.Initobj);
                il.Token(GetTypeToken(literal.Type));
                var maxStack = 1;
                foreach (var init in literal.Fields)
                {
                    il.LoadLocalAddress(slot);
                    var valueStack = EmitExpression(il, init.Value, locals);
                    il.OpCode(ILOpCode.Stfld);
                    if (literal.Type.IsGenericInstance)
                        il.Token(ReferenceFieldOnTypeSpec(ToSlot(literal.Type), init.Field.Name, ToSlot(init.Field.Type)));
                    else
                        il.Token(fields[init.Field]);
                    maxStack = Math.Max(maxStack, 1 + valueStack);
                }
                il.LoadLocal(slot);
                return maxStack;
            }
            case BoundNew creation:
            {
                var ctor = creation.Constructor ?? creation.Aggregate.Constructor;
                var creationStack = EmitArguments(il, creation.Arguments, locals, 0);
                il.OpCode(ILOpCode.Newobj);
                if (creation.ConstructedType is { IsGenericInstance: true } gt)
                    il.Token(ReferenceMemberOnTypeSpec(ToSlot(gt), ".ctor", true, 0, GetParameters(ctor), null));
                else
                    il.Token(methods[ctor]);
                return Math.Max(1, creationStack);
            }
            case BoundNewClr clrCreation:
                if (clrCreation.Constructor is null)
                {
                    var slot = locals.Count;
                    locals.Add(ToSlot(clrCreation.Type));
                    il.LoadLocalAddress(slot);
                    il.OpCode(ILOpCode.Initobj);
                    il.Token(GetTypeToken(clrCreation.Type));
                    il.LoadLocal(slot);
                    return 1;
                }
                var clrSlot = clrCreation.Type.IsGenericInstance ? ToSlot(clrCreation.Type) : (SlotType?)null;
                var clrCreationStack = EmitArguments(il, clrCreation.Arguments, locals, 0);
                il.OpCode(ILOpCode.Newobj);
                il.Token(ReferenceConstructor(clrCreation.Constructor, clrSlot));
                return Math.Max(1, clrCreationStack);
            case BoundCall call:
                return EmitKernCall(il, call, locals);
            case BoundLambda lambda:
                return EmitCapturingLambda(il, lambda);
            case BoundDelegateCreate delCreate:
                return EmitDelegateCreate(il, delCreate, locals);
            case BoundDelegateInvoke delInvoke:
                return EmitDelegateInvoke(il, delInvoke, locals);
            case BoundBox boxed:
                var boxStack = EmitExpression(il, boxed.Value, locals);
                il.OpCode(ILOpCode.Box);
                il.Token(GetTypeToken(boxed.Value.Type));
                return boxStack;
            case BoundConversion conversion:
                return EmitConversion(il, conversion, locals);
            case BoundClrCall clrCall:
                return EmitClrCall(il, clrCall, locals);
            default:
                throw new InvalidOperationException("Unknown bound expression.");
        }
    }

    private int EmitAddress(InstructionEncoder il, BoundPlace place, List<SlotType> locals)
    {
        switch (place)
        {
            case BoundDeref deref:
                return EmitExpression(il, deref.Reference, locals);
            case BoundVariablePlace variable:
                if (variable.Variable.Type.IsByRef)
                {
                    LoadVariable(il, variable.Variable);
                    return 1;
                }
                LoadVariable(il, variable.Variable, address: true);
                return 1;
            case BoundStaticFieldPlace field:
                il.OpCode(ILOpCode.Ldsflda);
                il.Token(GetStaticFieldToken(field));
                return 1;
            case BoundFieldPlace field:
                return EmitField(il, field, locals, address: true);
            case BoundClrFieldPlace clrField:
                return EmitClrField(il, clrField, locals, address: true);
            case BoundIndex element:
                return EmitIndex(il, element, locals, ILOpCode.Ldelema);
            case BoundMultiIndex multi:
                return EmitRectangularIndex(il, multi, locals, address: true);
            default:
                throw new InvalidOperationException("Cannot take address of expression.");
        }
    }

    private EntityHandle GetStaticFieldToken(BoundStaticFieldPlace place) =>
        place.DeclaringType.IsGenericInstance
            ? ReferenceFieldOnTypeSpec(ToSlot(place.DeclaringType), place.Field.Name, ToSlot(place.Field.Type))
            : fields[place.Field];

    private int EmitKernCall(InstructionEncoder il, BoundCall call, List<SlotType> locals)
    {
        var structCall = call.Method.Owner is { IsStruct: true } && !call.Method.IsExtension;
        var effectiveReceiver = call.Receiver;
        var callStack = EmitCallInputs(il, effectiveReceiver, call.Arguments, locals, structCall);

        EntityHandle methodHandle;
        if (call.StaticOwnerType is { IsGenericInstance: true } staticType)
        {
            var openResult = call.Method.Result.IsVoid ? (SlotType?)null : ToSlot(call.Method.Result);
            methodHandle = ReferenceMemberOnTypeSpec(ToSlot(staticType), call.Method.Name, isInstance: false,
                call.Method.TypeParameters.Count, GetParameters(call.Method), openResult);
        }
        else if (effectiveReceiver is not null && !call.Method.IsExtension &&
            (effectiveReceiver.Type.IsGenericInstance || (effectiveReceiver.Type.Interface is { TypeParameters.Count: > 0 })))
        {
            var openParams = GetParameters(call.Method);
            var openResult = call.Method.Result.IsVoid ? (SlotType?)null : ToSlot(call.Method.Result);
            methodHandle = ReferenceMemberOnTypeSpec(ToSlot(effectiveReceiver.Type), call.Method.Name,
                isInstance: true, call.Method.TypeParameters.Count, openParams, openResult);
        }
        else
        {
            methodHandle = methods[call.Method];
        }

        if (call.TypeArguments is { Count: > 0 } typeArgs)
        {
            var slots = new SlotType[typeArgs.Count];
            for (var i = 0; i < typeArgs.Count; i++)
                slots[i] = ToSlot(typeArgs[i]);
            methodHandle = ReferenceMethodSpecification(methodHandle, slots);
        }

        if (effectiveReceiver is null || structCall || call.Method.IsExtension)
            il.Call(methodHandle);
        else
            CallVirtual(il, methodHandle);
        return Math.Max(callStack, call.Type.IsVoid ? 0 : 1);
    }

    private int EmitDelegateCreate(InstructionEncoder il, BoundDelegateCreate create, List<SlotType> locals)
    {
        var stack = 2;
        if (create.Receiver is { } receiver)
        {
            stack = EmitExpression(il, receiver, locals);
            if (receiver.Type.IsValueType)
            {
                il.OpCode(ILOpCode.Box);
                il.Token(GetTypeToken(receiver.Type));
            }
        }
        else
        {
            il.OpCode(ILOpCode.Ldnull);
        }

        EntityHandle targetMethod;
        var isVirtual = false;
        if (create.Routine is { } routine)
        {
            if (create.StaticOwnerType is { IsGenericInstance: true } staticOwner)
            {
                var openResult = routine.Result.IsVoid ? (SlotType?)null : ToSlot(routine.Result);
                targetMethod = ReferenceMemberOnTypeSpec(ToSlot(staticOwner), routine.Name, isInstance: false,
                    routine.TypeParameters.Count, GetParameters(routine), openResult);
            }
            else if (create.Receiver is not null && create.Receiver.Type.IsGenericInstance)
            {
                var openParams = GetParameters(routine);
                var openResult = routine.Result.IsVoid ? (SlotType?)null : ToSlot(routine.Result);
                targetMethod = ReferenceMemberOnTypeSpec(ToSlot(create.Receiver.Type), routine.Name,
                    isInstance: true, routine.TypeParameters.Count, openParams, openResult);
            }
            else
            {
                targetMethod = methods[routine];
            }
            isVirtual = create.Receiver is not null &&
                (routine.Dispatch is MethodDispatch.Virtual or MethodDispatch.Override || routine.Interface is not null);
        }
        else if (create.ClrMethod is { } clrMethod)
        {
            var recvSlot = create.Receiver is { Type.IsGenericInstance: true } r ? ToSlot(r.Type) : (SlotType?)null;
            targetMethod = ReferenceMethod(clrMethod, recvSlot);
            isVirtual = create.Receiver is not null && clrMethod.IsVirtual;
        }
        else
        {
            throw new InvalidOperationException("Delegate creation missing target method.");
        }

        if (create.TypeArguments is { Count: > 0 } typeArgs)
        {
            var slots = new SlotType[typeArgs.Count];
            for (var i = 0; i < typeArgs.Count; i++)
                slots[i] = ToSlot(typeArgs[i]);
            targetMethod = ReferenceMethodSpecification(targetMethod, slots);
        }

        if (isVirtual)
        {
            il.OpCode(ILOpCode.Dup);
            il.OpCode(ILOpCode.Ldvirtftn);
            il.Token(targetMethod);
        }
        else
        {
            il.OpCode(ILOpCode.Ldftn);
            il.Token(targetMethod);
        }

        var delSlot = ToSlot(create.DelegateType);
        var ctor = create.DelegateType.ClrType!.GetConstructors(BindingFlags.Public | BindingFlags.Instance).First();
        il.OpCode(ILOpCode.Newobj);
        il.Token(ReferenceConstructor(ctor, create.DelegateType.IsGenericInstance ? delSlot : null));
        return Math.Max(stack, 2);
    }

    private int EmitDelegateInvoke(InstructionEncoder il, BoundDelegateInvoke invoke, List<SlotType> locals)
    {
        var stack = EmitCallInputs(il, invoke.Target, invoke.Arguments, locals);
        var delType = invoke.Target.Type;
        var invokeMethod = delType.ClrType!.GetMethod("Invoke")!;
        var delSlot = delType.IsGenericInstance ? ToSlot(delType) : (SlotType?)null;
        CallVirtual(il, ReferenceMethod(invokeMethod, delSlot));
        return Math.Max(stack, invoke.ReturnType.IsVoid ? 0 : 1);
    }

    private int EmitNegation(InstructionEncoder il, BoundNegation negation, List<SlotType> locals)
    {
        var primitive = negation.Operand.Type.Primitive;
        if (primitive is PrimitiveTypeCode.Single or PrimitiveTypeCode.Double)
        {
            var floatStack = EmitExpression(il, negation.Operand, locals);
            il.OpCode(ILOpCode.Neg);
            if (primitive == PrimitiveTypeCode.Single)
                il.OpCode(ILOpCode.Conv_r4);
            return floatStack;
        }

        var slot = locals.Count;
        locals.Add(ToSlot(negation.Operand.Type));
        var stack = EmitExpression(il, negation.Operand, locals);
        il.StoreLocal(slot);
        if (primitive == PrimitiveTypeCode.Int64)
            il.LoadConstantI8(0);
        else
            il.LoadConstantI4(0);
        il.LoadLocal(slot);
        il.OpCode(ILOpCode.Sub_ovf);
        EmitSubWordCheck(il, primitive);
        return Math.Max(stack, 2);
    }

    private int EmitConversion(InstructionEncoder il, BoundConversion conversion, List<SlotType> locals)
    {
        var source = conversion.Operand.Type;
        var target = conversion.TargetType;
        switch (conversion.Kind)
        {
            case ConversionKind.Identity:
                return EmitExpression(il, conversion.Operand, locals);
            case ConversionKind.Box:
                var boxStack = EmitExpression(il, conversion.Operand, locals);
                il.OpCode(ILOpCode.Box);
                il.Token(GetTypeToken(source));
                return boxStack;
            case ConversionKind.Unbox:
                var unboxStack = EmitExpression(il, conversion.Operand, locals);
                il.OpCode(ILOpCode.Unbox_any);
                il.Token(GetTypeToken(target));
                return unboxStack;
            case ConversionKind.ReferenceCast:
                var castStack = EmitExpression(il, conversion.Operand, locals);
                il.OpCode(ILOpCode.Castclass);
                il.Token(GetTypeToken(target));
                return castStack;
            case ConversionKind.NullCheck:
                var checkStack = EmitExpression(il, conversion.Operand, locals);
                EmitNullCheck(il);
                return Math.Max(checkStack, 2);
            case ConversionKind.NullCheckAndCast:
                var ccStack = EmitExpression(il, conversion.Operand, locals);
                EmitNullCheck(il);
                if (target.IsValueType)
                {
                    il.OpCode(ILOpCode.Unbox_any);
                    il.Token(GetTypeToken(target));
                }
                else
                {
                    il.OpCode(ILOpCode.Castclass);
                    il.Token(GetTypeToken(target));
                }
                return Math.Max(ccStack, 2);
            case ConversionKind.NullableWrap:
                var wrapStack = EmitExpression(il, conversion.Operand, locals);
                il.OpCode(ILOpCode.Newobj);
                il.Token(ReferenceNullableConstructor(ToSlot(conversion.Operand.Type)));
                return Math.Max(1, wrapStack);
            case ConversionKind.NullableUnwrap:
                var unwrapStack = EmitStructReceiver(il, conversion.Operand, locals);
                il.Call(ReferenceNullableValue(ToSlot(target)));
                return Math.Max(1, unwrapStack);
            case ConversionKind.NumericChecked:
            case ConversionKind.EnumToInt:
            case ConversionKind.IntToEnum:
            {
                var stack = EmitExpression(il, conversion.Operand, locals);
                var srcPrim = GetIntegralOrFloatPrimitive(source);
                var dstPrim = GetIntegralOrFloatPrimitive(target);
                EmitNumericConversion(il, srcPrim, dstPrim);
                return stack;
            }
            case ConversionKind.NumericToFloat:
            {
                var stack = EmitExpression(il, conversion.Operand, locals);
                var srcUnsigned = source.IsUnsignedInteger || IsUnsignedClrEnum(source);
                if (srcUnsigned)
                    il.OpCode(ILOpCode.Conv_r_un);
                il.OpCode(target.Primitive == PrimitiveTypeCode.Single ? ILOpCode.Conv_r4 : ILOpCode.Conv_r8);
                return stack;
            }
            case ConversionKind.FloatToFloat:
            {
                var stack = EmitExpression(il, conversion.Operand, locals);
                il.OpCode(target.Primitive == PrimitiveTypeCode.Single ? ILOpCode.Conv_r4 : ILOpCode.Conv_r8);
                return stack;
            }
            default:
                throw new InvalidOperationException($"Unsupported conversion kind '{conversion.Kind}'.");
        }
    }

    private void EmitNullCheck(InstructionEncoder il)
    {
        var ok = il.DefineLabel();
        il.OpCode(ILOpCode.Dup);
        il.Branch(ILOpCode.Brtrue, ok);
        il.OpCode(ILOpCode.Pop);
        var nreCtor = typeof(NullReferenceException).GetConstructor(Type.EmptyTypes)!;
        il.OpCode(ILOpCode.Newobj);
        il.Token(ReferenceConstructor(nreCtor));
        il.OpCode(ILOpCode.Throw);
        il.MarkLabel(ok);
    }

    private static PrimitiveTypeCode GetIntegralOrFloatPrimitive(KernType type)
    {
        if (type.Primitive != default)
            return type.Primitive;
        if (type.Enum is { } declared)
            return declared.Underlying;
        if (type.ClrType is { IsEnum: true } enumType)
            return enumType.GetEnumUnderlyingType().FullName switch
            {
                "System.SByte" => PrimitiveTypeCode.SByte,
                "System.Byte" => PrimitiveTypeCode.Byte,
                "System.Int16" => PrimitiveTypeCode.Int16,
                "System.UInt16" => PrimitiveTypeCode.UInt16,
                "System.Int32" => PrimitiveTypeCode.Int32,
                "System.UInt32" => PrimitiveTypeCode.UInt32,
                "System.Int64" => PrimitiveTypeCode.Int64,
                "System.UInt64" => PrimitiveTypeCode.UInt64,
                _ => PrimitiveTypeCode.Int32,
            };
        return PrimitiveTypeCode.Int32;
    }

    private static bool IsUnsignedClrEnum(KernType type) =>
        type.ClrType is { IsEnum: true } enumType &&
        enumType.GetEnumUnderlyingType().FullName is "System.Byte" or "System.UInt16" or "System.UInt32" or "System.UInt64";

    private static void EmitNumericConversion(InstructionEncoder il, PrimitiveTypeCode source, PrimitiveTypeCode target)
    {
        var srcUnsigned = source is PrimitiveTypeCode.Byte or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.UInt64;
        if (source == target)
            return;
        il.OpCode((target, srcUnsigned) switch
        {
            (PrimitiveTypeCode.SByte, true) => ILOpCode.Conv_ovf_i1_un,
            (PrimitiveTypeCode.SByte, false) => ILOpCode.Conv_ovf_i1,
            (PrimitiveTypeCode.Byte, true) => ILOpCode.Conv_ovf_u1_un,
            (PrimitiveTypeCode.Byte, false) => ILOpCode.Conv_ovf_u1,
            (PrimitiveTypeCode.Int16, true) => ILOpCode.Conv_ovf_i2_un,
            (PrimitiveTypeCode.Int16, false) => ILOpCode.Conv_ovf_i2,
            (PrimitiveTypeCode.UInt16, true) => ILOpCode.Conv_ovf_u2_un,
            (PrimitiveTypeCode.UInt16, false) => ILOpCode.Conv_ovf_u2,
            (PrimitiveTypeCode.Int32, true) => ILOpCode.Conv_ovf_i4_un,
            (PrimitiveTypeCode.Int32, false) => ILOpCode.Conv_ovf_i4,
            (PrimitiveTypeCode.UInt32, true) => ILOpCode.Conv_ovf_u4_un,
            (PrimitiveTypeCode.UInt32, false) => ILOpCode.Conv_ovf_u4,
            (PrimitiveTypeCode.Int64, true) => ILOpCode.Conv_ovf_i8_un,
            (PrimitiveTypeCode.Int64, false) => ILOpCode.Conv_ovf_i8,
            (PrimitiveTypeCode.UInt64, true) => ILOpCode.Conv_ovf_u8_un,
            (PrimitiveTypeCode.UInt64, false) => ILOpCode.Conv_ovf_u8,
            _ => throw new InvalidOperationException($"Unsupported numeric conversion {source} -> {target}."),
        });
    }

    private static void EmitSubWordCheck(InstructionEncoder il, PrimitiveTypeCode primitive)
    {
        switch (primitive)
        {
            case PrimitiveTypeCode.SByte: il.OpCode(ILOpCode.Conv_ovf_i1); break;
            case PrimitiveTypeCode.Byte: il.OpCode(ILOpCode.Conv_ovf_u1_un); break;
            case PrimitiveTypeCode.Int16: il.OpCode(ILOpCode.Conv_ovf_i2); break;
            case PrimitiveTypeCode.UInt16: il.OpCode(ILOpCode.Conv_ovf_u2_un); break;
            case PrimitiveTypeCode.Single: il.OpCode(ILOpCode.Conv_r4); break;
        }
    }

    private int EmitBinary(InstructionEncoder il, BoundBinary binary, List<SlotType> locals)
    {
        var op = binary.Operator;
        if (op is BoundBinaryOperator.Equal or BoundBinaryOperator.NotEqual)
        {
            if (binary.Left.Type.IsNullableValueType && binary.Right is BoundNull)
                return EmitNullableNullCheck(il, binary.Left, op == BoundBinaryOperator.Equal, locals);
            if (binary.Right.Type.IsNullableValueType && binary.Left is BoundNull)
                return EmitNullableNullCheck(il, binary.Right, op == BoundBinaryOperator.Equal, locals);
            if (binary.Left.Type.IsNullableValueType && binary.Right.Type.IsNullableValueType)
                return EmitNullableEquality(il, binary.Left, binary.Right, op == BoundBinaryOperator.Equal, locals);
        }

        if (op is BoundBinaryOperator.LogicalAnd or BoundBinaryOperator.LogicalOr)
        {
            var leftStack = EmitExpression(il, binary.Left, locals);
            var end = il.DefineLabel();
            il.OpCode(ILOpCode.Dup);
            il.Branch(op == BoundBinaryOperator.LogicalAnd ? ILOpCode.Brfalse : ILOpCode.Brtrue, end);
            il.OpCode(ILOpCode.Pop);
            var shortCircuitStack = EmitExpression(il, binary.Right, locals);
            il.MarkLabel(end);
            return Math.Max(2, Math.Max(leftStack, shortCircuitStack));
        }

        var operandsStack = EmitOperands(il, [new Operand(binary.Left), new Operand(binary.Right)], locals);
        var operandType = binary.Left.Type;
        var floating = operandType.IsFloatingPoint;
        var unsigned = operandType.IsUnsignedInteger || IsUnsignedClrEnum(operandType);

        var opcode = op switch
        {
            BoundBinaryOperator.BitwiseAnd => ILOpCode.And,
            BoundBinaryOperator.BitwiseOr => ILOpCode.Or,
            BoundBinaryOperator.BitwiseXor => ILOpCode.Xor,
            BoundBinaryOperator.ShiftLeft => ILOpCode.Shl,
            BoundBinaryOperator.ShiftRight => unsigned ? ILOpCode.Shr_un : ILOpCode.Shr,
            BoundBinaryOperator.Add => floating ? ILOpCode.Add : unsigned ? ILOpCode.Add_ovf_un : ILOpCode.Add_ovf,
            BoundBinaryOperator.Subtract => floating ? ILOpCode.Sub : unsigned ? ILOpCode.Sub_ovf_un : ILOpCode.Sub_ovf,
            BoundBinaryOperator.Multiply => floating ? ILOpCode.Mul : unsigned ? ILOpCode.Mul_ovf_un : ILOpCode.Mul_ovf,
            BoundBinaryOperator.Divide => unsigned ? ILOpCode.Div_un : ILOpCode.Div,
            BoundBinaryOperator.Remainder => unsigned ? ILOpCode.Rem_un : ILOpCode.Rem,
            BoundBinaryOperator.Equal or BoundBinaryOperator.NotEqual => ILOpCode.Ceq,
            BoundBinaryOperator.Less => unsigned ? ILOpCode.Clt_un : ILOpCode.Clt,
            BoundBinaryOperator.Greater => unsigned ? ILOpCode.Cgt_un : ILOpCode.Cgt,
            BoundBinaryOperator.LessOrEqual => floating || unsigned ? ILOpCode.Cgt_un : ILOpCode.Cgt,
            BoundBinaryOperator.GreaterOrEqual => floating || unsigned ? ILOpCode.Clt_un : ILOpCode.Clt,
            _ => throw new InvalidOperationException("Unknown bound binary operator."),
        };
        il.OpCode(opcode);

        if (op is BoundBinaryOperator.Add or BoundBinaryOperator.Subtract or BoundBinaryOperator.Multiply or BoundBinaryOperator.Divide or BoundBinaryOperator.Remainder)
            EmitSubWordCheck(il, operandType.Primitive);
        if (op is BoundBinaryOperator.ShiftLeft)
            EmitSubWordTruncate(il, operandType.Primitive);
        if (op is BoundBinaryOperator.NotEqual or BoundBinaryOperator.LessOrEqual or BoundBinaryOperator.GreaterOrEqual)
            EmitLogicalNot(il);
        return operandsStack;
    }

    private static void EmitSubWordTruncate(InstructionEncoder il, PrimitiveTypeCode primitive)
    {
        switch (primitive)
        {
            case PrimitiveTypeCode.SByte: il.OpCode(ILOpCode.Conv_i1); break;
            case PrimitiveTypeCode.Byte: il.OpCode(ILOpCode.Conv_u1); break;
            case PrimitiveTypeCode.Int16: il.OpCode(ILOpCode.Conv_i2); break;
            case PrimitiveTypeCode.UInt16: il.OpCode(ILOpCode.Conv_u2); break;
        }
    }

    private int EmitTypeTest(InstructionEncoder il, BoundTypeTest test, List<SlotType> locals)
    {
        var stack = EmitExpression(il, test.Value, locals);
        if (test.Value.Type.IsValueType || test.Value.Type.TypeParameter is not null)
        {
            il.OpCode(ILOpCode.Box);
            il.Token(GetTypeToken(test.Value.Type));
        }
        il.OpCode(ILOpCode.Isinst);
        il.Token(GetTypeToken(test.Target));
        if (test.Variable is { } variable)
        {
            var skip = il.DefineLabel();
            il.OpCode(ILOpCode.Dup);
            il.Branch(ILOpCode.Brfalse, skip);
            il.OpCode(ILOpCode.Dup);
            if (test.Target.IsValueType || test.Target.TypeParameter is not null)
            {
                il.OpCode(ILOpCode.Unbox_any);
                il.Token(GetTypeToken(test.Target));
            }
            StoreBoundVariable(il, variable, locals, introduce: true);
            il.MarkLabel(skip);
        }
        il.OpCode(ILOpCode.Ldnull);
        il.OpCode(ILOpCode.Cgt_un);
        return Math.Max(stack, test.Variable is { } bound && capturedVariables.ContainsKey(bound) ? 3 : 2);
    }

    private int EmitMatch(InstructionEncoder il, BoundMatch match, List<SlotType> locals)
    {
        var stack = EmitExpression(il, match.Subject.Value, locals);
        il.StoreLocal(match.Subject.Variable.Ordinal);
        var end = il.DefineLabel();
        foreach (var arm in match.Arms)
        {
            var next = il.DefineLabel();
            stack = Math.Max(stack, EmitExpression(il, arm.Test, locals));
            il.Branch(ILOpCode.Brfalse, next);
            if (arm.Guard is { } guard)
            {
                stack = Math.Max(stack, EmitExpression(il, guard, locals));
                il.Branch(ILOpCode.Brfalse, next);
            }
            stack = Math.Max(stack, EmitExpression(il, arm.Value, locals));
            if (match.Type.IsVoid && !arm.Value.Type.IsVoid)
                il.OpCode(ILOpCode.Pop);
            il.Branch(ILOpCode.Br, end);
            il.MarkLabel(next);
        }
        LoadString(il, "No matching enum value.");
        il.OpCode(ILOpCode.Newobj);
        il.Token(ReferenceConstructor(typeof(InvalidOperationException).GetConstructor([typeof(string)])!));
        il.OpCode(ILOpCode.Throw);
        il.MarkLabel(end);
        return Math.Max(stack, 1);
    }

    private int EmitNullableNullCheck(InstructionEncoder il, BoundExpression value, bool isEqualNull, List<SlotType> locals)
    {
        var stack = EmitStructReceiver(il, value, locals);
        il.Call(ReferenceNullableHasValue(ToSlot(value.Type.NonNullable)));
        if (isEqualNull)
            EmitLogicalNot(il);
        return Math.Max(stack, 2);
    }

    private int EmitNullableEquality(InstructionEncoder il, BoundExpression left, BoundExpression right, bool isEqual, List<SlotType> locals)
    {
        var inner = ToSlot(left.Type.NonNullable);
        var nullableSlot = ToSlot(left.Type);
        var leftSlot = locals.Count;
        locals.Add(nullableSlot);
        var rightSlot = locals.Count;
        locals.Add(nullableSlot);
        var stack = EmitExpression(il, left, locals);
        il.StoreLocal(leftSlot);
        stack = Math.Max(stack, EmitExpression(il, right, locals));
        il.StoreLocal(rightSlot);

        var returnFalse = il.DefineLabel();
        var returnTrue = il.DefineLabel();
        var end = il.DefineLabel();

        il.LoadLocalAddress(leftSlot);
        il.Call(ReferenceNullableHasValue(inner));
        il.LoadLocalAddress(rightSlot);
        il.Call(ReferenceNullableHasValue(inner));
        il.Branch(ILOpCode.Bne_un, returnFalse);

        il.LoadLocalAddress(leftSlot);
        il.Call(ReferenceNullableHasValue(inner));
        il.Branch(ILOpCode.Brfalse, returnTrue);

        il.LoadLocalAddress(leftSlot);
        il.Call(ReferenceNullableGetValueOrDefault(inner, withDefault: false));
        il.LoadLocalAddress(rightSlot);
        il.Call(ReferenceNullableGetValueOrDefault(inner, withDefault: false));
        il.OpCode(ILOpCode.Ceq);
        if (!isEqual)
            EmitLogicalNot(il);
        il.Branch(ILOpCode.Br, end);

        il.MarkLabel(returnFalse);
        il.LoadConstantI4(isEqual ? 0 : 1);
        il.Branch(ILOpCode.Br, end);

        il.MarkLabel(returnTrue);
        il.LoadConstantI4(isEqual ? 1 : 0);

        il.MarkLabel(end);
        return Math.Max(stack, 2);
    }

    private static void EmitLogicalNot(InstructionEncoder il)
    {
        il.LoadConstantI4(0);
        il.OpCode(ILOpCode.Ceq);
    }

    private int EmitArrayInteger(InstructionEncoder il, BoundExpression expression, List<SlotType> locals)
    {
        var stack = EmitExpression(il, expression, locals);
        if (expression.Type.Primitive == PrimitiveTypeCode.Int64)
            il.OpCode(ILOpCode.Conv_ovf_i4);
        else if (expression.Type.Primitive is PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.UInt64)
            il.OpCode(ILOpCode.Conv_ovf_i4_un);
        return stack;
    }

    private int EmitIndexInputs(InstructionEncoder il, BoundIndex element, List<SlotType> locals) =>
        EmitOperands(il, [new Operand(element.Receiver), new Operand(element.Index, OperandKind.ArrayInteger)], locals);

    private int EmitFixedArrayElementAddress(InstructionEncoder il, BoundIndex element, List<SlotType> locals)
    {
        var key = (element.Receiver.Type.LeafType.WithoutConst.WithoutByRef, element.Receiver.Type.FixedArrayLength);
        var recvStack = EmitStructReceiver(il, element.Receiver, locals);
        il.OpCode(ILOpCode.Ldflda);
        il.Token(inlineArrayFields[key]);
        var idxStack = EmitExpression(il, element.Index, locals);
        il.OpCode(ILOpCode.Conv_i);
        il.OpCode(ILOpCode.Sizeof);
        il.Token(GetTypeToken(element.Type));
        il.OpCode(ILOpCode.Mul);
        il.OpCode(ILOpCode.Add);
        return Math.Max(recvStack, 1 + Math.Max(idxStack, 2));
    }

    private int EmitIndex(InstructionEncoder il, BoundIndex element, List<SlotType> locals, ILOpCode opcode)
    {
        if (element.Receiver.Type.IsFixedArray)
        {
            var stackAddr = EmitFixedArrayElementAddress(il, element, locals);
            if (opcode == ILOpCode.Ldelem)
            {
                il.OpCode(ILOpCode.Ldobj);
                il.Token(GetTypeToken(element.Type));
            }
            return stackAddr;
        }
        var stack = EmitIndexInputs(il, element, locals);
        il.OpCode(opcode);
        il.Token(GetTypeToken(element.Type));
        return stack;
    }

    private static bool IsValueTypeReceiver(KernType type) => type.IsValueType;

    private int EmitStructReceiver(InstructionEncoder il, BoundExpression receiver, List<SlotType> locals)
    {
        if (BoundPlace.IsWritableStruct(receiver))
        {
            switch (receiver)
            {
                case BoundSelf:
                    il.LoadArgument(0);
                    return 1;
                case BoundDeref deref:
                    return EmitExpression(il, deref.Reference, locals);
                case BoundVariablePlace variable:
                    if (variable.Variable.Type.IsByRef)
                    {
                        LoadVariable(il, variable.Variable);
                        return 1;
                    }
                    LoadVariable(il, variable.Variable, address: true);
                    return 1;
                case BoundFieldPlace field:
                    return EmitField(il, field, locals, address: true);
                case BoundClrFieldPlace clrField:
                    return EmitClrField(il, clrField, locals, address: true);
                case BoundIndex element:
                    return EmitIndex(il, element, locals, ILOpCode.Ldelema);
                case BoundMultiIndex multi:
                    return EmitRectangularIndex(il, multi, locals, address: true);
            }
        }

        var stack = EmitExpression(il, receiver, locals);
        SpillAddress(il, receiver.Type, locals);
        return stack;
    }

    private EntityHandle GetKernFieldToken(KernType receiverType, BoundField field)
    {
        if (receiverType.IsGenericInstance)
            return ReferenceFieldOnTypeSpec(ToSlot(receiverType), field.Name, ToSlot(field.Type));
        if (receiverType.Aggregate is { TypeParameters.Count: > 0 } agg)
            return ReferenceFieldOnTypeSpec(MakeOpenGenericSlot(agg), field.Name, ToSlot(field.Type));
        return fields[field];
    }

    private SlotType MakeOpenGenericSlot(BoundAggregate agg)
    {
        var tpSlots = new SlotType[agg.TypeParameters.Count];
        for (var i = 0; i < tpSlots.Length; i++)
            tpSlots[i] = new SlotType(default, default, agg.TypeParameters[i].RequireStruct, TypeParameterIndex: i);
        return new SlotType(default, types[agg], agg.IsStruct, GenericArguments: tpSlots);
    }

    private int EmitField(InstructionEncoder il, BoundFieldPlace field, List<SlotType> locals, bool address = false)
    {
        // Dotted field paths were bound iteratively and may be deeper than the expression nesting limit.
        List<(KernType ReceiverType, BoundField Field)>? suffix = null;
        while (field.Receiver is BoundFieldPlace parent && (!address || parent.Type.IsValueType))
        {
            (suffix ??= []).Add((field.Receiver.Type, field.Field));
            field = parent;
        }

        var stack = address && field.Receiver.Type.IsValueType
            ? EmitStructReceiver(il, field.Receiver, locals)
            : EmitExpression(il, field.Receiver, locals);
        var opcode = address ? ILOpCode.Ldflda : ILOpCode.Ldfld;
        il.OpCode(opcode);
        il.Token(GetKernFieldToken(field.Receiver.Type, field.Field));
        if (suffix is not null)
        {
            for (var i = suffix.Count - 1; i >= 0; i--)
            {
                il.OpCode(opcode);
                il.Token(GetKernFieldToken(suffix[i].ReceiverType, suffix[i].Field));
            }
        }
        return stack;
    }

    private int EmitClrField(InstructionEncoder il, BoundClrFieldPlace field, List<SlotType> locals, bool address = false)
    {
        if (field.Field.IsLiteral && !address)
        {
            var raw = field.Field.GetRawConstantValue();
            switch (raw)
            {
                case null: il.OpCode(ILOpCode.Ldnull); return 1;
                case string s: LoadString(il, s); return 1;
                case bool b: il.LoadConstantI4(b ? 1 : 0); return 1;
                case char c: il.LoadConstantI4(c); return 1;
                case sbyte v: il.LoadConstantI4(v); return 1;
                case byte v: il.LoadConstantI4(v); return 1;
                case short v: il.LoadConstantI4(v); return 1;
                case ushort v: il.LoadConstantI4(v); return 1;
                case int v: il.LoadConstantI4(v); return 1;
                case uint v: il.LoadConstantI4(unchecked((int)v)); return 1;
                case long v: il.LoadConstantI8(v); return 1;
                case ulong v: il.LoadConstantI8(unchecked((long)v)); return 1;
                case float v: il.LoadConstantR4(v); return 1;
                case double v: il.LoadConstantR8(v); return 1;
            }
        }

        var receiverSlot = field.Receiver is { Type.IsGenericInstance: true } r ? ToSlot(r.Type) : (SlotType?)null;
        var token = ReferenceField(field.Field, receiverSlot);
        if (field.Receiver is null)
        {
            il.OpCode(address ? ILOpCode.Ldsflda : ILOpCode.Ldsfld);
            il.Token(token);
            return 1;
        }

        var stack = field.Receiver.Type.IsValueType
            ? EmitStructReceiver(il, field.Receiver, locals)
            : EmitExpression(il, field.Receiver, locals);
        il.OpCode(address ? ILOpCode.Ldflda : ILOpCode.Ldfld);
        il.Token(token);
        return stack;
    }

    private int EmitClrCall(InstructionEncoder il, BoundClrCall call, List<SlotType> locals)
    {
        var isNullableReceiver = call.Receiver is not null && call.Receiver.Type.IsNullableValueType;
        var byAddress = call.Receiver is not null && (call.ReceiverType.IsValueType || isNullableReceiver);
        var stack = EmitCallInputs(il, call.Receiver, call.Arguments, locals, byAddress);

        if (isNullableReceiver)
        {
            if (call.Method.Name is "ToString" or "GetHashCode" or "Equals")
            {
                var constrained = GetTypeToken(call.Receiver!.Type);
                CallVirtual(il, ReferenceMethod(call.Method), constrained);
                return Math.Max(stack, call.Type.IsVoid ? 0 : 1);
            }
            var inner = ToSlot(call.Receiver!.Type.NonNullable);
            var memberRef = call.Method.Name switch
            {
                "get_HasValue" => ReferenceNullableHasValue(inner),
                "get_Value" => ReferenceNullableValue(inner),
                "GetValueOrDefault" => ReferenceNullableGetValueOrDefault(inner, call.Arguments.Count == 1),
                _ => throw new InvalidOperationException($"Unsupported Nullable<T> member '{call.Method.Name}'."),
            };
            il.Call(memberRef);
            return Math.Max(stack, call.Type.IsVoid ? 0 : 1);
        }

        var receiverSlot = call.Receiver is { Type.IsGenericInstance: true } recv ? ToSlot(recv.Type) : (SlotType?)null;
        EntityHandle reference = ReferenceMethod(call.Method, receiverSlot);
        if (call.TypeArguments is { Count: > 0 } typeArgs)
        {
            var slots = new SlotType[typeArgs.Count];
            for (var i = 0; i < typeArgs.Count; i++)
                slots[i] = ToSlot(typeArgs[i]);
            reference = ReferenceMethodSpecification(reference, slots);
        }

        if (!call.IsNonVirtual && call.Receiver is not null && (!byAddress || call.Method.IsVirtual))
        {
            var constrained = byAddress
                ? (call.Receiver.Type.IsGenericInstance ? GetTypeToken(call.Receiver.Type) : ReferenceType(call.ReceiverType))
                : default;
            CallVirtual(il, reference, constrained);
        }
        else
        {
            il.Call(reference);
        }
        return Math.Max(stack, call.Type.IsVoid ? 0 : 1);
    }

    private int EmitCallInputs(InstructionEncoder il, BoundExpression? receiver, IReadOnlyList<BoundExpression> arguments,
        List<SlotType> locals, bool byAddress = false)
    {
        var inputs = arguments.Select(argument => new Operand(argument));
        if (receiver is not null)
            inputs = inputs.Prepend(new Operand(receiver, byAddress ? OperandKind.Address : OperandKind.Value));
        return EmitOperands(il, inputs, locals);
    }

    private void SpillAddress(InstructionEncoder il, KernType type, List<SlotType> locals)
    {
        var slot = locals.Count;
        locals.Add(ToSlot(type));
        il.StoreLocal(slot);
        il.LoadLocalAddress(slot);
    }

    private int EmitArguments(InstructionEncoder il, IReadOnlyList<BoundExpression> arguments, List<SlotType> locals, int stackBase)
    {
        if (stackBase == 0)
            return EmitOperands(il, arguments.Select(argument => new Operand(argument)), locals);
        var stack = stackBase;
        for (var i = 0; i < arguments.Count; i++)
            stack = Math.Max(stack, stackBase + i + EmitExpression(il, arguments[i], locals));
        return stack;
    }

    private void LoadVariable(InstructionEncoder il, BoundVariable variable, bool address = false)
    {
        if (capturedVariables.TryGetValue(variable, out var frame))
        {
            LoadCaptureFrame(il, frame);
            il.OpCode(address ? ILOpCode.Ldflda : ILOpCode.Ldfld);
            il.Token(CaptureField(frame, variable));
        }
        else if (variable.IsParameter)
        {
            var index = variable.Ordinal + (lambdaEnvironments.ContainsKey(activeRoutine!) ? 1 : 0);
            if (address)
                il.LoadArgumentAddress(index);
            else
                il.LoadArgument(index);
        }
        else if (address)
            il.LoadLocalAddress(variable.Ordinal);
        else
            il.LoadLocal(variable.Ordinal);
    }

    private EntityHandle GetTypeToken(KernType type) => GetSlotToken(ToSlot(type));

    private SlotType ToSlot(KernType type)
    {
        var ranks = type.HasExtendedArrayShape && type.GetArrayLayers().Any(layer => layer.Rank > 1)
            ? type.GetArrayLayers().Select(layer => layer.Rank).ToArray() : null;
        var isByRef = type.IsByRef;
        var leaf = type.LeafType;
        var isNullableValue = type.ArrayDepth == 0 ? type.IsNullableValueType : leaf.IsNullableValueType;

        SlotType[]? genArgs = null;
        if (leaf.GenericArguments.Count > 0)
        {
            genArgs = new SlotType[leaf.GenericArguments.Count];
            for (var i = 0; i < leaf.GenericArguments.Count; i++)
                genArgs[i] = ToSlot(leaf.GenericArguments[i]);
        }

        if (type.IsFixedArray)
        {
            var key = (type.LeafType.WithoutConst.WithoutByRef, type.FixedArrayLength);
            if (inlineArrayTypes.TryGetValue(key, out var inlineHandle))
                return new SlotType(default, inlineHandle, IsValueType: true, ArrayDepth: 0, IsNullableValueType: false, IsByRef: isByRef);
        }

        if (leaf.TypeParameter is { } tp)
        {
            var closureIndex = genericClosureContext is { } closure ? Array.IndexOf(closure.Generics, tp) : -1;
            return new SlotType(default, default, tp.RequireStruct, type.ArrayDepth, isNullableValue, isByRef,
                TypeParameterIndex: closureIndex >= 0 ? closureIndex : tp.IsMethodParameter ? null : tp.Position,
                MethodParameterIndex: closureIndex < 0 && tp.IsMethodParameter ? tp.Position : null, ArrayRanks: ranks);
        }
        if (leaf.Aggregate is { } aggregate)
            return new SlotType(default, types[aggregate], aggregate.IsStruct, type.ArrayDepth, isNullableValue, isByRef, GenericArguments: genArgs, ArrayRanks: ranks);
        if (leaf.Enum is { } enumType)
            return new SlotType(default, enumTypes[enumType], IsValueType: true, type.ArrayDepth, isNullableValue, isByRef, ArrayRanks: ranks);
        if (leaf.Interface is { } contract)
            return new SlotType(default, interfaceTypes[contract], IsValueType: false, type.ArrayDepth, IsNullableValueType: false, isByRef, GenericArguments: genArgs, ArrayRanks: ranks);
        if (leaf.ClrType is { } clrType)
            return new SlotType(default, ReferenceType(clrType), clrType.IsValueType, type.ArrayDepth, isNullableValue, isByRef, GenericArguments: genArgs, ArrayRanks: ranks);
        return new SlotType(leaf.Primitive, default, IsValueType: leaf.IsValueType, type.ArrayDepth, isNullableValue, isByRef, ArrayRanks: ranks);
    }
}
