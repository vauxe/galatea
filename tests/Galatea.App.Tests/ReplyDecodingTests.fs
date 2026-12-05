module Galatea.App.ReplyDecodingTests

open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open Galatea.Protocol

let private decode = ClientProtocol.readFrame 1_000_000

let private mutate notification (change: JsonObject -> unit) =
    let node = (TestJson.node notification |> nonNull).AsObject()
    change node
    decode (node.ToJsonString())

let private objectAt (node: JsonObject) (names: string list) =
    names
    |> List.fold (fun (current: JsonObject) name -> (nonNull (current[name])).AsObject()) node

let private invalidReply id text =
    Error(ClientReadError.InvalidReply(id, text))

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
    ServerFrame.Event(
        HostEvent.Message
            {
                id = "m"
                session = "s"
                parent = Some "previous"
                sequence = 5L
                body = body
            }
    )

let private outcome = HistoryResponseFixtures.outcome OutcomeKind.Failed "exit 1"

let private roundTrips =
    let snapshot = QueryResponseFixtures.snapshot "s"

    [
        ServerFrame.Reply(HostReply.Quitting "quit")
        ServerFrame.Event(
            HostEvent.Host
                {
                    instance = "host"

                }
        )
        ServerFrame.Reply(HostReply.Accepted(AdmissionKind.Message, "send", "s", "input", 4L))
        ServerFrame.Event(HostEvent.Session { snapshot with stepping = true })
        ServerFrame.Event(HostEvent.StartupNotice("host", 1, "Plugin skipped."))
        ServerFrame.Problem
            {
                owner = ProblemOwner.Request "failed"
                code = ProblemCode.Refused
                text = "Refused."
            }
        ServerFrame.Event(HostEvent.Delta("s", Some "previous", true, "thinking"))
        ServerFrame.Event(HostEvent.Delta("s", None, false, "answer"))
        ServerFrame.Reply(HostReply.Settings("settings", SettingsFixtures.defaults))
        ServerFrame.Reply(HostReply.Capabilities("tools", QueryResponseFixtures.capabilities "s"))
        ServerFrame.Event HostEvent.Stopping
        ServerFrame.Event(HostEvent.ToolCatalogChanged)
        ServerFrame.Reply(
            HostReply.Sessions(
                "list",
                SessionPage.create
                    [
                        {
                            snapshot = snapshot |> SessionSummary.ofDetail
                            activity = "Idle"
                            priority = 2L
                            last_activity = 3L
                        }
                    ]
                    (Some "next")
            )
        )
        ServerFrame.Reply(HostReply.SessionDetail("continue", snapshot))
        ServerFrame.Reply(HostReply.Renamed("rename", "s"))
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
            ServerFrame.Event(HostEvent.Task(HistoryResponseFixtures.task "s" "t" "c" "shell" state))
        ServerFrame.Reply(HostReply.History("draft", "s", HistoryReply.InputDraft { input = "m"; text = "draft" }))
        ServerFrame.Reply(HostReply.History("page", "s", HistoryResponseFixtures.page [] [] None))
        ServerFrame.Reply(
            HostReply.History(
                "read",
                "s",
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

                    let reply = ServerFrame.Reply(HostReply.Capabilities("draft-tools", draft))
                    let wire = Protocol.encode reply
                    Expect.isFalse (wire.Contains "session_id") "draft reply omits the ID"
                    use document = JsonDocument.Parse wire

                    let inherited =
                        (TestJson.payload document.RootElement).GetProperty("items").GetProperty("inherited_tools")

                    Expect.equal (inherited.GetArrayLength()) 0 "explicit empty profile remains distinguishable"
                    Expect.equal (decode wire) (Ok reply) "draft reply round trip"

                    let invalid (inherited: string list) =
                        let values = JsonArray()

                        for name in inherited do
                            values.Add name

                        mutate reply (fun node -> (objectAt node [ "result"; "items" ])["inherited_tools"] <- values)

                    Expect.equal
                        (invalid [ "x"; "x" ])
                        (invalidReply "draft-tools" "$.result.items.inherited_tools has duplicate entries.")
                        "duplicates are rejected"

                    Expect.equal
                        (invalid [ for i in 0..4096 -> string<int> i ])
                        (invalidReply "draft-tools" "$.result.items.inherited_tools is outside the allowed range")
                        "count limit"

                    Expect.equal
                        (mutate reply (fun node ->
                            (objectAt node [ "result"; "items" ])["session_id"] <- JsonValue.Create "s"))
                        (invalidReply "draft-tools" "$.result.items cannot contain both session_id and inherited_tools.")
                        "a Session reply carries only its current page"

                testCase "record and union fields are required and wrong case fields are refused"
                <| fun () ->
                    let input = message (MessageContent.Input(InputSource.User, content, true))
                    let body (node: JsonObject) = objectAt node [ "data"; "body" ]

                    Expect.equal
                        (mutate input (fun node -> (body node).Remove "source" |> ignore))
                        (Error(ClientReadError.Connection "$.data.body.source is required"))
                        "input needs a typed source"

                    Expect.equal
                        (mutate input (fun node -> (body node)["reasoning"] <- JsonValue.Create "unrelated"))
                        (Error(ClientReadError.Connection "$.data.body.reasoning is not a known field"))
                        "reasoning belongs to an assistant turn"

                    let result = message (MessageContent.Result("c", ToolReply.Started "t"))

                    Expect.equal
                        (mutate result (fun node ->
                            (objectAt node [ "data"; "body"; "reply" ])["outcome"] <- JsonObject()))
                        (Error(ClientReadError.Connection "$.data.body.reply.outcome is not a known field"))
                        "a started result carries its task"

                    let task =
                        ServerFrame.Event(
                            HostEvent.Task(HistoryResponseFixtures.task "s" "t" "c" "shell" (TaskRunState.Done outcome))
                        )

                    Expect.equal
                        (mutate task (fun node -> (objectAt node [ "data"; "state" ]).Remove "outcome" |> ignore))
                        (Error(ClientReadError.Connection "$.data.state.outcome is required"))
                        "a settled task always carries its outcome"

                    Expect.equal
                        (mutate input (fun node ->
                            let parts = nonNull ((objectAt node [ "data"; "body"; "content" ])["parts"])
                            let image = nonNull (parts[1])
                            image["media_type"] <- null))
                        (Error(
                            ClientReadError.Connection
                                "$.data.body.content.parts[1].media_type has the wrong value type"
                        ))
                        "media metadata is typed inside a list"

                testCase "absent optional members are omitted and explicit null is refused"
                <| fun () ->
                    let reply = ServerFrame.Reply(HostReply.Settings("s", SettingsFixtures.defaults))
                    let wire = Protocol.encode reply
                    Expect.isFalse (wire.Contains "auth_file") "an absent setting is omitted"

                    Expect.equal
                        (mutate reply (fun node -> (objectAt node [ "result"; "items"; "saved" ])["auth_file"] <- null))
                        (invalidReply "s" "$.result.items.saved.auth_file has the wrong value type")
                        "a malformed reply remains correlated"

                    Expect.equal
                        (mutate reply (fun node ->
                            (objectAt node [ "result"; "items"; "saved" ]).Remove "model" |> ignore))
                        (invalidReply "s" "$.result.items.saved.model is required")
                        "required settings do not default"

                    Expect.equal
                        (decode (
                            TestJson.currentFrame
                                """{"type":"event","event":"session.delta","data":{"session":"s","after":null,"reasoning":false,"text":"delta"}}"""
                        ))
                        (Error(ClientReadError.Connection "$.data.after has the wrong value type"))
                        "optional union members are absent"

                testCase "unknown variants and duplicate fields are refused"
                <| fun () ->
                    Expect.equal
                        (decode (TestJson.currentFrame """{"type":"event","event":"unknown","data":{}}"""))
                        (Error(ClientReadError.Connection "$.event is not a known case"))
                        "notification tag"

                    Expect.equal
                        (decode (
                            TestJson.currentFrame
                                """{"type":"event","event":"session.detail","event":"turn_finished","data":{}}"""
                        ))
                        (Error(ClientReadError.Connection "$.event is required and must be a unique string"))
                        "duplicate tags cannot change the case"

                    let reply =
                        Protocol.encode (
                            ServerFrame.Reply(
                                HostReply.History("h", "s", HistoryReply.InputDraft { input = "m"; text = "text" })
                            )
                        )

                    Expect.equal
                        (decode (reply.Replace("\"input\":\"m\"", "\"input\":\"m\",\"input\":\"other\"")))
                        (invalidReply "h" "$.result.items.draft.input is repeated")
                        "duplicate members in a nested record"

                    Expect.equal
                        (decode (reply.Replace("\"input\":\"m\"", "\"input\":\"m\",\"\\u0069nput\":\"other\"")))
                        (invalidReply "h" "$.result.items.draft.input is repeated")
                        "escaped duplicate keys retain reply correlation"

                    Expect.equal
                        (decode (
                            TestJson.currentFrame
                                """{"type":"reply","id":"h","result":{"op":"session.history","items":null},"\u0069d":"other"}"""
                        ))
                        (Error(ClientReadError.Connection "$.id is repeated"))
                        "an ambiguous reply id cannot correlate"

                    Expect.equal
                        (decode (
                            TestJson.currentFrame
                                """{"type":"reply","id":"h","result":{"op":"session.history","\u006b\uD800":0,"items":{}}}"""
                        ))
                        (invalidReply "h" "$.result contains an invalid property name")
                        "invalid property text is rejected with the reply id"

                    Expect.isError
                        (ClientProtocol.readFrame 10 (Protocol.encode (ServerFrame.Reply(HostReply.Quitting "q"))))
                        "line limit"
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

                    let encoded =
                        Protocol.encode (ServerFrame.Reply(HostReply.Settings("ready", snapshot)))

                    Expect.equal
                        (ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes encoded)
                        (Ok(ServerFrame.Reply(HostReply.Settings("ready", snapshot))))
                        "wire round-trip"

                    for field in [ "provider_readiness"; "preset_env_present" ] do
                        let root = JsonNode.Parse encoded |> nonNull
                        (nonNull ((nonNull root["result"]).["items"])).AsObject().Remove field |> ignore

                        match ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes (root.ToJsonString()) with
                        | Error(ClientReadError.InvalidReply(id, _)) -> Expect.equal id "ready" "required metadata"
                        | other -> failtestf "Expected strict rejection: %O" other

                    let root = JsonNode.Parse encoded |> nonNull

                    let items = nonNull ((nonNull root["result"]).["items"])
                    let providers = nonNull items["provider_readiness"]
                    let readiness = nonNull providers["openai"]
                    readiness.AsObject()["secret"] <- JsonValue.Create "forbidden"

                    match ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes (root.ToJsonString()) with
                    | Error(ClientReadError.InvalidReply(id, _)) -> Expect.equal id "ready" "strict readiness contract"
                    | other -> failtestf "Expected strict rejection: %O" other
            ]


let tests = testList "reply decoding" (existingTests @ [ Readiness.tests ])
