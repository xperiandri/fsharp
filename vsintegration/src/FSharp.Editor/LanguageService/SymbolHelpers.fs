// Copyright (c) Microsoft Corporation.  All Rights Reserved.  See License.txt in the project root for license information.

namespace Microsoft.VisualStudio.FSharp.Editor

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Collections.Immutable
open System.IO
open System.Threading
open System.Threading.Tasks

open Microsoft.CodeAnalysis

open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.NameResolution
open FSharp.Compiler.Symbols
open FSharp.Compiler.Text
open Microsoft.VisualStudio.FSharp.Editor.Telemetry
open CancellableTasks

module internal SymbolHelpers =

    /// Used for local code fixes in a document, e.g. to rename local parameters
    let getSymbolUsesOfSymbolAtLocationInDocument (document: Document, position: int) =
        asyncMaybe {
            let userOpName = "getSymbolUsesOfSymbolAtLocationInDocument"
            let! ct = Async.CancellationToken |> liftAsync

            let! _, checkFileResults =
                document.GetFSharpParseAndCheckResultsAsync(userOpName)
                |> CancellableTask.start ct
                |> Async.AwaitTask
                |> liftAsync

            let! defines, langVersion = document.GetFsharpParsingOptionsAsync(userOpName) |> liftAsync

            let! cancellationToken = Async.CancellationToken |> liftAsync
            let! sourceText = document.GetTextAsync(cancellationToken)
            let textLine = sourceText.Lines.GetLineFromPosition(position)
            let textLinePos = sourceText.Lines.GetLinePosition(position)
            let fcsTextLineNumber = Line.fromZ textLinePos.Line

            let! symbol =
                Tokenizer.getSymbolAtPosition (
                    document.Id,
                    sourceText,
                    position,
                    document.FilePath,
                    defines,
                    SymbolLookupKind.Greedy,
                    false,
                    false,
                    Some langVersion,
                    cancellationToken
                )

            let! symbolUse =
                checkFileResults.GetSymbolUseAtLocation(
                    fcsTextLineNumber,
                    symbol.Ident.idRange.EndColumn,
                    textLine.ToString(),
                    symbol.FullIsland
                )

            let! ct = Async.CancellationToken |> liftAsync

            let symbolUses =
                checkFileResults.GetUsesOfSymbolInFile(symbolUse.Symbol, cancellationToken = ct)

            return symbolUses
        }

    /// One core is left to the thread that has to stay responsive: every search shares this budget,
    /// including the C# and Visual Basic searches that run alongside the F# ones.
    let searchThrottle = new SemaphoreSlim(max 1 (Environment.ProcessorCount - 1))

    let getSymbolUsesInProjects (symbol: FSharpSymbol, projects: Project list, onFound: Document -> range seq -> CancellableTask<unit>) =
        match projects |> List.filter _.IsFSharp with
        | [] -> CancellableTask.singleton ()
        | firstProject :: _ as projects ->
            let isFastFindReferencesEnabled = firstProject.IsFastFindReferencesEnabled

            // TODO: this needs to use already boxed boolean instead of boxing it every time.
            let props =
                [| nameof isFastFindReferencesEnabled, isFastFindReferencesEnabled :> obj |]

            cancellableTask {
                // TODO: this needs to be a single event with a duration
                TelemetryReporter.ReportSingleEvent(TelemetryEvents.GetSymbolUsesInProjectsStarted, props)

                let! ct = CancellableTask.getCancellationToken ()

                // A file that several projects compile - the target-framework instances of one project
                // file, or two project files sharing a source file - is searched in each of them and
                // reports the same range every time. The range carries its file, so the first project
                // to report a use keeps it and the rest are dropped.
                let reported = ConcurrentDictionary<range, unit>()

                let onFound document ranges =
                    let fresh =
                        ranges |> Seq.filter (fun range -> reported.TryAdd(range, ())) |> Seq.toArray

                    if fresh.Length = 0 then
                        CancellableTask.singleton ()
                    else
                        onFound document fresh
                // Mutated by the checker while a snapshot is built, so snapshots are built one at a time.
                let snapshotAccumulator = Dictionary()
                let searches = ResizeArray<Task>()

                let snapshotFor (project: Project) =
                    if project.UseTransparentCompiler then
                        project.GetFSharpProjectSnapshot snapshotAccumulator
                        |> CancellableTask.map ValueSome
                    else
                        CancellableTask.singleton ValueNone

                // Started, not awaited: the next project's snapshot is built while this one searches.
                let startSearching (project: Project) snapshot =
                    searches.Add(
                        project.FindFSharpReferencesAsync (symbol, snapshot, searchThrottle, onFound, "getSymbolUsesInProjects") ct
                    )

                for project in projects do
                    let! snapshot = snapshotFor project
                    startSearching project snapshot

                do! Task.WhenAll searches

                TelemetryReporter.ReportSingleEvent(TelemetryEvents.GetSymbolUsesInProjectsFinished, props)
            }

    let private findXmlDocUsesInDeclaringFiles
        (symbol: FSharpSymbol)
        (currentDocument: Document)
        (onFound: Document -> range seq -> CancellableTask<unit>)
        =
        cancellableTask {
            let declaringFiles =
                [| symbol.DeclarationLocation; symbol.SignatureLocation |]
                |> Seq.choose (Option.map _.FileName)
                |> Seq.distinct

            for file in declaringFiles do
                match currentDocument.TryGetSolutionDocumentFromPath file with
                | ValueSome doc ->
                    let! _, checkFileResults = doc.GetFSharpParseAndCheckResultsAsync("findXmlDocUsesInDeclaringFiles")
                    let codeRanges = checkFileResults.GetUsesOfSymbolInFile(symbol) |> Seq.map _.Range

                    let docRanges =
                        checkFileResults.GetUsesOfSymbolInFile(symbol, relatedSymbolKinds = RelatedSymbolUseKind.XmlDocParameter)
                        |> Seq.map _.Range
                        |> Seq.except codeRanges

                    do! onFound doc docRanges
                | ValueNone -> ()
        }

    let findSymbolUses
        (symbolUse: FSharpSymbolUse)
        (currentDocument: Document)
        (checkFileResults: FSharpCheckFileResults)
        (relatedSymbolKinds: RelatedSymbolUseKind)
        (onFound: Document -> range seq -> CancellableTask<unit>)
        =
        cancellableTask {
            let projectsHoldingTheAssembly () =
                match symbolUse.Symbol.Assembly.FileName with
                | Some assemblyPath -> ProjectFiltering.getProjectsReferencingAssembly assemblyPath currentDocument.Project.Solution
                | None -> []

            match symbolUse.GetSymbolScope currentDocument with

            | Some SymbolScope.CurrentDocument ->
                let symbolUses =
                    checkFileResults.GetUsesOfSymbolInFile(symbolUse.Symbol, relatedSymbolKinds = relatedSymbolKinds)

                do! onFound currentDocument (symbolUses |> Seq.map _.Range)

            | Some SymbolScope.SignatureAndImplementation ->
                let otherFile = getOtherFile currentDocument.FilePath

                let! otherFileCheckResults =
                    match currentDocument.TryGetSolutionDocumentFromPath otherFile with
                    | ValueSome doc ->
                        cancellableTask {
                            let! _, checkFileResults = doc.GetFSharpParseAndCheckResultsAsync("findReferencedSymbolsAsync")
                            return [ checkFileResults, doc ]
                        }
                    | ValueNone -> CancellableTask.singleton []

                for checkFileResults, doc in (checkFileResults, currentDocument) :: otherFileCheckResults do
                    let symbolUses =
                        checkFileResults.GetUsesOfSymbolInFile(symbolUse.Symbol, relatedSymbolKinds = relatedSymbolKinds)

                    do! onFound doc (symbolUses |> Seq.map _.Range)

            | Some(SymbolScope.Projects(scopeProjects, isLocalForProject)) ->
                let projectsToCheck =
                    if isLocalForProject then
                        scopeProjects
                    else
                        [
                            for scopeProject in scopeProjects do
                                yield scopeProject
                                yield! scopeProject.GetDependentProjects()

                            yield! projectsHoldingTheAssembly ()
                        ]
                        |> List.distinct

                do! getSymbolUsesInProjects (symbolUse.Symbol, projectsToCheck, onFound)

                if relatedSymbolKinds.HasFlag RelatedSymbolUseKind.XmlDocParameter then
                    do! findXmlDocUsesInDeclaringFiles symbolUse.Symbol currentDocument onFound

            // The symbol is declared in .NET framework, an external assembly or in a C# project within the solution.
            // Optimization: Only search projects that reference the specific assembly
            | None ->
                let projectsToCheck =
                    match projectsHoldingTheAssembly () with
                    | [] -> Seq.toList currentDocument.Project.Solution.Projects
                    | referencingProjects -> referencingProjects

                do! getSymbolUsesInProjects (symbolUse.Symbol, projectsToCheck, onFound)

                if relatedSymbolKinds.HasFlag RelatedSymbolUseKind.XmlDocParameter then
                    do! findXmlDocUsesInDeclaringFiles symbolUse.Symbol currentDocument onFound
        }

    let getSymbolUses
        (symbolUse: FSharpSymbolUse)
        (currentDocument: Document)
        (checkFileResults: FSharpCheckFileResults)
        (relatedSymbolKinds: RelatedSymbolUseKind)
        =
        cancellableTask {
            let symbolUses = ConcurrentBag()

            let onFound document (ranges: range seq) =
                cancellableTask {
                    for range in ranges do
                        symbolUses.Add(document, range)
                }

            do! findSymbolUses symbolUse currentDocument checkFileResults relatedSymbolKinds onFound

            return symbolUses |> seq
        }

    let getSymbolUsesInSolution
        (symbolUse: FSharpSymbolUse, checkFileResults: FSharpCheckFileResults, document: Document, relatedSymbolKinds: RelatedSymbolUseKind)
        =
        cancellableTask {
            let! symbolUses = getSymbolUses symbolUse document checkFileResults relatedSymbolKinds

            let symbolUsesWithDocumentId =
                symbolUses |> Seq.map (fun (doc, range) -> doc.Id, range)

            let usesByDocumentId = symbolUsesWithDocumentId |> Seq.groupBy fst
            return usesByDocumentId.ToImmutableDictionary(fst, snd >> Seq.map snd >> Seq.toArray)
        }
