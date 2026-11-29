namespace Galatea.App.Common

open System
open System.Text.Json
open System.Text.Json.Serialization
open Microsoft.FSharp.Reflection

[<AttributeUsage(AttributeTargets.Method)>]
type WireNameAttribute(name: string) =
    inherit Attribute()
    member _.Name = name

type internal WireValueCases<'T>() =
    static let cases =
        FSharpType.GetUnionCases(typeof<'T>, true)
        |> Array.map (fun case ->
            let name =
                case.GetCustomAttributes()
                |> Array.tryPick (function
                    | :? WireNameAttribute as name -> Some name.Name
                    | _ -> None)
                |> Option.defaultWith (fun () -> JsonNamingPolicy.SnakeCaseLower.ConvertName case.Name)

            name, FSharpValue.MakeUnion(case, [||], true) |> unbox<'T>)

    static let tag = FSharpValue.PreComputeUnionTagReader(typeof<'T>, true)
    static let byName = Map.ofArray cases
    static member Key value = fst cases[tag (box value |> nonNull)]
    static member TryParse value = byName.TryFind value

module internal WireValues =
    let key (value: 'T) = WireValueCases<'T>.Key value
    let tryParse<'T> value = WireValueCases<'T>.TryParse value

type internal WireValueJson<'T when 'T :> IWireValue<'T>>() =
    inherit JsonConverter<'T>()

    override _.Read(reader: byref<Utf8JsonReader>, _, _) =
        let text =
            match reader.TokenType with
            | JsonTokenType.String -> reader.GetString() |> nonNull
            | _ -> raise (JsonException "Expected a text value.")

        match 'T.parse text with
        | Ok value -> value
        | Error message -> raise (StrictJson.wireFailure message)

    override _.Write(writer, value, _) = writer.WriteStringValue value.key

/// The JSON converter for protocol values.
/// Attach it with `JsonConverter(typeof<WireValueConverter>)` to a type that implements `IWireValue`.
type WireValueConverter() =
    inherit JsonConverterFactory()

    static let flags = Reflection.BindingFlags.Static ||| Reflection.BindingFlags.NonPublic

    static let createMethod = typeof<WireValueConverter>.GetMethod("Create", flags) |> nonNull

    static let wireValueDefinition =
        createMethod.GetGenericArguments()
        |> Array.head
        |> _.GetGenericParameterConstraints()
        |> Array.head
        |> _.GetGenericTypeDefinition()

    static member internal Create<'T when 'T :> IWireValue<'T>>() : JsonConverter = WireValueJson<'T>()

    override _.CanConvert target =
        target.GetInterfaces()
        |> Array.exists (fun iface -> iface.IsGenericType && iface.GetGenericTypeDefinition() = wireValueDefinition)

    // The serializer caches the converter it creates for each type.
    override _.CreateConverter(target, _) =
        createMethod.MakeGenericMethod(target).Invoke(null, [||]) |> nonNull :?> JsonConverter
