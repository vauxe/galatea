namespace Galatea.Tui

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol

type StreamText = { text: string; reasoning: string }

type ClientState =
    { selected: string
      workdir: string
      sessions: Map<string, SessionSnapshot>
      calls: Map<string, CallSnapshot>
      streams: Map<string * string * string, StreamText>
      known: Set<string>
      creating: Map<string, string>
      pending: Map<string, string>
      connected: bool }

[<RequireQualifiedAccess>]
type ClientEvent =
    | Received of Notification
    | Submitted of id: string * text: string
    | Disconnected of string

[<RequireQualifiedAccess>]
type ClientEffect =
    | Send of Request
    | Print of string
    | Quit

module ClientState =
    let create workdir selector =
        { selected = selector
          workdir = workdir
          sessions = Map.empty
          calls = Map.empty
          streams = Map.empty
          known = Set.empty
          creating = Map.empty
          pending = Map.empty
          connected = true }

    let selectedSession state =
        state.sessions
        |> Map.tryFind state.selected
        |> Option.orElseWith (fun () ->
            state.sessions
            |> Map.toSeq
            |> Seq.map snd
            |> Seq.tryFind (fun session -> session.selector = state.selected))

    let private request kind id fields =
        let root = JsonObject()
        root.Add("kind", JsonValue.Create(kind: string))
        root.Add("id", JsonValue.Create(id: string))

        for name, value in fields do
            root.Add(name, (value: JsonNode))

        JsonSerializer.SerializeToElement root

    let private text value =
        (JsonValue.Create(value: string) |> Option.ofObj |> Option.get) :> JsonNode

    let private strings values =
        JsonSerializer.SerializeToNode(values: string list)
        |> Option.ofObj
        |> Option.get

    let private control id state command fields =
        Request.Control(id, request "control" id ([ "session", text state.selected; "control", text command ] @ fields))

    let private recall id selector query =
        Request.Recall(id, request "recall" id ([ "session", text selector ] @ query))

    let private send id target state value =
        let creating =
            match value with
            | Request.Message message when message.workdir.IsSome -> state.creating.Add(id, target)
            | _ -> state.creating

        { state with
            creating = creating
            pending = state.pending.Add(id, target) },
        [ ClientEffect.Send value ]

    let private command id (body: string) state =
        let parts = body.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)
        let argument = if parts.Length > 1 then parts[1].Trim() else ""
        let error message = state, [ ClientEffect.Print message ]

        let sendControl name fields =
            send id state.selected state (control id state name fields)

        match parts[0] with
        | "/quit" -> state, [ ClientEffect.Quit ]
        | "/help" ->
            error
                "/new [selector] [workdir], /session <selector>, /sessions, /inspect [session], /search <text>, /pause, /resume, /cancel, /close, /compact, /goal <objective>|clear, /budget <tokens>, /model <model> [effort], /scope read-only|write, /resolve <call> <JSON fields>, /quit"
        | "/new" ->
            let args = argument.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)
            let selector = if args.Length > 0 then args[0] else "session-" + id
            let workdir = if args.Length > 1 then args[1] else state.workdir

            { state with
                selected = selector
                workdir = workdir },
            [ ClientEffect.Print("New session: " + selector) ]
        | "/session" when argument <> "" ->
            let next = { state with selected = argument }
            send id argument next (recall id argument [])
        | "/sessions" -> send id state.selected state (Request.Sessions id)
        | "/inspect" ->
            let selector = if argument = "" then state.selected else argument
            send id selector state (recall id selector [])
        | "/search" when argument <> "" ->
            send id state.selected state (recall id state.selected [ "query", text argument ])
        | "/pause"
        | "/resume"
        | "/cancel"
        | "/close"
        | "/compact" -> sendControl (parts[0].TrimStart('/')) []
        | "/goal" when argument = "clear" -> sendControl "goal" [ "clear", JsonValue.Create true ]
        | "/goal" when argument <> "" -> sendControl "goal" [ "objective", text argument ]
        | "/budget" ->
            match Int64.TryParse argument with
            | true, tokens when tokens >= 0L -> sendControl "budget" [ "tokens", JsonValue.Create tokens ]
            | _ -> error "Usage: /budget <nonnegative tokens>"
        | "/model" when argument <> "" ->
            let args = argument.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)

            sendControl
                "bind"
                ([ "model", text args[0] ]
                 @ if args.Length > 1 then
                       [ "reasoning_effort", text args[1] ]
                   else
                       [])
        | "/scope" when argument = "read-only" || argument = "write" ->
            match selectedSession state with
            | None -> error "Send a message first to create the Session."
            | Some session ->
                let scope =
                    if argument = "write" then
                        [ session.binding.workdir ]
                    else
                        []

                sendControl "bind" [ "write_scope", strings scope ]
        | "/resolve" ->
            let args = argument.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)

            if args.Length <> 2 then
                error "Usage: /resolve <call> <JSON fields>"
            else
                try
                    let root = JsonNode.Parse(args[1]) |> Option.ofObj |> Option.get
                    let fields = root.AsObject()
                    fields.Add("kind", text "control")
                    fields.Add("id", text id)
                    fields.Add("control", text "resolve")
                    fields.Add("call", text args[0])
                    send id state.selected state (Request.Control(id, JsonSerializer.SerializeToElement fields))
                with
                | :? ArgumentException
                | :? InvalidOperationException
                | :? JsonException -> error "Invalid resolve fields."
        | _ -> error "Unknown command or missing argument. Type /help."

    let private limit (value: string) =
        if value.Length <= 32768 then
            value
        else
            "…" + value[value.Length - 32768 ..]

    let private queryText kind (items: JsonElement) =
        let field (root: JsonElement) name =
            match root.TryGetProperty(name: string) with
            | true, value when value.ValueKind = JsonValueKind.String ->
                value.GetString() |> Option.ofObj |> Option.defaultValue ""
            | _ -> ""

        if kind = "sessions" && items.ValueKind = JsonValueKind.Array then
            items.EnumerateArray()
            |> Seq.map (fun item ->
                sprintf "%s  %s  %s" (field item "selector") (field item "state") (field item "session"))
            |> String.concat "\n"
        elif items.ValueKind = JsonValueKind.Object then
            match items.TryGetProperty "entries" with
            | true, entries when entries.ValueKind = JsonValueKind.Array ->
                entries.EnumerateArray()
                |> Seq.map (fun item -> sprintf "%s %s\n%s" (field item "kind") (field item "id") (field item "text"))
                |> String.concat "\n"
            | _ -> items.GetRawText()
        else
            items.GetRawText()

    let update event state =
        match event with
        | ClientEvent.Disconnected detail ->
            { state with
                connected = false
                streams = Map.empty },
            [ ClientEffect.Print("Disconnected: " + detail) ]
        | ClientEvent.Submitted(id, body) ->
            if body.StartsWith('/') then
                command id body state
            elif not state.connected then
                state, [ ClientEffect.Print "Disconnected; the message was not sent." ]
            elif String.IsNullOrWhiteSpace body then
                state, []
            else
                let next, effects =
                    send
                        id
                        state.selected
                        state
                        (Request.Message
                            { id = id
                              session = state.selected
                              text = body
                              workdir =
                                if state.known.Contains state.selected then
                                    None
                                else
                                    Some state.workdir
                              attachments = [] })

                { next with
                    known = next.known.Add state.selected },
                ClientEffect.Print("You [" + state.selected + "]: " + body) :: effects
        | ClientEvent.Received notification ->
            match notification with
            | Notification.Session snapshot ->
                { state with
                    sessions = state.sessions.Add(snapshot.session, snapshot)
                    known = state.known.Add(snapshot.session).Add(snapshot.selector) },
                []
            | Notification.Accepted(id, _, _, _) ->
                { state with
                    creating = state.creating.Remove id
                    pending = state.pending.Remove id },
                []
            | Notification.Problem problem ->
                let target =
                    problem.id |> Option.bind state.pending.TryFind |> Option.defaultValue "agent"

                let pending =
                    problem.id
                    |> Option.map state.pending.Remove
                    |> Option.defaultValue state.pending

                let creating =
                    problem.id
                    |> Option.map state.creating.Remove
                    |> Option.defaultValue state.creating

                let known =
                    problem.id
                    |> Option.bind state.creating.TryFind
                    |> Option.map state.known.Remove
                    |> Option.defaultValue state.known

                { state with
                    pending = pending
                    creating = creating
                    known = known },
                [ ClientEffect.Print("Problem [" + target + "]: " + problem.text) ]
            | Notification.Query(kind, id, items) ->
                match state.pending.TryFind id with
                | None -> state, []
                | Some target ->
                    { state with
                        pending = state.pending.Remove id },
                    [ ClientEffect.Print(kind + " [" + target + "]\n" + queryText kind items) ]
            | Notification.Delta(session, turn, attempt, reasoning, body) ->
                let ended =
                    state.calls.TryFind turn
                    |> Option.map (fun call -> call.attempt <> Some attempt || call.state <> "running")
                    |> Option.defaultValue true

                if ended then
                    state, []
                else
                    let key = session, turn, attempt

                    let previous =
                        state.streams.TryFind key |> Option.defaultValue { text = ""; reasoning = "" }

                    let next =
                        if reasoning then
                            { previous with
                                reasoning = limit (previous.reasoning + body) }
                        else
                            { previous with
                                text = limit (previous.text + body) }

                    { state with
                        streams = state.streams.Add(key, next) },
                    []
            | Notification.Call call ->
                match state.calls.TryFind call.call with
                | Some previous when previous.sequence > call.sequence -> state, []
                | _ ->
                    let streams =
                        state.streams
                        |> Map.filter (fun (_, turn, attempt) _ ->
                            turn <> call.call || (call.state = "running" && call.attempt = Some attempt))

                    let preview =
                        call.result
                        |> Option.orElse call.problem
                        |> Option.orElse call.arguments
                        |> Option.defaultValue ""

                    { state with
                        calls =
                            state.calls.Add(call.call, call)
                            |> Map.toSeq
                            |> Seq.sortByDescending (fun (_, value) -> value.sequence)
                            |> Seq.truncate 1024
                            |> Map.ofSeq
                        streams = streams },
                    [ ClientEffect.Print(
                          sprintf "[%s] %s %s %s\n%s" call.session call.target call.call call.state preview
                      ) ]
            | Notification.Reply(session, _, _, body, turn, attempt) ->
                let streams =
                    match turn, attempt with
                    | Some turn, Some attempt -> state.streams.Remove(session, turn, attempt)
                    | _ -> state.streams

                { state with streams = streams }, [ ClientEffect.Print("Agent [" + session + "]:\n" + body) ]
            | Notification.Goal(session, _, goal) ->
                let sessions =
                    state.sessions
                    |> Map.change session (Option.map (fun snapshot -> { snapshot with goal = Some goal }))

                { state with sessions = sessions },
                [ ClientEffect.Print(sprintf "Goal [%s]: %s — %s" session goal.state goal.reason) ]
