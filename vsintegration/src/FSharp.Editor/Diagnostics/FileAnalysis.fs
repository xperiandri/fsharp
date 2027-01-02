// Copyright (c) Microsoft Corporation.  All Rights Reserved.  See License.txt in the project root for license information.

namespace Microsoft.VisualStudio.FSharp.Editor

open System
open System.Runtime.CompilerServices

open Microsoft.CodeAnalysis
open Microsoft.CodeAnalysis.Text

open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.EditorServices
open FSharp.Compiler.Text

open CancellableTasks

/// What the analyzers found in one version of a closed file. <c>ValueNone</c>: the analysis is off, or it failed.
[<NoComparison; NoEquality>]
type internal FileAnalysis =
    {
        FilePath: string
        TextVersion: VersionStamp
        ProjectVersion: VersionStamp
        UnusedOpens: range list voption
        UnusedDeclarations: range array voption
        SimplifiableNames: SimplifyNames.SimplifiableRange array voption
    }

/// <summary>
/// Full solution analysis runs an analyzer on all files of a project before the next analyzer. The check results of a
/// large project do not fit in the cache of the compiler, so each analyzer checks all files again. To prevent that, the
/// first analyzer that checks a closed file does the analyses of the others too. Only the ranges stay in memory.
/// </summary>
module internal FileAnalysis =

    // DocumentId keys survive solution snapshots, and the entry goes away with the document.
    let private cache = ConditionalWeakTable<DocumentId, FileAnalysis>()

    let getUnusedOpens (sourceText: SourceText) (checkResults: FSharpCheckFileResults) =
        async {
            if checkResults.HasErrors then
                return []
            else
                return! UnusedOpens.getUnusedOpens (checkResults, (fun lineNumber -> sourceText.Lines[Line.toZ lineNumber].ToString()))
        }

    let getUnusedDeclarations (document: Document) (checkResults: FSharpCheckFileResults) =
        async {
            if checkResults.HasErrors then
                return [||]
            else
                let! unusedRanges = UnusedDeclarations.getUnusedDeclarations (checkResults, isScriptFile document.FilePath)
                return Seq.toArray unusedRanges
        }

    let getSimplifiableNames (sourceText: SourceText) (checkResults: FSharpCheckFileResults) =
        async {
            let! names =
                SimplifyNames.getSimplifiableNames (checkResults, (fun lineNumber -> sourceText.Lines[Line.toZ lineNumber].ToString()))

            return Seq.toArray names
        }

    /// Does the analyses that are on and remembers what they found.
    let add (document: Document) sourceText textVersion projectVersion checkResults =
        cancellableTask {
            // A failure here must not remove the errors of the file. The analyzer itself tries again and reports it.
            let attempt isEnabled (analysis: Async<'T>) =
                cancellableTask {
                    if isEnabled then
                        try
                            let! found = analysis
                            return ValueSome found
                        with e when not (e :? OperationCanceledException) ->
                            return ValueNone
                    else
                        return ValueNone
                }

            let project = document.Project
            let! unusedOpens = attempt project.IsFSharpCodeFixesUnusedOpensEnabled (getUnusedOpens sourceText checkResults)

            let! unusedDeclarations =
                attempt project.IsFSharpCodeFixesUnusedDeclarationsEnabled (getUnusedDeclarations document checkResults)

            let! simplifiableNames = attempt project.IsFSharpCodeFixesSimplifyNameEnabled (getSimplifiableNames sourceText checkResults)

            let entry =
                {
                    FilePath = document.FilePath
                    TextVersion = textVersion
                    ProjectVersion = projectVersion
                    UnusedOpens = unusedOpens
                    UnusedDeclarations = unusedDeclarations
                    SimplifiableNames = simplifiableNames
                }

            // net472 has no ConditionalWeakTable.AddOrUpdate, and Remove + Add races with a concurrent pass.
            lock cache (fun () ->
                cache.Remove document.Id |> ignore
                cache.Add(document.Id, entry))
        }

    let private tryFind (document: Document) =
        cancellableTask {
            match cache.TryGetValue document.Id with
            | true, entry when String.Equals(entry.FilePath, document.FilePath, StringComparison.Ordinal) ->
                let! ct = CancellableTask.getCancellationToken ()
                let! textVersion = document.GetTextVersionAsync ct
                let! projectVersion = document.Project.GetDependentVersionAsync ct

                if entry.TextVersion = textVersion && entry.ProjectVersion = projectVersion then
                    return ValueSome entry
                else
                    return ValueNone
            | _ -> return ValueNone
        }

    /// What one analysis found in this version of the file. It checks the file only if the result is not known.
    let get (choose: FileAnalysis -> 'T voption) (analyze: FSharpCheckFileResults -> Async<'T>) userOpName (document: Document) =
        cancellableTask {
            let! entry = tryFind document

            match entry |> ValueOption.bind choose with
            | ValueSome found -> return found
            | ValueNone ->
                let! _, checkResults = document.GetFSharpParseAndCheckResultsAsync userOpName
                return! analyze checkResults
        }
