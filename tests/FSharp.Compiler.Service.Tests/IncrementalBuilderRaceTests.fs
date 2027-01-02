// Copyright (c) Microsoft Corporation.  All Rights Reserved.  See License.txt in the project root for license information.
module FSharp.Compiler.Service.Tests.IncrementalBuilderRaceTests

open System
open System.IO
open System.Collections.Concurrent
open System.Threading
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text
open FSharp.Compiler.Service.Tests.Common
open FSharp.Test.Assert
open Xunit

[<Fact>]
let ``Concurrent requests after a file change type check each file once`` () =
    // A private checker because we subscribe to FileChecked. The incremental builder is what is under test.
    let checker = FSharpChecker.Create(useTransparentCompiler = false)

    let dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())
    Directory.CreateDirectory dir |> ignore

    try
        let fileNames = [| for i in 1 .. 5 -> Path.Combine(dir, $"File{i}.fs") |]
        fileNames |> Array.iteri (fun i fileName -> File.WriteAllText(fileName, $"module File{i + 1}\nlet x = 1\n"))

        let dllName = Path.Combine(dir, "Project.dll")
        let projFileName = Path.Combine(dir, "Project.fsproj")
        let args = mkProjectCommandLineArgs (dllName, fileNames)
        let options = { checker.GetProjectOptionsFromCommandLineArgs(projFileName, args) with SourceFiles = fileNames }

        let checkCounts = ConcurrentDictionary<string, int>()
        checker.FileChecked.Add(fun (fileName, _) -> checkCounts.AddOrUpdate(fileName, 1, (fun _ n -> n + 1)) |> ignore)

        let checkedFiles () =
            checkCounts |> Seq.map (fun kv -> Path.GetFileName kv.Key, kv.Value) |> Seq.sortBy fst |> List.ofSeq

        checker.ParseAndCheckProject options |> Async.RunSynchronouslyImmediate |> ignore
        checkedFiles () |> shouldEqual [ for i in 1 .. 5 -> $"File{i}.fs", 1 ]

        // Invalidate the whole chain by touching the first file, then hit the builder with many concurrent requests.
        // Each of them used to re-stamp the files from the same stale snapshot and build its own chain of bound models.
        checkCounts.Clear()
        File.SetLastWriteTimeUtc(fileNames[0], DateTime.UtcNow.AddSeconds 2.0)

        Seq.init 50 (fun _ -> checker.ParseAndCheckProject options |> Async.Ignore)
        |> Async.Parallel
        |> Async.RunSynchronouslyImmediate
        |> ignore

        checkedFiles () |> shouldEqual [ for i in 1 .. 5 -> $"File{i}.fs", 1 ]
    finally
        try Directory.Delete(dir, true) with _ -> ()

let private withTempDirectory action =
    let dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())
    Directory.CreateDirectory dir |> ignore
    try action dir finally try Directory.Delete(dir, true) with _ -> ()

let private projectCount, private firstChangedProject = 10, 5

let private referencesOf project =
    [| for distance in 1..3 do if project >= distance then project - distance |]

let private sourceOf dir project = Path.Combine(dir, $"P{project}.fs")

/// The options of the last project. They hold those of the projects it references, so a change in one project gives all
/// that depend on it another version.
let private optionsOfLastProject (checker: FSharpChecker) dir version =
    let dllOf project = Path.Combine(dir, $"P{project}.dll")
    let options = Array.zeroCreate<FSharpProjectOptions> projectCount

    for project in 0 .. projectCount - 1 do
        let args =
            [|
                yield! mkProjectCommandLineArgs (dllOf project, [||])
                for reference in referencesOf project do
                    "-r:" + dllOf reference
            |]

        options[project] <-
            { checker.GetProjectOptionsFromCommandLineArgs(Path.Combine(dir, $"P{project}.fsproj"), args) with
                SourceFiles = [| sourceOf dir project |]
                ReferencedProjects =
                    referencesOf project
                    |> Array.map (fun reference -> FSharpReferencedProject.FSharpReference(dllOf reference, options[reference]))
                Stamp = Some(if project < firstChangedProject then 0L else version)
            }

    options[projectCount - 1]

/// Runs the requests for the last project, each with its version of the options, and returns how many times each project was checked
let private countChecks (run: Async<FSharpCheckProjectResults>[] -> FSharpCheckProjectResults[]) versions =
    withTempDirectory (fun dir ->
        for project in 0 .. projectCount - 1 do
            let total = [| "1"; for reference in referencesOf project do $"P{reference}.total" |] |> String.concat " + "
            File.WriteAllText(sourceOf dir project, $"module P{project}\nlet total = {total}\n")

        // A private checker because we subscribe to FileChecked. The incremental builder is what is under test.
        let checker = FSharpChecker.Create(projectCacheSize = projectCount, useTransparentCompiler = false)
        let checkCounts = ConcurrentDictionary<string, int>()
        checker.FileChecked.Add(fun (fileName, _) -> checkCounts.AddOrUpdate(fileName, 1, (fun _ n -> n + 1)) |> ignore)

        for results in versions |> Array.map (optionsOfLastProject checker dir >> checker.ParseAndCheckProject) |> run do
            results.Diagnostics |> shouldBeEmpty

        [| for project in 0 .. projectCount - 1 -> checkCounts[sourceOf dir project] |])

[<Fact>]
let ``Concurrent requests with different versions of the project options check each version once`` () =
    [| 1L; 2L; 3L |]
    |> countChecks (Async.Parallel >> Async.RunSynchronouslyImmediate)
    |> shouldEqual [| for project in 0 .. projectCount - 1 -> if project < firstChangedProject then 1 else 3 |]

[<Fact>]
let ``A version of the project options is dropped after the requests that used it`` () =
    [| 1L; 2L; 1L |]
    |> countChecks (Array.map Async.RunSynchronouslyImmediate)
    |> shouldEqual [| for project in 0 .. projectCount - 1 -> if project < firstChangedProject then 1 else 3 |]

#nowarn "57"

[<Fact>]
let ``A file change reaches the builders of all versions of the project options`` () =
    withTempDirectory (fun dir ->
        let file, otherFile = sourceOf dir 0, sourceOf dir 1
        let texts = ConcurrentDictionary<string, string>()
        texts[file] <- "module P0\nlet value = 1\n"
        texts[otherFile] <- "module P1\n"
        use otherFileRead = new ManualResetEventSlim()
        use release = new ManualResetEventSlim()

        let source fileName =
            async {
                if fileName = otherFile then
                    otherFileRead.Set()
                    release.Wait()

                return texts[fileName] |> SourceText.ofString |> Some
            }

        // With a custom source the checker relies on the notifications
        let checker = FSharpChecker.Create(documentSource = DocumentSource.Custom source, useTransparentCompiler = false)

        let optionsOf project version =
            let args = mkProjectCommandLineArgs (Path.Combine(dir, $"P{project}.dll"), [||])

            { checker.GetProjectOptionsFromCommandLineArgs(Path.Combine(dir, $"P{project}.fsproj"), args) with
                SourceFiles = [| sourceOf dir project |]
                Stamp = Some version
            }

        let typeOfValue version =
            let results = optionsOf 0 version |> checker.ParseAndCheckProject |> Async.RunSynchronouslyImmediate
            let value = results.AssemblySignature.Entities[0].MembersFunctionsAndValues[0]
            value.FullType.TypeDefinition.DisplayName

        // While this request runs, no version is dropped
        let running = optionsOf 1 0L |> checker.ParseAndCheckProject |> Async.StartAsTask
        otherFileRead.Wait()

        try
            [| 1L; 2L |] |> Array.map typeOfValue |> shouldEqual [| "int"; "int" |]

            texts[file] <- "module P0\nlet value = \"\"\n"
            checker.NotifyFileChanged(file, optionsOf 0 2L) |> Async.RunSynchronouslyImmediate

            [| 1L; 2L |] |> Array.map typeOfValue |> shouldEqual [| "string"; "string" |]
        finally
            release.Set()
            running.Wait())

#warnon "57"

[<Fact>]
let ``Parse results the caller retains are served from the cache after a collection`` () =
    let checker = FSharpChecker.Create(useTransparentCompiler = false)

    // One file more than the cache holds strongly, so the oldest entry is only reachable through its result.
    let fileNames =
        [| for i in 1 .. EnvMisc.parseFileCacheSize + 1 -> Path.GetFullPath $"CacheProbe{i}.fs" |]

    let options = { FSharpParsingOptions.Default with SourceFiles = fileNames }
    let sourceText = SourceText.ofString "module CacheProbe\nlet value = 1\n"

    let parse fileName =
        checker.ParseFile(fileName, sourceText, options, cache = true) |> Async.RunSynchronouslyImmediate

    let retained = fileNames |> Array.map parse

    GC.Collect()
    GC.WaitForPendingFinalizers()
    GC.Collect()

    Object.ReferenceEquals(retained[0], parse fileNames[0]) |> shouldBeTrue
    GC.KeepAlive retained
