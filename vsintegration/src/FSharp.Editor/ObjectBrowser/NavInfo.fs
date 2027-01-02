// Copyright (c) Microsoft Corporation.  All Rights Reserved.  See License.txt in the project root for license information.

namespace Microsoft.VisualStudio.FSharp.Editor

open System

open Microsoft.VisualStudio
open Microsoft.VisualStudio.Shell.Interop

[<RequireQualifiedAccess>]
module internal NavInfoName =

    /// `Dictionary<'TKey, 'TValue>` is `Dictionary<TKey, TValue>` in the C# library.
    let asInCSharp (name: string) =
        name.Replace("<'", "<").Replace(", '", ", ")

/// A language with a library of its own, which lists the assemblies that its projects reference.
[<RequireQualifiedAccess>]
type internal OtherLanguage =
    | CSharp
    | VisualBasic

/// Names a symbol as its own declaration does, whatever type arguments its row shows.
[<NoComparison; NoEquality>]
type internal ObjectNavPath =
    {
        Library: string
        Namespace: string voption
        Class: string voption
        Member: string voption
        /// The file of the assembly that declares the symbol. ValueNone for what a project declares.
        AssemblyPath: string voption
        /// The names of the type and of the member in the library of another language that lists their assembly too.
        CanonicalClass: OtherLanguage -> string voption
        CanonicalMember: OtherLanguage -> string voption
    }

    static member OfLibrary name =
        {
            Library = name
            Namespace = ValueNone
            Class = ValueNone
            Member = ValueNone
            AssemblyPath = ValueNone
            CanonicalClass = fun _ -> ValueNone
            CanonicalMember = fun _ -> ValueNone
        }

[<Sealed>]
type internal FSharpNavInfoNode(name: string, listType: _LIB_LISTTYPE) =

    member _.ListType = listType

    interface IVsNavInfoNode with

        member _.get_Name(pbstrName: byref<string>) =
            pbstrName <- name
            VSConstants.S_OK

        member _.get_Type(pllt: byref<uint32>) =
            pllt <- uint32 listType
            VSConstants.S_OK

[<Sealed>]
type internal FSharpNavInfoNodeEnum private (nodes: FSharpNavInfoNode[], startPosition: int) =

    let mutable position = startPosition

    new(nodes) = FSharpNavInfoNodeEnum(nodes, 0)

    interface IVsEnumNavInfoNodes with

        member _.Clone(ppEnum: byref<IVsEnumNavInfoNodes>) =
            ppEnum <- FSharpNavInfoNodeEnum(nodes, position)
            VSConstants.S_OK

        member _.Next(celt, rgelt: IVsNavInfoNode[], pceltFetched: byref<uint32>) =
            // celt is the caller's promise about rgelt; never write past what it actually handed us.
            let capacity =
                match rgelt with
                | null -> 0
                | rgelt -> int (min celt (uint32 rgelt.Length))

            let fetched = min capacity (nodes.Length - position)

            for i in 0 .. fetched - 1 do
                rgelt[i] <- nodes[position + i]

            position <- position + fetched
            pceltFetched <- uint32 fetched

            if uint32 fetched = celt then
                VSConstants.S_OK
            else
                VSConstants.S_FALSE

        member _.Reset() =
            position <- 0
            VSConstants.S_OK

        member _.Skip(celt) =
            if celt > uint32 (nodes.Length - position) then
                position <- nodes.Length
                VSConstants.S_FALSE
            else
                position <- position + int celt
                VSConstants.S_OK

/// An ordered path identifying one Object Browser or Class View node:
/// [reference owner, "Project References"] -> library -> namespace -> class -> member.
[<Sealed>]
type internal FSharpNavInfo(libraryGuid: Guid, languageOf: string -> OtherLanguage, path: ObjectNavPath, referenceOwnerName: string voption)
    =

    let nodesFor name listType expandDottedNames =
        match name with
        | ValueSome name when not (String.IsNullOrEmpty name) ->
            if expandDottedNames then
                name.Split('.') |> Array.map (fun part -> FSharpNavInfoNode(part, listType))
            else
                [| FSharpNavInfoNode(name, listType) |]
        | _ -> Array.empty

    let createNodes expandDottedNames className memberName =
        [|
            match referenceOwnerName with
            | ValueSome owner ->
                FSharpNavInfoNode(owner, _LIB_LISTTYPE.LLT_PACKAGE)
                FSharpNavInfoNode(SR.ObjectBrowserProjectReferences(), _LIB_LISTTYPE.LLT_HIERARCHY)
            | ValueNone -> ()

            FSharpNavInfoNode(path.Library, _LIB_LISTTYPE.LLT_PACKAGE)
            yield! nodesFor path.Namespace _LIB_LISTTYPE.LLT_NAMESPACES expandDottedNames
            yield! nodesFor className _LIB_LISTTYPE.LLT_CLASSES expandDottedNames
            yield! nodesFor memberName _LIB_LISTTYPE.LLT_MEMBERS false
        |]

    let presentationNodes = createNodes false path.Class path.Member

    /// When Object Browser shows the row of another library for an assembly, it makes the path in that library
    /// from these nodes. They are made on request: the language depends on every project of the solution.
    let canonicalNodes =
        lazy
            (let language =
                match path.AssemblyPath with
                | ValueSome path -> languageOf path
                | ValueNone -> OtherLanguage.CSharp

             createNodes true (path.CanonicalClass language) (path.CanonicalMember language)
             |> Array.filter (fun node -> node.ListType <> _LIB_LISTTYPE.LLT_HIERARCHY))

    /// Class View paths start with a (package, hierarchy) pair that Object Browser must not be shown.
    let objectBrowserNodes =
        if
            presentationNodes.Length >= 2
            && presentationNodes[1].ListType = _LIB_LISTTYPE.LLT_HIERARCHY
        then
            presentationNodes[2..]
        else
            presentationNodes

    let symbolType =
        if presentationNodes.Length = 0 then
            0u
        else
            uint32 presentationNodes[presentationNodes.Length - 1].ListType

    let getLibGuid (pGuid: byref<Guid>) =
        pGuid <- libraryGuid
        VSConstants.S_OK

    let getSymbolType (pdwType: byref<uint32>) =
        pdwType <- symbolType
        VSConstants.S_OK

    let enumCanonicalNodes (ppEnum: byref<IVsEnumNavInfoNodes>) =
        ppEnum <- FSharpNavInfoNodeEnum(canonicalNodes.Value)
        VSConstants.S_OK

    let enumPresentationNodes dwFlags (ppEnum: byref<IVsEnumNavInfoNodes>) =
        ppEnum <-
            FSharpNavInfoNodeEnum(
                if dwFlags = uint32 _LIB_LISTFLAGS.LLF_NONE then
                    objectBrowserNodes
                else
                    presentationNodes
            )

        VSConstants.S_OK

    interface IVsNavInfo with
        member _.GetLibGuid(pGuid) = getLibGuid &pGuid
        member _.GetSymbolType(pdwType) = getSymbolType &pdwType
        member _.EnumCanonicalNodes(ppEnum) = enumCanonicalNodes &ppEnum

        member _.EnumPresentationNodes(dwFlags, ppEnum) = enumPresentationNodes dwFlags &ppEnum

    interface IVsNavInfo2 with
        member _.GetLibGuid(pGuid) = getLibGuid &pGuid
        member _.GetSymbolType(pdwType) = getSymbolType &pdwType
        member _.EnumCanonicalNodes(ppEnum) = enumCanonicalNodes &ppEnum

        member _.EnumPresentationNodes(dwFlags, ppEnum) = enumPresentationNodes dwFlags &ppEnum

        member _.GetPreferredLanguage(pLanguage: byref<uint32>) =
            pLanguage <- uint32 __SymbolToolLanguage.SymbolToolLanguage_None

/// <param name="libraryGuid">The F# library.</param>
/// <param name="languageOf">The language whose row Object Browser shows for the assembly in a file.</param>
[<Sealed>]
type internal FSharpNavInfoFactory(libraryGuid: Guid, languageOf: string -> OtherLanguage) =

    member _.LibraryGuid = libraryGuid

    member _.Create(path, referenceOwnerName) : IVsNavInfo =
        FSharpNavInfo(libraryGuid, languageOf, path, referenceOwnerName)

    member this.Create(libraryName, referenceOwnerName, namespaceName, className, memberName) =
        this.Create(
            {
                Library = libraryName
                Namespace = namespaceName
                Class = className
                Member = memberName
                AssemblyPath = ValueNone
                CanonicalClass = fun _ -> className |> ValueOption.map NavInfoName.asInCSharp
                CanonicalMember = fun _ -> memberName
            },
            referenceOwnerName
        )
