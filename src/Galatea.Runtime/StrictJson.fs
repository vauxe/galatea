namespace Galatea.Runtime

open System
open System.Collections
open System.Collections.Generic
open System.Reflection
open System.Text.Json
open System.Text.Json.Serialization
open Microsoft.FSharp.Reflection

/// Decodes external JSON (configuration, wire messages, tool arguments) into F# records in one step.
/// Decoding rejects unknown members, repeated members, explicit nulls, missing required members,
/// and values of the wrong type. Errors name the JSON path.
/// Members that may be absent are `option` fields; an absent member is `None`, and `null` is an error.
/// A `JsonElement` member is taken as written, so a protocol can tell an absent member from `null`.
/// Closed sets of names stay `string` in the decoded record; the caller's validation maps them to
/// union cases and names the field on failure.
/// Decoded record types must not be private: the serializer needs their public constructor.
module StrictJson =
    let private options =
        let value = JsonSerializerOptions(JsonSerializerOptions.Strict)
        // Option fields are absent members. Required members are checked after decoding,
        // because the serializer treats every constructor parameter alike.
        value.RespectRequiredConstructorParameters <- false
        value.MakeReadOnly()
        value

    let private isOption (target: Type) =
        target.IsGenericType && target.GetGenericTypeDefinition() = typedefof<option<_>>

    let private memberName (field: PropertyInfo) =
        match field.GetCustomAttribute<JsonPropertyNameAttribute>() with
        | null -> field.Name
        | attribute -> attribute.Name

    let private elementType (target: Type) =
        if target.IsArray then
            target.GetElementType() |> nonNull
        else
            Array.append [| target |] (target.GetInterfaces())
            |> Array.tryPick (fun candidate ->
                if
                    candidate.IsGenericType
                    && candidate.GetGenericTypeDefinition() = typedefof<IEnumerable<_>>
                then
                    Some(candidate.GetGenericArguments()[0])
                else
                    None)
            |> Option.defaultValue typeof<obj>

    let private isEntry (target: Type) =
        target.IsGenericType
        && target.GetGenericTypeDefinition() = typedefof<KeyValuePair<_, _>>

    /// The path of the first required member left unset by an absent JSON member.
    let rec private missing (path: string) (value: obj | null) (target: Type) : string option =
        match value with
        | null -> if isOption target then None else Some path
        | value when isOption target ->
            let inner = (target.GetProperty "Value" |> nonNull).GetValue value
            missing path inner (target.GetGenericArguments()[0])
        | value when FSharpType.IsRecord(target, true) ->
            FSharpType.GetRecordFields(target, true)
            |> Array.tryPick (fun field ->
                missing (path + "." + memberName field) (field.GetValue value) field.PropertyType)
        | :? IEnumerable as items when target <> typeof<string> ->
            let element = elementType target

            if isEntry element then
                let key = element.GetProperty "Key" |> nonNull
                let entryValue = element.GetProperty "Value" |> nonNull
                let valueType = element.GetGenericArguments()[1]

                items
                |> Seq.cast<obj>
                |> Seq.tryPick (fun entry ->
                    missing (path + "." + string (key.GetValue entry)) (entryValue.GetValue entry) valueType)
            else
                items
                |> Seq.cast<obj>
                |> Seq.indexed
                |> Seq.tryPick (fun (index, item) -> missing (path + "[" + string index + "]") item element)
        | _ -> None

    /// The first explicit null on an option member, or with `required` the first absent non-option member.
    /// Run it before decoding for nulls and after decoding for absent members, so type errors come first.
    let rec private structure (required: bool) (path: string) (element: JsonElement) (target: Type) : string option =
        if target = typeof<JsonElement> then
            None
        elif element.ValueKind = JsonValueKind.Null then
            if isOption target then
                Some(path + " cannot be null")
            else
                None
        elif isOption target then
            structure required path element (target.GetGenericArguments()[0])
        elif FSharpType.IsRecord(target, true) && element.ValueKind = JsonValueKind.Object then
            let fields =
                FSharpType.GetRecordFields(target, true)
                |> Array.map (fun field -> memberName field, field.PropertyType)
                |> dict

            let absent =
                fields
                |> Seq.tryFind (fun field ->
                    required
                    && not (isOption field.Value)
                    && field.Value <> typeof<JsonElement>
                    && not (fst (element.TryGetProperty field.Key)))

            match absent with
            | Some field -> Some(path + "." + field.Key + " is required")
            | None ->
                element.EnumerateObject()
                |> Seq.tryPick (fun property ->
                    match fields.TryGetValue property.Name with
                    | true, fieldType -> structure required (path + "." + property.Name) property.Value fieldType
                    | false, _ -> None)
        elif target <> typeof<string> && typeof<IEnumerable>.IsAssignableFrom target then
            let item = elementType target

            match element.ValueKind with
            | JsonValueKind.Object when isEntry item ->
                let valueType = item.GetGenericArguments()[1]

                element.EnumerateObject()
                |> Seq.tryPick (fun property ->
                    structure required (path + "." + property.Name) property.Value valueType)
            | JsonValueKind.Array ->
                element.EnumerateArray()
                |> Seq.indexed
                |> Seq.tryPick (fun (index, value) -> structure required (path + "[" + string index + "]") value item)
            | _ -> None
        else
            None

    let private describe (failure: JsonException) =
        let path = failure.Path |> Option.ofObj |> Option.defaultValue "$"
        let message = failure.Message

        let reason =
            match failure.InnerException with
            | :? InvalidOperationException
            | :? FormatException
            | :? OverflowException -> "has the wrong value type"
            | _ when message.StartsWith("The JSON property", StringComparison.Ordinal) -> "is not a known field"
            | _ when message.StartsWith("Duplicate propert", StringComparison.Ordinal) -> "is repeated"
            | _ when message.Contains("allow null", StringComparison.Ordinal) -> "cannot be null"
            | _ -> "is not valid JSON"

        path + " " + reason

    /// Decode an element that an outer decoder has already parsed.
    let decodeElement<'T> (element: JsonElement) : Result<'T, string> =
        try
            match structure false "$" element typeof<'T> with
            | Some message -> Error message
            | None ->
                let value = JsonSerializer.Deserialize(element, typeof<'T>, options)

                match structure true "$" element typeof<'T>, missing "$" value typeof<'T> with
                | Some message, _ -> Error message
                | None, Some path -> Error(path + " is required")
                | None, None -> Ok(unbox<'T> value)
        with :? JsonException as failure ->
            Error(describe failure)

    /// Decode a JSON text. Repeated members are reported, with their path, when the element is deserialized.
    let decode<'T> (json: string) : Result<'T, string> =
        try
            use document = JsonDocument.Parse json
            decodeElement<'T> document.RootElement
        with :? JsonException as failure ->
            Error(describe failure)

    /// Decode an object whose string member `tag` selects the case decoder.
    /// Each case decoder receives the whole object, so its record includes the tag member.
    let decodeTagged (tag: string) (cases: (string * (JsonElement -> Result<'T, string>)) list) (json: string) =
        try
            use document = JsonDocument.Parse json
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                Error "$ must be an object"
            else
                match root.TryGetProperty tag with
                | true, value when value.ValueKind = JsonValueKind.String ->
                    let name = value.GetString() |> nonNull

                    match cases |> List.tryFind (fun (case, _) -> case = name) with
                    | Some(_, decodeCase) -> decodeCase root
                    | None -> Error($"$.{tag} must be one of: " + (cases |> List.map fst |> String.concat ", "))
                | true, _ -> Error($"$.{tag} has the wrong value type")
                | false, _ -> Error($"$.{tag} is required")
        with :? JsonException as failure ->
            Error(describe failure)
