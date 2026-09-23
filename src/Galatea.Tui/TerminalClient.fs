namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol
open Hex1b
open Hex1b.Documents
open Hex1b.Events
open Hex1b.Input
open Hex1b.Widgets

module TerminalClient =
    let private safeText (text: string) =
        text
        |> Seq.filter (fun c -> not (Char.IsControl c) || c = '\n' || c = '\t')
        |> Seq.toArray
        |> String

    let private status state =
        match ClientState.selectedSession state with
        | None -> state.selected + " | new session | /help"
        | Some session ->
            let context =
                session.context.estimated_tokens
                |> Option.map (fun estimate -> sprintf "%d/%d context" estimate session.context.window_tokens)
                |> Option.defaultValue "context pending"

            let balance =
                session.balance
                |> Option.map (sprintf "%d tokens left")
                |> Option.defaultValue "no token budget"

            sprintf
                "%s | %s | %s | %s | %d running, %d blocked"
                session.selector
                session.state
                context
                balance
                session.running_calls
                session.blocked_calls.Length

    /// The same view and event loop runs against real terminals and the headless test terminal.
    let runWith
        (builder: Hex1bTerminalBuilder)
        workdir
        selector
        (connection: Connection)
        (cancellation: CancellationToken)
        =
        task {
            let events = Channel.CreateBounded<ClientEvent>(256)
            use reading = CancellationTokenSource.CreateLinkedTokenSource cancellation
            let post event = events.Writer.TryWrite event
            let mutable state = ClientState.create workdir selector
            // Framework editing state has one owner and survives freezing output and Session switches.
            let editors = Dictionary<string, EditorState>()
            let history = ResizeArray<string>()
            let mutable historyIndex = 0
            let mutable stopped = false

            let receive =
                task {
                    try
                        let mutable ended = false

                        while not ended do
                            let! packet = connection.Read reading.Token

                            match packet with
                            | Some(Ok notification) ->
                                do! events.Writer.WriteAsync(ClientEvent.Received notification, reading.Token)
                            | Some(Error detail) ->
                                do! events.Writer.WriteAsync(ClientEvent.Disconnected detail, reading.Token)
                                ended <- true
                            | None ->
                                do!
                                    events.Writer.WriteAsync(
                                        ClientEvent.Disconnected "Agent connection closed.",
                                        reading.Token
                                    )

                                ended <- true
                    with
                    | :? OperationCanceledException -> ()
                    | error -> post (ClientEvent.Disconnected error.Message) |> ignore
                }

            let mutable invalidate = ignore

            let view (ctx: RootContext) =
                let snapshot = state

                let editor =
                    match editors.TryGetValue snapshot.selected with
                    | true, value -> value
                    | _ ->
                        let value = EditorState(Hex1bDocument(""))
                        editors.Add(snapshot.selected, value)
                        value

                let submit body =
                    post (ClientEvent.Submitted(Guid.NewGuid().ToString("N"), body))

                let replace value =
                    editor.SelectAll()
                    editor.InsertText value

                let editorWidget =
                    ctx
                        .Editor(editor)
                        .WordWrap()
                        .InputBindings(fun bindings ->
                            bindings
                                .Key(Hex1bKey.Enter)
                                .Action(
                                    Action(fun () ->
                                        let body = editor.Document.GetText()

                                        if body.EndsWith('\\') then
                                            editor.SetCursorPosition(DocumentOffset(body.Length))
                                            editor.DeleteBackward()
                                            editor.InsertText "\n"
                                        elif submit body then
                                            if not (String.IsNullOrWhiteSpace body) then
                                                history.Add body

                                                if history.Count > 1000 then
                                                    history.RemoveAt 0

                                                historyIndex <- history.Count

                                            replace "")
                                )

                            bindings.Alt().Key(Hex1bKey.Enter).Action(Action(fun () -> editor.InsertText "\n"))
                            bindings.Key(Hex1bKey.Escape).Action(Action(fun () -> submit "/cancel" |> ignore))
                            bindings.Ctrl().Key(Hex1bKey.C).Action(Action(fun () -> submit "/quit" |> ignore))

                            bindings
                                .Key(Hex1bKey.UpArrow)
                                .Action(
                                    Action(fun () ->
                                        if editor.Document.Length = 0 && history.Count > 0 then
                                            historyIndex <- max 0 (historyIndex - 1)
                                            replace history[historyIndex]
                                        else
                                            editor.MoveCursor(CursorDirection.Up))
                                )

                            bindings
                                .Key(Hex1bKey.DownArrow)
                                .Action(
                                    Action(fun () ->
                                        if editor.Document.Length = 0 && historyIndex < history.Count - 1 then
                                            historyIndex <- historyIndex + 1
                                            replace history[historyIndex]
                                        else
                                            editor.MoveCursor(CursorDirection.Down))
                                ))

                let selected =
                    ClientState.selectedSession snapshot
                    |> Option.map _.session
                    |> Option.defaultValue snapshot.selected

                let streaming =
                    snapshot.streams
                    |> Map.toList
                    |> List.choose (fun ((session, _, _), stream) ->
                        if session <> selected then
                            None
                        else
                            Some((if stream.reasoning = "" then "" else "Reasoning…\n") + stream.text))
                    |> String.concat "\n"

                let rows = ResizeArray<Hex1bWidget>()

                if streaming <> "" then
                    rows.Add(ctx.Text(safeText streaming).FixedHeight(4))

                rows.Add(ctx.Text(safeText (status snapshot)))
                rows.Add(ctx.Text(">"))

                rows.Add(
                    ctx
                        .Pastable(editorWidget.FixedHeight(min 6 (max 2 editor.Document.LineCount)))
                        .OnPaste(
                            Func<PasteEventArgs, Task>(fun event ->
                                task {
                                    let! pasted = event.Paste.ReadToEndAsync(maxCharacters = 262144)
                                    editor.InsertText(pasted.Replace("\r\n", "\n").Replace("\r", "\n"))
                                    invalidate ()
                                })
                        )
                )

                ctx.VStack(fun _ -> rows.ToArray()) :> Hex1bWidget

            let ready =
                TaskCompletionSource<Hex1bApp * InlineTerminal>(TaskCreationOptions.RunContinuationsAsynchronously)

            let mutable configuredWorkload = None

            use terminal =
                builder
                    .WithHex1bApp(
                        Action<Hex1bAppOptions>(fun options ->
                            let inner =
                                (options.WorkloadAdapter |> Option.ofObj |> Option.get) :?> Hex1bAppWorkloadAdapter

                            let workload = new InlineTerminal(inner)
                            configuredWorkload <- Some workload
                            options.WorkloadAdapter <- workload
                            options.UseSoftWrapEmission <- true
                            options.EnableDefaultCtrlCExit <- false),
                        Func<Hex1bApp, Func<RootContext, Hex1bWidget>>(fun app ->
                            invalidate <- app.Invalidate
                            let workload = configuredWorkload.Value

                            workload
                                .Print("Galatea  ·  /help for commands  ·  Ctrl+C to leave", reading.Token)
                                .GetAwaiter()
                                .GetResult()

                            ready.TrySetResult(app, workload) |> ignore
                            Func<RootContext, Hex1bWidget>(view))
                    )
                    .Build()

            let dispatch =
                task {
                    let! app, workload = ready.Task.WaitAsync reading.Token
                    let localEvents = Queue<ClientEvent>()

                    let restoreDraft selector text =
                        let editor =
                            match editors.TryGetValue selector with
                            | true, editor -> editor
                            | _ ->
                                let editor = EditorState(Hex1bDocument(""))
                                editors.Add(selector, editor)
                                editor

                        let current = editor.Document.GetText()
                        editor.SelectAll()
                        editor.InsertText(text + (if current = "" then "" else "\n" + current))

                    while not stopped && not cancellation.IsCancellationRequested do
                        let! event =
                            if localEvents.Count > 0 then
                                ValueTask<ClientEvent>(localEvents.Dequeue())
                            else
                                events.Reader.ReadAsync reading.Token

                        let next, effects = ClientState.update event state
                        state <- next

                        let mutable processing = true

                        for effect in effects do
                            if processing then
                                match effect with
                                | ClientEffect.Print text -> do! workload.Print(safeText text, reading.Token)
                                | ClientEffect.Quit -> stopped <- true
                                | ClientEffect.RestoreDraft(selector, text) -> restoreDraft selector text
                                | ClientEffect.Send request ->
                                    try
                                        let! sent =
                                            connection
                                                .Send(request, cancellation)
                                                .WaitAsync(TimeSpan.FromSeconds(10.0), cancellation)

                                        match sent with
                                        | Ok() -> ()
                                        | Error problem ->
                                            localEvents.Enqueue(ClientEvent.Received(Notification.Problem problem))
                                    with error ->
                                        let disconnected, notices =
                                            ClientState.update (ClientEvent.Disconnected error.Message) state

                                        state <- disconnected
                                        processing <- false

                                        for notice in notices do
                                            match notice with
                                            | ClientEffect.Print text ->
                                                do! workload.Print(safeText text, reading.Token)
                                            | ClientEffect.RestoreDraft(selector, text) -> restoreDraft selector text
                                            | _ -> ()

                        app.Invalidate()

                    app.RequestStop()
                }

            try
                let! _ = terminal.RunAsync cancellation
                ()
            finally
                reading.Cancel()

            try
                do! dispatch
            with :? OperationCanceledException ->
                ()

            do! receive
        }

    let run workdir selector connection cancellation =
        runWith (Hex1bTerminal.CreateBuilder()) workdir selector connection cancellation

    let request (connection: Connection) maximumBytes json cancellation =
        task {
            match Protocol.decode maximumBytes json with
            | Error problem -> return Error problem.text
            | Ok request ->
                let id =
                    match request with
                    | Request.Message message -> message.id
                    | Request.Initialize(id, _)
                    | Request.Control(id, _)
                    | Request.Sessions id
                    | Request.Recall(id, _) -> id

                let! sent = connection.Send(request, cancellation)

                let mutable answer =
                    match sent with
                    | Ok() -> None
                    | Error problem -> Some(Ok(Protocol.encode (Notification.Problem problem)))

                while answer.IsNone do
                    let! packet = connection.Read cancellation

                    match packet with
                    | None -> answer <- Some(Error "Agent disconnected before acknowledging the request.")
                    | Some(Error detail) -> answer <- Some(Error detail)
                    | Some(Ok notification) ->
                        let matches =
                            match notification with
                            | Notification.Accepted(received, _, _, _)
                            | Notification.Query(_, received, _) -> received = id
                            | Notification.Problem problem -> problem.id = Some id
                            | _ -> false

                        if matches then
                            answer <- Some(Ok(Protocol.encode notification))

                return answer.Value
        }
