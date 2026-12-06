namespace Galatea.App.Common

open System
open System.Buffers
open System.Collections.Generic
open System.Collections.Frozen
open System.Text.Json
open System.Text.Json.Nodes
open ResultWorkflow

module JsonCodec =
    type DecodeError =
        {
            path: string
            message: string
        }

        override this.ToString() = this.path + " " + this.message

    let private error path message =
        Error { path = path; message = message }

    type private Definitions = Dictionary<string, obj * JsonNode option>
    type private Schema = Definitions -> JsonNode

    [<NoEquality; NoComparison>]
    type Codec<'T> =
        private
            {
                write: Utf8JsonWriter -> 'T -> unit
                read: string -> JsonElement -> Result<'T, DecodeError>
                schema: Schema
            }

    let private codec write read schema =
        {
            write = write
            read = read
            schema = schema
        }

    let private textNode (s: string) = JsonValue.Create s :> JsonNode

    let private schemaObject (fields: (string * JsonNode) list) =
        let schema = JsonObject()

        for key, value in fields do
            schema.Add(key, value)

        schema :> JsonNode

    let private kind name = schemaObject [ "type", textNode name ]

    let private identifierChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_".AsSpan())

    let private propertyPath path (key: string) =
        let simple =
            key.Length > 0
            && not (Char.IsAsciiDigit key[0])
            && not (key.AsSpan().ContainsAnyExcept identifierChars)

        if simple then
            path + "." + key
        else
            path + "[\"" + JsonEncodedText.Encode(key).ToString() + "\"]"

    let private atProperty path key (failure: DecodeError) =
        { failure with
            path = propertyPath path key + failure.path
        }

    let private readProperty path key read element =
        match read "" element with
        | Ok _ as value -> value
        | Error failure -> Error(atProperty path key failure)

    let encode codec = codec.write
    let decode codec = codec.read "$"
    let private maxDepth = 64
    let private documentOptions = JsonDocumentOptions(MaxDepth = maxDepth)
    let compact = JsonWriterOptions(MaxDepth = maxDepth)

    /// Checks a locally built form against the same field constraints as its wire representation.
    let checkValue codec value =
        try
            use writer = new Utf8JsonWriter(System.IO.Stream.Null, compact)
            encode codec writer value
            Ok value
        with :? ArgumentException as error ->
            Error error.Message

    let internal withCompactBytes prepared inner =
        let write (writer: Utf8JsonWriter) value =
            match prepared value with
            | Some(bytes: ReadOnlyMemory<byte>) when writer.Options = compact ->
                writer.WriteRawValue(bytes.Span, skipInputValidation = true)
            | _ -> inner.write writer value

        { inner with write = write }

    let indented =
        JsonWriterOptions(MaxDepth = maxDepth, Indented = true, NewLine = "\n")

    let internal writeMemory options write =
        let bytes = ArrayBufferWriter<byte>()
        use writer = new Utf8JsonWriter(bytes, options)
        write writer
        writer.Flush()
        bytes.WrittenMemory

    let writeBytes options write = (writeMemory options write).ToArray()

    let writeString options write =
        Utf8.decodeSpan ((writeMemory options write).Span)

    let writeElement write =
        JsonElement.Parse((writeMemory compact write).Span, documentOptions)

    let internal encodeToMemory codec value =
        writeMemory compact (fun w -> encode codec w value)

    let encodeToBytes codec value =
        writeBytes compact (fun w -> encode codec w value)

    let encodeToString codec value =
        writeString compact (fun w -> encode codec w value)

    let decodeText codec (text: string) =
        let parsed =
            try
                Ok(JsonDocument.Parse(text, documentOptions))
            with
            | :? JsonException
            | :? ArgumentException -> error "$" "is not valid JSON"

        parsed |> Result.bind (fun doc -> use d = doc in decode codec d.RootElement)

    let private decodeBytesWith limit read (bytes: ReadOnlyMemory<byte>) =
        if bytes.Length > limit then
            error "$" $"exceeds {limit} UTF-8 bytes"
        else
            let parsed =
                try
                    Ok(JsonDocument.Parse(bytes, documentOptions))
                with :? JsonException as e ->
                    error (defaultArg (Option.ofObj e.Path) "$") e.Message

            parsed |> Result.bind (fun doc -> use d = doc in read d.RootElement)

    let decodeBytes limit codec bytes =
        decodeBytesWith limit (decode codec) bytes

    let toJsonSchema codec =
        let defs = Definitions(StringComparer.Ordinal)
        let schema = codec.schema defs
        schema["$schema"] <- textNode "https://json-schema.org/draft/2020-12/schema"

        if defs.Count > 0 then
            let values = JsonObject()

            for KeyValue(name, (_, body)) in defs do
                values.Add(name, body.Value)

            schema["$defs"] <- values

        schema

    let private scalar name write tryRead keywords =
        let read path e =
            match tryRead e with
            | Some x -> Ok x
            | None -> error path "has the wrong value type"

        codec write read (fun _ -> schemaObject (("type", textNode name) :: keywords ()))

    let string =
        let write (w: Utf8JsonWriter) value =
            Utf8.byteCount value |> ignore
            w.WriteStringValue value

        scalar "string" write StrictJson.text (fun () -> [])

    let bool =
        scalar
            "boolean"
            (fun w (v: bool) -> w.WriteBooleanValue v)
            (fun e ->
                match e.ValueKind with
                | JsonValueKind.True -> Some true
                | JsonValueKind.False -> Some false
                | _ -> None)
            (fun () -> [])

    let private tryValue (ok, value) = if ok then Some value else None

    let private number kind write read limits =
        let tryNumber (e: JsonElement) =
            if e.ValueKind = JsonValueKind.Number then
                read e |> tryValue
            else
                None

        scalar kind write tryNumber limits

    let private numericLimits lower upper (low: string) (high: string) () =
        [
            lower, JsonNode.Parse(low) |> nonNull
            upper, JsonNode.Parse(high) |> nonNull
        ]

    // JSON Schema describes numerical bounds. Configuration integers also require integer token syntax.
    let private whole low high read write =
        number "integer" write read (numericLimits "minimum" "maximum" (Operators.string low) (Operators.string high))

    let int =
        whole Int32.MinValue Int32.MaxValue _.TryGetInt32() (fun w (i: int) -> w.WriteNumberValue i)

    let int64 =
        whole Int64.MinValue Int64.MaxValue _.TryGetInt64() (fun w (i: int64) -> w.WriteNumberValue i)

    // The readers round to nearest. Overflow starts halfway beyond the largest
    // magnitude, including the midpoint (the maximum significand is odd).
    let private rounded edge read write =
        number "number" write read (numericLimits "exclusiveMinimum" "exclusiveMaximum" ("-" + edge) edge)

    let single =
        let overflow = (2I ** 128) - (2I ** 103)

        let read (e: JsonElement) =
            let ok, v = e.TryGetSingle()
            ok && Single.IsFinite v, v

        rounded (overflow.ToString(Globalization.CultureInfo.InvariantCulture)) read (fun w (v: float32) ->
            w.WriteNumberValue v)

    let float =
        let overflow = (2I ** 1024) - (2I ** 970)

        let read (e: JsonElement) =
            let ok, v = e.TryGetDouble()
            ok && Double.IsFinite v, v

        rounded (overflow.ToString(Globalization.CultureInfo.InvariantCulture)) read (fun w (v: float) ->
            w.WriteNumberValue v)

    let decimal =
        let overflow =
            Decimal.MaxValue.ToString(Globalization.CultureInfo.InvariantCulture) + ".5"

        rounded overflow _.TryGetDecimal() (fun w (v: decimal) -> w.WriteNumberValue v)

    let guid =
        let read (e: JsonElement) =
            StrictJson.text e |> Option.bind (fun _ -> e.TryGetGuid() |> tryValue)

        let pattern = "^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}(?![\\s\\S])"
        scalar "string" (fun w (v: Guid) -> w.WriteStringValue v) read (fun () -> [ "pattern", textNode pattern ])

    let imap forward backward inner =
        codec (fun w x -> inner.write w (backward x)) (fun p e -> inner.read p e |> Result.map forward) inner.schema

    let tryMap forward backward inner =
        let read path element =
            inner.read path element
            |> Result.bind (fun value ->
                forward value
                |> Result.mapError (fun message -> { path = path; message = message }))

        codec (fun writer value -> inner.write writer (backward value)) read inner.schema

    // A refinement binds its wire keywords to the corresponding wire representation before imap.
    [<NoEquality; NoComparison>]
    type Constraint<'T> = private Constraint of Codec<'T> * ('T -> bool) * (unit -> (string * JsonNode) list)

    let private bounds fromKey toKey count low high inner =
        if low > high || (fromKey <> "minimum" && low < 0) then
            invalidArg "low" "Invalid bounds."

        let accepts x =
            let n = count x in n >= low && n <= high

        let keyword key (v: int) = key, JsonValue.Create v :> JsonNode
        Constraint(inner, accepts, fun () -> [ keyword fromKey low; keyword toKey high ])

    let private refineWith message (Constraint(inner, accepts, keywords)) =
        let write w x =
            if not (accepts x) then
                invalidArg "value" message

            inner.write w x

        let read p e =
            inner.read p e
            |> Result.bind (fun x -> if accepts x then Ok x else error p message)

        codec write read (fun defs ->
            schemaObject [ "allOf", JsonArray(inner.schema defs, schemaObject (keywords ())) ])

    let refine constraintValue =
        refineWith "is outside the allowed range" constraintValue

    let intRange low high =
        bounds "minimum" "maximum" id low high int

    let int64Range (low: int64) (high: int64) =
        if low > high then
            invalidArg "low" "Invalid bounds."

        Constraint(
            int64,
            (fun value -> value >= low && value <= high),
            fun () ->
                [
                    "minimum", JsonValue.Create low :> JsonNode
                    "maximum", JsonValue.Create high :> JsonNode
                ]
        )

    let stringPattern pattern (inner: Codec<string>) =
        let regex =
            Text.RegularExpressions.Regex(pattern, Text.RegularExpressions.RegexOptions.CultureInvariant)

        Constraint(inner, regex.IsMatch, fun () -> [ "pattern", textNode pattern ])
        |> refineWith (
            if pattern = @"\S" then
                "must contain a non-whitespace character."
            else
                "does not match the required pattern."
        )

    let stringLength low high =
        bounds "minLength" "maxLength" UnicodeText.scalarCount low high string

    /// JSON Schema counts characters. The extension records the tighter UTF-8 wire limit.
    let utf8String maximum =
        let schema () =
            [
                "maxLength", JsonValue.Create(maximum: int) :> JsonNode
                "x-maxUtf8Bytes", JsonValue.Create maximum :> JsonNode
            ]

        Constraint(string, (fun value -> Utf8.byteCount value <= maximum), schema)
        |> refineWith $"must fit within {maximum} UTF-8 bytes."

    let internal patternedValue pattern schemaBase parse print =
        let value = tryMap parse print string

        { value with
            schema = (stringPattern pattern schemaBase).schema
        }

    /// Application checks run after structural decoding. Arbitrary predicates have no general JSON Schema translation.
    let validate check codec element =
        decode codec element
        |> Result.bind (fun x -> check x |> Result.mapError (fun msg -> { path = "$"; message = msg }))

    let internal enumerationWithError message entries =
        let keys = Dictionary<string, _>(StringComparer.Ordinal)

        let values =
            Dictionary<struct (_ * unit), struct (string * JsonEncodedText)>(HashIdentity.Structural)

        for value, key in entries do
            keys.Add(key, value)

            values.TryAdd(struct (value, ()), struct (key, JsonEncodedText.Encode key))
            |> ignore

        let byKey = keys.ToFrozenDictionary(StringComparer.Ordinal)
        let byValue = values.ToFrozenDictionary(values.Comparer)

        let write (w: Utf8JsonWriter) x =
            let struct (raw, encoded) = byValue[struct (x, ())]

            if isNull w.Options.Encoder then
                w.WriteStringValue encoded
            else
                w.WriteStringValue raw

        let read p e =
            string.read p e
            |> Result.bind (fun key ->
                match byKey.TryGetValue key with
                | true, x -> Ok x
                | _ -> error p message)

        codec write read (fun _ ->
            schemaObject [ "enum", JsonArray(entries |> List.map (snd >> textNode) |> List.toArray) ])

    let enumeration entries =
        enumerationWithError "is not a known value" entries

    let option inner =
        let write (w: Utf8JsonWriter) =
            function
            | Some x -> inner.write w x
            | None -> w.WriteNullValue()

        let read p (e: JsonElement) =
            if e.ValueKind = JsonValueKind.Null then
                Ok None
            else
                inner.read p e |> Result.map Some

        codec write read (fun defs -> schemaObject [ "anyOf", JsonArray(inner.schema defs, kind "null") ])

    let private readObject p (e: JsonElement) read =
        result {
            if e.ValueKind <> JsonValueKind.Object then
                return! error p "must be an object"

            let values = Dictionary<string, _>(StringComparer.Ordinal)

            for field in e.EnumerateObject() do
                if not (StrictJson.validPropertyName field) then
                    return! error p "contains an invalid property name"

                let key = field.Name

                if values.ContainsKey key then
                    return! error (propertyPath p key) "is repeated"

                let! x = readProperty p key read field.Value
                values.Add(key, x)

            return values
        }

    let private readArray p (e: JsonElement) read =
        result {
            if e.ValueKind <> JsonValueKind.Array then
                return! error p "must be an array"

            let values = ResizeArray()

            for v in e.EnumerateArray() do
                let! x = read $"{p}[{values.Count}]" v
                values.Add x

            return values.ToArray()
        }

    let rawJson =
        let rec check depth p (e: JsonElement) =
            match e.ValueKind with
            | JsonValueKind.Object
            | JsonValueKind.Array when depth >= maxDepth -> error p "exceeds the maximum JSON depth"
            | JsonValueKind.Object -> readObject p e (check (depth + 1)) |> Result.map ignore
            | JsonValueKind.Array -> readArray p e (check (depth + 1)) |> Result.map ignore
            | JsonValueKind.String -> string.read p e |> Result.map ignore
            | JsonValueKind.Undefined -> error p "is undefined"
            | _ -> Ok()

        let write (w: Utf8JsonWriter) value =
            match check w.CurrentDepth "$" value with
            | Error reason -> invalidArg "value" (reason.ToString())
            | Ok() -> value.WriteTo w

        codec write (fun p e -> check 0 p e |> Result.map (fun () -> e.Clone())) (fun _ -> schemaObject [])

    let private writeObject emit (w: Utf8JsonWriter) x =
        w.WriteStartObject()
        emit w x
        w.WriteEndObject()

    let array inner =
        let write (w: Utf8JsonWriter) xs =
            w.WriteStartArray()

            for x in xs do
                inner.write w x

            w.WriteEndArray()

        codec write (fun p e -> readArray p e inner.read) (fun defs ->
            schemaObject [ "type", textNode "array"; "items", inner.schema defs ])

    let list inner =
        let items = array inner

        let write (w: Utf8JsonWriter) xs =
            w.WriteStartArray()

            for x in xs do
                inner.write w x

            w.WriteEndArray()

        codec write (fun p e -> items.read p e |> Result.map Array.toList) items.schema

    let dict inner : Codec<IDictionary<string, 'T>> =
        let emit (w: Utf8JsonWriter) (xs: IDictionary<_, _>) =
            for KeyValue(k, x) in xs do
                Utf8.byteCount k |> ignore
                w.WritePropertyName(k: string)
                inner.write w x

        let read p e =
            readObject p e inner.read |> Result.map (fun xs -> xs :> IDictionary<_, _>)

        codec (writeObject emit) read (fun defs ->
            schemaObject [ "type", textNode "object"; "additionalProperties", inner.schema defs ])

    let map inner =
        dict inner
        |> imap (Seq.map (fun (KeyValue(k, x)) -> k, x) >> Map.ofSeq) (fun m -> m :> IDictionary<_, _>)

    let arrayLength low high item =
        bounds "minItems" "maxItems" Array.length low high (array item)

    let nonemptyList inner =
        Constraint(
            list inner,
            (List.isEmpty >> not),
            fun () ->
                [
                    "minItems", JsonValue.Create 1 :> JsonNode
                    "maxItems", JsonValue.Create Int32.MaxValue :> JsonNode
                ]
        )
        |> refine

    let uniqueList inner =
        Constraint(
            inner,
            (fun values -> Set.count (Set.ofList values) = List.length values),
            fun () -> [ "uniqueItems", JsonValue.Create true :> JsonNode ]
        )
        |> refineWith "has duplicate entries."

    let mapSize low high item =
        bounds "minProperties" "maxProperties" Map.count low high (map item)

    type private Members = Dictionary<string, JsonElement>

    [<NoEquality; NoComparison>]
    type Fields<'R, 'C> =
        private
            {
                properties: (string * bool * Schema) list
                emit: Utf8JsonWriter -> 'R -> unit
                build: string -> Members -> Result<'C, DecodeError>
            }

    let record construct =
        {
            properties = []
            emit = (fun _ _ -> ())
            build = fun _ _ -> Ok construct
        }

    let private field name required inner present absent get prev =
        if prev.properties |> List.exists (fun (k, _, _) -> k = name) then
            invalidArg "name" "Duplicate codec field."

        let encoded = JsonEncodedText.Encode(name: string)

        let emit w r =
            prev.emit w r

            get r
            |> Option.iter (fun x ->
                if isNull w.Options.Encoder then
                    w.WritePropertyName encoded
                else
                    w.WritePropertyName name

                inner.write w x)

        let build p (xs: Members) =
            result {
                match xs.TryGetValue name with
                | true, e ->
                    let! value = readProperty p name inner.read e
                    let! construct = prev.build p xs
                    return construct (present value)
                | _ ->
                    let! construct = prev.build p xs
                    let! value = absent () |> Result.mapError (atProperty p name)
                    return construct value
            }

        {
            properties = (name, required, inner.schema) :: prev.properties
            emit = emit
            build = build
        }

    let req name inner get =
        field name true inner id (fun () -> error "" "is required") (get >> Some)

    let opt name inner get =
        field name false inner Some (fun _ -> Ok None) get

    let optDefault name fallback inner get =
        let encoded = writeElement (fun w -> inner.write w fallback)

        match decode inner encoded with
        | Error reason -> invalidArg "fallback" (reason.ToString())
        | Ok _ -> ()

        field name false inner id (fun _ -> Ok fallback) (fun r ->
            let x = get r in if x = fallback then None else Some x)

    let private objectSchema properties defs =
        let props, required = JsonObject(), JsonArray()

        for (name: string), req, shape in List.rev properties do
            props.Add(name, (shape defs: JsonNode))

            if req then
                required.Add(textNode name)

        schemaObject
            [
                "type", textNode "object"
                "properties", props
                "required", required
                "additionalProperties", JsonValue.Create false
            ]

    let private build fields =
        let known =
            (fields.properties |> Seq.map (fun (k, _, _) -> k)).ToFrozenSet(StringComparer.Ordinal)

        fun path (xs: Members) ->
            let mutable unknown = None

            for key in xs.Keys do
                if unknown.IsNone && not (known.Contains key) then
                    unknown <- Some key

            match unknown with
            | Some key -> error (propertyPath path key) "is not a known field"
            | None -> fields.build path xs

    let private objectRead build path e =
        readObject path e (fun _ -> Ok) |> Result.bind (build path)

    let objectCodec fields =
        codec (writeObject fields.emit) (objectRead (build fields)) (objectSchema fields.properties)

    let internal inputReq name inner =
        field name true inner id (fun () -> error "" "is required") (fun () -> None)

    let internal inputOpt name inner =
        field name false inner Some (fun _ -> Ok None) (fun () -> None)

    let internal decodeObjectBytes limit (fields: Fields<unit, 'T>) bytes =
        decodeBytesWith limit (objectRead (build fields) "$") bytes

    let private objectRule accepts message keywords inner =
        let checkedCodec = Constraint(inner, accepts, keywords) |> refineWith message

        { checkedCodec with
            schema =
                fun defs ->
                    let shape = inner.schema defs

                    for key, rule in keywords () do
                        shape.AsObject().Add(key, rule)

                    shape
        }

    let exclusiveFields first second bothPresent =
        objectRule (bothPresent >> not) ($"cannot contain both {first} and {second}.") (fun () ->
            [
                "not", schemaObject [ "required", JsonArray(textNode first, textNode second) ]
            ])

    let internal objectVariants cases inner =
        { inner with
            schema =
                fun defs ->
                    let shape = inner.schema defs

                    let strings keys =
                        JsonArray(keys |> List.map textNode |> List.toArray)

                    let variant (tags, required, absent) =
                        schemaObject
                            [
                                if not (List.isEmpty required) then
                                    "required", strings required
                                if not (List.isEmpty absent) then
                                    "not",
                                    schemaObject
                                        [
                                            "anyOf",
                                            JsonArray(
                                                absent
                                                |> List.map (fun key -> schemaObject [ "required", strings [ key ] ])
                                                |> List.toArray
                                            )
                                        ]
                                if not (List.isEmpty tags) then
                                    "properties",
                                    schemaObject (
                                        tags
                                        |> List.map (fun (key, allowed) ->
                                            key, schemaObject [ "enum", strings allowed ])
                                    )
                            ]

                    shape.AsObject().Add("oneOf", JsonArray(cases |> List.map variant |> List.toArray))
                    shape
        }

    let requiresTrue field flag valid =
        objectRule valid ($"{field} requires {flag} to be true.") (fun () ->
            [
                "if", schemaObject [ "required", JsonArray(textNode field) ]
                "then",
                schemaObject
                    [
                        "required", JsonArray(textNode flag)
                        "properties", schemaObject [ flag, schemaObject [ "const", JsonValue.Create true ] ]
                    ]
            ])

    [<NoEquality; NoComparison>]
    type Case<'T> =
        private
            {
                tag: string
                encodedTag: JsonEncodedText
                properties: (string * bool * Schema) list
                parse: string -> Members -> Result<'T, DecodeError>
            }

    [<NoEquality; NoComparison>]
    type Selected<'T> = private Selected of Case<'T> * (Utf8JsonWriter -> unit)

    let case name inject (fields: Fields<'Payload, 'Payload>) =
        let build = build fields

        let c =
            {
                tag = name
                encodedTag = JsonEncodedText.Encode(name: string)
                properties = fields.properties
                parse = fun p xs -> build p xs |> Result.map inject
            }

        c, fun payload -> Selected(c, fun w -> fields.emit w payload)

    let tagged (tag: string) cases select =
        let encoded = JsonEncodedText.Encode tag
        let names = Dictionary<string, _>(StringComparer.Ordinal)

        for c in cases do
            if c.properties |> List.exists (fun (k, _, _) -> k = tag) then
                invalidArg "tag" "Tag collides with a field."

            names.Add(c.tag, c)

        if names.Count = 0 then
            invalidArg "cases" "Expected at least one case."

        let byName = names.ToFrozenDictionary(StringComparer.Ordinal)

        let emit (w: Utf8JsonWriter) v =
            let (Selected(c, write)) = select v

            if not (Object.ReferenceEquals(byName[c.tag], c)) then
                invalidOp "Unregistered case."

            if isNull w.Options.Encoder then
                w.WriteString(encoded, c.encodedTag)
            else
                w.WriteString(tag, c.tag)

            write w

        let parse p (xs: Members) =
            result {
                match xs.TryGetValue tag with
                | false, _ -> return! error (propertyPath p tag) "is required"
                | true, v ->
                    let! key = readProperty p tag string.read v

                    match byName.TryGetValue key with
                    | false, _ -> return! error (propertyPath p tag) "is not a known case"
                    | true, c ->
                        xs.Remove tag |> ignore
                        return! c.parse p xs
            }

        let schema defs =
            let variant c =
                objectSchema ((tag, true, fun _ -> schemaObject [ "const", textNode c.tag ]) :: c.properties) defs

            schemaObject [ "oneOf", JsonArray(cases |> List.map variant |> List.toArray) ]

        codec (writeObject emit) (objectRead parse) schema

    /// A literal member belongs to the object shape and carries no application state.
    let literalField name value inner (prev: Fields<'R, 'C>) =
        let encoded = writeElement (fun w -> inner.write w value)

        let literal =
            codec
                inner.write
                (fun p e ->
                    inner.read p e
                    |> Result.bind (fun actual ->
                        if actual = value then
                            Ok value
                        else
                            error p "has the wrong value"))
                (fun _ -> schemaObject [ "const", JsonNode.Parse(encoded.GetRawText()) |> nonNull ])

        let add =
            {
                properties = prev.properties
                emit = prev.emit
                build = fun p xs -> prev.build p xs |> Result.map (fun x _ -> x)
            }

        req name literal (fun _ -> value) add

    [<NoEquality; NoComparison>]
    type Variant<'T> =
        private
            {
                name: string
                readVariant: string -> JsonElement -> Result<'T, DecodeError>
                shape: Schema
            }

    [<NoEquality; NoComparison>]
    type VariantWriter<'T> = private VariantWriter of Variant<'T> * (Utf8JsonWriter -> unit)

    let variant name inject inner =
        let v =
            {
                name = name
                readVariant = fun p e -> inner.read p e |> Result.map inject
                shape = inner.schema
            }

        v, fun payload -> VariantWriter(v, fun w -> inner.write w payload)

    let variants discriminatorPath discriminate (cases: Variant<'T> list) select =
        let names = Dictionary<string, Variant<'T>>(StringComparer.Ordinal)

        for variant in cases do
            names[variant.name] <- variant

        let byName = names.ToFrozenDictionary(StringComparer.Ordinal)

        let write w value =
            let (VariantWriter(c, emit)) = select value

            if not (Object.ReferenceEquals(c, byName[c.name])) then
                invalidOp "Unregistered variant."

            emit w

        let read p e =
            match discriminate e with
            | Some name ->
                match byName.TryGetValue name with
                | true, variant -> variant.readVariant p e
                | _ -> error (List.fold propertyPath p discriminatorPath) "is not a known case"
            | None -> error (List.fold propertyPath p discriminatorPath) "is required and must be a unique string"

        codec write read (fun defs ->
            schemaObject
                [
                    "oneOf", JsonArray(cases |> List.map (fun c -> c.shape defs) |> List.toArray)
                ])

    type private Delayed<'T>(name: string, make: Codec<'T> -> Codec<'T>) as this =
        let body = lazy (make this.Codec)

        let schema (defs: Definitions) =
            match defs.TryGetValue name with
            | true, (owner, _) when not (Object.ReferenceEquals(owner, this)) ->
                invalidOp ("Duplicate schema name: " + name)
            | true, _ -> ()
            | false, _ ->
                defs.Add(name, (this, None))
                defs[name] <- this, Some(body.Value.schema defs)

            schemaObject
                [
                    "$ref", textNode ("#/$defs/" + Uri.EscapeDataString(name.Replace("~", "~0").Replace("/", "~1")))
                ]

        member _.Codec =
            codec (fun w x -> body.Value.write w x) (fun p e -> body.Value.read p e) schema

    let delay name make = Delayed(name, make).Codec

    let named name inner = delay name (fun _ -> inner)
