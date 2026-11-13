// IWireValue declares a static abstract member; this file is the only place that declares one.
#nowarn "3535"

namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Serialization

/// A protocol value that is written as its `key` text.
/// `parse` decides which texts are valid: open sets keep unknown text, closed sets reject it.
type IWireValue<'T> =
    abstract key: string
    static abstract parse: string -> Result<'T, string>

type internal WireValueJson<'T when 'T :> IWireValue<'T>>() =
    inherit JsonConverter<'T>()
    override _.HandleNull = true

    override _.Read(reader: byref<Utf8JsonReader>, _, _) =
        let text =
            match reader.TokenType with
            | JsonTokenType.Null -> ""
            | JsonTokenType.String -> reader.GetString() |> Option.ofObj |> Option.defaultValue ""
            | _ -> raise (JsonException "Expected a text value.")

        match 'T.parse text with
        | Ok value -> value
        | Error message -> raise (JsonException message)

    override _.Write(writer, value, _) = writer.WriteStringValue value.key

/// The one JSON converter for protocol values. A null value is read as empty text.
/// Attach it with `JsonConverter(typeof<WireValueConverter>)` to a type that implements `IWireValue`.
type WireValueConverter() =
    inherit JsonConverterFactory()

    static member internal Create<'T when 'T :> IWireValue<'T>>() : JsonConverter = WireValueJson<'T>()

    override _.CanConvert _ = true

    // The serializer caches the converter it creates for each type.
    override _.CreateConverter(target, _) =
        let flags = Reflection.BindingFlags.Static ||| Reflection.BindingFlags.NonPublic
        // A literal name: Fantomas 7.0.6 rejects `nameof` here beside a static abstract declaration.
        let create = typeof<WireValueConverter>.GetMethod("Create", flags) |> nonNull
        create.MakeGenericMethod(target).Invoke(null, [||]) |> nonNull :?> JsonConverter
