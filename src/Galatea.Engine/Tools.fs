module internal Galatea.Engine.Tools

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Engine.JsonPrimitives

[<NoEquality; NoComparison>]
type Bindings =
    {
        meta: SessionMeta
        depth: int
        review: ReviewContext
        tracker: ModifiedTracker
        processes: ProcessTable
        agents: AgentTree
        hostEnv: Map<string, string>
        shellEnv: Map<string, string>
        mcp: McpManager
        searchCandidates: string -> CancellationToken -> Task<SearchCandidates>
        askUser: ToolCall -> string -> string list -> CancellationToken -> Task<ToolExecution>
        peers: unit -> (SessionId * string * SessionId option * string) list
        notify: NotificationTarget -> string -> string -> Result<int64 * NotificationReceipt, string>
        approve: ToolCall -> string -> CancellationToken -> Task<Result<unit, ToolExecution>>
        fetch: WebFetchRequest -> CancellationToken -> Task<Result<WebFetchResult, string>>
        spill: string -> byte[] -> Task<string>
    }

let private output content =
    {
        content = content
        isError = false
        images = []
        spillId = None
    }

let error text =
    ToolExecution.Replied { output text with isError = true }

let private reply s = ToolExecution.Replied(output s)

let result =
    function
    | Ok s -> reply s
    | Error e -> error e

let private json write =
    writeBytes write |> Encoding.UTF8.GetString

// Saved tool output is paged by line. Keep failures in the preview and schema fields
// on separate lines so later definitions remain addressable by read(output).
let private searchOutput (search: McpSearchResult) =
    let buffer = Buffers.ArrayBufferWriter<byte>()
    use w = new Utf8JsonWriter(buffer, JsonWriterOptions(Indented = true))
    w.WriteStartObject()

    objects w "errors" search.errors (fun w failure ->
        str w "server" failure.server
        str w "error" failure.error)

    objects w "tools" search.tools (fun w tool ->
        str w "qualifiedName" tool.qualifiedName
        str w "description" tool.description
        flag w "readOnly" tool.readOnly
        use schema = JsonDocument.Parse tool.inputSchema
        w.WritePropertyName "inputSchema"
        schema.RootElement.WriteTo w)

    w.WriteEndObject()
    w.Flush()
    Encoding.UTF8.GetString buffer.WrittenSpan

let private doneWith value = Task.FromResult value

let private postHook config hook answer (ct: CancellationToken) =
    task {
        use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
        deadline.CancelAfter 15000

        try
            return! Hooks.runPostToolUse config hook answer deadline.Token
        with :? OperationCanceledException when deadline.IsCancellationRequested ->
            // The tool has already completed. Keep its result even if feedback was interrupted.
            return HookOutcome.Warn "Post-tool hook cancelled or timed out."
    }

let private withFeedback b (answer: ToolOutput) feedback =
    task {
        let prefix (data: byte[]) limit =
            Encoding.UTF8.GetString(data, 0, Process.utf8PrefixLength data (min limit data.Length))

        match answer.spillId with
        | Some _ when String.IsNullOrEmpty feedback -> return answer
        | Some id ->
            let pointer = Spill.pointer id
            let available = Spill.inlineLimit - pointer.Length
            let extra = prefix (Encoding.UTF8.GetBytes("\n" + feedback)) available
            let remaining = available - Encoding.UTF8.GetByteCount extra

            let body =
                if answer.content.EndsWith(pointer, StringComparison.Ordinal) then
                    answer.content.Substring(0, answer.content.Length - pointer.Length)
                else
                    answer.content

            let preview = prefix (Encoding.UTF8.GetBytes body) remaining

            return
                { answer with
                    content = preview + extra + pointer
                }
        | None ->
            let content =
                [ answer.content; feedback ]
                |> List.filter (String.IsNullOrEmpty >> not)
                |> String.concat "\n"

            let data = Encoding.UTF8.GetBytes content

            if data.Length <= Spill.inlineLimit then
                return { answer with content = content }
            else
                let! id = b.spill (Guid.NewGuid().ToString("N") + ".txt") data
                let pointer = Spill.pointer id
                let marker = "\n[truncated]"

                let suffix =
                    if answer.content.EndsWith(marker, StringComparison.Ordinal) then
                        marker + pointer
                    else
                        pointer

                return
                    { answer with
                        content = prefix data (Spill.inlineLimit - suffix.Length) + suffix
                        spillId = Some id
                    }
    }

let private pathFrom b (value: string) =
    if value.Length > 4096 || value.Split('/').Length > 256 then
        invalid "Path too long."

    SafetyReview.expand b.review.home b.review.sharedDir b.review.writableDir b.meta.cwd value

let private processReply =
    function
    | Error e -> error e
    | Ok(r: ProcessReply) ->
        let status =
            match r.status with
            | ProcessStatus.Running -> "running"
            | ProcessStatus.Stalled -> "stalled"
            | ProcessStatus.Exited n -> $"exited {n}"

        let content =
            json (fun w ->
                str w "proc_id" r.procId
                str w "status" status
                str w "output" r.output
                flag w "truncated" r.truncated
                str w "log" (Path.GetFileName r.logPath))

        reply content

let private execute b call action approved (decision: ReviewDecision) ct =
    task {
        let files = b.review.filesDir
        let relative path = Path.GetRelativePath("/", path)

        let show text truncated =
            if truncated then text + "\n[truncated]" else text

        let slice response =
            response |> Result.map (fun (s: TextSlice) -> show s.text s.truncated) |> result

        let memoryText (s: MemorySnapshot) = s.sha256 + "\n" + s.content

        match action with
        | ToolAction.ReadList path ->
            return
                Workspace.listDir "/" (relative path) 512
                |> Result.map (fun r -> show (String.concat "\n" r.entries) r.truncated)
                |> result
        | ToolAction.ReadText(path, start, finish) ->
            return Workspace.readText "/" (relative path) start finish 32768 |> slice
        | ToolAction.ReadOutput(id, start, finish) ->
            return Workspace.readSpillOutput files id start finish 32768 |> slice
        | ToolAction.ReadSearch(path, pattern) ->
            let automatic = b.meta.autonomy <> Autonomy.Full && not approved
            let allow = SafetyReview.allowSearchPath b.review automatic

            let! source = b.searchCandidates path ct

            let candidates, wasTruncated =
                match source with
                | SearchCandidates.GitFiles files -> Some files, false
                | SearchCandidates.Walk -> None, false
                | SearchCandidates.TruncatedWalk -> None, true

            return
                Workspace.searchFiles "/" (relative path) pattern 100 (Some allow) candidates
                |> Result.map (fun r ->
                    let lines =
                        r.matches
                        |> List.map (fun m -> $"{m.path}:{m.line}: {m.text}")
                        |> String.concat "\n"

                    show lines (r.truncated || wasTruncated))
                |> result
        | ToolAction.ReadImage path ->
            match Workspace.readImage "/" (relative path) files (8 * 1024 * 1024) with
            | Error e -> return error e
            | Ok image ->
                return
                    ToolExecution.Replied
                        { output image.fileId with
                            images = [ image ]
                        }
        | (ToolAction.Edit _ | ToolAction.ShellExec _ | ToolAction.ShellSend _) when
            SafetyReview.writeBlocked b.review decision action
            ->
            return error "Read-only directory."
        | ToolAction.Edit req ->
            let change =
                match req with
                | EditRequest.Create(path, content) -> EditRequest.Create(relative path, content)
                | EditRequest.Delete path -> EditRequest.Delete(relative path)
                | EditRequest.Replace(path, edits) -> EditRequest.Replace(relative path, edits)

            let! edited = Workspace.editAsync "/" b.tracker change ct
            return result edited
        | ToolAction.ShellExec req ->
            let! response = b.processes.Exec(req, ct, plan = decision.plan)
            return processReply response
        | ToolAction.ShellSend(id, input, eof, wait, _) ->
            let! response = b.processes.Send(id, input, eof, wait, ct)
            return processReply response
        | ToolAction.ShellWait(id, wait, stall) ->
            let! response = b.processes.Wait(id, wait, stall, ct)
            return processReply response
        | ToolAction.ShellKill id ->
            let! killed = b.processes.Kill(id, 200)
            return result (Result.map (fun () -> "Killed.") killed)
        | ToolAction.AgentPeers ->
            return
                reply (
                    json (fun w ->
                        str w "writableDir" b.review.writableDir

                        objects w "peers" (b.peers ()) (fun w (id, name, parent, sharedDir) ->
                            str w "sessionId" id
                            str w "name" name

                            match parent with
                            | None -> w.WriteNull("parentId")
                            | Some parentId -> str w "parentId" parentId

                            str w "sharedDir" sharedDir))
                )
        | ToolAction.AgentNotify(target, path, summary) ->
            return
                b.notify target path summary
                |> Result.map (fun (seq, receipt) ->
                    json (fun w ->
                        number w "seq" seq

                        match receipt with
                        | NotificationReceipt.Direct status ->
                            str
                                w
                                "status"
                                (match status with
                                 | NotificationStatus.Delivered -> "Delivered"
                                 | NotificationStatus.QueueFull -> "QueueFull"
                                 | NotificationStatus.Offline -> "Offline")
                        | NotificationReceipt.Broadcast(delivered, full) ->
                            number w "delivered" (int64 delivered)
                            number w "queueFull" (int64 full)))
                |> result
        | ToolAction.AgentSpawn(requested, req) ->
            let! child = b.agents.SpawnPrepared(requested, req)

            return
                child
                |> Result.map (fun m ->
                    json (fun w ->
                        str w "name" req.name
                        str w "session_id" m.id

                        m.worktree
                        |> Option.iter (fun t ->
                            str w "branch" t.branch
                            str w "worktree_path" t.path)))
                |> result
        | ToolAction.AgentSend(name, text) ->
            let! sent = b.agents.Send(name, text)
            return result (Result.map (fun () -> "OK") sent)
        | ToolAction.AgentKill name ->
            let! killed = b.agents.Kill name
            return result (Result.map (fun () -> "OK") killed)
        | ToolAction.AgentWait(names, mode, timeout) ->
            let! answers = b.agents.Wait(names, mode, timeout, ct)

            return
                reply (
                    json (fun w ->
                        objects w "completed" answers (fun w (name, outcome) ->
                            str w "name" name

                            match outcome with
                            | Outcome.Finished s -> str w "answer" s
                            | Outcome.Failed e
                            | Outcome.NeedsUser e -> str w "error" e
                            | Outcome.Cancelled -> str w "error" "Cancelled"
                            | Outcome.Exhausted -> str w "error" "Exhausted"))
                )
        | ToolAction.Note _ -> return reply "Saved."
        | ToolAction.MemoryRead scope -> return Memory.read b.review.home scope |> Result.map memoryText |> result
        | ToolAction.MemoryUpdate(scope, hash, content) ->
            match! Memory.updateAsync b.review.home scope hash content ct with
            | Ok s -> return reply (memoryText s)
            | Error(MemoryError.Conflict s) -> return error ("Conflict. Latest memory: " + memoryText s)
            | Error MemoryError.TooLarge -> return error "Memory exceeds 8 KiB."
            | Error(MemoryError.Failed e) -> return error e
        | ToolAction.AskUser(prompt, options) -> return! b.askUser call prompt options ct
        | ToolAction.WebFetch uri ->
            let allow = Web.isHostAllowlisted b.review.config.webFetchAllowlist

            let req =
                {
                    url = uri.AbsoluteUri
                    timeoutMs = None
                    maxInlineBytes = Spill.inlineLimit
                    filesDir = Some b.review.filesDir
                    allowedHost =
                        if b.meta.autonomy <> Autonomy.Full && allow uri then
                            Some allow
                        else
                            None
                }

            let! fetched = b.fetch req ct

            return
                match fetched with
                | Error e -> error e
                | Ok r ->
                    ToolExecution.Replied
                        { output r.content with
                            spillId = r.spillId
                            isError = r.statusCode >= 400
                        }
        | ToolAction.ToolSearch(query, server, limit) ->
            let! found = b.mcp.SearchTools(query, server, limit, b.meta.readOnly, ct)
            return found |> Result.map searchOutput |> result
        | ToolAction.Mcp(name, _, arguments) ->
            let! response = b.mcp.CallTool(name, arguments, ct, filesDir = files)

            return
                match response with
                | Ok output -> ToolExecution.Replied output
                | Error e ->
                    ct.ThrowIfCancellationRequested()
                    error e
    }

let private invoke b (call: ToolCall) action (ct: CancellationToken) =
    task {
        let hook =
            {
                hostEnv = b.hostEnv
                cwd = b.meta.cwd
                call = call
                timeoutMs = None
            }

        let config = b.review.config

        let ask reason =
            task {
                let! answer = b.approve call reason ct
                return Result.map (fun () -> true) answer
            }

        try
            let! decision = SafetyReview.decide b.review b.meta.autonomy action ct

            let! permission =
                match decision.verdict with
                | ReviewVerdict.Deny reason -> doneWith (Error(error reason))
                | ReviewVerdict.AskUser reason -> ask reason
                | ReviewVerdict.Allow -> doneWith (Ok false)

            match permission with
            | Error refused -> return refused
            | Ok approved ->
                let! pre = Hooks.runPreToolUse config hook ct

                match pre with
                | HookOutcome.Block reason -> return error reason
                | HookOutcome.Allow feedback
                | HookOutcome.Warn feedback ->
                    let! verified =
                        match SafetyReview.verifyInspectedFiles decision with
                        | Ok() -> doneWith (Ok approved)
                        | Error reason -> ask reason

                    match verified with
                    | Error refused -> return refused
                    | Ok approved ->
                        ct.ThrowIfCancellationRequested()
                        let! execution = execute b call action approved decision ct

                        match execution with
                        | ToolExecution.NeedsUser _ -> return execution
                        | ToolExecution.Replied answer ->
                            let! post = postHook config hook answer ct

                            let after =
                                match post with
                                | HookOutcome.Allow msg -> msg
                                | HookOutcome.Block msg
                                | HookOutcome.Warn msg -> "Hook warning: " + msg

                            let messages =
                                [ feedback; after ]
                                |> List.filter (String.IsNullOrEmpty >> not)
                                |> String.concat "\n"

                            let! output = withFeedback b answer messages
                            return ToolExecution.Replied output
        with
        | :? IOException
        | :? InvalidDataException
        | :? UnauthorizedAccessException
        | :? ArgumentException as ex -> return error ex.Message
    }

// The provider sees the union of field names. Decode only an exact match for one variant.
type private Field = string * bool * string // key, required, schema

let private text = """{"type":"string"}"""
let private boolean = """{"type":"boolean"}"""
let private nonempty = """{"type":"string","minLength":1}"""
let private naturalRange = 0, Int32.MaxValue

let private intRange (low: int, high: int) =
    $"""{{"type":"integer","minimum":{low},"maximum":{high}}}"""

let private natural = intRange naturalRange

let private arrayOf (low: int, high: int) (schema: string) =
    $"""{{"type":"array","minItems":{low},"maxItems":{high},"items":{schema}}}"""

let private choices names =
    json (fun w ->
        str w "type" "string"
        strings w "enum" names)

let private checkFields (allowed: Field list) (root: JsonElement) =
    // Optional nulls are invalid too. The shared JSON parser already rejects duplicate keys.
    let mutable valid = true

    for p in root.EnumerateObject() do
        let known = List.exists (fun (key: string, _, _) -> p.NameEquals key) allowed
        valid <- valid && known && p.Value.ValueKind <> JsonValueKind.Null

    valid
    && List.forall (fun (key, needed, _) -> not needed || (tryGetProperty key root).IsSome) allowed

let private objectSchema (spec: Field list) =
    json (fun w ->
        str w "type" "object"

        fields w "properties" (fun w ->
            for key, _, schema in spec do
                ProviderCommon.raw w key schema)

        let required =
            List.choose (fun (key, needed, _) -> if needed then Some key else None) spec

        strings w "required" required
        flag w "additionalProperties" false)

let private contract spec decode =
    objectSchema spec,
    fun root ->
        if not (checkFields spec root) then
            invalid "Missing required or unexpected tool argument."

        decode root

let private byOp (variants: (string * Field list * (JsonElement -> ToolAction)) list) =
    let names = variants |> List.map (fun (op, _, _) -> op) |> List.distinct
    let op = "op", true, choices names
    let specs = variants |> List.map (fun (_, spec, _) -> spec)

    let required key =
        specs |> List.forall (List.exists (fun (k, needed, _) -> k = key && needed))

    let properties =
        List.concat specs
        |> List.distinctBy (fun (key, _, _) -> key)
        |> List.map (fun (key, _, schema) -> key, required key, schema)

    objectSchema (op :: properties),
    fun root ->
        let name = getString "op" root

        let matches (key, spec, _) =
            key = name && checkFields (op :: spec) root

        match List.tryFind matches variants with
        | Some(_, _, decode) -> decode root
        | None -> invalid $"Unknown operation or invalid fields for '{name}'."

let private nonblank v =
    match asString v with
    | s when String.IsNullOrWhiteSpace s -> invalid "Expected non-empty text."
    | s -> s

let private bounded (low, high) key root =
    match tryGetProperty key root |> Option.map _.GetInt32() with
    | Some n when n < low || n > high -> invalid $"Expected an integer between {low} and {high}."
    | n -> n

let private getNatural = bounded naturalRange

let private arrayItems (low, high) decode (v: JsonElement) =
    let count = v.GetArrayLength()

    if count < low || count > high then
        invalid $"Expected between {low} and {high} items."

    items decode v

let private choice entries key root =
    tryGetString key root
    |> Option.map (fun value ->
        List.tryPick (fun (name, item) -> if name = value then Some item else None) entries
        |> Option.defaultWith (fun () -> invalid $"Invalid choice '{value}'."))

let private targetPath b r = pathFrom b (getString "path" r)

let private read b =
    let scope r =
        pathFrom b (defaultArg (tryGetString "path" r) ".")

    let lines = [ "start_line", false, natural; "end_line", false, natural ]

    let first, last = getNatural "start_line", getNatural "end_line"

    byOp
        [
            "list", [ "path", false, text ], scope >> ToolAction.ReadList
            "text", ("path", true, text) :: lines, fun r -> ToolAction.ReadText(targetPath b r, first r, last r)
            "search",
            [ "path", false, text; "pattern", true, text ],
            fun r -> ToolAction.ReadSearch(scope r, getString "pattern" r)
            "output",
            ("id", true, text) :: lines,
            fun r -> ToolAction.ReadOutput(Storage.safeName (getString "id" r), first r, last r)
            "image", [ "path", true, text ], targetPath b >> ToolAction.ReadImage
        ]

let private edit b =
    let target = "path", true, text
    let pair = [ "old", true, text; "new", true, text ]

    let span r =
        {
            oldText = getString "old" r
            newText = getString "new" r
        }

    let item, decode = contract pair span
    let count = 1, Int32.MaxValue

    let replace r edits =
        ToolAction.Edit(EditRequest.Replace(targetPath b r, edits))

    byOp
        [
            "create",
            [ target; "content", true, text ],
            fun r -> ToolAction.Edit(EditRequest.Create(targetPath b r, getString "content" r))
            "replace", target :: pair, fun r -> replace r [ span r ]
            "replace",
            [ target; "edits", true, arrayOf count item ],
            fun r -> replace r (arrayItems count decode (property "edits" r))
            "delete", [ target ], targetPath b >> EditRequest.Delete >> ToolAction.Edit
        ]

let private enabled key r = tryGetBool key r = Some true

let private shell b =
    let wait = "wait_ms", false, natural
    let stall = "stall_timeout_ms", false, natural
    let procId = "proc_id", true, text

    let waitMs r =
        defaultArg (getNatural "wait_ms" r) 1000

    let timeout = getNatural "stall_timeout_ms"

    let exec r =
        ToolAction.ShellExec
            {
                cmd = getString "cmd" r
                cwd = pathFrom b (defaultArg (tryGetString "cwd" r) ".")
                waitMs = waitMs r
                pty = enabled "pty" r
                background = enabled "background" r
                stallTimeoutMs = timeout r
                env =
                    b.shellEnv
                    |> Map.add "GALATEA_SHARED" b.review.sharedDir
                    |> Map.add "GALATEA_SHARED_DIR" b.review.writableDir
                logDir = b.review.filesDir
            }

    let send r =
        let id = getString "proc_id" r
        let input = defaultArg (tryGetString "input" r) ""
        ToolAction.ShellSend(id, input, enabled "eof" r, waitMs r, b.processes.TryGetContext id)

    byOp
        [
            "exec",
            [
                "cmd", true, text
                "cwd", false, text
                wait
                "pty", false, boolean
                "background", false, boolean
                stall
            ],
            exec
            "send", [ procId; "input", false, text; "eof", false, boolean; wait ], send
            "wait", [ procId; wait; stall ], fun r -> ToolAction.ShellWait(getString "proc_id" r, waitMs r, timeout r)
            "kill", [ procId ], getString "proc_id" >> ToolAction.ShellKill
        ]

let private agent b =
    let context = [ "fresh", SpawnContext.Fresh; "fork", SpawnContext.Fork ]
    let mode = [ "any", WaitMode.Any; "all", WaitMode.All ]

    let autonomy =
        [
            for level in [ Autonomy.Ask; Autonomy.Auto; Autonomy.Full ] -> Config.autonomyName level, level
        ]

    let name = "name", true, text

    let spawn r =
        let req =
            {
                name = getString "name" r
                task = getString "task" r
                template = tryGetString "template" r
                worktree = enabled "worktree" r
                context = defaultArg (choice context "context" r) SpawnContext.Fresh
                cwd = tryGetString "cwd" r |> Option.map (pathFrom b)
                model = tryGetString "model" r
                readOnly = enabled "readonly" r
                autonomy = choice autonomy "autonomy" r
            }

        let effective = b.agents.PrepareSpawn req |> Result.defaultWith invalid
        ToolAction.AgentSpawn(defaultArg req.cwd b.meta.cwd, effective)

    let wait r =
        let names = tryGetProperty "names" r |> Option.map (items asString)
        let policy = defaultArg (choice mode "mode" r) WaitMode.Any
        ToolAction.AgentWait(names, policy, getNatural "timeout_ms" r)

    let notify r =
        let field key limit =
            let value = (getString key r).Trim()

            if value = "" || value.Contains '\000' || Encoding.UTF8.GetByteCount value > limit then
                invalid $"Invalid {key} (expected nonempty text up to {limit} bytes)."

            value

        let target =
            match field "target" 128 with
            | "@all" -> NotificationTarget.All
            | id -> NotificationTarget.Session id

        ToolAction.AgentNotify(target, field "path" 4096, field "summary" 2048)

    byOp
        [
            if b.depth < Agents.maxDepth then
                "spawn",
                [
                    name
                    "task", true, text
                    "template", false, text
                    "context", false, choices (List.map fst context)
                    "worktree", false, boolean
                    "cwd", false, text
                    "model", false, text
                    "readonly", false, boolean
                    "autonomy", false, choices (List.map fst autonomy)
                ],
                spawn

                "send",
                [ name; "message", true, text ],
                fun r -> ToolAction.AgentSend(getString "name" r, getString "message" r)

                "wait",
                [
                    "names", false, arrayOf naturalRange text
                    "mode", false, choices (List.map fst mode)
                    "timeout_ms", false, natural
                ],
                wait

                "kill", [ name ], getString "name" >> ToolAction.AgentKill
            "peers", [], fun _ -> ToolAction.AgentPeers
            "notify", [ "target", true, text; "path", true, text; "summary", true, text ], notify
        ]

let private memory b =
    let scopes =
        [
            "user", fun () -> MemoryScope.User
            "project", fun () -> MemoryScope.Project(Memory.projectIdForWorkspace b.meta.cwd)
        ]

    let scope = "scope", true, choices (List.map fst scopes)

    let readScope r =
        (choice scopes "scope" r |> required "scope") ()

    byOp
        [
            "read", [ scope ], readScope >> ToolAction.MemoryRead
            if not b.meta.readOnly then
                "update",
                [ scope; "sha256", false, text; "content", true, text ],
                fun r -> ToolAction.MemoryUpdate(readScope r, tryGetString "sha256" r, getString "content" r)
        ]

let private invokeMcp b readOnlyOnly (call: ToolCall) (qualifiedName, arguments: JsonElement) ct =
    let canonical =
        { call with
            name = qualifiedName
            args = arguments.GetRawText()
        }

    match Config.mcpServerForTool b.review.config.mcpServers canonical.name with
    | None -> doneWith (error "Expected mcp__<server>__<tool> for a configured MCP server.")
    | Some server when readOnlyOnly && not server.readOnly ->
        doneWith (error "This server is not read-only. Use mcp_call in a writable session.")
    | Some server -> invoke b canonical (ToolAction.Mcp(canonical.name, server.readOnly, arguments)) ct

let build (b: Bindings) : Tool list =
    let canWrite = not b.meta.readOnly

    let hasMcp =
        b.review.config.mcpServers
        |> List.exists (fun server -> canWrite || server.readOnly)

    let tool name description concurrency (schema, decode) run =
        let def =
            {
                spec =
                    {
                        name = name
                        description = description
                        schema = schema
                    }
                concurrency = concurrency
                decode =
                    fun raw ->
                        Storage.protect (fun () ->
                            parseObject (ReadOnlyMemory(Encoding.UTF8.GetBytes raw)) (fun args ->
                                struct (raw, decode args)))
                        |> Result.bind id
            }

        bind def (Some(fun id struct (raw, action) -> run { id = id; name = name; args = raw } action))
        |> Option.get

    let builtin name description concurrency contract =
        tool name description concurrency contract (invoke b)

    let optionCount = 0, 6

    let question r =
        let prompt = nonblank (property "prompt" r)

        let options =
            tryGetProperty "options" r |> Option.map (arrayItems optionCount nonblank)

        ToolAction.AskUser(prompt, defaultArg options [])

    let fetch r =
        ToolAction.WebFetch(Web.sanitizeUri (getString "url" r) |> Result.defaultWith invalid)

    let note (value: string) =
        if Encoding.UTF8.GetByteCount value > 4096 then
            invalid "Expected content up to 4 KiB."

        ToolAction.Note value

    [
        builtin
            "read"
            "List files, read text or images, search files by regex, or retrieve saved output."
            Parallel
            (read b)
        if canWrite then
            builtin
                "edit"
                "Always provide path. create requires only content, delete takes no other fields. For replace use either old and new together or a non-empty edits array of old/new pairs, never both or neither."
                Serial
                (edit b)

            builtin "shell" "Run commands and send input to, wait for, or stop processes." Serial (shell b)

        builtin
            "agent"
            (if b.depth >= Agents.maxDepth then
                 "Maximum depth reached. Use peers or notify."
             else
                 "Manage child agents, list peers, or send a notification.")
            Serial
            (agent b)

        builtin
            "note"
            "Save a working note of up to 4 KiB for continuation."
            Serial
            (contract [ "content", true, text ] (getString "content" >> note))
        builtin
            Agents.memoryTool
            (if canWrite then
                 "Read or update user or project memory."
             else
                 "Read user or project memory.")
            Serial
            (memory b)
        builtin
            Agents.askUserTool
            "Ask a question with up to six suggested answers. The user may also enter free text."
            Serial
            (contract [ "prompt", true, nonempty; "options", false, arrayOf optionCount nonempty ] question)
        builtin "web_fetch" "Fetch a public HTTP or HTTPS URL." Parallel (contract [ "url", true, text ] fetch)

        if hasMcp then
            let limits = 1, 64
            let maxResults = "max_results", false, intRange limits

            let search r =
                let query = defaultArg (tryGetString "query" r) ""
                let server = tryGetProperty "server" r |> Option.map nonblank
                ToolAction.ToolSearch(query, server, defaultArg (bounded limits "max_results" r) 32)

            builtin
                "tool_search"
                "Find MCP tools by name or description. Optionally filter by server. Returns qualified names, read-only flags, input schemas and server errors."
                Parallel
                (contract [ "query", false, text; "server", false, nonempty; maxResults ] search)

            let proxy =
                contract [ "name", true, text; "arguments", true, """{"type":"object"}""" ] (fun r ->
                    let args = property "arguments" r

                    if args.ValueKind <> JsonValueKind.Object then
                        invalid "Expected arguments to be an object."

                    getString "name" r, args.Clone())

            tool
                "mcp_read"
                "Call a read-only MCP tool in parallel by its mcp__<server>__<tool> name with an arguments object."
                Parallel
                proxy
                (invokeMcp b true)

            if canWrite then
                tool
                    "mcp_call"
                    "Call any MCP tool serially by its mcp__<server>__<tool> name with an arguments object."
                    Serial
                    proxy
                    (invokeMcp b false)
    ]
    |> List.filter (fun t -> b.depth = 0 || not (Agents.rootOnly.Contains (toolSpec t).name))
