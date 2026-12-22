using System;
using System.Linq;
using System.Reflection;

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

System.Console.WriteLine("C# → Kern → C# passed.");
return 0;
