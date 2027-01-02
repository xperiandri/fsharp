// Copyright (c) Microsoft Corporation.  All Rights Reserved.  See License.txt in the project root for license information.

namespace Microsoft.VisualStudio.FSharp.Editor

open System
open System.Collections.Generic
open System.Text
open System.Text.RegularExpressions

open FSharp.Compiler.AbstractIL.IL
open FSharp.Compiler.NameResolution
open FSharp.Compiler.Symbols

/// <summary>
/// The names the C# library gives to what an assembly declares. It finds a type or a member only by exactly the
/// text of its own row, <c>IEnumerable&lt;out T&gt;</c>, <c>IndexOf(string, int)</c>, so this repeats the formats of
/// <see cref="T:Microsoft.VisualStudio.LanguageServices.CSharp.ObjectBrowser.CSharpLibraryService"/>.
/// The names of tuple items are missing, FCS does not report them.
/// </summary>
[<RequireQualifiedAccess>]
module internal CSharpNames =

    let private keywords =
        dict
            [|
                "System.Boolean", "bool"
                "System.Byte", "byte"
                "System.Char", "char"
                "System.Decimal", "decimal"
                "System.Double", "double"
                "System.Int16", "short"
                "System.Int32", "int"
                "System.Int64", "long"
                "System.Object", "object"
                "System.SByte", "sbyte"
                "System.Single", "float"
                "System.String", "string"
                "System.UInt16", "ushort"
                "System.UInt32", "uint"
                "System.UInt64", "ulong"
                "System.Void", "void"
            |]

    let private operators =
        dict
            [|
                "op_Addition", "+"
                "op_BitwiseAnd", "&"
                "op_BitwiseOr", "|"
                "op_Decrement", "--"
                "op_Division", "/"
                "op_Equality", "=="
                "op_ExclusiveOr", "^"
                "op_False", "false"
                "op_GreaterThan", ">"
                "op_GreaterThanOrEqual", ">="
                "op_Increment", "++"
                "op_Inequality", "!="
                "op_LeftShift", "<<"
                "op_LessThan", "<"
                "op_LessThanOrEqual", "<="
                "op_LogicalNot", "!"
                "op_Modulus", "%"
                "op_Multiply", "*"
                "op_OnesComplement", "~"
                "op_RightShift", ">>"
                "op_Subtraction", "-"
                "op_True", "true"
                "op_UnaryNegation", "-"
                "op_UnaryPlus", "+"
                "op_UnsignedRightShift", ">>>"
            |]

    let private arity = Regex(@"`(\d+)", RegexOptions.CultureInvariant)

    /// <summary>
    /// Compiled names carry only the number of type parameters: <c>Dictionary`2.KeyCollection</c>. In metadata
    /// a nested type repeats the parameters of its containers, so its own list covers the whole name.
    /// </summary>
    let withTypeArguments (arguments: string[]) (compiledName: string) =
        let name = StringBuilder()
        let mutable copied = 0
        let mutable used = 0

        for number in arity.Matches compiledName |> Seq.cast<Match> do
            let count = int number.Groups[1].Value

            if used + count <= arguments.Length then
                name
                    .Append(compiledName, copied, number.Index - copied)
                    .Append('<')
                    .Append(String.Join(", ", arguments, used, count))
                    .Append('>')
                |> ignore

                copied <- number.Index + number.Length
                used <- used + count

        name.Append(compiledName, copied, compiledName.Length - copied).ToString()

    /// <summary>C# writes <c>nint</c> where the two are one type, and there the type has the interfaces of a number.</summary>
    let private isNumericIntPtr (definition: FSharpEntity) =
        definition.DeclaredInterfaces
        |> Seq.exists (fun interfaceType ->
            interfaceType.HasTypeDefinition
            && interfaceType.TypeDefinition.TryFullName = Some "System.Numerics.INumber`1")

    /// <summary>
    /// The type parameters with their variance, <c>out T</c>. FCS has it only in the metadata that it read the
    /// type from.
    /// </summary>
    let private variantParameters (entity: FSharpEntity) =
        match entity.Item with
        | Item.UnqualifiedType(definition :: _) when definition.IsILTycon ->
            [|
                for parameter in definition.ILTyconRawMetadata.GenericParams do
                    struct (parameter.Name,
                            match parameter.Variance with
                            | ILGenericVariance.CoVariant -> $"out %s{parameter.Name}"
                            | ILGenericVariance.ContraVariant -> $"in %s{parameter.Name}"
                            | ILGenericVariance.NonVariant -> parameter.Name)
            |]
        | _ ->
            [|
                for parameter in entity.GenericParameters -> struct (parameter.Name, parameter.Name)
            |]

    /// ValueNone for an assembly compiled from F#, which the C# library does not list.
    let tryClassName (entity: FSharpEntity) compiledName =
        if entity.Assembly.IsFSharp then
            ValueNone
        else
            let arguments =
                variantParameters entity |> Array.map (fun struct (_, variant) -> variant)

            // The declarations of the types that have a syntax of their own are written with it too.
            match entity.TryFullName with
            | Some "System.IntPtr" when isNumericIntPtr entity -> ValueSome "nint"
            | Some "System.UIntPtr" when isNumericIntPtr entity -> ValueSome "nuint"
            | Some fullName when
                arguments.Length >= 2
                && arguments.Length <= 7
                && fullName.StartsWith("System.ValueTuple`", StringComparison.Ordinal)
                ->
                ValueSome $"""(%s{arguments |> String.concat ", "})"""
            | _ -> ValueSome(withTypeArguments arguments compiledName)

    /// <param name="variantOf">A parameter of the declaring type keeps its variance where it is an argument.</param>
    /// <param name="fsharpType">The type to name.</param>
    let rec private typeName (variantOf: string -> string) (fsharpType: FSharpType) =
        let typeName = typeName variantOf
        let fsharpType = fsharpType.StripAbbreviations()

        let arguments () =
            fsharpType.GenericArguments
            |> Seq.map (fun argument ->
                let argument = argument.StripAbbreviations()

                if argument.IsGenericParameter then
                    variantOf argument.GenericParameter.Name
                else
                    typeName argument)
            |> Seq.toArray

        if fsharpType.IsGenericParameter then
            fsharpType.GenericParameter.Name
        elif fsharpType.IsStructTupleType then
            $"""(%s{fsharpType.GenericArguments |> Seq.map typeName |> String.concat ", "})"""
        elif fsharpType.IsTupleType then
            $"""System.Tuple<%s{arguments () |> String.concat ", "}>"""
        elif fsharpType.IsFunctionType then
            $"""Microsoft.FSharp.Core.FSharpFunc<%s{arguments () |> String.concat ", "}>"""
        else
            let definition = fsharpType.TypeDefinition

            // The format leaves `ref`, `in` and `out` unsaid.
            if definition.IsByRef then
                typeName fsharpType.GenericArguments[0]
            elif definition.IsArrayType then
                arrayName typeName "" fsharpType
            else
                match definition.TryFullName with
                | Some "System.Nullable`1" -> $"%s{typeName fsharpType.GenericArguments[0]}?"
                | Some "System.IntPtr" when isNumericIntPtr definition -> "nint"
                | Some "System.UIntPtr" when isNumericIntPtr definition -> "nuint"
                | Some fullName ->
                    match keywords.TryGetValue fullName with
                    | true, keyword -> keyword
                    | _ -> withTypeArguments (arguments ()) fullName
                | None ->
                    match definition.LogicalName with
                    | "nativeptr`1" -> $"%s{typeName fsharpType.GenericArguments[0]}*"
                    | "voidptr" -> "void*"
                    | _ -> definition.DisplayName

    /// <summary>The brackets of the outer array come first: an array of <c>int[,]</c> is <c>int[][,]</c>.</summary>
    and private arrayName (typeName: FSharpType -> string) brackets (fsharpType: FSharpType) =
        if fsharpType.HasTypeDefinition && fsharpType.TypeDefinition.IsArrayType then
            let commas = String(',', fsharpType.TypeDefinition.ArrayRank - 1)
            arrayName typeName $"%s{brackets}[%s{commas}]" (fsharpType.GenericArguments[0].StripAbbreviations())
        else
            typeName fsharpType + brackets

    let private parameterTypes typeName (value: FSharpMemberOrFunctionOrValue) =
        value.CurriedParameterGroups
        |> Seq.concat
        |> Seq.map (fun (parameter: FSharpParameter) -> typeName parameter.Type)
        |> String.concat ", "

    let private methodName typeName (value: FSharpMemberOrFunctionOrValue) =
        match value.CompiledName with
        | "op_Implicit" -> $"implicit operator %s{typeName value.ReturnParameter.Type}"
        | "op_Explicit" -> $"explicit operator %s{typeName value.ReturnParameter.Type}"
        | name ->
            match operators.TryGetValue name with
            | true, token -> $"operator %s{token}"
            | _ when value.GenericParameters.Count = 0 -> name
            | _ -> $"""%s{name}<%s{value.GenericParameters |> Seq.map _.Name |> String.concat ", "}>"""

    let private valueName typeName (value: FSharpMemberOrFunctionOrValue) =
        if value.IsEvent then
            value.DisplayNameCore
        elif value.IsProperty then
            match parameterTypes typeName value with
            | "" -> value.DisplayNameCore
            // All that is known then are the parameters of the setter, and the value is one of them.
            | _ when not value.HasGetterMethod -> value.DisplayNameCore
            | indexes -> $"this[%s{indexes}]"
        else
            let name =
                match value.DeclaringEntity with
                | Some entity when value.IsConstructor -> entity.DisplayNameCore
                | _ -> methodName typeName value

            $"%s{name}(%s{parameterTypes typeName value})"

    /// Names the members of a type. ValueNone for an assembly compiled from F#, which the C# library does not list.
    let tryMemberName (declaringEntity: FSharpEntity) : FSharpSymbol -> string voption =
        if declaringEntity.Assembly.IsFSharp then
            fun _ -> ValueNone
        else
            let parameters = variantParameters declaringEntity

            let variantOf name =
                parameters
                |> Array.tryPickV (fun struct (parameter, variant) ->
                    if String.Equals(parameter, name, StringComparison.Ordinal) then
                        ValueSome variant
                    else
                        ValueNone)
                |> ValueOption.defaultValue name

            fun symbol ->
                match symbol with
                | :? FSharpMemberOrFunctionOrValue as value -> ValueSome(valueName (typeName variantOf) value)
                | :? FSharpField as field -> ValueSome field.Name
                | _ -> ValueNone
