using Kern.Compiler;

using var hello = File.OpenText(Path.Combine(AppContext.BaseDirectory, "hello.kern"));
var function = Parse(hello.ReadToEnd()).Functions.Single();
Equal("main", function.Name.Text);
var call = (CallSyntax)((CallStatementSyntax)function.Body.Single()).Call;
Equal("print", call.Callee.First.Text);
Equal(new SourcePosition(2, 5), call.Callee.First.Position);
Equal(TokenKind.LiteralString, call.Arguments.Single().Token.Kind);
Equal("\"Hello, World!\"", call.Arguments.Single().Token.Text);

var functions = Parse("/* entry */ fn main() { print(name, 1, 'x'); ping() }\nfn empty() {} // end").Functions;
Equal(2, functions.Count);
Equal(2, functions[0].Body.Count);
var print = ((CallStatementSyntax)functions[0].Body[0]).Call;
Equal(3, print.Arguments.Count);
Equal("name", print.Arguments[0].Token.Text);
Equal("'x'", print.Arguments[2].Token.Text);
Equal(0, ((CallStatementSyntax)functions[0].Body[1]).Call.Arguments.Count);
Equal(0, functions[1].Body.Count);
Equal(0, Parse("// empty").Functions.Count);

var body = Parse("fn main() { var n: i64 = 2 + 3 * 4; n = -(n - 1) }").Functions.Single().Body;
var declaration = (VariableSyntax)body[0];
Equal("i64", declaration.Type?.Name.First.Text);
var sum = (BinarySyntax)declaration.Initializer;
Equal("+", sum.Token.Text);
Equal("2", sum.Left.Token.Text);
Equal("*", ((BinarySyntax)sum.Right).Token.Text);
var assignment = (AssignmentSyntax)body[1];
Equal("n", ((NameSyntax)assignment.Target).Name.First.Text);
Equal("-", ((UnarySyntax)assignment.Value).Operand.Token.Text);

var qualified = Parse("""
    fn main() {
        var label: System.String = "Kern"
        System /* qualifier */ . Console.WriteLine(label, System.Math.Abs(-1))
        target.Reset()
        print(target.Value)
    }
    """).Functions.Single().Body;
var type = ((VariableSyntax)qualified[0]).Type!.Value.Name;
Equal("System", type.First.Text);
Equal("String", type.Suffix.Single().Text);
var write = (CallSyntax)((CallStatementSyntax)qualified[1]).Call;
Equal("System", write.Callee.First.Text);
Equal("Console.WriteLine", string.Join(".", write.Callee.Suffix.Select(part => part.Text)));
Equal(new SourcePosition(3, 5), write.Token.Position);
Equal("label", ((NameSyntax)write.Arguments[0]).Name.First.Text);
var nested = (CallSyntax)write.Arguments[1];
Equal("System.Math.Abs", nested.Callee.ToString());
Equal("-", nested.Arguments.Single().Token.Text);
Equal("target.Reset", ((CallSyntax)((CallStatementSyntax)qualified[2]).Call).Callee.ToString());
Equal("target.Value", ((NameSyntax)((CallStatementSyntax)qualified[3]).Call.Arguments.Single()).Name.ToString());

var chained = Parse("fn main() { text.Trim().ToUpperInvariant().Contains(\"KERN\") print(1 + Number.Parse(\"2\").Hash()) }")
    .Functions.Single().Body;
var contains = (MemberCallSyntax)((CallStatementSyntax)chained[0]).Call;
Equal("Contains", contains.Method.Text);
Equal("\"KERN\"", contains.Arguments.Single().Token.Text);
var upper = (MemberCallSyntax)contains.Receiver;
Equal("ToUpperInvariant", upper.Method.Text);
Equal("text.Trim", ((CallSyntax)upper.Receiver).Callee.ToString());
var chainedPrint = ((CallStatementSyntax)chained[1]).Call;
var addition = (BinarySyntax)chainedPrint.Arguments.Single();
var hash = (MemberCallSyntax)addition.Right;
Equal("Hash", hash.Method.Text);
Equal("Number.Parse", ((CallSyntax)hash.Receiver).Callee.ToString());

var classes = Parse("fn main() { var item: Item = new Item() new Empty() } class Item { init() { print(\"built\") } } class Empty {}");
var ctor = ((CallStatementSyntax)classes.Aggregates[0].Constructor!.Body.Single()).Call;
Equal("\"built\"", ctor.Arguments.Single().Token.Text);
Equal<ConstructorSyntax?>(null, classes.Aggregates[1].Constructor);
var creation = (NewSyntax)((VariableSyntax)classes.Functions.Single().Body[0]).Initializer;
Equal("Item", creation.ClassName.First.Text);
Equal(0, creation.Arguments.Count);

var fieldClass = Parse("""
    class Item {
        public name: System.String
        count: Int32
        protected shared: Int32
        init() { self.count = 1 }
    }
    class Child: Item {}
    fn main() { print(new Item().name) }
    """);
var item = fieldClass.Aggregates[0];
Equal("System.String", item.Fields[0].Type.ToString());
Equal(MemberVisibility.Public, item.Fields[0].Visibility);
Equal(MemberVisibility.Private, item.Fields[1].Visibility);
Equal(MemberVisibility.Protected, item.Fields[2].Visibility);
Equal("Item", fieldClass.Aggregates[1].Bases.Single().ToString());
var target = (NameSyntax)((AssignmentSyntax)item.Constructor!.Body.Single()).Target;
Equal("self.count", target.Name.ToString());
var fieldPrint = ((CallStatementSyntax)fieldClass.Functions.Single().Body.Single()).Call;
var fieldAccess = (FieldAccessSyntax)fieldPrint.Arguments.Single();
Equal("name", fieldAccess.Field.Text);
Equal("Item", ((NewSyntax)fieldAccess.Receiver).ClassName.ToString());

var parameterized = Parse("class Child: Parent { init(name: String, count: Int32): base(count + 1) {} }");
var initializer = parameterized.Aggregates.Single().Constructor!;
Equal("name", initializer.Parameters[0].Name.Text);
Equal("Int32", initializer.Parameters[1].Type.ToString());
Equal("+", ((BinarySyntax)initializer.BaseInitializer!.Arguments.Single()).Token.Text);

var methodClass = Parse("class Item { protected fn copy(other: Item): Item { return other } fn reset() { return } }")
    .Aggregates.Single();
var copy = methodClass.Methods[0];
Equal("copy", copy.Name.Text);
Equal(MemberVisibility.Protected, copy.Visibility);
Equal("Item", copy.Parameters.Single().Type.ToString());
Equal("Item", copy.ReturnType!.ToString());
Equal("other", ((ReturnSyntax)copy.Body.Single()).Value?.Token.Text);
Equal<ExpressionSyntax?>(null, ((ReturnSyntax)methodClass.Methods[1].Body.Single()).Value);

ExpectError("fn main() {\n print(1, )\n}", 2, 11, "Expected an expression, found ')'.");
ExpectError("fn main() { var n = }", 1, 21, "Expected an expression, found '}'.");
ExpectError("fn main() {\n print(1)", 2, 10, "Expected '}', found end of input.");
ExpectError("fn main() {} @", 1, 14, "Expected 'fn', found '@'.");
ExpectError("fn main() { a..b() }", 1, 15, "Expected Identifier, found '.'.");
ExpectError("fn main() { a.() }", 1, 15, "Expected Identifier, found '('.");
ExpectError("fn main() { var n: System. = 1 }", 1, 28, "Expected Identifier, found '='.");
ExpectError("fn main() { foo(). }", 1, 20, "Expected Identifier, found '}'.");
ExpectError("fn main() { foo().bar }", 1, 23, "Expected '=', found '}'.");
ExpectError("class Item { init(x) {} } fn main() {}", 1, 20, "Expected ':', found ')'.");
ExpectError("class A { pub x: Int32 }", 1, 15, "Expected ':', found 'x'.");
ExpectError("class A { private x: Int32 }", 1, 19, "Expected ':', found 'x'.");
ExpectError("class A { public : Int32 }", 1, 18, "Expected Identifier, found ':'.");
ExpectError("class A { protected : Int32 }", 1, 21, "Expected Identifier, found ':'.");
ExpectError("class A: {}", 1, 10, "Expected Identifier, found '{'.");
Console.WriteLine("Parser checks passed.");

var bound = KernBinder.Bind(Parse("""
    fn main() {
        var n: Int32 = new Counter().Read(2 + 3)
        n = System.Math.Abs(n)
    }
    class Counter { public fn Read(value: Int32): Int32 { return value } }
    """));
var boundDeclaration = (BoundDeclaration)bound.EntryPoint!.Body[0];
var read = (BoundCall)boundDeclaration.Value;
Equal(bound.Aggregates.Single().Methods.Single(), read.Method);
Equal(bound.Aggregates.Single(), ((BoundNew)read.Receiver!).Aggregate);
var sumArgument = (BoundBinary)read.Arguments.Single();
Equal(System.Reflection.Metadata.PrimitiveTypeCode.Int32, sumArgument.Type.Primitive);
Equal(BoundBinaryOperator.Add, sumArgument.Operator);
var boundAssignment = (BoundAssignment)bound.EntryPoint!.Body[1];
Equal(boundDeclaration.Variable, ((BoundVariablePlace)boundAssignment.Target).Variable);
var abs = (BoundClrCall)boundAssignment.Value;
Equal(typeof(int), abs.Method.ReturnType);
Equal(typeof(int), abs.Method.GetParameters().Single().ParameterType);
Equal(new SourcePosition(3, 9), abs.Span.Start);
ExpectBindingError("fn main() { var n: Int32 = 2147483648 }",
    "1:28: Numeric literal '2147483648' is out of range for Int32.");
Console.WriteLine("Binder checks passed.");

var unwind = KernBinder.Bind(Parse("""
    fn main() {
        defer { print("outer") }
        defer { print("inner") }
        System.Int32.Parse("not a number")
    }
    """));
var image = KernIlEmitter.Emit(unwind, "DeferUnwindTest");
var entryPoint = System.Reflection.Assembly.Load(image.ToArray()).EntryPoint!;
using var captured = new StringWriter();
var output = Console.Out;
try
{
    Console.SetOut(captured);
    entryPoint.Invoke(null, null);
    throw new InvalidOperationException("Expected the CLR exception to propagate.");
}
catch (System.Reflection.TargetInvocationException error) when (error.InnerException is FormatException)
{
    Equal($"inner{Environment.NewLine}outer{Environment.NewLine}", captured.ToString());
}
finally
{
    Console.SetOut(output);
}
Console.WriteLine("Defer unwind check passed.");

var valueTypes = KernBinder.Bind(Parse("""
    struct Packet { public tag: Tag }
    enum Tag { Zero, Minimum = -2147483648, Next, Alias = -2147483647, Maximum = 2147483647 }
    fn main() {}
    """));
var valueTypesImage = KernIlEmitter.Emit(valueTypes, "ValueTypesTest");
var valueTypesAssembly = System.Reflection.Assembly.Load(valueTypesImage.ToArray());
var packetType = valueTypesAssembly.GetType("Packet", throwOnError: true)!;
var tagType = valueTypesAssembly.GetType("Tag", throwOnError: true)!;
Equal(typeof(ValueType), packetType.BaseType);
Equal(typeof(int), Enum.GetUnderlyingType(tagType));
Equal(tagType, packetType.GetField("tag")!.FieldType);
Equal(0, tagType.GetField("Zero")!.GetRawConstantValue());
Equal(int.MinValue, tagType.GetField("Minimum")!.GetRawConstantValue());
Equal(int.MinValue + 1, tagType.GetField("Next")!.GetRawConstantValue());
Equal(int.MinValue + 1, tagType.GetField("Alias")!.GetRawConstantValue());
Equal(int.MaxValue, tagType.GetField("Maximum")!.GetRawConstantValue());
Console.WriteLine("CLR value type metadata checks passed.");

var arrayProgram = KernBinder.Bind(Parse("""
    fn main() {}
    fn make(n: Int32): i64[][] { return new i64[n][] }
    fn read(items: i64[], index: i64): i64 { return items[index] }
    fn write(items: i64[], index: i64) { items[index] = 42 }
    """));
var arrayImage = KernIlEmitter.Emit(arrayProgram, "ArrayTest");
var arrayMethods = System.Reflection.Assembly.Load(arrayImage.ToArray()).EntryPoint!.DeclaringType!;
var make = arrayMethods.GetMethod("make")!;
var readArray = arrayMethods.GetMethod("read")!;
var writeArray = arrayMethods.GetMethod("write")!;
Equal(typeof(long[][]), make.ReturnType);
Equal(2, ((long[][])make.Invoke(null, [2])!).Length);
Equal(typeof(long[]), readArray.GetParameters()[0].ParameterType);
ExpectInvocationError<OverflowException>(make, [-1]);
ExpectInvocationError<IndexOutOfRangeException>(readArray, [Array.Empty<long>(), 0L]);
ExpectInvocationError<IndexOutOfRangeException>(readArray, [new long[1], -1L]);
ExpectInvocationError<IndexOutOfRangeException>(writeArray, [new long[1], 1L]);
ExpectInvocationError<OverflowException>(writeArray, [new long[1], 4294967296L]);
Console.WriteLine("CLR array signature and bounds checks passed.");

var interfaceProgram = KernBinder.Bind(Parse("""
    interface Empty {}
    interface I { fn get(): i64; }
    enum State { Ready }
    class C: I, Empty { public fn get(): i64 { return 42 } }
    fn makeContract(): I { return new C() }
    fn main() {}
    """));
var interfaceImage = KernIlEmitter.Emit(interfaceProgram, "InterfaceTest");
var interfaceAssembly = System.Reflection.Assembly.Load(interfaceImage.ToArray());
var contractType = interfaceAssembly.GetType("I", throwOnError: true)!;
var contractMethod = contractType.GetMethod("get")!;
var factory = interfaceAssembly.EntryPoint!.DeclaringType!.GetMethod("makeContract")!;
Equal(true, contractType.IsInterface);
Equal(true, contractMethod.IsAbstract);
Equal(contractType, factory.ReturnType);
Equal(42L, contractMethod.Invoke(factory.Invoke(null, null), null));
ExpectBindingError("interface I { fn get(): i64; } class A: I {} fn main() {}",
    "1:38: Type 'A' does not implement 'I.get'.");
ExpectBindingError("interface I { fn get(): i64; } class A: I { fn get(): i64 { return 1 } } fn main() {}",
    "1:48: Method 'A.get' must be public and match 'I.get'.");
ExpectBindingError("interface I { fn get(): i64; } struct S: I { public fn get(): Int32 { return 1 } } fn main() {}",
    "1:56: Method 'S.get' must be public and match 'I.get'.");
ExpectBindingError("interface I { fn get(): i64; } class A { public fn get(): i64 { return 1 } } fn main() { var x: I = new A() }",
    "1:94: Variable 'x' requires I, found A.");
ExpectBindingError("interface I {} class A: I, I {} fn main() {}", "1:28: Duplicate interface 'I' on 'A'.");
ExpectBindingError("interface I {} fn main() { new I() }", "1:32: Cannot instantiate interface 'I'.");
Console.WriteLine("CLR interface metadata, dispatch and binding checks passed.");

ExpectBindingError("class A { public override fn f() {} } fn main() {}",
    "1:30: Method 'A.f' has no virtual base method to override.");
ExpectBindingError("interface I { fn f(); } class A: I { public fn f() {} } class B: A { public override fn f() {} } fn main() {}",
    "1:89: Method 'B.f' has no virtual base method to override.");
ExpectBindingError("class A { public virtual fn f(a: i64): i64 { return a } } class B: A { public override fn f(a: Int32): i64 { return 1 } } fn main() {}",
    "1:91: Override 'B.f' must keep the signature and visibility of 'A.f'.");
ExpectBindingError("class A { protected virtual fn f() {} } class B: A { public override fn f() {} } fn main() {}",
    "1:73: Override 'B.f' must keep the signature and visibility of 'A.f'.");
ExpectBindingError("class A { virtual fn f() {} } fn main() {}",
    "1:22: 'virtual' requires a public or protected class method.");
ExpectBindingError("struct S { public virtual fn f() {} } fn main() {}",
    "1:30: 'virtual' requires a public or protected class method.");
Console.WriteLine("Virtual override binding checks passed.");

ExpectBindingError("fn main() { var s = \"x\" s.Length = 0 }",
    "1:27: CLR property 'System.String.Length' is read-only.");
ExpectBindingError("fn main() { var s = \"x\" s[0] = 'y' }",
    "1:26: CLR indexer on 'System.String' is read-only.");
ExpectBindingError("fn main() { var s = \"x\" print(s[false]) }",
    "1:32: No supported CLR indexer on 'System.String' accepts Boolean.");
ExpectBindingError("fn main() { System.Environment.ExitCode = true }",
    "1:32: CLR member 'ExitCode' requires Int32, found Boolean.");
// System.Console.Out returns System.IO.TextWriter, now imported as an external CLR class.
var consoleOutProgram = KernBinder.Bind(Parse("fn main() { var x = System.Console.Out }"));
var consoleOutDecl = (BoundDeclaration)consoleOutProgram.EntryPoint!.Body.Single();
Equal(typeof(TextWriter).FullName, consoleOutDecl.Variable.Type.ClrType?.FullName);
var indexProgram = KernBinder.Bind(Parse("""
    fn main() {}
    fn at(text: string, index: Int32): char { return text[index] }
    """));
var indexImage = KernIlEmitter.Emit(indexProgram, "ClrIndexerTest");
var at = System.Reflection.Assembly.Load(indexImage.ToArray()).EntryPoint!.DeclaringType!.GetMethod("at")!;
Equal('x', at.Invoke(null, ["x", 0]));
ExpectInvocationError<IndexOutOfRangeException>(at, ["x", -1]);
ExpectInvocationError<IndexOutOfRangeException>(at, ["x", 1]);
Console.WriteLine("CLR property and indexer checks passed.");

// Issue #1: modules, namespaces, mutual imports, aliasing, ambiguity, and entry points.
var moduleA = Parse("""
    module Alpha
    import Beta
    class Item { public value: i32 init(v: i32) { self.value = v } }
    fn makeFromBeta(v: i32): Beta.Item { return new Beta.Item(v + 1) }
    fn shared(): i32 { return 10 }
    """);
var moduleB = Parse("""
    module Beta
    import Alpha
    class Item { public value: i32 init(v: i32) { self.value = v } }
    fn makeFromAlpha(v: i32): Alpha.Item { return new Alpha.Item(v + 2) }
    fn shared(): i32 { return 20 }
    """);
var moduleApp = Parse("""
    module App
    import Alpha
    import Beta as B
    fn run(): i32 {
        var a = Alpha.makeFromBeta(1)
        var b = B.makeFromAlpha(2)
        return a.value + b.value + Alpha.shared() + B.shared()
    }
    fn main() {}
    """);
var moduleProgram = KernBinder.BindUnits([moduleA, moduleB, moduleApp], library: false);
var moduleImage = KernIlEmitter.Emit(moduleProgram, "ModulesTest");
var moduleAsm = System.Reflection.Assembly.Load(moduleImage.ToArray());
var alphaItemType = moduleAsm.GetType("Alpha.Item", throwOnError: true)!;
var betaItemType = moduleAsm.GetType("Beta.Item", throwOnError: true)!;
if (alphaItemType == betaItemType)
    throw new InvalidOperationException("Expected distinct CLR types for Alpha.Item and Beta.Item.");
var appModuleType = moduleAsm.GetType("App.Module", throwOnError: true)!;
Equal(36, appModuleType.GetMethod("run")!.Invoke(null, null));

ExpectMultiBindingError([moduleA, moduleB, Parse("module App\nimport Alpha\nimport Beta\nfn main() { var x = new Item(1) }")],
    "4:25: Ambiguous type 'Item' imported from modules 'Alpha' and 'Beta'.");
ExpectMultiBindingError([moduleA, moduleB, Parse("module App\nimport Alpha\nimport Beta\nfn main() { print(shared()) }")],
    "4:19: Ambiguous function 'shared' imported from modules 'Alpha' and 'Beta'.");
ExpectMultiBindingError([Parse("module A\nfn main() {}"), Parse("module B\nfn main() {}")],
    "2:4: Multiple entry points 'main' found in modules 'A' and 'B'.");
ExpectMultiBindingError([Parse("module A\nimport Missing.Module\nfn main() {}")],
    "2:1: Unknown module or namespace 'Missing.Module'.");
// LQ-Q13: aliased Kern imports must not leak unqualified types, functions, or extensions.
var helperModule = Parse("module Helper.Math\nclass Hidden {}\nfn secret(): i32 { return 7 }\nfn (self: i32) plusOne(): i32 { return self + 1 }");
var aliasedOk = KernBinder.BindUnits([helperModule, Parse("module Use\nimport Helper.Math as H\nfn main() { var x = H.secret() var h = new H.Hidden() }")], library: false);
if (aliasedOk.Modules.Count != 2)
    throw new InvalidOperationException("Expected aliased module import to bind cleanly.");
ExpectMultiBindingError([helperModule, Parse("module Use\nimport Helper.Math as H\nfn main() { print(secret()) }")],
    "3:19: Unknown function 'secret'.");
ExpectMultiBindingError([helperModule, Parse("module Use\nimport Helper.Math as H\nfn main() { var h = new Hidden() }")],
    "3:25: Unknown Kern class 'Hidden'.");
ExpectMultiBindingError([helperModule, Parse("module Use\nimport Helper.Math as H\nfn main() { var x = 1 print(x.plusOne()) }")],
    "3:29: No supported instance .NET overload for 'System.Int64.plusOne' matches the argument types.");
Console.WriteLine("Module and import checks passed.");

// Phase 0: assembly-level NullableContextAttribute check.
{
    var dynAsmName = new System.Reflection.AssemblyName("NullableContextAsmTest");
    var asmBuilder = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(dynAsmName, System.Reflection.Emit.AssemblyBuilderAccess.Run);
    var targetMod = asmBuilder.DefineDynamicModule("TargetMod");
    var attrType = targetMod.DefineType(
        "System.Runtime.CompilerServices.NullableContextAttribute",
        System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Sealed, typeof(Attribute));
    var attrCtorBuilder = attrType.DefineConstructor(System.Reflection.MethodAttributes.Public, System.Reflection.CallingConventions.Standard, [typeof(byte)]);
    var attrIl = attrCtorBuilder.GetILGenerator();
    attrIl.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
    attrIl.Emit(System.Reflection.Emit.OpCodes.Call, typeof(Attribute).GetConstructor(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, Type.EmptyTypes)!);
    attrIl.Emit(System.Reflection.Emit.OpCodes.Ret);
    var createdAttrType = attrType.CreateType()!;
    var createdCtor = createdAttrType.GetConstructor([typeof(byte)])!;
    asmBuilder.SetCustomAttribute(new System.Reflection.Emit.CustomAttributeBuilder(createdCtor, [(byte)1]));
    var targetType = targetMod.DefineType("Api", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Class);
    var targetMethod = targetType.DefineMethod("Get", System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static, typeof(string), Type.EmptyTypes);
    var mIl = targetMethod.GetILGenerator();
    mIl.Emit(System.Reflection.Emit.OpCodes.Ldstr, "ok");
    mIl.Emit(System.Reflection.Emit.OpCodes.Ret);
    var api = targetType.CreateType()!;
    var getMethod = api.GetMethod("Get")!;
    var isNullable = (bool)typeof(KernBinder).Assembly
        .GetType("Kern.Compiler.NullableMetadata", throwOnError: true)!
        .GetMethod("IsReturnNullable", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!
        .Invoke(null, [getMethod])!;
    Equal(false, isNullable);
    Console.WriteLine("Assembly-level NullableContextAttribute check passed.");
}

// Issue #3: checked arithmetic overflow, unary negation overflow, explicit numeric & null checks.
var overflowProgram = KernBinder.Bind(Parse("""
    fn main() {}
    fn addI32(a: i32, b: i32): i32 { return a + b }
    fn mulU8(a: u8, b: u8): u8 { return a * b }
    fn negI8(a: i8): i8 { return -a }
    fn narrowToU8(a: i32): u8 { return a as u8 }
    fn forceNonNull(s: string?): string { return s as string }
    fn unwrapInt(n: i32?): i32 { return n as i32 }
    """));
var overflowImage = KernIlEmitter.Emit(overflowProgram, "OverflowTest");
var overflowMethods = System.Reflection.Assembly.Load(overflowImage.ToArray()).EntryPoint!.DeclaringType!;
ExpectInvocationError<OverflowException>(overflowMethods.GetMethod("addI32")!, [int.MaxValue, 1]);
ExpectInvocationError<OverflowException>(overflowMethods.GetMethod("mulU8")!, [(byte)20, (byte)20]);
ExpectInvocationError<OverflowException>(overflowMethods.GetMethod("negI8")!, [sbyte.MinValue]);
ExpectInvocationError<OverflowException>(overflowMethods.GetMethod("narrowToU8")!, [-1]);
ExpectInvocationError<OverflowException>(overflowMethods.GetMethod("narrowToU8")!, [256]);
ExpectInvocationError<NullReferenceException>(overflowMethods.GetMethod("forceNonNull")!, [null]);
ExpectInvocationError<InvalidOperationException>(overflowMethods.GetMethod("unwrapInt")!, [null]);
Equal(42, overflowMethods.GetMethod("unwrapInt")!.Invoke(null, [42]));
Console.WriteLine("Checked arithmetic and null-check runtime checks passed.");

static void ExpectInvocationError<T>(System.Reflection.MethodInfo method, object?[] arguments) where T : Exception
{
    try
    {
        method.Invoke(null, arguments);
    }
    catch (System.Reflection.TargetInvocationException error) when (error.InnerException is T)
    {
        return;
    }
    throw new InvalidOperationException($"Expected {typeof(T).Name} from {method.Name}.");
}

static CompilationUnitSyntax Parse(string source)
{
    using var reader = new StringReader(source);
    return new KernParser(new KernLexer(reader)).Parse();
}

static void ExpectError(string source, int line, int column, string message)
{
    try
    {
        Parse(source);
    }
    catch (ParseException error)
    {
        Equal(new SourcePosition(line, column), error.Position);
        Equal($"{line}:{column}: {message}", error.Message);
        return;
    }

    throw new InvalidOperationException($"Expected a parse error for {source}.");
}

static void ExpectBindingError(string source, string message)
{
    var syntax = Parse(source);
    try
    {
        KernBinder.Bind(syntax);
    }
    catch (CompilationException error)
    {
        Equal(message, error.Message);
        return;
    }

    throw new InvalidOperationException($"Expected a binding error for {source}.");
}

static void ExpectMultiBindingError(IReadOnlyList<CompilationUnitSyntax> units, string message)
{
    try
    {
        KernBinder.BindUnits(units, library: false);
    }
    catch (CompilationException error)
    {
        Equal(message, error.Message);
        return;
    }

    throw new InvalidOperationException($"Expected a binding error: {message}");
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}
