module Galatea.App.ReplyDecodingTests

open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open Galatea.Protocol

let private decode = ClientProtocol.decode 1_000_000

let private mutate notification (change: JsonObject -> unit) =
    let node = (HostJson.serializeToNode notification |> nonNull).AsObject()
    change node
    decode (node.ToJsonString())

let private objectAt (node: JsonObject) (names: string list) =
    names
    |> List.fold (fun (current: JsonObject) name -> (nonNull (current[name])).AsObject()) node

let private problemOf id text =
    Ok(
        Notification.Problem
            {
                id = Some id
                session = None
                code = ProblemCode.InvalidRequest
                text = text
            }
    )

let private content =
    {
        parts =
            [
                HistoryPart.Text "hello"
                HistoryPart.Image("files/image.png", "image/png", Some 300L)
                HistoryPart.Saved("files/notes.txt", "preview", None)
            ]
        part_count = 3
        complete = false
    }

let private message body =
    Notification.Message
        {
            id = "m"
            session = "s"
            parent = Some "previous"
            sequence = 5L
            body = body
        }

let private outcome = HistoryResponseFixtures.outcome OutcomeKind.Failed "exit 1"

let private roundTrips =
    let snapshot = QueryResponseFixtures.snapshot "s"

    [
        Notification.Quitting "quit"
        Notification.Host
            {
                instance = "host"
                mode = HostMode.Shared
            }
        Notification.Accepted("send", "s", "input", 4L)
        Notification.Session { snapshot with stepping = true }
        Notification.StartupNotice("host", 1, "Plugin skipped.")
        Notification.Problem
            {
                id = Some "failed"
                session = Some "s"
                code = ProblemCode.Refused
                text = "Refused."
            }
        Notification.Delta("s", Some "previous", true, "thinking")
        Notification.Delta("s", None, false, "answer")
        Notification.Settings("settings", SettingsFixtures.defaults)
        Notification.Capabilities("tools", QueryResponseFixtures.capabilities "s")
        Notification.ToolCatalogChanged
        Notification.Sessions(
            "list",
            {
                entries =
                    [
                        {
                            snapshot = snapshot
                            activity = "Idle"
                            priority = 2L
                            last_activity = 3L
                        }
                    ]
                cursor = Some "next"
            }
        )
        Notification.Renamed("rename", "s")
        for source in
            [
                InputSource.User
                InputSource.Peer(OriginKind.Session, "child")
                InputSource.Task "t"
                InputSource.System "user-shell"
            ] do
            message (MessageContent.Input(source, content, true))
        message (MessageContent.Assistant(content, Some "thinking", [ HistoryResponseFixtures.call "c" "shell" "{}" ]))
        message (MessageContent.Result("c", ToolReply.Finished outcome))
        message (MessageContent.Result("c", ToolReply.Started "t"))
        message (MessageContent.Summary { text = "summary"; complete = true })
        message (MessageContent.Notice { text = "Stopped."; complete = true })
        for state in
            [
                TaskRunState.Pending
                TaskRunState.Waiting
                TaskRunState.Running
                TaskRunState.Done outcome
            ] do
            Notification.Task(HistoryResponseFixtures.task "s" "t" "c" "shell" state)
        Notification.History("draft", HistoryReply.InputDraft { input = "m"; text = "draft" })
        Notification.History("page", HistoryResponseFixtures.page [] [] None)
        Notification.History(
            "read",
            HistoryReply.RecordText
                {
                    record = RecordId.create "m"
                    field = RecordField.Part 0
                    range_start = 0L
                    range_end = 3L
                    total_bytes = 3L
                    complete = true
                    text = "abc"
                }
        )
    ]

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "every notification and conversation variant round trips through the host codec"
                <| fun () ->
                    for notification in roundTrips do
                        let wire = Protocol.encode notification
                        Expect.equal (decode wire) (Ok notification) wire

                testCase "draft capability pages omit the session ID and validate inherited tool lists"
                <| fun () ->
                    let draft =
                        { QueryResponseFixtures.capabilities "s" with
                            session_id = None
                            inherited_tools = Some []
                        }

                    let reply = Notification.Capabilities("draft-tools", draft)
                    let wire = Protocol.encode reply
                    Expect.isFalse (wire.Contains "session_id") "draft reply omits the ID"
                    use document = JsonDocument.Parse wire

                    let inherited =
                        document.RootElement.GetProperty("items").GetProperty("inherited_tools")

                    Expect.equal (inherited.GetArrayLength()) 0 "explicit empty profile remains distinguishable"
                    Expect.equal (decode wire) (Ok reply) "draft reply round trip"

                    let invalid inherited =
                        Notification.Capabilities(
                            "draft-tools",
                            { draft with
                                inherited_tools = Some inherited
                            }
                        )
                        |> Protocol.encode
                        |> decode

                    Expect.equal
                        (invalid [ "x"; "x" ])
                        (problemOf "draft-tools" "$.items.inherited_tools has duplicate entries.")
                        "duplicates are rejected"

                    Expect.equal
                        (invalid [ for i in 0..4096 -> string<int> i ])
                        (problemOf "draft-tools" "$.items.inherited_tools has too many entries.")
                        "count limit"

                    let bound =
                        Notification.Capabilities("draft-tools", { draft with session_id = Some "s" })

                    Expect.equal
                        (Protocol.encode bound |> decode)
                        (problemOf "draft-tools" "$.items.inherited_tools is only available for drafts.")
                        "a Session reply carries only its current page"

                testCase "record and union fields are required and wrong case fields are refused"
                <| fun () ->
                    let input = message (MessageContent.Input(InputSource.User, content, true))
                    let body (node: JsonObject) = objectAt node [ "message"; "body" ]

                    Expect.equal
                        (mutate input (fun node -> (body node).Remove "source" |> ignore))
                        (Error "$.message.body.source is required")
                        "input needs a typed source"

                    Expect.equal
                        (mutate input (fun node -> (body node)["reasoning"] <- JsonValue.Create "unrelated"))
                        (Error "$.message.body.reasoning is not a known field")
                        "reasoning belongs to an assistant turn"

                    let result = message (MessageContent.Result("c", ToolReply.Started "t"))

                    Expect.equal
                        (mutate result (fun node ->
                            (objectAt node [ "message"; "body"; "reply" ])["outcome"] <- JsonObject()))
                        (Error "$.message.body.reply.outcome is not a known field")
                        "a started result carries its task"

                    let task =
                        Notification.Task(HistoryResponseFixtures.task "s" "t" "c" "shell" (TaskRunState.Done outcome))

                    Expect.equal
                        (mutate task (fun node -> (objectAt node [ "task"; "state" ]).Remove "outcome" |> ignore))
                        (Error "$.task.state.outcome is required")
                        "a settled task always carries its outcome"

                    Expect.equal
                        (mutate input (fun node ->
                            let parts = nonNull ((objectAt node [ "message"; "body"; "content" ])["parts"])
                            let image = nonNull (parts[1])
                            image["media_type"] <- null))
                        (Error "$.message.body.content.parts[1].media_type cannot be null")
                        "media metadata is typed inside a list"

                testCase "absent optional members are omitted and explicit null is refused"
                <| fun () ->
                    let reply = Notification.Settings("s", SettingsFixtures.defaults)
                    let wire = Protocol.encode reply
                    Expect.isFalse (wire.Contains "auth_file") "an absent setting is omitted"

                    Expect.equal
                        (mutate reply (fun node -> (objectAt node [ "items"; "saved" ])["auth_file"] <- null))
                        (problemOf "s" "$.items.saved.auth_file cannot be null")
                        "a malformed reply remains correlated"

                    Expect.equal
                        (mutate reply (fun node -> (objectAt node [ "items"; "saved" ]).Remove "model" |> ignore))
                        (problemOf "s" "$.items.saved.model is required")
                        "required settings do not default"

                    Expect.equal
                        (decode """{"kind":"delta","session":"s","after":null,"reasoning":false,"text":"delta"}""")
                        (Error "$.after cannot be null")
                        "optional union members are absent"

                testCase "unknown variants and duplicate fields are refused"
                <| fun () ->
                    Expect.equal
                        (decode """{"kind":"unknown"}""")
                        (Error "$.kind is not a known case")
                        "notification tag"

                    Expect.equal
                        (decode """{"kind":"session","kind":"quitting","id":"q"}""")
                        (Error "$.kind is repeated")
                        "duplicate tags cannot change the case"

                    let reply =
                        Protocol.encode (
                            Notification.History("h", HistoryReply.InputDraft { input = "m"; text = "text" })
                        )

                    Expect.equal
                        (decode (reply.Replace("\"input\":\"m\"", "\"input\":\"m\",\"input\":\"other\"")))
                        (problemOf "h" "$.items.draft.input is repeated")
                        "duplicate members in a nested record"

                    Expect.equal
                        (decode (reply.Replace("\"input\":\"m\"", "\"input\":\"m\",\"\\u0069nput\":\"other\"")))
                        (problemOf "h" "$.items.draft.input is repeated")
                        "escaped duplicate keys retain reply correlation"

                    Expect.equal
                        (decode """{"kind":"history","id":"h","\u0069d":"other","items":null}""")
                        (Error "$.id is repeated")
                        "an ambiguous reply id cannot correlate"

                    Expect.equal
                        (decode """{"kind":"history","\u006b\uD800":0,"id":"h","items":{}}""")
                        (problemOf "h" "$ is not valid JSON")
                        "invalid property text is rejected with the reply id"

                    Expect.isError (ClientProtocol.decode 10 (Protocol.encode (Notification.Quitting "q"))) "line limit"
            ]
    ]


module private Readiness =

    open System
    open System.Collections.Generic
    open System.IO
    open System.Text.Json.Nodes
    open Expecto
    open Galatea.App.Common
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui


    let tests =
        testList
            "readiness/unit"
            [
                testCase "readiness wire fields are required and reject unknown or secret-shaped members"
                <| fun () ->
                    let snapshot =
                        { SettingsFixtures.defaults with
                            provider_readiness =
                                Map.ofList
                                    [
                                        "openai",
                                        {
                                            credential_present = true
                                            status = "presence only"
                                        }
                                    ]
                            preset_env_present = [ "OPENAI_API_KEY" ]
                        }

                    let encoded = Protocol.encode (Notification.Settings("ready", snapshot))

                    Expect.equal
                        (ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes encoded)
                        (Ok(Notification.Settings("ready", snapshot)))
                        "wire round-trip"

                    for field in [ "provider_readiness"; "preset_env_present" ] do
                        let root = JsonNode.Parse encoded |> nonNull
                        (nonNull root["items"]).AsObject().Remove field |> ignore

                        match ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes (root.ToJsonString()) with
                        | Ok(Notification.Problem problem) ->
                            Expect.equal problem.code ProblemCode.InvalidRequest "required metadata"
                        | other -> failtestf "Expected strict rejection: %A" other

                    let root = JsonNode.Parse encoded |> nonNull

                    let items = nonNull root["items"]
                    let providers = nonNull items["provider_readiness"]
                    let readiness = nonNull providers["openai"]
                    readiness.AsObject()["secret"] <- JsonValue.Create "forbidden"

                    match ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes (root.ToJsonString()) with
                    | Ok(Notification.Problem problem) ->
                        Expect.equal problem.code ProblemCode.InvalidRequest "strict readiness contract"
                    | other -> failtestf "Expected strict rejection: %A" other
            ]


let tests = testList "reply decoding" (existingTests @ [ Readiness.tests ])
