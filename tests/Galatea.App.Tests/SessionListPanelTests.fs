module Galatea.App.SessionListPanelTests

open System
open System.Text.Json
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.App.TerminalInteractionTests
open Galatea.Tui
open Hex1b
open Hex1b.Widgets

let private item id parent selector activity priority lastActivity =
    JsonSerializer.SerializeToElement
        {| session = id
           parent = parent
           selector = selector
           title = selector
           preview = ""
           state = "idle"
           activity = activity
           priority = priority
           last_activity = lastActivity
           binding = {| workdir = "/project" |} |}

let private snapshot id state =
    { session = id
      selector = id
      title = None
      preview = ""
      parent = None
      state = state
      goal = None
      binding =
        { model = "test"
          reasoning_effort = None
          workdir = "/project"
          tools = []
          read_scope = []
          write_scope = [] }
      balance = None
      tokens_charged = 0L
      blocked_calls = []
      running_calls = 0
      context =
        { estimated_tokens = None
          window_tokens = 1000L } }

let private panelResponse entries =
    JsonSerializer.SerializeToElement
        {| entries = entries |> List.toArray
           cursor = "" |}

let private withSessionPanel entries check =
    let selected = ConcurrentQueue<string>()

    let actions =
        { dispatch =
            (function
            | ClientAction.SelectSession id -> selected.Enqueue id
            | _ -> ())
          append = (fun _ _ -> ())
          edit = ignore
          configureEditor =
            (fun editor bindings ->
                TerminalKeys.configureEditing ClientPreferences.defaults editor ignore ignore ignore bindings)
          preferences = (fun () -> ClientPreferences.defaults)
          openLink = ignore
          revealResult = ignore }

    let panels = TerminalPanels actions

    let mutable state =
        let initial = ClientState.create "/project" "draft"

        { initial with
            panel =
                Some
                    { name = "sessions"
                      request = None
                      data = Some(panelResponse entries)
                      notice = None } }

    let presentation = TestPresentation(100, 20, TerminalCapabilities.Modern)
    let mutable app: Hex1bApp option = None
    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

    use terminal =
        Hex1bTerminal
            .CreateBuilder()
            .WithPresentation(presentation)
            .AddPresentationFilter(presentation)
            .WithHex1bApp(
                Action<Hex1bAppOptions>(fun options -> options.EnableDefaultCtrlCExit <- false),
                Func<Hex1bApp, Func<RootContext, Hex1bWidget>>(fun current ->
                    app <- Some current
                    Func<RootContext, Hex1bWidget>(fun ctx -> panels.Render(ctx, state)))
            )
            .Build()

    let running = terminal.RunAsync cancellation.Token

    let updateRows nextEntries =
        state <-
            { state with
                panel =
                    state.panel
                    |> Option.map (fun panel ->
                        { panel with
                            request = None
                            data = Some(panelResponse nextEntries) }) }

        app |> Option.iter _.Invalidate()

        Task.Delay(50, cancellation.Token).GetAwaiter().GetResult()

    try
        presentation.WaitFor(entries.Head |> ClientJson.text "selector", cancellation.Token).GetAwaiter().GetResult()
        check presentation selected updateRows cancellation.Token
    finally
        cancellation.Cancel()

        try
            running.GetAwaiter().GetResult() |> ignore
        with :? OperationCanceledException ->
            ()

let private focusSessionList (presentation: TestPresentation) (cancellation: CancellationToken) =
    let hasFocus () =
        let rec hasMetric (node: Hex1bNode) =
            match node.MetricName |> Option.ofObj with
            | Some "sessions:list" -> true
            | _ -> node.Parent |> Option.ofObj |> Option.exists hasMetric

        presentation.FocusedNode |> Option.exists hasMetric

    let mutable attempts = 0

    while not (hasFocus ()) && attempts < 16 do
        cancellation.ThrowIfCancellationRequested()
        presentation.Push "\t"
        Task.Delay(40, cancellation).GetAwaiter().GetResult()
        attempts <- attempts + 1

    Expect.isTrue (hasFocus ()) "keyboard navigation reaches the Session list"

let private focusedSessionListItem (presentation: TestPresentation) =
    presentation.FocusedNode
    |> Option.bind (function
        | :? ListNode<SessionListRow> as list -> Option.ofObj list.FocusedItem |> Option.map _.id
        | _ -> None)

let private waitForFocusedSession (presentation: TestPresentation) id (cancellation: CancellationToken) =
    let mutable attempts = 0

    while focusedSessionListItem presentation <> Some id && attempts < 30 do
        cancellation.ThrowIfCancellationRequested()
        Task.Delay(20, cancellation).GetAwaiter().GetResult()
        attempts <- attempts + 1

    Expect.equal (focusedSessionListItem presentation) (Some id) "the requested Session row has focus"

let tests =
    testList
        "session list panel"
        [ testList
              "unit"
              [ testCase "session list uses title then preview and never labels a row with selector"
                <| fun () ->
                    let entries =
                        [ JsonSerializer.SerializeToElement
                              {| session = "one"
                                 selector = "random-one"
                                 title = "会议计划"
                                 preview = "Other"
                                 parent = None
                                 activity = "Idle"
                                 priority = 2
                                 last_activity = 3L
                                 binding = {| workdir = "/project" |} |}
                          JsonSerializer.SerializeToElement
                              {| session = "two"
                                 selector = "random-two"
                                 title = ""
                                 preview = "Inspect the logs"
                                 parent = None
                                 activity = "Idle"
                                 priority = 2
                                 last_activity = 2L
                                 binding = {| workdir = "/project" |} |}
                          JsonSerializer.SerializeToElement
                              {| session = "three"
                                 selector = "random-three"
                                 title = ""
                                 preview = ""
                                 parent = None
                                 activity = "Idle"
                                 priority = 2
                                 last_activity = 1L
                                 binding = {| workdir = "/project" |} |} ]

                    let rows =
                        SessionListPresentation.rows (ClientState.create "/project" "draft") entries Set.empty

                    Expect.equal (rows |> List.map _.id) [ "one"; "two"; "three" ] "IDs remain routing keys"
                    Expect.stringContains rows[0].label "会议计划" "title wins"
                    Expect.stringContains rows[1].label "Inspect the logs" "preview fallback"
                    Expect.stringContains rows[2].label "New session" "generic fallback"

                    Expect.isFalse
                        (rows |> List.exists (fun row -> row.label.Contains "random-"))
                        "selectors are hidden"

                    let renamed =
                        { ClientState.create "/project" "draft" with
                            sessions =
                                Map.ofList
                                    [ "one",
                                      { snapshot "one" "idle" with
                                          title = Some "新标题" } ] }

                    let refreshed = SessionListPresentation.rows renamed entries Set.empty
                    Expect.stringContains refreshed[0].label "新标题" "live Session update overrides loaded panel row"

                testCase "rows keep children nested and promote live attention"
                <| fun () ->
                    let loaded =
                        [ item "root-a" None "Project A" "Idle" 2 10L
                          item "child-a" (Some "root-a") "Inspect" "Idle" 2 9L
                          item "root-b" None "Project B" "Ready to respond" 1 20L
                          item "root-c" None "Project C" "Idle" 2 30L ]

                    let initial =
                        SessionListPresentation.rows (ClientState.create "/project" "draft") loaded Set.empty

                    Expect.equal
                        (initial |> List.map _.id)
                        [ "root-b"; "root-c"; "root-a"; "child-a" ]
                        "backend priority and recency order roots, with child under its parent"

                    Expect.stringStarts initial[3].label "  ↳ Inspect" "child label shows nesting"

                    let blockedCall =
                        { session = "child-a"
                          call = "call-a"
                          target = "shell"
                          state = "blocked"
                          sequence = 40L
                          attempt = None
                          arguments = None
                          result = None
                          problem = None
                          retry_at = None }

                    let live =
                        { ClientState.create "/project" "draft" with
                            sessions = Map.ofList [ "child-a", snapshot "child-a" "idle" ]
                            calls = Map.ofList [ blockedCall.call, blockedCall ] }

                    let updated = SessionListPresentation.rows live loaded Set.empty

                    Expect.equal
                        (updated |> List.map _.id)
                        [ "root-a"; "child-a"; "root-b"; "root-c" ]
                        "blocked child promotes its parent while remaining nested"

                    Expect.stringContains updated[1].label "Needs resolution: shell" "live Call names the activity"

                    let collapsed = SessionListPresentation.rows live loaded (Set.singleton "root-a")
                    Expect.equal (collapsed |> List.map _.id) [ "root-a"; "root-b"; "root-c" ] "collapse hides child"
                    Expect.stringStarts collapsed[0].label "▸ Project A" "parent shows collapsed state" ]
          testList
              "integration"
              [ testCase "rename panel accepts a Unicode title through its editor"
                <| fun () ->
                    let actionsSeen = ConcurrentQueue<ClientAction>()

                    let actions =
                        { dispatch = actionsSeen.Enqueue
                          append = (fun _ _ -> ())
                          edit = ignore
                          configureEditor =
                            (fun editor bindings ->
                                TerminalKeys.configureEditing
                                    ClientPreferences.defaults
                                    editor
                                    ignore
                                    ignore
                                    ignore
                                    bindings)
                          preferences = (fun () -> ClientPreferences.defaults)
                          openLink = ignore
                          revealResult = ignore }

                    let panels = TerminalPanels actions

                    let bound, _ =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Session
                                    { snapshot "s" "idle" with
                                        selector = "draft" }
                            ))
                            (ClientState.create "/project" "draft")

                    let state, _ =
                        ClientState.update (ClientEvent.Act(ClientAction.OpenPanel "rename")) bound

                    let presentation = TestPresentation(100, 20, TerminalCapabilities.Modern)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                    use terminal =
                        Hex1bTerminal
                            .CreateBuilder()
                            .WithPresentation(presentation)
                            .AddPresentationFilter(presentation)
                            .WithHex1bApp(
                                Action<Hex1bAppOptions>(fun options -> options.EnableDefaultCtrlCExit <- false),
                                Func<Hex1bApp, Func<RootContext, Hex1bWidget>>(fun _ ->
                                    Func<RootContext, Hex1bWidget>(fun ctx -> panels.Render(ctx, state)))
                            )
                            .Build()

                    let running = terminal.RunAsync cancellation.Token

                    try
                        presentation.WaitFor("Title:", cancellation.Token).GetAwaiter().GetResult()

                        let isEditor () =
                            let rec hasMetric (node: Hex1bNode) =
                                match node.MetricName |> Option.ofObj with
                                | Some "rename:entry:Title" -> true
                                | _ -> node.Parent |> Option.ofObj |> Option.exists hasMetric

                            presentation.FocusedNode |> Option.exists hasMetric

                        let mutable attempts = 0

                        while not (isEditor ()) && attempts < 8 do
                            presentation.Push "\t"
                            Task.Delay(40, cancellation.Token).GetAwaiter().GetResult()
                            attempts <- attempts + 1

                        Expect.isTrue (isEditor ()) "Title editor receives keyboard focus"
                        presentation.Push "新标题\r"
                        Task.Delay(100, cancellation.Token).GetAwaiter().GetResult()
                        Expect.contains (actionsSeen.ToArray()) (ClientAction.RenameSession "新标题") "Enter submits title"
                    finally
                        cancellation.Cancel()

                        try
                            running.GetAwaiter().GetResult() |> ignore
                        with :? OperationCanceledException ->
                            ()

                testCase "Enter keeps the focused Session after refreshed rows reorder"
                <| fun () ->
                    let initial =
                        [ item "session-a" None "Project A" "Idle" 2 20L
                          item "session-b" None "Project B" "Idle" 2 10L ]

                    let reordered =
                        [ item "session-a" None "Project A" "Idle" 2 10L
                          item "session-b" None "Project B" "Idle" 2 30L ]

                    withSessionPanel initial (fun presentation selected updateRows cancellation ->
                        focusSessionList presentation cancellation
                        presentation.Push "\u001b[B"
                        waitForFocusedSession presentation "session-b" cancellation
                        updateRows reordered
                        waitForFocusedSession presentation "session-b" cancellation
                        presentation.Push "\r"
                        Task.Delay(100, cancellation).GetAwaiter().GetResult()
                        Expect.equal (selected.ToArray()) [| "session-b" |] "activation follows the same Session ID")
                testCase "a removed focused Session gets a disabled placeholder until navigation"
                <| fun () ->
                    let initial =
                        [ item "session-a" None "Project A" "Idle" 2 20L
                          item "session-b" None "Project B" "Idle" 2 10L ]

                    let refreshed = [ item "session-a" None "Project A" "Idle" 2 30L ]

                    withSessionPanel initial (fun presentation selected updateRows cancellation ->
                        focusSessionList presentation cancellation
                        presentation.Push "\u001b[B"
                        waitForFocusedSession presentation "session-b" cancellation
                        updateRows refreshed
                        presentation.WaitFor("Selected Session is unavailable", cancellation).GetAwaiter().GetResult()
                        waitForFocusedSession presentation "" cancellation
                        presentation.Push "\r"
                        Task.Delay(100, cancellation).GetAwaiter().GetResult()
                        Expect.isEmpty (selected.ToArray()) "Enter on the disabled row cannot select another Session"
                        presentation.Push "\u001b[B"
                        waitForFocusedSession presentation "session-a" cancellation
                        presentation.Push "\r"
                        Task.Delay(100, cancellation).GetAwaiter().GetResult()

                        Expect.equal
                            (selected.ToArray())
                            [| "session-a" |]
                            "moving to a live Session enables its action") ] ]
