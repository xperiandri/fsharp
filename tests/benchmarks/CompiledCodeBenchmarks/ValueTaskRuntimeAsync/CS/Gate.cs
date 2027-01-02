using System.Threading.Tasks.Sources;

namespace CSharpControl;

/// <summary>
/// The asynchronous operation below each callee. It completes at once, or it suspends until <see cref="Release"/>.
/// The suspension allocates nothing, and <see cref="Release"/> runs the continuation on the calling thread.
/// Thus each allocated byte comes from the code that the benchmarks compare.
/// </summary>
public sealed class Gate(bool suspends) : IValueTaskSource<int>
{
    // `Task` has no cached instance for this result.
    public const int Value = 1000;

    private ManualResetValueTaskSourceCore<int> core;

    public bool Suspends => suspends;

    public ValueTask<int> Next()
    {
        if (!suspends)
            return new ValueTask<int>(Value);

        core.Reset();
        return new ValueTask<int>(this, core.Version);
    }

    public void Release() => core.SetResult(Value);

    /// <summary>Starts an operation and resumes it on this thread until it completes.</summary>
    public int Run(Func<Gate, Task<int>> start)
    {
        var running = start(this);

        while (!running.IsCompleted)
            Release();

        return running.GetAwaiter().GetResult();
    }

    int IValueTaskSource<int>.GetResult(short token) => core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => core.GetStatus(token);

    void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        core.OnCompleted(continuation, state, token, flags);
}
