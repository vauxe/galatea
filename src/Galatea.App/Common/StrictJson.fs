namespace Galatea.App.Common

open System
open System.Collections
open System.Collections.Concurrent
open System.Collections.Generic
open System.Reflection
open System.Text
open System.Text.Json
open System.Text.Json.Serialization
open Microsoft.FSharp.Reflection

/// Decodes external JSON (configuration, wire messages, tool arguments) into F# records in one step.
/// Decoding rejects unknown members, repeated members, explicit nulls, missing required members,
/// and values of the wrong type. Errors name the JSON path.
/// Members that may be absent are `option` fields; an absent member is `None`, and `null` is an error.
/// A `JsonElement` member is taken as written, so a protocol can tell an absent member from `null`.
/// Closed sets of names stay `string` in the decoded record or implement `IWireValue`; converter
/// validation errors created with `wireFailure` are reported under the failing JSON path.
/// Decoded record types must not be private: the serializer needs their public constructor.
module StrictJson =
    let private wireReasonKey = "Galatea.WireReason"

    let private options =
        let value = JsonSerializerOptions(JsonSerializerOptions.Strict)
        // Option fields are absent members. Required members are checked against the document,
        // because the serializer treats every constructor parameter alike.
        value.RespectRequiredConstructorParameters <- false
        value.MakeReadOnly()
        value

    // Strict JSON rejects repeated members at any depth and names that are not valid UTF-16.
    let private strictElementOptions =
        let value = JsonSerializerOptions(JsonSerializerOptions.Strict)
        value.MakeReadOnly()
        value

    type private Shape =
        | RawElement
        | Leaf of (string -> JsonElement -> string option)
        | Option of Shape
        | Record of required: string array * byName: Dictionary<string, Shape>
        | StringMap of Shape
        | Sequence of Shape
        | Deferred of Type

    let private genericIs (target: Type) def =
        target.IsGenericType && target.GetGenericTypeDefinition() = def

    let private isOption target = genericIs target typedefof<option<_>>

    let private elementType (target: Type) =
        if target.IsArray then
            target.GetElementType() |> nonNull
        else
            Array.append [| target |] (target.GetInterfaces())
            |> Array.tryPick (fun candidate ->
                if genericIs candidate typedefof<IEnumerable<_>> then
                    Some(candidate.GetGenericArguments()[0])
                else
                    None)
            |> Option.defaultValue typeof<obj>

    let private wrongType path =
        Some(path + " has the wrong value type")

    let private checkLeaf path ok = if ok then None else wrongType path

    let private stringLeaf path (el: JsonElement) =
        checkLeaf path (el.ValueKind = JsonValueKind.String)

    let private boolLeaf path (el: JsonElement) =
        checkLeaf path (el.ValueKind = JsonValueKind.True || el.ValueKind = JsonValueKind.False)

    let private int32Leaf path (el: JsonElement) =
        let mutable v = 0
        checkLeaf path (el.ValueKind = JsonValueKind.Number && el.TryGetInt32(&v))

    let private int64Leaf path (el: JsonElement) =
        let mutable v = 0L
        checkLeaf path (el.ValueKind = JsonValueKind.Number && el.TryGetInt64(&v))

    let private floatLeaf path (el: JsonElement) =
        let mutable v = 0.0
        checkLeaf path (el.ValueKind = JsonValueKind.Number && el.TryGetDouble(&v))

    let rec private noDuplicates path (element: JsonElement) : string option =
        match element.ValueKind with
        | JsonValueKind.Object ->
            let seen = HashSet<string>(StringComparer.Ordinal)

            element.EnumerateObject()
            |> Seq.tryPick (fun prop ->
                let next = path + "." + prop.Name

                if not (seen.Add prop.Name) then
                    Some(next + " is repeated")
                else
                    noDuplicates next prop.Value)
        | JsonValueKind.Array ->
            element.EnumerateArray()
            |> Seq.indexed
            |> Seq.tryPick (fun (i, item) -> noDuplicates $"%s{path}[%d{i}]" item)
        | _ -> None

    let private shapes = ConcurrentDictionary<Type, Shape>()

    let rec private buildShape (visiting: Type list) (target: Type) : Shape =
        if target = typeof<JsonElement> then
            RawElement
        elif target = typeof<string> then
            Leaf stringLeaf
        elif target = typeof<bool> then
            Leaf boolLeaf
        elif target = typeof<int> then
            Leaf int32Leaf
        elif target = typeof<int64> then
            Leaf int64Leaf
        elif target = typeof<float> then
            Leaf floatLeaf
        elif isOption target then
            Option(buildShape visiting (target.GetGenericArguments()[0]))
        elif target.GetCustomAttribute<JsonConverterAttribute>() <> null then
            Leaf noDuplicates
        elif FSharpType.IsRecord(target, true) then
            if List.contains target visiting then
                Deferred target
            else
                let next = target :: visiting
                let byName = Dictionary<string, Shape>(StringComparer.Ordinal)
                let required = ResizeArray<string>()

                for prop in FSharpType.GetRecordFields(target, true) do
                    let name =
                        match prop.GetCustomAttribute<JsonPropertyNameAttribute>() with
                        | null -> prop.Name
                        | attr -> attr.Name

                    let ft = prop.PropertyType
                    byName[name] <- buildShape next ft

                    if not (isOption ft) && ft <> typeof<JsonElement> then
                        required.Add name

                Record(required.ToArray(), byName)
        elif typeof<IEnumerable>.IsAssignableFrom target then
            let item = elementType target

            if
                genericIs item typedefof<KeyValuePair<_, _>>
                && item.GetGenericArguments()[0] = typeof<string>
            then
                StringMap(buildShape visiting (item.GetGenericArguments()[1]))
            else
                Sequence(buildShape visiting item)
        else
            Leaf noDuplicates

    let private shapeOf (target: Type) : Shape =
        shapes.GetOrAdd(target, Func<Type, Shape>(buildShape []))

    let rec private validate (path: string) (element: JsonElement) (shape: Shape) : string option =
        let checkObject (seen: HashSet<string>) onProperty =
            if element.ValueKind <> JsonValueKind.Object then
                wrongType path
            else
                element.EnumerateObject()
                |> Seq.tryPick (fun prop ->
                    let next = path + "." + prop.Name

                    if not (seen.Add prop.Name) then
                        Some(next + " is repeated")
                    else
                        onProperty next prop)

        match shape with
        | RawElement -> noDuplicates path element
        | Deferred target -> validate path element (shapeOf target)
        | _ when element.ValueKind = JsonValueKind.Null -> Some(path + " cannot be null")
        | Option inner -> validate path element inner
        | Leaf check -> check path element
        | Record(required, byName) ->
            let seen = HashSet<string>(StringComparer.Ordinal)

            checkObject seen (fun next prop ->
                match byName.TryGetValue prop.Name with
                | false, _ -> Some(next + " is not a known field")
                | true, fieldShape -> validate next prop.Value fieldShape)
            |> Option.orElseWith (fun () ->
                required
                |> Array.tryFind (seen.Contains >> not)
                |> Option.map (fun name -> path + "." + name + " is required"))
        | StringMap itemShape ->
            checkObject (HashSet<string>(StringComparer.Ordinal)) (fun next prop -> validate next prop.Value itemShape)
        | Sequence itemShape ->
            if element.ValueKind <> JsonValueKind.Array then
                wrongType path
            else
                element.EnumerateArray()
                |> Seq.indexed
                |> Seq.tryPick (fun (i, item) -> validate $"%s{path}[%d{i}]" item itemShape)

    let private tryWireReason (failure: exn | null) =
        Option.ofObj failure
        |> Option.bind (fun value ->
            match value.Data[wireReasonKey] with
            | :? string as reason -> Some reason
            | _ -> None)

    /// Creates a `JsonException` carrying a domain validation message that `StrictJson` reports under the failing JSON path.
    let wireFailure (reason: string) =
        let failure = JsonException reason
        failure.Data[wireReasonKey] <- reason
        failure

    /// Decode an element that an outer decoder has already parsed.
    let decodeElement<'T> (element: JsonElement) : Result<'T, string> =
        match validate "$" element (shapeOf typeof<'T>) with
        | Some message -> Error message
        | None ->
            try
                Ok(JsonSerializer.Deserialize(element, typeof<'T>, options) |> unbox<'T>)
            with :? JsonException as failure ->
                let path = failure.Path |> Option.ofObj |> Option.defaultValue "$"

                match
                    tryWireReason failure
                    |> Option.orElseWith (fun () -> tryWireReason failure.InnerException)
                with
                | Some reason -> Error(path + " " + reason)
                | None -> Error(path + " has the wrong value type")

    /// The text of a string element. Text with an unpaired surrogate escape is not valid text.
    let text (element: JsonElement) =
        if element.ValueKind = JsonValueKind.String then
            try
                JsonSerializer.Deserialize<string>(element, options) |> Option.ofObj
            with :? JsonException ->
                None
        else
            None

    /// Decode a JSON text. Repeated members are reported, with their path, when the element is decoded.
    let decode<'T> (json: string) : Result<'T, string> =
        try
            use document = JsonDocument.Parse json
            decodeElement<'T> document.RootElement
        with :? JsonException ->
            Error "$ is not valid JSON"

    /// Parse external JSON text that must be a JSON object with no repeated members or invalid UTF-16 names.
    let parseObject (kind: string) (raw: string | null) : Result<JsonElement, string> =
        match Option.ofObj raw with
        | None -> Error(kind + " must be valid JSON")
        | Some raw ->
            try
                let root =
                    JsonSerializer.Deserialize(raw, typeof<JsonElement>, strictElementOptions)
                    |> unbox<JsonElement>

                if root.ValueKind <> JsonValueKind.Object then
                    Error(kind + " must be a JSON object")
                else
                    Ok root
            with :? JsonException ->
                Error(kind + " must be valid JSON")

    /// Decode a Base64-encoded JSON cursor under a byte limit.
    let decodeCursor<'T> (maximumBytes: int) (name: string) (value: string) : Result<'T, string> =
        if Encoding.UTF8.GetByteCount value > maximumBytes then
            Error(name + " cursor is too large.")
        else
            let invalid () =
                Error("Invalid " + name.ToLowerInvariant() + " cursor.")

            let buffer = Array.zeroCreate<byte> ((value.Length * 3) / 4 + 4)
            let mutable written = 0

            if not (Convert.TryFromBase64String(value, Span buffer, &written)) then
                invalid ()
            else
                try
                    use document = JsonDocument.Parse(ReadOnlyMemory(buffer, 0, written))

                    decodeElement<'T> document.RootElement
                    |> Result.mapError (fun _ -> "Invalid " + name.ToLowerInvariant() + " cursor.")
                with :? JsonException ->
                    invalid ()

    /// Dispatch an already parsed object on its string member `tag`.
    /// Each case decoder receives the whole object, so its record includes the tag member.
    let decodeTaggedElement
        (tag: string)
        (cases: (string * (JsonElement -> Result<'T, string>)) list)
        (root: JsonElement)
        : Result<'T, string> =
        if root.ValueKind <> JsonValueKind.Object then
            Error "$ must be an object"
        else
            match root.EnumerateObject() |> Seq.filter (fun p -> p.Name = tag) |> Seq.toList with
            | _ :: _ :: _ -> Error($"$.%s{tag} is repeated")
            | [] -> Error($"$.%s{tag} is required")
            | [ prop ] when prop.Value.ValueKind = JsonValueKind.Null -> Error($"$.%s{tag} cannot be null")
            | [ prop ] when prop.Value.ValueKind = JsonValueKind.String ->
                // Unpaired surrogate escapes never name a case.
                let name = text prop.Value |> Option.defaultValue ""

                match cases |> List.tryFind (fun (case, _) -> case = name) with
                | Some(_, decodeCase) -> decodeCase root
                | None -> Error($"$.%s{tag} must be one of: " + (cases |> List.map fst |> String.concat ", "))
            | [ _ ] -> Error($"$.%s{tag} has the wrong value type")

    /// Decode an object whose string member `tag` selects the case decoder.
    /// Each case decoder receives the whole object, so its record includes the tag member.
    let decodeTagged (tag: string) (cases: (string * (JsonElement -> Result<'T, string>)) list) (json: string) =
        try
            use document = JsonDocument.Parse json
            decodeTaggedElement tag cases document.RootElement
        with :? JsonException ->
            Error "$ is not valid JSON"

    /// Move an error from a nested decoder under the member that held its element.
    let under (path: string) (message: string) =
        if message.StartsWith("$", StringComparison.Ordinal) then
            path + message.Substring 1
        else
            path + " " + message

    /// Decode a nested member, reporting errors under the member's path (for example `$.inputs.text`).
    let decodeMember<'T> (path: string) (element: JsonElement) : Result<'T, string> =
        decodeElement<'T> element |> Result.mapError (under path)
