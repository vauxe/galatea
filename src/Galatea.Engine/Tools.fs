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

// Each field contributes both its schema and its typed decoder. Operations share a flat
// provider schema, but only the fields of the selected form are admitted at runtime.
type private Field =
    {
        key: string
        schema: string
        mandatory: bool
    }

[<NoEquality; NoComparison>]
type private Form<'a> =
    {
        fields: Field list
        read: JsonElement -> 'a
    }

let private form construct =
    {
        fields = []
        read = fun _ -> construct
    }

let private add key mandatory schema decode args =
    {
        fields =
            {
                key = key
                schema = schema
                mandatory = mandatory
            }
            :: args.fields
        read = fun root -> args.read root (decode root)
    }

let private arg key (schema, decode) args =
    add key true schema (property key >> decode) args

let private opt key (schema, decode) args =
    add
        key
        false
        schema
        (fun (root: JsonElement) ->
            match root.TryGetProperty(key: string) with
            | false, _ -> None
            | true, value -> Some(decode value))
        args

// Group long forms without nesting curried decoder types beyond NativeAOT's expansion limit.
// Fields stay in reverse declaration order until the flat schema is emitted.
let private group part args =
    {
        fields = List.append part.fields args.fields
        read = fun root -> args.read root (part.read root)
    }

let private triple a b c = struct (a, b, c)

let private text = """{"type":"string"}""", asString

let private flagValue =
    """{"type":"boolean"}""", fun (v: JsonElement) -> v.GetBoolean()

let private nonempty =
    """{"type":"string","minLength":1}""",
    fun v ->
        let s = asString v

        if String.IsNullOrWhiteSpace s then
            invalid "Expected non-empty text."

        s

let private integer (low: int) (high: int) =
    json (fun w ->
        str w "type" "integer"
        number w "minimum" (int64 low)
        number w "maximum" (int64 high)),
    fun (v: JsonElement) ->
        let n = v.GetInt32()

        if n < low || n > high then
            invalid $"Expected an integer between {low} and {high}."

        n

let private natural = integer 0 Int32.MaxValue

let private choices entries =
    json (fun w ->
        str w "type" "string"
        strings w "enum" (List.map fst entries)),
    fun v ->
        let key = asString v

        List.tryPick (fun (name, value) -> if name = key then Some value else None) entries
        |> Option.defaultWith (fun () -> invalid $"Invalid choice '{key}'.")

let private arrayOf (low: int) (high: int) (schema, decode) =
    json (fun w ->
        str w "type" "array"
        number w "minItems" (int64 low)
        number w "maxItems" (int64 high)
        ProviderCommon.raw w "items" schema),
    fun (v: JsonElement) ->
        if v.GetArrayLength() < low || v.GetArrayLength() > high then
            invalid $"Expected between {low} and {high} items."

        items decode v

let private objectSchema fields =
    json (fun w ->
        str w "type" "object"

        JsonPrimitives.fields w "properties" (fun w ->
            for field in fields do
                ProviderCommon.raw w field.key field.schema)

        strings
            w
            "required"
            [
                for field in fields do
                    if field.mandatory then
                        field.key
            ]

        flag w "additionalProperties" false)

let private fits args (root: JsonElement) =
    let mutable valid = true

    for p in root.EnumerateObject() do
        if not (List.exists (fun field -> field.key = p.Name) args.fields) then
            valid <- false

    valid
    && List.forall (fun field -> not field.mandatory || (tryGetProperty field.key root).IsSome) args.fields

let private single args =
    objectSchema (List.rev args.fields),
    fun root ->
        if not (fits args root) then
            invalid "Missing required or unexpected tool argument."

        args.read root

let private operations (forms: (string * Form<'a>) list) =
    let ops = List.map fst forms |> List.distinct
    let op = choices [ for name in ops -> name, name ]

    let variants =
        forms
        |> List.map (fun (name, args) ->
            name,
            { args with
                fields =
                    {
                        key = "op"
                        mandatory = true
                        schema = fst op
                    }
                    :: List.rev args.fields
            })

    let properties =
        variants
        |> List.collect (fun (_, args) -> args.fields)
        |> List.distinctBy _.key
        |> List.map (fun field ->
            let mandatory =
                variants
                |> List.forall (fun (_, args) ->
                    args.fields |> List.exists (fun f -> f.key = field.key && f.mandatory))

            { field with mandatory = mandatory })

    objectSchema properties,
    fun root ->
        let name = getString "op" root

        match
            variants
            |> List.tryFind (fun (operation, args) -> name = operation && fits args root)
        with
        | Some(_, args) -> args.read root
        | None -> invalid $"Unknown operation or invalid fields for '{name}'."

let private read b =
    let path = pathFrom b
    let scope p = path (defaultArg p ".")

    let lines args =
        args |> opt "start_line" natural |> opt "end_line" natural

    operations
        [
            "list", form (scope >> ToolAction.ReadList) |> opt "path" text
            "text",
            form (fun p first last -> ToolAction.ReadText(path p, first, last))
            |> arg "path" text
            |> lines
            "search",
            form (fun p pattern -> ToolAction.ReadSearch(scope p, pattern))
            |> opt "path" text
            |> arg "pattern" text
            "output",
            form (fun id first last -> ToolAction.ReadOutput(Storage.safeName id, first, last))
            |> arg "id" text
            |> lines
            "image", form (path >> ToolAction.ReadImage) |> arg "path" text
        ]

let private edit b =
    let change f =
        form (fun path -> f (pathFrom b path)) |> arg "path" text

    let span oldText newText =
        { oldText = oldText; newText = newText }

    let pair args =
        args |> arg "old" text |> arg "new" text

    let replace path edits =
        ToolAction.Edit(EditRequest.Replace(path, edits))

    operations
        [
            "create",
            change (fun path content -> ToolAction.Edit(EditRequest.Create(path, content)))
            |> arg "content" text
            "replace",
            change (fun path oldText newText -> replace path [ span oldText newText ])
            |> pair
            "replace",
            change replace
            |> arg "edits" (arrayOf 1 Int32.MaxValue (form span |> pair |> single))
            "delete", change (EditRequest.Delete >> ToolAction.Edit)
        ]

let private shell b =
    let wait ms = defaultArg ms 1000
    let yes value = defaultArg value false

    let exec struct (cmd, cwd, ms) struct (pty, background, stall) =
        ToolAction.ShellExec
            {
                cmd = cmd
                cwd = pathFrom b (defaultArg cwd ".")
                waitMs = wait ms
                pty = yes pty
                background = yes background
                stallTimeoutMs = stall
                env =
                    b.shellEnv
                    |> Map.add "GALATEA_SHARED" b.review.sharedDir
                    |> Map.add "GALATEA_SHARED_DIR" b.review.writableDir
                logDir = b.review.filesDir
            }

    let send id input eof ms =
        ToolAction.ShellSend(id, defaultArg input "", yes eof, wait ms, b.processes.TryGetContext id)

    operations
        [
            "exec",
            form exec
            |> group (form triple |> arg "cmd" text |> opt "cwd" text |> opt "wait_ms" natural)
            |> group (
                form triple
                |> opt "pty" flagValue
                |> opt "background" flagValue
                |> opt "stall_timeout_ms" natural
            )
            "send",
            form send
            |> arg "proc_id" text
            |> opt "input" text
            |> opt "eof" flagValue
            |> opt "wait_ms" natural
            "wait",
            form (fun id ms stall -> ToolAction.ShellWait(id, wait ms, stall))
            |> arg "proc_id" text
            |> opt "wait_ms" natural
            |> opt "stall_timeout_ms" natural
            "kill", form ToolAction.ShellKill |> arg "proc_id" text
        ]

let private agent b =
    let field key limit (value: string) =
        let value = value.Trim()

        if value = "" || value.Contains '\000' || Encoding.UTF8.GetByteCount value > limit then
            invalid $"Invalid {key} (expected nonempty text up to {limit} bytes)."

        value

    let notify target path summary =
        let target =
            match field "target" 128 target with
            | "@all" -> NotificationTarget.All
            | id -> NotificationTarget.Session id

        ToolAction.AgentNotify(target, field "path" 4096 path, field "summary" 2048 summary)

    let spawn struct (name, task, template) struct (context, worktree, cwd) struct (model, readOnly, autonomy) =
        let req =
            {
                name = name
                task = task
                template = template
                worktree = defaultArg worktree false
                context = defaultArg context SpawnContext.Fresh
                cwd = Option.map (pathFrom b) cwd
                model = model
                readOnly = defaultArg readOnly false
                autonomy = autonomy
            }

        let effective = b.agents.PrepareSpawn req |> Result.defaultWith invalid
        ToolAction.AgentSpawn(defaultArg req.cwd b.meta.cwd, effective)

    let wait names mode timeout =
        ToolAction.AgentWait(names, defaultArg mode WaitMode.Any, timeout)

    let context = choices [ "fresh", SpawnContext.Fresh; "fork", SpawnContext.Fork ]
    let mode = choices [ "any", WaitMode.Any; "all", WaitMode.All ]

    let autonomy =
        choices
            [
                for level in [ Autonomy.Ask; Autonomy.Auto; Autonomy.Full ] -> Config.autonomyName level, level
            ]

    operations
        [
            if b.depth < Agents.maxDepth then
                "spawn",
                form spawn
                |> group (form triple |> arg "name" text |> arg "task" text |> opt "template" text)
                |> group (
                    form triple
                    |> opt "context" context
                    |> opt "worktree" flagValue
                    |> opt "cwd" text
                )
                |> group (
                    form triple
                    |> opt "model" text
                    |> opt "readonly" flagValue
                    |> opt "autonomy" autonomy
                )

                "send",
                form (fun name message -> ToolAction.AgentSend(name, message))
                |> arg "name" text
                |> arg "message" text

                "wait",
                form wait
                |> opt "names" (arrayOf 0 Int32.MaxValue text)
                |> opt "mode" mode
                |> opt "timeout_ms" natural

                "kill", form ToolAction.AgentKill |> arg "name" text
            "peers", form ToolAction.AgentPeers
            "notify", form notify |> arg "target" text |> arg "path" text |> arg "summary" text
        ]

let private memory b =
    let scope =
        choices
            [
                "user", fun () -> MemoryScope.User
                "project", fun () -> MemoryScope.Project(Memory.projectIdForWorkspace b.meta.cwd)
            ]

    operations
        [
            "read", form (fun get -> ToolAction.MemoryRead(get ())) |> arg "scope" scope
            if not b.meta.readOnly then
                "update",
                form (fun get hash content -> ToolAction.MemoryUpdate(get (), hash, content))
                |> arg "scope" scope
                |> opt "sha256" text
                |> arg "content" text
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
            (form note |> arg "content" text |> single)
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
            (form (fun prompt options -> ToolAction.AskUser(prompt, defaultArg options []))
             |> arg "prompt" nonempty
             |> opt "options" (arrayOf 0 6 nonempty)
             |> single)
        builtin
            "web_fetch"
            "Fetch a public HTTP or HTTPS URL."
            Parallel
            (form (Web.sanitizeUri >> Result.defaultWith invalid >> ToolAction.WebFetch)
             |> arg "url" text
             |> single)

        if
            b.review.config.mcpServers
            |> List.exists (fun server -> canWrite || server.readOnly)
        then
            let search query server limit =
                ToolAction.ToolSearch(defaultArg query "", server, defaultArg limit 32)

            builtin
                "tool_search"
                "Find MCP tools by name or description. Optionally filter by server. Returns qualified names, read-only flags, input schemas and server errors."
                Parallel
                (form search
                 |> opt "query" text
                 |> opt "server" nonempty
                 |> opt "max_results" (integer 1 64)
                 |> single)

            let arguments =
                """{"type":"object"}""",
                fun (v: JsonElement) ->
                    if v.ValueKind <> JsonValueKind.Object then
                        invalid "Expected arguments to be an object."

                    v.Clone()

            let proxy =
                form (fun name args -> name, args)
                |> arg "name" text
                |> arg "arguments" arguments
                |> single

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
