namespace ValueTaskBench

open System
open System.Collections.Generic
open System.Threading.Tasks
open BenchmarkDotNet.Attributes
open CSharpControl

/// Measures each variant of `Scenarios.all` in a separate process. One call is `Control.Awaits` awaits.
type AwaitBenchmarks() =
    let mutable gate = Gate false
    let mutable start = Func<Gate, Task<int>>(fun _ -> Task.FromResult 0)

    let cases gate =
        [
            for scenario in Scenarios.all gate do
                for struct (label, start) in scenario.Variants do
                    KeyValuePair($"{scenario.Name}: {label}", start)
        ]

    [<Params(false, true)>]
    member val Suspends = false with get, set

    [<ParamsSource("Cases")>]
    member val Case = "" with get, set

    member _.Cases = [ for KeyValue(name, _) in cases gate -> name ]

    [<GlobalSetup>]
    member this.Setup() =
        gate <- Gate this.Suspends

        for KeyValue(name, caseStart) in cases gate do
            if name.Equals(this.Case, StringComparison.Ordinal) then
                start <- caseStart

    [<Benchmark>]
    member _.Run() = gate.Run start
