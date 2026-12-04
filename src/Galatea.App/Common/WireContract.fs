namespace Galatea.App.Common

open System
open System.Collections
open System.Runtime.CompilerServices
open System.Collections.Concurrent
open System.Collections.Generic
open System.Reflection
open System.Text.Json
open System.Text.Json.Serialization
open Microsoft.FSharp.Reflection

[<AttributeUsage(AttributeTargets.Class)>]
type WireContractAttribute(tag: string, [<ParamArray>] envelope: string array) =
    inherit Attribute()
    member _.Tag = tag
    member _.Envelope = envelope

[<AttributeUsage(AttributeTargets.Method)>]
type WireCaseAttribute(name: string, [<ParamArray>] fields: string array) =
    inherit Attribute()
    member _.Name = name
    member _.Fields = fields

[<AttributeUsage(AttributeTargets.Property)>]
type WireFieldAttribute(name: string) =
    inherit Attribute()
    member _.Name = name

/// Missing keeps the current value, null clears it, and a value replaces it.
type WirePatch<'T> = 'T option option

module internal WireContract =
    type ValueCodec =
        {
            target: Type
            isContract: bool
            optional: OptionCodec option
        }

    and OptionCodec =
        {
            inner: ValueCodec
            some: (obj | null) array -> obj | null
            read: obj -> (obj | null) array
        }

    type Field =
        {
            name: string
            target: Type
            fallback: string option
            defaultValue: JsonElement option
            nullable: bool
            omitDefault: bool
            objectEntries: bool
            codec: ValueCodec
            patch: OptionCodec option
            flattened: Contract option
            entries: ObjectEntries option
        }

    and Case =
        {
            name: string
            fields: Field array
            allowed: HashSet<string>
            discriminators: string array
            flattened: Contract array
            read: obj -> (obj | null) array
            make: (obj | null) array -> obj
        }

    and Contract =
        {
            tag: string
            cases: Case array
            byName: Dictionary<string, Case>
            allAllowed: HashSet<string>
            tagReader: obj -> int
            tagChoices: string
            ambiguous: string
        }

    and ObjectEntries =
        {
            item: Contract
            byName: Dictionary<string, Case>
            empty: obj | null
            cons: (obj | null) array -> obj | null
        }

    let private genericIs (target: Type) definition =
        target.IsGenericType && target.GetGenericTypeDefinition() = definition

    let private inner (target: Type) = target.GetGenericArguments()[0]
    let private flags = BindingFlags.Public ||| BindingFlags.NonPublic
    let private contracts = ConcurrentDictionary<Type, Lazy<Contract>>()

    let applies (target: Type) =
        target.IsDefined(typeof<WireContractAttribute>, false)

    let rec private valueCodec target =
        {
            target = target
            isContract = applies target
            optional =
                if genericIs target typedefof<option<_>> then
                    let some = FSharpType.GetUnionCases(target, flags)[1]

                    Some
                        {
                            inner = valueCodec (inner target)
                            some = FSharpValue.PreComputeUnionConstructor(some, flags)
                            read = FSharpValue.PreComputeUnionReader(some, flags)
                        }
                else
                    None
        }

    let rec describe (target: Type) =
        contracts.GetOrAdd(target, fun target -> lazy (buildContract target)).Value

    and private buildContract (target: Type) =
        let attribute = target.GetCustomAttribute<WireContractAttribute>() |> nonNull

        let makeCase name specifications (properties: PropertyInfo array) read make =
            let fields =
                properties
                |> Array.mapi (fun index property ->
                    let specification =
                        match specifications with
                        | Some(values: string array) -> values[index]
                        | None ->
                            match property.GetCustomAttribute<WireFieldAttribute>() with
                            | null -> property.Name
                            | value -> value.Name

                    field property.PropertyType specification)

            let allowed = HashSet<string>(attribute.Envelope, StringComparer.Ordinal)

            if attribute.Tag <> "" then
                allowed.Add attribute.Tag |> ignore

            let discriminators =
                fields
                |> Array.choose (fun field -> if field.name = "" then None else Some field.name)

            allowed.UnionWith discriminators

            {
                name = name
                fields = fields
                allowed = allowed
                discriminators = discriminators
                flattened = fields |> Array.choose _.flattened
                read = read
                make = make
            }

        let isRecord = FSharpType.IsRecord(target, flags)

        let cases =
            if isRecord then
                [|
                    makeCase
                        ""
                        None
                        (FSharpType.GetRecordFields(target, flags))
                        (FSharpValue.PreComputeRecordReader(target, flags))
                        (FSharpValue.PreComputeRecordConstructor(target, flags))
                |]
            else
                FSharpType.GetUnionCases(target, flags)
                |> Array.map (fun case ->
                    let caseAttribute =
                        case.GetCustomAttributes()
                        |> Array.tryPick (function
                            | :? WireCaseAttribute as value -> Some value
                            | _ -> None)

                    makeCase
                        (caseAttribute
                         |> Option.map _.Name
                         |> Option.defaultWith (fun () -> JsonNamingPolicy.SnakeCaseLower.ConvertName case.Name))
                        (caseAttribute |> Option.map _.Fields)
                        (case.GetFields())
                        (FSharpValue.PreComputeUnionReader(case, flags))
                        (FSharpValue.PreComputeUnionConstructor(case, flags) >> nonNull))

        let byName = Dictionary<string, Case>(cases.Length, StringComparer.Ordinal)
        let allAllowed = HashSet<string>(StringComparer.Ordinal)

        for case in cases do
            if attribute.Tag <> "" then
                byName.Add(case.name, case)

            allAllowed.UnionWith case.allowed

            for nested in case.flattened do
                allAllowed.UnionWith nested.allAllowed

        {
            tag = attribute.Tag
            cases = cases
            byName = byName
            allAllowed = allAllowed
            tagReader =
                if isRecord then
                    fun _ -> 0
                else
                    FSharpValue.PreComputeUnionTagReader(target, flags)
            tagChoices = cases |> Array.map _.name |> String.concat ", "
            ambiguous =
                let names = cases |> Array.collect _.discriminators |> Array.distinct
                "$ requires exactly one of " + String.concat " and " names + "."
        }

    and private field target (specification: string) : Field =
        let parts = specification.Split('=', 2)
        let name = parts[0].TrimEnd('*')
        let bareName = name.TrimEnd('?')
        let codec = valueCodec target

        let patch =
            codec.optional |> Option.filter (fun outer -> outer.inner.optional.IsSome)

        let fallback =
            if parts.Length = 2 then
                Some(parts[1].TrimEnd('!'))
            else
                None

        let entries =
            if parts[0].EndsWith('*') then
                let item = describe (inner target)
                let byName = Dictionary<string, Case>(item.cases.Length, StringComparer.Ordinal)

                for case in item.cases do
                    byName.Add(case.fields[0].name, case)

                let cases = FSharpType.GetUnionCases(target, flags)

                Some
                    {
                        item = item
                        byName = byName
                        empty = FSharpValue.PreComputeUnionConstructor (cases[0], flags) [||]
                        cons = FSharpValue.PreComputeUnionConstructor(cases[1], flags)
                    }
            else
                None

        {
            name = bareName
            target = target
            fallback = fallback
            defaultValue =
                fallback
                |> Option.map (fun raw ->
                    use document = JsonDocument.Parse raw
                    document.RootElement.Clone())
            nullable = name.EndsWith('?') || patch.IsSome
            omitDefault = specification.EndsWith('!')
            objectEntries = entries.IsSome
            codec = codec
            patch = patch
            flattened = if bareName = "" then Some(describe target) else None
            entries = entries
        }

    type Properties = Dictionary<string, JsonElement>

    let private collectAt path (root: JsonElement) =
        let properties = Properties(root.GetPropertyCount(), StringComparer.Ordinal)
        let mutable iterator = root.EnumerateObject()
        let mutable failure = ValueNone

        while failure.IsNone && iterator.MoveNext() do
            let property = iterator.Current

            if StrictJson.validPropertyName property then
                let name = property.Name

                if not (properties.TryAdd(name, property.Value)) then
                    failure <- ValueSome(path + "." + name + " is repeated")
            else
                failure <- ValueSome(path + " is not valid JSON")

        match failure with
        | ValueSome reason -> Error reason
        | ValueNone -> Ok properties

    let collect (root: JsonElement) =
        if root.ValueKind = JsonValueKind.Object then
            collectAt "$" root
        else
            Error "$ must be an object"

    type private Selection =
        | Selected of Case * Selection array
        | Ambiguous of Contract

    let private choose (contract: Contract) (properties: Properties) =
        if contract.tag = "" then
            if contract.cases.Length = 1 then
                Ok(ValueSome contract.cases[0])
            else
                let mutable selected = ValueNone
                let mutable ambiguous = false

                for case in contract.cases do
                    if not ambiguous && Array.exists properties.ContainsKey case.discriminators then
                        if selected.IsSome then
                            ambiguous <- true
                        else
                            selected <- ValueSome case

                Ok(if ambiguous then ValueNone else selected)
        else
            let path () = "$." + contract.tag

            match properties.TryGetValue contract.tag with
            | false, _ -> Error(path () + " is required")
            | true, value when value.ValueKind = JsonValueKind.Null -> Error(path () + " cannot be null")
            | true, value when value.ValueKind = JsonValueKind.String ->
                match StrictJson.text value with
                | Some name ->
                    match contract.byName.TryGetValue name with
                    | true, case -> Ok(ValueSome case)
                    | false, _ -> Error(path () + " must be one of: " + contract.tagChoices)
                | None -> Error(path () + " must be one of: " + contract.tagChoices)
            | _ -> Error(path () + " has the wrong value type")

    let rec private select properties contract =
        match choose contract properties with
        | Error reason -> Error reason
        | Ok ValueNone -> Ok(Ambiguous contract)
        | Ok(ValueSome case) when case.flattened.Length = 0 -> Ok(Selected(case, Array.empty))
        | Ok(ValueSome case) ->
            let nested = Array.zeroCreate<Selection> case.flattened.Length
            let mutable index = 0
            let mutable failure = ValueNone

            while failure.IsNone && index < nested.Length do
                match select properties case.flattened[index] with
                | Ok selection -> nested[index] <- selection
                | Error reason -> failure <- ValueSome reason

                index <- index + 1

            match failure with
            | ValueSome reason -> Error reason
            | ValueNone -> Ok(Selected(case, nested))

    let rec private knows name =
        function
        | Selected(case, nested) -> case.allowed.Contains name || Array.exists (knows name) nested
        | Ambiguous contract -> contract.allAllowed.Contains name

    let rec private readProperties decoder contract (properties: Properties) =
        match select properties contract with
        | Error reason -> Error reason
        | Ok selection ->
            let mutable iterator = properties.Keys.GetEnumerator()
            let mutable failure = ValueNone

            while failure.IsNone && iterator.MoveNext() do
                let name = iterator.Current

                if not (knows name selection) then
                    failure <- ValueSome("$." + name + " is not a known field")

            match failure with
            | ValueSome reason -> Error reason
            | ValueNone -> readSelected decoder properties selection

    and private readSelected decoder (properties: Properties) selection : Result<obj | null, string> =
        match selection with
        | Ambiguous contract -> Error contract.ambiguous
        | Selected(case, nested) ->
            let values = Array.zeroCreate<obj | null> case.fields.Length
            let mutable index = 0
            let mutable flattened = 0
            let mutable failure = ValueNone

            while failure.IsNone && index < values.Length do
                let field = case.fields[index]

                let result =
                    if field.name = "" then
                        let selection = nested[flattened]
                        flattened <- flattened + 1
                        readSelected decoder properties selection
                    else
                        readField decoder field "$" (properties.TryGetValue field.name)

                match result with
                | Ok value -> values[index] <- value
                | Error reason -> failure <- ValueSome reason

                index <- index + 1

            match failure with
            | ValueSome reason -> Error reason
            | ValueNone -> Ok(case.make values)

    and private readValue (decoder: StrictJson.Decoder) codec (root: JsonElement) =
        match codec.optional with
        | Some optional ->
            readValue decoder optional.inner root
            |> Result.map (fun value -> optional.some [| value |])
        | None when codec.isContract ->
            if root.ValueKind = JsonValueKind.Null then
                Error "$ cannot be null"
            else
                collect root |> Result.bind (readProperties decoder (describe codec.target))
        | None -> decoder.Decode(codec.target, root)

    and private readField decoder (field: Field) parent (present, value: JsonElement) =
        let path () = parent + "." + field.name

        if not present then
            if field.codec.optional.IsSome then
                Ok null
            else
                match field.defaultValue with
                | Some fallback ->
                    readValue decoder field.codec fallback
                    |> Result.mapError (fun e -> StrictJson.under (path ()) e)
                | None -> Error(path () + " is required")
        elif value.ValueKind = JsonValueKind.Null && field.nullable then
            match field.patch with
            | Some patch -> Ok(patch.some [| null |])
            | None -> Ok null
        else
            match field.entries with
            | Some entries -> readEntries decoder entries (path ()) value
            | None ->
                readValue decoder field.codec value
                |> Result.mapError (fun e -> StrictJson.under (path ()) e)

    and private readEntries decoder entries path (root: JsonElement) : Result<obj | null, string> =
        if root.ValueKind <> JsonValueKind.Object then
            Error(path + " must be an object.")
        else
            collectAt path root
            |> Result.bind (fun properties ->
                let mutable values = []
                let mutable iterator = properties.GetEnumerator()
                let mutable failure = ValueNone

                while failure.IsNone && iterator.MoveNext() do
                    let property = iterator.Current

                    match entries.byName.TryGetValue property.Key with
                    | false, _ -> failure <- ValueSome(path + "." + property.Key + " is not a known section.")
                    | true, case ->
                        match readField decoder case.fields[0] path (true, property.Value) with
                        | Ok value -> values <- case.make [| value |] :: values
                        | Error reason -> failure <- ValueSome reason

                match failure with
                | ValueSome reason -> Error reason
                | ValueNone -> Ok(List.fold (fun tail value -> entries.cons [| value; tail |]) entries.empty values))

    let decodeProperties decoder target properties =
        readProperties decoder (describe target) properties

    let decode decoder target root =
        collect root |> Result.bind (decodeProperties decoder target)

    let rec private writeFields (writer: Utf8JsonWriter) (options: JsonSerializerOptions) contract value includeNulls =
        let case = contract.cases[contract.tagReader value]

        if contract.tag <> "" then
            writer.WriteString(contract.tag, case.name)

        let values = case.read value

        for index in 0 .. case.fields.Length - 1 do
            let field = case.fields[index]
            let value = values[index]

            match field.flattened with
            | Some nested -> writeFields writer options nested (nonNull value) includeNulls
            | None when
                (includeNulls || not (field.codec.optional.IsSome && isNull value))
                && not (field.omitDefault && value = box false)
                ->
                writer.WritePropertyName field.name

                match field.entries, field.patch with
                | Some entries, _ ->
                    writer.WriteStartObject()

                    for item in (nonNull value :?> IEnumerable) do
                        writeFields writer options entries.item (nonNull item) true

                    writer.WriteEndObject()
                | _, Some patch when not (isNull value) ->
                    JsonSerializer.Serialize(writer, (patch.read (nonNull value))[0], patch.inner.target, options)
                | _ -> JsonSerializer.Serialize(writer, value, field.target, options)
            | None -> ()

    type Converter<'T>(decoder: StrictJson.Decoder) =
        inherit JsonConverter<'T>()

        let contract = describe typeof<'T>

        override _.Read(reader: byref<Utf8JsonReader>, _, _) =
            use document = JsonDocument.ParseValue(&reader)

            match collect document.RootElement |> Result.bind (readProperties decoder contract) with
            | Ok value -> unbox<'T> value
            | Error reason -> raise (StrictJson.wireFailure reason)

        override _.Write(writer, value, options) =
            writer.WriteStartObject()
            writeFields writer options contract (box value |> nonNull) false
            writer.WriteEndObject()

    type ConverterFactory(tag: string, caseName: string -> string) =
        inherit JsonConverterFactory()

        let decoders = ConditionalWeakTable<JsonSerializerOptions, StrictJson.Decoder>()

        member this.Decoder options =
            decoders.GetValue(
                options,
                fun options ->
                    StrictJson.Decoder(
                        options,
                        {
                            tag = tag
                            caseName = caseName
                            isContract = applies
                            decodeContract = fun target root -> decode (this.Decoder options) target root
                        }
                    )
            )

        override _.CanConvert target = applies target

        override this.CreateConverter(target, options) =
            Activator.CreateInstance(typedefof<Converter<_>>.MakeGenericType target, [| box (this.Decoder options) |])
            |> nonNull
            :?> JsonConverter
