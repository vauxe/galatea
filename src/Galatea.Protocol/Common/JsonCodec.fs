namespace Galatea.App.Common

open System
open System.Buffers
open System.Collections.Generic
open System.Collections.Frozen
open System.Text.Json
open ResultWorkflow

module JsonCodec =
    type DecodeError =
        {
            path: string
            message: string
        }

        override this.ToString() = this.path + " " + this.message

    let internal error path message =
        Error { path = path; message = message }

    [<NoEquality; NoComparison>]
    type Codec<'T> =
        private
            {
                write: Utf8JsonWriter -> 'T -> unit
                read: string -> JsonElement -> Result<'T, DecodeError>
            }

    let internal codec write read = { write = write; read = read }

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

    let internal atProperty path key (failure: DecodeError) =
        { failure with
            path = propertyPath path key + failure.path
        }

    let private readProperty path key read element =
        match read "" element with
        | Ok _ as value -> value
        | Error failure -> Error(atProperty path key failure)

    let internal fieldError path key message = error (propertyPath path key) message

    let internal invalidPropertyName path =
        ValueSome
            {
                path = path
                message = "contains an invalid property name"
            }

    let private readField path key codec element =
        readProperty path key codec.read element

    let internal requireField path key codec slot =
        match slot with
        | ValueSome element -> readField path key codec element
        | ValueNone -> fieldError path key "is required"

    let private repeatedField path key =
        ValueSome
            {
                path = propertyPath path key
                message = "is repeated"
            }

    let internal storeField path key element (slot: byref<JsonElement voption>) =
        if slot.IsSome then
            repeatedField path key
        else
            slot <- ValueSome element
            ValueNone

    let internal storeUnknown
        path
        (property: JsonProperty)
        (first: byref<string | null>)
        (seen: byref<HashSet<string> | null>)
        =
        let name = property.Name

        if isNull first then
            first <- name
            ValueNone
        elif String.Equals(first, name, StringComparison.Ordinal) then
            repeatedField path name
        else
            let names =
                match seen with
                | null ->
                    let names = HashSet<string>(StringComparer.Ordinal)
                    seen <- names
                    names
                | names -> names

            if names.Add name then
                ValueNone
            else
                repeatedField path name

    let internal writeName (w: Utf8JsonWriter) (name: string) (encoded: JsonEncodedText) =
        if isNull w.Options.Encoder then
            w.WritePropertyName encoded
        else
            w.WritePropertyName name

    let internal keepEarlierField index name (firstIndex: byref<int>) (firstName: byref<string | null>) =
        if index < firstIndex then
            firstIndex <- index
            firstName <- name

    let private readMember path key codec fallback present slot (failure: byref<DecodeError voption>) =
        match slot, failure with
        | ValueSome element, ValueNone ->
            match readField path key codec element with
            | Ok value -> present value
            | Error detail ->
                failure <- ValueSome detail
                fallback
        | _ -> fallback

    let internal readPresent path key codec slot (failure: byref<DecodeError voption>) =
        readMember path key codec Unchecked.defaultof<_> id slot &failure

    let internal readOptional path key codec slot (failure: byref<DecodeError voption>) =
        readMember path key codec None Some slot &failure

    let internal readDefault path key codec fallback slot (failure: byref<DecodeError voption>) =
        readMember path key codec fallback id slot &failure

    let internal checkRequired path key (slot: JsonElement voption) (failure: byref<DecodeError voption>) =
        if failure.IsNone && slot.IsNone then
            failure <-
                ValueSome
                    {
                        path = propertyPath path key
                        message = "is required"
                    }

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

    let decodeBytes limit codec (bytes: ReadOnlyMemory<byte>) =
        if bytes.Length > limit then
            error "$" $"exceeds {limit} UTF-8 bytes"
        else
            let parsed =
                try
                    Ok(JsonDocument.Parse(bytes, documentOptions))
                with :? JsonException as e ->
                    error (defaultArg (Option.ofObj e.Path) "$") e.Message

            parsed |> Result.bind (fun doc -> use d = doc in decode codec d.RootElement)

    let private scalar write tryRead =
        let read path e =
            match tryRead e with
            | Some x -> Ok x
            | None -> error path "has the wrong value type"

        codec write read

    let string =
        let write (w: Utf8JsonWriter) value =
            Utf8.byteCount value |> ignore
            w.WriteStringValue value

        scalar write StrictJson.text

    let bool =
        scalar (fun w (v: bool) -> w.WriteBooleanValue v) (fun e ->
            match e.ValueKind with
            | JsonValueKind.True -> Some true
            | JsonValueKind.False -> Some false
            | _ -> None)

    let private tryValue (ok, value) = if ok then Some value else None

    let private number read write =
        scalar write (fun (e: JsonElement) ->
            if e.ValueKind = JsonValueKind.Number then
                read e |> tryValue
            else
                None)

    // Integer readers also require integer token syntax.
    let int = number _.TryGetInt32() (fun w (i: int) -> w.WriteNumberValue i)

    let int64 = number _.TryGetInt64() (fun w (i: int64) -> w.WriteNumberValue i)

    let single =
        let read (e: JsonElement) =
            let ok, v = e.TryGetSingle()
            ok && Single.IsFinite v, v

        number read (fun w (v: float32) -> w.WriteNumberValue v)

    let float =
        let read (e: JsonElement) =
            let ok, v = e.TryGetDouble()
            ok && Double.IsFinite v, v

        number read (fun w (v: float) -> w.WriteNumberValue v)

    let decimal = number _.TryGetDecimal() (fun w (v: decimal) -> w.WriteNumberValue v)

    let guid =
        let read (e: JsonElement) =
            StrictJson.text e |> Option.bind (fun _ -> e.TryGetGuid() |> tryValue)

        scalar (fun w (v: Guid) -> w.WriteStringValue v) read

    let imap forward backward inner =
        codec (fun w x -> inner.write w (backward x)) (fun p e -> inner.read p e |> Result.map forward)

    let tryMap forward backward inner =
        let read path element =
            inner.read path element
            |> Result.bind (fun value ->
                forward value
                |> Result.mapError (fun message -> { path = path; message = message }))

        codec (fun writer value -> inner.write writer (backward value)) read

    let internal refineWith message accepts inner =
        let write w x =
            if not (accepts x) then
                invalidArg "value" message

            inner.write w x

        let read p e =
            inner.read p e
            |> Result.bind (fun x -> if accepts x then Ok x else error p message)

        codec write read

    let private outOfRange = "is outside the allowed range"

    let private counted count low high inner =
        if low > high || low < 0 then
            invalidArg "low" "Invalid bounds."

        refineWith outOfRange (fun x -> let n = count x in n >= low && n <= high) inner

    let intRange (low: int) high =
        if low > high then
            invalidArg "low" "Invalid bounds."

        refineWith outOfRange (fun value -> value >= low && value <= high) int

    let int64Range (low: int64) high =
        if low > high then
            invalidArg "low" "Invalid bounds."

        refineWith outOfRange (fun value -> value >= low && value <= high) int64

    let internal patternMismatch = "does not match the required pattern."

    let stringPattern pattern (inner: Codec<string>) =
        let regex =
            Text.RegularExpressions.Regex(pattern, Text.RegularExpressions.RegexOptions.CultureInvariant)

        let message =
            if pattern = @"\S" then
                "must contain a non-whitespace character."
            else
                patternMismatch

        refineWith message (fun (value: string) -> regex.IsMatch value) inner

    let stringLength low high =
        counted UnicodeText.scalarCount low high string

    let utf8String maximum =
        refineWith $"must fit within {maximum} UTF-8 bytes." (fun value -> Utf8.byteCount value <= maximum) string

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

        codec write read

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

        codec write read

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

        codec write (fun p e -> check 0 p e |> Result.map (fun () -> e.Clone()))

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

        codec write (fun p e -> readArray p e inner.read)

    let list inner =
        let items = array inner

        let write (w: Utf8JsonWriter) xs =
            w.WriteStartArray()

            for x in xs do
                inner.write w x

            w.WriteEndArray()

        codec write (fun p e -> items.read p e |> Result.map Array.toList)

    let dict inner : Codec<IDictionary<string, 'T>> =
        let emit (w: Utf8JsonWriter) (xs: IDictionary<_, _>) =
            for KeyValue(k, x) in xs do
                Utf8.byteCount k |> ignore
                w.WritePropertyName(k: string)
                inner.write w x

        let read p e =
            readObject p e inner.read |> Result.map (fun xs -> xs :> IDictionary<_, _>)

        codec (writeObject emit) read

    let map inner =
        dict inner
        |> imap (Seq.map (fun (KeyValue(k, x)) -> k, x) >> Map.ofSeq) (fun m -> m :> IDictionary<_, _>)

    let arrayLength low high item =
        counted Array.length low high (array item)

    let nonemptyList inner =
        refineWith outOfRange (List.isEmpty >> not) (list inner)

    let uniqueList inner =
        refineWith "has duplicate entries." (fun values -> Set.count (Set.ofList values) = List.length values) inner

    type private Members = Dictionary<string, JsonElement>

    [<NoEquality; NoComparison>]
    type Fields<'R, 'C> =
        private
            {
                names: string list
                emit: Utf8JsonWriter -> 'R -> unit
                build: string -> Members -> Result<'C, DecodeError>
            }

    let record construct =
        {
            names = []
            emit = (fun _ _ -> ())
            build = fun _ _ -> Ok construct
        }

    let private field name inner present absent get prev =
        if prev.names |> List.contains name then
            invalidArg "name" "Duplicate codec field."

        let encoded = JsonEncodedText.Encode(name: string)

        let emit w r =
            prev.emit w r

            get r
            |> Option.iter (fun x ->
                writeName w name encoded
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
            names = name :: prev.names
            emit = emit
            build = build
        }

    let req name inner get =
        field name inner id (fun () -> error "" "is required") (get >> Some)

    let opt name inner get =
        field name inner Some (fun _ -> Ok None) get

    let internal validatedFallback inner fallback =
        let encoded = writeElement (fun w -> inner.write w fallback)

        match decode inner encoded with
        | Error reason -> invalidArg "fallback" (reason.ToString())
        | Ok _ -> fallback

    let optDefault name fallback inner get =
        let fallback = validatedFallback inner fallback
        field name inner id (fun _ -> Ok fallback) (fun r -> let x = get r in if x = fallback then None else Some x)

    let private build fields =
        let known = fields.names.ToFrozenSet(StringComparer.Ordinal)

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
        codec (writeObject fields.emit) (objectRead (build fields))

    let exclusiveFields first second bothPresent =
        refineWith $"cannot contain both {first} and {second}." (bothPresent >> not)

    let requiresTrue field flag valid =
        refineWith $"{field} requires {flag} to be true." valid

    [<NoEquality; NoComparison>]
    type Case<'T> =
        private
            {
                tag: string
                encodedTag: JsonEncodedText
                names: string list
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
                names = fields.names
                parse = fun p xs -> build p xs |> Result.map inject
            }

        c, fun payload -> Selected(c, fun w -> fields.emit w payload)

    let tagged (tag: string) cases select =
        let encoded = JsonEncodedText.Encode tag
        let names = Dictionary<string, _>(StringComparer.Ordinal)

        for c in cases do
            if c.names |> List.contains tag then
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

        codec (writeObject emit) (objectRead parse)

    /// A literal member belongs to the object shape and carries no application state.
    let literalField name value inner (prev: Fields<'R, 'C>) =
        let literal =
            codec inner.write (fun p e ->
                inner.read p e
                |> Result.bind (fun actual ->
                    if actual = value then
                        Ok value
                    else
                        error p "has the wrong value"))

        let add =
            {
                names = prev.names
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
            }

    [<NoEquality; NoComparison>]
    type VariantWriter<'T> = private VariantWriter of Variant<'T> * (Utf8JsonWriter -> unit)

    let variant name inject inner =
        let v =
            {
                name = name
                readVariant = fun p e -> inner.read p e |> Result.map inject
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

        codec write read
