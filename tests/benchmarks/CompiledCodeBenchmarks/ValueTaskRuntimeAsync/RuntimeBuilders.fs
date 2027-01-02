// The runtime-async `task` builder of dotnet/fsharp#20918 (src/FSharp.Core/runtimeasync.fs at b6bdf2d8336f).
// Changes to that file: another namespace, no `internal`, no `taskSeq`, and the added `ValueTaskBuilder`.

namespace ValueTaskBench.RuntimeAsync

open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open System.Threading.Tasks
open Microsoft.FSharp.Core
open Microsoft.FSharp.Core.CompilerServices
open Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers
open Microsoft.FSharp.Core.LanguagePrimitives.IntrinsicOperators
open Microsoft.FSharp.Collections
open Microsoft.FSharp.Control

/// <summary>A started asynchronous operation. Invoking it awaits the result.</summary>
type Started<'T> = delegate of unit -> 'T

type AwaitableBuilderBase() =
    member inline _.Bind(source: Task<'T>, [<InlineIfLambda>] continuation: 'T -> 'U) =
        continuation (AsyncHelpers.Await source)

    member inline _.MergeSources(left: Task<'T>, right: Task<'U>) =
        Started(fun () -> struct (AsyncHelpers.Await left, AsyncHelpers.Await right))

/// <summary>Builds tasks whose suspension and resumption are managed by .NET.</summary>
/// <remarks>Requires .NET 11 or later.</remarks>
type TaskBuilder() =
    inherit AwaitableBuilderBase()

    member inline _.ReturnFrom(source: Task<'T>) =
        AsyncHelpers.Await source

    member inline _.Delay([<InlineIfLambda>] body: unit -> 'T) =
        body

    [<NoDynamicInvocation>]
    member inline _.Run([<InlineIfLambda>] body: unit -> 'T) =
        __runtimeAsyncReturn (body ())

    member inline _.Zero() =
        ()

    member inline _.Return(value: 'T) =
        value

    member inline _.Combine(_: unit, [<InlineIfLambda>] rest: unit -> 'T) =
        rest ()

    member inline _.While([<InlineIfLambda>] guard: unit -> bool, [<InlineIfLambda>] body: unit -> unit) =
        while guard () do
            body ()

    member inline _.For(source: seq<'T>, [<InlineIfLambda>] body: 'T -> unit) =
        for value in source do
            body value

    member inline _.TryWith([<InlineIfLambda>] body: unit -> 'T, [<InlineIfLambda>] handler: exn -> 'T) =
        try
            body ()
        with error ->
            handler error

    member inline _.TryFinally([<InlineIfLambda>] body: unit -> 'T, [<InlineIfLambda>] compensation: unit -> unit) =
        try
            body ()
        finally
            compensation ()

    [<NoDynamicInvocation>]
    member inline _.Using(resource: 'R :> IAsyncDisposable | null, [<InlineIfLambda>] body: 'R -> 'T) =
        try
            body resource
        finally
            if not (isNull (box resource)) then
                AsyncHelpers.Await(resource.DisposeAsync())

/// <summary>Builds tasks like <c>task</c>, but starts them on the thread pool unless already running on it.</summary>
/// <remarks>Requires .NET 11 or later.</remarks>
type BackgroundTaskBuilder() =
    inherit TaskBuilder()

    [<NoDynamicInvocation>]
    member inline _.Run([<InlineIfLambda>] body: unit -> 'T) =
        let start = Func<Task<'T>>(fun () -> __runtimeAsyncReturn (body ()))

        if
            isNull Threading.SynchronizationContext.Current
            && obj.ReferenceEquals(TaskScheduler.Current, TaskScheduler.Default)
        then
            start.Invoke()
        else
            Task.Run start

/// <summary>Builds value tasks. A computation that completes without a suspension allocates nothing.</summary>
/// <remarks>Requires .NET 11 or later.</remarks>
type ValueTaskBuilder() =
    inherit TaskBuilder()

    [<NoDynamicInvocation>]
    member inline _.Run([<InlineIfLambda>] body: unit -> 'T) =
        __runtimeAsyncReturnValueTask (body ())

[<System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)>]
module AwaitableSources =
    let inline awaitCustom (value: ^Awaiter) =
        let mutable awaiter = value

        if not (^Awaiter: (member get_IsCompleted: unit -> bool) awaiter) then
            AsyncHelpers.UnsafeAwaitAwaiter awaiter

        (^Awaiter: (member GetResult: unit -> 'T) awaiter)

    [<Struct; NoEquality; NoComparison>]
    type CustomAwaiter<'T>(awaiter: 'T) =
        member _.Awaiter = awaiter

    // Infer Task rather than Async when a token factory's result is unknown.
    type AsyncSource =
        static member inline Start
            (source: Async<'T>, [<InlineIfLambda>] token: unit -> Threading.CancellationToken, _: AsyncSource)
            =
            Async.StartImmediateAsTask(source, token ())

    type AwaitableSource =
        inherit AsyncSource

        static member inline Start(source: Task<'T>, _: unit -> Threading.CancellationToken, _: AwaitableSource) =
            source

        static member inline Start(source: Task, _, _: AwaitableSource) =
            source

        static member inline Start(source: ValueTask<'T>, _, _: AwaitableSource) =
            source

        static member inline Start(source: ValueTask, _, _: AwaitableSource) =
            source

        [<NoEagerConstraintApplication>]
        static member inline Start(source: ^Awaitable, _, _: obj) =
            CustomAwaiter(^Awaitable: (member GetAwaiter: unit -> ^Awaiter) source)

    let inline startWith
        (source: ^Source)
        ([<InlineIfLambda>] token: unit -> Threading.CancellationToken)
        (marker: ^Marker)
        : ^Ready =
        ((^Source or ^Marker): (static member Start: ^Source * (unit -> Threading.CancellationToken) * ^Marker -> ^Ready) (source,
                                                                                                                           token,
                                                                                                                           marker))

    let inline prepareTask source =
        startWith source (fun () -> Async.DefaultCancellationToken) Unchecked.defaultof<AwaitableSource>

    type AwaitableSource with
        static member inline Run
            (source: Task<'T>, _: AwaitableSource, [<InlineIfLambda>] task: Task<'T> -> 'T, _, _, _)
            =
            task source

        static member inline Run(source: Task, _: AwaitableSource, _, [<InlineIfLambda>] task: Task -> unit, _, _) =
            task source

        static member inline Run
            (source: ValueTask<'T>, _: AwaitableSource, _, _, [<InlineIfLambda>] valueTask: ValueTask<'T> -> 'T, _)
            =
            valueTask source

        static member inline Run
            (source: ValueTask, _: AwaitableSource, _, _, _, [<InlineIfLambda>] valueTask: ValueTask -> unit)
            =
            valueTask source

        static member inline Run(source: CustomAwaiter< ^Awaiter >, _: AwaitableSource, _, _, _, _) =
            awaitCustom source.Awaiter

    // Keep the suspending calls visible at the inline call site, even without optimization.
    let inline await (source: ^Source) : 'T =
        ((^Source or AwaitableSource): (static member Run:
            ^Source * AwaitableSource * (Task<'T> -> 'T) * (Task -> unit) * (ValueTask<'T> -> 'T) * (ValueTask -> unit) ->
                'T) (source,
                     Unchecked.defaultof<AwaitableSource>,
                     (fun t -> AsyncHelpers.Await t),
                     (fun t -> AsyncHelpers.Await t),
                     (fun v -> AsyncHelpers.Await v),
                     (fun v -> AsyncHelpers.Await v)))

    let inline defer prepared =
        Started(fun () -> await prepared)

    let inline merge ([<InlineIfLambda>] left: Started<'T>) ([<InlineIfLambda>] right: Started<'U>) =
        Started(fun () -> struct (left.Invoke(), right.Invoke()))

module BuilderExtensions =
    open AwaitableSources

    type TaskBuilder with
        [<NoEagerConstraintApplication>]
        member inline _.Bind(source: ^Source, [<InlineIfLambda>] continuation: 'T -> 'U) =
            continuation (await (prepareTask source))

        [<NoEagerConstraintApplication>]
        member inline _.MergeSources(left: ^Left, right: ^Right) =
            merge (defer (prepareTask left)) (defer (prepareTask right))

        member inline _.Using(resource: 'R :> IDisposable | null, [<InlineIfLambda>] body: 'R -> 'T) =
            try
                body resource
            finally
                if not (isNull (box resource)) then
                    resource.Dispose()

        [<NoDynamicInvocation>]
        member inline this.For(source: IAsyncEnumerable<'T>, [<InlineIfLambda>] body: 'T -> unit) =
            this.Using(
                source.GetAsyncEnumerator(),
                fun iterator ->
                    while AsyncHelpers.Await(iterator.MoveNextAsync()) do
                        body iterator.Current
            )

        [<NoEagerConstraintApplication>]
        member inline _.ReturnFrom(source: ^Source) =
            await (prepareTask source)

    // Default unannotated operands to Task without outranking the exact pair.
    [<AutoOpen>]
    module MiddleBuilderExtensions =
        type TaskBuilder with
            [<NoEagerConstraintApplication>]
            member inline _.MergeSources(left: Task<'T>, right: ^Right) =
                merge (defer left) (defer (prepareTask right))

            [<NoEagerConstraintApplication>]
            member inline _.MergeSources(left: ^Left, [<InlineIfLambda>] right: Started<'U>) =
                merge (defer (prepareTask left)) right

    // Forward already-merged delegates without losing their inline bodies.
    [<AutoOpen>]
    module PreferredBuilderExtensions =
        type TaskBuilder with
            member inline _.Bind([<InlineIfLambda>] source: Started<'T>, [<InlineIfLambda>] continuation: 'T -> 'U) =
                continuation (source.Invoke())

            [<NoEagerConstraintApplication>]
            member inline _.MergeSources(left: ^Left, right: Task<'U>) =
                merge (defer (prepareTask left)) (defer right)

            member inline _.MergeSources(left: Task<'T>, [<InlineIfLambda>] right: Started<'U>) =
                merge (defer left) right

/// <summary>Runtime-managed builders selected by --features:runtime-async=on in preview language mode.
/// The builders can also be selected by qualified name.</summary>
module TaskExpressions =
    let task = TaskBuilder()
    let backgroundTask = BackgroundTaskBuilder()
    let valueTask = ValueTaskBuilder()
