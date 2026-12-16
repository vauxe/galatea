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

let private result =
    function
    | Ok s -> reply s
    | Error e -> error e

let private json write =
    writeBytes write |> Encoding.UTF8.GetString

let private doneWith value = Task.FromResult value

let private flagArg key root =
    tryGetBool key root |> Option.defaultValue false

let private milliseconds name root =
    tryGetInt64 name root
    |> Option.map (fun n ->
        if n < 0L || n > int64 Int32.MaxValue then
            invalid $"Invalid {name}."
        else
            int n)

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

                return
                    { answer with
                        content = prefix data (Spill.inlineLimit - pointer.Length) + pointer
                        spillId = Some id
                    }
    }

let private pathFrom b (value: string) =
    if value.Length > 4096 || value.Split('/').Length > 256 then
        invalid "Path too long."

    SafetyReview.expand b.review.home b.review.sharedDir b.review.writableDir b.meta.cwd value

let private read b root =
    let path () = pathFrom b (getString "path" root)

    let scope () =
        pathFrom b (defaultArg (tryGetString "path" root) ".")

    let start, finish = milliseconds "start_line" root, milliseconds "end_line" root

    match getString "op" root with
    | "list" -> ToolAction.ReadList(scope ())
    | "search" -> ToolAction.ReadSearch(scope (), getString "pattern" root)
    | "text" -> ToolAction.ReadText(path (), start, finish)
    | "image" -> ToolAction.ReadImage(path ())
    | "output" -> ToolAction.ReadOutput(Storage.safeName (getString "id" root), start, finish)
    | _ -> invalid "Unknown read operation."

let private edit b root =
    let path = pathFrom b (getString "path" root)

    let span item =
        {
            oldText = getString "old" item
            newText = getString "new" item
        }

    let req =
        match getString "op" root with
        | "create" -> EditRequest.Create(path, getString "content" root)
        | "delete" -> EditRequest.Delete path
        | "replace" ->
            match tryGetProperty "edits" root with
            | Some _ when (tryGetProperty "old" root).IsSome || (tryGetProperty "new" root).IsSome ->
                invalid "Use one edit form."
            | Some itemsArray -> EditRequest.Replace(path, items span itemsArray)
            | None -> EditRequest.Replace(path, [ span root ])
        | _ -> invalid "Unknown edit operation."

    ToolAction.Edit req

let private shell b root =
    let wait = defaultArg (milliseconds "wait_ms" root) 1000
    let stall = milliseconds "stall_timeout_ms" root
    let proc () = getString "proc_id" root

    match getString "op" root with
    | "exec" ->
        let cwd = pathFrom b (defaultArg (tryGetString "cwd" root) ".")

        let req =
            {
                cmd = getString "cmd" root
                cwd = cwd
                waitMs = wait
                pty = flagArg "pty" root
                background = flagArg "background" root
                stallTimeoutMs = stall
                env =
                    b.shellEnv
                    |> Map.add "GALATEA_SHARED" b.review.sharedDir
                    |> Map.add "GALATEA_SHARED_DIR" b.review.writableDir
                logDir = b.review.filesDir
            }

        ToolAction.ShellExec req
    | "send" ->
        let id = proc ()
        let input = defaultArg (tryGetString "input" root) ""
        ToolAction.ShellSend(id, input, flagArg "eof" root, wait, b.processes.TryGetContext id)
    | "wait" -> ToolAction.ShellWait(proc (), wait, stall)
    | "kill" -> ToolAction.ShellKill(proc ())
    | _ -> invalid "Unknown shell operation."

let private agent b (root: JsonElement) =
    let op = getString "op" root
    let name () = getString "name" root

    match op with
    | "peers" -> ToolAction.AgentPeers
    | "notify" ->
        let field key limit =
            let value = (getString key root).Trim()

            if value = "" || value.Contains '\000' || Encoding.UTF8.GetByteCount value > limit then
                invalid $"Invalid {key} (expected nonempty text up to {limit} bytes)."

            value

        let target =
            match field "target" 128 with
            | "@all" -> NotificationTarget.All
            | id -> NotificationTarget.Session id

        ToolAction.AgentNotify(target, field "path" 4096, field "summary" 2048)
    | _ when b.depth >= Agents.maxDepth -> invalid "Maximum depth reached. Use peers or notify."
    | "spawn" ->
        let req =
            {
                name = name ()
                task = getString "task" root
                template = tryGetString "template" root
                worktree = flagArg "worktree" root
                context =
                    match tryGetString "context" root with
                    | None
                    | Some "fresh" -> SpawnContext.Fresh
                    | Some "fork" -> SpawnContext.Fork
                    | Some _ -> invalid "Invalid spawn context."
                cwd = tryGetString "cwd" root |> Option.map (pathFrom b)
                model = tryGetString "model" root
                readOnly = flagArg "readonly" root
                autonomy = tryGetString "autonomy" root |> Option.map Config.parseAutonomy
            }

        let effective = b.agents.PrepareSpawn req |> Result.defaultWith invalid
        ToolAction.AgentSpawn(defaultArg req.cwd b.meta.cwd, effective)
    | "send" -> ToolAction.AgentSend(name (), getString "message" root)
    | "kill" -> ToolAction.AgentKill(name ())
    | "wait" ->
        let names = tryGetProperty "names" root |> Option.map (items asString)
        let timeout = milliseconds "timeout_ms" root

        let mode =
            match tryGetString "mode" root with
            | None
            | Some "any" -> WaitMode.Any
            | Some "all" -> WaitMode.All
            | Some _ -> invalid "Invalid wait mode."

        ToolAction.AgentWait(names, mode, timeout)
    | _ -> invalid "Unknown agent operation."

let private memory b root =
    let scope =
        match getString "scope" root with
        | "user" -> MemoryScope.User
        | "project" -> MemoryScope.Project(Memory.projectIdForWorkspace b.meta.cwd)
        | _ -> invalid "Invalid memory scope."

    match getString "op" root with
    | "read" -> ToolAction.MemoryRead scope
    | "update" -> ToolAction.MemoryUpdate(scope, tryGetString "sha256" root, getString "content" root)
    | _ -> invalid "Invalid memory operation."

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

let private execute b call action approved ct =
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

            return
                Workspace.searchText "/" (relative path) pattern 100 (Some allow)
                |> Result.map (List.map (fun m -> $"{m.path}:{m.line}: {m.text}") >> String.concat "\n")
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
            SafetyReview.writeBlocked b.review action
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
            let! response = b.processes.Exec(req, ct)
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
        | ToolAction.AskUser prompt ->
            let! response = b.approve call prompt ct

            return
                match response with
                | Ok() -> reply "Confirmed."
                | Error refused -> refused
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
        | ToolAction.ToolSearch query ->
            return
                b.mcp.SearchTools(query, 32)
                |> List.filter (fun t -> not b.meta.readOnly || t.readOnly)
                |> List.map (fun t -> t.qualifiedName + " " + t.description)
                |> String.concat "\n"
                |> reply
        | ToolAction.Mcp(info, arguments) ->
            let! response = b.mcp.CallTool(info.qualifiedName, arguments, ct, filesDir = files)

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
                        match SafetyReview.verifyInspectedFiles decision.inspected with
                        | Ok() -> doneWith (Ok approved)
                        | Error reason -> ask reason

                    match verified with
                    | Error refused -> return refused
                    | Ok approved ->
                        ct.ThrowIfCancellationRequested()
                        let! execution = execute b call action approved ct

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

let private schema ops fields =
    let field (s: string) =
        let key = s.TrimStart('!')

        let kind =
            match key with
            | "op"
            | "scope"
            | "mode"
            | "context"
            | "autonomy" ->
                let choices =
                    match key with
                    | "scope" -> "user project"
                    | "mode" -> "any all"
                    | "context" -> "fresh fork"
                    | "autonomy" -> "ask auto full"
                    | _ -> ops

                """{"type":"string","enum":["""
                + (choices.Split(' ') |> Array.map (fun s -> "\"" + s + "\"") |> String.concat ",")
                + "]}"
            | "edits" ->
                """{"type":"array","items":{"type":"object","properties":{"old":{"type":"string"},"new":{"type":"string"}},"required":["old","new"],"additionalProperties":false}}"""
            | "names" -> """{"type":"array","items":{"type":"string"}}"""
            | "readonly"
            | "worktree"
            | "pty"
            | "background"
            | "eof" -> """{"type":"boolean"}"""
            | "start_line"
            | "end_line"
            | "wait_ms"
            | "stall_timeout_ms"
            | "timeout_ms" -> """{"type":"integer","minimum":0}"""
            | _ -> """{"type":"string"}"""

        key, kind

    let fields = (if ops = "" then "" else "!op ") + fields
    let args = fields.Split(' ') |> Array.toList

    json (fun w ->
        str w "type" "object"

        JsonPrimitives.fields w "properties" (fun w ->
            for arg in args do
                let key, kind = field arg
                w.WritePropertyName key
                w.WriteRawValue(kind: string))

        strings
            w
            "required"
            [
                for arg in args do
                    if arg[0] = '!' then
                        arg[1..]
            ]

        flag w "additionalProperties" false)

let build (b: Bindings) (discovered: McpToolInfo list) : Tool list =
    let canWrite = not b.meta.readOnly

    let mcp =
        discovered
        |> List.filter (fun t -> canWrite || t.readOnly)
        |> List.sortBy _.qualifiedName

    let tool name concurrency schema decode =
        let def =
            {
                spec = { name = name; schema = schema }
                concurrency = concurrency
                decode =
                    fun raw ->
                        Storage.protect (fun () ->
                            parseObject (ReadOnlyMemory(Encoding.UTF8.GetBytes raw)) (fun args ->
                                struct (raw, decode args)))
                        |> Result.bind id
            }

        bind def (Some(fun id struct (raw, action) -> invoke b { id = id; name = name; args = raw } action))
        |> Option.get

    [
        tool "read" Parallel (schema "list text search output image" "path pattern id start_line end_line") (read b)
        if canWrite then
            tool "edit" Serial (schema "create replace delete" "!path content old new edits") (edit b)

            tool
                "shell"
                Serial
                (schema "exec send wait kill" "cmd cwd wait_ms pty background stall_timeout_ms proc_id input eof")
                (shell b)
        let agentSchema =
            if b.depth >= Agents.maxDepth then
                schema "peers notify" "target path summary"
            else
                schema
                    "spawn send wait kill peers notify"
                    "name task template context worktree cwd model readonly autonomy message names mode timeout_ms target path summary"

        tool "agent" Serial agentSchema (agent b)

        tool "note" Serial (schema "" "!content") (fun args ->
            let text = getString "content" args

            if Encoding.UTF8.GetByteCount text > 4096 || args.GetPropertyCount() <> 1 then
                invalid "Expected only content, up to 4 KiB."

            ToolAction.Note text)

        let ops = if canWrite then "read update" else "read"
        tool Agents.memoryTool Serial (schema ops "!scope content sha256") (memory b)
        tool Agents.askUserTool Serial (schema "" "!prompt") (getString "prompt" >> ToolAction.AskUser)

        tool "web_fetch" Parallel (schema "" "!url") (fun args ->
            Web.sanitizeUri (getString "url" args)
            |> Result.defaultWith invalid
            |> ToolAction.WebFetch)

        if not mcp.IsEmpty then
            tool "tool_search" Serial (schema "" "!query") (getString "query" >> ToolAction.ToolSearch)

        for t in mcp do
            tool t.qualifiedName Serial t.inputSchema (fun args -> ToolAction.Mcp(t, args.Clone()))
    ]
    |> List.filter (fun t -> b.depth = 0 || not (Agents.rootOnly.Contains (toolSpec t).name))
