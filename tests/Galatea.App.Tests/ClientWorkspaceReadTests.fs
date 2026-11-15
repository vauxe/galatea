module Galatea.App.ClientWorkspaceReadTests

open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.Tui

let private json value = HostJson.serializeToElement value

let private diff start ending total text =
    json
        {| path = (absolutePath "/project/a.fs")
           repository = (absolutePath "/project")
           comparison = "index to working tree"
           source_version = "v1"
           diff = text
           range_start = start
           range_end = ending
           total_bytes = total
           complete = ending = total |}

let private preview start ending total text =
    json
        {| path = (absolutePath "/project/a.fs")
           source_version = "preview-v1"
           media_type = "text/plain"
           text = text
           range_start = start
           range_end = ending
           file_byte_length = total
           complete = ending = total |}

let private change name value (data: JsonElement) =
    let node = JsonNode.Parse(data.GetRawText()) |> Option.ofObj |> Option.get

    match value with
    | None -> node.AsObject().Remove name |> ignore
    | Some(value: JsonElement) -> node[name] <- JsonNode.Parse(value.GetRawText())

    HostJson.serializeToElement node

let private request operation fields state =
    let action = WorkspaceResponseFixtures.query operation fields state

    let loading, effects = ClientTransition.update 100 40 (ClientEvent.Act action) state

    let id =
        effects
        |> List.pick (function
            | ClientEffect.Send request -> Some(Request.id request)
            | _ -> None)

    id, loading

let private receive id data state =
    ClientTransition.update
        100
        40
        (ClientEvent.Received(
            WorkspaceResponseFixtures.forRequest id (state.pending.TryFind id |> Option.map _.request) data
        ))
        state
    |> fst

let private readerPanelFor target (state: ClientSnapshot) =
    state.panel
    |> Option.filter (fun panel -> panel.owner = target && panel.name = PanelKind.Reader)
    |> Option.orElseWith (fun () ->
        state.panels
        |> Map.values
        |> Seq.tryFind (fun panel -> panel.owner = target && panel.name = PanelKind.Reader))
    |> Option.orElseWith (fun () ->
        state.panelStates.TryFind target
        |> Option.bind (fun model -> model.browserCache.browsers.TryFind PanelKind.Reader))

let private loadedText state =
    readerPanelFor state.selected state
    |> Option.bind _.data
    |> Option.bind ClientPanelData.workspaceText

let private first () =
    let id, loading =
        request
            WorkspaceOperation.GitDiff
            [ "path", json "a.fs" ]
            (ClientState.create (absolutePath "/project") "draft")

    receive id (diff 0L 3L 6L "你") loading

let private continuation state =
    request WorkspaceOperation.GitDiff [ "path", json "a.fs"; "offset", json 3L; "expected_version", json "v1" ] state

let private act action state =
    ClientTransition.update 100 40 (ClientEvent.Act action) state |> fst

let private directoryPage cursor names =
    json
        {| path = (absolutePath "/project")
           repository = (None: string option)
           cursor = cursor
           complete = cursor = ""
           items =
            names
            |> List.map (fun name ->
                {| path = absolutePath ("/project/" + name)
                   name = name
                   directory = false
                   link = false
                   git = (None: obj option) |}) |}

let private statusPage version cursor total names =
    json
        {| repository = (absolutePath "/project")
           source_version = version
           cursor = cursor
           complete = cursor = ""
           total_entries = total
           entries =
            names
            |> List.map (fun name ->
                {| path = absolutePath ("/project/" + name)
                   index = " "
                   worktree = "M"
                   untracked = false
                   conflicted = false
                   renamed_from = (None: string option) |}) |}

let tests =
    testList
        "workspace response contract"
        [ testList
              "unit"
              [ testCase "workspace text retains its reply identity through reading and selection"
                <| fun () ->
                    let page =
                        { path = absolutePath "/project/a.fs"
                          version = "v1"
                          text = Some "abc"
                          rangeStart = 0L
                          rangeEnd = 3L
                          totalBytes = 3L
                          mediaType = Some "text/plain"
                          comparison = None
                          lineStart = None }

                    let repository = absolutePath "/project"

                    for reply in
                        [ WorkspaceReply.Preview page
                          WorkspaceReply.GitDiff(
                              repository,
                              { page with
                                  comparison = Some DiffComparison.IndexToWorkingTree }
                          ) ] do
                        let data = ClientPanelData.Workspace reply

                        Expect.equal
                            (ClientPanelData.workspace data)
                            (Some reply)
                            "repository and operation survive storage"

                        Expect.equal
                            (ClientPanelData.workspaceText data)
                            (WorkspaceReply.text reply)
                            "reader uses the original payload"

                        let reader =
                            { source =
                                match reply with
                                | WorkspaceReply.GitDiff _ -> ReaderSource.Diff
                                | _ -> ReaderSource.File
                              path = page.path
                              data = Some reply }

                        let entry = TerminalPanelState.sourceEntry reader |> Option.get
                        Expect.equal entry.text "abc" "both reply kinds populate selectable text"
                testCase "typed workspace validation refuses wrong operations and missing sources"
                <| fun () ->
                    let id, loading =
                        request
                            WorkspaceOperation.Preview
                            [ "path", json "a.fs" ]
                            (ClientState.create (absolutePath "/project") "draft")

                    let reply = WorkspaceReply.Mkdir(absolutePath "/project/a.fs", false)

                    let expectProblem state expected =
                        match
                            ClientWorkspaceReads.prepare (ClientEvent.Received(Notification.Workspace(id, reply))) state
                        with
                        | ClientEvent.Received(Notification.Problem problem) ->
                            Expect.equal problem.id (Some id) "refusal retains request identity"
                            Expect.equal problem.text expected "refusal is explicit"
                        | other -> failtestf "Expected a refusal, got %A" other

                    expectProblem loading "Workspace response has no matching operation."

                    expectProblem
                        { loading with
                            conversations = Map.empty }
                        "Workspace response has no matching source."
                testCase "disconnect retires visible and covered reader requests while preserving loaded content"
                <| fun () ->
                    let loaded = first ()
                    let oldId, loading = continuation loaded
                    let second = act (ClientAction.NewSession "other") loading

                    let previewId, second =
                        request WorkspaceOperation.Preview [ "path", json "a.fs" ] second

                    let disconnected =
                        ClientTransition.update 100 40 (ClientEvent.Disconnected "lost") second |> fst

                    let original = (readerPanelFor "draft" disconnected).Value
                    let other = (readerPanelFor "other" disconnected).Value
                    Expect.isNone original.request "covered reader no longer waits"
                    Expect.isNone other.request "visible reader no longer waits"

                    Expect.equal original.data (readerPanelFor "draft" loaded).Value.data "keep the loaded slice"

                    Expect.isSome original.notice "interrupted continuation is explained"
                    Expect.isSome other.notice "interrupted first read is explained"
                    Expect.isFalse (disconnected.pending.ContainsKey oldId) "old continuation retired"
                    Expect.isFalse (disconnected.pending.ContainsKey previewId) "old preview retired"

                    let reconnected, effects =
                        ClientTransition.update 100 40 ClientEvent.Reconnected disconnected

                    Expect.isEmpty effects "reconnect does not silently repeat reads"
                    let late = receive oldId (diff 3L 6L 6L "好") reconnected

                    Expect.equal (readerPanelFor "draft" late) (Some original) "late output cannot update the reader"

                    let id, retry = request WorkspaceOperation.Preview [ "path", json "a.fs" ] late
                    let completed = receive id (preview 0L 3L 3L "new") retry

                    Expect.isNone
                        (readerPanelFor "other" completed).Value.notice
                        "explicit retry clears the interruption"

                    Expect.isNone (readerPanelFor "other" completed).Value.request "retry completes"

                testCase "diff rejects absent fields and invalid types instead of defaulting coordinates"
                <| fun () ->
                    let valid = diff 0L 3L 6L "你"

                    for name in
                        [ "path"
                          "source_version"
                          "comparison"
                          "diff"
                          "range_start"
                          "range_end"
                          "total_bytes"
                          "complete" ] do
                        Expect.isError
                            (WorkspaceResponse.decode WorkspaceOperation.GitDiff (change name None valid))
                            ("required " + name)

                    for name in [ "range_start"; "range_end"; "total_bytes" ] do
                        for value in
                            [ json ()
                              json "3"
                              json true
                              json 0.5
                              json -1L
                              json System.UInt64.MaxValue ] do
                            Expect.isError
                                (WorkspaceResponse.decode WorkspaceOperation.GitDiff (change name (Some value) valid))
                                ("integer " + name)

                    for name, value in
                        [ "path", json ""
                          "source_version", json ""
                          "comparison", json "unknown"
                          "complete", json "false"
                          "complete", json true
                          "diff", json "a"
                          "range_end", json 7L ] do
                        Expect.isError
                            (WorkspaceResponse.decode WorkspaceOperation.GitDiff (change name (Some value) valid))
                            ("consistent " + name)

                testCase "duplicate coordinates and empty incomplete pages are refused"
                <| fun () ->
                    let valid = diff 0L 3L 6L "你"

                    use duplicate =
                        JsonDocument.Parse(valid.GetRawText().TrimEnd('}') + ",\"range_start\":0}")

                    Expect.isError
                        (WorkspaceResponse.decode WorkspaceOperation.GitDiff duplicate.RootElement)
                        "duplicate field"

                    Expect.isError
                        (WorkspaceResponse.decode WorkspaceOperation.GitDiff (diff 0L 0L 6L ""))
                        "no progress"

                    Expect.isOk
                        (WorkspaceResponse.decode WorkspaceOperation.GitDiff (diff 0L 0L 0L ""))
                        "empty complete diff"

                testCase "preview distinguishes unavailable bytes from empty or malformed text"
                <| fun () ->
                    let binary = preview 0L 3L 3L (None: string option)

                    Expect.isFalse (fst (binary.TryGetProperty "text")) "the host omits unavailable text"

                    Expect.isOk
                        (WorkspaceResponse.decode WorkspaceOperation.Preview binary)
                        "binary range has absent text"

                    use nullText = JsonDocument.Parse "null"

                    Expect.isError
                        (WorkspaceResponse.decode
                            WorkspaceOperation.Preview
                            (change "text" (Some nullText.RootElement) binary))
                        "null text is not the absent form"

                    Expect.isError
                        (WorkspaceResponse.decode WorkspaceOperation.Preview (preview 0L 3L 3L (Some "a")))
                        "UTF-8 length agrees"

                    Expect.isOk
                        (WorkspaceResponse.decode WorkspaceOperation.Preview (preview 0L 0L 0L (Some "")))
                        "empty file"

                testCase "malformed workspace replies preserve the reader and finish with an error"
                <| fun () ->
                    let loaded = first ()
                    let id, loading = continuation loaded

                    let failed =
                        receive
                            id
                            (json
                                {| path = (absolutePath "/project/a.fs")
                                   source_version = "v1"
                                   diff = "changed text" |})
                            loading

                    Expect.equal (loadedText failed) (loadedText loaded) "validated snapshot retained"
                    Expect.isFalse (failed.pending.ContainsKey id) "request retired"
                    Expect.isSome failed.panel.Value.notice "reader owns failure"
                    Expect.isSome failed.notice "failure is visible"
                    Expect.isNone failed.panel.Value.request "retry is possible"

                testCase "diff continuation appends UTF-8 bytes once and keeps the browser cache"
                <| fun () ->
                    let loaded = first ()
                    let id, loading = continuation loaded
                    let completed = receive id (diff 3L 6L 6L "好") loading
                    let page = (loadedText completed).Value
                    Expect.equal page.text (Some "你好") "append exact text"

                    Expect.equal
                        (page.rangeStart, page.rangeEnd, page.totalBytes)
                        (0L, 6L, 6L)
                        "range describes accumulated text"

                    Expect.isTrue page.complete "full diff"

                    Expect.equal
                        (loadedText (receive id (diff 3L 6L 6L "好") completed))
                        (Some page)
                        "late duplicate ignored"

                    Expect.isEmpty
                        (ClientState.panelState completed).browserCache.browsers
                        "diff does not replace browser results"

                testCase "diff continuation rejects mismatched identity version total comparison and offset"
                <| fun () ->
                    let loaded = first ()

                    for name, value in
                        [ "path", json (absolutePath "/project/b.fs")
                          "source_version", json "v2"
                          "comparison", json "HEAD to index" ] do
                        let id, loading = continuation loaded
                        let failed = receive id (change name (Some value) (diff 3L 6L 6L "好")) loading
                        Expect.equal (loadedText failed) (loadedText loaded) ("preserve after " + name)
                        Expect.isSome failed.notice ("reject " + name)

                    for data in [ diff 3L 6L 9L "好"; diff 0L 3L 6L "你" ] do
                        let id, loading = continuation loaded
                        let failed = receive id data loading
                        Expect.equal (loadedText failed) (loadedText loaded) "preserve after changed range"
                        Expect.isSome failed.notice "reject changed range"

                testCase "diff continuation needs a matching initial snapshot"
                <| fun () ->
                    let id, loading =
                        continuation (ClientState.create (absolutePath "/project") "draft")

                    let failed = receive id (diff 3L 6L 6L "好") loading
                    Expect.isNone (loadedText failed) "no orphan continuation"
                    Expect.isSome failed.notice "refresh required"

                testCase "preview accepts aligned UTF-8 offsets and requested lines"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let id, loading =
                        request
                            WorkspaceOperation.Preview
                            [ "path", json "a.fs"; "offset", json 1L; "maximum_bytes", json 5L ]
                            initial

                    let received = receive id (preview 3L 6L 6L (Some "好")) loading
                    Expect.equal (loadedText received).Value.rangeStart 3L "boundary advanced"

                    let id, loading =
                        request WorkspaceOperation.Preview [ "path", json "a.fs"; "line", json 2L ] received

                    let received =
                        receive id (change "line_start" (Some(json 2L)) (preview 10L 13L 13L (Some "好"))) loading

                    Expect.equal (loadedText received).Value.lineStart (Some 2L) "line located"

                testCase "workspace responses obey requested byte limits and line identity"
                <| fun () ->
                    for operation, fields, data in
                        [ WorkspaceOperation.GitDiff, [ "maximum_bytes", json 2L ], diff 0L 3L 3L "你"
                          WorkspaceOperation.Preview, [ "maximum_bytes", json 2L ], preview 0L 3L 3L (Some "你")
                          WorkspaceOperation.Preview, [ "offset", json 1L ], preview 5L 8L 8L (Some "你")
                          WorkspaceOperation.Preview, [ "line", json 2L ], preview 0L 3L 3L (Some "你") ] do
                        let id, loading =
                            request
                                operation
                                (("path", json "a.fs") :: fields)
                                (ClientState.create (absolutePath "/project") "draft")

                        let failed = receive id data loading
                        Expect.isNone (loadedText failed) "invalid response is not installed"
                        Expect.isSome failed.notice "request fails explicitly"

                testCase "reference picker preview cannot replace the underlying workspace reader"
                <| fun () ->
                    let loaded = first ()

                    let opened, _ =
                        ClientTransition.update
                            100
                            40
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Reference))
                            loaded

                    let id, loading = request WorkspaceOperation.Preview [ "path", json "a.fs" ] opened
                    let received = receive id (preview 0L 5L 5L (Some "other")) loading
                    Expect.equal (loadedText received) (loadedText loaded) "reader retains its own typed source"

                    let selected =
                        received.panel.Value.data
                        |> Option.bind ClientPanelData.workspaceText
                        |> Option.get

                    Expect.equal selected.text (Some "other") "picker owns its preview"

                    let context, _ =
                        ClientTransition.update 100 40 (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Item)) received

                    Expect.equal
                        (ItemCaptureSource.contextWorkspace context)
                        (Some selected)
                        "context capture uses its originating picker"

                    Expect.equal
                        received.interaction.readers[(ReaderKey.Panel("draft", PanelKind.Reader, None))]
                            .Entries.Head.text
                        "你"
                        "presentation retains the underlying diff"

                    let closed, _ =
                        ClientTransition.update 100 40 (ClientEvent.Act ClientAction.ClosePanel) received

                    let id, loading = continuation closed
                    let completed = receive id (diff 3L 6L 6L "好") loading
                    Expect.equal (loadedText completed).Value.text (Some "你好") "continuation uses reader ownership"

                testCase "malformed preview cannot enter a saved return panel through navigation"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let opened, _ =
                        ClientTransition.update
                            100
                            40
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Reference))
                            initial

                    let id, loading = request WorkspaceOperation.Preview [ "path", json "a.fs" ] opened

                    let covered, _ =
                        ClientTransition.update
                            100
                            40
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status))
                            loading

                    let failed =
                        receive
                            id
                            (json
                                {| path = (absolutePath "/project/a.fs")
                                   text = "invalid" |})
                            covered

                    let restored, _ =
                        ClientTransition.update 100 40 (ClientEvent.Act ClientAction.ClosePanel) failed

                    Expect.equal restored.panel.Value.name PanelKind.Reference "return to originating picker"
                    Expect.isNone restored.panel.Value.data "invalid data cannot bypass validation through navigation"
                    Expect.isSome restored.panel.Value.notice "saved owner retains failure"
                    Expect.isNone restored.panel.Value.request "saved request retired"

                testCase "typed captures reject invalid provenance without consuming the draft"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let editing =
                        act
                            (ClientAction.SetEditor((EditorKey.Message "draft"), Galatea.Terminal.TextEditor("unsent")))
                            initial

                    let source = ItemCaptureSource.fromContext "input:record" None true None

                    for invalid in
                        [ { source with id = "" }
                          { source with kind = CaptureKind.Diff }
                          { source with rangeStart = Some -1L }
                          { source with
                              path = Some(String.replicate 4096 "x") } ] do
                        let next, effects =
                            (ClientTransition.update 120 40)
                                (ClientEvent.Act(
                                    ClientState.workspace (WorkspaceAction.CaptureText("selection", invalid)) editing
                                ))
                                editing

                        Expect.isEmpty effects "invalid source never reaches either transport"
                        Expect.isEmpty next.pending "no request is admitted locally"
                        Expect.isSome next.notice "the invalid source is visible"

                        Expect.equal
                            next.interaction.editors[(EditorKey.Message "draft")].Text
                            "unsent"
                            "draft remains available"

                testCase "captured selection uses supported provenance and the displayed version"
                <| fun () ->
                    let loaded = first ()
                    let page = (loadedText loaded).Value

                    let source =
                        ItemCaptureSource.fromWorkspace page
                        |> CaptureSource.toJson
                        |> HostJson.serializeToElement

                    Expect.equal (ClientJson.text "kind" source) "diff" "diff source"
                    Expect.equal (ClientJson.text "version" source) "v1" "displayed version"

                    Expect.equal
                        (ClientJson.text "base" source, ClientJson.text "target" source)
                        ("index", "working tree")
                        "comparison metadata"

                    Expect.equal
                        (ClientJson.number "range_start" source, ClientJson.number "range_end" source)
                        (0L, 3L)
                        "displayed bytes"

                    Expect.isNone (ClientJson.field "comparison" source) "unsupported source fields are not sent"

                    let selected =
                        ItemCaptureSource.fromContext page.path (Some page) true None
                        |> CaptureSource.toJson
                        |> HostJson.serializeToElement

                    Expect.isNone
                        (ClientJson.field "range_start" selected)
                        "selection without offsets does not claim the full page range"

                    Expect.isNone (ClientJson.field "range_end" selected) "unknown selection end stays absent"

                    let context =
                        ItemCaptureSource.fromContext page.path (Some page) false None
                        |> CaptureSource.toJson
                        |> HostJson.serializeToElement

                    Expect.equal
                        (context.GetRawText())
                        (source.GetRawText())
                        "context and reader use the same provenance"
                testCase "covered Changes continuation validates against its own page"
                <| fun () ->
                    for newestFirst in [ false; true ] do
                        let opened =
                            act
                                (ClientAction.OpenPanel PanelKind.Changes)
                                (ClientState.create (absolutePath "/project") "draft")

                        let oldPage = opened.activePanel.Value

                        let loaded =
                            receive opened.panel.Value.request.Value (statusPage "v1" "next" 2 [ "a.fs" ]) opened

                        let oldRequest, loading =
                            request WorkspaceOperation.GitStatus [ "cursor", json "next" ] loaded

                        let newer =
                            loading
                            |> act (ClientAction.OpenPanel PanelKind.Status)
                            |> act (ClientAction.OpenPanel PanelKind.Changes)

                        let newRequest = newer.panel.Value.request.Value
                        Expect.isTrue newer.pending[oldRequest].current "new page cannot supersede covered continuation"

                        let replies =
                            [ oldRequest, statusPage "v1" "" 2 [ "b.fs" ]
                              newRequest, statusPage "v2" "" 1 [ "c.fs" ] ]

                        let replies = if newestFirst then List.rev replies else replies

                        let completed =
                            (newer, replies) ||> List.fold (fun state (id, page) -> receive id page state)

                        Expect.equal
                            completed.panel.Value.gitStatus.Value.source_version
                            "v2"
                            "new page retains its version"

                        Expect.equal
                            completed.panel.Value.gitStatus.Value.entries.Length
                            1
                            "new page retains its own entries"

                        let returned =
                            completed |> act ClientAction.ClosePanel |> act ClientAction.ClosePanel

                        Expect.equal returned.activePanel (Some oldPage) "restore the covered page"
                        Expect.isNone returned.panel.Value.notice "valid covered continuation is accepted"

                        Expect.equal
                            returned.panel.Value.gitStatus.Value.source_version
                            "v1"
                            "covered version remains intact"

                        Expect.equal
                            returned.panel.Value.gitStatus.Value.entries.Length
                            2
                            "covered page accumulated both responses"

                testCase "Changes pages survive Back and duplicate receipts"
                <| fun () ->
                    let opened =
                        act
                            (ClientAction.OpenPanel PanelKind.Changes)
                            (ClientState.create (absolutePath "/project") "draft")

                    let firstId = opened.panel.Value.request.Value
                    let firstPage = statusPage "v1" "next" 2 [ "a.fs" ]
                    let loaded = receive firstId firstPage opened

                    let id, loading =
                        request WorkspaceOperation.GitStatus [ "cursor", json "next" ] loaded

                    let completed = receive id (statusPage "v1" "" 2 [ "b.fs" ]) loading
                    let covered = act (ClientAction.OpenPanel PanelKind.Status) completed
                    let returned = act ClientAction.ClosePanel covered
                    Expect.equal returned.panel.Value.gitStatusEntries.Count 2 "Back retains all pages"
                    let duplicate = receive id (statusPage "v1" "" 2 [ "b.fs" ]) returned

                    Expect.equal
                        (ClientState.panelState duplicate)
                        (ClientState.panelState returned)
                        "receipt applied once"

                testCase "closed picker retires its directory reads without cancelling covered Files"
                <| fun () ->
                    for path in [ "sub"; "." ] do
                        let files =
                            act
                                (ClientAction.OpenPanel PanelKind.Files)
                                (ClientState.create (absolutePath "/project") "draft")

                        let filesId = files.panel.Value.request.Value
                        let picker = act (ClientAction.OpenPanel PanelKind.Reference) files
                        let firstId, first = request WorkspaceOperation.List [ "path", json path ] picker

                        let secondId, loading =
                            request WorkspaceOperation.List [ "path", json "other" ] first

                        let closed = act ClientAction.ClosePanel loading
                        Expect.equal closed.panel.Value.name PanelKind.Files "restore covered Files"
                        Expect.isTrue (closed.pending.ContainsKey filesId) "Files request remains owned"
                        Expect.isFalse (closed.pending.ContainsKey firstId) "earlier picker read retired"
                        Expect.isFalse (closed.pending.ContainsKey secondId) "latest picker read retired"

                        let stale =
                            change "path" (Some(json (absolutePath "/project/sub"))) (directoryPage "" [])

                        let afterStale = receive firstId stale closed

                        Expect.equal
                            (ClientState.panelState afterStale)
                            (ClientState.panelState closed)
                            "closed picker cannot mutate directory state"

                        let loaded = receive filesId (directoryPage "" [ "a.fs" ]) afterStale

                        Expect.equal loaded.panel.Value.tree.root (absolutePath "/project") "Files retains its root"

                        Expect.equal loaded.panel.Value.tree.pages.Count 1 "only Files response applied"

                testCase "closed picker cannot set the root of a newly opened Files browser"
                <| fun () ->
                    let picker =
                        act
                            (ClientAction.OpenPanel PanelKind.Reference)
                            (ClientState.create (absolutePath "/project") "draft")

                    let id, loading = request WorkspaceOperation.List [ "path", json "sub" ] picker
                    let closed = act ClientAction.ClosePanel loading
                    let files = act (ClientAction.OpenPanel PanelKind.Files) closed

                    let stale =
                        change "path" (Some(json (absolutePath "/project/sub"))) (directoryPage "" [])

                    let loaded =
                        receive id stale files
                        |> receive files.panel.Value.request.Value (directoryPage "" [ "a.fs" ])

                    Expect.equal
                        loaded.panel.Value.tree.root
                        (absolutePath "/project")
                        "late picker response cannot choose Files root"

                    Expect.isFalse
                        (loaded.panel.Value.tree.pages.ContainsKey(absolutePath "/project/sub"))
                        "retired response is discarded"

                testCase "leaving directory panels retires reads for every navigation exit"
                <| fun () ->
                    for leave in
                        [ ClientAction.ClosePanel
                          ClientAction.ShowConversation
                          ClientAction.NewSession "other"
                          ClientAction.SelectSession "other" ] do
                        let initial =
                            ClientState.create (absolutePath "/project") "draft"
                            |> act (ClientAction.NewSession "other")
                            |> act (ClientAction.SelectSession "draft")

                        let picker = act (ClientAction.InsertComposerText "@") initial
                        let oldId, loading = request WorkspaceOperation.List [ "path", json "sub" ] picker
                        let abandoned = act leave loading
                        Expect.isFalse (abandoned.pending.ContainsKey oldId) "leaving retires the read"
                        Expect.isNone abandoned.interaction.referenceOrigin "leaving clears picker insertion ownership"

                        let returned =
                            if abandoned.selected = "draft" then
                                abandoned
                            else
                                act (ClientAction.SelectSession "draft") abandoned

                        let files = act (ClientAction.OpenPanel PanelKind.Files) returned

                        let stale =
                            change "path" (Some(json (absolutePath "/project/sub"))) (directoryPage "" [])

                        let loaded =
                            receive oldId stale files
                            |> receive files.panel.Value.request.Value (directoryPage "" [ "a.fs" ])

                        Expect.equal
                            loaded.panel.Value.tree.root
                            (absolutePath "/project")
                            "old picker cannot choose Files root"

                        Expect.isFalse
                            (loaded.panel.Value.tree.pages.ContainsKey(absolutePath "/project/sub"))
                            "late success is ignored"

                        let failed, _ =
                            ClientTransition.update
                                100
                                40
                                (ClientEvent.Received(
                                    Notification.Problem
                                        { id = Some oldId
                                          session = None
                                          text = "late failure" }
                                ))
                                loaded

                        Expect.equal failed.feedback.conditions loaded.feedback.conditions "late failure is ignored"

                testCase "covered picker retains directory reads and insertion ownership until navigation abandons it"
                <| fun () ->
                    for cover, uncover in
                        [ ClientAction.OpenPanel PanelKind.Status, ClientAction.ClosePanel
                          ClientAction.OpenPanel PanelKind.Settings, ClientAction.ClosePanel ] do
                        let picker =
                            ClientState.create (absolutePath "/project") "draft"
                            |> act (ClientAction.InsertComposerText "@")

                        let id, loading = request WorkspaceOperation.List [ "path", json "." ] picker
                        let covered = act cover loading
                        Expect.isTrue (covered.pending.ContainsKey id) "temporary coverage keeps the read"

                        Expect.equal
                            covered.interaction.referenceOrigin
                            loading.interaction.referenceOrigin
                            "covered picker keeps insertion owner"

                        let restored = act uncover covered

                        Expect.equal
                            restored.interaction.referenceOrigin
                            loading.interaction.referenceOrigin
                            "Back keeps insertion owner"

                        let loaded = receive id (directoryPage "" [ "a.fs" ]) restored

                        Expect.equal loaded.panel.Value.tree.pages.Count 1 "restored picker accepts response"

                        let abandoned = act ClientAction.ShowConversation covered

                        Expect.isFalse
                            (abandoned.pending.ContainsKey id)
                            "abandoning the return path retires covered reads"

                        Expect.isNone
                            abandoned.interaction.referenceOrigin
                            "abandoning the return path clears insertion owner"

                testCase "equivalent directory paths replace only the same page's read"
                <| fun () ->
                    for path in [ "."; absolutePath "/project"; absolutePath "/project/" ] do
                        for newestFirst in [ false; true ] do
                            let opened =
                                act
                                    (ClientAction.OpenPanel PanelKind.Files)
                                    (ClientState.create (absolutePath "/project") "draft")

                            let firstId = opened.panel.Value.request.Value

                            let secondId, refreshed =
                                request WorkspaceOperation.List [ "path", json path ] opened

                            Expect.isFalse
                                (refreshed.pending.ContainsKey firstId)
                                "equivalent path retires the old read"

                            Expect.isTrue (refreshed.pending.ContainsKey secondId) "replacement remains owned"
                            let replies = [ firstId, "old.fs"; secondId, "new.fs" ]
                            let replies = if newestFirst then List.rev replies else replies

                            let loaded =
                                (refreshed, replies)
                                ||> List.fold (fun state (id, name) -> receive id (directoryPage "" [ name ]) state)

                            let entries = loaded.panel.Value.tree.pages[(absolutePath "/project")].items

                            Expect.equal
                                (entries |> List.map _.name)
                                [ "new.fs" ]
                                "reply order cannot replace current content"

                    let files =
                        act
                            (ClientAction.OpenPanel PanelKind.Files)
                            (ClientState.create (absolutePath "/project") "draft")

                    let filesId = files.panel.Value.request.Value
                    let reference = act (ClientAction.OpenPanel PanelKind.Reference) files

                    let referenceId, waiting =
                        request WorkspaceOperation.List [ "path", json (absolutePath "/project") ] reference

                    Expect.isTrue waiting.pending[filesId].current "another page cannot supersede covered Files"
                    Expect.isTrue waiting.pending[referenceId].current "picker owns its independent read"
                    let closed = act ClientAction.ClosePanel waiting
                    Expect.isTrue (closed.pending.ContainsKey filesId) "covered read survives Back"
                    Expect.isFalse (closed.pending.ContainsKey referenceId) "dismissed picker read is retired"

                testCase "workdir changes retire workspace reads even after changing back"
                <| fun () ->
                    for covered in [ false; true ] do
                        let opened =
                            act
                                (ClientAction.OpenPanel PanelKind.Changes)
                                (ClientState.create (absolutePath "/project") "draft")

                        let id = opened.panel.Value.request.Value

                        let loading =
                            if covered then
                                act (ClientAction.OpenPanel PanelKind.Settings) opened
                            else
                                opened

                        let moved =
                            act (ClientAction.SetBinding(Some(absolutePath "/other"), None, None)) loading

                        Expect.isFalse (moved.pending.ContainsKey id) "old binding request retired immediately"

                        let returned =
                            act (ClientAction.SetBinding(Some(absolutePath "/project"), None, None)) moved

                        let received = receive id (statusPage "v1" "" 1 [ "old.fs" ]) returned

                        let visible =
                            if covered then
                                act ClientAction.ClosePanel received
                            else
                                received

                        Expect.isEmpty visible.panel.Value.gitStatusEntries "changing back does not revive old requests"

                        Expect.isNone visible.panel.Value.request "saved panel no longer waits for retired request"
                        Expect.isNone visible.panel.Value.data "saved panel cannot restore stale results"
                        let refreshed = act (ClientAction.OpenPanel PanelKind.Changes) visible

                        let loaded =
                            receive refreshed.panel.Value.request.Value (statusPage "v2" "" 1 [ "new.fs" ]) refreshed

                        Expect.isTrue
                            (loaded.panel.Value.gitStatusEntries.ContainsKey(absolutePath "/project/new.fs"))
                            "new binding can refresh"

                testCase "workdir changes clear workspace readers and retire captures"
                <| fun () ->
                    let loaded = first ()
                    let id, loading = request WorkspaceOperation.Capture [ "path", json "a.fs" ] loaded

                    let moved =
                        act (ClientAction.SetBinding(Some(absolutePath "/other"), None, None)) loading

                    let received =
                        receive
                            id
                            (WorkspaceResponseFixtures.captureFile "token" (absolutePath "/project/a.fs") "hello")
                            moved

                    Expect.isNone
                        (readerPanelFor "draft" received)
                        "old file reader no longer represents current workspace"

                    Expect.isFalse
                        (ClientState.hasPendingCapture "draft" received)
                        "retired capture cannot block sending"

                    Expect.isEmpty
                        (ClientState.conversation received).references
                        "late capture cannot enter the new workspace draft"

                testCase "covered directory response is applied before Back"
                <| fun () ->
                    let opened =
                        act
                            (ClientAction.OpenPanel PanelKind.Files)
                            (ClientState.create (absolutePath "/project") "draft")

                    let id = opened.panel.Value.request.Value
                    let covered = act (ClientAction.OpenPanel PanelKind.Status) opened
                    let loaded = receive id (directoryPage "next" [ "a.fs" ]) covered

                    Expect.equal
                        (loaded.panels[opened.activePanel.Value].tree.pages[(absolutePath "/project")].items
                         |> List.length)
                        1
                        "covered owner receives page"

                    let returned = act ClientAction.ClosePanel loaded
                    let id, loading = request WorkspaceOperation.List [ "cursor", json "next" ] returned
                    let covered = act (ClientAction.OpenPanel PanelKind.Status) loading
                    let completed = receive id (directoryPage "" [ "b.fs" ]) covered
                    let returned = act ClientAction.ClosePanel completed

                    Expect.equal
                        (returned.panel.Value.tree.pages[(absolutePath "/project")].items |> List.length)
                        2
                        "Back retains both pages"

                testCase "Git continuation rejects changed version repository total cursor and repeated entries"
                <| fun () ->
                    let opened =
                        act
                            (ClientAction.OpenPanel PanelKind.Changes)
                            (ClientState.create (absolutePath "/project") "draft")

                    let loaded =
                        receive opened.panel.Value.request.Value (statusPage "v1" "next" 2 [ "a.fs" ]) opened

                    let valid = statusPage "v1" "" 2 [ "b.fs" ]

                    for data in
                        [ change "source_version" (Some(json "v2")) valid
                          change "repository" (Some(json (absolutePath "/other"))) valid
                          change "total_entries" (Some(json 3)) valid
                          statusPage "v1" "next" 2 [ "b.fs" ]
                          statusPage "v1" "" 2 [ "a.fs" ] ] do
                        let id, loading =
                            request WorkspaceOperation.GitStatus [ "cursor", json "next" ] loaded

                        let failed = receive id data loading

                        Expect.equal
                            failed.panel.Value.gitStatusEntries
                            loaded.panel.Value.gitStatusEntries
                            "failed page cannot replace accepted entries"

                        Expect.isSome failed.panel.Value.notice "failure stays with panel"
                        Expect.isFalse (failed.pending.ContainsKey id) "request finishes"

                testCase "malformed directory and wrong path preserve accepted listing"
                <| fun () ->
                    let opened =
                        act
                            (ClientAction.OpenPanel PanelKind.Files)
                            (ClientState.create (absolutePath "/project") "draft")

                    let loaded =
                        receive opened.panel.Value.request.Value (directoryPage "" [ "a.fs" ]) opened

                    for name, value in
                        [ "items", json "not-an-array"
                          "cursor", json 42
                          "complete", json false
                          "path", json (absolutePath "/other") ] do
                        let id, loading = request WorkspaceOperation.List [] loaded
                        let failed = receive id (change name (Some value) (directoryPage "" [])) loading

                        Expect.equal failed.panel.Value.tree.pages loaded.panel.Value.tree.pages "keep accepted listing"

                        Expect.isSome failed.notice "invalid response fails"
                        Expect.isFalse (failed.pending.ContainsKey id) "failed request retires"

                testCase "directory identity ignores an optional trailing separator"
                <| fun () ->
                    let opened =
                        act
                            (ClientAction.OpenPanel PanelKind.Files)
                            (ClientState.create (absolutePath "/project/") "draft")

                    let response =
                        change "path" (Some(json (absolutePath "/project/"))) (directoryPage "" [ "a.fs" ])

                    let loaded = receive opened.panel.Value.request.Value response opened
                    Expect.isNone loaded.panel.Value.notice "equivalent directory is accepted"
                    Expect.equal loaded.panel.Value.tree.pages.Count 1 "listing is installed"

                testCase "directory continuation requires its originating cursor"
                <| fun () ->
                    let opened =
                        act
                            (ClientAction.OpenPanel PanelKind.Files)
                            (ClientState.create (absolutePath "/project") "draft")

                    let loaded =
                        receive opened.panel.Value.request.Value (directoryPage "next" [ "a.fs" ]) opened

                    let id, loading = request WorkspaceOperation.List [ "cursor", json "other" ] loaded
                    let failed = receive id (directoryPage "" [ "b.fs" ]) loading

                    Expect.equal failed.panel.Value.tree.pages loaded.panel.Value.tree.pages "no mismatched merge"

                    Expect.isSome failed.notice "cursor mismatch is visible"

                testCase "capture rejects missing metadata wrong path range and version without adding references"
                <| fun () ->
                    let valid =
                        WorkspaceResponseFixtures.captureFile "token" (absolutePath "/project/a.fs") "hello"

                    for data in
                        [ json {| token = "token-only" |}
                          change "path" (Some(json (absolutePath "/project/b.fs"))) valid
                          change "byte_length" (Some(json 6)) valid
                          change "source_version" (Some(json (String.replicate 64 "0"))) valid
                          change "digest" (Some(json "invalid")) valid
                          change "preview_unavailable" (Some(json true)) valid ] do
                        let id, loading =
                            request
                                WorkspaceOperation.Capture
                                [ "path", json "a.fs" ]
                                (ClientState.create (absolutePath "/project") "draft")

                        let failed = receive id data loading
                        Expect.isEmpty (ClientState.conversation failed).references "no incomplete reference"
                        Expect.isSome failed.notice "capture failure is visible"
                        Expect.isFalse (failed.pending.ContainsKey id) "capture no longer blocks sending"

                testCase "text capture verifies exact selection size and source"
                <| fun () ->
                    let source =
                        json
                            {| kind = "text"
                               id = "selection"
                               version = "v1" |}

                    let valid = WorkspaceResponseFixtures.captureText "token" "你好" source
                    let fields = [ "text", json "你好"; "source", source ]
                    let initial = ClientState.create (absolutePath "/project") "draft"
                    let id, loading = request WorkspaceOperation.Capture fields initial
                    let accepted = receive id valid loading
                    Expect.hasLength (ClientState.conversation accepted).references 1 "valid text capture"

                    for name, value in
                        [ "byte_length", json 2
                          "source", json {| kind = "text"; id = "other" |}
                          "source_version", json "v2" ] do
                        let id, loading = request WorkspaceOperation.Capture fields initial
                        let failed = receive id (change name (Some value) valid) loading
                        Expect.isEmpty (ClientState.conversation failed).references "mismatched selection refused"
                        Expect.isSome failed.notice "failure is visible"

                testCase "workspace replies retain typed data and operation identity across transport"
                <| fun () ->
                    let search =
                        json
                            {| hits = [||]
                               continuation = (None: string option)
                               complete = true
                               skipped_excluded = 0
                               skipped_links = 0
                               skipped_binary = 0
                               skipped_oversized = 0 |}

                    let selected =
                        json
                            {| kind = "text"
                               id = "selected"
                               version = "v1" |}

                    let cases =
                        [ WorkspaceOperation.List, directoryPage "next" [ "a.fs" ]
                          WorkspaceOperation.Search, search
                          WorkspaceOperation.Preview, preview 0L 5L 5L "hello"
                          WorkspaceOperation.GitStatus, statusPage "v1" "next" 2 [ "a.fs" ]
                          WorkspaceOperation.GitDiff, diff 0L 5L 5L "hello"
                          WorkspaceOperation.Mkdir,
                          json
                              {| path = absolutePath "/project/new"
                                 created = true |}
                          WorkspaceOperation.Capture,
                          WorkspaceResponseFixtures.captureFile "file-token" (absolutePath "/project/a.fs") "hello"
                          WorkspaceOperation.Capture,
                          WorkspaceResponseFixtures.captureText "text-token" "hello" selected ]

                    for operation, data in cases do
                        let reply = WorkspaceResponseFixtures.decoded operation data
                        let wire = Protocol.encode (Notification.Workspace("reply", reply))

                        match ClientProtocol.decode 1_048_576 wire with
                        | Ok(Notification.Workspace(id, actual)) ->
                            Expect.equal id "reply" "identity is retained"
                            Expect.equal actual reply "typed data is retained"
                            Expect.equal (WorkspaceReply.operation actual) operation "operation is explicit"
                        | other -> failtestf "Typed reply failed: %A" other

                    let request =
                        Request.Workspace(
                            "reply",
                            { target = WorkspaceTarget.Directory(absolutePath "/project")
                              action = WorkspaceAction.List(".", None, 128, false) }
                        )

                    let mismatched = WorkspaceResponseFixtures.decoded WorkspaceOperation.Search search

                    Expect.isFalse
                        (Response.matches request (Notification.Workspace("reply", mismatched)))
                        "another operation cannot satisfy the request"

                    for operation in [ "unknown"; "" ] do
                        let wire =
                            JsonSerializer.Serialize
                                {| kind = "workspace"
                                   id = "reply"
                                   operation = operation
                                   items = search |}

                        match ClientProtocol.decode 4096 wire with
                        | Ok(Notification.Problem problem) ->
                            Expect.equal problem.id (Some "reply") "invalid operation retains correlation"
                        | other -> failtestf "Invalid operation accepted: %A" other

                testCase "non-text contracts require fields and distinguish skipped search content from pagination"
                <| fun () ->
                    let capture =
                        WorkspaceResponseFixtures.captureFile "token" (absolutePath "/project/a.fs") "hello"

                    let search =
                        json
                            {| hits = [||]
                               continuation = (None: string option)
                               complete = false
                               skipped_excluded = 1
                               skipped_links = 0
                               skipped_binary = 0
                               skipped_oversized = 0 |}

                    Expect.isError
                        (WorkspaceResponse.decode WorkspaceOperation.List (directoryPage "" [ "" ]))
                        "empty filename is invalid"

                    for operation, valid in
                        [ WorkspaceOperation.List, directoryPage "" [ "a.fs" ]
                          WorkspaceOperation.List, directoryPage "" [ " " ]
                          WorkspaceOperation.GitStatus, statusPage "v1" "" 1 [ "a.fs" ]
                          WorkspaceOperation.Capture, capture
                          WorkspaceOperation.Search, search
                          WorkspaceOperation.Mkdir,
                          json
                              {| path = (absolutePath "/project/new")
                                 created = true |} ] do
                        Expect.isOk (WorkspaceResponse.decode operation valid) "valid response"

                        // The host omits these members when they have no value.
                        let optional =
                            set [ "cursor"; "continuation"; "repository"; "preview"; "source_version" ]

                        for field in
                            valid.EnumerateObject()
                            |> Seq.filter (fun field -> not (optional.Contains field.Name)) do
                            let missing = change field.Name None valid
                            Expect.isError (WorkspaceResponse.decode operation missing) ("required " + field.Name)

                            match WorkspaceResponseFixtures.notification operation "missing-field" missing with
                            | Notification.Problem problem ->
                                Expect.equal problem.id (Some "missing-field") "malformed data retires its own request"
                            | other -> failtestf "Missing field accepted: %A" other ] ]
