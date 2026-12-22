using System;
using System.Linq;
using System.Reflection;
using Kern;

var box = new Box { state = State.Ready };
if (typeof(Kern.Exports).Assembly.EntryPoint is not null ||
    Kern.Exports.answer() != 42 || new Counter().read() != (int)box.state)
    return 1;

if (Kern.Exports.doubleSum() != 42 ||
    Kern.Exports.boxTotal() != 42 ||
    Kern.Exports.pointSum() != 42 ||
    !Kern.Exports.isModeOn())
    return 2;

Foreign.IGreeter greeter = new KernGreeter();
if (greeter.Greet("CLR") != "Hello, CLR")
    return 3;

Foreign.WidgetBase widget = new KernWidget(30);
if (widget.Label() != "kern-widget" || widget.Compute(2) != 42)
    return 4;

if (Kern.Exports.nonNullText("ok") != "ok" ||
    Kern.Exports.maybeText(null) is not null ||
    Kern.Exports.maybeText("hi") != "hi" ||
    Kern.Exports.nullableInt(null) is not null ||
    Kern.Exports.nullableInt(42) != 42)
    return 5;

// Verify NullableAttribute emitted on Kern library methods.
var nonNullMethod = typeof(Kern.Exports).GetMethod("nonNullText")!;
var maybeMethod = typeof(Kern.Exports).GetMethod("maybeText")!;
static byte? GetNullableFlag(ICustomAttributeProvider provider)
{
    foreach (var attr in provider.GetCustomAttributes(false))
    {
        var type = attr.GetType();
        if (type.FullName == "System.Runtime.CompilerServices.NullableAttribute")
        {
            var flags = (byte[])type.GetField("NullableFlags")!.GetValue(attr)!;
            return flags[0];
        }
    }
    return null;
}

if (GetNullableFlag(nonNullMethod.ReturnParameter) != 1 ||
    GetNullableFlag(nonNullMethod.GetParameters()[0]) != 1 ||
    GetNullableFlag(maybeMethod.ReturnParameter) != 2 ||
    GetNullableFlag(maybeMethod.GetParameters()[0]) != 2)
    return 6;

// #4: C# consumes generic Box<Int32> from Kern DLL
var gbox = new GenericBox<int>(42);
if (gbox.get() != 42 || gbox.value != 42)
    return 7;

// #6: Delegates created in Kern called from C#, and vice versa
Func<int, int> fromKern = Kern.Exports.makeIncrementer();
if (fromKern(41) != 42)
    return 8;
if (Kern.Exports.callDelegate(x => x * 2, 21) != 42)
    return 9;

// #7: Kern calls CLR method with ref parameter
if (Kern.Exports.takeRefRoundtrip(41) != 42)
    return 10;

// #8: Verify ConstAttribute and IsReadOnlyAttribute emitted on struct const fn
var readMethod = typeof(ReadOnlyCounter).GetMethod("read")!;
var attrs = readMethod.GetCustomAttributes(false).Select(a => a.GetType().FullName).ToArray();
if (!attrs.Contains("Kern.Runtime.CompilerServices.ConstAttribute") ||
    !attrs.Contains("System.Runtime.CompilerServices.IsReadOnlyAttribute"))
    return 11;

// Phase 0 tests:
if (Kern.Exports.inferIdentityInt(42) != 42 || Kern.Exports.inferIdentityStr("hi") != "hi")
    return 12;

if (Kern.Exports.readReadonlyPoint(new Foreign.ReadonlyPoint(42)) != 42)
    return 13;

// ExtensionAttribute export check
var exportsTypeAttrs = typeof(Kern.Exports).GetCustomAttributes(false).Select(a => a.GetType().FullName).ToArray();
var plusTwoMethod = typeof(Kern.Exports).GetMethod("plusTwo")!;
var plusTwoAttrs = plusTwoMethod.GetCustomAttributes(false).Select(a => a.GetType().FullName).ToArray();
if (!exportsTypeAttrs.Contains("System.Runtime.CompilerServices.ExtensionAttribute") ||
    !plusTwoAttrs.Contains("System.Runtime.CompilerServices.ExtensionAttribute") ||
    40.plusTwo() != 42)
    return 14;

// ExtensionAttribute import check
if (Kern.Exports.callClrExtension("kern") != "kern!")
    return 15;

// LQ-B08: overloaded CLR interface & abstract base
Foreign.IOverloaded ovIface = new KernOverloaded();
if (ovIface.Format(7) != "7" || ovIface.Format("ok") != "s:ok")
    return 16;

Foreign.OverloadedBase ovBase = new KernOverloadedBase();
if (ovBase.Render(9) != "9" || ovBase.Render("ok") != "r:ok")
    return 17;

// LQ-B03: IntPtr & UIntPtr
if (Kern.Exports.intPtrRoundtrip(42) != 42 || Kern.Exports.uintPtrRoundtrip(99) != 99)
    return 18;

// LQ-Q04: primitives -> CLR interfaces (boxing)
if (Kern.Exports.compareIntViaInterface(42, 42) != 0 ||
    Kern.Exports.compareIntViaInterface(1, 2) >= 0 ||
    Kern.Exports.compareIntViaClrMethod(42, 42) != 0 ||
    Kern.Exports.formatIntViaInterface(7) != "007")
    return 19;

// Nullable<T> object methods
if (Kern.Exports.nullableToString(null) != "" ||
    Kern.Exports.nullableToString(42) != "42" ||
    Kern.Exports.nullableGetHashCode(null) != 0 ||
    Kern.Exports.nullableGetHashCode(42) != 42.GetHashCode() ||
    !Kern.Exports.nullableEquals(null, null) ||
    Kern.Exports.nullableEquals(null, 42) ||
    !Kern.Exports.nullableEquals(42, 42) ||
    Kern.Exports.nullableEquals(42, 99))
    return 20;

// LQ-B01: overloaded constructors & methods on generic TypeSpec
if (Kern.Exports.testOverloadBox() != "1hii:2s:x")
    return 21;

// LQ-B04: generic array T[] satisfies class constraint
if (!Kern.Exports.testGenericArrayClassConstraint())
    return 22;

// LQ-B05: f32 / i8 / u8 remainder
if (Math.Abs(Kern.Exports.remF32(5.5f, 2.0f) - 1.5f) > 1e-6f ||
    Kern.Exports.remI8(10, 3) != 1 ||
    Kern.Exports.remU8(10, 3) != 1)
    return 23;

if (Kern.Exports.eventRoundtrip() != 1)
    return 24;

var sequence = new Foreign.TrackedSequence();
if (Kern.Exports.stopAfterFirst(sequence) != 41 || sequence.Disposals != 1)
    return 25;
Kern.Exports.breakAfterFirst(sequence);
if (sequence.Disposals != 2)
    return 26;
try
{
    Kern.Exports.failDuringLoop(sequence);
    return 27;
}
catch (FormatException)
{
    if (sequence.Disposals != 3)
        return 28;
}

if (Kern.Exports.clrCallShapes() != 36)
    return 29;

var values = new Values { count = 40 };
if (values[2] != 42 || ((Source<object>)values).get().ToString() != "ok")
    return 30;
values[2] = 40;
if (values.count != 42)
    return 31;
var matrix = new int[2, 3];
matrix[1, 2] = 41;
if (Kern.Exports.matrixValue(matrix) != 42 || matrix[1, 2] != 42)
    return 32;

System.Console.WriteLine("C# → Kern → C# passed.");
return 0;
