# `task { }` and `valueTask { }` with runtime async

These benchmarks show where a runtime-async `valueTask { }` costs less than a runtime-async `task { }`. They are for [fsharp/fslang-suggestions#1474](https://github.com/fsharp/fslang-suggestions/issues/1474).

The builders are a copy of the runtime-async builders in [dotnet/fsharp#20918](https://github.com/dotnet/fsharp/pull/20918), with an added `valueTask`. You need only an SDK of .NET 11. You do not need to build this repository.

#### Run the benchmarks

Do this in the folder of this file:

```pwsh
# The time and the allocated bytes of all scenarios. This takes less than a minute.
dotnet run -c Release

# BenchmarkDotNet, for the scenarios that you select.
dotnet run -c Release -- bdn --filter '*function value*'
```

To use a compiler that you built:

```pwsh
dotnet build -c Release --no-incremental -p:DotnetFscCompilerPath=<full path of fsc.dll>
dotnet run -c Release --no-build
```

#### What the benchmarks compare

One call awaits the same callee 100 times. The callee awaits one operation that allocates nothing. It returns the result in one of these ways:

| Name | Code of the callee |
|---|---|
| `task` | `task { }` |
| `wrapped` | `task { } \|> ValueTask<int>` in one function |
| `split` | `task { }` in one function, and a second function that wraps its `Task<int>` in a `ValueTask<int>` |
| `valueTask` | `valueTask { }` |

The C# rows are the control: the same code in C#, compiled with runtime async.

#### Results

.NET 11.0.1, x64, SDK 11.0.101. The allocated bytes are exact. The times are medians. Other programs ran on the computer, so compare the times only within a row.

The callee completes at once:

| | `task` | `wrapped` | `split` | `valueTask` |
|---|---|---|---|---|
| runtime-async caller, direct call | 920 ns / 72 B |  |  | 876 ns / 72 B |
| runtime-async caller, interface method | 856 ns / 72 B | 2,945 ns / 10,472 B | 833 ns / 72 B | 859 ns / 72 B |
| runtime-async caller, function value | 2,366 ns / 7,272 B |  |  | 1,480 ns / 72 B |
| the same, 99 of 100 keys are in the cache | 2,455 ns / 7,272 B |  |  | 1,794 ns / 72 B |
| the same, the result is `unit` | 1,362 ns / 72 B |  |  | 1,456 ns / 72 B |
| runtime-async caller, delegate | 2,389 ns / 7,272 B |  |  | 1,871 ns / 72 B |
| state-machine caller, interface method | 2,531 ns / 7,320 B | 3,586 ns / 10,520 B | 2,953 ns / 7,320 B | 1,918 ns / 120 B |
| `Stream.CopyToAsync` reads an F# stream |  | 5,126 ns / 12,120 B | 1,586 ns / 72 B | 1,400 ns / 72 B |
| `PipeReader.ReadAsync` reads an F# stream |  | 14,708 ns / 12,448 B | 13,538 ns / 7,600 B | 11,719 ns / 400 B |
| `AsyncEnumerable.Select` callback |  | 10,425 ns / 10,792 B |  | 9,086 ns / 3,592 B |
| the same, the callback calls a function |  |  | 8,405 ns / 7,592 B | 6,773 ns / 392 B |
| C# runtime-async caller, direct call | 872 ns / 72 B |  |  | 914 ns / 72 B |
| C# runtime-async caller, delegate | 2,410 ns / 7,272 B |  |  | 1,748 ns / 72 B |

The callee suspends:

| | `task` | `wrapped` | `split` | `valueTask` |
|---|---|---|---|---|
| runtime-async caller, direct call | 14,640 ns / 6,608 B |  |  | 14,586 ns / 6,608 B |
| runtime-async caller, interface method | 16,600 ns / 6,616 B | 29,271 ns / 23,432 B | 16,579 ns / 6,616 B | 16,436 ns / 6,616 B |
| runtime-async caller, function value | 27,400 ns / 19,400 B |  |  | 27,960 ns / 19,400 B |
| the same, 99 of 100 keys are in the cache | 2,652 ns / 7,520 B |  |  | 1,998 ns / 392 B |
| the same, the result is `unit` | 28,457 ns / 19,400 B |  |  | 28,950 ns / 19,400 B |
| runtime-async caller, delegate | 25,129 ns / 19,400 B |  |  | 26,200 ns / 19,400 B |
| state-machine caller, interface method | 21,333 ns / 19,384 B | 22,657 ns / 23,392 B | 22,175 ns / 19,392 B | 22,100 ns / 19,392 B |
| `Stream.CopyToAsync` reads an F# stream |  | 29,086 ns / 25,176 B | 16,415 ns / 7,528 B | 15,525 ns / 7,528 B |
| `PipeReader.ReadAsync` reads an F# stream |  | 57,800 ns / 32,720 B | 54,967 ns / 27,872 B | 55,500 ns / 27,872 B |
| `AsyncEnumerable.Select` callback |  | 30,900 ns / 23,784 B |  | 30,800 ns / 23,784 B |
| the same, the callback calls a function |  |  | 38,580 ns / 19,784 B | 38,117 ns / 19,784 B |
| C# runtime-async caller, direct call | 16,927 ns / 6,608 B |  |  | 17,000 ns / 6,608 B |
| C# runtime-async caller, delegate | 30,150 ns / 19,408 B |  |  | 30,856 ns / 19,408 B |

#### Conclusions

- Direct call or interface method, runtime-async caller: `task` and `valueTask` cost the same. The runtime removes the `Task`.
- Function value or delegate: `task` allocates 72 B for each await that completes at once, and `valueTask` allocates nothing. The runtime cannot remove this `Task`, because `Invoke` returns a type parameter (see [runtime-async.md](../../../../docs/runtime-async.md)).
- State-machine caller: the difference is the same. Such callers are `task { }` of FSharp.Core and the .NET libraries that are not compiled for runtime async, for example System.IO.Pipelines in .NET 11.0.1.
- `wrapped` allocates a closure and a `Task` for each await, also for a runtime-async caller. `split` removes this cost, but only for a runtime-async caller.
- `valueTask` has no benefit over `task` if each await suspends. It also has no benefit if the result is `unit`, because .NET has a cached `Task` for it.
- In the `AsyncEnumerable.Select` row, the lambda of the delegate contains the computation expression. The compiler then makes one more closure of 32 B for each call. The next row does not have it.
