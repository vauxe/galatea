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
          context_only = false }

let private profileTests =
    testList
        "profiles/unit"
        [ testCase "YAML CRUD preserves exact Markdown and hot-reads external edits"
          <| fun () ->
              withDirectorySync "roles-" (fun root ->
                  let first = profile "editor" " \r\n# 编辑\n\n---\n"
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
                              ChannelMemberSpec.Profile("ed", "/work", None, None, Some "m", Some "high") ]
                        )
                    )
                    Request.Channel("g", ChannelRequest.Get "one")
                    Request.Channel("u", ChannelRequest.Update("one", None, Some 2, Some true))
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
                      [ ChannelRequest.Create(ChannelKind.Group, "Room", 1, [ member_ ])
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
                  "channel deltas have no reasoning field" ]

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
                    archived = false
                    created_at = 0L
                    updated_at = 0L
                    latest_seq = 0L
                    members = [ member_ "alpha"; member_ "beta"; { member_ "gamma" with muted = true } ] }

              let targets kind sender text =
                  let message: ChannelMessage =
                      { channel_id = row.channel_id
                        seq = 1L
                        id = "message"
                        sender_kind = kind
                        sender_id = sender
                        session_id = None
                        handle = "sender"
                        content = text
                        mentions = ChannelRouting.mentions text
                        created_at = 0L }

                  ChannelRouting.targets row message |> List.map _.handle

              Expect.equal (targets ChannelActorKind.Session "alpha-id" "@all") [] "agents cannot broadcast"

              Expect.equal
                  (targets ChannelActorKind.Session "alpha-id" "@all @BETA @gamma @alpha")
                  [ "beta" ]
                  "explicit target matches regardless of case, excluding self and muted members"

              Expect.equal (targets ChannelActorKind.Human "user" "@all") [ "alpha"; "beta" ] "human all respects mute"
              Expect.equal (ChannelRouting.mentions "me@beta.test @@beta (@BETA) @beta") [ "beta" ] "mention boundaries" ]

type private RoutingFixture(directory, sessions: string list) =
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

                    states[session] <-
                        { idle with
                            state = SessionRunState.Running
                            stepping = true
                            isolatedInput = Some receipt }

                    starts.Enqueue(session, receipt, input)
                    Ok receipt
          status =
            fun session ->
                match states.TryGetValue session with
                | true, status -> Some status
                | _ -> None }

    let router =
        new ChannelRouter(
            store,
            gate,
            driver,
            notices.Enqueue,
            (fun session -> if states.ContainsKey session then Some session else None),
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

    member this.Release session =
        lock gate (fun () ->
            this.SetIdle session
            this.Event session ChannelMemberEvent.StateChanged)

    member _.Request request =
        router.Request(
            request,
            (function
            | ChannelMemberSpec.Human handle ->
                Ok(ExistingMember(ChannelRouting.memberOf ChannelActorKind.Human handle handle))
            | ChannelMemberSpec.Session(id, handle) ->
                Ok(ExistingMember(ChannelRouting.memberOf ChannelActorKind.Session id (defaultArg handle id)))
            | ChannelMemberSpec.Profile _ -> failtest "unexpected profile in routing fixture")
        )
        |> ok

    member _.Timeline channel = store.History(channel, 0L, 16)

    interface IDisposable with
        member _.Dispose() =
            (router :> IDisposable).Dispose()
            (store :> IDisposable).Dispose()

let private routerTests =
    let session id =
        ChannelRouting.memberOf ChannelActorKind.Session id id

    let human handle =
        ChannelRouting.memberOf ChannelActorKind.Human handle handle

    let create (f: RoutingFixture) kind title ttl members =
        (f.Store.Create(kind, title, ttl, members)).channel_id

    let post (f: RoutingFixture) ch text =
        f.Request(ChannelRequest.Post(ch, None, text)) |> ignore

    let trigger (f: RoutingFixture) ch handle =
        f.Request(ChannelRequest.Trigger(ch, handle)) |> ignore

    let waitForStarts (f: RoutingFixture) count =
        eventually 4. "channel turn admission" (fun () -> f.Starts.Length = count)

    testList
        "channel worker/integration"
        [ testCaseTask "busy admission retries the queue head and later skips covered mentions"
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
                          [ ChannelRouting.memberOf ChannelActorKind.Session id "same" ]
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
                            "assistant", fun () -> f.Event "agent" (ChannelMemberEvent.Assistant(Some "private reply"))
                            "notice", fun () -> f.Event "agent" ChannelMemberEvent.Notice
                            "tool",
                            fun () -> f.Router.Send("agent", "#" + ch, "explicit private-turn post") |> ok |> ignore ]

                      for index, (label, lateEvent) in List.indexed lateEvents do
                          trigger f ch "agent"
                          do! waitForStarts f (index + 1)
                          f.Attach "agent"
                          f.Event "agent" (ChannelMemberEvent.Assistant(Some("public " + label)))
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
                      f.Event "agent" (ChannelMemberEvent.Assistant(Some "group reply"))
                      f.Release "agent"
                      do! waitForStarts f 2
                      f.Attach "agent"
                      f.Release "agent"
                      Expect.equal (f.Timeline group |> List.map _.content) [ "group reply" ] "human actor is distinct"

                      let dm = create f ChannelKind.Dm "DM" 1 [ human "user"; session "agent" ]
                      post f dm "start DM"
                      do! waitForStarts f 3
                      f.Attach "agent"
                      trigger f dm "agent"
                      f.Request(ChannelRequest.RemoveMember(dm, "user")) |> ignore

                      f.Request(ChannelRequest.AddMember(dm, ChannelMemberSpec.Human "replacement"))
                      |> ignore

                      f.Event "agent" (ChannelMemberEvent.Delta "revoked")
                      f.Event "agent" (ChannelMemberEvent.Assistant(Some "revoked"))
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

          testCaseTask "truncation drops whitespace-only output and shutdown rejects further work"
          <| fun () ->
              withDirectory "channel-shutdown-" (fun root ->
                  task {
                      use f = new RoutingFixture(root, [ "agent" ])
                      let ch = create f ChannelKind.Group "Room" 1 [ session "agent" ]
                      trigger f ch "agent"
                      do! waitForStarts f 1
                      f.Attach "agent"
                      let text = String(' ', int ChannelLimits.maximumContentBytes) + "below the limit"
                      f.Event "agent" (ChannelMemberEvent.Assistant(Some text))
                      f.Release "agent"
                      Expect.isEmpty (f.Timeline ch) "the retained prefix is entirely whitespace"

                      f.Router.Stop()
                      Expect.isError (f.Router.Send("agent", "#" + ch, "late tool call")) "stopped router refuses send"

                      Expect.isError
                          (f.Router.Request(
                              ChannelRequest.Trigger(ch, "agent"),
                              (fun _ -> failtest "unexpected member")
                          ))
                          "stopped router refuses wakes"

                      Expect.isEmpty (f.Timeline ch) "stopped router did not write"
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

    member _.Wait(pick, label) =
        task {
            let mutable found = None

            do!
                eventually 8. label (fun () ->
                    if reading.IsFaulted then
                        raise (nonNull reading.Exception)

                    found <- received |> Seq.tryPick pick
                    found.IsSome)

            return found.Value
        }

    member this.Ask request =
        task {
            let! sent = connection.Send(request, cancellation)
            sent |> ok

            return!
                this.Wait(
                    (fun notice ->
                        if Response.matches request notice then
                            Some notice
                        else
                            None),
                    "response " + Request.id request
                )
        }

    member this.Channel request =
        task {
            match! this.Ask(Request.Channel(Guid.NewGuid().ToString("N"), request)) with
            | Notification.Channel(_, reply) -> return reply
            | other -> return failtestf "Expected channel reply, got %A" other
        }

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
                { model = fun _ -> { stream = responder }
                  tools = tools
                  childTools = []
                  writableChildTools = []
                  stop = fun _ _ _ -> Task.FromResult(Ok())
                  onSessionCleared = ignore
                  notices = []
                  close = fun () -> Task.CompletedTask }
        )

let private withProfileService body =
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
            new AgentService(root, configuration, store, transport, services, raise)

        body service transport)

let private profileServiceTests =
    testList
        "profile service/unit"
        [ testCase "profile CRUD progresses while another thread owns the publication gate"
          <| fun () ->
              withProfileService (fun service transport ->
                  let role = profile "editor" "Review changes."

                  let replies =
                      lock transport.PublicationGate (fun () ->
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
                              List.map memberSpec [ "first"; second ]
                          )

                      service.ChangeSession((fun () -> service.ChannelRequest(request, prepare)), exclusive = true)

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

                  Expect.isOk (create "second") "a retry can reuse the rolled-back identity"
                  Expect.equal (List.ofSeq published) [ "first"; "second" ] "successful Sessions are published") ]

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
                                                profileMember "beta" root ]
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
                                                ChannelMemberSpec.Session(underlying, Some "alpha") ]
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
                                      [ ChannelMemberSpec.Human "user"; ChannelMemberSpec.Session(id, Some "agent") ]
                                  )
                              )

                          let channel = (created made).channel_id

                          let! otherMade =
                              other.Channel(
                                  ChannelRequest.Create(
                                      ChannelKind.Group,
                                      "Other",
                                      6,
                                      [ ChannelMemberSpec.Session(id, Some "agent") ]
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
                        source = "fixture"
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
                                      [ ChannelMemberSpec.Human "user"; ChannelMemberSpec.Session(id, Some "agent") ]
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
                                      (fun () ->
                                          task {
                                              match! client.Channel(ChannelRequest.List(None, 16)) with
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
                                        profileMember "beta" root ]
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
                        source = "Fixture"
                        kind = ToolKind.External
                        inlineWait = fun _ -> TimeSpan.FromSeconds 1.
                        target = fun _ arguments -> Ok(Target.Command arguments)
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
                                      [ ChannelMemberSpec.Human "me"; profileMember "reviewer" root ]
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
                                          do! terminal.WaitFor("Message Galatea", token)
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
                                          do! terminal.WaitFor("@reviewer · Approval required", token)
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
          routerTests
          groupTests
          terminalTests
          profileServiceTests ]
