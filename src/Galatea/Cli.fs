module Galatea.Cli

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Net
open System.Runtime.ExceptionServices
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Engine
open Galatea.Server
open Galatea.ResultWorkflow

[<RequireQualifiedAccess>]
type TokenSource =
    | Default
    | File of string

[<NoComparison>]
type Connection =
    | Local
    | Standalone
    | Remote of Uri * TokenSource

type Session =
    | Create of SessionCreate
    | Resume of SessionId * Setting list * cwd: string option * template: string option

type OutputFormat =
    | Text
    | Json
    | StreamJson

type PrintOptions =
    {
        session: Session
        prompt: string option
        images: string list
        format: OutputFormat
        schema: string option
        maxTime: TimeSpan option
        maxTokens: int64 option
        fallbackModels: string list
    }

[<NoComparison>]
type Listener =
    {
        endpoint: IPEndPoint option
        tokenFile: string option
    }

[<NoComparison>]
type ServerCommand =
    | Start of foreground: bool * Listener
    | Status
    | Stop of ifIdle: bool
    | Restart of Listener

type AuthCommand =
    | Login
    | Logout
    | AuthStatus

type CleanTarget =
    | Prune
    | All
    | Delete of SessionId

[<NoComparison>]
type Command =
    | Print of Connection * PrintOptions
    | Interactive of Connection * Session * noAltScreen: bool
    | Background of Connection * SessionCreate * string
    | Agents of Connection
    | Logs of Connection * SessionId * follow: bool
    | StopSession of Connection * SessionId * delete: bool
    | Server of ServerCommand
    | Schedules of Connection * ScheduleOp
    | Auth of AuthCommand * string option
    | Setup
    | Doctor
    | Clean of CleanTarget
    | Help

let usage =
    """galatea [--session ID] [--agent NAME] [--cwd DIR] [--add-dir [--ro] DIR]
        [--model NAME] [--autonomy auto|ask|full] [--readonly] [--no-alt-screen]
        [--no-daemon] [--remote URL [--token-file PATH]]
        Remote authentication uses --token-file PATH, GALATEA_SERVER_TOKEN, or the local server.token.
galatea -p [session options] [-i|--image PATH] [--fallback-model NAMES]
        [--max-tokens N] [--max-time 30s|5m|1h] [--json-schema SCHEMA_OR_PATH]
        [--output-format text|json|stream-json] [PROMPT|-]
galatea --bg [--cwd DIR] [--model NAME] [--agent NAME] [--autonomy MODE] [--worktree] PROMPT
galatea attach ID | agents | logs ID [--follow] | stop ID [--delete]
galatea server start [--foreground] [--listen 127.0.0.1:PORT|[::1]:PORT] [--token-file PATH]
galatea server status | server stop [--if-idle]
galatea server restart [--listen 127.0.0.1:PORT|[::1]:PORT] [--token-file PATH]
        Port 0 requires server start --foreground.
galatea schedules list | schedules remove ID | schedules run ID
galatea schedules add --id ID (--cron EXPR | --once ISO8601) [--cwd DIR]
        [--readonly] [--model NAME] [--agent NAME] PROMPT
galatea auth login|status|logout [AUTH_FILE] | setup | doctor | clean [--all | --session ID]"""

let private duration (text: string) =
    let value =
        if text.Contains ':' then
            match TimeSpan.TryParse(text, CultureInfo.InvariantCulture) with
            | true, t -> t.TotalMilliseconds
            | _ -> 0.
        else
            let n, ms =
                if text.EndsWith("ms", StringComparison.Ordinal) then
                    text[.. text.Length - 3], 1.
                elif text.EndsWith 's' then
                    text[.. text.Length - 2], 1000.
                elif text.EndsWith 'm' then
                    text[.. text.Length - 2], 60000.
                elif text.EndsWith 'h' then
                    text[.. text.Length - 2], 3600000.
                else
                    text, 1000.

            match Double.TryParse(n, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) with
            | true, v -> v * ms
            | _ -> 0.

    if value >= 1. && value <= float UInt32.MaxValue - 1. then
        Ok(TimeSpan.FromMilliseconds value)
    else
        Error "Expected a positive duration, e.g. 500ms, 30s, 5m or 1h."

let private remoteUrl (url: string) =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, NonNull u when
        u.Host <> ""
        && u.UserInfo = ""
        && u.Fragment = ""
        && u.Query = ""
        && (u.Scheme = "https" || (u.Scheme = "http" && u.IsLoopback))
        ->
        Ok u
    | _ -> Error "Expected an HTTPS server URL or loopback HTTP URL without credentials, query or fragment."

let private parseDate (value: string) =
    match DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) with
    | true, instant when value.Length >= 10 && value[4] = '-' && value[7] = '-' -> Ok(ScheduleTrigger.Once instant)
    | _ -> Error "Expected an ISO 8601 timestamp."

let private parseEndpoint (text: string) =
    match IPEndPoint.TryParse text with
    | true, NonNull ep when text = $"127.0.0.1:{ep.Port}" || text = $"[::1]:{ep.Port}" -> Ok ep
    | _ -> Error "Expected --listen 127.0.0.1:<port> or [::1]:<port>."

let private validId (id: string) =
    not (String.IsNullOrWhiteSpace id)
    && id <> "."
    && id <> ".."
    && not (id.Contains '/' || id.Contains '\\')

let parse (args: string array) : Result<Command, string> =
    let flags = Dictionary<string, string>(StringComparer.Ordinal)
    let images = ResizeArray<string>()
    let dirs = ResizeArray<string * bool>()
    let words = ResizeArray<string>()
    let has key = flags.ContainsKey key

    let get key =
        match flags.TryGetValue key with
        | true, v -> Some v
        | _ -> None

    let rec scan =
        function
        | [] -> Ok()
        | "--" :: rest ->
            words.AddRange rest
            Ok()
        | ("--add-dir" | "--image" | "-i" as key) :: rest ->
            let ro, rest =
                match key, rest with
                | "--add-dir", "--ro" :: tail -> true, tail
                | _ -> false, rest

            match rest with
            | value :: tail when not (String.IsNullOrWhiteSpace value || value.StartsWith('-')) ->
                if key = "--add-dir" then
                    dirs.Add(value, ro)
                else
                    images.Add value

                scan tail
            | _ -> Error $"Expected a path after {key}."
        | ("--agent" | "--cwd" | "--session" | "--model" | "--autonomy" | "--remote" | "--token-file" | "--output-format" | "--fallback-model" | "--max-time" | "--max-tokens" | "--json-schema" | "--listen" | "--id" | "--once" | "--cron" as key) :: rest ->
            match rest with
            | value :: tail when
                not (
                    String.IsNullOrWhiteSpace value
                    || value.StartsWith("--", StringComparison.Ordinal)
                    || value = "-p"
                    || value = "-i"
                )
                ->
                if flags.TryAdd(key, value) then
                    scan tail
                else
                    Error $"Duplicate option {key}."
            | _ -> Error $"Expected a value after {key}."
        | ("-p" | "--bg" | "--no-daemon" | "--no-alt-screen" | "--readonly" | "--worktree" | "--delete" | "--follow" | "--foreground" | "--if-idle" | "--all" as key) :: rest ->
            if flags.TryAdd(key, "") then
                scan rest
            else
                Error $"Duplicate option {key}."
        | key :: _ when key <> "-" && key.StartsWith('-') -> Error $"Unknown option {key}."
        | word :: rest ->
            words.Add word
            scan rest

    let only (allowed: string list) =
        let keys =
            [
                yield! flags.Keys
                if images.Count > 0 then
                    "--image"
                if dirs.Count > 0 then
                    "--add-dir"
            ]

        match List.tryFind (fun key -> not (List.contains key allowed)) keys with
        | Some key -> Error $"Unexpected option {key}."
        | None -> Ok()

    let transport = [ "--remote"; "--token-file" ]

    let sessionFlags =
        [
            "--session"
            "--model"
            "--cwd"
            "--add-dir"
            "--agent"
            "--autonomy"
            "--readonly"
            "--no-daemon"
        ]

    let route () =
        match get "--remote", get "--token-file" with
        | None, None -> Ok(if has "--no-daemon" then Standalone else Local)
        | None, Some _ -> Error "--token-file requires --remote."
        | Some value, file ->
            let token =
                file |> Option.map TokenSource.File |> Option.defaultValue TokenSource.Default

            remoteUrl value |> Result.map (fun url -> Remote(url, token))

    let creation title =
        result {
            let! autonomy =
                get "--autonomy"
                |> traverseOption (function
                    | "ask" -> Ok Autonomy.Ask
                    | "auto" -> Ok Autonomy.Auto
                    | "full" -> Ok Autonomy.Full
                    | _ -> Error "Expected --autonomy auto|full|ask.")

            let remote = has "--remote"
            let cwd = defaultArg (get "--cwd") "."
            let! cwd = if remote then Ok cwd else HostPaths.resolveRealPath cwd

            let! addDirs =
                List.ofSeq dirs
                |> traverse (fun (path, ro) ->
                    if remote then
                        Ok(path, ro)
                    else
                        HostPaths.fullPath path |> Result.map (fun full -> full, ro))

            return
                {
                    cwd = cwd
                    model = get "--model"
                    readOnly = has "--readonly"
                    template = get "--agent"
                    env = if remote then Map.empty else Config.currentLaunchEnv ()
                    worktree = has "--worktree"
                    addDirs = addDirs
                    title = title
                    autonomy = autonomy
                }
        }

    let session () =
        result {
            let! spec = creation ""

            match get "--session" with
            | None -> return Create spec
            | Some id ->
                do! check (validId id) "Invalid session ID."

                let changes =
                    [
                        for model in Option.toList spec.model do
                            Setting.Model model
                        for mode in Option.toList spec.autonomy do
                            Setting.Autonomy mode
                        if spec.readOnly then
                            Setting.Plan true
                        for path, ro in spec.addDirs do
                            Setting.AddDir(path, ro)
                    ]

                return Resume(id, changes, get "--cwd" |> Option.map (fun _ -> spec.cwd), spec.template)
        }

    let listener () =
        result {
            let! endpoint = get "--listen" |> traverseOption parseEndpoint

            do!
                check
                    (has "--foreground" || not (endpoint |> Option.exists (fun ep -> ep.Port = 0)))
                    "Port 0 requires --foreground."

            do! check (endpoint.IsSome || not (has "--token-file")) "--token-file requires --listen."

            return
                {
                    endpoint = endpoint
                    tokenFile = get "--token-file"
                }
        }

    let routed allowed build =
        result {
            do! only (List.append allowed transport)
            let! target = route ()
            return build target
        }

    let simple cmd = only [] |> Result.map (fun () -> cmd)

    let parseCommand () =
        result {
            do! scan (List.ofArray args)
            let parts = List.ofSeq words

            match parts with
            | _ when has "-p" ->
                do!
                    only (
                        List.concat
                            [
                                sessionFlags
                                transport
                                [
                                    "-p"
                                    "--image"
                                    "--max-tokens"
                                    "--max-time"
                                    "--output-format"
                                    "--fallback-model"
                                    "--json-schema"
                                ]
                            ]
                    )

                do! check (parts.Length <= 1) "Expected at most one prompt."
                let! connection = route ()
                let! target = session ()

                let! format =
                    match get "--output-format" with
                    | None
                    | Some "text" -> Ok Text
                    | Some "json" -> Ok Json
                    | Some "stream-json" -> Ok StreamJson
                    | Some _ -> Error "Expected --output-format text|json|stream-json."

                let! tokens =
                    get "--max-tokens"
                    |> traverseOption (fun s ->
                        match Int64.TryParse s with
                        | true, n when n > 0L -> Ok n
                        | _ -> Error "Expected a positive token count.")

                let! time = get "--max-time" |> traverseOption duration

                let fallback =
                    get "--fallback-model"
                    |> Option.map (fun s -> s.Split(',', StringSplitOptions.TrimEntries) |> List.ofArray)
                    |> Option.defaultValue []

                do! check (List.forall (String.IsNullOrWhiteSpace >> not) fallback) "Empty fallback model."

                return
                    Print(
                        connection,
                        {
                            session = target
                            prompt = List.tryHead parts
                            images = List.ofSeq images
                            format = format
                            maxTime = time
                            maxTokens = tokens
                            schema = get "--json-schema"
                            fallbackModels = fallback
                        }
                    )
            | [ prompt ] when has "--bg" ->
                do! only (List.append [ "--bg"; "--agent"; "--cwd"; "--model"; "--autonomy"; "--worktree" ] transport)
                do! check (not (String.IsNullOrWhiteSpace prompt)) "Expected a prompt."
                let! target = route ()
                let! spec = creation (Tui.TranscriptPresentation.excerpt 80 prompt)
                return Background(target, spec, prompt)
            | [] ->
                do! only ("--no-alt-screen" :: List.append sessionFlags transport)
                let! target = route ()
                let! selection = session ()
                return Interactive(target, selection, has "--no-alt-screen")
            | [ "attach"; id ] when validId id ->
                return!
                    routed [ "--no-alt-screen" ] (fun c ->
                        Interactive(c, Resume(id, [], None, None), has "--no-alt-screen"))
            | [ "agents" ] -> return! routed [] Agents
            | [ "logs"; id ] when validId id -> return! routed [ "--follow" ] (fun c -> Logs(c, id, has "--follow"))
            | [ "stop"; id ] when validId id ->
                return! routed [ "--delete" ] (fun c -> StopSession(c, id, has "--delete"))
            | [ "server"; ("start" | "restart" as verb) ] ->
                do!
                    only (
                        if verb = "start" then
                            [ "--listen"; "--token-file"; "--foreground" ]
                        else
                            [ "--listen"; "--token-file" ]
                    )

                let! options = listener ()

                return
                    Server(
                        if verb = "start" then
                            Start(has "--foreground", options)
                        else
                            Restart options
                    )
            | [ "server"; "status" ] -> return! simple (Server Status)
            | [ "server"; "stop" ] ->
                do! only [ "--if-idle" ]
                return Server(Stop(has "--if-idle"))
            | [ "schedules"; "list" ] -> return! routed [] (fun c -> Schedules(c, ScheduleOp.List))
            | [ "schedules"; ("run" | "remove" as verb); id ] when validId id ->
                return!
                    routed [] (fun c ->
                        Schedules(
                            c,
                            if verb = "run" then
                                ScheduleOp.Run id
                            else
                                ScheduleOp.Remove id
                        ))
            | [ "schedules"; "add"; prompt ] ->
                do!
                    only (
                        List.append
                            [ "--id"; "--agent"; "--model"; "--cwd"; "--readonly"; "--once"; "--cron" ]
                            transport
                    )

                let! target = route ()
                let! id = get "--id" |> Option.filter validId |> ofOption "Expected --id ID."
                do! check (not (String.IsNullOrWhiteSpace prompt)) "Expected a prompt."

                let! trigger =
                    match get "--once", get "--cron" with
                    | Some time, None -> parseDate time
                    | None, Some expression ->
                        Cron.next expression DateTimeOffset.UtcNow
                        |> Result.map (fun _ -> ScheduleTrigger.Cron expression)
                    | _ -> Error "Choose exactly one of --cron and --once."

                let! spec = creation id

                return
                    Schedules(
                        target,
                        ScheduleOp.Add
                            {
                                id = id
                                session = spec
                                prompt = prompt
                                trigger = trigger
                                enabled = true
                            }
                    )
            | "auth" :: verb :: rest when rest.Length <= 1 ->
                let! action =
                    match verb with
                    | "login" -> Ok Login
                    | "logout" -> Ok Logout
                    | "status" -> Ok AuthStatus
                    | _ -> Error "Expected auth login|status|logout."

                return! simple (Auth(action, List.tryHead rest))
            | [ "setup" ] -> return! simple Setup
            | [ "doctor" ] -> return! simple Doctor
            | [ "clean" ] ->
                do! only [ "--all"; "--session" ]

                match has "--all", get "--session" with
                | false, Some id when validId id -> return Clean(Delete id)
                | _, Some _ -> return! Error "Expected clean [--all | --session ID]."
                | true, None -> return Clean All
                | false, None -> return Clean Prune
            | _ -> return! Error "Unknown command or invalid arguments. See galatea --help."
        }

    match args with
    | [| "--help" |]
    | [| "-h" |]
    | [| "help" |] -> Ok Help
    | _ -> parseCommand ()

// Model and tool text must not send terminal escape sequences to the user's console.
let display (text: string) =
    String.map
        (fun c ->
            if Char.IsControl c && c <> '\n' && c <> '\t' then
                '\uFFFD'
            else
                c)
        text

let fail (message: string) =
    Console.Error.WriteLine(display message)
    1

let private jsonLine write =
    Console.WriteLine(StrictJson.write write)

let boardTitle (entry: BoardEntry) =
    $"Board #{entry.seq} · {entry.author}{BoardEntry.mentionSuffix entry}"

let private emit (sessionId: string) (event: ServerEvent) =
    let line (agent: string) (kind: string) body =
        jsonLine (fun w ->
            w.WriteString("type", kind)
            w.WriteString("sessionId", sessionId)
            w.WriteString("agent", agent)
            body w)

    match event with
    | ServerEvent.Delta(agent, text) -> line agent "delta" (fun w -> w.WriteString("text", text))
    | ServerEvent.ToolEvent(agent, ToolEvent.Started call) ->
        line agent "tool-started" (fun w ->
            w.WriteString("callId", call.id)
            w.WriteString("name", call.name)
            w.WriteString("args", call.args))
    | ServerEvent.ToolEvent(agent, ToolEvent.Finished reply) ->
        line agent "tool-finished" (fun w ->
            w.WriteString("callId", reply.callId)
            w.WriteBoolean("isError", reply.output.isError)
            w.WriteString("text", reply.output.content))
    | ServerEvent.BoardPosted entry -> line entry.author "board-posted" (fun w -> BoardEntry.write w entry)
    | ServerEvent.Snapshot _
    | ServerEvent.ApprovalRequired _
    | ServerEvent.ApprovalResolved _
    | ServerEvent.StatusChanged _
    | ServerEvent.EntryCommitted _
    | ServerEvent.Completed _
    | ServerEvent.Error _ -> ()

let private finish (format: OutputFormat) (sessionId: string) (spent: int64) outcome =
    let name, code, text =
        match outcome with
        | Error "SessionBusy" -> "SessionBusy", 3, "SessionBusy"
        | Error message
        | Ok(Outcome.Failed message) -> "Failed", 1, message
        | Ok(Outcome.Finished text) -> "Finished", 0, text
        | Ok(Outcome.NeedsUser reason) -> "NeedsUser", 2, reason
        | Ok Outcome.Cancelled -> "Cancelled", 4, "Cancelled"
        | Ok Outcome.Exhausted -> "Exhausted", 4, "Exhausted"

    match format with
    | Text ->
        let output = if code = 0 then Console.Out else Console.Error

        output.WriteLine(
            if code = 0 && Console.IsOutputRedirected then
                text
            else
                display text
        )
    | Json
    | StreamJson ->
        jsonLine (fun w ->
            if format = StreamJson then
                w.WriteString("type", "outcome")

            w.WriteString("sessionId", sessionId)
            w.WriteString("outcome", name)
            w.WriteString("text", text)
            w.WriteNumber("spentTokens", spent))

    code

let readPrompt (value: string option) (ct: CancellationToken) =
    task {
        let! prompt =
            task {
                match value with
                | Some text when text <> "-" -> return text
                | None when not Console.IsInputRedirected ->
                    return raise (InvalidDataException "Expected a prompt or redirected stdin.")
                | None
                | Some _ ->
                    use input = Console.OpenStandardInput()

                    let! bytes =
                        BoundedIO.readStreamUsing
                            1048576L
                            (fun () -> InvalidDataException "Prompt exceeds 1 MiB.")
                            (fun buffer -> input.ReadAsync(buffer, ct))

                    return Utf8.decode bytes
            }

        if String.IsNullOrWhiteSpace prompt then
            raise (InvalidDataException "Expected a nonempty prompt.")

        return prompt
    }

let requireAccepted reply =
    match reply with
    | CommandReply.Accepted -> ()
    | CommandReply.Refused message -> raise (InvalidDataException message)
    | CommandReply.BoardPosted _
    | CommandReply.Forked _
    | CommandReply.Answer _ -> raise (InvalidDataException "Unexpected server reply.")

let selectSession (client: EngineClient) selection ct =
    task {
        match selection with
        | Create spec ->
            let! session = client.createSession spec ct
            return session.meta.id
        | Resume(id, settings, cwd, template) ->
            // Session workspaces and templates are immutable once the session exists.
            if cwd.IsSome || template.IsSome then
                let! roots = client.listSessions ct

                let session =
                    roots
                    |> List.tryFind (fun s -> s.meta.id = id)
                    |> Option.defaultWith (fun () -> raise (InvalidDataException "Unknown session."))

                if Option.exists ((<>) session.meta.cwd) cwd then
                    raise (InvalidDataException "--cwd differs from the existing session directory.")

                if template.IsSome && template <> session.meta.template then
                    raise (InvalidDataException "--agent differs from the existing session template.")

            for setting in settings do
                let! reply = client.sendCommand id (SessionCommand.UpdateSettings setting) ct
                requireAccepted reply

            return id
    }

let nextEvent (stream: IAsyncEnumerator<ServerEvent>) =
    task {
        let! more = stream.MoveNextAsync()

        if not more then
            raise (EndOfStreamException "Session event stream disconnected.")

        return stream.Current
    }

let subscribe (client: EngineClient) id after ct =
    (client.subscribe id after ct).GetAsyncEnumerator ct

let snapshot (stream: IAsyncEnumerator<ServerEvent>) =
    task {
        match! nextEvent stream with
        | ServerEvent.Snapshot state -> return state
        | ServerEvent.BoardPosted _
        | ServerEvent.EntryCommitted _
        | ServerEvent.Delta _
        | ServerEvent.ToolEvent _
        | ServerEvent.StatusChanged _
        | ServerEvent.Completed _
        | ServerEvent.Error _
        | ServerEvent.ApprovalRequired _
        | ServerEvent.ApprovalResolved _ -> return raise (InvalidDataException "Missing initial session snapshot.")
    }

let private runDirect (engine: SessionEngine) client format (request: HeadlessRequest) (ct: CancellationToken) =
    task {
        if format <> StreamJson then
            match engine.TryStartHeadless(request, ct) with
            | Error reason -> return Error reason
            | Ok work ->
                let! outcome = work
                return Ok outcome
        else
            use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
            let token = deadline.Token
            use stream = subscribe client request.sessionId Int64.MaxValue token
            let! _ = snapshot stream
            request.maxTime |> Option.iter deadline.CancelAfter

            match engine.TryStartHeadless(request, token) with
            | Error reason -> return Error reason
            | Ok work ->
                // Only admitted turns publish Completed, after their last queued event.
                try
                    let mutable reading = true

                    while reading do
                        let! event = nextEvent stream
                        emit request.sessionId event
                        reading <- not event.IsCompleted
                with ex ->
                    let cancelled = token.IsCancellationRequested
                    deadline.Cancel()
                    let! _ = work

                    if cancelled then
                        token.ThrowIfCancellationRequested()

                    ExceptionDispatchInfo.Throw ex

                let! outcome = work
                return Ok outcome
    }

let private entrySpend (entry: Entry) =
    match entry.event with
    | Event.ModelTurn(_, Some u)
    | Event.Compaction(_, _, Some u) -> u.input + u.output
    | Event.ModelTurn(_, None)
    | Event.Compaction(_, _, None)
    | Event.Input _
    | Event.Rewind _
    | Event.ToolResult _ -> 0L

let private cancelAndSettle (client: EngineClient) id =
    task {
        // The caller's deadline may already have torn down its SSE reader.
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
        let token = timeout.Token

        let settlement =
            task {
                try
                    let! _ = client.sendCommand id SessionCommand.Cancel token
                    ()
                // boundary: A lost cancel reply must not replace NeedsUser or Cancelled.
                with _ ->
                    ()

                token.ThrowIfCancellationRequested()
                use stream = subscribe client id Int64.MaxValue token
                let! state = snapshot stream
                let mutable settled = state.status = SessionStatus.Idle

                while not settled do
                    match! nextEvent stream with
                    | ServerEvent.Completed _
                    | ServerEvent.StatusChanged SessionStatus.Idle -> settled <- true
                    | ServerEvent.BoardPosted _
                    | ServerEvent.Snapshot _
                    | ServerEvent.EntryCommitted _
                    | ServerEvent.ApprovalRequired _
                    | ServerEvent.ApprovalResolved _
                    | ServerEvent.StatusChanged _
                    | ServerEvent.Delta _
                    | ServerEvent.ToolEvent _
                    | ServerEvent.Error _ -> ()
            }

        try
            do! settlement.WaitAsync token
        // boundary: Bound the entire exchange even if the transport is slow to observe cancellation.
        with _ ->
            Sync.observeFault settlement
    }

let private runConnected (client: EngineClient) format (request: HeadlessRequest) charge (ct: CancellationToken) =
    task {
        let id = request.sessionId
        use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
        let token = deadline.Token
        use stream = subscribe client id Int64.MaxValue token
        let! state = snapshot stream

        if state.status <> SessionStatus.Idle then
            return Error "SessionBusy"
        else
            let command =
                if
                    request.jsonSchema.IsSome
                    || not request.fallbackModels.IsEmpty
                    || request.maxTokens.IsSome
                then
                    SessionCommand.Print request
                else
                    SessionCommand.UserInput(request.prompt, request.media)

            // Wait for the admission decision even if the caller cancels in flight.
            // Only the client whose input was accepted may cancel the active turn.
            ct.ThrowIfCancellationRequested()
            use admission = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
            let! reply = client.sendCommand id command admission.Token

            match reply with
            | CommandReply.Refused why -> return Error why
            | CommandReply.BoardPosted _
            | CommandReply.Forked _
            | CommandReply.Answer _ -> return Error "Unexpected server reply."
            | CommandReply.Accepted ->
                request.maxTime |> Option.iter deadline.CancelAfter

                try
                    let mutable outcome = None

                    while outcome.IsNone do
                        token.ThrowIfCancellationRequested()
                        let! event = nextEvent stream

                        if format = StreamJson then
                            emit id event

                        match event with
                        | ServerEvent.EntryCommitted entry -> charge (entrySpend entry)
                        | ServerEvent.Completed value -> outcome <- Some value
                        | ServerEvent.ApprovalRequired req when req.sessionId <> id ->
                            let decision = Deny(Some("[Approval required] " + req.reason))

                            let! _ =
                                client.sendCommand id (SessionCommand.Approve(req.approvalId, decision)) token

                            ()
                        | ServerEvent.ApprovalRequired req ->
                            do! cancelAndSettle client id
                            outcome <- Some(Outcome.NeedsUser req.reason)
                        | ServerEvent.BoardPosted _
                        | ServerEvent.Snapshot _
                        | ServerEvent.ApprovalResolved _
                        | ServerEvent.StatusChanged _
                        | ServerEvent.Delta _
                        | ServerEvent.ToolEvent _
                        | ServerEvent.Error _ -> ()

                    return Ok outcome.Value
                with
                | :? OperationCanceledException
                | :? Net.Http.HttpRequestException
                | :? IOException when token.IsCancellationRequested ->
                    do! cancelAndSettle client id
                    return Ok Outcome.Cancelled
    }

let private initialId (options: PrintOptions) =
    match options.session with
    | Resume(id, _, _, _) -> id
    | Create _ -> ""

let startupFailure (options: PrintOptions) (error: exn) =
    let outcome =
        match error with
        | :? OperationCanceledException -> Outcome.Cancelled
        | _ -> Outcome.Failed error.Message

    finish options.format (initialId options) 0L (Ok outcome)

let print
    (options: PrintOptions)
    (client: EngineClient)
    (engine: SessionEngine option)
    (ct: CancellationToken)
    : Task<int> =
    task {
        let mutable id = initialId options

        let mutable spent = 0L

        let report outcome =
            let total =
                match engine with
                | None -> spent
                | Some e -> e.SpentTokens

            finish options.format id total outcome

        try
            let! prompt = readPrompt options.prompt ct

            let schema =
                options.schema
                |> Option.map (fun value ->
                    if value.TrimStart().StartsWith('{') then
                        value
                    else
                        BoundedIO.readUtf8File 65536 "JSON schema" value)

            let selection =
                match options.session with
                | Create spec ->
                    Create
                        { spec with
                            title = Tui.TranscriptPresentation.excerpt 80 prompt
                        }
                | Resume _ -> options.session

            let! sessionId = selectSession client selection ct
            id <- sessionId
            let media = ResizeArray<MediaRef>()

            for path in options.images do
                let bytes = BoundedIO.readDirectFile (8 * 1024 * 1024) "Image" path
                let! image = client.uploadMedia id { bytes = bytes } ct
                media.Add image

            let request =
                {
                    sessionId = id
                    prompt = prompt
                    media = List.ofSeq media
                    jsonSchema = schema
                    maxTime = options.maxTime
                    maxTokens = options.maxTokens
                    fallbackModels = options.fallbackModels
                }

            let! outcome =
                match engine with
                | Some owner -> runDirect owner client options.format request ct
                | None -> runConnected client options.format request (fun n -> spent <- spent + n) ct

            return report outcome
        with
        | :? OperationCanceledException -> return report (Ok Outcome.Cancelled)
        // A locked journal can refuse the subscription or a settings update before submission.
        | :? IOException
        | :? InvalidDataException as ex -> return report (Error ex.Message)
        // boundary: Even I/O failures must produce one terminal record in machine-readable modes.
        | ex -> return report (Ok(Outcome.Failed ex.Message))
    }

let showEntry (entry: Entry) =
    let content =
        function
        | ContentBlock.Text t -> t
        | ContentBlock.Opaque _ -> ""

    let text =
        match entry.event with
        | Event.Input(source, text, _) -> (if source = User then "user " else "notice ") + text
        | Event.ModelTurn(turn, _) ->
            match turn with
            | TurnContent.FinalText blocks
            | TurnContent.Truncated blocks -> "assistant " + String.concat "" (List.map content blocks)
            | TurnContent.ToolCalls blocks ->
                blocks
                |> List.map (function
                    | TurnBlock.Content c -> content c
                    | TurnBlock.Call c -> $"{c.name} {c.args}")
                |> String.concat " "
            | TurnContent.Refused reason -> "refused " + reason
        | Event.ToolResult r -> $"tool {r.callId} {r.output.content}"
        | Event.Compaction(_, summary, _) -> "summary " + summary
        | Event.Rewind seq -> $"rewind {seq}"

    Console.WriteLine($"{entry.seq} {display text}")

let logs (client: EngineClient) id follow ct =
    task {
        if follow then
            use stream = subscribe client id 0L ct
            let! state = snapshot stream
            List.iter showEntry state.entries
            let mutable streaming = false

            while not ct.IsCancellationRequested do
                match! nextEvent stream with
                | ServerEvent.Delta(_, text) ->
                    streaming <- true
                    Console.Write(display text)
                | ServerEvent.EntryCommitted e ->
                    if streaming then
                        Console.WriteLine()

                    if not (streaming && e.event.IsModelTurn) then
                        showEntry e

                    streaming <- false
                | ServerEvent.ApprovalRequired a -> Console.WriteLine($"Approval required for {display a.action}")
                | ServerEvent.Error message -> Console.Error.WriteLine(display message)
                | ServerEvent.BoardPosted entry ->
                    if streaming then
                        Console.WriteLine()
                        streaming <- false

                    Console.WriteLine(display (boardTitle entry + " · " + entry.text))
                | ServerEvent.Snapshot _
                | ServerEvent.ToolEvent _
                | ServerEvent.ApprovalResolved _
                | ServerEvent.StatusChanged _
                | ServerEvent.Completed _ -> ()
        else
            let! history = client.getHistory id 0L ct
            List.iter showEntry history.entries

        return 0
    }

let agents (client: EngineClient) ct =
    task {
        let! roots = client.listSessions ct
        Console.WriteLine("id\tstatus\ttitle\tcwd\tmodel\tactive children")

        for s in roots do
            let m = s.meta

            let! children =
                task {
                    if s.status = SessionStatus.Idle then
                        return ""
                    else
                        let! state = client.getHistory m.id Int64.MaxValue ct

                        return
                            state.activeChildren
                            |> List.map (fun c -> $"{c.name} ({c.sessionId})")
                            |> String.concat ", "
                }

            let status =
                match s.status with
                | SessionStatus.Idle -> "Idle"
                | SessionStatus.Working -> "Working"
                | SessionStatus.NeedsApproval -> "NeedsApproval"

            Console.WriteLine(display $"{m.id}\t{status}\t{m.title}\t{m.cwd}\t{m.model}\t{children}")

        return 0
    }

let schedules (client: EngineClient) op ct =
    task {
        match! client.manageSchedules op ct with
        | ScheduleReply.Refused why -> return fail why
        | ScheduleReply.Started id ->
            Console.WriteLine id
            return 0
        | ScheduleReply.Entries entries ->
            for entry in entries do
                let trigger =
                    match entry.trigger with
                    | ScheduleTrigger.Once d -> d.ToString("O")
                    | ScheduleTrigger.Cron expression -> expression

                Console.WriteLine(
                    display $"{entry.id}\t{trigger}\t{entry.enabled}\t{entry.session.cwd}\t{entry.prompt}"
                )

            return 0
    }
