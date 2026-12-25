using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Kern.Compiler;

public sealed partial class KernIlEmitter
{
    private abstract class ClosureType(string name, BoundRoutine routine)
    {
        public string Name { get; } = name;
        public BoundRoutine Routine { get; } = routine;
        public BoundTypeParameter[] Generics { get; } = (routine.Owner?.TypeParameters ?? [])
            .Concat(routine.TypeParameters).ToArray();
        public TypeDefinitionHandle Type;
        public MethodDefinitionHandle Constructor;
        public string MetadataName => Generics.Length == 0 ? Name : $"{Name}`{Generics.Length}";
    }

    private sealed class CaptureFrame(string name, BoundRoutine routine, IReadOnlyList<BoundVariable> variables)
        : ClosureType(name, routine)
    {
        public IReadOnlyList<BoundVariable> Variables { get; } = variables;
        public Dictionary<BoundVariable, FieldDefinitionHandle> Fields { get; } = new(ReferenceEqualityComparer.Instance);
        public int Local;
    }

    private sealed class LambdaEnvironment(string name, BoundLambda lambda, IReadOnlyList<CaptureFrame> frames)
        : ClosureType(name, lambda.Routine)
    {
        public IReadOnlyList<CaptureFrame> Frames { get; } = frames;
        public Dictionary<CaptureFrame, FieldDefinitionHandle> Links { get; } = new();
    }

    private readonly List<ClosureType> closureTypes = [];
    private readonly Dictionary<BoundRoutine, LambdaEnvironment> lambdaEnvironments = new();
    private readonly Dictionary<BoundVariable, CaptureFrame> capturedVariables = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IReadOnlyList<BoundStatement>, CaptureFrame> lexicalFrames = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<BoundRoutine, CaptureFrame> parameterFrames = new();
    private readonly HashSet<CaptureFrame> conditionalFrames = [];
    private BoundRoutine? activeRoutine;
    private ClosureType? genericClosureContext;

    private void PlanClosures(IReadOnlyList<BoundModule> modules)
    {
        var routines = modules.SelectMany(module => module.Functions.Where(f => !f.IsValueGenericTemplate)
            .Concat(module.Aggregates.Where(t => !t.IsValueGenericTemplate).SelectMany(type =>
                (type.Constructors.Count > 0 ? type.Constructors : [type.Constructor]).Concat(AggregateMethods(type))))).ToArray();
        var lambdas = routines.SelectMany(routine => Walk(routine.Body).Concat(routine.BaseArguments.SelectMany(Walk)))
            .OfType<BoundLambda>().DistinctBy(lambda => lambda.Routine).ToArray();
        var captured = new HashSet<BoundVariable>(lambdas.SelectMany(lambda => lambda.Captures), ReferenceEqualityComparer.Instance);

        foreach (var routine in routines)
        {
            var parameters = routine.Parameters.Where(captured.Contains).ToArray();
            if (parameters.Length > 0)
                parameterFrames.Add(routine, NewFrame(routine, parameters));
            foreach (var current in Walk(routine.Body).OfType<IReadOnlyList<BoundStatement>>())
            {
                var declarations = current.OfType<BoundDeclaration>().Select(statement => statement.Variable)
                    .Where(captured.Contains).ToArray();
                if (declarations.Length > 0 && !lexicalFrames.ContainsKey(current))
                    lexicalFrames.Add(current, NewFrame(routine, declarations));
            }
            foreach (var variable in routine.Locals.Where(captured.Contains))
            {
                if (!capturedVariables.ContainsKey(variable))
                    conditionalFrames.Add(NewFrame(routine, [variable]));
            }
        }

        foreach (var lambda in lambdas)
        {
            var environment = new LambdaEnvironment($"<closure{closureTypes.Count}>", lambda,
                lambda.Captures.Select(variable => capturedVariables[variable]).Distinct().ToArray());
            lambdaEnvironments.Add(lambda.Routine, environment);
            closureTypes.Add(environment);
        }
    }

    private CaptureFrame NewFrame(BoundRoutine routine, IReadOnlyList<BoundVariable> captured)
    {
        var frame = new CaptureFrame($"<frame{closureTypes.Count}>", routine, captured);
        foreach (var variable in captured)
            capturedVariables.Add(variable, frame);
        closureTypes.Add(frame);
        return frame;
    }

    private static IEnumerable<object> Walk(object? node)
    {
        if (node is null)
            yield break;
        yield return node;
        foreach (var child in Children(node))
            foreach (var descendant in Walk(child))
                yield return descendant;
    }

    private static IEnumerable<object?> Children(object node) => node switch
    {
        IReadOnlyList<BoundStatement> list => list,
        BoundBlock block => [block.Statements],
        BoundDeclaration declaration => [declaration.Value],
        BoundAssignment assignment => [assignment.Target, assignment.Value],
        BoundExpressionStatement statement => [statement.Expression],
        BoundReturn exit => [exit.Value],
        BoundThrow raised => [raised.Exception],
        BoundIf branch => [branch.Condition, branch.Body, branch.Alternative],
        BoundWhile loop => [loop.Condition, loop.Body],
        BoundDefer deferred => [deferred.Body],
        BoundTry attempt => new object?[] { attempt.Body, attempt.Finally }.Concat(attempt.Catches),
        BoundValueBlock body => [body.Block, body.Value],
        BoundCatch handler => [handler.Filter, handler.Body],
        BoundMatch match => new object?[] { match.Subject }.Concat(match.Arms),
        BoundMatchArm arm => [arm.Test, arm.Guard, arm.Value],
        BoundSequence sequence => new object?[] { sequence.Value }.Concat(sequence.Locals),
        BoundRef reference => [reference.Place],
        BoundDeref dereference => [dereference.Reference],
        BoundBox box => [box.Value],
        BoundConversion conversion => [conversion.Operand],
        BoundBinary binary => [binary.Left, binary.Right],
        BoundNegation negation => [negation.Operand],
        BoundBitwiseNot bitwise => [bitwise.Operand],
        BoundLogicalNot logical => [logical.Operand],
        BoundFieldPlace field => [field.Receiver],
        BoundClrFieldPlace field => [field.Receiver],
        BoundIndex index => [index.Receiver, index.Index],
        BoundMultiIndex index => index.Indices.Prepend(index.Receiver),
        BoundNewArray array => [array.Length],
        BoundNewRectangularArray array => array.Lengths,
        BoundArrayLength length => [length.Receiver],
        BoundArrayLiteral array => array.Elements,
        BoundTypeTest test => [test.Value],
        BoundNew creation => creation.Arguments,
        BoundNewClr creation => creation.Arguments,
        BoundCall call => new object?[] { call.Receiver }.Concat(call.Arguments),
        BoundClrCall call => new object?[] { call.Receiver }.Concat(call.Arguments),
        BoundDelegateCreate create => [create.Receiver],
        BoundDelegateInvoke invoke => invoke.Arguments.Prepend(invoke.Target),
        _ => [],
    };

    private void ReserveClosureTypes(ref int nextType, ref int nextMethod)
    {
        foreach (var closure in closureTypes)
        {
            closure.Type = GetNextTypeDefinition(nextType++);
            closure.Constructor = MetadataTokens.MethodDefinitionHandle(nextMethod++);
            if (closure is LambdaEnvironment)
                methods.Add(closure.Routine, MetadataTokens.MethodDefinitionHandle(nextMethod++));
        }
    }

    private void DefineClosureTypes(int firstField)
    {
        foreach (var closure in closureTypes)
        {
            DefineAggregate(closure.MetadataName, closure.Constructor, MetadataTokens.FieldDefinitionHandle(firstField),
                default, false, false, modifiers: DeclarationModifiers.Sealed);
            genericClosureContext = closure;
            for (var i = 0; i < closure.Generics.Length; i++)
            {
                var parameter = closure.Generics[i];
                var flags = parameter.RequireClass ? GenericParameterAttributes.ReferenceTypeConstraint : GenericParameterAttributes.None;
                if (parameter.RequireStruct)
                    flags |= GenericParameterAttributes.NotNullableValueTypeConstraint | GenericParameterAttributes.DefaultConstructorConstraint;
                if (parameter.RequireNew)
                    flags |= GenericParameterAttributes.DefaultConstructorConstraint;
                RecordGenericParameter(closure.Type, i, $"T{i}", flags, parameter.Constraints.Select(ToSlot).ToArray());
            }
            if (closure is CaptureFrame frame)
            {
                firstField += frame.Variables.Count;
                foreach (var variable in frame.Variables)
                    frame.Fields.Add(variable, DefineField($"value{frame.Fields.Count}", ToSlot(variable.Type), FieldAttributes.Assembly));
            }
            else if (closure is LambdaEnvironment environment)
            {
                firstField += environment.Frames.Count;
                foreach (var link in environment.Frames)
                    environment.Links.Add(link, DefineField($"frame{environment.Links.Count}", ClosureSlot(link), FieldAttributes.Assembly));
            }
        }
        genericClosureContext = null;
    }

    private void EmitClosureRoutines()
    {
        foreach (var closure in closureTypes)
        {
            var il = new InstructionEncoder(new BlobBuilder());
            il.LoadArgument(0);
            CallBaseConstructor(il, default);
            il.OpCode(ILOpCode.Ret);
            var (constructor, _, _) = DefineMethod(".ctor", il, 1, [],
                MethodAttributes.Assembly | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.HideBySig, [], null);
            if (constructor != closure.Constructor)
                throw new InvalidOperationException("Unexpected display class constructor handle.");
            if (closure is LambdaEnvironment)
                EmitRoutine(closure.Routine);
        }
    }

    private SlotType ClosureSlot(ClosureType closure) => new(default, closure.Type,
        GenericArguments: closure.Generics.Length == 0 ? null :
            closure.Generics.Select(parameter => ToSlot(new KernType(default, typeParameter: parameter))).ToArray());

    private static SlotType OpenClosureSlot(ClosureType closure) => new(default, closure.Type,
        GenericArguments: closure.Generics.Length == 0 ? null : Enumerable.Range(0, closure.Generics.Length)
            .Select(position => new SlotType(default, default, TypeParameterIndex: position)).ToArray());

    private EntityHandle ClosureConstructor(ClosureType type) => type.Generics.Length == 0 ? type.Constructor :
        ReferenceMemberOnTypeSpec(ClosureSlot(type), ".ctor", true, 0, [], null);

    private EntityHandle ClosureField(ClosureType owner, FieldDefinitionHandle handle, string name, SlotType openSignature) =>
        owner.Generics.Length == 0 ? handle : ReferenceFieldOnTypeSpec(ClosureSlot(owner), name, openSignature);

    private T InClosureSignature<T>(ClosureType owner, Func<T> operation)
    {
        var saved = genericClosureContext;
        genericClosureContext = owner;
        try { return operation(); }
        finally { genericClosureContext = saved; }
    }

    private EntityHandle CaptureField(CaptureFrame frame, BoundVariable variable) => ClosureField(frame, frame.Fields[variable],
        $"value{IndexOfReference(frame.Variables, variable)}", InClosureSignature(frame, () => ToSlot(variable.Type)));

    private static int IndexOfReference<T>(IReadOnlyList<T> items, T target) where T : class
    {
        for (var i = 0; i < items.Count; i++)
            if (ReferenceEquals(items[i], target))
                return i;
        throw new InvalidOperationException("Missing closure member.");
    }

    private EntityHandle FrameLink(LambdaEnvironment environment, CaptureFrame frame) =>
        ClosureField(environment, environment.Links[frame], $"frame{IndexOfReference(environment.Frames, frame)}",
            InClosureSignature(environment, () => ClosureSlot(frame)));

    private void LoadCaptureFrame(InstructionEncoder il, CaptureFrame frame)
    {
        if (frame.Routine == activeRoutine)
        {
            il.LoadLocal(frame.Local);
            return;
        }
        var environment = lambdaEnvironments[activeRoutine!];
        il.LoadArgument(0);
        il.OpCode(ILOpCode.Ldfld);
        il.Token(FrameLink(environment, frame));
    }

    private void AllocateFrame(InstructionEncoder il, CaptureFrame frame)
    {
        il.OpCode(ILOpCode.Newobj);
        il.Token(ClosureConstructor(frame));
        il.StoreLocal(frame.Local);
    }

    private int InitClosureLocals(InstructionEncoder il, BoundRoutine routine, List<SlotType> locals)
    {
        foreach (var frame in closureTypes.OfType<CaptureFrame>().Where(frame => frame.Routine == routine))
        {
            frame.Local = locals.Count;
            locals.Add(ClosureSlot(frame));
        }
        if (!parameterFrames.TryGetValue(routine, out var parameters))
            return 0;
        AllocateFrame(il, parameters);
        foreach (var parameter in parameters.Variables)
        {
            il.LoadLocal(parameters.Local);
            il.LoadArgument(parameter.Ordinal + (lambdaEnvironments.ContainsKey(routine) ? 1 : 0));
            il.OpCode(ILOpCode.Stfld);
            il.Token(CaptureField(parameters, parameter));
        }
        return 2;
    }

    private int EmitCapturingLambda(InstructionEncoder il, BoundLambda lambda)
    {
        var environment = lambdaEnvironments[lambda.Routine];
        il.OpCode(ILOpCode.Newobj);
        il.Token(ClosureConstructor(environment));
        foreach (var frame in environment.Frames)
        {
            il.OpCode(ILOpCode.Dup);
            LoadCaptureFrame(il, frame);
            il.OpCode(ILOpCode.Stfld);
            il.Token(FrameLink(environment, frame));
        }
        var (result, parameters) = InClosureSignature(environment, () =>
            (lambda.Routine.Result.IsVoid ? (SlotType?)null : ToSlot(lambda.Routine.Result), GetParameters(lambda.Routine)));
        EntityHandle target = environment.Generics.Length == 0 ? methods[lambda.Routine] :
            ReferenceMemberOnTypeSpec(ClosureSlot(environment), lambda.Routine.Name, true, 0, parameters, result);
        il.OpCode(ILOpCode.Ldftn);
        il.Token(target);
        var ctor = lambda.Delegate.ClrType!.GetConstructors().Single(candidate => candidate.GetParameters().Length == 2);
        il.OpCode(ILOpCode.Newobj);
        il.Token(ReferenceConstructor(ctor, lambda.Delegate.IsGenericInstance ? ToSlot(lambda.Delegate) : null));
        return 3;
    }

    private void StoreBoundVariable(InstructionEncoder il, BoundVariable variable, List<SlotType> locals, bool introduce = false)
    {
        if (!capturedVariables.TryGetValue(variable, out var frame))
        {
            if (variable.IsParameter)
                il.StoreArgument(variable.Ordinal + (lambdaEnvironments.ContainsKey(activeRoutine!) ? 1 : 0));
            else
                il.StoreLocal(variable.Ordinal);
            return;
        }
        var temp = AddTemporary(locals, variable.Type);
        il.StoreLocal(temp);
        if (introduce && conditionalFrames.Contains(frame))
            AllocateFrame(il, frame);
        LoadCaptureFrame(il, frame);
        il.LoadLocal(temp);
        il.OpCode(ILOpCode.Stfld);
        il.Token(CaptureField(frame, variable));
    }
}
