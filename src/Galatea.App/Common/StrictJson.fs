namespace Galatea.App.Common

open System
open System.Collections
open System.Collections.Concurrent
open System.Collections.Generic
open System.Reflection
open System.Runtime.InteropServices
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
        | Record of required: struct (string * int) array * byName: Dictionary<string, struct (int * Shape)>
        | TaggedUnion of tag: string * cases: Dictionary<string, Shape>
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

    let private codeUnit (raw: ReadOnlySpan<'T>) start =
        let mutable code = 0
        let mutable index = start

        while code >= 0 && index < start + 4 do
            let c = Int32.CreateTruncating raw[index]
            let digit = c - int '0'
            let letter = (c ||| 0x20) - int 'a'

            code <-
                if digit >= 0 && digit <= 9 then
                    (code <<< 4) + digit
                elif letter >= 0 && letter <= 5 then
                    (code <<< 4) + letter + 10
                else
                    -1

            index <- index + 1

        code

    let private isLowSurrogate code = code >= 0xDC00 && code <= 0xDFFF

    // JsonDocument checks JSON syntax. Unescaping property names and strings also requires paired surrogates.
    let private pairedEscapes (raw: ReadOnlySpan<'T>) (backslash: 'T) =
        let finish = raw.Length
        let mutable offset = 0
        let mutable valid = true

        while valid && offset < finish do
            let slash = raw.Slice(offset).IndexOf(backslash)

            if slash < 0 then
                offset <- finish
            else
                offset <- offset + slash + 1

                if offset = finish then
                    valid <- false
                else
                    let escape = Int32.CreateTruncating raw[offset]
                    offset <- offset + 1

                    if escape = int 'u' then
                        if finish - offset < 4 then
                            valid <- false
                        else
                            let code = codeUnit raw offset
                            offset <- offset + 4

                            if code >= 0xD800 && code <= 0xDBFF then
                                valid <-
                                    finish - offset >= 6
                                    && Int32.CreateTruncating raw[offset] = int '\\'
                                    && Int32.CreateTruncating raw[offset + 1] = int 'u'
                                    && isLowSurrogate (codeUnit raw (offset + 2))

                                if valid then
                                    offset <- offset + 6
                            else
                                valid <- code >= 0 && not (isLowSurrogate code)

        valid

    /// The text of a string element. Text with an unpaired surrogate escape is not valid text.
    let text (element: JsonElement) =
        if element.ValueKind = JsonValueKind.String then
            let raw = JsonMarshal.GetRawUtf8Value(element)

            if Unicode.Utf8.IsValid raw && pairedEscapes (raw.Slice(1, raw.Length - 2)) 0x5Cuy then
                Some(element.GetString() |> nonNull)
            else
                None
        else
            None

    let internal validPropertyName (property: JsonProperty) =
        let raw = JsonMarshal.GetRawUtf8PropertyName property
        Unicode.Utf8.IsValid raw && pairedEscapes raw 0x5Cuy

    let internal uniqueProperty (name: string) (root: JsonElement) =
        let mutable found = ValueNone
        let mutable repeated = false
        let mutable properties = root.EnumerateObject()

        while not repeated && properties.MoveNext() do
            let property = properties.Current

            if validPropertyName property && property.NameEquals name then
                if found.IsSome then
                    repeated <- true
                else
                    found <- ValueSome property.Value

        if repeated then
            Error("$." + name + " is repeated")
        else
            Ok found

    let private inspectObject path (seen: HashSet<string>) onProperty (element: JsonElement) =
        let mutable properties = element.EnumerateObject()
        let mutable error = None

        while error.IsNone && properties.MoveNext() do
            let property = properties.Current

            if validPropertyName property then
                let name = property.Name

                error <-
                    if seen.Add name then
                        onProperty name property.Value
                    else
                        Some(path + "." + name + " is repeated")
            else
                error <- Some(path + " is not valid JSON")

        error

    let private inspectArray (element: JsonElement) onItem =
        let mutable items = element.EnumerateArray()
        let mutable error = None
        let mutable index = 0

        while error.IsNone && items.MoveNext() do
            error <- onItem index items.Current
            index <- index + 1

        error

    let rec private noDuplicates path (element: JsonElement) : string option =
        match element.ValueKind with
        | JsonValueKind.Object ->
            inspectObject
                path
                (HashSet<string>(StringComparer.Ordinal))
                (fun name item -> noDuplicates (path + "." + name) item)
                element
        | JsonValueKind.Array -> inspectArray element (fun index item -> noDuplicates $"%s{path}[%d{index}]" item)
        | _ -> None

    let rec private buildShape unionFormat (visiting: Type list) (target: Type) : Shape =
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
            Option(buildShape unionFormat visiting (target.GetGenericArguments()[0]))
        elif target.GetCustomAttribute<JsonConverterAttribute>() <> null then
            Leaf noDuplicates
        elif List.contains target visiting then
            Deferred target
        elif FSharpType.IsRecord(target, true) then
            Record(recordShape unionFormat (target :: visiting) (FSharpType.GetRecordFields(target, true)))
        elif
            unionFormat |> Option.isSome
            && FSharpType.IsUnion(target, true)
            && not (typeof<IEnumerable>.IsAssignableFrom target)
        then
            let tag, caseName = Option.get unionFormat

            let unionCases = FSharpType.GetUnionCases(target, true)
            let cases = Dictionary<string, Shape>(unionCases.Length, StringComparer.Ordinal)

            for case in unionCases do
                let fields = case.GetFields()
                let required, byName = recordShape unionFormat (target :: visiting) fields
                let index = byName.Count
                byName.Add(tag, struct (index, Leaf stringLeaf))
                cases.Add(caseName case.Name, Record(Array.append [| struct (tag, index) |] required, byName))

            TaggedUnion(tag, cases)
        elif typeof<IEnumerable>.IsAssignableFrom target then
            let item = elementType target

            if
                genericIs item typedefof<KeyValuePair<_, _>>
                && item.GetGenericArguments()[0] = typeof<string>
            then
                StringMap(buildShape unionFormat visiting (item.GetGenericArguments()[1]))
            else
                Sequence(buildShape unionFormat visiting item)
        else
            Leaf noDuplicates

    and private recordShape unionFormat visiting (fields: PropertyInfo array) =
        let byName =
            Dictionary<string, struct (int * Shape)>(fields.Length, StringComparer.Ordinal)

        let required = ResizeArray<struct (string * int)>()

        for prop in fields do
            let name =
                match prop.GetCustomAttribute<JsonPropertyNameAttribute>() with
                | null -> prop.Name
                | attr -> attr.Name

            let ft = prop.PropertyType
            let index = byName.Count
            byName.Add(name, struct (index, buildShape unionFormat visiting ft))

            if not (isOption ft) && ft <> typeof<JsonElement> then
                required.Add(struct (name, index))

        required.ToArray(), byName

    let internal trySingle (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Number then
            match element.TryGetSingle() with
            | true, value -> Some value
            | false, _ -> None
        else
            None

    let internal tryInt32 (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Number then
            match element.TryGetInt32() with
            | true, value -> Some value
            | false, _ -> None
        else
            None

    let rec private validate shapeOf (path: string) (element: JsonElement) (shape: Shape) : string option =
        let checkObject seen onProperty =
            if element.ValueKind <> JsonValueKind.Object then
                wrongType path
            else
                inspectObject path seen onProperty element

        match shape with
        | RawElement -> noDuplicates path element
        | Deferred target -> validate shapeOf path element (shapeOf target)
        | _ when element.ValueKind = JsonValueKind.Null -> Some(path + " cannot be null")
        | Option inner -> validate shapeOf path element inner
        | Leaf check -> check path element
        | TaggedUnion(tag, cases) ->
            if element.ValueKind <> JsonValueKind.Object then
                wrongType path
            elif not (pairedEscapes (JsonMarshal.GetRawUtf8Value element) 0x5Cuy) then
                Some(path + " is not valid JSON")
            else
                let memberPath () = path + "." + tag

                match element.TryGetProperty tag with
                | false, _ -> Some(memberPath () + " is required")
                | true, value when value.ValueKind = JsonValueKind.String ->
                    match text value with
                    | Some name ->
                        match cases.TryGetValue name with
                        | true, shape -> validate shapeOf path element shape
                        | false, _ -> Some(memberPath () + " is not a known case")
                    | None -> Some(memberPath () + " is not a known case")
                | _ -> wrongType (memberPath ())
        | Record(required, byName) ->
            if element.ValueKind <> JsonValueKind.Object then
                wrongType path
            else
                let mutable seen = 0UL

                let extra =
                    if byName.Count > 64 then
                        Array.zeroCreate<bool> (byName.Count - 64)
                    else
                        Array.empty

                let contains index =
                    if index < 64 then
                        (seen &&& (1UL <<< index)) <> 0UL
                    else
                        extra[index - 64]

                let mutable properties = element.EnumerateObject()
                let mutable error = None

                while error.IsNone && properties.MoveNext() do
                    let property = properties.Current

                    if validPropertyName property then
                        let name = property.Name
                        let next = path + "." + name

                        match byName.TryGetValue name with
                        | false, _ -> error <- Some(next + " is not a known field")
                        | true, struct (index, _) when contains index -> error <- Some(next + " is repeated")
                        | true, struct (index, fieldShape) ->
                            if index < 64 then
                                seen <- seen ||| (1UL <<< index)
                            else
                                extra[index - 64] <- true

                            error <- validate shapeOf next property.Value fieldShape
                    else
                        error <- Some(path + " is not valid JSON")

                let mutable index = 0

                while error.IsNone && index < required.Length do
                    let struct (name, slot) = required[index]

                    if not (contains slot) then
                        error <- Some(path + "." + name + " is required")

                    index <- index + 1

                error
        | StringMap itemShape ->
            checkObject (HashSet<string>(StringComparer.Ordinal)) (fun name value ->
                validate shapeOf (path + "." + name) value itemShape)
        | Sequence itemShape ->
            if element.ValueKind <> JsonValueKind.Array then
                wrongType path
            else
                inspectArray element (fun index item -> validate shapeOf $"%s{path}[%d{index}]" item itemShape)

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

    type internal Decoder(options: JsonSerializerOptions, ?unionFormat: string * (string -> string)) =
        let shapes = ConcurrentDictionary<Type, Shape>()

        let shapeOf (target: Type) =
            shapes.GetOrAdd(target, Func<Type, Shape>(buildShape unionFormat []))

        member _.Decode(target: Type, element: JsonElement) : Result<obj | null, string> =
            match validate shapeOf "$" element (shapeOf target) with
            | Some message -> Error message
            | None ->
                try
                    Ok(JsonSerializer.Deserialize(element, target, options))
                with :? JsonException as failure ->
                    let path = failure.Path |> Option.ofObj |> Option.defaultValue "$"

                    match
                        tryWireReason failure
                        |> Option.orElseWith (fun () -> tryWireReason failure.InnerException)
                    with
                    | Some reason -> Error(path + " " + reason)
                    | None -> Error(path + " has the wrong value type")

        member this.Decode<'T>(element: JsonElement) : Result<'T, string> =
            this.Decode(typeof<'T>, element) |> Result.map unbox<'T>

    let private decoder = Decoder options

    /// Decode an element that an outer decoder has already parsed.
    let decodeElement<'T> (element: JsonElement) = decoder.Decode<'T> element

    /// Decode a JSON text. Repeated members are reported, with their path, when the element is decoded.
    let decode<'T> (json: string) : Result<'T, string> =
        try
            use document = JsonDocument.Parse json
            decodeElement<'T> document.RootElement
        with :? JsonException ->
            Error "$ is not valid JSON"

    let private deserializeElement<'T> (raw: string) : 'T =
        match JsonSerializer.Deserialize<'T>(raw, strictElementOptions) with
        | null -> invalidOp "Expected a JSON element, including for JSON null."
        | value -> value

    /// Parse external JSON with unique members and valid UTF-16 names.
    let internal parseElement (kind: string) (raw: string | null) : Result<JsonElement, string> =
        match Option.ofObj raw with
        | None -> Error(kind + " must be valid JSON")
        | Some raw ->
            try
                Ok(deserializeElement<JsonElement> raw)
            with :? JsonException ->
                Error(kind + " must be valid JSON")

    /// Parse external JSON text that must be a JSON object.
    let parseObject (kind: string) (raw: string | null) : Result<JsonElement, string> =
        parseElement kind raw
        |> Result.bind (fun root ->
            if root.ValueKind = JsonValueKind.Object then
                Ok root
            else
                Error(kind + " must be a JSON object"))

    /// The callback may use the object until it returns. Clone any element kept beyond that scope.
    let internal withParsedObject kind (raw: string) consume =
        let parsed =
            if not (pairedEscapes (raw.AsSpan()) '\\') then
                Error(kind + " must be valid JSON")
            else
                try
                    Ok(JsonDocument.Parse(raw, JsonDocumentOptions(AllowDuplicateProperties = false)))
                with
                | :? JsonException
                | :? ArgumentException -> Error(kind + " must be valid JSON")

        parsed
        |> Result.bind (fun document ->
            use document = document
            let root = document.RootElement

            if root.ValueKind = JsonValueKind.Object then
                Ok(consume root)
            else
                Error(kind + " must be a JSON object"))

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

    /// Move an error from a nested decoder under the member that held its element.
    let under (path: string) (message: string) =
        if message.StartsWith("$", StringComparison.Ordinal) then
            path + message.Substring 1
        else
            path + " " + message

    /// Decode a nested member, reporting errors under the member's path (for example `$.inputs.text`).
    let decodeMember<'T> (path: string) (element: JsonElement) : Result<'T, string> =
        decodeElement<'T> element |> Result.mapError (under path)
