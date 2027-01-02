namespace ValueTaskBench

open System
open System.IO
open System.IO.Pipelines
open System.Linq
open System.Runtime.CompilerServices
open System.Threading
open System.Threading.Tasks
open CSharpControl
open ValueTaskBench.RuntimeAsync
open ValueTaskBench.RuntimeAsync.BuilderExtensions

// How a function returns the result of a computation expression:
//   task      - `task { }`, returns `Task<int>`
//   wrapped   - `task { } |> ValueTask<int>` in one function
//   split     - `task { }` in one function, and a second function that wraps its `Task<int>` in a `ValueTask<int>`
//   valueTask - `valueTask { }`, returns `ValueTask<int>`
//
// `NoInlining` keeps the calls in the IL. The F# 11.0.1xx compiler also needs it: without it, the compiler
// inlines each runtime-async function and can fail with FS1118 (fixed for 11.0.200 in dotnet/fsharp#21187).
// The `split` functions do not have it, because the JIT compiler makes no tail call from a `NoInlining` method.

/// What a library declares. Each member does the same work.
type IStore =
    abstract Task: gate: Gate * key: int -> Task<int>
    abstract Wrapped: gate: Gate * key: int -> ValueTask<int>
    abstract Split: gate: Gate * key: int -> ValueTask<int>
    abstract ValueTask: gate: Gate * key: int -> ValueTask<int>

/// The code that the benchmarks compare. All builders in this module are runtime-async builders.
module Callee =
    open ValueTaskBench.RuntimeAsync.TaskExpressions

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let viaTask (gate: Gate) (key: int) : Task<int> =
        task {
            let! value = gate.Next()
            return value + key
        }

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let viaValueTask (gate: Gate) (key: int) : ValueTask<int> =
        valueTask {
            let! value = gate.Next()
            return value + key
        }

    [<Sealed>]
    type Store() =
        interface IStore with
            member _.Task(gate, key) =
                task {
                    let! value = gate.Next()
                    return value + key
                }

            member _.Wrapped(gate, key) =
                task {
                    let! value = gate.Next()
                    return value + key
                }
                |> ValueTask<int>

            member _.Split(gate, key) = ValueTask<int>(viaTask gate key)

            member _.ValueTask(gate, key) =
                valueTask {
                    let! value = gate.Next()
                    return value + key
                }

    /// Function values.
    let taskFunction (gate: Gate) =
        fun (key: int) ->
            task {
                let! value = gate.Next()
                return value + key
            }

    let valueTaskFunction (gate: Gate) =
        fun (key: int) ->
            valueTask {
                let! value = gate.Next()
                return value + key
            }

    let taskOfUnitFunction (gate: Gate) =
        fun (_: int) ->
            task {
                let! _ = gate.Next()
                return ()
            }

    let valueTaskOfUnitFunction (gate: Gate) =
        fun (_: int) ->
            valueTask {
                let! _ = gate.Next()
                return ()
            }

    /// A cache has 99 of 100 keys. Only the other key needs the asynchronous operation.
    let private cached = Array.init Control.Awaits (fun key -> if key = 0 then ValueNone else ValueSome(Gate.Value + key))

    let cachedTaskFunction (gate: Gate) =
        fun (key: int) ->
            task {
                match cached[key] with
                | ValueSome value -> return value
                | ValueNone ->
                    let! value = gate.Next()
                    return value + key
            }

    let cachedValueTaskFunction (gate: Gate) =
        fun (key: int) ->
            valueTask {
                match cached[key] with
                | ValueSome value -> return value
                | ValueNone ->
                    let! value = gate.Next()
                    return value + key
            }

    /// Callbacks of `AsyncEnumerable.Select`.
    let wrappedCallback (gate: Gate) =
        Func<int, CancellationToken, ValueTask<int>>(fun key _ ->
            task {
                let! value = gate.Next()
                return value + key
            }
            |> ValueTask<int>)

    let splitCallback (gate: Gate) =
        Func<int, CancellationToken, ValueTask<int>>(fun key _ -> ValueTask<int>(viaTask gate key))

    /// The compiler puts a computation expression in the lambda of a delegate into one more closure.
    let valueTaskCallback (gate: Gate) =
        Func<int, CancellationToken, ValueTask<int>>(fun key _ ->
            valueTask {
                let! value = gate.Next()
                return value + key
            })

    let splitValueTaskCallback (gate: Gate) =
        Func<int, CancellationToken, ValueTask<int>>(fun key _ -> viaValueTask gate key)

/// Callers that are runtime-async methods. Each one awaits the callee `Control.Awaits` times.
module RuntimeCaller =
    open ValueTaskBench.RuntimeAsync.TaskExpressions

    let inline awaitTasks ([<InlineIfLambda>] call: int -> Task<int>) : Task<int> =
        task {
            let mutable sum = 0
            let mutable key = 0

            while key < Control.Awaits do
                let! value = call key
                sum <- sum + value
                key <- key + 1

            return sum
        }

    let inline awaitValueTasks ([<InlineIfLambda>] call: int -> ValueTask<int>) : Task<int> =
        task {
            let mutable sum = 0
            let mutable key = 0

            while key < Control.Awaits do
                let! value = call key
                sum <- sum + value
                key <- key + 1

            return sum
        }

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let directTask gate = awaitTasks (fun key -> Callee.viaTask gate key)

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let directValueTask gate = awaitValueTasks (fun key -> Callee.viaValueTask gate key)

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let interfaceTask (store: IStore) gate = awaitTasks (fun key -> store.Task(gate, key))

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let interfaceWrapped (store: IStore) gate = awaitValueTasks (fun key -> store.Wrapped(gate, key))

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let interfaceSplit (store: IStore) gate = awaitValueTasks (fun key -> store.Split(gate, key))

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let interfaceValueTask (store: IStore) gate = awaitValueTasks (fun key -> store.ValueTask(gate, key))

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let functionTask (call: int -> Task<int>) = awaitTasks (fun key -> call key)

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let functionValueTask (call: int -> ValueTask<int>) = awaitValueTasks (fun key -> call key)

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let functionTaskOfUnit (call: int -> Task<unit>) : Task<int> =
        task {
            let mutable sum = 0
            let mutable key = 0

            while key < Control.Awaits do
                do! call key
                sum <- sum + Gate.Value
                key <- key + 1

            return sum
        }

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let functionValueTaskOfUnit (call: int -> ValueTask<unit>) : Task<int> =
        task {
            let mutable sum = 0
            let mutable key = 0

            while key < Control.Awaits do
                do! call key
                sum <- sum + Gate.Value
                key <- key + 1

            return sum
        }

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let delegateTask (call: Func<int, Task<int>>) = awaitTasks (fun key -> call.Invoke key)

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let delegateValueTask (call: Func<int, ValueTask<int>>) = awaitValueTasks (fun key -> call.Invoke key)

/// Callers that are state machines: `task` of FSharp.Core 11, and each library that is not compiled for runtime async.
module StateMachineCaller =
    let inline awaitTasks ([<InlineIfLambda>] call: int -> Task<int>) : Task<int> =
        task {
            let mutable sum = 0
            let mutable key = 0

            while key < Control.Awaits do
                let! value = call key
                sum <- sum + value
                key <- key + 1

            return sum
        }

    let inline awaitValueTasks ([<InlineIfLambda>] call: int -> ValueTask<int>) : Task<int> =
        task {
            let mutable sum = 0
            let mutable key = 0

            while key < Control.Awaits do
                let! value = call key
                sum <- sum + value
                key <- key + 1

            return sum
        }

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let interfaceTask (store: IStore) gate = awaitTasks (fun key -> store.Task(gate, key))

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let interfaceWrapped (store: IStore) gate = awaitValueTasks (fun key -> store.Wrapped(gate, key))

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let interfaceSplit (store: IStore) gate = awaitValueTasks (fun key -> store.Split(gate, key))

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let interfaceValueTask (store: IStore) gate = awaitValueTasks (fun key -> store.ValueTask(gate, key))

/// `Stream.ReadAsync` must return a `ValueTask<int>`. The callers are in .NET itself.
module Streams =
    open ValueTaskBench.RuntimeAsync.TaskExpressions

    [<AbstractClass>]
    type ReadOnlyStream() =
        inherit Stream()
        override _.CanRead = true
        override _.CanSeek = false
        override _.CanWrite = false
        override _.Length = raise (NotSupportedException())

        override _.Position
            with get () = raise (NotSupportedException())
            and set _ = raise (NotSupportedException())

        override _.Flush() = ()
        override _.Read(_: byte[], _: int, _: int) : int = raise (NotSupportedException())
        override _.Seek(_, _) = raise (NotSupportedException())
        override _.SetLength _ = raise (NotSupportedException())
        override _.Write(_: byte[], _: int, _: int) : unit = raise (NotSupportedException())

    /// Gives `Control.Awaits` blocks of `Gate.Value` bytes. It allocates nothing.
    [<Sealed>]
    type Source(gate: Gate) =
        inherit ReadOnlyStream()
        let mutable left = Control.Awaits

        member _.Rewind() = left <- Control.Awaits

        override _.ReadAsync(_: Memory<byte>, _: CancellationToken) : ValueTask<int> =
            if left = 0 then
                ValueTask<int> 0
            else
                left <- left - 1
                gate.Next()

    /// Counts the bytes that go through it, for example to show progress.
    [<AbstractClass>]
    type CountingStream() =
        inherit ReadOnlyStream()
        let mutable total = 0
        member _.Total = total
        member _.Reset() = total <- 0
        member _.Add(read: int) = total <- total + read

    [<Sealed>]
    type Wrapped(inner: Stream) =
        inherit CountingStream()

        override this.ReadAsync(buffer: Memory<byte>, cancellationToken: CancellationToken) : ValueTask<int> =
            task {
                let! read = inner.ReadAsync(buffer, cancellationToken)
                this.Add read
                return read
            }
            |> ValueTask<int>

    [<Sealed>]
    type Split(inner: Stream) =
        inherit CountingStream()

        member private this.ReadCore(buffer: Memory<byte>, cancellationToken: CancellationToken) : Task<int> =
            task {
                let! read = inner.ReadAsync(buffer, cancellationToken)
                this.Add read
                return read
            }

        override this.ReadAsync(buffer: Memory<byte>, cancellationToken: CancellationToken) : ValueTask<int> =
            ValueTask<int>(this.ReadCore(buffer, cancellationToken))

    [<Sealed>]
    type ViaValueTask(inner: Stream) =
        inherit CountingStream()

        override this.ReadAsync(buffer: Memory<byte>, cancellationToken: CancellationToken) : ValueTask<int> =
            valueTask {
                let! read = inner.ReadAsync(buffer, cancellationToken)
                this.Add read
                return read
            }

    /// `Stream.CopyToAsync` of System.Private.CoreLib calls `ReadAsync`. It is a runtime-async method in .NET 11.
    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let copy (source: Source) (stream: CountingStream) : Task<int> =
        task {
            source.Rewind()
            stream.Reset()
            do! stream.CopyToAsync(Stream.Null, 4096)
            return stream.Total
        }

    /// `PipeReader.ReadAsync` of System.IO.Pipelines calls `ReadAsync`. It is a state machine in .NET 11.
    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let readPipe (source: Source) (stream: CountingStream) : Task<int> =
        task {
            source.Rewind()
            stream.Reset()
            let reader = PipeReader.Create stream
            let mutable completed = false

            while not completed do
                let! result = reader.ReadAsync()
                completed <- result.IsCompleted
                reader.AdvanceTo result.Buffer.End

            reader.Complete()
            return stream.Total
        }

/// One line of the results: the same work, returned in different ways.
type Scenario =
    {
        Name: string
        Variants: struct (string * Func<Gate, Task<int>>) list
    }

module Scenarios =
    let private scenario name variants =
        {
            Name = name
            Variants = variants |> List.map (fun (label, start: Gate -> Task<int>) -> struct (label, Func<_, _> start))
        }

    let all (gate: Gate) =
        let store: IStore = Callee.Store()
        let taskFunction = Callee.taskFunction gate
        let valueTaskFunction = Callee.valueTaskFunction gate
        let taskOfUnitFunction = Callee.taskOfUnitFunction gate
        let valueTaskOfUnitFunction = Callee.valueTaskOfUnitFunction gate
        let cachedTaskFunction = Callee.cachedTaskFunction gate
        let cachedValueTaskFunction = Callee.cachedValueTaskFunction gate
        let taskDelegate = Func<int, Task<int>>(fun key -> Callee.viaTask gate key)
        let valueTaskDelegate = Func<int, ValueTask<int>>(fun key -> Callee.viaValueTask gate key)
        let controlTaskDelegate = Func<Gate, int, Task<int>>(fun gate key -> Control.AsTask(gate, key))
        let controlValueTaskDelegate = Func<Gate, int, ValueTask<int>>(fun gate key -> Control.AsValueTask(gate, key))

        let source = new Streams.Source(gate)
        let wrappedStream = new Streams.Wrapped(source)
        let splitStream = new Streams.Split(source)
        let valueTaskStream = new Streams.ViaValueTask(source)

        let select (callback: Func<int, CancellationToken, ValueTask<int>>) =
            fun (_: Gate) -> AsyncEnumerable.Range(0, Control.Awaits).Select(callback).SumAsync().AsTask()

        [
            scenario "runtime-async caller, direct call" [
                "task", RuntimeCaller.directTask
                "valueTask", RuntimeCaller.directValueTask
            ]
            scenario "runtime-async caller, interface" [
                "task", RuntimeCaller.interfaceTask store
                "wrapped", RuntimeCaller.interfaceWrapped store
                "split", RuntimeCaller.interfaceSplit store
                "valueTask", RuntimeCaller.interfaceValueTask store
            ]
            scenario "runtime-async caller, function value" [
                "task", (fun _ -> RuntimeCaller.functionTask taskFunction)
                "valueTask", (fun _ -> RuntimeCaller.functionValueTask valueTaskFunction)
            ]
            scenario "  99 of 100 keys are in the cache" [
                "task", (fun _ -> RuntimeCaller.functionTask cachedTaskFunction)
                "valueTask", (fun _ -> RuntimeCaller.functionValueTask cachedValueTaskFunction)
            ]
            scenario "  the result is unit" [
                "task", (fun _ -> RuntimeCaller.functionTaskOfUnit taskOfUnitFunction)
                "valueTask", (fun _ -> RuntimeCaller.functionValueTaskOfUnit valueTaskOfUnitFunction)
            ]
            scenario "runtime-async caller, delegate" [
                "task", (fun _ -> RuntimeCaller.delegateTask taskDelegate)
                "valueTask", (fun _ -> RuntimeCaller.delegateValueTask valueTaskDelegate)
            ]
            scenario "state-machine caller, interface" [
                "task", StateMachineCaller.interfaceTask store
                "wrapped", StateMachineCaller.interfaceWrapped store
                "split", StateMachineCaller.interfaceSplit store
                "valueTask", StateMachineCaller.interfaceValueTask store
            ]
            scenario "Stream.CopyToAsync reads an F# stream" [
                "wrapped", (fun _ -> Streams.copy source wrappedStream)
                "split", (fun _ -> Streams.copy source splitStream)
                "valueTask", (fun _ -> Streams.copy source valueTaskStream)
            ]
            scenario "PipeReader.ReadAsync reads an F# stream" [
                "wrapped", (fun _ -> Streams.readPipe source wrappedStream)
                "split", (fun _ -> Streams.readPipe source splitStream)
                "valueTask", (fun _ -> Streams.readPipe source valueTaskStream)
            ]
            scenario "AsyncEnumerable.Select callback" [
                "wrapped", select (Callee.wrappedCallback gate)
                "valueTask", select (Callee.valueTaskCallback gate)
            ]
            scenario "  the callback calls a function" [
                "split", select (Callee.splitCallback gate)
                "valueTask", select (Callee.splitValueTaskCallback gate)
            ]
            scenario "C# runtime-async caller, direct call" [
                "task", Control.DirectTask
                "valueTask", Control.DirectValueTask
            ]
            scenario "C# runtime-async caller, delegate" [
                "task", (fun gate -> Control.DelegateTask(gate, controlTaskDelegate))
                "valueTask", (fun gate -> Control.DelegateValueTask(gate, controlValueTaskDelegate))
            ]
        ]
