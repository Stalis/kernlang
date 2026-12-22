#nullable enable
using System;

namespace Foreign;

public static class Arithmetic
{
    static Arithmetic()
    {
        // Must NEVER run during Kern compilation.
        var marker = Environment.GetEnvironmentVariable("KERN_CTOR_MARKER");
        if (!string.IsNullOrEmpty(marker))
            System.IO.File.WriteAllText(marker, "EXECUTED");
    }

    public static int Increment(int value) => value + 1;
    public static int Initial => 41;
    public static void RejectNegative(int value) => ArgumentOutOfRangeException.ThrowIfNegative(value);
    public static string EchoNonNull(string value) => value;
    public static string? MaybeEcho(string? value) => value;
    public static int[] DoubleAll(int[] values)
    {
        var result = new int[values.Length];
        for (var i = 0; i < values.Length; i++)
            result[i] = values[i] * 2;
        return result;
    }

    // Unsupported signatures for diagnostics verification:
    public static void TakeRef(ref int value) => value++;
    public static T Identity<T>(T value) => value;
    public static T ConstrainedIdentity<T>(T value) where T : class => value;
    public static int CompareAny(IComparable a, object b) => a.CompareTo(b);
    public static void TakeSpan(Span<byte> data) { }
}

public static class StringExtensions
{
    public static string Exclaim(this string value) => value + "!";
}

public readonly struct ReadonlyPoint
{
    public readonly int X;
    public ReadonlyPoint(int x) { X = x; }
    public int GetX() => X;
}

public interface IOverloaded
{
    string Format(int value);
    string Format(string value);
}

public abstract class OverloadedBase
{
    public abstract string Render(int value);
    public abstract string Render(string value);
}

public interface IGreeter
{
    string Greet(string name);
}

public abstract class WidgetBase
{
    protected int Seed;
    protected WidgetBase(int seed) { Seed = seed; }
    public abstract string Label();
    public virtual int Compute(int value) => Seed + value;
}

public class CounterBox
{
    public int Count;
    public CounterBox(int initial) { Count = initial; }
    public int Value => Count;
    public int Add(int delta)
    {
        Count += delta;
        return Count;
    }
}

public struct ForeignPoint
{
    public int X;
    public int Y;
    public ForeignPoint(int x, int y) { X = x; Y = y; }
    public int Sum() => X + Y;
}

public enum ForeignMode
{
    Off = 0,
    On = 5,
}

public static class CallShapes
{
    public static int Calculate(int first, int second = 2) => first * 10 + second;
    public static void Fill(out int value) => value = 10;
    public static int Read(in int value) => value;
    public static int Count(params int[] values) => values.Length;
}

public sealed class Signals
{
    public event Action? Changed;
    public void Raise() => Changed?.Invoke();
}

public sealed class TrackedSequence : System.Collections.Generic.IEnumerable<int>
{
    public int Disposals { get; private set; }

    public System.Collections.Generic.IEnumerator<int> GetEnumerator()
    {
        try
        {
            yield return 41;
            yield return 42;
        }
        finally
        {
            Disposals++;
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

#nullable disable
public static class LegacyApi
{
    public static string Unannotated(string value) => value;
}
