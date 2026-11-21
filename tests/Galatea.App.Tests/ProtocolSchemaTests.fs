module Galatea.App.ProtocolSchemaTests

open System
open System.IO
open System.Reflection
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.Json.Schema
open System.Text.Json.Serialization.Metadata
open Expecto
open Microsoft.FSharp.Reflection
open Galatea.Protocol

/// The committed contract for clients in other languages.
let private schemaPath =
    Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "src", "Galatea.App", "Protocol", "protocol.schema.json")
    |> Path.GetFullPath

/// Modules whose records are the shapes decoders accept; together they define the wire contract.
let private wireModules =
    set
        [ "RequestWire"
          "ControlWire"
          "SessionsWire"
          "HistoryWire"
          "SettingsWire"
          "NotificationWire"
          "SnapshotWire"
          "HistoryReplyWire" ]

/// Records the protocol carries whole, outside a wire module: the core's messages and tasks and their parts.
let private records =
    [ typeof<MessageSnapshot>
      typeof<TaskSnapshot>
      typeof<CallRecord>
      typeof<OutcomeRecord>
      typeof<HistoryPart>
      typeof<ToolSummary>
      typeof<ConversationPage> ]

let private flags = BindingFlags.Public ||| BindingFlags.NonPublic

let private strings (values: string seq) =
    let array = JsonArray()
    values |> Seq.iter (fun value -> array.Add value)
    array

let private isWireValue (target: Type) =
    target.GetInterfaces()
    |> Array.exists (fun item -> item.IsGenericType && item.GetGenericTypeDefinition().Name = "IWireValue`1")

/// The wire names of a value type such as `SessionRunState`.
let private keys (target: Type) =
    FSharpType.GetUnionCases(target, flags)
    |> Array.filter (fun case -> case.GetFields().Length = 0)
    |> Array.map (fun case ->
        let value = FSharpValue.MakeUnion(case, [||], flags)

        match (nonNull (target.GetProperty "key")).GetValue value with
        | :? string as key -> key
        | _ -> failtest "a wire value has a text key")

let private isOption (target: Type) =
    target.IsGenericType && target.GetGenericTypeDefinition() = typedefof<option<_>>

let private exporterOptions =
    JsonSchemaExporterOptions(
        TreatNullObliviousAsNonNullable = true,
        TransformSchemaNode =
            fun context node ->
                let target =
                    if isOption context.TypeInfo.Type then
                        context.TypeInfo.Type.GetGenericArguments()[0]
                    else
                        context.TypeInfo.Type

                if isWireValue target then
                    let schema = JsonObject()
                    schema["type"] <- JsonValue.Create "string"
                    schema["enum"] <- strings (keys target)
                    schema :> JsonNode
                else
                    node
    )

/// Strict decoding: every non-option member is required, options are absent rather than null, and unknown members
/// are refused. `JsonElement` members are free-form or tri-state, so they are optional.
let private recordSchema (serializer: JsonSerializerOptions) (target: Type) =
    let node =
        JsonSchemaExporter.GetJsonSchemaAsNode(serializer, target, exporterOptions)

    match node with
    | :? JsonObject as schema ->
        let fields = FSharpType.GetRecordFields(target, flags)

        let required =
            fields
            |> Array.filter (fun field ->
                not (isOption field.PropertyType) && field.PropertyType <> typeof<JsonElement>)
            |> Array.map _.Name

        schema["required"] <- strings required
        schema["additionalProperties"] <- JsonValue.Create false

        match schema["properties"] with
        | :? JsonObject as properties ->
            for field in fields |> Array.filter (fun field -> isOption field.PropertyType) do
                match properties[field.Name] with
                | :? JsonObject as property ->
                    match property["type"] with
                    | :? JsonArray as types ->
                        let kept =
                            types
                            |> Seq.choose Option.ofObj
                            |> Seq.map _.GetValue<string>()
                            |> Seq.filter ((<>) "null")
                            |> Array.ofSeq

                        property["type"] <-
                            if kept.Length = 1 then
                                JsonValue.Create(kept[0]: string) |> nonNull :> JsonNode
                            else
                                strings kept
                    | _ -> ()
                | _ -> ()
        | _ -> ()

        schema :> JsonNode
    | other -> other

let private generate () =
    let serializer =
        JsonSerializerOptions(TypeInfoResolver = DefaultJsonTypeInfoResolver())

    serializer.MakeReadOnly()

    let definitions = JsonObject()

    typeof<ProtocolProblem>.Assembly.GetTypes()
    |> Array.filter (fun target ->
        not (isNull target.DeclaringType)
        && wireModules.Contains (nonNull target.DeclaringType).Name
        && FSharpType.IsRecord(target, flags))
    |> Array.sortBy (fun target -> (nonNull target.DeclaringType).Name + "." + target.Name)
    |> Array.iter (fun target ->
        definitions[(nonNull target.DeclaringType).Name + "." + target.Name] <- recordSchema serializer target)

    for target in records do
        definitions[target.Name] <- recordSchema serializer target

    let root = JsonObject()
    root["$schema"] <- JsonValue.Create "https://json-schema.org/draft/2020-12/schema"
    root["title"] <- JsonValue.Create "Galatea client protocol"

    root["description"] <-
        JsonValue.Create
            "Shapes of the JSON objects clients send and receive, generated from the protocol's wire records. docs/client.md defines their meaning. Members typed `true` are JSON values: reply `items` whose shape depends on `view` (ConversationPage for `conversation`; see also the HistoryReplyWire definitions), the `message` and `task` members of those notifications (MessageSnapshot and TaskSnapshot), or settings edits where absent keeps a value and null clears it. Do not edit; run the protocol schema test with GALATEA_UPDATE_SCHEMA=1 to regenerate."

    root["x-protocol-version"] <- JsonValue.Create(WireProtocol.version: int64)
    root["x-problem-codes"] <- strings (keys typeof<ProblemCode>)
    root["$defs"] <- definitions

    root.ToJsonString(JsonSerializerOptions(WriteIndented = true)).Replace("\r\n", "\n")
    + "\n"

let tests =
    testList
        "protocol schema/unit"
        [ testCase "the committed schema matches the protocol's wire records"
          <| fun () ->
              let generated = generate ()

              if Environment.GetEnvironmentVariable "GALATEA_UPDATE_SCHEMA" = "1" then
                  File.WriteAllText(schemaPath, generated)

              let committed =
                  if File.Exists schemaPath then
                      File.ReadAllText(schemaPath).Replace("\r\n", "\n")
                  else
                      ""

              Expect.equal
                  committed
                  generated
                  "the protocol changed; review it and regenerate with GALATEA_UPDATE_SCHEMA=1"

          testCase "the schema lists every wire value and problem code"
          <| fun () ->
              use document = JsonDocument.Parse(generate ())
              let root = document.RootElement
              let definitions = root.GetProperty "$defs"
              Expect.isTrue (definitions.TryGetProperty "NotificationWire.Problem" |> fst) "problem shape"

              let problem = definitions.GetProperty "NotificationWire.Problem"

              Expect.equal
                  (problem.GetProperty("properties").GetProperty("code").GetProperty("enum").GetArrayLength())
                  5
                  "problem codes are an enumeration"

              Expect.isFalse (problem.GetProperty("additionalProperties").GetBoolean()) "unknown members are refused" ]
