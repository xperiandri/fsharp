using System.Runtime.CompilerServices;

namespace CSharpControl;

/// <summary>The same callees and callers in C#, compiled with runtime-async=on.</summary>
public static class Control
{
    public const int Awaits = 100;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<int> AsTask(Gate gate, int key) => await gate.Next() + key;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async ValueTask<int> AsValueTask(Gate gate, int key) => await gate.Next() + key;

    public static async Task<int> DirectTask(Gate gate)
    {
        var sum = 0;
        for (var i = 0; i < Awaits; i++)
            sum += await AsTask(gate, i);
        return sum;
    }

    public static async Task<int> DirectValueTask(Gate gate)
    {
        var sum = 0;
        for (var i = 0; i < Awaits; i++)
            sum += await AsValueTask(gate, i);
        return sum;
    }

    public static async Task<int> DelegateTask(Gate gate, Func<Gate, int, Task<int>> call)
    {
        var sum = 0;
        for (var i = 0; i < Awaits; i++)
            sum += await call(gate, i);
        return sum;
    }

    public static async Task<int> DelegateValueTask(Gate gate, Func<Gate, int, ValueTask<int>> call)
    {
        var sum = 0;
        for (var i = 0; i < Awaits; i++)
            sum += await call(gate, i);
        return sum;
    }
}
