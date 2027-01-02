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
/// The names the libraries of C# and VB give to what an assembly declares. They find a type or a member only by
/// exactly the text of their own row: <c>IEnumerable&lt;out T&gt;</c> and <c>IndexOf(string, int)</c> for C#,
/// <c>IEnumerable(Of Out T)</c> and <c>IndexOf(String, Integer) As Integer</c> for VB. So this repeats the formats of
/// <see cref="T:Microsoft.VisualStudio.LanguageServices.CSharp.ObjectBrowser.CSharpLibraryService"/> and
/// <see cref="T:Microsoft.VisualStudio.LanguageServices.VisualBasic.ObjectBrowser.VisualBasicLibraryService"/>.
/// The names of tuple items are missing, FCS does not report them.
/// </summary>
[<RequireQualifiedAccess>]
module internal LibraryNames =

    let private csharpKeywords =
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

    let private visualBasicKeywords =
        dict
            [|
                "System.Boolean", "Boolean"
                "System.Byte", "Byte"
                "System.Char", "Char"
                "System.DateTime", "Date"
                "System.Decimal", "Decimal"
                "System.Double", "Double"
                "System.Int16", "Short"
                "System.Int32", "Integer"
                "System.Int64", "Long"
                "System.Object", "Object"
                "System.SByte", "SByte"
                "System.Single", "Single"
                "System.String", "String"
                "System.UInt16", "UShort"
                "System.UInt32", "UInteger"
                "System.UInt64", "ULong"
            |]

    let private csharpOperators =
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

    let private visualBasicOperators =
        dict
            [|
                "op_Addition", "+"
                "op_BitwiseAnd", "And"
                "op_BitwiseOr", "Or"
                "op_Concatenate", "&"
                "op_Division", "/"
                "op_Equality", "="
                "op_ExclusiveOr", "Xor"
                "op_Exponent", "^"
                "op_False", "IsFalse"
                "op_GreaterThan", ">"
                "op_GreaterThanOrEqual", ">="
                "op_Inequality", "<>"
                "op_IntegerDivision", "\\"
                "op_LeftShift", "<<"
                "op_LessThan", "<"
                "op_LessThanOrEqual", "<="
                "op_Like", "Like"
                "op_Modulus", "Mod"
                "op_Multiply", "*"
                "op_OnesComplement", "Not"
                "op_RightShift", ">>"
                "op_Subtraction", "-"
                "op_True", "IsTrue"
                "op_UnaryNegation", "-"
                "op_UnaryPlus", "+"
            |]

    /// An enclosed list of type arguments.
    let private enclose language (arguments: string) =
        match language with
        | OtherLanguage.CSharp -> $"<%s{arguments}>"
        | OtherLanguage.VisualBasic -> $"(Of %s{arguments})"

    let private arity = Regex(@"`(\d+)", RegexOptions.CultureInvariant)

    /// <summary>
    /// Compiled names carry only the number of type parameters: <c>Dictionary`2.KeyCollection</c>. In metadata
    /// a nested type repeats the parameters of its containers, so its own list covers the whole name.
    /// </summary>
    let private replaceArity (enclose: string -> string) (arguments: string[]) (compiledName: string) =
        let name = StringBuilder()
        let mutable copied = 0
        let mutable used = 0

        for number in arity.Matches compiledName |> Seq.cast<Match> do
            let count = int number.Groups[1].Value

            if used + count <= arguments.Length then
                name.Append(compiledName, copied, number.Index - copied).Append(enclose (String.Join(", ", arguments, used, count)))
                |> ignore

                copied <- number.Index + number.Length
                used <- used + count

        name.Append(compiledName, copied, compiledName.Length - copied).ToString()

    /// As F# writes them, and C# too.
    let withTypeArguments = replaceArity (enclose OtherLanguage.CSharp)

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
    let private variantParameters language (entity: FSharpEntity) =
        let covariant, contravariant =
            match language with
            | OtherLanguage.CSharp -> "out", "in"
            | OtherLanguage.VisualBasic -> "Out", "In"

        match entity.Item with
        | Item.UnqualifiedType(definition :: _) when definition.IsILTycon ->
            [|
                for parameter in definition.ILTyconRawMetadata.GenericParams do
                    struct (parameter.Name,
                            match parameter.Variance with
                            | ILGenericVariance.CoVariant -> $"%s{covariant} %s{parameter.Name}"
                            | ILGenericVariance.ContraVariant -> $"%s{contravariant} %s{parameter.Name}"
                            | ILGenericVariance.NonVariant -> parameter.Name)
            |]
        | _ ->
            [|
                for parameter in entity.GenericParameters -> struct (parameter.Name, parameter.Name)
            |]

    /// ValueNone for an assembly compiled from F#, which has an F# row whatever other projects reference it.
    let tryClassName language (entity: FSharpEntity) compiledName =
        if entity.Assembly.IsFSharp then
            ValueNone
        else
            let arguments =
                variantParameters language entity
                |> Array.map (fun struct (_, variant) -> variant)

            // C# writes the declarations of the types that have a syntax of their own with it too.
            match entity.TryFullName with
            | Some "System.IntPtr" when language.IsCSharp && isNumericIntPtr entity -> ValueSome "nint"
            | Some "System.UIntPtr" when language.IsCSharp && isNumericIntPtr entity -> ValueSome "nuint"
            | Some fullName when
                language.IsCSharp
                && arguments.Length >= 2
                && arguments.Length <= 7
                && fullName.StartsWith("System.ValueTuple`", StringComparison.Ordinal)
                ->
                ValueSome $"""(%s{arguments |> String.concat ", "})"""
            | _ -> ValueSome(replaceArity (enclose language) arguments compiledName)

    /// F# reads the nested tuples, which hold the eighth item and the next ones, as one long tuple.
    let rec private tupleName language (items: string[]) =
        let arguments =
            if items.Length <= 7 then
                items
            else
                [| yield! items[..6]; yield tupleName language items[7..] |]

        $"""System.Tuple%s{arguments |> String.concat ", " |> enclose language}"""

    /// <param name="language">The language to write in.</param>
    /// <param name="variantOf">A parameter of the declaring type keeps its variance where it is an argument.</param>
    /// <param name="fsharpType">The type to name.</param>
    let rec private typeName language (variantOf: string -> string) (fsharpType: FSharpType) =
        let typeName = typeName language variantOf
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
            arguments () |> tupleName language
        elif fsharpType.IsFunctionType then
            $"""Microsoft.FSharp.Core.FSharpFunc%s{arguments () |> String.concat ", " |> enclose language}"""
        else
            let definition = fsharpType.TypeDefinition

            // The format leaves `ref`, `in` and `out` unsaid.
            if definition.IsByRef then
                typeName fsharpType.GenericArguments[0]
            elif definition.IsArrayType then
                arrayName language typeName "" fsharpType
            else
                let keywords =
                    match language with
                    | OtherLanguage.CSharp -> csharpKeywords
                    | OtherLanguage.VisualBasic -> visualBasicKeywords

                match definition.TryFullName with
                | Some "System.Nullable`1" -> $"%s{typeName fsharpType.GenericArguments[0]}?"
                | Some "System.IntPtr" when language.IsCSharp && isNumericIntPtr definition -> "nint"
                | Some "System.UIntPtr" when language.IsCSharp && isNumericIntPtr definition -> "nuint"
                | Some fullName ->
                    match keywords.TryGetValue fullName with
                    | true, keyword -> keyword
                    | _ -> replaceArity (enclose language) (arguments ()) fullName
                | None ->
                    match language, definition.LogicalName with
                    // VB has no pointers and leaves their place empty.
                    | OtherLanguage.VisualBasic, ("nativeptr`1" | "voidptr") -> ""
                    | OtherLanguage.CSharp, "nativeptr`1" -> $"%s{typeName fsharpType.GenericArguments[0]}*"
                    | OtherLanguage.CSharp, "voidptr" -> "void*"
                    | _ -> definition.DisplayName

    /// <summary>The brackets of the outer array come first: an array of <c>int[,]</c> is <c>int[][,]</c>.</summary>
    and private arrayName language (typeName: FSharpType -> string) brackets (fsharpType: FSharpType) =
        if fsharpType.HasTypeDefinition && fsharpType.TypeDefinition.IsArrayType then
            let commas = String(',', fsharpType.TypeDefinition.ArrayRank - 1)

            let rank =
                match language with
                | OtherLanguage.CSharp -> $"[%s{commas}]"
                | OtherLanguage.VisualBasic -> $"(%s{commas})"

            arrayName language typeName (brackets + rank) (fsharpType.GenericArguments[0].StripAbbreviations())
        else
            typeName fsharpType + brackets

    let private parameterTypes typeName (value: FSharpMemberOrFunctionOrValue) =
        value.CurriedParameterGroups
        |> Seq.concat
        |> Seq.map (fun (parameter: FSharpParameter) -> typeName parameter.Type)
        |> String.concat ", "

    let private withTypeParameters language (value: FSharpMemberOrFunctionOrValue) name =
        if value.GenericParameters.Count = 0 then
            name
        else
            name
            + (value.GenericParameters
               |> Seq.map _.Name
               |> String.concat ", "
               |> enclose language)

    let private csharpName typeName (value: FSharpMemberOrFunctionOrValue) =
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
                match value.DeclaringEntity, value.CompiledName with
                | Some entity, _ when value.IsConstructor -> entity.DisplayNameCore
                | _, "op_Implicit" -> $"implicit operator %s{typeName value.ReturnParameter.Type}"
                | _, "op_Explicit" -> $"explicit operator %s{typeName value.ReturnParameter.Type}"
                | _, name ->
                    match csharpOperators.TryGetValue name with
                    | true, token -> $"operator %s{token}"
                    | _ -> name |> withTypeParameters OtherLanguage.CSharp value

            $"%s{name}(%s{parameterTypes typeName value})"

    let private visualBasicName typeName (value: FSharpMemberOrFunctionOrValue) =
        if value.IsEvent then
            $"%s{value.DisplayNameCore} As %s{typeName value.EventDelegateType}"
        elif value.IsProperty && not value.HasGetterMethod then
            let setter = value.SetterMethod.CurriedParameterGroups |> Seq.concat |> Seq.last
            $"%s{value.DisplayNameCore} As %s{typeName setter.Type}"
        elif value.IsProperty then
            let indexes =
                match parameterTypes typeName value with
                | "" -> ""
                | indexes -> $"(%s{indexes})"

            $"%s{value.DisplayNameCore}%s{indexes} As %s{typeName value.ReturnParameter.Type}"
        elif value.IsConstructor then
            $"New(%s{parameterTypes typeName value})"
        else
            let name =
                match value.CompiledName with
                | "op_Implicit"
                | "op_Explicit" -> "CType"
                | name ->
                    match visualBasicOperators.TryGetValue name with
                    // The operands of an interface are not of its own type, so for VB it has no operators.
                    | true, token when not (value.DeclaringEntity |> Option.exists _.IsInterface) -> token
                    | _ -> name |> withTypeParameters OtherLanguage.VisualBasic value

            let signature = $"%s{name}(%s{parameterTypes typeName value})"

            match typeName value.ReturnParameter.Type with
            | "Microsoft.FSharp.Core.Unit" -> signature
            | returnType -> $"%s{signature} As %s{returnType}"

    /// Names the members of a type. ValueNone for an assembly compiled from F#, which has an F# row whatever other
    /// projects reference it.
    let tryMemberName language (declaringEntity: FSharpEntity) (symbol: FSharpSymbol) =
        if declaringEntity.Assembly.IsFSharp then
            ValueNone
        else
            let parameters = variantParameters language declaringEntity

            let variantOf name =
                parameters
                |> Array.tryPickV (fun struct (parameter, variant) ->
                    if String.Equals(parameter, name, StringComparison.Ordinal) then
                        ValueSome variant
                    else
                        ValueNone)
                |> ValueOption.defaultValue name

            let typeName = typeName language variantOf

            match language, symbol with
            | OtherLanguage.CSharp, (:? FSharpMemberOrFunctionOrValue as value) -> ValueSome(csharpName typeName value)
            | OtherLanguage.VisualBasic, (:? FSharpMemberOrFunctionOrValue as value) -> ValueSome(visualBasicName typeName value)
            | OtherLanguage.VisualBasic, (:? FSharpField as field) when not declaringEntity.IsEnum ->
                ValueSome $"%s{field.Name} As %s{typeName field.FieldType}"
            | _, (:? FSharpField as field) -> ValueSome field.Name
            | _ -> ValueNone
