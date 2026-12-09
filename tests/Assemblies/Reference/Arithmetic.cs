namespace Foreign;

public static class Arithmetic
{
    public static int Increment(int value) => value + 1;
    public static int Initial => 41;
    public static void RejectNegative(int value) => System.ArgumentOutOfRangeException.ThrowIfNegative(value);
}
