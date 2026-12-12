namespace Galatea.Core

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open System.Text.RegularExpressions

module JsonSchema =
    let private at path detail = $"{path}: {detail}"
    let private indexPath path index = $"{path}/{index}"

    let private child path (name: string) =
        let prefix = TextBoundary.prefix 80 name
        let escaped = JsonEncodedText.Encode(prefix.Replace("~", "~0").Replace("/", "~1"))
        $"{path}/{escaped}" + (if prefix.Length < name.Length then "…" else "")

    let private every check values =
        values
        |> Seq.tryPick (fun value ->
            match check value with
            | Ok() -> None
            | Error problem -> Some problem)
        |> Option.fold (fun _ error -> Error error) (Ok())

    let private collect parse values =
        let entries = ResizeArray()

        every (parse >> Result.map entries.Add) values
        |> Result.map (fun () -> List.ofSeq entries)

    type private Number =
        | Decimal of decimal
        | Floating of float

    let private number (value: JsonElement) =
        match value.TryGetDecimal() with
        | true, exact when exact <> 0M -> Decimal exact
        | _ -> Floating(value.GetDouble())

    let private floating =
        function
        | Decimal value -> float value
        | Floating value -> value

    let private integral =
        function
        | Decimal value -> Decimal.Truncate value = value
        | Floating value -> Math.Truncate value = value

    let private decimalLimit = float Decimal.MaxValue

    let private compareDecimalToFloat (left: decimal) (right: float) =
        if right = 0. then
            compare left 0M
        elif right >= decimalLimit then
            -1
        elif right <= -decimalLimit then
            1
        elif abs right < 1e-28 then
            if left > 0M then 1 else -1
        else
            compare (float left) right

    let private compareNumbers left right =
        match left, right with
        | Decimal left, Decimal right -> compare left right
        | Decimal left, Floating right -> compareDecimalToFloat left right
        | Floating left, Decimal right -> -(compareDecimalToFloat right left)
        | Floating left, Floating right -> compare left right

    let private representable (value: JsonElement) =
        match number value with
        | Floating 0. ->
            // Both parsers can round a nonzero value to zero.
            let raw = value.GetRawText().AsSpan()
            let exponentAt = raw.IndexOfAny('e', 'E')
            let mantissa = if exponentAt < 0 then raw else raw.Slice(0, exponentAt)
            mantissa.IndexOfAnyInRange('1', '9') < 0
        | Floating value -> Double.IsFinite value
        | Decimal _ -> true

    let rec private equal (left: JsonElement) (right: JsonElement) =
        left.ValueKind = right.ValueKind
        && match left.ValueKind with
           | JsonValueKind.Number -> compareNumbers (number left) (number right) = 0
           | JsonValueKind.Array ->
               left.GetArrayLength() = right.GetArrayLength()
               && Seq.forall2 equal (left.EnumerateArray()) (right.EnumerateArray())
           | JsonValueKind.Object ->
               left.GetPropertyCount() = right.GetPropertyCount()
               && left.EnumerateObject()
                  |> Seq.forall (fun field ->
                      let found, value = right.TryGetProperty field.Name
                      found && equal field.Value value)
           | _ -> JsonElement.DeepEquals(left, right)

    let private utf8 = UTF8Encoding(false, true)

    let private withJson label maxBytes maxValues (text: string) apply =
        let mutable remaining = maxValues

        let rec inspect (value: JsonElement) =
            remaining <- remaining - 1

            if remaining < 0 then
                Error $"{label} exceeds {maxValues} values."
            else
                match value.ValueKind with
                | JsonValueKind.Number when not (representable value) ->
                    Error $"{label} contains a number outside the finite decimal or double range."
                | JsonValueKind.String ->
                    try
                        value.GetString() |> ignore
                        Ok()
                    with :? InvalidOperationException ->
                        Error $"{label} contains an invalid Unicode escape."
                | JsonValueKind.Array -> every inspect (value.EnumerateArray())
                | JsonValueKind.Object ->
                    every (fun (field: JsonProperty) -> inspect field.Value) (value.EnumerateObject())
                | _ -> Ok()

        let parsed =
            try
                if String.IsNullOrWhiteSpace text then
                    Error $"{label} must contain one JSON value."
                elif text.Length > maxBytes || utf8.GetByteCount text > maxBytes then
                    Error $"{label} exceeds {maxBytes} UTF-8 bytes."
                else
                    Ok(JsonDocument.Parse(text, JsonDocumentOptions(MaxDepth = 64, AllowDuplicateProperties = false)))
            with
            | :? EncoderFallbackException -> Error $"{label} is not valid UTF-8 text."
            | :? JsonException as error -> Error $"{label} is not valid JSON. {TextBoundary.prefix 300 error.Message}"
            | :? InvalidOperationException -> Error $"{label} contains an invalid Unicode escape in a property name."

        parsed
        |> Result.bind (fun document ->
            use document = document

            inspect document.RootElement
            |> Result.bind (fun () -> apply document.RootElement))

    type private Check = string -> JsonElement -> Result<unit, string>

    let private accept _ _ = Ok()
    let private reject detail path _ = Error(at path detail)

    let private test detail predicate path value =
        if predicate value then Ok() else reject detail path value

    let private only kind check path (value: JsonElement) =
        if value.ValueKind = kind then check path value else Ok()

    let private combination keyword (checks: Check list) path value =
        let passes check = check path value |> Result.isOk

        match keyword with
        | "allOf" -> every (fun check -> check path value) checks
        | "anyOf" when List.exists passes checks -> Ok()
        | "oneOf" ->
            match checks |> Seq.filter passes |> Seq.truncate 2 |> Seq.length with
            | 1 -> Ok()
            | 0 -> reject "Value does not match any oneOf schema." path value
            | _ -> reject "Value matches more than one oneOf schema." path value
        | _ -> reject "Value does not match any anyOf schema." path value

    let private unsupported =
        String.concat
            " "
            [
                "$ref $dynamicRef $recursiveRef $vocabulary prefixItems additionalItems unevaluatedItems unevaluatedProperties"
                "patternProperties propertyNames dependentRequired dependentSchemas dependencies minProperties maxProperties"
                "uniqueItems contains minContains maxContains multipleOf if then else divisibleBy disallow extends"
            ]
        |> fun names -> names.Split(' ') |> Set.ofArray

    let private types =
        Map
            [
                "null", JsonValueKind.Null
                "boolean", JsonValueKind.True
                "integer", JsonValueKind.Number
                "number", JsonValueKind.Number
                "string", JsonValueKind.String
                "array", JsonValueKind.Array
                "object", JsonValueKind.Object
            ]

    let private matchesType (value: JsonElement) name =
        match name, value.ValueKind with
        | "integer", JsonValueKind.Number -> integral (number value)
        | "boolean", JsonValueKind.False -> true
        | _ -> value.ValueKind = types[name]

    let private regexOptions =
        RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant

    let private compile (root: JsonElement) =
        let mutable patterns = 0

        let rec schema path (value: JsonElement) : Result<Check, string> =
            match value.ValueKind with
            | JsonValueKind.True -> Ok accept
            | JsonValueKind.False -> Ok(reject "The schema disallows this value.")
            | JsonValueKind.Object ->
                collect (rule path value) (value.EnumerateObject())
                |> Result.map (combination "allOf")
            | _ -> Error(at path "Expected a schema object or boolean.")

        and properties path (definition: JsonElement) =
            let _, props = definition.TryGetProperty "properties"
            let _, extra = definition.TryGetProperty "additionalProperties"
            let propertyPath = child path "properties"

            let defined =
                match props.ValueKind with
                | JsonValueKind.Undefined -> Ok Map.empty
                | JsonValueKind.Object ->
                    props.EnumerateObject()
                    |> collect (fun (field: JsonProperty) ->
                        schema (child propertyPath field.Name) field.Value
                        |> Result.map (fun rule -> field.Name, rule))
                    |> Result.map Map.ofList
                | _ -> Error(at propertyPath "Expected an object of property schemas.")

            let additional () =
                match extra.ValueKind with
                | JsonValueKind.Undefined -> Ok accept
                | JsonValueKind.False -> Ok(reject "Additional property is disallowed.")
                | _ -> schema (child path "additionalProperties") extra

            defined
            |> Result.bind (fun rules ->
                additional ()
                |> Result.map (fun extra ->
                    only JsonValueKind.Object (fun path input ->
                        input.EnumerateObject()
                        |> every (fun field ->
                            let check = Map.tryFind field.Name rules |> Option.defaultValue extra
                            check (child path field.Name) field.Value))))

        and rule parent (owner: JsonElement) (field: JsonProperty) =
            let keyword, value = field.Name, field.Value
            let path = child parent keyword
            let refused detail = Error(at path detail)
            let isArray = value.ValueKind = JsonValueKind.Array
            let nonempty = isArray && value.GetArrayLength() > 0
            let str (value: JsonElement) = value.GetString() |> nonNull

            let text (value: JsonElement) =
                if value.ValueKind = JsonValueKind.String then
                    Ok(str value)
                else
                    refused "Expected a string."

            let unique values =
                if List.length values = Set.count (Set.ofList values) then
                    Ok values
                else
                    refused "Entries must be unique."

            let typeName value =
                match text value with
                | Ok name when types.ContainsKey name -> Ok name
                | _ -> refused "Expected a JSON Schema type name."

            let compareBound order =
                match keyword with
                | "minItems"
                | "minLength"
                | "minimum" -> order >= 0
                | "exclusiveMinimum" -> order > 0
                | "exclusiveMaximum" -> order < 0
                | _ -> order <= 0

            let measured kind detail measure limit =
                Ok(only kind (test detail (fun input -> compareBound (compareNumbers (measure input) limit))))

            let limit =
                if value.ValueKind = JsonValueKind.Number then
                    Some(number value)
                else
                    None

            match keyword with
            | "properties" -> properties parent owner
            | "additionalProperties" when fst (owner.TryGetProperty "properties") -> Ok accept
            | "additionalProperties" -> properties parent owner
            | "type" when isArray && not nonempty -> refused "Expected a nonempty array."
            | "type" ->
                (if isArray then
                     collect typeName (value.EnumerateArray()) |> Result.bind unique
                 else
                     typeName value |> Result.map List.singleton)
                |> Result.map (fun names ->
                    let expected = String.concat " or " names
                    test $"Expected type {expected}." (fun input -> List.exists (matchesType input) names))
            | "required" when not isArray -> refused "Expected an array of unique property names."
            | "required" ->
                collect text (value.EnumerateArray())
                |> Result.bind unique
                |> Result.map (fun names ->
                    only JsonValueKind.Object (fun path input ->
                        let found = HashSet<string>(input.EnumerateObject() |> Seq.map _.Name)

                        names
                        |> every (fun name ->
                            test "Required property is missing." found.Contains (child path name) name)))
            | "items" ->
                schema path value
                |> Result.map (fun check ->
                    only JsonValueKind.Array (fun path input ->
                        input.EnumerateArray()
                        |> Seq.indexed
                        |> every (fun (i, item) -> check (indexPath path i) item)))
            | "minItems"
            | "maxItems"
            | "minLength"
            | "maxLength" ->
                match limit with
                | Some limit when integral limit && floating limit >= 0. ->
                    let items = keyword = "minItems" || keyword = "maxItems"

                    let measure (input: JsonElement) =
                        if items then
                            input.GetArrayLength()
                        else
                            (str input).EnumerateRunes() |> Seq.length

                    let detail = if items then "Array length" else "String length"
                    let kind = if items then JsonValueKind.Array else JsonValueKind.String
                    measured kind $"{detail} falls outside the allowed bounds." (measure >> decimal >> Decimal) limit
                | _ -> refused "Expected a nonnegative integer."
            | "minimum"
            | "maximum"
            | "exclusiveMinimum"
            | "exclusiveMaximum" ->
                match limit with
                | Some limit -> measured JsonValueKind.Number "Number falls outside the allowed bounds." number limit
                | None -> refused "Expected a number."
            | "pattern" ->
                text value
                |> Result.bind (fun pattern ->
                    if pattern.Length > 512 then
                        refused "Pattern exceeds 512 characters."
                    elif patterns >= 64 then
                        refused "Schema exceeds 64 patterns."
                    else
                        try
                            let regex = Regex(pattern, regexOptions, TimeSpan.FromMilliseconds 25.)
                            patterns <- patterns + 1
                            let matches input = regex.IsMatch(str input)
                            Ok(only JsonValueKind.String (test "String does not match pattern." matches))
                        with
                        | :? ArgumentException
                        | :? NotSupportedException ->
                            refused "Invalid or unsupported non-backtracking regular expression.")
            | "enum"
            | "allOf"
            | "anyOf"
            | "oneOf" when not nonempty -> refused "Expected a nonempty array."
            | "enum" ->
                Ok(test "Value does not match enum." (fun input -> value.EnumerateArray() |> Seq.exists (equal input)))
            | "const" -> Ok(test "Value does not match const." (equal value))
            | "allOf"
            | "anyOf"
            | "oneOf" ->
                value.EnumerateArray()
                |> Seq.indexed
                |> collect (fun (i, item) -> schema (indexPath path i) item)
                |> Result.map (combination keyword)
            | "not" ->
                schema path value
                |> Result.map (fun check path input ->
                    test "Value matches the disallowed schema in not." (check path >> Result.isError) path input)
            | _ when Set.contains keyword unsupported -> refused "Unsupported JSON Schema keyword."
            | _ -> Ok accept

        if root.ValueKind <> JsonValueKind.Object then
            Error "Schema $: Expected a JSON Schema object."
        else
            schema "$" root |> Result.mapError (fun problem -> $"Schema {problem}")

    let private withSchema text apply =
        withJson "Schema" 65_536 4_096 text apply

    let validateSchema (text: string) : Result<unit, string> =
        withSchema text compile |> Result.map ignore

    let validateOutput (schema: string) (text: string) : Result<JsonElement, string> =
        withSchema schema (fun root ->
            compile root
            |> Result.bind (fun run ->
                withJson "Output" 4_194_304 100_000 text (fun value ->
                    try
                        run "$" value
                        |> Result.map (fun () -> value.Clone())
                        |> Result.mapError (at "Output")
                    with :? RegexMatchTimeoutException ->
                        Error "Output: JSON Schema pattern matching exceeded its time limit.")))
