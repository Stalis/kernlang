var box = new Box { state = State.Ready };
if (typeof(Kern.Exports).Assembly.EntryPoint is not null ||
    Kern.Exports.answer() != 42 || new Counter().read() != (int)box.state)
    return 1;

System.Console.WriteLine("C# → Kern → C# passed.");
return 0;
