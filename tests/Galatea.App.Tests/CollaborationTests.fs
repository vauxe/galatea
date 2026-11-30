module Galatea.App.CollaborationTests

open System
open System.Collections.Concurrent
open System.IO
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Fixtures
open Galatea.App.Tools
open Galatea.App.Transport
open Galatea.Protocol
open Galatea.TestSupport
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

let private profile name body : Profile =
    { name = name
      display_name = Some "编辑 🧭"
      provider = None
      model = Some name
      reasoning_effort = None
      permission_mode = Some SessionPermissionMode.Ask
      tools = Some []
      raw_prompt = Some false
      system_prompt = body }

let private mkRequest target text =
    Request.Message
        { id = Guid.NewGuid().ToString("N")
          target = target
          text = text
          attachments = []
          require_idle = None
          idle_overrides = None
          context_only = false }

let private profileTests =
    testList
        "profiles/unit"
        [ testCase "YAML CRUD preserves exact Markdown and hot-reads external edits"
          <| fun () ->
              withDirectorySync "roles-" (fun root ->
                  let first =
                      { profile "editor" " \r\n# 编辑\n\n---\n" with
                          permission_mode = Some SessionPermissionMode.Plan }

                  Expect.equal (Profiles.list root |> ok) [] "initially empty"
                  Expect.equal (Profiles.save root first |> ok) first "saved"
                  Expect.equal (Profiles.get root first.name |> ok) first "Unicode metadata and body round-trip"
                  Expect.equal (Profiles.list root |> ok) [ "editor" ] "lists the safe filename"

                  let file = Path.Combine(root, "profiles", "editor.md")

                  if not (OperatingSystem.IsWindows()) then
                      Expect.equal
                          (File.GetUnixFileMode file)
                          (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                          "saved profile is private"

                  File.WriteAllText(file, "---\r\nname: editor\r\ntools: [read]\r\n---\r\nexternal\r\n")
                  let edited = Profiles.get root "editor" |> ok
                  Expect.equal edited.system_prompt "external\r\n" "do not normalize the prompt"
                  Expect.equal edited.tools (Some [ "read" ]) "hot-read tools"
                  Expect.isNone edited.raw_prompt "omitting raw mode leaves the default"
                  Expect.equal (Profiles.delete root "editor" |> ok) "editor" "deletes the template"
                  Expect.isError (Profiles.get root "editor") "template no longer exists")
          testCase "YAML refuses duplicate frontmatter keys with distinct values"
          <| fun () ->
              let raw =
                  "---\nname: editor\npermission_mode: ask\npermission_mode: bypass\n---\nbody"

              Expect.isError (Profiles.parse "editor" raw) "one permission mode per profile"

          testCase "YAML and filenames reject invalid input with no side effect"
          <| fun () ->
              withDirectorySync "bad-roles-" (fun root ->
                  for name in
                      [ "../editor"
                        "/tmp/editor"
                        "a.b"
                        "a b"
                        "all"
                        "Editor"
                        "editor\n"
                        "a\\b"
                        String('a', 65) ] do
                      Expect.isError (Profiles.get root name) "unsafe get"
                      Expect.isError (Profiles.save root (profile name "body")) "unsafe save"
                      Expect.isError (Profiles.delete root name) "unsafe delete"

                  for raw in
                      [ "no frontmatter"
                        "---\nname: other\n---\n"
                        "---\nname: editor\nname: editor\n---\n"
                        "---\nname: editor\npermission_mode: unknown\n---\n"
                        "---\nname: editor\ntools: read\n---\n"
                        "---\nname: editor\ntools: [read, read]\n---\n"
                        "---\nname: editor\nraw_prompt: yes\n---\n"
                        "---\nname: editor\nsystem_prompt: inline\n---\n"
                        "---\nname: editor\n---\n" + String('x', 65_537) ] do
                      Expect.isError (Profiles.parse "editor" raw) "refuses malformed frontmatter"

                  let folder = Directory.CreateDirectory(Path.Combine(root, "profiles")).FullName
                  let outside = Path.Combine(root, "elsewhere.md")
                  File.WriteAllText(outside, "---\nname: editor\n---\noutside")
                  let linked = Path.Combine(folder, "editor.md")
                  File.CreateSymbolicLink(linked, outside) |> ignore
                  Expect.isError (Profiles.get root "editor") "rejects symlink read"
                  Expect.isError (Profiles.save root (profile "editor" "replacement")) "rejects symlink write"
                  Expect.isError (Profiles.delete root "editor") "rejects deleting a symlink"
                  Expect.equal (Profiles.list root |> ok) [] "excludes links"
                  File.Delete linked
                  Directory.Delete folder
                  Directory.CreateSymbolicLink(folder, root) |> ignore
                  Expect.isError (Profiles.list root) "rejects linked profile directory")
          testCase "composes only offered tool contracts and supports a byte-exact bare prompt"
          <| fun () ->
              withDirectorySync "role-instructions-" (fun root ->
                  let work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName
                  File.WriteAllText(Path.Combine(root, "AGENTS.md"), "global guidance")
                  File.WriteAllText(Path.Combine(work, "AGENTS.md"), "workspace guidance")
                  let memory = AgentInstructions.memoryPath root work
                  Directory.CreateDirectory(Path.GetDirectoryName memory |> nonNull) |> ignore
                  File.WriteAllText(memory, "project memory")

                  let role =
                      Some
                          { name = Some "editor"
                            rawPrompt = false }

                  let text = "Speak candidly. \r\n"
                  let styled = AgentInstructions.build root work (set [ "read" ]) role (Some text)
                  Expect.stringStarts styled text "custom role replaces the persona"
                  Expect.stringContains styled "Use read to inspect" "read contract"
                  Expect.isFalse (styled.Contains "You are Galatea") "default persona is replaced"
                  Expect.isFalse (styled.Contains "Use shell") "shell contract excluded"
                  Expect.isFalse (styled.Contains "Use edit") "edit contract excluded"
                  Expect.isFalse (styled.Contains "Use write") "write contract excluded"
                  Expect.stringContains styled "project memory" "normal memory load"
                  Expect.stringContains styled "workspace guidance" "normal workspace load"

                  let raw =
                      AgentInstructions.build
                          root
                          work
                          (set [ "read"; "shell" ])
                          (Some { name = None; rawPrompt = true })
                          (Some text)

                  Expect.equal raw text "bare prompt skips all other text"
                  let ordinary = AgentInstructions.build root work Set.empty None (Some text)
                  Expect.stringStarts ordinary "You are Galatea" "legacy default persona"
                  Expect.stringContains ordinary ("Session instructions:\n" + text) "legacy additive instructions"

                  let unnamed = Some { name = None; rawPrompt = false }

                  Expect.equal
                      (AgentInstructions.build root work Set.empty unnamed (Some text))
                      ordinary
                      "a stored unnamed non-raw binding keeps the default persona") ]

let private wireTests =
    testList
        "collaboration wire/unit"
        [ testCase "profile and channel operations round-trip and reject extra fields"
          <| fun () ->
              let requests =
                  [ Request.Profile("p1", ProfileRequest.List)
                    Request.Profile("p2", ProfileRequest.Get "ed")
                    Request.Profile("p3", ProfileRequest.Save(profile "ed" "hello"))
                    Request.Profile("p4", ProfileRequest.Delete "ed")
                    Request.Channel("l", ChannelRequest.List(Some "reference", 5))
                    Request.Channel(
                        "c",
                        ChannelRequest.Create(
                            ChannelKind.Group,
                            "team",
                            4,
                            [ ChannelMemberSpec.Human "user"
                              ChannelMemberSpec.Profile("ed", "/work", None, None, Some "m", Some "high") ],
                            None
                        )
                    )
                    Request.Channel("g", ChannelRequest.Get "one")
                    Request.Channel("u", ChannelRequest.Update("one", None, Some 2, Some true, None))
                    Request.Channel("d", ChannelRequest.Delete "one")
                    Request.Channel("a", ChannelRequest.AddMember("one", ChannelMemberSpec.Session("root", Some "ed")))
                    Request.Channel("r", ChannelRequest.RemoveMember("one", "ed"))
                    Request.Channel("m", ChannelRequest.SetMuted("one", "ed", true))
                    Request.Channel("p", ChannelRequest.Post("one", None, "test"))
                    Request.Channel("t", ChannelRequest.Trigger("one", "ed"))
                    Request.Channel("h", ChannelRequest.History("one", 42L, 5))
                    Request.Channel("s", ChannelRequest.Subscribe(Some "one"))
                    Request.Channel("z", ChannelRequest.Subscribe None)
                    mkRequest
                        (MessageTarget.Selector(
                            "role",
                            { SessionSetup.empty with
                                profile = Some "ed"
                                raw_prompt = Some false
                                tools = Some []
                                permission_mode = Some SessionPermissionMode.Bypass }
                        ))
                        "hello" ]

              let unsubscribe =
                  ClientProtocol.encode (Request.Channel("z", ChannelRequest.Subscribe None))

              Expect.isFalse
                  ((JsonNode.Parse unsubscribe |> nonNull).AsObject().ContainsKey "channel_id")
                  "unsubscribe omits its target"

              let decode = Protocol.decode ClientLimits.maxObjectUtf8Bytes

              for request in requests do
                  let json = ClientProtocol.encode request
                  Expect.equal (decode json) (Ok request) "request round-trip"
                  let changed = (JsonNode.Parse json |> nonNull).AsObject()
                  changed["unknown"] <- JsonValue.Create true
                  Expect.isError (decode (changed.ToJsonString())) "reject extra members"

              for invalid in
                  [ """{"kind":"channel","id":"a","operation":"add_member","channel_id":"one","member_spec":{"kind":"human","handle":"user","session_id":"root"}}"""
                    """{"kind":"channel","id":"a","operation":"list","ttl_budget":2}"""
                    """{"kind":"channel","id":"a","operation":"subscribe","channel_id":17}"""
                    """{"kind":"channel","id":"a","operation":"create","channel_kind":"group","title":"team","ttl_budget":0}"""
                    """{"kind":"message","id":"a","session_id":"root","text":"hi","raw_prompt":true}"""
                    """{"kind":"profile","id":"a","operation":"get","name":"../role"}""" ] do
                  Expect.isError (decode invalid) "reject invalid shapes or options"

              let invalidRequest json =
                  match decode json with
                  | Error problem ->
                      Expect.equal problem.code ProblemCode.InvalidRequest "validation belongs to the decoder"
                  | Ok request -> failtestf "Accepted invalid request: %A" request

              let valid = profile "editor" "prompt"

              for invalid in
                  [ { valid with name = "Editor" }
                    { valid with name = "all" }
                    { valid with display_name = Some " " }
                    { valid with provider = Some "" }
                    { valid with
                        model = Some(String('m', 257)) }
                    { valid with
                        reasoning_effort = Some "\t" }
                    { valid with
                        tools = Some [ "read"; "read" ] }
                    { valid with tools = Some [ "" ] }
                    { valid with
                        system_prompt = String('é', 32769) } ] do
                  Request.Profile("invalid", ProfileRequest.Save invalid)
                  |> ClientProtocol.encode
                  |> invalidRequest

              invalidRequest
                  """{"kind":"profile","id":"invalid","operation":"save","profile":{"name":"editor","system_prompt":"\uD800"}}"""

              let memberProfile name workdir handle provider model effort =
                  ChannelMemberSpec.Profile(name, workdir, handle, provider, model, effort)

              for member_ in
                  [ ChannelMemberSpec.Human "ALL"
                    ChannelMemberSpec.Session(" ", None)
                    ChannelMemberSpec.Session("session", Some "bad handle")
                    memberProfile "Editor" "/work" None None None None
                    memberProfile "editor" " " None None None None
                    memberProfile "editor" "/work" (Some "all") None None None
                    memberProfile "editor" "/work" None (Some " ") None None
                    memberProfile "editor" "/work" None None (Some "") None
                    memberProfile "editor" "/work" None None None (Some(String('e', 257))) ] do
                  for request in
                      [ ChannelRequest.Create(ChannelKind.Group, "Room", 1, [ member_ ], None)
                        ChannelRequest.AddMember("room", member_) ] do
                      Request.Channel("invalid", request) |> ClientProtocol.encode |> invalidRequest

              let baseRow = QueryResponseFixtures.snapshot "root"

              let row =
                  { baseRow with
                      profile = Some "ed"
                      workspace_write = Some true }

              let message: ChannelMessage =
                  { channel_id = "one"
                    seq = 42L
                    id = "post"
                    sender_kind = ChannelActorKind.Session
                    sender_id = "root"
                    session_id = Some "root"
                    handle = "ed"
                    content = "Answer"
                    mentions = []
                    created_at = 7L }

              let notifications =
                  [ Notification.Session row
                    Notification.Profile("p3", ProfileReply.Saved(profile "ed" "hello"))
                    Notification.Channel(
                        "h",
                        ChannelReply.History
                            { channel_id = "one"
                              messages = [ message ]
                              next_after = None }
                    )
                    Notification.Channel("z", ChannelReply.Subscribed None)
                    Notification.ChannelMessage("one", Some "root", "ed", message)
                    Notification.ChannelDelta("one", "root", "ed", "Answer")
                    Notification.ChannelDeleted "one" ]

              for notification in notifications do
                  let json = Protocol.encode notification

                  Expect.equal
                      (ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes json)
                      (Ok notification)
                      "notification round-trip"

              Expect.isFalse
                  (Response.matches
                      (Request.Channel("x", ChannelRequest.Delete "one"))
                      (Notification.Channel("x", ChannelReply.Deleted "two")))
                  "response must match the channel"

              Expect.isError
                  (ClientProtocol.decode
                      ClientLimits.maxObjectUtf8Bytes
                      """{"kind":"channel_delta","channel_id":"one","session_id":"root","handle":"ed","text":"x","reasoning":true}""")
                  "channel deltas have no reasoning field"

          testCase "coordinator create defaults and update tri-state use the strict wire"
          <| fun () ->
              let decode = Protocol.decode ClientLimits.maxObjectUtf8Bytes

              let create fields =
                  """{"kind":"channel","id":"create","operation":"create","channel_kind":"group","title":"Board" """
                  + fields
                  + "}"

              for fields, budget, coordinator in
                  [ "", 6, None
                    ""","coordinator":"Lead" """, 24, Some "Lead"
                    ""","ttl_budget":128,"coordinator":"Lead" """, 128, Some "Lead" ] do
                  Expect.equal
                      (decode (create fields))
                      (Ok(
                          Request.Channel(
                              "create",
                              ChannelRequest.Create(ChannelKind.Group, "Board", budget, [], coordinator)
                          )
                      ))
                      "create defaults follow the mode"

              let baseUpdate =
                  """{"kind":"channel","id":"update","operation":"update","channel_id":"board" """

              for fields, title, coordinator in
                  [ ""","title":"Edited" """, Some "Edited", None
                    ""","coordinator":null""", None, Some None
                    ""","coordinator":"Lead" """, None, Some(Some "Lead") ] do
                  let expected =
                      Request.Channel("update", ChannelRequest.Update("board", title, None, None, coordinator))

                  Expect.equal (decode (baseUpdate + fields + "}")) (Ok expected) "tri-state decode"
                  let encoded = ClientProtocol.encode expected
                  Expect.equal (decode encoded) (Ok expected) "tri-state round-trip"
                  let node = (JsonNode.Parse encoded |> nonNull).AsObject()
                  Expect.equal (node.ContainsKey("coordinator")) coordinator.IsSome "the untouched field is omitted"

                  if coordinator = Some None then
                      Expect.isNull node["coordinator"] "clearing uses literal JSON null"

              for invalid in
                  [ create ""","coordinator":null"""
                    create ""","coordinator":"@Lead" """
                    create ""","coordinator":"all" """
                    create ""","ttl_budget":129"""
                    (create ""","coordinator":"Lead" """).Replace("\"group\"", "\"dm\"")
                    baseUpdate + ""","coordinator":true}"""
                    baseUpdate + ""","coordinator":"bad handle"}"""
                    baseUpdate + "}" ] do
                  Expect.isError (decode invalid) "invalid coordinator, budget, or empty update"

              let snapshot: ChannelSnapshot =
                  { channel_id = "board"
                    title = "Board"
                    kind = ChannelKind.Group
                    ttl_budget = 24
                    coordinator = None
                    archived = false
                    created_at = 0L
                    updated_at = 0L
                    latest_seq = 0L
                    members = [] }

              for coordinator in [ None; Some "Lead" ] do
                  let notification =
                      Notification.ChannelUpdated
                          { snapshot with
                              coordinator = coordinator }

                  let json = Protocol.encode notification

                  Expect.equal
                      (ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes json)
                      (Ok notification)
                      "snapshot round-trip"

                  Expect.equal (json.Contains("\"coordinator\"")) coordinator.IsSome "peer snapshots omit the field" ]

let private targetTests =
    testList
        "mention routing/unit"
        [ testCase "agent all permits only named group members and human all respects mute"
          <| fun () ->
              let member_ handle =
                  ChannelRouting.memberOf ChannelActorKind.Session (handle + "-id") handle

              let row: ChannelSnapshot =
                  { channel_id = "one"
                    kind = ChannelKind.Group
                    title = "Group"
                    ttl_budget = 6
                    coordinator = None
                    archived = false
                    created_at = 0L
                    updated_at = 0L
                    latest_seq = 0L
                    members = [ member_ "alpha"; member_ "beta"; { member_ "gamma" with muted = true } ] }

              let targetsFor snapshot kind sender handle text =
                  let message: ChannelMessage =
                      { channel_id = row.channel_id
                        seq = 1L
                        id = "message"
                        sender_kind = kind
                        sender_id = sender
                        session_id = None
                        handle = handle
                        content = text
                        mentions = ChannelRouting.mentions text
                        created_at = 0L }

                  ChannelRouting.targets snapshot message |> List.map _.handle

              let targets kind sender text =
                  targetsFor row kind sender "sender" text

              Expect.equal (targets ChannelActorKind.Session "alpha-id" "@all") [] "agents cannot broadcast"

              Expect.equal
                  (targets ChannelActorKind.Session "alpha-id" "@all @BETA @gamma @alpha")
                  [ "beta" ]
                  "explicit target matches regardless of case, excluding self and muted members"

              Expect.equal (targets ChannelActorKind.Human "user" "@all") [ "alpha"; "beta" ] "human all respects mute"
              Expect.equal (ChannelRouting.mentions "me@beta.test @@beta (@BETA) @beta") [ "beta" ] "mention boundaries"

              let coordinated = targetsFor { row with coordinator = Some "alpha" }
              let user = coordinated ChannelActorKind.Human "user" "user"
              let coord = coordinated ChannelActorKind.Session "alpha-id" "ALPHA"
              let worker = coordinated ChannelActorKind.Session "beta-id" "beta"

              Expect.equal (user "plain") [ "alpha" ] "human defaults to coordinator"
              Expect.equal (user "@gamma @unknown") [ "alpha" ] "muted or unknown mentions do not override"
              Expect.equal (user "@BETA") [ "beta" ] "explicit worker overrides the coordinator"
              Expect.equal (user "@all") [ "alpha"; "beta" ] "human all includes the coordinator and workers"
              Expect.equal (coord "@BETA @alpha") [ "beta" ] "coordinator can mention a worker and excludes self"
              Expect.equal (coord "@all") [ "beta" ] "coordinator can fan out with all"
              Expect.isEmpty (coord "plain") "plain coordinator posts wake nobody"
              Expect.equal (worker "plain") [ "alpha" ] "worker replies return implicitly"
              Expect.equal (worker "@all @gamma @beta") [ "alpha" ] "prose mentions cannot change worker routing" ]

let private turnStateTests =
    testList
        "channel turn lifecycle/unit"
        [ testCase "public replies require attachment and explicit posts survive notices"
          <| fun () ->
              let pending = ChannelTurnState.Pending ReplyAudience.Channel

              Expect.equal
                  (ChannelTurnState.assistant (Some("assistant", "private")) pending)
                  pending
                  "unattached text stays private"

              let active = ChannelTurnState.attach pending
              let final = ChannelTurnState.assistant (Some("assistant", "reply")) active
              Expect.equal (ChannelTurnState.reply final) (Some("assistant", "reply")) "attached reply can be published"
              let posted = final |> ChannelTurnState.posted |> ChannelTurnState.assistant None
              Expect.isFalse (ChannelTurnState.streams posted) "explicit posts suppress further public deltas"
              Expect.isFalse (ChannelTurnState.needsReply posted) "a notice cannot undo an explicit post"

              let revoked =
                  final
                  |> ChannelTurnState.revoke
                  |> ChannelTurnState.assistant (Some("assistant", "late"))

              Expect.isTrue (ChannelTurnState.attached revoked) "revoked turns retain relay attachment"
              Expect.isFalse (ChannelTurnState.needsReply revoked) "revoked turns publish no reply or fallback"
              Expect.isFalse (ChannelTurnState.streams revoked) "revoked turns cannot stream"
          testCase "revocation before input and coordinator attachment never enable public output"
          <| fun () ->
              let revoked =
                  ChannelTurnState.Pending ReplyAudience.Channel
                  |> ChannelTurnState.revoke
                  |> ChannelTurnState.attach

              let coordinator =
                  ChannelTurnState.Pending ReplyAudience.Coordinator |> ChannelTurnState.attach

              for state in [ revoked; coordinator ] do
                  Expect.isTrue (ChannelTurnState.attached state) "receipt is attached"
                  Expect.isFalse (ChannelTurnState.streams state) "public deltas remain disabled"
                  Expect.isFalse (ChannelTurnState.needsReply state) "public fallback remains disabled" ]

type private RoutingFixture(directory, sessions: string list, ?admit: unit -> SessionRunState) =
    let gate = obj ()
    let store = ChannelStore.Open directory

    let idle =
        { state = SessionRunState.Idle
          stepping = false
          isolatedInput = None
          question = None }

    let states = System.Collections.Generic.Dictionary<string, MemberStatus>()
    let starts = ConcurrentQueue<string * string * string>()
    let notices = ConcurrentQueue<Notification>()
    let mutable attempts = 0
    let mutable rejectNext = false

    do
        for session in sessions do
            states.Add(session, idle)

    let driver =
        { send =
            fun session input ->
                lock gate (fun () ->
                    attempts <- attempts + 1

                    if rejectNext then
                        rejectNext <- false

                        states[session] <-
                            { idle with
                                state = SessionRunState.Running
                                stepping = true }

                        Error IsolatedSendError.Busy
                    else
                        let receipt = Guid.NewGuid().ToString("N")

                        let state =
                            admit
                            |> Option.map (fun start -> start ())
                            |> Option.defaultValue SessionRunState.Running

                        states[session] <-
                            { idle with
                                state = state
                                stepping = state = SessionRunState.Running
                                isolatedInput = Some receipt }

                        starts.Enqueue(session, receipt, input)
                        Ok receipt)
          status =
            fun session ->
                lock gate (fun () ->
                    match states.TryGetValue session with
                    | true, status -> Some status
                    | _ -> None)
          isolatedInput =
            fun session ->
                lock gate (fun () ->
                    match states.TryGetValue session with
                    | true, status -> status.isolatedInput
                    | _ -> None) }

    let router =
        new ChannelRouter(
            store,
            driver,
            notices.Enqueue,
            (fun session -> lock gate (fun () -> if states.ContainsKey session then Some session else None)),
            (fun _ -> []),
            raise
        )

    member _.Store = store
    member _.Router = router
    member _.Starts = List.ofSeq starts
    member _.Notices = List.ofSeq notices
    member _.Attempts = lock gate (fun () -> attempts)

    member _.RejectNext() =
        lock gate (fun () -> rejectNext <- true)

    member _.SetIdle session =
        lock gate (fun () -> states[session] <- idle)

    member _.Event session event = router.OnEvent(session, event)

    member this.Attach session =
        let _, receipt, _ = this.Starts |> List.findBack (fun (id, _, _) -> id = session)
        this.Event session (ChannelMemberEvent.Input receipt)

    member this.Release(session, ?state) =
        lock gate (fun () ->
            states[session] <-
                { idle with
                    state = defaultArg state SessionRunState.Idle })

        this.Event session ChannelMemberEvent.StateChanged

    member _.TryRequest(request, ?id) =
        router.Request(
            defaultArg id (Guid.NewGuid().ToString("N")),
            request,
            (function
            | ChannelMemberSpec.Human handle ->
                Ok(ExistingMember(ChannelRouting.memberOf ChannelActorKind.Human handle handle))
            | ChannelMemberSpec.Session(id, handle) ->
                Ok(ExistingMember(ChannelRouting.memberOf ChannelActorKind.Session id (defaultArg handle id)))
            | ChannelMemberSpec.Profile _ -> failtest "unexpected profile in routing fixture")
        )

    member this.Request request = this.TryRequest request |> ok

    member _.Timeline channel = store.Read(channel, None, [], 16)

    interface IDisposable with
        member _.Dispose() =
            (router :> IDisposable).Dispose()
            (store :> IDisposable).Dispose()

let private drainTests =
    testList
        "channel drain/unit"
        [ testCaseTask "idle shutdown waits for a channel dispatch to hand a Waiting turn to Host" (fun () ->
              withDirectory "channel-handoff-" (fun root ->
                  task {
                      use release = new ManualResetEventSlim()

                      let entered =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let checking =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let waiting =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let sampled =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let handoff () =
                          entered.SetResult()

                          if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                              failtest "channel handoff was not released"

                          waiting.SetResult()
                          SessionRunState.Waiting

                      use f = new RoutingFixture(root, [ "agent" ], handoff)

                      let channel =
                          f.Store.Create(
                              ChannelKind.Group,
                              "Room",
                              6,
                              [ ChannelRouting.memberOf ChannelActorKind.Human "user" "user"
                                ChannelRouting.memberOf ChannelActorKind.Session "agent" "agent" ],
                              None
                          )

                      let admissions = SocketInput.Admissions()
                      Expect.isTrue (admissions.TryAdmit()) "the first client connects"
                      admissions.Release()
                      let _, _, generation = admissions.Snapshot()

                      f.Request(ChannelRequest.Trigger(channel.channel_id, "agent")) |> ignore

                      let tryStop =
                          task {
                              do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)

                              return!
                                  Task.Run(fun () ->
                                      checking.SetResult()

                                      f.Router.TrySealIfDrained(
                                          (fun () ->
                                              let busy = waiting.Task.IsCompleted
                                              sampled.SetResult()
                                              busy),
                                          fun () -> admissions.TrySeal generation
                                      ))
                          }

                      try
                          do! checking.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                          let! first = Task.WhenAny(sampled.Task, Task.Delay 100)
                          Expect.notEqual first sampled.Task "the drain check cannot sample Host mid-dispatch"
                      finally
                          release.Set()

                      let! stopped = tryStop.WaitAsync(TimeSpan.FromSeconds 3.)
                      Expect.isFalse stopped "Host owns the turn waiting for input"
                      Expect.isFalse f.Router.HasReadyWork "Waiting is owned by Host after handoff"
                      Expect.isTrue (admissions.TryAdmit()) "a client can reconnect to answer the turn"
                  })) ]

let private routerTests =
    let session id =
        ChannelRouting.memberOf ChannelActorKind.Session id id

    let human handle =
        ChannelRouting.memberOf ChannelActorKind.Human handle handle

    let create (f: RoutingFixture) kind title ttl members =
        (f.Store.Create(kind, title, ttl, members, None)).channel_id

    let post (f: RoutingFixture) ch text =
        f.Request(ChannelRequest.Post(ch, None, text)) |> ignore

    let trigger (f: RoutingFixture) ch handle =
        f.Request(ChannelRequest.Trigger(ch, handle)) |> ignore

    let waitForStarts (f: RoutingFixture) count =
        eventually 4. "channel turn admission" (fun () -> f.Starts.Length = count)

    testList
        "channel worker/integration"
        [ testCaseTask "post retry keeps one receipt, broadcast and wake across archive and restart"
          <| fun () ->
              withDirectory "channel-post-retry-" (fun root ->
                  task {
                      let content = "@agent first and only"
                      let id = "post-request"

                      let! channel, original =
                          task {
                              use f = new RoutingFixture(root, [ "agent" ])
                              let channel = create f ChannelKind.Group "Room" 6 [ human "user"; session "agent" ]

                              let send handle text =
                                  f.TryRequest(ChannelRequest.Post(channel, handle, text), id = id)

                              let original = send (Some "user") content |> ok
                              let repeated = send (Some "USER") content |> ok
                              Expect.equal repeated original "case-insensitive handle redelivery"
                              do! waitForStarts f 1
                              f.Attach "agent"
                              f.Event "agent" (ChannelMemberEvent.Assistant("assistant", Some "answer"))
                              f.Release "agent"
                              f.Request(ChannelRequest.SetMuted(channel, "agent", true)) |> ignore
                              f.Request(ChannelRequest.Update(channel, None, None, Some true, None)) |> ignore
                              f.Request(ChannelRequest.RemoveMember(channel, "user")) |> ignore

                              Expect.equal
                                  (send (Some "user") content |> ok)
                                  original
                                  "archived room returns the receipt"

                              Expect.isError (send (Some "user") "changed") "changed content conflicts"
                              Expect.isError (send (Some "someone") content) "changed handle conflicts"
                              Expect.isError (send None content) "an omitted handle has a distinct digest"

                              let posts =
                                  f.Notices
                                  |> List.choose (function
                                      | Notification.ChannelMessage(_, _, _, message) when
                                          message.sender_kind = ChannelActorKind.Human
                                          ->
                                          Some message
                                      | _ -> None)

                              Expect.hasLength posts 1 "only the insertion broadcasts"
                              Expect.equal f.Attempts 1 "only the insertion starts a relay and wakes its target"
                              return channel, original
                          }

                      use reopened = new RoutingFixture(root, [ "agent" ])

                      let repeated =
                          reopened.TryRequest(ChannelRequest.Post(channel, Some "user", content), id = id)

                      Expect.equal (repeated |> ok) original "the receipt survives reconnect and store reopen"
                      Expect.isEmpty reopened.Notices "redelivery produces no notification"
                      Expect.equal reopened.Attempts 0 "redelivery creates no wake"
                      Expect.hasLength (reopened.Timeline channel) 2 "one human row and one reply"
                  })

          testCaseTask "attachment advances only the dispatch watermark and only for the active membership"
          <| fun () ->
              withDirectory "channel-seen-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "agent" ])
                      let channel = create f ChannelKind.Group "Room" 6 [ human "user"; session "agent" ]
                      let snapshot () = f.Store.Get(channel).Value

                      let seen () =
                          (ChannelRouting.findSession "agent" (snapshot ())).Value.last_seen_seq

                      post f channel "@agent first unread"
                      do! waitForStarts f 1
                      Expect.equal (seen ()) 0L "dispatch alone does not mark a message read"
                      f.Release "agent"
                      Expect.equal (seen ()) 0L "discarded input does not mark a message read"

                      trigger f channel "agent"
                      do! waitForStarts f 2
                      let _, _, input = List.last f.Starts
                      Expect.stringContains input "first unread" "retry sees the discarded input's messages"
                      let through = (snapshot ()).latest_seq
                      post f channel "newer unread"
                      Expect.isGreaterThan (snapshot ()).latest_seq through "newer message followed dispatch"
                      f.Attach "agent"
                      f.Attach "agent"
                      Expect.equal (seen ()) through "attachment consumes only the captured watermark"
                      f.Release "agent"

                      trigger f channel "agent"
                      do! waitForStarts f 3
                      f.Request(ChannelRequest.RemoveMember(channel, "agent")) |> ignore

                      f.Request(ChannelRequest.AddMember(channel, ChannelMemberSpec.Session("agent", None)))
                      |> ignore

                      f.Attach "agent"
                      Expect.equal (seen ()) 0L "revoked turn cannot mark the replacement membership"
                  })

          testCaseTask "a discarded pending turn still delivers its unread posts after router restart"
          <| fun () ->
              withDirectory "channel-seen-restart-" (fun root ->
                  task {
                      let! channel =
                          task {
                              use f = new RoutingFixture(root, [ "agent" ])
                              let channel = create f ChannelKind.Group "Room" 6 [ human "user"; session "agent" ]
                              post f channel "@agent survives restart"
                              do! waitForStarts f 1
                              return channel
                          }

                      use reopened = new RoutingFixture(root, [ "agent" ])
                      trigger reopened channel "agent"
                      do! waitForStarts reopened 1
                      let _, _, input = List.exactlyOne reopened.Starts
                      Expect.stringContains input "survives restart" "the original post is still unread"
                  })

          testCaseTask "auto-published replies reserve space for their locator and ignore clipped mentions"
          <| fun () ->
              withDirectory "channel-truncation-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "agent"; "long" ])

                      let channel =
                          create f ChannelKind.Group "Room" 6 [ session "agent"; session "long" ]

                      let limit = int ChannelLimits.maximumContentBytes

                      let bytes (text: string) =
                          System.Text.Encoding.UTF8.GetByteCount text

                      let exact = String.replicate (limit / 4) "😀"

                      let suffix =
                          "\n\n[Truncated at 16 KiB; full reply in Session agent, message full-id.]"

                      let prefix = "😀" + String('x', limit - bytes suffix - 10) + " @long"
                      let oversized = prefix + "handle " + String('z', limit)

                      for i, text, expected in [ 1, exact, exact; 2, oversized, prefix + suffix ] do
                          trigger f channel "agent"
                          do! waitForStarts f i
                          f.Attach "agent"
                          f.Event "agent" (ChannelMemberEvent.Assistant("full-id", Some text))
                          f.Release "agent"
                          let message = f.Timeline channel |> List.last
                          Expect.equal message.content expected "complete text or a UTF-8-safe prefix plus locator"
                          Expect.equal (bytes message.content) limit "fits the exact byte cap"
                          Expect.isEmpty message.mentions "clipped mentions never route to a shorter handle"

                      Expect.equal f.Attempts 2 "only explicit triggers started turns"
                  })

          testCaseTask "member creation releases routing ownership and revalidates before commit"
          <| fun () ->
              withDirectory "channel-member-race-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "agent" ])
                      let ch = create f ChannelKind.Group "Room" 6 [ human "user" ]

                      let entered =
                          TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                      use release = new ManualResetEventSlim()
                      let mutable published = 0
                      let mutable rolledBack = 0
                      let spec = ChannelMemberSpec.Profile("editor", root, Some "agent", None, None, None)

                      let prepare _ =
                          Ok(
                              NewSession(
                                  session "agent",
                                  fun () ->
                                      entered.SetResult()

                                      if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                          failtest "member creation was not released"

                                      Ok
                                          { publish = fun () -> Interlocked.Increment(&published) |> ignore
                                            rollback = fun () -> Interlocked.Increment(&rolledBack) |> ignore }
                              )
                          )

                      let creating =
                          Task.Run(fun () -> f.Router.Request("test", ChannelRequest.AddMember(ch, spec), prepare))

                      try
                          do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)

                          let competing =
                              Task.Run(fun () ->
                                  f.TryRequest(ChannelRequest.AddMember(ch, ChannelMemberSpec.Human "agent")))

                          let! added = competing.WaitAsync(TimeSpan.FromSeconds 3.)
                          Expect.isOk added "another member request progresses while a creation callback is blocked"
                      finally
                          release.Set()

                      let! result = creating.WaitAsync(TimeSpan.FromSeconds 3.)
                      Expect.isError result "the new duplicate handle is rejected at commit"
                      Expect.equal published 0 "the rejected Session is never published"
                      Expect.equal rolledBack 1 "the created Session is rolled back once"
                      Expect.equal (f.Store.Get ch).Value.members.Length 2 "the concurrent membership survives"
                  })
          testCaseTask "routing shutdown drains member creation and rollback before releasing resources"
          <| fun () ->
              withDirectory "channel-member-stop-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "agent" ])
                      let ch = create f ChannelKind.Group "Room" 6 [ human "user" ]

                      let entered =
                          TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                      use release = new ManualResetEventSlim()
                      let mutable published = 0
                      let mutable rolledBack = 0
                      let spec = ChannelMemberSpec.Profile("editor", root, Some "agent", None, None, None)

                      let prepare _ =
                          Ok(
                              NewSession(
                                  session "agent",
                                  fun () ->
                                      entered.SetResult()

                                      if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                          failtest "member creation was not released"

                                      Ok
                                          { publish = fun () -> Interlocked.Increment(&published) |> ignore
                                            rollback = fun () -> Interlocked.Increment(&rolledBack) |> ignore }
                              )
                          )

                      let creating =
                          Task.Run(fun () -> f.Router.Request("test", ChannelRequest.AddMember(ch, spec), prepare))

                      let mutable drain = Task.CompletedTask

                      try
                          do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                          drain <- f.Router.Stop()
                          Expect.isFalse drain.IsCompleted "shutdown retains the member request's resources"
                      finally
                          release.Set()

                      let! result = creating.WaitAsync(TimeSpan.FromSeconds 3.)
                      do! drain.WaitAsync(TimeSpan.FromSeconds 3.)
                      Expect.isError result "stopping refuses the pending membership commit"
                      Expect.equal published 0 "stopping publishes no new Session"
                      Expect.equal rolledBack 1 "rollback finishes before the shutdown drain"
                      Expect.equal (f.Store.Get ch).Value.members.Length 1 "the channel keeps its original membership"
                  })
          testCaseTask "busy admission retries the queue head and later skips covered mentions"
          <| fun () ->
              withDirectory "channel-retry-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "agent" ])
                      let ch = create f ChannelKind.Group "Room" 1 [ human "user"; session "agent" ]
                      f.RejectNext()
                      post f ch "@agent one"
                      do! eventually 4. "admission raced with private activity" (fun () -> f.Attempts = 1)
                      post f ch "@agent two"
                      post f ch "@AGENT three"
                      trigger f ch "agent"
                      f.Release "agent"
                      do! waitForStarts f 1
                      let _, _, input = List.exactlyOne f.Starts
                      Expect.stringContains input "follows channel message 1." "the original wake survived"
                      Expect.stringContains input "@agent two" "later message included"
                      Expect.stringContains input "@AGENT three" "case-insensitive mention included"
                      Expect.hasLength (f.Timeline ch) 3 "temporary busy status did not post a notice"

                      f.Attach "agent"
                      f.Release "agent"
                      do! waitForStarts f 2
                      let _, _, forced = List.last f.Starts
                      Expect.stringContains forced "The human requested a response" "manual trigger still runs"
                      Expect.isFalse (forced.Contains "@agent two") "read messages are absent on force talk"
                      Expect.equal f.Attempts 3 "covered mentions did not start empty channel turns"
                      f.Release "agent"
                  })
          testCase "handle lookup excludes the sender before applying the ambiguity limit"
          <| fun () ->
              withDirectorySync "channel-ambiguity-" (fun root ->
                  use f = new RoutingFixture(root, [ "caller"; "second"; "third" ])

                  for id in [ "caller"; "second"; "third" ] do
                      f.Store.Create(
                          ChannelKind.Group,
                          id,
                          1,
                          [ ChannelRouting.memberOf ChannelActorKind.Session id "same" ],
                          None
                      )
                      |> ignore

                  Expect.equal
                      (f.Store.FindHandle("SAME", "caller") |> Set.ofList)
                      (set [ "second"; "third" ])
                      "two other matches remain"

                  Expect.equal
                      (f.Router.Send("caller", "@SAME", "ambiguous"))
                      (Error "That handle is ambiguous. Specify a channel ID.")
                      "no DM is created")
          testCaseTask "each room reports exhaustion only when an automatic wake is refused"
          <| fun () ->
              withDirectory "channel-ttl-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "alpha"; "beta" ])
                      let members = [ human "user"; session "alpha"; session "beta" ]
                      let first = create f ChannelKind.Group "First" 1 members
                      let second = create f ChannelKind.Group "Second" 1 members
                      post f first "@alpha start"
                      do! waitForStarts f 1
                      f.Attach "alpha"

                      f.Router.Send("alpha", "#" + first, "@beta last allowed") |> ok |> ignore
                      do! waitForStarts f 2
                      Expect.hasLength (f.Timeline first) 2 "last permitted wake has no exhaustion notice"

                      for ch in [ first; second; first; second ] do
                          f.Router.Send("alpha", "#" + ch, "@beta denied") |> ok |> ignore

                      for ch in [ first; second ] do
                          let system =
                              f.Timeline ch
                              |> List.filter (fun message -> message.sender_kind = ChannelActorKind.System)

                          Expect.hasLength system 1 "one exhaustion notice per channel"
                          Expect.stringContains (List.exactlyOne system).content "TTL limit" "reports denied wake"
                  })
          testCaseTask "a released receipt cannot attach private deltas, replies, notices, or explicit posts"
          <| fun () ->
              withDirectory "channel-turn-receipt-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "agent" ])
                      let ch = create f ChannelKind.Group "Room" 1 [ human "user"; session "agent" ]

                      let lateEvents =
                          [ "delta", fun () -> f.Event "agent" (ChannelMemberEvent.Delta "private delta")
                            "assistant",
                            fun () -> f.Event "agent" (ChannelMemberEvent.Assistant("assistant", Some "private reply"))
                            "notice", fun () -> f.Event "agent" ChannelMemberEvent.Notice
                            "tool",
                            fun () -> f.Router.Send("agent", "#" + ch, "explicit private-turn post") |> ok |> ignore ]

                      for index, (label, lateEvent) in List.indexed lateEvents do
                          trigger f ch "agent"
                          do! waitForStarts f (index + 1)
                          f.Attach "agent"
                          f.Event "agent" (ChannelMemberEvent.Assistant("assistant", Some("public " + label)))
                          f.SetIdle "agent"
                          lateEvent ()
                          f.Release "agent"

                      Expect.equal
                          (f.Timeline ch |> List.map _.content)
                          [ "public delta"
                            "public assistant"
                            "public notice"
                            "public tool"
                            "explicit private-turn post" ]
                          "only the matching receipt contributes a final answer"

                      Expect.isFalse
                          (f.Notices
                           |> List.exists (function
                               | Notification.ChannelDelta _ -> true
                               | _ -> false))
                          "private delta was never published"
                  })
          testCaseTask "human edits preserve a same-ID Session turn and shrinking a DM revokes the other side"
          <| fun () ->
              withDirectory "channel-membership-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "agent" ])
                      let alias = { human "user" with actor_id = "agent" }
                      let group = create f ChannelKind.Group "Group" 1 [ alias; session "agent" ]
                      trigger f group "agent"
                      do! waitForStarts f 1
                      f.Attach "agent"
                      trigger f group "agent"
                      f.Request(ChannelRequest.SetMuted(group, "user", true)) |> ignore
                      f.Request(ChannelRequest.RemoveMember(group, "user")) |> ignore
                      f.Event "agent" (ChannelMemberEvent.Assistant("assistant", Some "group reply"))
                      f.Release "agent"
                      do! waitForStarts f 2
                      f.Attach "agent"
                      f.Release "agent"

                      Expect.equal
                          (f.Timeline group |> List.map _.content)
                          [ "group reply"; "@agent ended its turn without a reply." ]
                          "human actor is distinct"

                      let dm = create f ChannelKind.Dm "DM" 1 [ human "user"; session "agent" ]
                      post f dm "start DM"
                      do! waitForStarts f 3
                      f.Attach "agent"
                      trigger f dm "agent"
                      f.Request(ChannelRequest.RemoveMember(dm, "user")) |> ignore

                      f.Request(ChannelRequest.AddMember(dm, ChannelMemberSpec.Human "replacement"))
                      |> ignore

                      f.Event "agent" (ChannelMemberEvent.Delta "revoked")
                      f.Event "agent" (ChannelMemberEvent.Assistant("assistant", Some "revoked"))
                      f.Release "agent"

                      // A fresh wake in another room puts a deterministic boundary after the revoked queue item.
                      trigger f group "agent"
                      do! waitForStarts f 4
                      let _, _, input = List.last f.Starts
                      Expect.stringContains input "\"Group\"" "queued DM wake was revoked"

                      Expect.equal
                          (f.Timeline dm |> List.map _.content)
                          [ "start DM" ]
                          "in-flight DM reply was revoked"

                      Expect.isFalse
                          (f.Notices
                           |> List.exists (function
                               | Notification.ChannelDelta(ch, _, _, _) -> ch = dm
                               | _ -> false))
                          "revoked DM cannot stream"
                  })
          testCaseTask "membership preparation releases the publication gate and rechecks the channel"
          <| fun () ->
              withDirectory "channel-member-preparation-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [])
                      use preparing = new ManualResetEventSlim()
                      use resume = new ManualResetEventSlim()
                      let limit = TimeSpan.FromSeconds 3.

                      let cid = create f ChannelKind.Dm "Room" 1 [ human "first"; human "second" ]

                      f.Request(ChannelRequest.RemoveMember(cid, "second")) |> ignore

                      let member_ = ChannelRouting.memberOf ChannelActorKind.Human "late" "late"

                      let preparingAdd =
                          Task.Run(fun () ->
                              f.Router.Request(
                                  "test",
                                  ChannelRequest.AddMember(cid, ChannelMemberSpec.Human "late"),
                                  fun _ ->
                                      preparing.Set()

                                      if not (resume.Wait limit) then
                                          failtest "Test did not resume member preparation."

                                      Ok(ExistingMember member_)
                              ))

                      try
                          Expect.isTrue (preparing.Wait limit) "preparation entered"

                          let update =
                              Task.Run(fun () ->
                                  f.Request(ChannelRequest.AddMember(cid, ChannelMemberSpec.Human "replacement")))

                          let! added = update.WaitAsync limit

                          match added with
                          | ChannelReply.MemberAdded snapshot ->
                              Expect.hasLength snapshot.members 2 "competing add fills the DM"
                          | _ -> failtest "Expected the competing add to succeed."
                      finally
                          resume.Set()

                      let! refused = preparingAdd.WaitAsync limit

                      Expect.equal
                          refused
                          (Error "The channel is full.")
                          "prepared request rechecks capacity at commit"

                      Expect.equal
                          (f.Store.Get(cid).Value.members |> List.map _.handle |> Set.ofList)
                          (set [ "first"; "replacement" ])
                          "the late add never writes"
                  })

          testCaseTask "whitespace-only output is suppressed and shutdown rejects further work"
          <| fun () ->
              withDirectory "channel-shutdown-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "agent" ])
                      let ch = create f ChannelKind.Group "Room" 1 [ session "agent" ]
                      trigger f ch "agent"
                      do! waitForStarts f 1
                      f.Attach "agent"
                      let text = String(' ', int ChannelLimits.maximumContentBytes + 1)
                      f.Event "agent" (ChannelMemberEvent.Assistant("assistant", Some text))
                      f.Release "agent"
                      let messages = f.Timeline ch
                      let notice = List.exactlyOne messages

                      Expect.equal notice.sender_kind ChannelActorKind.System "the full reply is entirely whitespace"

                      do! f.Router.Stop()
                      Expect.isError (f.Router.Send("agent", "#" + ch, "late tool call")) "stopped router refuses send"

                      Expect.isError
                          (f.Router.Request(
                              "test",
                              ChannelRequest.Trigger(ch, "agent"),
                              (fun _ -> failtest "unexpected member")
                          ))
                          "stopped router refuses wakes"

                      Expect.equal (f.Timeline ch) messages "stopped router did not write"
                  }) ]

let private coordinatorTests =
    let specs =
        [ yield ChannelMemberSpec.Human "user"
          for handle in [ "coord"; "a"; "b"; "c" ] do
              yield ChannelMemberSpec.Session(handle, Some handle) ]

    let openBoard (f: RoutingFixture) ttl =
        match f.Request(ChannelRequest.Create(ChannelKind.Group, "Board", ttl, specs, Some "COORD")) with
        | ChannelReply.Created snapshot ->
            Expect.equal snapshot.coordinator (Some "coord") "coordinator is canonicalized"
            snapshot.channel_id
        | other -> failtestf "Expected a coordinated group: %A" other

    testList
        "coordinator routing/integration"
        [ testCase "coordinator assignment refuses invalid members and protects the active coordinator"
          <| fun () ->
              withDirectorySync "coordinator-membership-" (fun root ->
                  use f = new RoutingFixture(root, [ "coord"; "a"; "b"; "c" ])
                  let id = openBoard f 24

                  let update channel coord =
                      ChannelRequest.Update(channel, None, None, None, Some(Some coord))

                  for request in
                      [ ChannelRequest.RemoveMember(id, "COORD")
                        ChannelRequest.SetMuted(id, "COORD", true) ] do
                      Expect.equal
                          (f.TryRequest request)
                          (Error "Reassign or clear the channel coordinator first.")
                          "membership guard applies case-insensitively"

                  f.Request(ChannelRequest.SetMuted(id, "a", true)) |> ignore

                  for name in [ "user"; "a"; "absent" ] do
                      if name <> "a" then
                          Expect.isError
                              (f.TryRequest(ChannelRequest.Create(ChannelKind.Group, "Invalid", 24, specs, Some name)))
                              "creation requires a Session member"

                      Expect.isError (f.TryRequest(update id name)) "assignment requires an unmuted Session"

                  let dmSpecs =
                      [ ChannelMemberSpec.Human "user"; ChannelMemberSpec.Session("a", None) ]

                  Expect.equal
                      (f.TryRequest(ChannelRequest.Create(ChannelKind.Dm, "DM", 6, dmSpecs, Some "a")))
                      (Error "Only group channels can have a coordinator.")
                      "typed create also validates channel kind"

                  let dm =
                      match f.Request(ChannelRequest.Create(ChannelKind.Dm, "DM", 6, dmSpecs, None)) with
                      | ChannelReply.Created snapshot -> snapshot.channel_id
                      | other -> failtestf "Expected a DM: %A" other

                  Expect.equal
                      (f.TryRequest(update dm "a"))
                      (Error "Only group channels can have a coordinator.")
                      "typed update validates the stored channel kind"

                  f.Request(update id "B") |> ignore
                  Expect.equal (f.Store.Get(id).Value.coordinator) (Some "b") "the replacement is canonical"
                  f.Request(ChannelRequest.RemoveMember(id, "coord")) |> ignore
                  f.Request(ChannelRequest.Update(id, None, None, None, Some None)) |> ignore
                  f.Request(ChannelRequest.SetMuted(id, "b", true)) |> ignore
                  Expect.isNone (f.Store.Get(id).Value.coordinator) "the group returns to peer mode")

          testCaseTask "three workers coalesce at zero remaining TTL and deliver every reply to the coordinator"
          <| fun () ->
              withDirectory "coordinator-fanin-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "coord"; "a"; "b"; "c" ])
                      let id = openBoard f 4
                      f.Request(ChannelRequest.Post(id, None, "Please coordinate.")) |> ignore
                      do! eventually 4. "the default wake starts the coordinator" (fun () -> f.Starts.Length = 1)
                      let actor, _, briefing = List.exactlyOne f.Starts
                      Expect.equal actor "coord" "frontstage default"
                      Expect.stringContains briefing "Mode: coordinator (@coord)" "mode"
                      Expect.stringContains briefing "@a (session) [idle]" "member state"
                      Expect.stringContains briefing "Backstage update from #" "coordinator wake guidance"
                      Expect.stringContains briefing "channel_read" "history tool guidance"
                      f.Attach "coord"
                      f.Event "coord" (ChannelMemberEvent.Delta "private delta")
                      f.Event "coord" (ChannelMemberEvent.Assistant("assistant", Some "private answer"))
                      f.Router.Send("coord", "#" + id, "@all work") |> ok |> ignore
                      do! eventually 4. "all three workers have started" (fun () -> f.Starts.Length = 4)

                      for handle in [ "a"; "b"; "c" ] do
                          f.Attach handle
                          let _, _, work = f.Starts |> List.find (fun (id, _, _) -> id = handle)
                          Expect.stringContains work "under coordinator @coord" "worker wake guidance"

                          f.Event
                              handle
                              (ChannelMemberEvent.Assistant("assistant", Some("reply from " + handle + " @b")))

                          f.Release handle

                      Expect.hasLength f.Starts 4 "busy coordinator still has its original turn"
                      f.Release "coord"
                      do! eventually 4. "a single return wake dispatches" (fun () -> f.Starts.Length = 5)
                      let receiver, _, input = List.last f.Starts
                      Expect.equal receiver "coord" "all replies return only to the coordinator"

                      for handle in [ "a"; "b"; "c" ] do
                          Expect.stringContains input ("reply from " + handle) "the return wake covers the reply"

                      Expect.isFalse
                          (f.Timeline id |> List.exists (fun m -> m.sender_kind = ChannelActorKind.System))
                          "queued coalescing at zero TTL emits no limit notice"

                      f.Attach "coord"
                      f.Event "coord" (ChannelMemberEvent.Delta "private synthesis")
                      f.Event "coord" (ChannelMemberEvent.Assistant("assistant", Some "private synthesis"))
                      f.Release "coord"

                      Expect.equal
                          (f.Timeline id |> List.map _.content)
                          [ "Please coordinate."
                            "@all work"
                            "reply from a @b"
                            "reply from b @b"
                            "reply from c @b" ]
                          "only explicit coordinator posts are public"

                      Expect.isFalse
                          (f.Notices
                           |> List.exists (function
                               | Notification.ChannelDelta(_, "coord", _, _) -> true
                               | _ -> false))
                          "coordinator deltas stay private"

                      Expect.hasLength f.Starts 5 "coalescence did not leave extra wakes"
                  })

          testCaseTask "a worker notice or empty final sends a system reply to the coordinator"
          <| fun () ->
              withDirectory "coordinator-silent-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "coord"; "a"; "b"; "c" ])
                      let id = openBoard f 1

                      for index, handle, finalEvent in
                          [ 0, "a", ChannelMemberEvent.Notice
                            2, "b", ChannelMemberEvent.Assistant("assistant", Some " \t") ] do
                          f.Request(ChannelRequest.Post(id, None, "@" + handle + " work")) |> ignore
                          do! eventually 4. "direct worker override" (fun () -> f.Starts.Length = index + 1)
                          let worker, _, _ = List.last f.Starts
                          Expect.equal worker handle "the worker receives the human override"
                          f.Attach handle
                          f.Event handle finalEvent
                          f.Release handle

                          do! eventually 4. "the silent return wake" (fun () -> f.Starts.Length = index + 2)
                          let receiver, _, input = List.last f.Starts
                          let notice = "@" + handle + " ended its turn without a reply."
                          Expect.equal receiver "coord" "the worker's failure wakes the coordinator"
                          Expect.stringContains input notice "the failure is included in the wake"
                          let last = f.Timeline id |> List.last
                          Expect.equal last.content notice "the system notice is durable"
                          Expect.equal last.sender_kind ChannelActorKind.System "correct message kind"
                          f.Attach "coord"
                          f.Release "coord"
                  })

          testCaseTask "aborted, truncated, and closed worker turns send the coordinator their durable outcome"
          <| fun () ->
              withDirectory "coordinator-unpublished-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "coord"; "a"; "b"; "c" ])
                      let id = openBoard f 1
                      let truncated = String(' ', int ChannelLimits.maximumContentBytes) + "reply"

                      for index, (handle, finalText, state) in
                          List.indexed
                              [ "a", None, SessionRunState.Idle
                                "b", Some truncated, SessionRunState.Idle
                                "c", Some "unpublished reply", SessionRunState.Closed ] do
                          let count = index * 2
                          f.Request(ChannelRequest.Post(id, None, "@" + handle + " work")) |> ignore
                          do! eventually 4. "the worker was admitted" (fun () -> f.Starts.Length = count + 1)

                          let worker, _, _ = List.last f.Starts
                          Expect.equal worker handle "the worker receives the human override"

                          match finalText with
                          | Some text ->
                              f.Attach handle
                              f.Event handle (ChannelMemberEvent.Assistant("assistant", Some text))
                          | None ->
                              f.Event handle ChannelMemberEvent.Notice
                              let channel = f.Store.Get(id).Value
                              let member_ = channel.members |> List.find (fun member_ -> member_.handle = handle)
                              Expect.equal member_.last_seen_seq 0L "admission left the unattached cursor unchanged"

                          f.Release(handle, state)
                          do! eventually 4. "the coordinator was woken" (fun () -> f.Starts.Length = count + 2)

                          let receiver, _, input = List.last f.Starts
                          Expect.equal receiver "coord" "the coordinator receives the wake"
                          let timeline = f.Timeline id
                          let message = List.last timeline

                          if finalText = Some truncated then
                              let locator = "[Truncated at 16 KiB; full reply in Session b, message assistant.]"

                              Expect.isTrue
                                  (message.content.EndsWith(locator, StringComparison.Ordinal))
                                  "the reply stores the locator"

                              Expect.stringContains input locator "the wake includes the locator"

                              Expect.equal
                                  message.sender_kind
                                  ChannelActorKind.Session
                                  "the truncated reply belongs to the worker"
                          else
                              let notice = "@" + handle + " ended its turn without a reply."
                              Expect.stringContains input notice "the wake includes the failure notice"
                              Expect.equal message.content notice "the failure notice is durable"
                              Expect.equal message.sender_kind ChannelActorKind.System "the notice is a system message"

                          Expect.hasLength timeline (count + 2) "one human post and one outcome were added"
                          f.Attach "coord"
                          f.Release "coord"
                  }) ]

let private channelStoreTests =
    testList
        "channel store/integration"
        [ testCase "schema v2 persists coordinator changes, enforces TTL and clears a removed Session"
          <| fun () ->
              withDirectorySync "channel-store-v2-" (fun root ->
                  let member_ = ChannelRouting.memberOf ChannelActorKind.Session "session" "Coord"

                  let group =
                      use store = ChannelStore.Open root

                      use connection =
                          ChannelDatabase.connect SqliteOpenMode.ReadOnly (ChannelDatabase.path root)

                      connection.Open()
                      use command = connection.CreateCommand()
                      command.CommandText <- "PRAGMA user_version;"
                      Expect.equal (command.ExecuteScalar() :?> int64) 2L "a fresh channel store has schema v2"

                      let group = store.Create(ChannelKind.Group, "Board", 128, [ member_ ], Some "Coord")

                      for ttl in [ 0; 129 ] do
                          Expect.throwsT<SqliteException>
                              (fun () -> store.Update(group.channel_id, None, Some ttl, None, None) |> ignore)
                              "SQLite rejects an out-of-range TTL"

                      group.channel_id

                  use store = ChannelStore.Open root
                  let read () = store.Get(group).Value

                  Expect.equal (read ()).ttl_budget 128 "upper endpoint is persisted"
                  Expect.equal (read ()).coordinator (Some "Coord") "creation survives reopening"

                  store.Update(group, Some "Renamed", Some 1, None, None) |> ignore
                  Expect.equal (read ()).ttl_budget 1 "lower endpoint is accepted"
                  Expect.equal (read ()).coordinator (Some "Coord") "unrelated updates keep the coordinator"

                  store.Update(group, None, None, None, Some None) |> ignore
                  Expect.isNone (read ()).coordinator "explicit clear stores NULL"

                  store.Update(group, None, None, None, Some(Some "COORD")) |> ignore
                  Expect.equal (read ()).coordinator (Some "COORD") "explicit set was persisted"
                  Expect.equal (store.RemoveSession("session", true)) [ group ] "the membership was removed"
                  Expect.isNone (read ()).coordinator "member deletion clears a case-insensitive coordinator match"
                  Expect.isEmpty (read ()).members "the member was removed in the same operation")

          testCase "schema v1 migrates in place and preserves existing rows"
          <| fun () ->
              withDirectorySync "channel-store-migration-" (fun root ->
                  let member_ = ChannelRouting.memberOf ChannelActorKind.Human "user" "User"

                  let channel, messages =
                      use store = ChannelStore.Open root
                      let group = store.Create(ChannelKind.Group, "Existing room", 6, [ member_ ], None)

                      store.Append(group.channel_id, ChannelActorKind.Human, "user", "User", "original", [])
                      |> ignore

                      store.Get(group.channel_id).Value, store.Read(group.channel_id, None, [], 16)

                  do
                      use connection =
                          ChannelDatabase.connect SqliteOpenMode.ReadWrite (ChannelDatabase.path root)

                      connection.Open()
                      use command = connection.CreateCommand()

                      command.CommandText <-
                          """
                          DROP INDEX channel_client;
                          ALTER TABLE channel_messages DROP COLUMN client_id;
                          ALTER TABLE channel_messages DROP COLUMN client_digest;
                          PRAGMA user_version = 1;
                          """

                      command.ExecuteNonQuery() |> ignore

                  use store = ChannelStore.Open root
                  Expect.equal (store.Get(channel.channel_id)) (Some channel) "channel and membership survive"
                  Expect.equal (store.Read(channel.channel_id, None, [], 16)) messages "legacy messages survive"

                  use connection =
                      ChannelDatabase.connect SqliteOpenMode.ReadOnly (ChannelDatabase.path root)

                  connection.Open()
                  use command = connection.CreateCommand()
                  command.CommandText <- "PRAGMA user_version;"
                  Expect.equal (command.ExecuteScalar() :?> int64) 2L "version advances after migration"
                  let client = { id = "migrated"; digest = "hash" }
                  let sender (snapshot: ChannelSnapshot) = Ok(List.exactlyOne snapshot.members)
                  let received = store.Post(channel.channel_id, client, "new", [], sender) |> ok
                  let repeated = store.Post(channel.channel_id, client, "new", [], sender) |> ok
                  Expect.equal (fst received) (fst repeated) "migrated store supports durable post receipts"
                  Expect.isNone (snd repeated) "redelivery does not insert another message")

          testCase "a version 3 channel store is refused without changing its database"
          <| fun () ->
              withDirectorySync "channel-store-refusal-" (fun root ->
                  let database = ChannelDatabase.path root

                  do
                      use connection = ChannelDatabase.connect SqliteOpenMode.ReadWriteCreate database
                      connection.Open()
                      use command = connection.CreateCommand()

                      command.CommandText <-
                          """
                          PRAGMA user_version = 3;
                          CREATE TABLE preserved(value TEXT);
                          INSERT INTO preserved VALUES ('keep');
                          """

                      command.ExecuteNonQuery() |> ignore

                  let before = File.ReadAllBytes database

                  Expect.throwsT<InvalidDataException>
                      (fun () ->
                          use _store = ChannelStore.Open root
                          ())
                      "unsupported channel schema is refused"

                  Expect.equal (File.ReadAllBytes database) before "the database and its journal mode are unchanged")

          testCase "history lookup isolates the channel, orders and deduplicates sequence requests"
          <| fun () ->
              withDirectorySync "channel-store-read-" (fun root ->
                  use store = ChannelStore.Open root
                  let group = store.Create(ChannelKind.Group, "Board", 6, [], None).channel_id
                  let other = store.Create(ChannelKind.Group, "Other", 6, [], None).channel_id

                  let append channel text =
                      store.Append(channel, ChannelActorKind.Human, "user", "user", text, [])

                  let first = append group "first"
                  let excluded = append other "another group"
                  let second = append group "second"
                  let third = append group "third"

                  Expect.equal
                      (store.Read(group, Some first.seq, [], 1))
                      [ second ]
                      "exclusive forward cursor and limit"

                  Expect.equal
                      (store.Read(group, None, [ third.seq; first.seq; second.seq; first.seq; excluded.seq ], 2))
                      [ first; second ]
                      "explicit sequence lookup is limited after ordering and ignores duplicates and foreign messages") ]

let private channelToolTests =
    let context root session : ToolContext =
        { session = SessionId session
          turn = MessageId "turn"
          settings =
            { providerProfile = None
              instructions = None
              model = "fake"
              effort = None
              directory = root
              tools = Set.empty
              mode = PermissionMode.Ask }
          directory = root
          sessionDirectory = root
          reviewedPath = None
          commitObservation = fun commit -> commit ()
          yieldTurn = ignore
          write = ignore
          save = fun _ _ -> failtest "channel tools do not save files" }

    testList
        "channel tools/integration"
        [ testCaseTask "channel_read enforces membership and returns bounded forward and explicit history"
          <| fun () ->
              withDirectory "channel-read-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "reader"; "outsider" ])
                      let reader = ChannelRouting.memberOf ChannelActorKind.Session "reader" "reader"

                      let channel =
                          f.Store.Create(ChannelKind.Group, "Board", 6, [ reader ], None).channel_id

                      let tool =
                          ChannelReadTool.create (fun (SessionId id) target after seqs limit ->
                              f.Router.Read(id, target, after, seqs, limit))

                      let run session args =
                          tool.run
                              (context root session)
                              ("""{"target":"#""" + channel + "\"" + args + "}")
                              CancellationToken.None

                      let append text =
                          f.Store.Append(channel, ChannelActorKind.Human, "user", "user", text, [])

                      let first = append "first message"
                      let second = append "second message"
                      let third = append "third message"

                      let read args =
                          task {
                              match! run "reader" args with
                              | Outcome.Returned parts ->
                                  return
                                      parts
                                      |> List.map (function
                                          | Part.Text text ->
                                              Expect.isLessThanOrEqual
                                                  (System.Text.Encoding.UTF8.GetByteCount text)
                                                  (int ChannelLimits.maximumContentBytes)
                                                  "each text part stays inline"

                                              text
                                          | other -> failtestf "Expected an inline text part: %A" other)
                                      |> String.concat ""
                              | other -> return failtestf "Expected channel text: %A" other
                          }

                      let! refused = run "outsider" ""

                      Expect.equal
                          refused
                          (Outcome.Failed "The Session is not a channel member.")
                          "an open nonmember is refused"

                      let! continued = read (sprintf ""","after":%d,"limit":1""" first.seq)

                      Expect.stringContains
                          continued
                          (ChannelRouting.quote second)
                          "forward read starts after the cursor"

                      Expect.stringContains
                          continued
                          (sprintf "next_after: %d" second.seq)
                          "count truncation returns a cursor"

                      let! selected = read (sprintf ""","seqs":[%d,%d,%d]""" third.seq first.seq third.seq)

                      Expect.equal
                          selected
                          (ChannelRouting.quote first + "\n\n" + ChannelRouting.quote third)
                          "specific messages are sorted and deduplicated"

                      let! selectedWithNulls =
                          read (sprintf ""","after":null,"seqs":[%d,%d],"limit":null""" first.seq third.seq)

                      Expect.equal selectedWithNulls selected "null after and limit use the defaults"

                      let! continuedWithNull = read (sprintf ""","after":%d,"seqs":null,"limit":1""" first.seq)
                      Expect.equal continuedWithNull continued "null seqs leaves the forward cursor active"

                      let! empty = read ""","seqs":[]"""
                      Expect.equal empty "No channel messages found." "an empty sequence selection has no matches"

                      for args in
                          [ ""","after":0,"seqs":[]"""
                            ""","after":-1"""
                            ""","after":9223372036854775808"""
                            ""","seqs":[0]"""
                            ""","seqs":[1.5]"""
                            ""","limit":65"""
                            ""","seqs":[""" + String.concat "," (List.replicate 65 "1") + "]" ] do
                          match! run "reader" args with
                          | Outcome.Failed _ -> ()
                          | other -> failtestf "Accepted invalid history arguments %s: %A" args other

                      let large = String.replicate 8192 "é"
                      let largePosts = [ for _ in 1..5 -> append large ]
                      let! bounded = read (sprintf ""","after":%d""" third.seq)
                      let cursor = sprintf "next_after: %d" largePosts[2].seq
                      Expect.stringContains bounded cursor "byte truncation returns the last included sequence"

                      Expect.isLessThanOrEqual
                          (System.Text.Encoding.UTF8.GetByteCount bounded)
                          65_536
                          "output obeys the UTF-8 byte cap"

                      let seqs =
                          largePosts
                          |> List.map (fun message -> string<int64> message.seq)
                          |> String.concat ","

                      let! explicit = read (""","seqs":[""" + seqs + "]")

                      Expect.stringContains
                          explicit
                          "2 matching messages omitted."
                          "explicit truncation counts the omitted matches"

                      Expect.isLessThanOrEqual
                          (System.Text.Encoding.UTF8.GetByteCount explicit)
                          65_536
                          "explicit reads obey the same cap"

                      f.Router.RemoveSession("reader", false)
                      let! removed = run "reader" ""
                      Expect.equal removed refused "removed members lose access immediately"
                  })

          testCaseTask "channel_send requests a yield only after a successful wait post"
          <| fun () ->
              withDirectory "channel-send-wait-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "sender" ])
                      let sender = ChannelRouting.memberOf ChannelActorKind.Session "sender" "sender"

                      let channel =
                          f.Store.Create(ChannelKind.Group, "Board", 6, [ sender ], None).channel_id

                      let tool =
                          ChannelTool.create (fun (SessionId id) target text -> f.Router.Send(id, target, text))

                      let mutable yields = 0

                      let context =
                          { context root "sender" with
                              yieldTurn = fun () -> yields <- yields + 1 }

                      let run target text fields =
                          tool.run
                              context
                              (sprintf """{"target":"%s","message":"%s"%s}""" target text fields)
                              CancellationToken.None

                      let! _ = run ("#" + channel) "regular" ""
                      let! _ = run "#missing" "error" ""","wait":true"""
                      let! _ = run ("#" + channel) "bad flag" ""","wait":"yes" """
                      let! _ = run ("#" + channel) "" ""","wait":true"""
                      Expect.equal yields 0 "only successful waiting posts request a yield"

                      match! run ("#" + channel) "waiting post" ""","wait":true""" with
                      | Outcome.Returned [ Part.Text text ] ->
                          Expect.stringEnds text "Waiting for replies." "receipt explains the pause"
                      | other -> failtestf "Expected a successful post: %A" other

                      Expect.equal yields 1 "successful wait requests one yield"

                      Expect.equal
                          (f.Timeline channel |> List.map _.content)
                          [ "regular"; "waiting post" ]
                          "invalid calls never posted"
                  }) ]

type private Client(connection: IClientConnection, cancellation: CancellationToken) =
    let received = ConcurrentQueue<Notification>()

    let reading =
        task {
            let mutable more = true

            while more do
                match! connection.Read cancellation with
                | Some(Ok notification) -> received.Enqueue notification
                | Some(Error error) -> failtest error
                | None -> more <- false
        }

    member _.Received = List.ofSeq received

    member _.Wait(pick, label, ?token: CancellationToken) =
        task {
            let mutable found = None

            do!
                eventually 8. label (fun () ->
                    (defaultArg token cancellation).ThrowIfCancellationRequested()

                    if reading.IsFaulted then
                        raise (nonNull reading.Exception)

                    found <- received |> Seq.tryPick pick
                    found.IsSome)

            return found.Value
        }

    member this.AskWithToken(request, token) =
        task {
            let! sent = connection.Send(request, token)
            sent |> ok

            return!
                this.Wait(
                    (fun notice ->
                        if Response.matches request notice then
                            Some notice
                        else
                            None),
                    "response " + Request.id request,
                    token
                )
        }

    member this.Ask request =
        this.AskWithToken(request, cancellation)

    member this.ChannelWithToken(request, token) =
        task {
            match! this.AskWithToken(Request.Channel(Guid.NewGuid().ToString("N"), request), token) with
            | Notification.Channel(_, reply) -> return reply
            | other -> return failtestf "Expected channel reply, got %A" other
        }

    member this.Channel request =
        this.ChannelWithToken(request, cancellation)

    member this.Save role =
        task {
            match! this.Ask(Request.Profile(Guid.NewGuid().ToString("N"), ProfileRequest.Save role)) with
            | Notification.Profile(_, ProfileReply.Saved saved) -> Expect.equal saved role "saved template"
            | other -> failtestf "Expected saved profile, got %A" other
        }

    member this.History channel =
        task {
            match! this.Channel(ChannelRequest.History(channel, 0L, 16)) with
            | ChannelReply.History page -> return page.messages
            | other -> return failtestf "Expected channel history, got %A" other
        }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    do! connection.Close()
                    do! reading
                }
            )

let private factory tools responder : ServiceFactory =
    fun _ _ _ ->
        Task.FromResult(
            Ok
                { model = fun _ _ -> { stream = responder }
                  availableModels = fun _ _ -> Task.FromResult(Ok [])
                  toolSnapshot =
                    { tools = tools
                      planTools = []
                      childTools = []
                      writableChildTools = [] }
                  stop = fun _ _ _ -> Task.FromResult(Ok())
                  liveTools = None
                  fileTracker = FileTracker()
                  notices = []
                  close = fun () -> Task.CompletedTask }
        )

let private withProfileServiceUsing configure body =
    withDirectorySync "profile-service-" (fun root ->
        let config = Config.parse "{}" |> ok
        File.WriteAllText(Path.Combine(root, "config.json"), "{}")
        use store = Store.Open(Config.storeDirectory root)
        use transport = InProcessTransport.create (fun _ _ _ -> Task.FromResult(Ok()))
        let configuration = ClientSettings.State(root, config)

        let services =
            factory
                []
                (fun _ _ _ -> failtest "These requests do not run the model.")
                root
                configuration
                CancellationToken.None
            |> fun created -> created.GetAwaiter().GetResult() |> ok

        use service =
            new AgentService(root, configuration, store, transport, configure services, raise)

        body service transport)

let private withProfileService body = withProfileServiceUsing id body

let private profileServiceTests =
    testList
        "profile service/unit"
        [ testCase "fork holds exclusive Session access before creating its destination"
          <| fun () ->
              withProfileService (fun service _ ->
                  let settings: Settings =
                      { providerProfile = None
                        instructions = None
                        model = ""
                        effort = None
                        directory = service.Directory
                        tools = Set.empty
                        mode = PermissionMode.Ask }

                  let source = service.Host.CreateSession(settings) |> ok

                  service.Store.Append(
                      source.id,
                      MessageBody.Input(Source.User, [ Part.Text "kept" ]),
                      DateTimeOffset.UtcNow
                  )
                  |> ignore

                  use entered = new ManualResetEventSlim()
                  use release = new ManualResetEventSlim()

                  let reader =
                      Task.Run(fun () ->
                          service.ChangeSession(fun () ->
                              entered.Set()
                              release.Wait(TimeSpan.FromSeconds 5.) |> ignore))

                  Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 5.)) "a message admission holds shared access"

                  let pending =
                      AgentRequests.handle
                          service
                          (Request.Control(
                              "fork",
                              ControlRequest.Fork(BackendProjection.sessionText source.id, "exclusive-fork", None)
                          ))
                          CancellationToken.None

                  try
                      Expect.isFalse
                          (pending.Wait(TimeSpan.FromMilliseconds 200.))
                          "fork waits for shared admissions to leave"

                      Expect.isNone
                          (service.Store.Session(Selectors.session "exclusive-fork"))
                          "no destination is exposed while fork waits"
                  finally
                      release.Set()
                      reader.GetAwaiter().GetResult()

                  Expect.isOk (pending.GetAwaiter().GetResult()) "fork completes after the admission releases"

                  Expect.equal
                      (service.Store.Path(Selectors.session "exclusive-fork") |> List.map _.body)
                      (service.Store.Path source.id |> List.map _.body)
                      "the completed destination has its entire history")

          testCase "forking a child inherits its root profile and raw prompt mode"
          <| fun () ->
              withProfileService (fun service _ ->
                  let settings: Settings =
                      { providerProfile = None
                        instructions = Some "literal prompt"
                        model = ""
                        effort = None
                        directory = service.Directory
                        tools = Set.empty
                        mode = PermissionMode.Ask }

                  let binding =
                      { name = Some "reviewer"
                        rawPrompt = true }

                  let create, _ =
                      service.PrepareRootSession(
                          settings,
                          Some binding,
                          SessionId "profile-root",
                          "profile-root",
                          None,
                          (fun _ -> failtest "fresh root")
                      )

                  let root = create () |> ok

                  let child =
                      service.Store.CreateSession(settings, Some root.id, None, DateTimeOffset.UtcNow)
                      |> ok

                  service.Store.Append(
                      child.id,
                      MessageBody.Input(Source.User, [ Part.Text "kept" ]),
                      DateTimeOffset.UtcNow
                  )
                  |> ignore

                  Expect.isNone (service.SessionProfile child.id) "child has no separate profile record"

                  let result =
                      AgentRequests.handle
                          service
                          (Request.Control(
                              "fork-child",
                              ControlRequest.Fork(BackendProjection.sessionText child.id, "child-fork", None)
                          ))
                          CancellationToken.None
                      |> fun work -> work.GetAwaiter().GetResult()

                  Expect.isOk result "child fork succeeds"
                  let fork = service.Store.Session(Selectors.session "child-fork") |> Option.get

                  Expect.equal
                      (service.SessionProfile fork.id)
                      (Some binding)
                      "fork keeps the effective root profile and raw mode"

                  Expect.equal fork.settings.instructions settings.instructions "fork keeps the inherited prompt")

          testCase "fork failures roll back copied files and history before publishing"
          <| fun () ->
              for fault in [ "copy"; "append" ] do
                  withProfileService (fun service _ ->
                      let settings: Settings =
                          { providerProfile = None
                            instructions = None
                            model = ""
                            effort = None
                            directory = service.Directory
                            tools = Set.empty
                            mode = PermissionMode.Ask }

                      let source = service.Host.CreateSession(settings) |> ok

                      service.Store.Append(
                          source.id,
                          MessageBody.Input(Source.User, [ Part.Text "kept" ]),
                          DateTimeOffset.UtcNow
                      )
                      |> ignore

                      service.PublishSession source.id
                      let target = Selectors.session "forked"

                      let files =
                          Directory
                              .CreateDirectory(Path.Combine(service.Store.SessionDirectory source.id, "files"))
                              .FullName

                      File.WriteAllText(Path.Combine(files, "kept"), "copied")

                      use connection =
                          new SqliteConnection(
                              "Data Source="
                              + Path.Combine(service.Store.Directory, "agent.sqlite")
                              + ";Pooling=False"
                          )

                      connection.Open()
                      use command = connection.CreateCommand()

                      if fault = "copy" then
                          File.CreateSymbolicLink(
                              Path.Combine(files, "broken"),
                              Path.Combine(service.Directory, "missing")
                          )
                          |> ignore
                      else
                          let (SessionId id) = target

                          command.CommandText <-
                              $"CREATE TRIGGER refuse_fork BEFORE INSERT ON messages WHEN NEW.session_id = '{id}' BEGIN SELECT RAISE(ABORT, 'refuse copied message'); END;"

                          command.ExecuteNonQuery() |> ignore

                      let fork () =
                          AgentRequests.handle
                              service
                              (Request.Control(
                                  "fork",
                                  ControlRequest.Fork(BackendProjection.sessionText source.id, "forked", None)
                              ))
                              CancellationToken.None
                          |> fun work -> work.GetAwaiter().GetResult()

                      if fault = "copy" then
                          Expect.throwsT<FileNotFoundException> (fun () -> fork () |> ignore) "copy fails"
                      else
                          Expect.throwsT<SqliteException> (fun () -> fork () |> ignore) "history commit fails"

                      Expect.isNone (service.Store.Session target) "no orphan Session"
                      Expect.isFalse (Directory.Exists(service.Store.SessionDirectory target)) "no orphan files"

                      Expect.isFalse
                          (service.OpenSessionSnapshots()
                           |> List.exists (function
                               | Notification.Session snapshot ->
                                   snapshot.session = BackendProjection.sessionText target
                               | _ -> false))
                          "no orphan publication"

                      if fault = "copy" then
                          File.Delete(Path.Combine(files, "broken"))
                      else
                          command.CommandText <- "DROP TRIGGER refuse_fork;"
                          command.ExecuteNonQuery() |> ignore

                      Expect.isOk (fork ()) "retry reuses the selector"

                      Expect.equal
                          (service.Store.Path target |> List.map _.body)
                          (service.Store.Path source.id |> List.map _.body)
                          "history copied before publication"

                      Expect.equal
                          (File.ReadAllText(Path.Combine(service.Store.SessionDirectory target, "files", "kept")))
                          "copied"
                          "files copied")

          testCaseTask "service shutdown retains channel and session locks until slow workers finish"
          <| fun () ->
              withDirectory "service-drain-" (fun root ->
                  task {
                      let config = Config.parse "{}" |> ok
                      File.WriteAllText(Path.Combine(root, "config.json"), "{}")
                      use store = Store.Open(Config.storeDirectory root)
                      use transport = InProcessTransport.create (fun _ _ _ -> Task.FromResult(Ok()))
                      let configuration = ClientSettings.State(root, config)

                      let entered =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let canceled =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let release =
                          TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                      let mutable owner: AgentService option = None
                      let mutable checkedResources = false

                      let tool: ToolAdapter =
                          { spec =
                              { name = "slow"
                                description = "fixture"
                                schema = "{}" }
                            source = ToolSource.Local "fixture"
                            kind = ToolKind.Read
                            inlineWait = fun _ -> TimeSpan.Zero
                            target = fun _ _ -> Ok(Target.Path root)
                            run =
                              fun context _ token ->
                                  task {
                                      use _registration = token.Register(fun () -> canceled.TrySetResult() |> ignore)
                                      entered.SetResult()
                                      do! release.Task
                                      let service = owner.Value
                                      service.SessionProfile context.session |> ignore
                                      service.ChangeSession(ignore) |> ignore
                                      checkedResources <- true
                                      return Outcome.Returned []
                                  } }

                      let mutable requests = 0

                      let responder (_: ModelRequest) _ _ =
                          let calls =
                              if Interlocked.Increment(&requests) = 1 then
                                  [ { id = "slow"
                                      name = "slow"
                                      arguments = "{}" } ]
                              else
                                  []

                          Task.FromResult(
                              Ok
                                  { model = ""
                                    parts = [ Part.Text "fixture" ]
                                    calls = calls
                                    reasoning = None
                                    native = None
                                    usage = Usage.zero
                                    stop =
                                      if calls.IsEmpty then
                                          StopReason.Natural
                                      else
                                          StopReason.ToolUse }
                          )

                      let! services = factory [ tool ] responder root configuration CancellationToken.None

                      let service =
                          new AgentService(root, configuration, store, transport, services |> ok, raise)

                      owner <- Some service

                      let settings: Settings =
                          { providerProfile = None
                            instructions = None
                            model = ""
                            effort = None
                            directory = root
                            tools = Set.singleton "slow"
                            mode = PermissionMode.Ask }

                      let session = service.Host.CreateSession(settings) |> ok
                      service.Host.Send(session.id, [ Part.Text "start" ]) |> ok |> ignore
                      do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                      let closing = (service :> IAsyncDisposable).DisposeAsync().AsTask()

                      try
                          do! canceled.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                          let! early = Task.WhenAny(closing, Task.Delay(TimeSpan.FromSeconds 5.2))

                          Expect.isFalse
                              (obj.ReferenceEquals(early, closing))
                              "the bounded Host wait cannot dispose worker dependencies"
                      finally
                          release.TrySetResult() |> ignore

                      do! closing.WaitAsync(TimeSpan.FromSeconds 5.)
                      Expect.isTrue checkedResources "the late worker used live channel storage and session locks"
                  })

          testCase "settings requests after service shutdown return a clean refusal"
          <| fun () ->
              withProfileService (fun service _ ->
                  (service :> IDisposable).Dispose()

                  Expect.equal
                      (service.ReloadSettings(CancellationToken.None).GetAwaiter().GetResult())
                      (Error "The host is stopping.")
                      "reload refusal"

                  Expect.equal
                      (service.UpdateSettings("stale", [], CancellationToken.None).GetAwaiter().GetResult())
                      (Error "The host is stopping.")
                      "update refusal")

          testCase "committed settings refresh the shell after a canceled MCP reload"
          <| fun () ->
              for operation in [ "update"; "reload" ] do
                  use caller = new CancellationTokenSource()
                  let mutable refreshed = false

                  let configure (services: Services) =
                      let tools: ToolSet =
                          { snapshot =
                              fun () ->
                                  { tools = []
                                    planTools = []
                                    childTools = []
                                    writableChildTools = [] }
                            getNotices = fun () -> []
                            fileTracker = services.fileTracker
                            reload =
                              fun _ _ token ->
                                  caller.Cancel()
                                  Task.FromCanceled<Result<string list, string>>(token)
                            refreshShell =
                              fun _ token ->
                                  Expect.isFalse
                                      token.IsCancellationRequested
                                      "committed refresh does not inherit client cancellation"

                                  refreshed <- true
                                  Task.FromResult()
                            close = fun () -> Task.CompletedTask }

                      { services with liveTools = Some tools }

                  withProfileServiceUsing configure (fun service _ ->
                      let current = service.Configuration.Get None |> ok

                      let running =
                          if operation = "reload" then
                              service.ReloadSettings caller.Token
                          else
                              service.UpdateSettings(
                                  current.version,
                                  [ ConfigurationSection.Mcp(Some []) ],
                                  caller.Token
                              )

                      try
                          running.GetAwaiter().GetResult() |> ignore
                          failtest "caller cancellation is preserved"
                      with :? OperationCanceledException ->
                          ()

                      Expect.isTrue refreshed "the shell catalog is synchronized after commit")

          testCase "profile CRUD progresses while another thread owns the publication gate"
          <| fun () ->
              withProfileService (fun service transport ->
                  let role = profile "editor" "Review changes."

                  let replies =
                      transport.ReadPublication(fun () ->
                          let request =
                              Task.Run(fun () ->
                                  [ ProfileRequest.Save role
                                    ProfileRequest.List
                                    ProfileRequest.Get role.name
                                    ProfileRequest.Delete role.name
                                    ProfileRequest.List ]
                                  |> List.map (service.ProfileRequest >> ok))

                          Expect.isTrue
                              (request.Wait(TimeSpan.FromSeconds 3.))
                              "profile requests do not wait for publication"

                          request.Result)

                  Expect.equal
                      replies
                      [ ProfileReply.Saved role
                        ProfileReply.Listed [ role.name ]
                        ProfileReply.Found role
                        ProfileReply.Deleted role.name
                        ProfileReply.Listed [] ]
                      "profile CRUD preserves the existing replies")

          testCaseTask
              "provisional profile Sessions cannot receive DMs before membership commits or survive rollback stepping"
          <| fun () ->
              task {
                  for outcome in [ "creation failure"; "commit failure"; "commit exception"; "success" ] do
                      do!
                          withDirectory "provisional-channel-" (fun root ->
                              task {
                                  let config = Config.parse "{}" |> ok
                                  File.WriteAllText(Path.Combine(root, "config.json"), "{}")
                                  use store = Store.Open(Config.storeDirectory root)
                                  use transport = InProcessTransport.create (fun _ _ _ -> Task.FromResult(Ok()))
                                  let configuration = ClientSettings.State(root, config)
                                  let mutable modelStarts = 0

                                  let responder _ _ _ =
                                      Interlocked.Increment(&modelStarts) |> ignore

                                      Task.FromResult(
                                          Ok
                                              { model = "fixture"
                                                parts = [ Part.Text "done" ]
                                                calls = []
                                                reasoning = None
                                                native = None
                                                usage = Usage.zero
                                                stop = StopReason.Natural }
                                      )

                                  let! services = factory [] responder root configuration CancellationToken.None

                                  use service =
                                      new AgentService(root, configuration, store, transport, ok services, raise)

                                  let settings: Settings =
                                      { providerProfile = None
                                        instructions = None
                                        model = "fixture"
                                        effort = None
                                        directory = service.Directory
                                        tools = Set.empty
                                        mode = PermissionMode.Ask }

                                  let sender =
                                      service.Host.CreateSession(
                                          settings,
                                          id = SessionId "sender",
                                          selector = "sender"
                                      )
                                      |> ok

                                  let entered =
                                      TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                                  use release = new ManualResetEventSlim()

                                  let binding =
                                      Some
                                          { name = Some "editor"
                                            rawPrompt = true }

                                  let mutable rolledBack = 0

                                  let prepare =
                                      function
                                      | ChannelMemberSpec.Profile(_, _, Some handle, _, _, _) ->
                                          let id = SessionId handle

                                          let create, publish =
                                              service.PrepareRootSession(
                                                  settings,
                                                  binding,
                                                  id,
                                                  handle,
                                                  None,
                                                  (fun _ -> Error "Exists."),
                                                  publishImmediately = false
                                              )

                                          Ok(
                                              NewSession(
                                                  ChannelRouting.memberOf ChannelActorKind.Session handle handle,
                                                  fun () ->
                                                      if handle = "second" then
                                                          entered.SetResult()

                                                          if not (release.Wait(TimeSpan.FromSeconds 10.)) then
                                                              failtest "member creation was not released"

                                                      if handle = "second" && outcome = "creation failure" then
                                                          Error "Refused second Session."
                                                      else
                                                          create ()
                                                          |> Result.map (fun _ ->
                                                              { publish = publish
                                                                rollback =
                                                                  fun () ->
                                                                      Expect.isFalse
                                                                          (service.Host.IsStepping id)
                                                                          "rollback never deletes a stepping model"

                                                                      Interlocked.Increment(&rolledBack) |> ignore
                                                                      service.DiscardNewRootSession id })
                                              )
                                          )
                                      | ChannelMemberSpec.Session(id, _) ->
                                          Ok(ExistingMember(ChannelRouting.memberOf ChannelActorKind.Session id id))
                                      | _ -> failtest "Expected a profile member."

                                  let spec handle =
                                      ChannelMemberSpec.Profile("editor", root, Some handle, None, None, None)

                                  let request =
                                      ChannelRequest.Create(
                                          ChannelKind.Group,
                                          "Review",
                                          6,
                                          [ ChannelMemberSpec.Session("sender", None); spec "first"; spec "second" ],
                                          None
                                      )

                                  use channels = ChannelStore.Open store.Directory

                                  use connection =
                                      new SqliteConnection(
                                          "Data Source="
                                          + Path.Combine(store.Directory, "channels.sqlite")
                                          + ";Pooling=False"
                                      )

                                  connection.Open()
                                  use command = connection.CreateCommand()

                                  if outcome = "commit exception" then
                                      command.CommandText <-
                                          "CREATE TRIGGER refuse_member BEFORE INSERT ON channel_members WHEN NEW.handle = 'second' BEGIN SELECT RAISE(ABORT, 'refuse membership'); END;"

                                      command.ExecuteNonQuery() |> ignore

                                  let creating = Task.Run(fun () -> service.ChannelRequest("test", request, prepare))

                                  try
                                      do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                                      Expect.isSome
                                          (store.Session(SessionId "first"))
                                          "the provisional Session exists in agent.sqlite"

                                      for target in [ "@first"; "@editor" ] do
                                          Expect.isError
                                              (service.SendChannel(sender.id, target, "wake up"))
                                              "handle discovery excludes uncommitted Sessions"

                                      let probe =
                                          service.ChannelRequest(
                                              "test",
                                              ChannelRequest.Create(
                                                  ChannelKind.Dm,
                                                  "Probe",
                                                  6,
                                                  [ ChannelMemberSpec.Human "user"
                                                    ChannelMemberSpec.Session("first", None) ],
                                                  None
                                              ),
                                              (function
                                              | ChannelMemberSpec.Human handle ->
                                                  Ok(
                                                      ExistingMember(
                                                          ChannelRouting.memberOf ChannelActorKind.Human handle handle
                                                      )
                                                  )
                                              | ChannelMemberSpec.Session(id, _) ->
                                                  Ok(
                                                      ExistingMember(
                                                          ChannelRouting.memberOf ChannelActorKind.Session id id
                                                      )
                                                  )
                                              | _ -> failtest "unexpected probe member")
                                          )

                                      Expect.isError
                                          probe
                                          "a provisional Session cannot join another channel for relays"

                                      Expect.equal modelStarts 0 "no model was started during creation"

                                      Expect.isFalse
                                          (service.Host.IsStepping(SessionId "first"))
                                          "the provisional model stays idle"

                                      Expect.isEmpty (channels.List(None, 10)) "failed DMs leave no channel behind"

                                      if outcome = "commit failure" then
                                          service.Host.Close(SessionId "sender")
                                  finally
                                      release.Set()

                                  if outcome = "commit exception" then
                                      let! failure =
                                          task {
                                              try
                                                  let! _ = creating.WaitAsync(TimeSpan.FromSeconds 5.)
                                                  return false
                                              with :? SqliteException ->
                                                  return true
                                          }

                                      Expect.isTrue failure "membership storage failure propagates"
                                  else
                                      let! result = creating.WaitAsync(TimeSpan.FromSeconds 5.)

                                      if outcome = "success" then
                                          Expect.isOk result "membership commits"
                                      else
                                          Expect.isError result "later creation failure rolls back"

                                  if outcome <> "success" then
                                      Expect.isGreaterThan rolledBack 0 "created Sessions were rolled back"

                                      Expect.isNone
                                          (store.Session(SessionId "first"))
                                          "rollback deletes the provisional Session"

                                      Expect.isNone (channels.Profile "first") "rollback deletes the profile binding"

                                      Expect.isFalse
                                          (Directory.Exists(store.SessionDirectory(SessionId "first")))
                                          "rollback deletes the Session directory"

                                      Expect.equal modelStarts 0 "rollback leaves no running model"

                                      let recreate, _ =
                                          service.PrepareRootSession(
                                              settings,
                                              None,
                                              SessionId "first",
                                              "first",
                                              None,
                                              (fun _ -> Error "Exists.")
                                          )

                                      recreate () |> ok |> ignore

                                      let probe =
                                          service.Host.CreateSession(
                                              settings,
                                              id = SessionId "probe",
                                              selector = "probe"
                                          )
                                          |> ok

                                      Expect.isOk
                                          (service.SendChannel(probe.id, "@first", "after rollback"))
                                          "finally releases the rolled-back identity"
                                  else
                                      Expect.equal rolledBack 0 "committed Sessions are retained"

                                      Expect.isOk
                                          (service.SendChannel(SessionId "first", "@second", "after commit"))
                                          "committed Sessions become routable"

                                  do!
                                      eventually 4. "a released Session can start a model turn" (fun () ->
                                          Volatile.Read(&modelStarts) > 0)

                                  let! idle = service.Host.WhenIdle(TimeSpan.FromSeconds 5.)
                                  Expect.isTrue idle "all model work drains before fixture cleanup"
                              })
              }

          testCase "failed channel member creation rolls back new Sessions and profile bindings"
          <| fun () ->
              withProfileService (fun service _ ->
                  use channels = ChannelStore.Open service.Store.Directory
                  let database = Path.Combine(service.Store.Directory, "agent.sqlite")
                  use connection = new SqliteConnection($"Data Source=%s{database};Pooling=False")
                  connection.Open()
                  use command = connection.CreateCommand()

                  command.CommandText <-
                      """CREATE TRIGGER refuse_session BEFORE INSERT ON sessions
                         WHEN NEW.id = 'fault' BEGIN SELECT RAISE(ABORT, 'refuse'); END;"""

                  command.ExecuteNonQuery() |> ignore

                  let settings =
                      { providerProfile = None
                        instructions = Some "Review changes."
                        model = ""
                        effort = None
                        directory = service.Directory
                        tools = Set.empty
                        mode = PermissionMode.Ask }

                  let binding =
                      Some
                          { name = Some "editor"
                            rawPrompt = true }

                  let published = ResizeArray<string>()

                  let prepare =
                      function
                      | ChannelMemberSpec.Profile(_, _, Some handle, _, _, _) ->
                          let id = SessionId handle

                          let create, publish =
                              service.PrepareRootSession(
                                  settings,
                                  binding,
                                  id,
                                  handle,
                                  None,
                                  (fun _ -> Error "Exists."),
                                  publishImmediately = false
                              )

                          Ok(
                              NewSession(
                                  ChannelRouting.memberOf ChannelActorKind.Session handle handle,
                                  create
                                  >> Result.map (fun _ ->
                                      { publish =
                                          fun () ->
                                              Expect.isNonEmpty
                                                  (channels.SessionChannels handle)
                                                  "membership commits before Session publication"

                                              published.Add handle
                                              publish ()
                                        rollback = fun () -> service.DiscardNewRootSession id })
                              )
                          )
                      | _ -> failtest "Expected profile member."

                  let create second =
                      let memberSpec handle =
                          ChannelMemberSpec.Profile("editor", service.Directory, Some handle, None, None, None)

                      let request =
                          ChannelRequest.Create(
                              ChannelKind.Group,
                              "Review",
                              1,
                              List.map memberSpec [ "first"; second ],
                              None
                          )

                      service.ChangeSession(
                          (fun () -> service.ChannelRequest("test", request, prepare)),
                          exclusive = true
                      )

                  let verifyRollback () =
                      Expect.isEmpty (service.Store.Sessions()) "the earlier Session was removed"
                      Expect.isEmpty (channels.MemberSessions()) "all profile bindings were removed"
                      Expect.isEmpty (channels.List(None, 10)) "no incomplete channel was stored"
                      Expect.isEmpty published "no rolled-back Session was published"

                  Expect.isError (create ".invalid") "the later Session was refused"
                  verifyRollback ()

                  Expect.throwsT<SqliteException>
                      (fun () -> create "fault" |> ignore)
                      "the storage exception propagates"

                  verifyRollback ()

                  use channelConnection =
                      new SqliteConnection(
                          "Data Source="
                          + Path.Combine(service.Store.Directory, "channels.sqlite")
                          + ";Pooling=False"
                      )

                  channelConnection.Open()
                  use channelCommand = channelConnection.CreateCommand()

                  channelCommand.CommandText <-
                      "CREATE TRIGGER refuse_member BEFORE INSERT ON channel_members WHEN NEW.handle = 'second' BEGIN SELECT RAISE(ABORT, 'refuse membership'); END;"

                  channelCommand.ExecuteNonQuery() |> ignore

                  Expect.throwsT<SqliteException>
                      (fun () -> create "second" |> ignore)
                      "channel commit failure propagates"

                  verifyRollback ()
                  channelCommand.CommandText <- "DROP TRIGGER refuse_member;"
                  channelCommand.ExecuteNonQuery() |> ignore

                  Expect.isOk (create "second") "a retry can reuse the rolled-back identity"
                  Expect.equal (List.ofSeq published) [ "first"; "second" ] "successful Sessions are published"
                  let channel = channels.List(None, 10) |> List.exactlyOne

                  channelCommand.CommandText <-
                      "CREATE TRIGGER refuse_added_member BEFORE INSERT ON channel_members WHEN NEW.handle = 'third' BEGIN SELECT RAISE(ABORT, 'refuse membership'); END;"

                  channelCommand.ExecuteNonQuery() |> ignore

                  let add () =
                      service.ChangeSession(
                          (fun () ->
                              service.ChannelRequest(
                                  "test",
                                  ChannelRequest.AddMember(
                                      channel.channel_id,
                                      ChannelMemberSpec.Profile(
                                          "editor",
                                          service.Directory,
                                          Some "third",
                                          None,
                                          None,
                                          None
                                      )
                                  ),
                                  prepare
                              )),
                          exclusive = true
                      )

                  Expect.throwsT<SqliteException> (fun () -> add () |> ignore) "add-member commit failure propagates"
                  Expect.isNone (service.Store.Session(SessionId "third")) "failed addition rolls back its Session"
                  Expect.isNone (channels.Profile "third") "failed addition rolls back its profile binding"
                  Expect.equal (List.ofSeq published) [ "first"; "second" ] "failed addition was never published"
                  channelCommand.CommandText <- "DROP TRIGGER refuse_added_member;"
                  channelCommand.ExecuteNonQuery() |> ignore
                  Expect.isOk (add ()) "add-member retry succeeds"

                  Expect.equal
                      (List.ofSeq published)
                      [ "first"; "second"; "third" ]
                      "successful addition publishes after membership") ]

let private withHostTools directory tools responder body =
    task {
        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 25.)

        let ready =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let server =
            AgentBackend.start
                (factory tools responder)
                directory
                None
                ignore
                (fun () -> ready.TrySetResult() |> ignore)
                stop.Token

        return!
            withAsyncCleanup
                (fun () ->
                    task {
                        let! _ = Task.WhenAny(ready.Task, server).WaitAsync(stop.Token)

                        if server.IsCompleted then
                            let! failed = server
                            failtestf "Host stopped before listening: %A" failed

                        let connect () =
                            task {
                                let! connection = SocketClientConnection.AttachRunning(directory, stop.Token)
                                return Client(connection |> ok, stop.Token)
                            }

                        return! body connect
                    })
                (fun () ->
                    task {
                        stop.Cancel()
                        let! outcome = server.WaitAsync(TimeSpan.FromSeconds 5.)
                        outcome |> ok
                    })
    }

let private withHost directory responder body =
    withHostTools directory [] responder body

let private lastInput (request: ModelRequest) =
    request.messages
    |> List.tryLast
    |> Option.bind (fun message ->
        match message.body with
        | MessageBody.Input(_, parts) -> Some(BackendProjection.textOf parts)
        | _ -> None)
    |> Option.defaultValue ""

let private reply (request: ModelRequest) text calls =
    Ok
        { model = request.settings.model
          parts = if text = "" then [] else [ Part.Text text ]
          calls = calls
          reasoning = Some "private-reasoning"
          native = None
          usage = Usage.zero
          stop =
            if calls.IsEmpty then
                StopReason.Natural
            else
                StopReason.ToolUse }

let private created =
    function
    | ChannelReply.Created snapshot -> snapshot
    | other -> failtestf "Expected created, got %A" other

let private found =
    function
    | ChannelReply.Found snapshot -> snapshot
    | other -> failtestf "Expected snapshot, got %A" other

let private accepted =
    function
    | Notification.Accepted(_, session, _, _) -> session
    | other -> failtestf "Expected accepted, got %A" other

let private actor handle (snapshot: ChannelSnapshot) =
    snapshot.members |> List.find (fun member_ -> member_.handle = handle)

let private profileMember name workdir =
    ChannelMemberSpec.Profile(name, workdir, None, None, None, None)

let private posted (client: Client) channel content =
    task {
        match! client.Channel(ChannelRequest.Post(channel, None, content)) with
        | ChannelReply.Posted message -> return message
        | other -> return failtestf "Expected posted, got %A" other
    }

let private observePost (client: Client) channel content =
    client.Wait(
        (function
        | Notification.ChannelMessage(id, _, _, message) when id = channel && message.content = content -> Some message
        | _ -> None),
        "channel post " + content
    )

let private subscribe (client: Client) channel =
    task {
        match! client.Channel(ChannelRequest.Subscribe channel) with
        | ChannelReply.Subscribed snapshot ->
            Expect.equal (Option.map (fun (row: ChannelSnapshot) -> row.channel_id) snapshot) channel "chosen channel"
        | other -> failtestf "Expected subscription, got %A" other
    }

let private coordinatorRoundTrips =
    let exercise earlyReply =
        withDirectory "coordinator-roundtrip-" (fun root ->
            let directory = Path.Combine(root, "host")

            let releaseWorker =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let releaseSibling =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let requests = ConcurrentQueue<ModelRequest>()
            let mutable channel = ""

            let hold =
                { spec =
                    { name = "hold_post"
                      description = "Hold tool settlement."
                      schema = "{}" }
                  kind = ToolKind.Harness
                  source = ToolSource.Local "fixture"
                  inlineWait = fun _ -> Timeout.InfiniteTimeSpan
                  target = fun _ _ -> Ok Target.Nothing
                  run =
                    fun _ _ cancellation ->
                        task {
                            do! releaseSibling.Task.WaitAsync cancellation
                            return Outcome.Returned [ Part.Text "settled" ]
                        } }

            let responder request emit (cancellation: CancellationToken) =
                task {
                    requests.Enqueue request

                    if request.settings.model = "worker" then
                        do! releaseWorker.Task.WaitAsync cancellation
                        emit false "worker findings"
                        return reply request "worker findings" []
                    elif lastInput request = "Investigate privately." then
                        let args =
                            {| target = "#" + channel
                               message = "@worker Investigate."
                               wait = true |}

                        let calls =
                            [ yield
                                  { id = "post"
                                    name = "channel_send"
                                    arguments = HostJson.serialize args }
                              if earlyReply then
                                  yield
                                      { id = "hold"
                                        name = "hold_post"
                                        arguments = "{}" } ]

                        return reply request "" calls
                    else
                        let text =
                            if (lastInput request).Contains "worker findings" then
                                "Final synthesis for the user."
                            else
                                "Unexpected continuation before the worker."

                        emit false text
                        return reply request text []
                }

            withHostTools directory [ hold ] responder (fun connect ->
                task {
                    use! client = connect ()

                    do!
                        client.Save
                            { profile "coord" "Coordinator" with
                                tools = Some [ "channel_send"; "channel_read"; "hold_post" ] }

                    do! client.Save(profile "worker" "Worker")

                    let! made =
                        client.Channel(
                            ChannelRequest.Create(
                                ChannelKind.Group,
                                "Backstage",
                                24,
                                [ ChannelMemberSpec.Human "user"
                                  profileMember "coord" root
                                  profileMember "worker" root ],
                                Some "coord"
                            )
                        )

                    let snapshot = created made
                    channel <- snapshot.channel_id
                    let coord = (actor "coord" snapshot).actor_id
                    do! subscribe client (Some channel)
                    let! _ = client.Ask(Request.Subscribe("private-coord", Some coord))
                    let! _ = client.Ask(mkRequest (MessageTarget.Session coord) "Investigate privately.")
                    let! _ = observePost client channel "@worker Investigate."

                    use store = Store.Open(Config.storeDirectory directory)

                    let history () =
                        store.Path(SessionId coord) |> List.map _.body

                    if earlyReply then
                        releaseWorker.SetResult()
                        let! _ = observePost client channel "worker findings"

                        Expect.isFalse
                            (history ()
                             |> List.exists (function
                                 | MessageBody.Result _ -> true
                                 | _ -> false))
                            "the worker replied while the coordinator's tool batch was still in flight"

                        releaseSibling.SetResult()
                    else
                        do!
                            waitUntil
                                (TimeSpan.FromSeconds 8.)
                                (fun token ->
                                    task {
                                        let! found = client.ChannelWithToken(ChannelRequest.Get channel, token)

                                        let coord =
                                            actor
                                                "coord"
                                                (match found with
                                                 | ChannelReply.Found row -> row
                                                 | _ -> failtest "No board")

                                        return coord.state = Some SessionRunState.Idle
                                    })
                                "coordinator parked before the worker finishes"

                        match history () |> List.rev with
                        | MessageBody.Result("post", TaskReply.Finished(Outcome.Returned _)) :: MessageBody.Assistant turn :: _ ->
                            Expect.isEmpty turn.parts "the first coordinator turn produced no user text"
                        | _ -> failtest "expected an assistant tool call and its paired result"

                        releaseWorker.SetResult()

                    let! _ =
                        client.Wait(
                            (function
                            | Notification.Delta(id, _, false, "Final synthesis for the user.") when id = coord ->
                                Some()
                            | _ -> None),
                            "final answer streamed to the private Session"
                        )

                    let! final =
                        client.Wait(
                            (function
                            | Notification.Message message when message.session = coord ->
                                match message.body with
                                | MessageContent.Assistant(_, _, []) -> Some message
                                | _ -> None
                            | _ -> None),
                            "final answer was stored privately"
                        )

                    let! _ =
                        client.Wait(
                            (function
                            | Notification.Session row when
                                row.session = coord
                                && row.head = Some final.id
                                && row.state = SessionRunState.Idle
                                ->
                                Some()
                            | _ -> None),
                            "coordinator's return turn settled"
                        )

                    let coords =
                        requests
                        |> Seq.filter (fun request -> request.settings.model = "coord")
                        |> List.ofSeq

                    Expect.hasLength coords 2 "one frontstage tool turn and one return wake"

                    let tools = coords.Head.tools |> List.map _.name
                    Expect.contains tools "channel_read" "root catalog includes the read tool"

                    Expect.stringContains
                        coords.Head.instructions
                        "Use channel_read"
                        "enabled tools receive their instructions"

                    Expect.isFalse
                        ((requests |> Seq.find (fun request -> request.settings.model = "worker"))
                            .instructions.Contains
                            "Use channel_read")
                        "instructions are scoped to enabled tools"

                    match List.rev coords[1].messages |> List.map _.body with
                    | MessageBody.Input _ :: tail ->
                        Expect.isTrue
                            (tail
                             |> List.exists (function
                                 | MessageBody.Result("post", TaskReply.Finished(Outcome.Returned _)) -> true
                                 | _ -> false))
                            "the return wake follows settled tool results"
                    | _ -> failtest "expected the isolated return wake"

                    let! timeline = client.History channel

                    Expect.equal
                        (timeline |> List.map _.content)
                        [ "@worker Investigate."; "worker findings" ]
                        "only the request and work are backstage"

                    Expect.isFalse
                        (client.Received
                         |> List.exists (function
                             | Notification.ChannelDelta(_, id, _, _) when id = coord -> true
                             | _ -> false))
                        "private synthesis never streams backstage"
                }))

    testList
        "coordinator frontstage and backstage/e2e"
        [ testCaseTask "waiting send parks frontstage until an isolated worker reply" (fun () -> exercise false)
          testCaseTask "a worker reply queued before tool settlement wakes the yielded coordinator" (fun () ->
              exercise true) ]

let private groupTests =
    testList
        "channel routing/e2e"
        [ testCaseTask "group mentions, mute, Force Talk, channel switching and backup keep independent facts"
          <| fun () ->
              withDirectory "group-" (fun root ->
                  task {
                      let directory = Path.Combine(root, "host")
                      let archived = Path.Combine(root, "backup")
                      let restored = Path.Combine(root, "restored")
                      let requests = ConcurrentQueue<ModelRequest>()

                      let responder request emit _ =
                          requests.Enqueue request
                          let text = request.settings.model + "-reply-" + string<int> requests.Count
                          emit false text
                          Task.FromResult(reply request text [])

                      let! first, second, rootId =
                          withHost directory responder (fun connect ->
                              task {
                                  use! client = connect ()
                                  do! client.Save(profile "alpha" "Alpha")
                                  do! client.Save(profile "beta" "Beta")

                                  let! made =
                                      client.Channel(
                                          ChannelRequest.Create(
                                              ChannelKind.Group,
                                              "First",
                                              6,
                                              [ ChannelMemberSpec.Human "user"
                                                profileMember "alpha" root
                                                profileMember "beta" root ],
                                              None
                                          )
                                      )

                                  let first = created made
                                  let id = first.channel_id
                                  let underlying = (actor "alpha" first).actor_id
                                  let beta = (actor "beta" first).actor_id
                                  do! subscribe client (Some id)

                                  let! _ = posted client id "public info only"
                                  let! _ = posted client id "please @ALPHA"
                                  let! _ = observePost client id "alpha-reply-1"

                                  Expect.equal
                                      (requests.ToArray() |> Array.map _.settings.model |> Array.toList)
                                      [ "alpha" ]
                                      "plain post and unrelated member stay silent"

                                  let firstInput = requests.ToArray()[0] |> lastInput
                                  Expect.stringContains firstInput "@alpha (session)" "members included"

                                  Expect.stringContains
                                      firstInput
                                      "public info only"
                                      "includes unread facts preceding the mention"

                                  Expect.stringContains firstInput "please @ALPHA" "includes the mention"

                                  let! _ = client.Channel(ChannelRequest.SetMuted(id, "beta", true))
                                  let! _ = posted client id "@all second request"
                                  let! _ = observePost client id "alpha-reply-2"

                                  Expect.isFalse
                                      ((requests.ToArray()[1] |> lastInput).Contains "public info only")
                                      "old facts do not replay"

                                  let! refused =
                                      client.Ask(Request.Channel("muted-trigger", ChannelRequest.Trigger(id, "beta")))

                                  match refused with
                                  | Notification.Problem _ -> ()
                                  | other -> failtestf "Muted trigger should be refused: %A" other

                                  let! _ = client.Channel(ChannelRequest.SetMuted(id, "beta", false))
                                  let! _ = client.Channel(ChannelRequest.Trigger(id, "beta"))
                                  let! _ = observePost client id "beta-reply-3"
                                  let! _ = posted client id "@all now everyone"

                                  do!
                                      eventually 8. "both agents received the human @all" (fun () ->
                                          requests.ToArray()
                                          |> Array.filter (fun request ->
                                              (lastInput request).Contains "now everyone")
                                          |> Array.length = 2)

                                  let! second =
                                      client.Channel(
                                          ChannelRequest.Create(
                                              ChannelKind.Group,
                                              "Second",
                                              5,
                                              [ ChannelMemberSpec.Human "user"
                                                ChannelMemberSpec.Session(underlying, Some "alpha") ],
                                              None
                                          )
                                      )

                                  let second = created second
                                  do! subscribe client (Some second.channel_id)
                                  let! _ = posted client second.channel_id "@alpha switch here"

                                  let! _ =
                                      client.Wait(
                                          (function
                                          | Notification.ChannelMessage(channel, Some session, _, message) when
                                              channel = second.channel_id && session = underlying
                                              ->
                                              Some message
                                          | _ -> None),
                                          "answer in second channel"
                                      )

                                  let switched =
                                      requests.ToArray()
                                      |> Array.find (fun request -> (lastInput request).Contains "switch here")

                                  Expect.isFalse
                                      ((lastInput switched).Contains "public info only")
                                      "unread facts are scoped to one channel"

                                  Expect.exists
                                      switched.messages
                                      (fun message ->
                                          match message.body with
                                          | MessageBody.Input(_, parts) ->
                                              (BackendProjection.textOf parts).Contains "please @ALPHA"
                                          | _ -> false)
                                      "the root keeps earlier channel memories"

                                  let! current = client.Channel(ChannelRequest.Get id)
                                  let current = found current
                                  Expect.isGreaterThan (actor "alpha" current).last_seen_seq 0L "cursor committed"

                                  Expect.isGreaterThanOrEqual
                                      current.latest_seq
                                      (actor "alpha" current).last_seen_seq
                                      "cursor is in bounds"

                                  let! _ = client.Channel(ChannelRequest.Delete second.channel_id)

                                  let! stillThere =
                                      client.Ask(
                                          Request.Sessions(
                                              "kept",
                                              { SessionsQuery.empty with
                                                  session_id = Some underlying }
                                          )
                                      )

                                  match stillThere with
                                  | Notification.Sessions(_, page) ->
                                      Expect.hasLength page.entries 1 "channel deletion preserves Session"
                                  | other -> failtestf "Expected Session listing, got %A" other

                                  let! deleted = client.Ask(Request.DeleteSession("remove-beta", beta, true))
                                  Expect.equal deleted (Notification.Deleted("remove-beta", beta, 1)) "deletes root"
                                  let! cleaned = client.Channel(ChannelRequest.Get id)

                                  Expect.isFalse
                                      ((found cleaned).members |> List.exists (fun member_ -> member_.actor_id = beta))
                                      "deletion cleans channel memberships"

                                  let! liveSessions =
                                      client.Ask(
                                          Request.Sessions(
                                              "kept-profile",
                                              { SessionsQuery.empty with
                                                  session_id = Some underlying }
                                          )
                                      )

                                  match liveSessions with
                                  | Notification.Sessions(_, page) ->
                                      Expect.equal
                                          (List.exactlyOne page.entries).snapshot.profile
                                          (Some "alpha")
                                          "profile binding"
                                  | other -> failtestf "Expected Session listing, got %A" other

                                  return id, second.channel_id, underlying
                              })

                      Maintenance.backup directory archived |> ok
                      Maintenance.restore restored archived |> ok

                      do!
                          withHost restored responder (fun connect ->
                              task {
                                  use! client = connect ()
                                  let! historical = client.History first

                                  Expect.exists
                                      historical
                                      (fun message -> message.content = "public info only")
                                      "channel messages survived backup"

                                  let! reloaded = client.Channel(ChannelRequest.Get first)

                                  Expect.isGreaterThan
                                      (actor "alpha" (found reloaded)).last_seen_seq
                                      0L
                                      "persisted unread cursor"

                                  let! gone = client.Ask(Request.Channel("deleted", ChannelRequest.Get second))

                                  match gone with
                                  | Notification.Problem _ -> ()
                                  | other -> failtestf "Deleted channel should stay absent: %A" other

                                  let! _ = client.Ask(Request.Control("close-alpha", ControlRequest.Close rootId))
                                  let! cleaned = client.Channel(ChannelRequest.Get first)

                                  Expect.isFalse
                                      ((found cleaned).members
                                       |> List.exists (fun member_ -> member_.actor_id = rootId))
                                      "closing cleans membership"
                              })
                  })
          testCaseTask "channel deltas stay scoped and a queued private input waits through public approval"
          <| fun () ->
              withDirectory "channel-privacy-" (fun root ->
                  let requests = ConcurrentQueue<ModelRequest>()

                  let responder request emit _ =
                      requests.Enqueue request
                      emit true "invisible-reasoning"
                      let input = lastInput request

                      let text, calls =
                          if input.StartsWith("Channel ", StringComparison.Ordinal) then
                              "",
                              [ { id = "ask"
                                  name = "ask_user"
                                  arguments = """{"question":"private-question-detail","options":["Yes"]}""" } ]
                          elif input = "PRIVATE INPUT" then
                              "PRIVATE RESPONSE", []
                          elif input = "" then
                              "public answer", []
                          else
                              "ready", []

                      if text <> "" then
                          emit false text

                      Task.FromResult(reply request text calls)

                  withHost (Path.Combine(root, "host")) responder (fun connect ->
                      task {
                          use! first = connect ()
                          use! second = connect ()
                          use! other = connect ()

                          do!
                              first.Save(
                                  { profile "role" "literal profile" with
                                      raw_prompt = Some true
                                      tools = Some [ "ask_user" ] }
                              )

                          let setup =
                              { SessionSetup.empty with
                                  workdir = Some root
                                  profile = Some "role"
                                  instructions = Some "literal override\r\n" }

                          let! initialized =
                              first.Ask(mkRequest (MessageTarget.Selector("direct", setup)) "initialize")

                          let id = accepted initialized

                          let! made =
                              first.Channel(
                                  ChannelRequest.Create(
                                      ChannelKind.Group,
                                      "Scoped",
                                      6,
                                      [ ChannelMemberSpec.Human "user"; ChannelMemberSpec.Session(id, Some "agent") ],
                                      None
                                  )
                              )

                          let channel = (created made).channel_id

                          let! otherMade =
                              other.Channel(
                                  ChannelRequest.Create(
                                      ChannelKind.Group,
                                      "Other",
                                      6,
                                      [ ChannelMemberSpec.Session(id, Some "agent") ],
                                      None
                                  )
                              )

                          do! subscribe first (Some channel)
                          do! subscribe second (Some channel)
                          do! subscribe other (Some (created otherMade).channel_id)

                          let! _ = second.Ask(Request.Subscribe("private-details", Some id))
                          let! _ = posted first channel "@agent public request"

                          let! prompt =
                              first.Wait(
                                  (function
                                  | Notification.ChannelUpdated snapshot when snapshot.channel_id = channel ->
                                      (actor "agent" snapshot).question
                                  | _ -> None),
                                  "channel displays a pending question"
                              )

                          Expect.equal prompt.text "private-question-detail" "channel shows its actual question"
                          Expect.equal prompt.options [ "Yes" ] "channel keeps its answer choices"

                          let! otherSnapshot = other.Channel(ChannelRequest.Get((created otherMade).channel_id))

                          Expect.isNone (actor "agent" (found otherSnapshot)).question "another room cannot see it"

                          let! queued = second.Ask(mkRequest (MessageTarget.Session id) "PRIVATE INPUT")
                          Expect.equal (accepted queued) id "private input persists while channel awaits approval"

                          Expect.isFalse
                              (requests |> Seq.exists (fun request -> lastInput request = "PRIVATE INPUT"))
                              "private input waits"

                          let! answered = second.Ask(Request.Answer("answer-public", id, prompt.id, "Yes"))
                          Expect.equal (accepted answered) id "existing answer request forwards approval"

                          let! _ = observePost first channel "public answer"
                          let! _ = observePost second channel "public answer"

                          let! _ =
                              first.Wait(
                                  (function
                                  | Notification.ChannelDelta(ch, session, "agent", "public answer") when
                                      ch = channel && session = id
                                      ->
                                      Some()
                                  | _ -> None),
                                  "scoped text delta"
                              )

                          let! _ =
                              second.Wait(
                                  (function
                                  | Notification.Delta(session, _, false, "PRIVATE RESPONSE") when session = id ->
                                      Some()
                                  | _ -> None),
                                  "private Session subscription remains active"
                              )

                          let! timeline = first.History channel

                          Expect.equal
                              (List.map _.content timeline)
                              [ "@agent public request"; "public answer" ]
                              "only public text is persisted"

                          for client in [ first; second ] do
                              Expect.isFalse
                                  (client.Received
                                   |> List.exists (function
                                       | Notification.ChannelDelta(_, _, _, contents) ->
                                           contents = "PRIVATE RESPONSE" || contents = "invisible-reasoning"
                                       | _ -> false))
                                  "private and reasoning deltas stay out of the channel"

                          Expect.isFalse
                              (other.Received
                               |> List.exists (function
                                   | Notification.ChannelDelta(ch, _, _, _)
                                   | Notification.ChannelMessage(ch, _, _, _) -> ch = channel
                                   | _ -> false))
                              "other channel subscriber receives no scoped details"

                          let publicContinuation =
                              requests
                              |> Seq.find (fun request ->
                                  request.messages
                                  |> List.tryLast
                                  |> Option.exists (fun message ->
                                      match message.body with
                                      | MessageBody.Result("ask", _) -> true
                                      | _ -> false))

                          Expect.isFalse
                              (publicContinuation.messages
                               |> List.exists (fun message ->
                                   match message.body with
                                   | MessageBody.Input(_, parts) -> BackendProjection.textOf parts = "PRIVATE INPUT"
                                   | _ -> false))
                              "private input was absent from public model continuation"

                          Expect.equal
                              publicContinuation.instructions
                              "literal override\r\n"
                              "request prompt overrides its raw profile"

                          Expect.equal
                              (publicContinuation.tools |> List.map (fun spec -> spec.name))
                              [ "ask_user" ]
                              "profile whitelist controls the actual model tools"

                          do! subscribe second None
                          let! _ = posted first channel "visible after unsubscribe"
                          let! _ = second.Channel(ChannelRequest.Get channel)

                          Expect.isFalse
                              (second.Received
                               |> List.exists (function
                                   | Notification.ChannelMessage(_, _, _, message) ->
                                       message.content = "visible after unsubscribe"
                                   | _ -> false))
                              "unsubscribing takes effect before subsequent messages"
                      }))
          testCaseTask "background tools and child completions queued in a channel turn resume privately"
          <| fun () ->
              withDirectory "channel-background-" (fun root ->
                  let publicStarted =
                      TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                  let finishPrivateWork =
                      TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                  let finishPublic =
                      TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                  let requests = ConcurrentQueue<ModelRequest>()

                  let tool =
                      { spec =
                          { name = "background_fixture"
                            description = "A background tool for the test."
                            schema = "{}" }
                        kind = ToolKind.Harness
                        source = ToolSource.Local "fixture"
                        target = fun _ _ -> Ok Target.Nothing
                        inlineWait = fun _ -> TimeSpan.Zero
                        run =
                          fun _ _ token ->
                              task {
                                  do! finishPrivateWork.Task.WaitAsync token
                                  return Outcome.Returned [ Part.Text "background-only result" ]
                              } }

                  let responder request emit (token: CancellationToken) =
                      task {
                          requests.Enqueue request

                          let complete text =
                              emit false text
                              reply request text []

                          match (List.last request.messages).body with
                          | MessageBody.Input(Source.User, _) when
                              (lastInput request).StartsWith("Channel ", StringComparison.Ordinal)
                              ->
                              return
                                  reply
                                      request
                                      ""
                                      [ { id = "tool"
                                          name = "background_fixture"
                                          arguments = "{}" }
                                        { id = "child"
                                          name = "agent"
                                          arguments = """{"prompt":"private child assignment"}""" } ]
                          | MessageBody.Input(Source.Agent _, _) when lastInput request = "private child assignment" ->
                              do! finishPrivateWork.Task.WaitAsync token
                              return complete "private child result"
                          | MessageBody.Input(Source.User, _) when lastInput request = "follow-up child" ->
                              return complete "private child follow-up result"
                          | MessageBody.Result _ ->
                              publicStarted.TrySetResult() |> ignore
                              do! finishPublic.Task.WaitAsync token
                              return complete "public final answer"
                          | MessageBody.Input((Source.Task _ | Source.Agent _), _) ->
                              return complete "private continuation answer"
                          | _ -> return reply request "ready" []
                      }

                  let directory = Path.Combine(root, "host")

                  withHostTools directory [ tool ] responder (fun connect ->
                      task {
                          use! client = connect ()

                          let setup =
                              { SessionSetup.empty with
                                  workdir = Some root
                                  raw_prompt = Some false
                                  instructions = Some "additive fixture instructions"
                                  tools = Some [ "agent"; "background_fixture" ] }

                          let! started = client.Ask(mkRequest (MessageTarget.Selector("agent", setup)) "initialize")
                          let id = accepted started
                          let rootId = SessionId id

                          let! made =
                              client.Channel(
                                  ChannelRequest.Create(
                                      ChannelKind.Group,
                                      "Background work",
                                      6,
                                      [ ChannelMemberSpec.Human "user"; ChannelMemberSpec.Session(id, Some "agent") ],
                                      None
                                  )
                              )

                          let ch = (created made).channel_id
                          do! subscribe client (Some ch)
                          let! _ = client.Ask(Request.Subscribe("watch-private", Some id))
                          let! _ = posted client ch "@agent start background work"
                          do! publicStarted.Task.WaitAsync(TimeSpan.FromSeconds 8.)

                          let initial = requests |> Seq.find (fun request -> lastInput request = "initialize")

                          Expect.stringStarts
                              initial.instructions
                              "You are Galatea"
                              "raw_prompt false keeps the persona"

                          Expect.stringContains
                              initial.instructions
                              "Session instructions:\nadditive fixture instructions"
                              "ordinary settings remain additive"

                          use channelStore = ChannelStore.Open(Config.storeDirectory directory)
                          Expect.isNone (channelStore.Profile id) "raw_prompt false alone creates no profile binding"
                          use store = Store.Open(Config.storeDirectory directory)

                          let queued predicate =
                              store.Log rootId
                              |> List.filter (fun row ->
                                  row.queued
                                  && (match row.message.body with
                                      | MessageBody.Input(source, _) -> predicate source
                                      | _ -> false))

                          finishPrivateWork.SetResult()

                          do!
                              eventually
                                  8.
                                  "background tool and child task finished before the public turn"
                                  (fun () ->
                                      queued (function
                                          | Source.Task _ -> true
                                          | _ -> false)
                                      |> List.length = 2)

                          let (SessionId child) = (store.DirectChildren rootId |> List.exactlyOne).id
                          let! follow = client.Ask(mkRequest (MessageTarget.Session child) "follow-up child")
                          Expect.equal (accepted follow) child "child follow-up was admitted privately"

                          do!
                              eventually
                                  8.
                                  "child follow-up reported to parent before the public turn ends"
                                  (fun () ->
                                      queued (function
                                          | Source.Agent _ -> true
                                          | _ -> false)
                                      |> List.length = 1)

                          finishPublic.SetResult()
                          let! _ = observePost client ch "public final answer"

                          let! _ =
                              client.Wait(
                                  (function
                                  | Notification.Delta(session, _, false, "private continuation answer") when
                                      session = id
                                      ->
                                      Some()
                                  | _ -> None),
                                  "private continuation streamed to its Session"
                              )

                          do!
                              eventually 8. "private continuation finished" (fun () ->
                                  store.Head rootId
                                  |> Option.exists (fun message ->
                                      match message.body with
                                      | MessageBody.Assistant turn ->
                                          BackendProjection.textOf turn.parts = "private continuation answer"
                                      | _ -> false))

                          let! timeline = client.History ch

                          Expect.equal
                              (timeline |> List.map _.content)
                              [ "@agent start background work"; "public final answer" ]
                              "private work does not overwrite or add to the channel reply"

                          let deltas =
                              client.Received
                              |> List.choose (function
                                  | Notification.ChannelDelta(channel, _, _, text) when channel = ch -> Some text
                                  | _ -> None)

                          Expect.equal deltas [ "public final answer" ] "no private content streamed in the channel"
                      }))
          testCaseTask "Agent DMs reuse one channel and their shared TTL stops the exchange"
          <| fun () ->
              withDirectory "channel-relay-" (fun root ->
                  let requests = ConcurrentQueue<ModelRequest>()

                  let responder request emit _ =
                      requests.Enqueue request
                      let input = lastInput request
                      let own = request.settings.model
                      let target = if own = "alpha" then "@beta" else "@alpha"

                      let text, calls =
                          if input = "start relay" || input.StartsWith("Channel ", StringComparison.Ordinal) then
                              "",
                              [ { id = "post"
                                  name = "channel_send"
                                  arguments =
                                    HostJson.serialize (Map [ "target", target; "message", "from " + own + " @all" ]) } ]
                          else
                              "private continuation " + own, []

                      if text <> "" then
                          emit false text

                      Task.FromResult(reply request text calls)

                  withHost (Path.Combine(root, "host")) responder (fun connect ->
                      task {
                          use! client = connect ()

                          for name in [ "alpha"; "beta" ] do
                              do!
                                  client.Save(
                                      { profile name name with
                                          tools = Some [ "channel_send" ] }
                                  )

                          let setup name =
                              { SessionSetup.empty with
                                  workdir = Some root
                                  profile = Some name }

                          let! beta = client.Ask(mkRequest (MessageTarget.Selector("beta", setup "beta")) "ready")
                          let beta = accepted beta

                          let! alpha =
                              client.Ask(mkRequest (MessageTarget.Selector("alpha", setup "alpha")) "start relay")

                          let alpha = accepted alpha

                          let mutable dm = ""
                          let mutable timeline = []

                          try
                              do!
                                  waitUntil
                                      (TimeSpan.FromSeconds 10.)
                                      (fun token ->
                                          task {
                                              match!
                                                  client.ChannelWithToken(ChannelRequest.List(None, 16), token)
                                              with
                                              | ChannelReply.Listed([ snapshot ], None) ->
                                                  dm <- snapshot.channel_id
                                                  let! history = client.History dm
                                                  timeline <- history
                                                  return timeline.Length >= 8
                                              | ChannelReply.Listed([], None) -> return false
                                              | other -> return failtestf "Expected one reused DM, got %A" other
                                          })
                                      "TTL-limited DM cascade settles"
                          with :? Expecto.AssertException ->
                              let attempts =
                                  requests
                                  |> Seq.map (fun request ->
                                      request.settings.model, request.messages |> List.tryLast |> Option.map _.body)
                                  |> Seq.toList

                              failtestf "DM routing did not settle. Timeline: %A. Model inputs: %A." timeline attempts

                          let! row = client.Channel(ChannelRequest.Get dm)
                          let snapshot = found row
                          Expect.equal snapshot.kind ChannelKind.Dm "private actor pair uses a DM"

                          Expect.equal
                              (snapshot.members |> List.map _.actor_id |> Set.ofList)
                              (set [ alpha; beta ])
                              "only the two agents"

                          let! _ = client.Ask(Request.Subscribe("relay-final-session", Some alpha))

                          let! _ =
                              client.Wait(
                                  (function
                                  | Notification.Session row when
                                      row.session = alpha
                                      && row.state = SessionRunState.Idle
                                      && (requests
                                          |> Seq.filter (fun r ->
                                              (lastInput r).StartsWith("Channel ", StringComparison.Ordinal))
                                          |> Seq.length) = 6
                                      ->
                                      Some row
                                  | _ -> None),
                                  "last admitted relay settles"
                              )

                          let! final = client.History dm
                          let system = final |> List.filter (fun m -> m.sender_kind = ChannelActorKind.System)
                          Expect.hasLength system 1 "one TTL exhaustion notice"

                          Expect.stringContains
                              (List.exactlyOne system).content
                              "TTL limit"
                              "notice explains the stop"

                          let posts = final |> List.filter (fun m -> m.sender_kind = ChannelActorKind.Session)
                          Expect.hasLength posts 7 "one initial post and six automatic wakes"

                          Expect.all
                              posts
                              (fun m -> m.content.StartsWith("from ", StringComparison.Ordinal))
                              "explicit tool delivery suppresses final assistant duplicates"

                          Expect.equal (List.map _.seq final) (List.map _.seq final |> List.sort) "monotonic timeline"
                      }))
          testCaseTask "child delegation stays private and child models never get channel_send"
          <| fun () ->
              withDirectory "channel-children-" (fun root ->
                  let seen = ConcurrentQueue<ModelRequest>()
                  let directory = Path.Combine(root, "host")
                  File.WriteAllText(Path.Combine(root, "AGENTS.md"), "workspace test guidance")

                  let responder request _ _ =
                      seen.Enqueue request
                      let input = lastInput request

                      let text, calls =
                          if input.StartsWith("Channel ", StringComparison.Ordinal) then
                              "",
                              [ { id = "delegate"
                                  name = "agent"
                                  arguments = """{"prompt":"private child assignment"}""" } ]
                          elif input = "private child assignment" then
                              "private child result", []
                          else
                              "public " + request.settings.model, []

                      Task.FromResult(reply request text calls)

                  withHost directory responder (fun connect ->
                      task {
                          use! client = connect ()

                          let memory = AgentInstructions.memoryPath directory root
                          Directory.CreateDirectory(Path.GetDirectoryName memory |> nonNull) |> ignore
                          File.WriteAllText(memory, "workspace test memory")
                          File.WriteAllText(Path.Combine(directory, "AGENTS.md"), "global test guidance")

                          for name in [ "alpha"; "beta" ] do
                              do!
                                  client.Save(
                                      { profile name name with
                                          raw_prompt = Some(name = "beta")
                                          tools = Some [ "agent"; "channel_send" ] }
                                  )

                          let! createdReply =
                              client.Channel(
                                  ChannelRequest.Create(
                                      ChannelKind.Group,
                                      "Children",
                                      6,
                                      [ ChannelMemberSpec.Human "user"
                                        profileMember "alpha" root
                                        profileMember "beta" root ],
                                      None
                                  )
                              )

                          let snapshot = created createdReply
                          do! subscribe client (Some snapshot.channel_id)
                          let! _ = posted client snapshot.channel_id "@all delegate"
                          let! _ = observePost client snapshot.channel_id "public alpha"
                          let! _ = observePost client snapshot.channel_id "public beta"

                          do!
                              eventually 8. "two private child model calls" (fun () ->
                                  seen
                                  |> Seq.filter (fun r -> lastInput r = "private child assignment")
                                  |> Seq.length = 2)

                          let children =
                              seen
                              |> Seq.filter (fun r -> lastInput r = "private child assignment")
                              |> Seq.toList

                          Expect.equal
                              (children |> List.map _.settings.model |> Set.ofList)
                              (set [ "alpha"; "beta" ])
                              "each root independently delegates"

                          Expect.all
                              children
                              (fun request ->
                                  request.tools |> List.exists (fun spec -> spec.name = "channel_send") |> not)
                              "child models never see channel_send"

                          let custom = children |> List.find (fun request -> request.settings.model = "alpha")
                          Expect.stringStarts custom.instructions "alpha" "child inherits the custom persona"
                          Expect.isFalse (custom.instructions.Contains "You are Galatea") "one persona"

                          Expect.stringContains
                              custom.instructions
                              "workspace test guidance"
                              "non-raw workspace guidance"

                          Expect.stringContains custom.instructions "global test guidance" "non-raw global guidance"
                          Expect.stringContains custom.instructions "workspace test memory" "non-raw project memory"

                          let raw = children |> List.find (fun request -> request.settings.model = "beta")
                          Expect.equal raw.instructions "beta" "raw child gets exactly the inherited prompt"

                          let! messages = client.History snapshot.channel_id
                          Expect.hasLength messages 3 "human post and each root's final"

                          Expect.all
                              messages
                              (fun message -> not (message.content.Contains "private child"))
                              "no private delegation details"
                      })) ]

let private terminalTests =
    testList
        "terminal/e2e"
        [ testCaseTask "the terminal posts to a real channel, renders a public stream and approves a member tool inline"
          <| fun () ->
              withDirectory "channel-client-" (fun root ->
                  let directory = Path.Combine(root, "host")

                  let continueTurn =
                      TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                  let toolRuns = ConcurrentQueue<string>()

                  let adapter: ToolAdapter =
                      { spec =
                          { name = "review"
                            description = "Record a review"
                            schema = """{"type":"object"}""" }
                        source = ToolSource.Local "Fixture"
                        kind = ToolKind.External
                        inlineWait = fun _ -> TimeSpan.FromSeconds 1.
                        target = fun _ arguments -> Ok(Target.Command(CommandScope.OfflineSandbox, arguments))
                        run =
                          fun _ args _ ->
                              toolRuns.Enqueue args
                              Task.FromResult(Outcome.Returned [ Part.Text "review recorded" ]) }

                  let model request emit (cancellation: CancellationToken) =
                      task {
                          emit true "private scratchpad"

                          if (lastInput request).StartsWith("Channel ", StringComparison.Ordinal) then
                              emit false "Review in progress"
                              do! continueTurn.Task.WaitAsync(cancellation)

                              return
                                  reply
                                      request
                                      "Review in progress"
                                      [ { id = "review"
                                          name = "review"
                                          arguments = """{"note":"review document"}""" } ]
                          else
                              emit false "Review complete"
                              return reply request "Review complete" []
                      }

                  withHostTools directory [ adapter ] model (fun connect ->
                      task {
                          use! setup = connect ()

                          do!
                              setup.Save
                                  { profile "reviewer" "Review changes." with
                                      tools = Some [ "review" ] }

                          let! made =
                              setup.Channel(
                                  ChannelRequest.Create(
                                      ChannelKind.Group,
                                      "Review room",
                                      6,
                                      [ ChannelMemberSpec.Human "me"; profileMember "reviewer" root ],
                                      None
                                  )
                              )

                          let channel = (created made).channel_id

                          use stop = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                          let token = stop.Token
                          let! connected = SocketClientConnection.AttachRunning(directory, token)
                          let terminal = TestPresentation(100, 36)

                          let running =
                              TerminalClient.runWith
                                  terminal.Device
                                  terminal.Attach
                                  (fun _ -> Ok())
                                  root
                                  "main"
                                  (ok connected)
                                  token

                          do!
                              (withAsyncCleanup

                                  (fun () ->
                                      task {
                                          do! terminal.WaitFor("❯ ", token)
                                          terminal.Push "/channels\r"
                                          do! terminal.WaitFor("Review room · group", token)
                                          do! terminal.TabToMetric("channels:list", token)
                                          terminal.Push "\r"
                                          do! terminal.WaitFor("#Review room", token)
                                          do! terminal.WaitForFocusedRegion("composer", token)
                                          terminal.Push "@"
                                          do! terminal.WaitFor("Members", token)
                                          do! terminal.WaitFor("@reviewer", token)
                                          terminal.Push "reviewer"
                                          do! terminal.WaitFor("@reviewer", token)
                                          terminal.Push "\t"
                                          do! terminal.WaitForAbsent("References ·", token)
                                          terminal.Push "review document\r"

                                          do! terminal.WaitFor("Review in progress", token)
                                          let! before = setup.History channel

                                          Expect.sequenceEqual
                                              (List.map (fun (message: ChannelMessage) -> message.content) before)
                                              [ "@reviewer review document" ]
                                              "only the human post is committed while the delta renders"

                                          Expect.isFalse
                                              (terminal.ScreenContains "private scratchpad")
                                              "reasoning stays in the member Session"

                                          continueTurn.TrySetResult() |> ignore
                                          do! terminal.WaitFor("✦ Approval required", token)
                                          do! terminal.WaitFor("review document", token)
                                          Expect.isEmpty toolRuns "permission prompt does not run the adapter"

                                          do! terminal.TabToMetric("question:list", token)
                                          terminal.Push "\u001b[B\r"
                                          do! terminal.WaitFor("Review complete", token)
                                          let! finished = setup.History channel

                                          Expect.sequenceEqual
                                              (List.map (fun (message: ChannelMessage) -> message.content) finished)
                                              [ "@reviewer review document"; "Review complete" ]
                                              "only the final public reply settles"

                                          Expect.sequenceEqual
                                              toolRuns
                                              [ """{"note":"review document"}""" ]
                                              "inline approval ran the expected tool once"
                                      })

                                  (fun () ->
                                      task {
                                          stop.Cancel()
                                          do! running
                                      }))
                      })) ]

let tests =
    testList
        "collaboration"
        [ profileTests
          wireTests
          targetTests
          turnStateTests
          drainTests
          routerTests
          coordinatorTests
          channelStoreTests
          channelToolTests
          groupTests
          coordinatorRoundTrips
          terminalTests
          profileServiceTests ]
