module Galatea.Agent.ContextTests

open System
open Expecto
open Galatea.Agent

let private session = SessionId "s"

let private message id parent body : Message =
    { id = MessageId id
      session = session
      parent = parent |> Option.map MessageId
      at = DateTimeOffset.UnixEpoch
      body = body }

let private user text =
    MessageBody.Input(Source.User, [ Part.Text text ])

let private assistant input text =
    MessageBody.Assistant
        { model = "m"
          parts = [ Part.Text text ]
          calls = []
          reasoning = None
          native = None
          usage =
            { Usage.zero with
                input = input
                output = 10L }
          stop = StopReason.Natural }

let private settings =
    { model = "m"
      effort = None
      directory = "/work"
      tools = Set.empty
      mode = PermissionMode.Default }

let private tree messages =
    messages |> List.map (fun (m: Message) -> m.id, m) |> Map.ofList

let private ids path =
    path |> List.map (fun (m: Message) -> let (MessageId id) = m.id in id)

let tests =
    testList
        "context"
        [ testList
              "unit"
              [ testCase "path follows parents from the head, oldest first"
                <| fun () ->
                    let messages =
                        tree
                            [ message "a" None (user "one")
                              message "b" (Some "a") (assistant 0L "two")
                              message "c" (Some "b") (user "three")
                              message "x" (Some "a") (user "abandoned branch") ]

                    Expect.equal (ids (Context.path messages (Some(MessageId "c")))) [ "a"; "b"; "c" ] "active branch"
                    Expect.equal (ids (Context.path messages (Some(MessageId "x")))) [ "a"; "x" ] "other branch"
                    Expect.isEmpty (Context.path messages None) "empty Session"

                testCase "path starts at the latest summary"
                <| fun () ->
                    let messages =
                        tree
                            [ message "a" None (user "old")
                              message "s1" (Some "a") (MessageBody.Summary "first")
                              message "b" (Some "s1") (user "middle")
                              message "s2" (Some "b") (MessageBody.Summary "second")
                              message "c" (Some "s2") (user "new") ]

                    Expect.equal (ids (Context.path messages (Some(MessageId "c")))) [ "s2"; "c" ] "latest boundary"

                testCase "a reported input count anchors the estimate"
                <| fun () ->
                    let path =
                        [ message "a" None (user (String('x', 40_000)))
                          message "b" (Some "a") (assistant 1_000L "ok")
                          message "c" (Some "b") (user (String('y', 400))) ]

                    let request = Context.build settings "" [] path
                    // 1,000 reported input + 10 output + 100 approximated tokens + framing.
                    Expect.equal (Context.estimate request) (1_000L + 10L + 100L + 8L) "anchored estimate"

                testCase "without a report the whole request is approximated"
                <| fun () ->
                    let request =
                        Context.build settings (String('i', 400)) [] [ message "a" None (user (String('x', 400))) ]

                    Expect.equal (Context.estimate request) (100L + 100L + 8L) "approximate estimate"

                testCase "compaction triggers when input and reserved output reach the window"
                <| fun () ->
                    Expect.isFalse (Context.needsCompaction 1_000L 100L 899L) "below"
                    Expect.isTrue (Context.needsCompaction 1_000L 100L 900L) "at the limit" ] ]
