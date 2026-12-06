module Galatea.App.ClientOwnerTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.Tui.ClientRuntime
open Galatea.TestSupport

/// Exercise resource admission through the same event loop that owns input and frames.
type private ClientOwner(copy, ?preferencesPath, ?readPathPicker, ?delivery) =
    let peer = new ClientConnectionFixture()
    let lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
    let terminal = TerminalInteractionTests.TestPresentation()

    let owner =
        ClientRun(
            terminal.Device,
            (fun _ text _ ->
                Task.FromResult(copy text |> Result.map (fun () -> defaultArg delivery ClipboardDelivery.Native))),
            preferencesPath,
            "/private/tmp",
            "source",
            peer.Connection,
            lifetime.Token,
            AvatarView.create,
            ?readPathPicker = readPathPicker,
            frameCommitted = terminal.CommitFrame
        )

    let running = owner.Run(terminal.Attach, Seq.empty)
    let ui = terminal.App.Value

    member _.Invoke(action: ClientRun -> 'T, ?cancellation: CancellationToken) : Task<'T> =
        task {
            let token = defaultArg cancellation lifetime.Token

            let completion =
                TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)

            let! accepted =
                ui.PostAsync(
                    (fun () ->
                        try
                            completion.TrySetResult(action owner) |> ignore
                        with failure ->
                            completion.TrySetException failure |> ignore),
                    token
                )

            Expect.isTrue accepted "live client accepts the operation"
            return! completion.Task.WaitAsync(token)
        }

    member this.Snapshot(?cancellation) =
        this.Invoke((fun run -> run.State), ?cancellation = cancellation)

    member _.Terminal = terminal
    member _.Push text = terminal.Push text
    member _.Notify event = peer.Notify(event, lifetime.Token)

    member _.WaitForFocus(key) =
        terminal.WaitForFocusedMetric(key, lifetime.Token)

    member _.Stop() =
        task {
            lifetime.Cancel()
            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
        }

    member _.FinalState =
        Expect.isTrue running.IsCompleted "read the final snapshot after the owner stops"
        owner.State

    interface IAsyncDisposable with
        member this.DisposeAsync() =
            ValueTask(
                task {
                    try
                        do! this.Stop()
                    finally
                        (peer :> IDisposable).Dispose()
                        lifetime.Dispose()
                }
                :> Task
            )

let private completion () =
    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

let private integrationTests =
    testList
        "integration"
        [
            testCaseTask "setup without services reports the failure and remains dismissible"
            <| fun () ->
                task {
                    use client = new ClientOwner(fun _ -> Ok())
                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    client.Push "/setup\r"
                    do! client.Terminal.WaitFor("Setup services are unavailable", stop.Token)
                    let! snapshot = client.Snapshot()
                    Expect.isNone snapshot.setup.Value.loading "the missing service answered the pending read"
                    client.Push "\u001b"
                    do! client.Terminal.WaitForAbsent("Setup services are unavailable", stop.Token)
                }
            testCaseTask "clipboard output pipe IOException cannot replace the helper result"
            <| fun () ->
                task {
                    use stream =
                        { new MemoryStream() with
                            override _.CopyToAsync(_, _, _) =
                                Task.FromException(IOException "pipe closed during teardown")
                        }

                    let result: Result<unit, string> = Error "helper exited with code 1"
                    do! ClientClipboard.drainOutput stream CancellationToken.None

                    Expect.equal
                        result
                        (Error "helper exited with code 1")
                        "the original outcome is returned after drain"
                }
            testCaseTask
                "path picker keeps controls stable, recovers from read failures, and cancels superseded or closed reads"
            <| fun () ->
                task {
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                    let firstRead, firstCanceled = completion (), completion ()
                    let lastRead, lastCanceled = completion (), completion ()
                    let directory = Path.Combine(Path.GetTempPath(), "galatea-owner-picker")

                    let folder =
                        {
                            path = Path.Combine(directory, "assets")
                            name = "assets"
                            kind = PathEntryKind.Directory
                            hidden = false
                        }

                    let file =
                        {
                            path = Path.Combine(directory, "avatar.pmx")
                            name = "avatar.pmx"
                            kind = PathEntryKind.File
                            hidden = false
                        }

                    let listing directory entries =
                        Ok(
                            PathPickerReadResult.Directory(
                                {
                                    directory = directory
                                    entries = entries
                                    truncated = false
                                },
                                None
                            )
                        )

                    let blockingRead
                        (token: CancellationToken)
                        (started: TaskCompletionSource<unit>)
                        (canceled: TaskCompletionSource<unit>)
                        =
                        started.SetResult()

                        if not (token.WaitHandle.WaitOne(TimeSpan.FromSeconds 5.)) then
                            failtest "the filesystem read did not receive cancellation"

                        canceled.SetResult()
                        token.ThrowIfCancellationRequested()
                        listing directory []

                    let mutable visits = 0

                    let read request token =
                        match request with
                        | PathPickerRead.Start _ -> blockingRead token firstRead firstCanceled
                        | PathPickerRead.Home ->
                            visits <- visits + 1

                            match visits with
                            | 1 -> raise (Security.SecurityException("fixture rejected metadata access"))
                            | _ -> listing folder.path []
                        | PathPickerRead.List path when path = directory -> listing directory [ folder; file ]
                        | PathPickerRead.List _ -> blockingRead token lastRead lastCanceled
                        | _ -> failtestf "Unexpected request %O" request

                    use client = new ClientOwner((fun _ -> Ok()), readPathPicker = read)
                    let terminal = client.Terminal
                    let field = FormField.Avatar AvatarSettingField.Model
                    let button = PanelKeys.button PanelKind.PathPicker

                    let act action =
                        client.Invoke(fun run -> run.Act action)

                    let browse action =
                        client.Invoke(fun run ->
                            run.Act(ClientAction.PanelMessage(run.State.panel.Value.scope, PanelMsg.PathPicker action)))

                    let shown text = terminal.WaitFor(text, deadline.Token)

                    let controls = [ "path-clear"; "path-home"; "path-hidden"; "path-all-files" ]

                    let bounds text =
                        terminal.WaitForFrame(
                            $"path picker with {text} and all four navigation controls",
                            (fun frame ->
                                let positions =
                                    controls |> List.choose (fun control -> frame.Bounds(button control))

                                if frame.ScreenContains text && positions.Length = controls.Length then
                                    Some(List.toArray positions)
                                else
                                    None),
                            deadline.Token
                        )

                    do! act (ClientAction.OpenAvatarSettings AvatarSettingField.Model)
                    do! act (ClientAction.BrowseSetting field)
                    do! firstRead.Task.WaitAsync deadline.Token
                    let! loading = bounds "Reading local filesystem"

                    Expect.equal (loading |> Array.map _.Y |> Set.ofArray |> Set.count) 1 "controls share one row"

                    do! browse PathPickerAction.Home
                    do! firstCanceled.Task.WaitAsync deadline.Token
                    let! failed = bounds "fixture rejected metadata access"
                    Expect.equal failed loading "the error row leaves control bounds unchanged"

                    do! browse PathPickerAction.Home
                    let! empty = bounds "No entries match."
                    Expect.equal empty loading "empty and loading states use the same control bounds"

                    let tree = PathPicker.listKey.terminalKey
                    do! terminal.WaitForFocusedMetric(tree, deadline.Token)
                    Expect.equal terminal.FocusedListItem (Some "../") "an empty directory selects its parent row"

                    do!
                        terminal.ClickControl(
                            tree,
                            deadline.Token,
                            whenFrame =
                                (fun frame ->
                                    frame.ScreenContains "No entries match." && frame.FocusedListItem = Some "../")
                        )

                    do! shown "avatar.pmx"
                    do! terminal.WaitForFocusedMetric(tree, deadline.Token)
                    let! populated = bounds "avatar.pmx"
                    Expect.equal populated loading "clicking the parent opens its listing without moving the action bar"

                    do! browse PathPickerAction.Home
                    do! shown "No entries match."
                    Expect.equal terminal.FocusedListItem (Some "../") "empty navigation selects the parent again"
                    client.Push "\r"
                    do! shown "avatar.pmx"

                    do! browse PathPickerAction.ToggleHidden
                    do! browse PathPickerAction.ToggleAllFiles
                    do! shown "Hide dotfiles"
                    do! shown "Matching files"
                    let! toggled = bounds "Matching files"
                    Expect.equal toggled loading "toggle labels leave control bounds unchanged"

                    client.Push "\u001b[B"

                    let! selectedFile =
                        TestWait.Until(
                            (fun () ->
                                terminal.FocusedListItem
                                |> Option.exists (fun item -> item.Contains("avatar.pmx"))),
                            TimeSpan.FromSeconds 3.
                        )

                    Expect.isTrue selectedFile "highlight has moved from the folder to the file"
                    let! fileSelected = bounds "avatar.pmx"
                    Expect.equal fileSelected loading "switching the selected entry leaves control bounds unchanged"

                    do! browse (PathPickerAction.Activate folder.path)
                    do! lastRead.Task.WaitAsync deadline.Token
                    do! act ClientAction.ClosePanel
                    do! lastCanceled.Task.WaitAsync deadline.Token
                    do! shown "Avatar model"
                }

            testCase "the owner transition preserves a hidden PMX stage on a failed color save"
            <| fun () ->
                let options =
                    AvatarSettingFields.defaultsForModel (Path.Combine(Path.GetTempPath(), "avatar.pmx"))

                let initial =
                    { ClientState.create (Path.GetTempPath()) "source" with
                        preferences =
                            { ClientPreferences.defaults with
                                avatar = Some options
                            }
                    }

                let act action state =
                    ClientTransition.update 0L (ClientEvent.Act action) state |> fst

                let stage =
                    initial
                    |> QueryResponseFixtures.withPmx options
                    |> act (ClientAction.Avatar(AvatarAction.SetUiHidden true))
                    |> act (ClientAction.Avatar(AvatarAction.Orbit(0.2f, 0.1f)))

                match
                    ClientTransition.update
                        0L
                        (ClientEvent.Act(ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor))
                        stage
                with
                | pending, [ ClientEffect.SavePreferences(id, saved) ] ->
                    Expect.equal saved.avatar.Value.Color StageColor.Mono "requested color"

                    let failed, effects =
                        ClientTransition.update 0L (ClientEvent.PreferencesSaved(id, Error "disk full")) pending

                    Expect.isEmpty effects "render worker remains in place"
                    Expect.equal failed.interaction.avatar stage.interaction.avatar "stage state is untouched"
                    Expect.equal failed.preferences stage.preferences "preference changes require a successful write"
                    Expect.equal failed.notice (Some "disk full") "error reaches the hidden stage"
                | _, effects -> failtestf "Expected a preference save, got %O" effects

            testCaseTask "unexpected preference save failures release the pending edit and allow retry"
            <| fun () ->
                task {
                    let path = Path.Combine(Path.GetTempPath(), "tui\u0000.json")
                    use client = new ClientOwner((fun _ -> Ok()), preferencesPath = path)
                    let model = Path.Combine(Path.GetTempPath(), "avatar.pmx")

                    let preferences: ClientPreferences =
                        { ClientPreferences.defaults with
                            avatar = Some(AvatarSettingFields.defaultsForModel model)
                        }

                    let error =
                        Expect.throwsC (fun () -> ClientPreferences.save path preferences |> ignore) (fun failure ->
                            Expect.isTrue
                                (failure :? ArgumentException)
                                "fixture reaches the worker exception boundary"

                            failure.Message)

                    let! initial = client.Snapshot()
                    let owner = FeedbackOwner.Local("source", ClientOperation.Preferences)

                    Expect.stringContains
                        initial.feedback.conditions[owner].text
                        error
                        "startup failure is attributed to preferences"

                    do! client.Invoke(fun run -> run.Act(ClientAction.OpenAvatarSettings AvatarSettingField.Model))

                    for _ in 1..2 do
                        let! id =
                            client.Invoke(fun run ->
                                run.Act(ClientAction.StepSetting(FormField.Notifications, 1))
                                let pending = run.State.preferencesPending.Value

                                run.Act(ClientAction.StepSetting(FormField.Notifications, -1))

                                Expect.equal
                                    run.State.preferencesPending
                                    (Some pending)
                                    "only the admitted save owns settlement"

                                pending.operation)

                        do!
                            waitUntil
                                (TimeSpan.FromSeconds 5.)
                                (fun token ->
                                    task {
                                        let! state = client.Snapshot(token)
                                        return state.preferencesPending.IsNone
                                    })
                                ("preference save " + id + " completes")

                        let! state = client.Snapshot()
                        Expect.equal state.preferences ClientPreferences.defaults "failed save preserves preferences"
                        Expect.equal state.panel.Value.name PanelKind.Settings "failed save keeps Config open"
                        Expect.stringContains state.notice.Value error "worker exception is visible"
                }
            testCaseTask "Escape and Ctrl+C clear the focused panel filter before closing it"
            <| fun () ->
                task {
                    use client = new ClientOwner(fun _ -> Ok())

                    let waitFor (predicate: ClientSnapshot -> bool) message =
                        let elapsed = Diagnostics.Stopwatch.StartNew()

                        let rec check () =
                            task {
                                let! snapshot = client.Snapshot()

                                if not (predicate snapshot) then
                                    if elapsed.Elapsed > TimeSpan.FromSeconds 3. then
                                        failtest message

                                    do! Task.Delay 20
                                    return! check ()
                            }

                        check ()

                    for kind, field in
                        [
                            PanelKind.Settings, Some FormField.SettingsFilter
                            PanelKind.Search, None
                            PanelKind.Tools, Some FormField.CapabilityQuery
                            PanelKind.Hub, Some FormField.HubQuery
                        ] do
                        for key in [ "\u001b"; "\u0003" ] do
                            do! client.Invoke(fun run -> run.Act(ClientAction.OpenPanel kind))

                            let queryText (state: ClientSnapshot) =
                                match state.panel with
                                | Some { state = PanelPage.Search local } -> local.query.Text
                                | _ ->
                                    field
                                    |> Option.map (fun field -> ClientState.pageText field "" state)
                                    |> Option.defaultValue ""

                            match field with
                            | Some field ->
                                do! client.Invoke(fun run -> run.Act(ClientAction.FocusPanelFilter field))
                                do! client.WaitForFocus(PanelKeys.entry kind field)
                            | None ->
                                do!
                                    waitFor
                                        (fun state ->
                                            state.panel
                                            |> Option.exists (fun panel ->
                                                state.focusOrigin.key = Some(panel.ControlKey "query")))
                                        "Search focuses its own editor"

                            client.Push "test filter"

                            do! waitFor (fun state -> queryText state = "test filter") "the editor receives typing"

                            client.Push key

                            do!
                                waitFor
                                    (fun state ->
                                        (state.panel |> Option.map _.name) = Some kind && queryText state = "")
                                    "the first key clears the filter and leaves its panel open"

                            client.Push key
                            do! waitFor (fun state -> state.panel.IsNone) "the next key closes the panel"
                }

            testCaseTask "the live conversation pins and jumps through earlier user prompts"
            <| fun () ->
                task {
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    use client = new ClientOwner(fun _ -> Ok())
                    let terminal = client.Terminal

                    let session =
                        { QueryResponseFixtures.snapshot "s" with
                            selector = "source"
                        }

                    do! client.Notify(ServerFrame.Event(HostEvent.Session session))

                    let first = HistoryResponseFixtures.user "s" "one" None 1L "\nFirst prompt"
                    let second = HistoryResponseFixtures.user "s" "two" (Some "one") 2L "Second prompt"
                    let third = HistoryResponseFixtures.user "s" "three" (Some "two") 3L "Third prompt"

                    for message in [ first; second; third ] do
                        do! client.Notify(ServerFrame.Event(HostEvent.Message message))

                    let stream =
                        [ for i in 1..35 -> $"Streaming paragraph %d{i}" ] |> String.concat "\n\n"

                    do! client.Notify(ServerFrame.Event(HostEvent.Delta("s", Some third.id, false, stream)))

                    let! initial, bounds =
                        terminal.WaitForFrame(
                            "streaming transcript tail",
                            (fun frame ->
                                frame.ClippedBounds "conversation"
                                |> Option.filter (fun _ -> frame.ScreenContains "Streaming paragraph 35")
                                |> Option.map (fun bounds -> frame, bounds)),
                            deadline.Token
                        )

                    Expect.isFalse (initial.ScreenContains "↑ ▐") "the streaming tail adds no sticky row"
                    terminal.Push(sprintf "\u001b[<64;%d;%dM" (bounds.X + 1) (bounds.Y + 4))

                    let sticky text =
                        terminal.WaitForFrame(
                            $"sticky prompt {text}",
                            (fun frame ->
                                frame.ClippedBounds "conversation"
                                |> Option.filter (fun bounds ->
                                    frame.FindText("↑ ▐ " + text, within = bounds) = Some(bounds.X, bounds.Y))
                                |> Option.map (fun bounds -> frame, bounds)),
                            deadline.Token
                        )

                    let! frame, bounds = sticky "Third prompt"
                    let rows = frame.Screen.Split '\n'
                    let firstRow = rows[bounds.Y].Substring bounds.X
                    Expect.stringStarts firstRow "↑ ▐ Third prompt" "fixed first row"
                    let mutable previous = bounds

                    for shown, target in [ "Second prompt", third; "First prompt", second ] do
                        terminal.ClickAt(previous.X, previous.Y)
                        let! _, bounds = sticky shown
                        previous <- bounds
                        let! snapshot = client.Snapshot()
                        let reader = snapshot.interaction.reader snapshot.readerKey

                        Expect.equal
                            reader.VisibleRows[0].style
                            UserDivider
                            "the opening rule is at the top of the transcript"

                        Expect.equal
                            reader.VisibleRows[0].entryId
                            ("input:" + target.id)
                            "click lands at the user message start"

                    terminal.ClickAt(previous.X, previous.Y)
                    do! terminal.WaitForAbsent("↑ ▐", deadline.Token)
                    let! snapshot = client.Snapshot()
                    let reader = snapshot.interaction.reader snapshot.readerKey
                    Expect.equal reader.Top 0 "the first prompt starts the viewport"
                    Expect.isNone reader.Selection "the fixed row does not participate in selection"
                }

            testCaseTask "deferred retained copy reports helper failure to its originating Session"
            <| fun () ->
                task {
                    let copies = ConcurrentQueue<string>()

                    use client =
                        new ClientOwner(fun text ->
                            copies.Enqueue text
                            Error "clipboard unavailable")

                    let session =
                        { QueryResponseFixtures.snapshot "s" with
                            selector = "source"
                        }

                    let parent = HistoryResponseFixtures.user "s" "prompt" None 1L "question"

                    let reply =
                        {
                            session = "s"
                            id = "reply"
                            parent = Some parent.id
                            sequence = 2L
                            body =
                                MessageContent.Assistant(
                                    {
                                        parts = [ HistoryPart.Text "preview" ]
                                        part_count = 1
                                        complete = false
                                    },
                                    None,
                                    []
                                )
                        }

                    do! client.Notify(ServerFrame.Event(HostEvent.Session session))
                    do! client.Notify(ServerFrame.Event(HostEvent.Message parent))
                    do! client.Notify(ServerFrame.Event(HostEvent.Message reply))

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 5.)
                            (fun token ->
                                task {
                                    let! state = client.Snapshot(token)
                                    return state.conversations["source"].items.ContainsKey "stream:prompt"
                                })
                            "the originating conversation receives the retained reply"

                    let! readId =
                        client.Invoke(fun run ->
                            run.Act(ClientAction.CopyItem("stream:prompt", CopyContent.Record RecordField.Text))

                            let id =
                                run.State.pending
                                |> Map.toSeq
                                |> Seq.pick (fun (id, pending) -> pending.recordRead |> Option.map (fun _ -> id))

                            run.Act(ClientAction.NewSession "elsewhere")
                            id)

                    do!
                        client.Notify(
                            ServerFrame.Reply(
                                HostReply.History(
                                    readId,
                                    "s",
                                    HistoryReply.RecordText
                                        {
                                            record = RecordId.create reply.id
                                            field = RecordField.Text
                                            range_start = 0L
                                            range_end = 9L
                                            total_bytes = 9L
                                            complete = true
                                            text = "full text"
                                        }
                                )
                            )
                        )

                    let owner = FeedbackOwner.Local("source", ClientOperation.Copy)

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 5.)
                            (fun token ->
                                task {
                                    let! state = client.Snapshot(token)
                                    return state.feedback.conditions.ContainsKey owner
                                })
                            "the clipboard helper failure reaches the originating Session"

                    let! failed = client.Snapshot()
                    Expect.equal failed.selected "elsewhere" "copy completion leaves the active Session alone"
                    Expect.equal (List.ofSeq copies) [ "full text" ] "the clipboard helper receives the complete text"

                    Expect.equal
                        failed.feedback.conditions[owner].target
                        (Some "source")
                        "the failure is scoped to the source"

                    Expect.isFalse
                        (failed.feedback.conditions.ContainsKey(FeedbackOwner.Local("elsewhere", ClientOperation.Copy)))
                        "the active Session owns no clipboard failure"
                }

            testCaseTask "clipboard admits one operation and shutdown joins it"
            <| fun () ->
                task {
                    use release = new ManualResetEventSlim()
                    let entered, exited = completion (), completion ()
                    let copies = ConcurrentQueue<string>()

                    use client =
                        new ClientOwner(
                            (fun text ->
                                copies.Enqueue text
                                entered.TrySetResult() |> ignore
                                release.Wait()
                                exited.TrySetResult() |> ignore
                                Ok())
                        )

                    try
                        do! client.Invoke(fun run -> run.Act(ClientAction.Copy "first"))
                        do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                        do! client.Invoke(fun run -> run.Act(ClientAction.Copy "second"))
                        Expect.equal (List.ofSeq copies) [ "first" ] "busy clipboard cannot launch another helper"
                        let stopping = client.Stop()
                        Expect.isFalse stopping.IsCompleted "shutdown waits for an admitted clipboard helper"
                        release.Set()
                        do! stopping
                        Expect.isTrue exited.Task.IsCompleted "the clipboard helper completes before shutdown"

                        Expect.isSome
                            client.FinalState.interaction.clipboardPending
                            "the stopped UI receives no late completion"
                    finally
                        release.Set()
                }
            testCaseTask "clipboard failure retains its origin and releases admission for retry"
            <| fun () ->
                task {
                    let mutable count = 0

                    use client =
                        new ClientOwner(
                            (fun _ ->
                                if Interlocked.Increment(&count) = 1 then
                                    Error "clipboard failed"
                                else
                                    Ok())
                        )

                    let! pending =
                        client.Invoke(fun run ->
                            run.Act(ClientAction.Copy "first")
                            run.State.interaction.clipboardPending.Value)

                    let operation, target = pending.operation, pending.target

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 5.)
                            (fun token ->
                                task {
                                    let! snapshot = client.Snapshot(token)
                                    return snapshot.interaction.clipboardPending.IsNone
                                })
                            "clipboard failure reaches its owner"

                    let! failed = client.Snapshot()

                    let failure =
                        failed.feedback.conditions[FeedbackOwner.Local(target, ClientOperation.Copy)]

                    Expect.equal
                        (failure.occurrence, failure.target, failure.text)
                        (operation, Some target, "clipboard failed")
                        "failure retains operation and origin"

                    do! client.Invoke(fun run -> run.Act(ClientAction.Copy "retry"))

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 5.)
                            (fun token ->
                                task {
                                    let! snapshot = client.Snapshot(token)
                                    return snapshot.interaction.clipboardPending.IsNone
                                })
                            "retry reaches completion"

                    let! recovered = client.Snapshot()
                    Expect.equal count 2 "the busy flag is released after failure"

                    Expect.isFalse
                        (recovered.feedback.conditions.ContainsKey(FeedbackOwner.Local(target, ClientOperation.Copy)))
                        "retry clears only its own failure"
                }
        ]


let private copyTests =
    let input final button x y =
        sprintf "\u001b[<%d;%d;%d%c" button (x + 1) (y + 1) final

    let failFrameCopy (terminal: TerminalInteractionTests.TestPresentation) token =
        task {
            let source = "Galatea"
            let label = "◇ " + source
            let! x, y = terminal.WaitForFrame(label, (fun frame -> frame.FindText label), token)
            let x = x + label.Length - source.Length

            terminal.Push(input 'M' 0 x y + input 'm' 0 (x + source.Length - 1) y)
            let! _ = terminal.WaitForBounds("copy.frame.retry", token)
            return source
        }

    testList
        "unit"
        [
            testCaseTask "the hidden-stage Retry copy sends the captured text and keeps the UI hidden"
            <| fun () ->
                task {
                    let copies = ConcurrentQueue<string>()

                    use pack = new CompanionPackFixture.PackFixture()
                    let preferencesPath = System.IO.Path.Combine(pack.Root, "tui.json")
                    let directory = System.IO.Path.Combine(pack.Root, "companions", "deepseek")
                    System.IO.Directory.CreateDirectory directory |> ignore

                    for path in System.IO.Directory.GetFiles pack.Root do
                        System.IO.File.Copy(path, System.IO.Path.Combine(directory, System.IO.Path.GetFileName path))

                    let preferences =
                        { ClientPreferences.defaults with
                            companion =
                                { CompanionOptions.defaults with
                                    Mode = CompanionMode.Off
                                }
                        }

                    match ClientPreferences.save preferencesPath preferences with
                    | Ok() -> ()
                    | Error reason -> failtest reason

                    use client =
                        new ClientOwner(
                            (fun text ->
                                copies.Enqueue text

                                if copies.Count = 1 then
                                    Error "Test clipboard failed."
                                else
                                    Ok()),
                            delivery = ClipboardDelivery.Terminal,
                            preferencesPath = preferencesPath
                        )

                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let terminal = client.Terminal
                    let! source = failFrameCopy terminal deadline.Token
                    let! failed = client.Snapshot()

                    Expect.equal
                        (failed.interaction.frameCopyRetry |> Option.map snd)
                        (Some source)
                        "exact text survives failure"

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 5.)
                            (fun token ->
                                task {
                                    let! snapshot = client.Snapshot(token)
                                    return not snapshot.companionPacks.IsEmpty
                                })
                            "the companion pack is installed"

                    do!
                        client.Invoke(fun run ->
                            run.Act(ClientAction.StepSetting(FormField.Companion CompanionSettingField.Character, -1)))

                    let! _ = terminal.WaitForBounds(AvatarControl.Stage.key, deadline.Token)
                    do! client.Invoke(fun run -> run.Act(ClientAction.Avatar(AvatarAction.SetUiHidden true)))

                    do!
                        terminal.ClickControl(
                            "copy.frame.retry",
                            deadline.Token,
                            whenFrame = (fun frame -> frame.ScreenContains "[Esc show UI]")
                        )

                    do! terminal.WaitForNoBounds("copy.frame.retry", deadline.Token)
                    let! settled = client.Snapshot()
                    Expect.isTrue settled.interaction.avatar.Value.uiHidden "retry preserves the hidden stage"
                    Expect.equal (copies.ToArray()) [| source; source |] "the retry sends the same text once"
                }

            testCaseTask "Escape, selection copy, and retry stay clickable on a twenty-column panel"
            <| fun () ->
                task {
                    let copies = ConcurrentQueue<string>()

                    use client =
                        new ClientOwner(fun text ->
                            copies.Enqueue text

                            if copies.Count = 1 then
                                Error "Test clipboard failed."
                            else
                                Ok())

                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let token = deadline.Token
                    let terminal = client.Terminal
                    let! source = failFrameCopy terminal token
                    terminal.Resize(20, 24)
                    do! client.Invoke(fun run -> run.Act(ClientAction.OpenPanel PanelKind.Rename))

                    let! opened = client.Snapshot(token)
                    let scope = opened.panel.Value.keyScope
                    let editor = scope.key "title"
                    do! terminal.WaitForFocusedMetric(editor, token)
                    terminal.Push("sample\u001b[1;2H")

                    let! frame, escape, selection, retry =
                        terminal.WaitForFrame(
                            "rename panel copy controls",
                            (fun frame ->
                                match
                                    frame.Bounds(scope.key "escape"),
                                    frame.Bounds(scope.key "copy-selection"),
                                    frame.Bounds(scope.key "retry-copy")
                                with
                                | Some escape, Some selection, Some retry -> Some(frame, escape, selection, retry)
                                | _ -> None),
                            token
                        )

                    for label, bounds in [ "[Esc Close]", escape; "[Copy selection]", selection; "[Retry copy]", retry ] do
                        Expect.equal
                            (frame.FindText(label, within = bounds))
                            (Some(bounds.X, bounds.Y))
                            "the whole control fits on screen"

                    terminal.ClickAt(retry.X, retry.Y)

                    do!
                        terminal.ClickControl(
                            scope.key "copy-selection",
                            token,
                            whenFrame = (fun frame -> frame.Bounds(scope.key "retry-copy").IsNone)
                        )

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 3.)
                            (fun _ -> Task.FromResult(copies.Count = 3))
                            "selection copy reaches the clipboard"

                    do! terminal.ClickControl(scope.key "escape", token)
                    do! terminal.WaitForNoBounds(scope.key "escape", token)

                    Expect.sequenceEqual
                        copies
                        [ source; source; "sample" ]
                        "both copy controls work from their visible cells"
                }

            testCaseTask
                "panel editor drag and double click copy, and the selection button works after keyboard selection"
            <| fun () ->
                task {
                    let copies = ConcurrentQueue<string>()

                    use client =
                        new ClientOwner(fun text ->
                            copies.Enqueue text

                            if copies.Count = 1 then
                                Error "Test clipboard failed."
                            else
                                Ok())

                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let terminal = client.Terminal
                    do! client.Invoke(fun run -> run.Act(ClientAction.OpenPanel PanelKind.Rename))
                    let! opened = client.Snapshot(deadline.Token)
                    let key = opened.panel.Value.ControlKey "title"
                    let copyKey = opened.panel.Value.ControlKey "copy-selection"
                    do! terminal.WaitForFocusedMetric(key, deadline.Token)
                    terminal.Push "alpha beta"

                    let! entry =
                        terminal.WaitForFrame(
                            "focused editor showing alpha beta",
                            (fun frame ->
                                frame.ClippedBounds key
                                |> Option.filter (fun bounds ->
                                    frame.FocusedEditor = Some("alpha beta", 10)
                                    && frame.FindText("alpha beta", within = bounds).IsSome)),
                            deadline.Token
                        )

                    let x, y = entry.X + 3, entry.Y

                    terminal.Push(input 'M' 0 x y + input 'm' 0 (x + 5) y)

                    let! selected =
                        terminal.WaitForFrame(
                            "editor selection and its copy button",
                            (fun frame -> frame.ClippedBounds copyKey |> Option.map (fun _ -> frame.FocusedSelection)),
                            deadline.Token
                        )

                    Expect.equal selected (Some("alpha", 5)) "mouse selection remains in the editor"

                    do!
                        waitUntil
                            (TimeSpan.FromSeconds 5.)
                            (fun token ->
                                task {
                                    let! snapshot = client.Snapshot(token)

                                    return
                                        snapshot.feedback.conditions.ContainsKey(
                                            FeedbackOwner.Local(snapshot.active.target, ClientOperation.Copy)
                                        )
                                })
                            "panel auto-copy failure reaches the client state"

                    do!
                        terminal.ClickControl(
                            copyKey,
                            deadline.Token,
                            whenFrame = (fun frame -> frame.FocusedSelection = Some("alpha", 5))
                        )

                    let waitForCopy count =
                        waitUntil
                            (TimeSpan.FromSeconds 5.)
                            (fun token ->
                                task {
                                    let! snapshot = client.Snapshot(token)
                                    return copies.Count = count && snapshot.interaction.clipboardPending.IsNone
                                })
                            "clipboard write settles"

                    do! waitForCopy 2

                    Expect.equal
                        terminal.FocusedSelection
                        (Some("alpha", 5))
                        "retry leaves editor text and selection intact"

                    let! keyboard =
                        terminal.WaitForFrame(
                            "editor copy button",
                            (fun frame ->
                                if frame.FocusedSelection = Some("alpha", 5) then
                                    frame.ClippedBounds copyKey
                                else
                                    None),
                            deadline.Token
                        )

                    let keySelection = "\u001b[F" + String.replicate 4 "\u001b[1;2D"
                    let button = input 'M' 0 keyboard.X keyboard.Y + input 'm' 0 keyboard.X keyboard.Y
                    terminal.Push(keySelection + button)
                    do! waitForCopy 3

                    let! keyboardSelection =
                        terminal.WaitForFrame(
                            "the editor keeps the keyboard selection",
                            (fun frame -> frame.FocusedSelection |> Option.filter (fst >> (=) "beta")),
                            deadline.Token
                        )

                    Expect.equal (fst keyboardSelection) "beta" "the committed editor shows the copied selection"

                    let! entry = terminal.WaitForDisplayedEditor(key, "alpha beta", deadline.Token)
                    let word = input 'M' 0 (entry.X + 4) entry.Y + input 'm' 0 (entry.X + 4) entry.Y
                    terminal.Push(word + word)
                    do! waitForCopy 4

                    Expect.equal
                        (copies.ToArray())
                        [| "alpha"; "alpha"; "beta"; "alpha" |]
                        "each gesture uses the selected text"

                    Expect.equal (terminal.FocusedEditor |> Option.map fst) (Some "alpha beta") "input stays unchanged"
                }
        ]

let tests = testList "client owner" [ integrationTests; copyTests ]
