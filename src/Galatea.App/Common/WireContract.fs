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
    type Field =
        { name: string
          target: Type
          fallback: string option
          nullable: bool
          omitDefault: bool
          objectEntries: bool }

    type Case =
        { name: string
          fields: Field array
          read: obj -> (obj | null) array
          make: (obj | null) array -> obj }

    type Contract =
        { tag: string
          envelope: string array
          cases: Case array }

    let private genericIs (target: Type) definition =
        target.IsGenericType && target.GetGenericTypeDefinition() = definition

    let isOption target = genericIs target typedefof<option<_>>
    let private inner (target: Type) = target.GetGenericArguments()[0]
    let private flags = BindingFlags.Public ||| BindingFlags.NonPublic
    let private contracts = ConcurrentDictionary<Type, Contract>()

    let applies (target: Type) =
        target.IsDefined(typeof<WireContractAttribute>, false)

    let private field target (specification: string) =
        let parts = specification.Split('=', 2)
        let name = parts[0].TrimEnd('*')

        { name = name.TrimEnd('?')
          target = target
          fallback =
            if parts.Length = 2 then
                Some(parts[1].TrimEnd('!'))
            else
                None
          nullable = name.EndsWith('?') || (isOption target && isOption (inner target))
          omitDefault = specification.EndsWith('!')
          objectEntries = parts[0].EndsWith('*') }

    let describe (target: Type) =
        contracts.GetOrAdd(
            target,
            fun (target: Type) ->
                let attribute = target.GetCustomAttribute<WireContractAttribute>() |> nonNull

                let fields specifications (properties: PropertyInfo array) =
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

                let cases =
                    if FSharpType.IsRecord(target, flags) then
                        [| { name = ""
                             fields = fields None (FSharpType.GetRecordFields(target, flags))
                             read = FSharpValue.PreComputeRecordReader(target, flags)
                             make = FSharpValue.PreComputeRecordConstructor(target, flags) } |]
                    else
                        FSharpType.GetUnionCases(target, flags)
                        |> Array.map (fun case ->
                            let attribute =
                                case.GetCustomAttributes()
                                |> Array.tryPick (function
                                    | :? WireCaseAttribute as value -> Some value
                                    | _ -> None)

                            { name =
                                attribute
                                |> Option.map _.Name
                                |> Option.defaultWith (fun () -> JsonNamingPolicy.SnakeCaseLower.ConvertName case.Name)
                              fields = fields (attribute |> Option.map _.Fields) (case.GetFields())
                              read = FSharpValue.PreComputeUnionReader(case, flags)
                              make = FSharpValue.PreComputeUnionConstructor(case, flags) >> nonNull })

                { tag = attribute.Tag
                  envelope = attribute.Envelope
                  cases = cases }
        )

    let private some target value =
        FSharpValue.MakeUnion(FSharpType.GetUnionCases(target, flags)[1], [| value |], flags)

    let rec private choose (contract: Contract) (root: JsonElement) =
        if contract.tag = "" && contract.cases.Length = 1 then
            Ok contract.cases[0]
        elif contract.tag = "" then
            match
                contract.cases
                |> Array.filter (fun case ->
                    case.fields
                    |> Array.exists (fun field -> field.name <> "" && fst (root.TryGetProperty field.name)))
            with
            | [| case |] -> Ok case
            | _ -> Error "$ requires exactly one of session and session_id."
        else
            StrictJson.decodeTaggedElement
                contract.tag
                (contract.cases
                 |> Array.map (fun case -> case.name, fun _ -> Ok case)
                 |> Array.toList)
                root

    and private selectedFields target root =
        let contract = describe target
        choose contract root |> Result.map (fun case -> contract, case)

    let rec private names target root =
        let contract = describe target

        let cases =
            if contract.tag = "" then
                match choose contract root with
                | Ok case -> Ok [ case ]
                | Error _ -> Ok(Array.toList contract.cases)
            else
                choose contract root |> Result.map List.singleton

        cases
        |> Result.bind (fun cases ->
            cases
            |> List.collect (fun case -> Array.toList case.fields)
            |> ResultWorkflow.traverse (fun field ->
                if field.name = "" then
                    names field.target root
                else
                    Ok [ field.name ])
            |> Result.map (fun fields ->
                (if contract.tag = "" then [] else [ contract.tag ])
                @ Array.toList contract.envelope
                @ List.concat fields))

    let private memberValue (name: string) (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value -> Some value
        | _ -> None

    let private defaults = ConcurrentDictionary<string, JsonElement>()

    let private defaultElement raw =
        defaults.GetOrAdd(
            raw,
            fun (raw: string) ->
                use document = JsonDocument.Parse raw
                document.RootElement.Clone()
        )

    let private decoders =
        ConditionalWeakTable<JsonSerializerOptions, StrictJson.Decoder>()

    let rec private read
        (options: JsonSerializerOptions)
        (target: Type)
        path
        (root: JsonElement)
        : Result<obj | null, string> =
        if applies target then
            ResultWorkflow.result {
                let! _, case = selectedFields target root |> Result.mapError (StrictJson.under path)

                let! values =
                    case.fields
                    |> Array.toList
                    |> ResultWorkflow.traverse (fun field ->
                        if field.name = "" then
                            read options field.target path root
                        else
                            readField options field (path + "." + field.name) (memberValue field.name root))

                return case.make (List.toArray values)
            }
        elif isOption target then
            read options (inner target) path root |> Result.map (some target)
        else
            let decoder =
                decoders.GetValue(
                    options,
                    fun options -> StrictJson.Decoder(options, ("kind", JsonNamingPolicy.SnakeCaseLower.ConvertName))
                )

            decoder.Decode(target, root) |> Result.mapError (StrictJson.under path)

    and private readField options (field: Field) path (value: JsonElement option) =
        match value with
        | None when isOption field.target -> Ok null
        | None when field.fallback.IsSome -> read options field.target path (defaultElement field.fallback.Value)
        | None -> Error(path + " is required")
        | Some value when value.ValueKind = JsonValueKind.Null && field.nullable ->
            if isOption (inner field.target) then
                Ok(some field.target null)
            else
                Ok null
        | Some value when field.objectEntries ->
            if value.ValueKind <> JsonValueKind.Object then
                Error(path + " must be an object.")
            else
                let itemType = inner field.target
                let contract = describe itemType
                let seen = HashSet<string>(StringComparer.Ordinal)

                value.EnumerateObject()
                |> Seq.toList
                |> ResultWorkflow.traverse (fun property ->
                    ResultWorkflow.result {
                        do! ResultWorkflow.check (seen.Add property.Name) (path + "." + property.Name + " is repeated")

                        return!
                            match
                                contract.cases
                                |> Array.tryFind (fun case -> case.fields[0].name = property.Name)
                            with
                            | None -> Error(path + "." + property.Name + " is not a known section.")
                            | Some case ->
                                readField options case.fields[0] (path + "." + property.Name) (Some property.Value)
                                |> Result.map (fun value -> case.make [| value |])
                    })
                |> Result.map (fun values ->
                    let cases = FSharpType.GetUnionCases(field.target, flags)

                    List.foldBack
                        (fun value tail -> FSharpValue.MakeUnion(cases[1], [| value; tail |], flags))
                        values
                        (FSharpValue.MakeUnion(cases[0], [||], flags)))
        | Some value -> read options field.target path value

    let decode options target (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            Error "$ must be an object"
        else
            ResultWorkflow.result {
                let! allowed = names target root
                let allowed = HashSet<string>(allowed, StringComparer.Ordinal)
                let seen = HashSet<string>(StringComparer.Ordinal)

                for property in root.EnumerateObject() do
                    do! ResultWorkflow.check (seen.Add property.Name) ("$." + property.Name + " is repeated")

                    do!
                        ResultWorkflow.check
                            (allowed.Contains property.Name)
                            ("$." + property.Name + " is not a known field")

                return! read options target "$" root
            }

    let rec writeFields (writer: Utf8JsonWriter) (options: JsonSerializerOptions) target (value: obj) includeNulls =
        let contract = describe target

        let case =
            if FSharpType.IsRecord(target, flags) then
                contract.cases[0]
            else
                let case, _ = FSharpValue.GetUnionFields(value, target, flags)
                contract.cases[case.Tag]

        if contract.tag <> "" then
            writer.WriteString(contract.tag, case.name)

        let values = case.read value

        for index in 0 .. case.fields.Length - 1 do
            let field = case.fields[index]
            let value = values[index]

            if field.name = "" then
                writeFields writer options field.target (nonNull value) includeNulls
            elif
                (includeNulls || not (isOption field.target && isNull value))
                && not (field.omitDefault && value = box false)
            then
                writer.WritePropertyName field.name

                if field.objectEntries then
                    writer.WriteStartObject()

                    for item in (nonNull value :?> IEnumerable) do
                        writeFields writer options (inner field.target) (nonNull item) true

                    writer.WriteEndObject()
                elif isOption field.target && isOption (inner field.target) then
                    let _, fields = FSharpValue.GetUnionFields(nonNull value, field.target, flags)
                    JsonSerializer.Serialize(writer, fields[0], inner field.target, options)
                else
                    JsonSerializer.Serialize(writer, value, field.target, options)

    type Converter<'T>() =
        inherit JsonConverter<'T>()

        override _.Read(reader: byref<Utf8JsonReader>, _, options) =
            use document = JsonDocument.ParseValue(&reader)

            match decode options typeof<'T> document.RootElement with
            | Ok value -> unbox<'T> value
            | Error reason -> raise (StrictJson.wireFailure reason)

        override _.Write(writer, value, options) =
            writer.WriteStartObject()
            writeFields writer options typeof<'T> (box value |> nonNull) false
            writer.WriteEndObject()

    type ConverterFactory() =
        inherit JsonConverterFactory()
        override _.CanConvert target = applies target

        override _.CreateConverter(target, _) =
            Activator.CreateInstance(typedefof<Converter<_>>.MakeGenericType target)
            |> nonNull
            :?> JsonConverter
