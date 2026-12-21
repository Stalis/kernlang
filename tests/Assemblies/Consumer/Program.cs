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

System.Console.WriteLine("C# → Kern → C# passed.");
return 0;
