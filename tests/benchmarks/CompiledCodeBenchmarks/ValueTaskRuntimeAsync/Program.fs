module ValueTaskBench.Program

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open BenchmarkDotNet.Columns
open BenchmarkDotNet.Configs
open BenchmarkDotNet.Diagnosers
open BenchmarkDotNet.Environments
open BenchmarkDotNet.Exporters
open BenchmarkDotNet.Jobs
open BenchmarkDotNet.Loggers
open BenchmarkDotNet.Reports
open BenchmarkDotNet.Running
open Perfolizer.Horology
open CSharpControl

let run (gate: Gate) (start: Func<Gate, Task<int>>) calls =
    for _ in 1..calls do
        gate.Run start |> ignore

/// A lost await gives code that is fast and wrong (see dotnet/fsharp#21188), so compare the results first.
let checkResults (gate: Gate) scenarios =
    for scenario in scenarios do
        let results = [ for struct (_, start) in scenario.Variants -> gate.Run start ]

        if results |> List.exists (fun result -> result < Control.Awaits * Gate.Value || result <> results[0]) then
            failwith $"%s{scenario.Name}: %A{results}"

/// Runs each variant until the JIT compiler has optimized it.
let warmUp gate scenarios =
    for _ in 1..10 do
        for scenario in scenarios do
            for struct (_, start) in scenario.Variants do
                run gate start 100

        Thread.Sleep 200

/// The allocated bytes of one call. This number is exact: all code runs on the current thread.
let allocatedBytes gate start =
    let calls = 200
    let before = GC.GetAllocatedBytesForCurrentThread()
    run gate start calls
    (GC.GetAllocatedBytesForCurrentThread() - before) / int64 calls

/// The median time of one call for each variant, in nanoseconds. The variants take turns in short batches,
/// so that other programs on the computer slow down all variants equally.
let nanoseconds gate (starts: Func<Gate, Task<int>>[]) =
    let rounds = 401

    let time start calls =
        let from = Stopwatch.GetTimestamp()
        run gate start calls
        Stopwatch.GetElapsedTime(from).TotalNanoseconds / float calls

    let batches = starts |> Array.map (fun start -> max 1 (int (200_000. / time start 200)))
    let times = starts |> Array.map (fun _ -> Array.zeroCreate<float> rounds)

    for round in 0 .. rounds - 1 do
        for i in 0 .. starts.Length - 1 do
            times[i][round] <- time starts[i] batches[i]

    times |> Array.map (fun times -> (Array.sort times)[rounds / 2])

let printResults suspends =
    let gate = Gate suspends
    let scenarios = Scenarios.all gate
    checkResults gate scenarios
    warmUp gate scenarios
    printfn $"""Each callee {if suspends then "suspends" else "completes at once"}. One call is {Control.Awaits} awaits."""

    for scenario in scenarios do
        let times = nanoseconds gate [| for struct (_, start) in scenario.Variants -> start |]

        let cells =
            scenario.Variants
            |> List.mapi (fun i (struct (label, start)) ->
                $"%-9s{label} %6.0f{times[i]} ns %6d{allocatedBytes gate start} B")

        printfn $"""  %-40s{scenario.Name} {String.Join(" | ", cells)}"""

let benchmarkDotNetConfig =
    ManualConfig
        .CreateEmpty()
        .AddJob(
            Job.Default
                // BenchmarkDotNet changes the power plan of the computer by default.
                .WithPowerPlan(PowerPlan.UserPowerPlan)
                .WithWarmupCount(8)
                .WithIterationCount(15)
                .WithIterationTime(TimeInterval.FromMilliseconds 50.)
        )
        .AddDiagnoser(MemoryDiagnoser(MemoryDiagnoserConfig(displayGenColumns = false)))
        .AddColumnProvider(DefaultColumnProviders.Instance)
        .AddLogger(ConsoleLogger.Default)
        .AddExporter(MarkdownExporter.GitHub)
        .WithSummaryStyle(SummaryStyle.Default.WithTimeUnit(TimeUnit.Nanosecond).WithMaxParameterColumnWidth(80))

[<EntryPoint>]
let main args =
    match List.ofArray args with
    | "bdn" :: rest ->
        BenchmarkSwitcher.FromAssembly(typeof<AwaitBenchmarks>.Assembly).Run(List.toArray rest, benchmarkDotNetConfig)
        |> ignore
    | _ ->
        // Other programs then disturb the measurement less. BenchmarkDotNet does the same.
        if OperatingSystem.IsWindows() then
            Process.GetCurrentProcess().PriorityClass <- ProcessPriorityClass.High

        printResults false
        printResults true

    0
