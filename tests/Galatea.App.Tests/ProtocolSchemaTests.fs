module Galatea.App.ProtocolSchemaTests

open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open Microsoft.FSharp.Reflection
open Galatea.Protocol
open Galatea.App.Common

let private schemaPath =
    Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../../src/Galatea.Protocol/Protocol/protocol.schema.json"))

let private flags = BindingFlags.Public ||| BindingFlags.NonPublic

let private strings values =
    let array = JsonArray()
    values |> Seq.iter (fun (value: string) -> array.Add value)
    array

let private valueSchema (kind: string) =
    let schema = JsonObject()
    schema["type"] <- JsonValue.Create kind
    schema

let private keys (target: Type) =
    FSharpType.GetUnionCases(target, flags)
    |> Array.filter (fun case -> case.GetFields().Length = 0)
    |> Array.map (fun case ->
        let value = FSharpValue.MakeUnion(case, [||], flags)

        match (nonNull (target.GetProperty "key")).GetValue value with
        | :? string as key -> key
        | _ -> failtest "expected a string wire key")

let private isGeneric (target: Type) definition =
    target.IsGenericType && target.GetGenericTypeDefinition() = definition

let private isOption target = isGeneric target typedefof<option<_>>

let private generate () =
    let definitions = JsonObject()

    let nonBlankText () =
        let schema = valueSchema "string"
        schema["pattern"] <- JsonValue.Create @"\S"
        schema

    let identity () =
        let schema = nonBlankText ()
        schema["maxLength"] <- JsonValue.Create 256
        schema["description"] <- JsonValue.Create "At most 256 UTF-8 bytes."
        schema

    let constrainedField typeName fieldName : JsonNode option =
        match typeName, fieldName with
        | "RequestWire.Btw", "session_id"
        | "ControlWire.Session", "input" -> Some(identity ())
        | "RequestWire.Btw", "question"
        | "ControlWire.Compact", "focus" ->
            let limit =
                if fieldName = "focus" then
                    ClientLimits.maxFocusUtf8Bytes
                else
                    ClientLimits.maxQuestionUtf8Bytes

            let schema = nonBlankText ()
            schema["maxLength"] <- JsonValue.Create limit
            schema["description"] <- JsonValue.Create $"At most %d{limit} UTF-8 bytes."
            Some schema
        | ("RequestWire.Submit" | "IdleOverrides"), "max_budget" ->
            let schema = valueSchema "integer"
            schema["minimum"] <- JsonValue.Create 1
            Some schema
        | ("BindingRequest" | "RequestWire.Submit" | "ControlWire.Bind"), "reasoning_effort" ->
            let schema = JsonObject()
            schema["type"] <- strings [ "string"; "null" ]
            Some schema
        | "SettingsWire.Reload", "operation" ->
            let schema = valueSchema "string"
            schema["const"] <- JsonValue.Create "reload"
            Some schema
        | "HistoryWire.RequestPreview", "view" ->
            let schema = valueSchema "string"
            schema["const"] <- JsonValue.Create "request_preview"
            Some schema
        | "HistoryWire.RequestPreview", "offset" ->
            let schema = valueSchema "integer"
            schema["minimum"] <- JsonValue.Create 0
            Some schema
        | "HistoryWire.Context", "view" ->
            let schema = valueSchema "string"
            schema["const"] <- JsonValue.Create "context"
            Some schema
        | ("Profile" | "ProfileWire.Named"), "name"
        | ("InlineAgentSpec" | "RequestWire.Submit" | "SettingsWire.Capabilities"), "profile" ->
            let schema = valueSchema "string"
            schema["pattern"] <- JsonValue.Create RequestChecks.profileNamePattern
            let reserved = JsonObject()
            reserved["const"] <- JsonValue.Create "all"
            schema["not"] <- reserved
            Some schema
        | "Profile", ("display_name" | "provider" | "model" | "reasoning_effort")
        | "InlineAgentSpec", ("provider" | "model")
        | "GroupMemberSpec", "session_id"
        | "GroupWire.Create", "title"
        | "GroupEdit", "title"
        | "GroupMemberEdit", "session_id"
        | _, "group_id" -> Some(identity ())
        | ("GroupPresetMember" | "InlineAgentSpec"), "reasoning_effort" ->
            let schema = identity ()
            schema["type"] <- strings [ "string"; "null" ]
            Some schema
        | "WorktreeWire.Apply", "target_dir" ->
            let schema = valueSchema "string"
            schema["minLength"] <- JsonValue.Create 1
            schema["maxLength"] <- JsonValue.Create 4096
            schema["pattern"] <- JsonValue.Create @"^[^\u0000-\u001F\u007F-\u009F]+(?![\s\S])"
            schema["description"] <- JsonValue.Create "A fully qualified path on the host, at most 4096 UTF-8 bytes."
            Some schema
        | ("WorktreeWire.Apply" | "WorktreeWire.Reclaim"), "worktree_id" ->
            let schema = valueSchema "string"
            schema["maxLength"] <- JsonValue.Create 128
            schema["description"] <- JsonValue.Create "At most 128 UTF-8 bytes."
            schema["pattern"] <- JsonValue.Create @"^(?!\.{1,2}(?![\s\S]))[^\s/\\\u0000-\u001F\u007F-\u009F]+(?![\s\S])"
            Some schema
        | "WorktreeWire.List", "page_size" ->
            let schema = valueSchema "integer"
            schema["minimum"] <- JsonValue.Create 1
            schema["maximum"] <- JsonValue.Create 100
            Some schema
        | "WorktreeWire.List", "cursor" -> Some(identity ())
        | "InlineAgentSpec", "workdir" ->
            let schema = nonBlankText ()
            schema["description"] <- JsonValue.Create "An absolute path on the host is required for coding members."
            Some schema
        | ("GroupMemberSpec" | "InlineAgentSpec"), "handle" ->
            let schema = valueSchema "string"
            schema["pattern"] <- JsonValue.Create @"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}(?![\s\S])"
            let reserved = JsonObject()
            reserved["pattern"] <- JsonValue.Create @"^[aA][lL][lL](?![\s\S])"
            schema["not"] <- reserved
            Some schema
        | "InlineAgentSpec", "role_prompt" ->
            let schema = nonBlankText ()
            schema["maxLength"] <- JsonValue.Create ClientLimits.maxInstructionsUtf8Bytes
            schema["description"] <- JsonValue.Create "At most 64 KiB of UTF-8."
            Some schema
        | "GroupWire.Post", "content" ->
            let schema = nonBlankText ()
            schema["maxLength"] <- JsonValue.Create GroupLimits.maximumContentBytes
            schema["description"] <- JsonValue.Create "At most 16 KiB of UTF-8."
            Some schema
        | "GroupWire.History", "after" ->
            let schema = valueSchema "integer"
            schema["minimum"] <- JsonValue.Create 0
            schema["maximum"] <- JsonValue.Create Int64.MaxValue
            Some schema
        | "Profile", "system_prompt" ->
            let schema = valueSchema "string"
            schema["maxLength"] <- JsonValue.Create ClientLimits.maxInstructionsUtf8Bytes
            schema["description"] <- JsonValue.Create "At most 64 KiB of UTF-8."
            Some schema
        | ("SettingsWire.Capabilities" | "CapabilityPage"), "session_id" -> Some(identity ())
        | "SettingsWire.AvailableModels", "operation" ->
            let schema = valueSchema "string"
            schema["const"] <- JsonValue.Create "available_models"
            Some schema
        | "SettingsWire.AvailableModels", "provider" ->
            let schema = valueSchema "string"
            schema["pattern"] <- JsonValue.Create @"^[a-zA-Z0-9_-]{1,64}(?![\s\S])"
            Some schema
        | "SettingsWire.Capabilities", "query" ->
            let schema = valueSchema "string"
            schema["maxLength"] <- JsonValue.Create 256
            Some schema
        | "SettingsWire.Capabilities", "page_size" ->
            let schema = valueSchema "integer"
            schema["minimum"] <- JsonValue.Create 1
            schema["maximum"] <- JsonValue.Create 100
            Some schema
        | "Profile", "tools"
        | "CapabilityPage", "inherited_tools" ->
            let schema = valueSchema "array"
            schema["maxItems"] <- JsonValue.Create ClientLimits.maxToolNames
            schema["uniqueItems"] <- JsonValue.Create true
            schema["items"] <- identity ()
            Some schema
        | _ -> None

    let rec shape (target: Type) : JsonNode =
        if target = typeof<JsonElement> then
            JsonValue.Create true
        elif target = typeof<RecordId> || target = typeof<string> then
            valueSchema "string"
        elif target = typeof<int64> || target = typeof<int> then
            valueSchema "integer"
        elif target = typeof<float> then
            valueSchema "number"
        elif target = typeof<bool> then
            valueSchema "boolean"
        elif isOption target then
            shape (target.GetGenericArguments()[0])
        elif isGeneric target typedefof<list<_>> then
            let array = valueSchema "array"
            array["items"] <- shape (target.GetGenericArguments()[0])
            array
        elif
            isGeneric target typedefof<Map<_, _>>
            && target.GetGenericArguments()[0] = typeof<string>
        then
            let map = valueSchema "object"
            map["additionalProperties"] <- shape (target.GetGenericArguments()[1])
            map
        elif
            target.GetInterfaces()
            |> Array.exists (fun iface -> iface.IsGenericType && iface.GetGenericTypeDefinition().Name = "IWireValue`1")
        then
            let schema = valueSchema "string"
            schema["enum"] <- strings (keys target)

            if target = typeof<RecordField> then
                let part = valueSchema "string"
                part["pattern"] <- JsonValue.Create "^part:[0-9]+$"
                let union = JsonObject()
                union["anyOf"] <- JsonArray(schema, part)
                union
            else
                schema
        else
            if not (definitions.ContainsKey target.Name) then
                definitions[target.Name] <- null

                definitions[target.Name] <-
                    if FSharpType.IsRecord(target, flags) then
                        objectShape target.Name (FSharpType.GetRecordFields(target, flags)) None
                    else
                        let union = JsonObject()
                        let cases = JsonArray()

                        for case in FSharpType.GetUnionCases(target, flags) do
                            cases.Add(objectShape target.Name (case.GetFields()) (Some(HostJson.caseName case.Name)))

                        union["oneOf"] <- cases
                        union

            let reference = JsonObject()
            reference["$ref"] <- JsonValue.Create("#/$defs/" + target.Name)
            reference

    and objectShape typeName (fields: PropertyInfo array) tag =
        objectFields
            typeName
            (fields
             |> Array.map (fun field ->
                 field.Name,
                 field.PropertyType,
                 isOption field.PropertyType || field.PropertyType = typeof<JsonElement>))
            tag

    and objectFields typeName (fields: (string * Type * bool) array) tag =
        let schema = valueSchema "object"
        let properties = JsonObject()
        let required = ResizeArray<string>()

        for name in Option.toList tag do
            let constant = valueSchema "string"
            constant["const"] <- JsonValue.Create name
            properties[HostJson.tag] <- constant
            required.Add HostJson.tag

        for name, target, optional in fields do
            properties[name] <-
                match constrainedField typeName name with
                | Some schema -> schema
                | None ->
                    let schema = shape target

                    match typeName, name with
                    | "GroupHistory", "messages" -> schema["maxItems"] <- JsonValue.Create GroupLimits.historyPageSize
                    | _ -> ()

                    if typeName = "ContextBreakdownSnapshot" && name = "top_consumers" then
                        schema["maxItems"] <- JsonValue.Create 5

                    if
                        typeName = "RequestPreviewSnapshot"
                        && List.contains name [ "tools"; "messages"; "queued"; "cache_turns" ]
                    then
                        schema["maxItems"] <- JsonValue.Create ClientLimits.requestPreviewPageSize

                    schema

            if not optional then
                required.Add name

        let requires name =
            let requirement = JsonObject()
            requirement["required"] <- strings [ name ]
            requirement

        if typeName = "InlineAgentSpec" then
            let condition = JsonObject()
            let directoryWorkspace = JsonObject()
            directoryWorkspace["enum"] <- strings [ "dir_ro"; "dir_rw"; "worktree" ]
            condition["properties"] <- JsonObject([ KeyValuePair("workspace", directoryWorkspace :> JsonNode) ])
            schema["if"] <- condition
            schema["then"] <- requires "workdir"

        let draftOnly =
            match typeName with
            | "SettingsWire.Capabilities" -> Some "profile"
            | "CapabilityPage" -> Some "inherited_tools"
            | _ -> None

        for field in Option.toList draftOnly do
            let restriction = JsonObject()
            restriction["required"] <- strings [ "session_id"; field ]
            schema["not"] <- restriction

        schema["properties"] <- properties
        schema["required"] <- strings required
        schema["additionalProperties"] <- JsonValue.Create false
        schema

    let requestShapes =
        [
            "RequestWire.Answer", "answer", None
            "RequestWire.Btw", "btw", None
            "RequestWire.DeleteSession", "delete_session", None
            "RequestWire.HostStatus", "host_status", None
            "RequestWire.Quit", "quit_agent", None
            "RequestWire.Rename", "rename", None
            "RequestWire.Submit", "message", None
            "RequestWire.Subscribe", "subscribe", None
            "ControlWire.Session", "control", Some "cancel"
            "ControlWire.Compact", "control", Some "compact"
            "ControlWire.Rewind", "control", Some "rewind"
            "ControlWire.Fork", "control", Some "fork"
            "ControlWire.Budget", "control", Some "budget"
            "ControlWire.Bind", "control", Some "bind"
            "HistoryWire.RequestPreview", "history", Some "request_preview"
            "HistoryWire.Context", "history", Some "context"
            "HistoryWire.InputDraft", "history", Some "input_draft"
            "HistoryWire.RecordText", "history", Some "record_text"
            "HistoryWire.Conversation", "history", Some "conversation"
            "SessionsWire.Query", "sessions", None
            "SettingsWire.Get", "settings", Some "get"
            "SettingsWire.Update", "settings", Some "update"
            "SettingsWire.Reload", "settings", Some "reload"
            "SettingsWire.Capabilities", "settings", Some "capabilities"
            "SettingsWire.AvailableModels", "settings", Some "available_models"
            "ProfileWire.List", "profile", Some "list"
            "ProfileWire.Named", "profile", Some "get"
            "ProfileWire.Save", "profile", Some "save"
            for kind, prefix, target in
                [
                    "group", "GroupWire.", typeof<GroupRequest>
                    "worktree", "WorktreeWire.", typeof<WorktreeRequest>
                    "group_preset", "GroupPresetWire.", typeof<GroupPresetRequest>
                ] do
                let contract = WireContract.describe target

                for case in FSharpType.GetUnionCases(target, flags) do
                    prefix + case.Name, kind, Some contract.cases[case.Tag].name
        ]

    let rec contractFields target selected =
        let contract = WireContract.describe target

        let cases =
            match selected with
            | Some name -> [| contract.cases |> Array.find (fun case -> case.name = name) |]
            | None -> contract.cases

        [|
            if contract.tag <> "" then
                yield contract.tag, typeof<string>, false
            for case in cases do
                for field in case.fields do
                    if field.name = "" then
                        yield! contractFields field.target None
                    else
                        let target =
                            if field.nullable || field.objectEntries then
                                typeof<JsonElement>
                            elif field.name = "state" && target = typeof<SessionsQuery> then
                                typeof<string>
                            else
                                field.target

                        yield
                            field.name,
                            target,
                            (isOption field.target
                             || field.fallback.IsSome
                             || field.nullable
                             || cases.Length > 1)
        |]
        |> Array.distinctBy (fun (name, _, _) -> name)

    for name, kind, operation in requestShapes |> List.sortBy (fun (name, _, _) -> name) do
        let request =
            (WireContract.describe typeof<Request>).cases
            |> Array.find (fun case -> case.name = kind)

        let fields =
            [|
                yield "kind", typeof<string>, false
                for field in request.fields do
                    if field.name = "" then
                        if kind = "message" || kind = "rename" || kind = "sessions" then
                            yield! contractFields field.target None
                        elif kind = "history" then
                            yield "id", typeof<string>, false
                            yield "session_id", typeof<string>, false
                            yield! contractFields typeof<HistoryReadView> operation
                        else
                            yield! contractFields field.target operation
                    else
                        yield
                            field.name,
                            (if field.nullable then typeof<JsonElement> else field.target),
                            (isOption field.target || field.fallback.IsSome || field.nullable)
            |]
            |> Array.distinctBy (fun (name, _, _) -> name)

        let definition = objectFields name fields None

        if kind = "group" || kind = "group_preset" || kind = "worktree" then
            let properties = nonNull definition["properties"]
            (nonNull properties["kind"])["const"] <- JsonValue.Create kind
            (nonNull properties["operation"])["const"] <- JsonValue.Create(Option.get operation)

        if name = "RequestWire.Submit" then
            let condition = JsonObject()
            condition["required"] <- strings [ "idle_overrides" ]
            definition["if"] <- condition
            let requiresIdle = JsonObject()
            let idle = JsonObject()
            idle["const"] <- JsonValue.Create true
            let properties = JsonObject()
            properties["require_idle"] <- idle
            requiresIdle["properties"] <- properties
            requiresIdle["required"] <- strings [ "require_idle" ]
            definition["then"] <- requiresIdle

        if name = "SettingsWire.Update" then
            let values =
                objectShape "ConfigDto" (FSharpType.GetRecordFields(typeof<ConfigDto>, flags)) None

            values["minProperties"] <- JsonValue.Create 1

            for field in (nonNull values["properties"]).AsObject() |> Seq.toList do
                let nullable = JsonObject()
                nullable["anyOf"] <- JsonArray((nonNull field.Value).DeepClone(), valueSchema "null")
                (nonNull values["properties"])[field.Key] <- nullable

            (nonNull definition["properties"])["values"] <- values

        definitions[name] <- definition

    shape typeof<Notification> |> ignore

    let root = JsonObject()
    root["$schema"] <- JsonValue.Create "https://json-schema.org/draft/2020-12/schema"
    root["title"] <- JsonValue.Create "Galatea client protocol"

    root["description"] <-
        JsonValue.Create
            "Request objects and the Notification union. See docs/client.md for semantic constraints. Do not edit. Regenerate with GALATEA_UPDATE_SCHEMA=1."

    root["x-problem-codes"] <- strings (keys typeof<ProblemCode>)
    root["$defs"] <- definitions

    root.ToJsonString(JsonSerializerOptions(WriteIndented = true)).Replace("\r\n", "\n")
    + "\n"

let tests =
    testList
        "protocol schema/unit"
        [
            testCase "the committed schema matches the protocol types"
            <| fun () ->
                let generated = generate ()

                if Environment.GetEnvironmentVariable "GALATEA_UPDATE_SCHEMA" = "1" then
                    File.WriteAllText(schemaPath, generated)

                let committed =
                    if File.Exists schemaPath then
                        File.ReadAllText(schemaPath).Replace("\r\n", "\n")
                    else
                        ""

                Expect.equal committed generated "review the wire change and regenerate with GALATEA_UPDATE_SCHEMA=1"

            testCase "workspace snapshots reject unknown access and state values"
            <| fun () ->
                for raw in
                    [
                        """{"kind":"dir","path":"/repo","access":"write"}"""
                        """{"kind":"worktree","path":"/repo","worktree_id":"id","repo_root":"/git","base_commit":"a","state":"pending"}"""
                    ] do
                    use json = JsonDocument.Parse raw
                    Expect.isError (HostJson.decode<WorkspaceSnapshot> json.RootElement) "unknown enum"
            testCase "group history has an optional bounded sequence and no page size"
            <| fun () ->
                use document = JsonDocument.Parse(generate ())
                let definitions = document.RootElement.GetProperty "$defs"
                let history = definitions.GetProperty "GroupWire.History"
                let fields = history.GetProperty "properties"
                let after = fields.GetProperty "after"
                Expect.equal (after.GetProperty("type").GetString()) "integer" "cursor type"
                Expect.equal (after.GetProperty("minimum").GetInt64()) 0L "first cursor"
                Expect.equal (after.GetProperty("maximum").GetInt64()) Int64.MaxValue "last cursor"
                Expect.isFalse (fields.TryGetProperty("page_size") |> fst) "fixed page size"

                Expect.sequenceEqual
                    (history.GetProperty("required").EnumerateArray() |> Seq.map _.GetString())
                    [ "kind"; "id"; "operation"; "group_id" ]
                    "initial history can omit the cursor"

            testCase "model discovery accepts only a configured provider name or the default registration"
            <| fun () ->
                let request raw =
                    StrictJson.parseObject "request" raw |> Result.defaultWith failtest

                let decode raw = request raw |> SettingsRequest.decode

                Expect.equal
                    (decode """{"kind":"settings","id":"models","operation":"available_models"}""")
                    (Ok(SettingsRequest.AvailableModels None))
                    "default registration"

                Expect.equal
                    (decode
                        """{"kind":"settings","id":"models","operation":"available_models","provider":"chatgpt-2"}""")
                    (Ok(SettingsRequest.AvailableModels(Some "chatgpt-2")))
                    "configured name"

                for raw in
                    [
                        """{"kind":"settings","id":"models","operation":"available_models","provider":"/tmp/auth.json"}"""
                        """{"kind":"settings","id":"models","operation":"available_models","path":"/tmp/auth.json"}"""
                    ] do
                    Expect.isError (decode raw) "filesystem path rejected"

            testCase "session checklist is optional and has typed item records"
            <| fun () ->
                use document = JsonDocument.Parse(generate ())
                let definitions = document.RootElement.GetProperty "$defs"
                let session = definitions.GetProperty "SessionSnapshot"
                let todos = session.GetProperty("properties").GetProperty("todos")
                Expect.equal (todos.GetProperty("type").GetString()) "array" "list shape"

                Expect.equal
                    (todos.GetProperty("items").GetProperty("$ref").GetString())
                    "#/$defs/TodoItemSnapshot"
                    "item contract"

                let fields =
                    session.GetProperty("required").EnumerateArray()
                    |> Seq.map (fun value -> nonNull (value.GetString()))

                Expect.isFalse (Seq.contains "todos" fields) "checklist may be omitted"

            testCase "side question session identity uses the shared constraint"
            <| fun () ->
                use document = JsonDocument.Parse(generate ())
                let definitions = document.RootElement.GetProperty "$defs"

                let properties =
                    definitions.GetProperty("RequestWire.Btw").GetProperty("properties")

                let identity = properties.GetProperty "session_id"
                Expect.equal (identity.GetProperty("pattern").GetString()) @"\S" "nonblank identity"
                Expect.equal (identity.GetProperty("maxLength").GetInt32()) 256 "maximum length"
                Expect.equal (identity.GetProperty("description").GetString()) "At most 256 UTF-8 bytes." "byte limit"

            testCase "cancel input is optional and turn_finished requires the Session and input"
            <| fun () ->
                use schema = JsonDocument.Parse(generate ())
                let definitions = schema.RootElement.GetProperty("$defs")

                let required (definition: JsonElement) =
                    definition.GetProperty("required").EnumerateArray()
                    |> Seq.map (fun field -> field.GetString() |> nonNull)
                    |> Set.ofSeq

                let cancel = definitions.GetProperty("ControlWire.Session")
                let input = cancel.GetProperty("properties").GetProperty("input")
                Expect.equal (input.GetProperty("maxLength").GetInt32()) 256 "bounded receipt"
                Expect.isFalse ((required cancel).Contains "input") "session cancel stays supported"

                let finished =
                    definitions.GetProperty("Notification").GetProperty("oneOf").EnumerateArray()
                    |> Seq.find (fun case ->
                        let kind = case.GetProperty("properties").GetProperty("kind").GetProperty("const")
                        kind.GetString() = "turn_finished")

                Expect.equal (required finished) (set [ "kind"; "session"; "input" ]) "strict notification fields"
                let notification = Notification.TurnFinished("session", "receipt")

                Expect.equal
                    (Protocol.encode notification
                     |> ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes)
                    (Ok notification)
                    "completion is decoded as a notification"

                Expect.isError
                    (ClientProtocol.decode
                        ClientLimits.maxObjectUtf8Bytes
                        """{"kind":"turn_finished","session":"s","input":" "}""")
                    "blank receipt is rejected"

            testCase "rewind schema requires the Session and input and the host replies with a receipt"
            <| fun () ->
                use schema = JsonDocument.Parse(generate ())
                let definitions = schema.RootElement.GetProperty("$defs")
                let rewind = definitions.GetProperty("ControlWire.Rewind")

                let properties =
                    rewind.GetProperty("properties").EnumerateObject()
                    |> Seq.map _.Name
                    |> Set.ofSeq

                Expect.equal properties (set [ "kind"; "id"; "control"; "session"; "before_input" ]) "rewind fields"

                let required =
                    rewind.GetProperty("required").EnumerateArray()
                    |> Seq.map (fun field -> field.GetString() |> nonNull)
                    |> Set.ofSeq

                Expect.contains required "session" "required Session"
                Expect.contains required "before_input" "required input"

                let receipt = Notification.Accepted("rewind", "session", "position", 2L)

                Expect.equal
                    (Protocol.encode receipt |> ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes)
                    (Ok receipt)
                    "standard control receipt"

            testCase "request preview uses a correlated strict history view"
            <| fun () ->
                let request =
                    Request.ReadHistory(
                        "inspect",
                        {
                            session = "s"
                            view = HistoryReadView.RequestPreview 64
                        }
                    )

                let encoded = ClientProtocol.encode request
                Expect.stringContains encoded "\"view\":\"request_preview\"" "dedicated history view"
                Expect.equal (Protocol.decode ClientLimits.maxObjectUtf8Bytes encoded) (Ok request) "request round-trip"

                for invalid in
                    [
                        encoded.Replace("64", "-1")
                        encoded.Replace("64", "null")
                        encoded.Replace("64", "64,\"extra\":0")
                    ] do
                    Expect.isError
                        (Protocol.decode ClientLimits.maxObjectUtf8Bytes invalid)
                        "strict request shape and range"

            testCase "context history request and response round-trip with the shared schema"
            <| fun () ->
                let request =
                    Request.ReadHistory(
                        "inspect",
                        {
                            session = "stored"
                            view = HistoryReadView.Context
                        }
                    )

                let encoded = ClientProtocol.encode request
                Expect.stringContains encoded "\"view\":\"context\"" "dedicated history view"
                Expect.equal (Protocol.decode ClientLimits.maxObjectUtf8Bytes encoded) (Ok request) "request round-trip"

                let reply =
                    Notification.History("inspect", HistoryReply.Context QueryResponseFixtures.context)

                let encoded = Protocol.encode reply
                Expect.stringContains encoded "\"cache_read\":100" "snake_case spend"

                Expect.equal
                    (ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes encoded)
                    (Ok reply)
                    "notification round-trip"

                Expect.isTrue (Response.matches request reply) "reply belongs to request"
                let schema = (JsonNode.Parse(File.ReadAllText schemaPath) |> nonNull).AsObject()
                let definitions = (nonNull schema["$defs"]).AsObject()
                Expect.isTrue (definitions.ContainsKey "HistoryWire.Context") "context request schema"
                Expect.isTrue (definitions.ContainsKey "ContextBreakdownSnapshot") "context reply schema"

            testCase "capability schemas support drafts and describe the inherited selection limit"
            <| fun () ->
                use document = JsonDocument.Parse(generate ())
                let definitions = document.RootElement.GetProperty("$defs")
                let request = definitions.GetProperty "SettingsWire.Capabilities"
                let reply = definitions.GetProperty "CapabilityPage"
                let fields (schema: JsonElement) = schema.GetProperty "properties"

                let required (schema: JsonElement) =
                    schema.GetProperty("required").EnumerateArray()
                    |> Seq.map (fun item -> item.GetString() |> nonNull)
                    |> Seq.toList

                for schema in [ request; reply ] do
                    Expect.isFalse (List.contains "session_id" (required schema)) "drafts omit session_id"
                    Expect.isTrue ((fields schema).TryGetProperty("session_id") |> fst) "Sessions retain their ID"

                Expect.isTrue ((fields request).TryGetProperty("profile") |> fst) "drafts can select a profile"
                let inherited = (fields reply).GetProperty "inherited_tools"
                Expect.equal (inherited.GetProperty("maxItems").GetInt32()) 4096 "bounded baseline"

            testCase "settings schema covers every configuration section and omits visual preferences"
            <| fun () ->
                use document = JsonDocument.Parse(generate ())
                let definitions = document.RootElement.GetProperty "$defs"

                let containsField (schema: string) (field: string) =
                    definitions.GetProperty(schema).GetProperty("properties").TryGetProperty(field)
                    |> fst

                Expect.isFalse
                    (containsField "SettingsSnapshot" "local")
                    "settings snapshots omit the local settings object"

                let hostScope =
                    definitions.GetProperty("PermissionsDto").GetProperty("properties").GetProperty("allow_unsandboxed")

                Expect.equal
                    (hostScope.GetProperty("type").GetString())
                    "boolean"
                    "host permission requires a JSON boolean"

                let sections =
                    definitions
                        .GetProperty("SettingsWire.Update")
                        .GetProperty("properties")
                        .GetProperty("values")
                        .GetProperty("properties")
                        .EnumerateObject()
                    |> Seq.map _.Name
                    |> Set.ofSeq

                Expect.equal
                    sections
                    (set
                        [
                            "providers"
                            "model"
                            "classifier_model"
                            "permissions"
                            "shell"
                            "mcp"
                            "hooks"
                        ])
                    "all and only supported sections"

                Expect.isFalse (definitions.TryGetProperty("LocalSettings") |> fst) "the local type is absent"

            testCase "notification variants and problem codes are closed"
            <| fun () ->
                use document = JsonDocument.Parse(generate ())
                let definitions = document.RootElement.GetProperty "$defs"

                let cases =
                    definitions.GetProperty("Notification").GetProperty("oneOf").EnumerateArray()
                    |> Seq.map (fun case ->
                        Expect.isFalse
                            (case.GetProperty("additionalProperties").GetBoolean())
                            "unknown members are refused"

                        case.GetProperty("properties").GetProperty("kind").GetProperty("const").GetString())
                    |> Set.ofSeq

                Expect.contains cases "startup_notice" "startup notices have a typed shape"
                Expect.contains cases "capabilities" "capabilities have a distinct reply shape"

                let groupCases =
                    cases
                    |> Set.filter (fun name -> nonNull name |> _.StartsWith("group", StringComparison.Ordinal))

                Expect.equal
                    groupCases
                    (set
                        [
                            "group"
                            "group_updated"
                            "group_preset"
                            "group_deleted"
                            "group_message"
                            "group_delta"
                        ])
                    "only new group notification kinds are emitted"

                let codes =
                    definitions.GetProperty("ProtocolProblem").GetProperty("properties").GetProperty("code")

                let values (schema: JsonElement) =
                    schema.GetProperty("enum").EnumerateArray()
                    |> Seq.map _.GetString()
                    |> Seq.toList

                Expect.equal
                    (values codes)
                    [
                        "invalid_request"
                        "refused"
                        "not_found"
                        "active_subtree"
                        "too_large"
                        "unavailable"
                        "internal"
                    ]
                    "problem codes are a closed enumeration"

                let property (name: string) (field: string) =
                    definitions.GetProperty(name).GetProperty("properties").GetProperty(field)

                Expect.equal
                    (values (property "QuestionSnapshot" "kind"))
                    [ "prompt"; "approval" ]
                    "the question kind identifies prompts and approvals"

                Expect.equal
                    (values (property "HostTaskStatus" "state"))
                    [ "pending"; "running"; "waiting_for_permission"; "waiting_for_answer" ]
                    "host task state uses the declared wire values"
        ]
