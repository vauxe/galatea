module internal Galatea.Engine.Tools

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Core
open Galatea.Engine.JsonPrimitives

[<NoEquality; NoComparison>]
type Bindings =
    {
        meta: SessionMeta
        depth: int
        review: ReviewContext
        rootEntries: unit -> Entry list
        readBoard: int64 -> BoardEntry list
        boardPeers: unit -> string list
        postBoard: string list -> string -> Task<Result<BoardEntry * string list * string list, string>>
        tracker: ModifiedTracker
        dirtyFiles: CancellationToken -> Task<string list>
        processes: ProcessTable
        agents: AgentTree
        hostEnv: Map<string, string>
        shellEnv: Map<string, string>
        mcp: McpManager
        approve: ToolCall -> string -> CancellationToken -> Task<Result<unit, ToolExecution>>
        fetch: WebFetchRequest -> CancellationToken -> Task<Result<WebFetchResult, string>>
        spill: string -> byte[] -> Task<string>
    }

[<NoEquality; NoComparison>]
type private Prepared =
    {
        action: ReviewAction
        execute: ToolCall -> CancellationToken -> Task<ToolExecution>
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

let private review (b: Bindings) action ct =
    task {
        let ctx = b.review

        match b.meta.autonomy with
        | (Autonomy.Full | Autonomy.Auto | Autonomy.Ask) when SafetyReview.targetsBoard ctx action ->
            return ReviewVerdict.Deny "Use the board tool. The journal is engine-owned.", []
        | Autonomy.Full -> return ReviewVerdict.Allow, []
        | Autonomy.Auto
        | Autonomy.Ask ->
            match SafetyReview.checkStaticHardBlock ctx action with
            | Error e -> return ReviewVerdict.AskUser e, []
            | Ok() when b.meta.autonomy = Autonomy.Ask && action.toolName = "edit" ->
                return ReviewVerdict.AskUser "Confirm edit.", []
            | Ok() when SafetyReview.fast ctx action -> return ReviewVerdict.Allow, []
            | Ok() when b.meta.autonomy = Autonomy.Ask -> return ReviewVerdict.AskUser "Confirm action.", []
            | Ok() ->
                let! dirty = b.dirtyFiles ct

                let context =
                    { ctx with
                        rootEntries = b.rootEntries ()
                        modifiedFiles = b.tracker.Snapshot()
                        gitDirtyFiles = dirty
                    }

                let! decision = SafetyReview.review context action ct
                return decision.verdict, decision.inspected
    }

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

let private invoke b (call: ToolCall) prepared (ct: CancellationToken) =
    task {
        let action = prepared.action

        let hook =
            {
                hostEnv = b.hostEnv
                cwd = b.meta.cwd
                call = call
                timeoutMs = None
            }

        let config = b.review.config
        let ask reason = b.approve call reason ct

        try
            let! verdict, inspected = review b action ct

            let! permission =
                match verdict with
                | ReviewVerdict.Deny reason -> doneWith (Error(error reason))
                | ReviewVerdict.AskUser reason -> ask reason
                | ReviewVerdict.Allow -> doneWith (Ok())

            match permission with
            | Error refused -> return refused
            | Ok() ->
                let! pre = Hooks.runPreToolUse config hook ct

                match pre with
                | HookOutcome.Block reason -> return error reason
                | HookOutcome.Allow feedback
                | HookOutcome.Warn feedback ->
                    let! verified =
                        match SafetyReview.verifyInspectedFiles inspected with
                        | Ok() -> doneWith (Ok())
                        | Error reason -> ask reason

                    match verified with
                    | Error refused -> return refused
                    | Ok() ->
                        ct.ThrowIfCancellationRequested()
                        let! execution = prepared.execute call ct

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

let private pathFrom b (value: string) =
    if value.Length > 4096 || value.Split('/').Length > 256 then
        invalid "Path too long."

    SafetyReview.expand b.review.home b.review.sharedDir b.meta.cwd value

let private read b action root =
    let op = getString "op" root
    let files = b.review.filesDir

    let path =
        match op with
        | "output" ->
            let id = Storage.safeName (getString "id" root)

            if id.Equals("review.log", StringComparison.OrdinalIgnoreCase) then
                invalid "Cannot read the safety review log."

            Path.Combine(files, id)
        | "list"
        | "search" -> pathFrom b (defaultArg (tryGetString "path" root) ".")
        | "text"
        | "image" -> pathFrom b (getString "path" root)
        | _ -> invalid "Unknown read operation."

    let audit = Path.Combine(files, "review.log")

    if
        path.Equals(audit, StringComparison.OrdinalIgnoreCase)
        || (op = "search" && HostPaths.protects path audit)
    then
        invalid "Cannot read the safety review log."

    let relative = Path.GetRelativePath("/", path)
    let start, finish = milliseconds "start_line" root, milliseconds "end_line" root
    let pattern = if op = "search" then getString "pattern" root else ""

    let show text truncated =
        if truncated then text + "\n[truncated]" else text

    let execute _ =
        match op with
        | "list" ->
            Workspace.listDir "/" relative 512
            |> Result.map (fun r -> show (String.concat "\n" r.entries) r.truncated)
            |> result
        | "search" ->
            Workspace.searchText "/" relative pattern 100
            |> Result.map (List.map (fun m -> $"{m.path}:{m.line}: {m.text}") >> String.concat "\n")
            |> result
        | "image" ->
            match Workspace.readImage "/" relative files (8 * 1024 * 1024) with
            | Error e -> error e
            | Ok image ->
                ToolExecution.Replied
                    { output image.fileId with
                        images = [ image ]
                    }
        | _ ->
            let slice =
                if op = "output" then
                    Workspace.readSpillOutput files (Path.GetFileName path) start finish 32768
                else
                    Workspace.readText "/" relative start finish 32768

            slice |> Result.map (fun s -> show s.text s.truncated) |> result
        |> doneWith

    {
        action = { action with targetPaths = [ path ] }
        execute = fun _ -> execute
    }

let private edit b action root =
    let target = pathFrom b (getString "path" root)
    let path = Path.GetRelativePath("/", target)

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

    let execute _ =
        if List.exists (fun (dir, ro) -> ro && HostPaths.protects dir target) b.meta.addDirs then
            error "Read-only directory."
        else
            Workspace.edit "/" b.tracker req |> result
        |> doneWith

    {
        action = { action with targetPaths = [ target ] }
        execute = fun _ -> execute
    }

let private shell b (action: ReviewAction) root =
    let wait = defaultArg (milliseconds "wait_ms" root) 1000
    let stall = milliseconds "stall_timeout_ms" root
    let table = b.processes

    let collect start ct =
        task {
            let! response = start ct

            match response with
            | Error e -> return error e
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

                return reply content
        }

    let op = getString "op" root
    let action = { action with toolName = "shell." + op }
    let proc () = getString "proc_id" root

    match op with
    | "exec" ->
        let cwd = pathFrom b (defaultArg (tryGetString "cwd" root) ".")

        let req =
            {
                cmd = getString "cmd" root
                cwd = cwd
                waitMs = wait
                pty = flagArg "pty" root
                background = flagArg "background" root
                notifyAfterMs = milliseconds "notify_after_ms" root
                stallTimeoutMs = stall
                env = Map.add "GALATEA_SHARED" b.review.sharedDir b.shellEnv
                logDir = b.review.filesDir
            }

        {
            action =
                { action with
                    command = Some req.cmd
                    cwd = cwd
                    targetPaths = [ cwd ]
                }
            execute = fun _ -> collect (fun ct -> table.Exec(req, ct))
        }
    | "send" ->
        let id, input, eof =
            proc (), defaultArg (tryGetString "input" root) "", flagArg "eof" root

        {
            action =
                { action with
                    command = Some input
                    shellSendContext = table.TryGetContext id
                }
            execute = fun _ -> collect (fun ct -> table.Send(id, input, eof, wait, ct))
        }
    | "wait" ->
        let id = proc ()

        {
            action = action
            execute = fun _ -> collect (fun ct -> table.Wait(id, wait, stall, ct))
        }
    | "kill" ->
        let id = proc ()

        {
            action = action
            execute =
                fun _ _ -> task { let! r = table.Kill(id, 200) in return result (Result.map (fun () -> "Killed.") r) }
        }
    | _ -> invalid "Unknown shell operation."

let private board b action root =
    let execute =
        match getString "op" root with
        | "peers" -> fun () -> doneWith (reply (json (fun w -> strings w "peers" (b.boardPeers ()))))
        | "read" ->
            let after = tryGetInt64 "after_seq" root |> Option.defaultValue 0L

            if after < 0L then
                invalid "Expected a nonnegative after_seq."

            fun () ->
                let entries = b.readBoard after
                // Keep a complete JSON page and cursor even when large posts would trigger a tool spill.
                let rec page count =
                    let batch = List.truncate count entries
                    let last = batch |> List.tryLast |> Option.map _.seq |> Option.defaultValue after

                    let bytes =
                        writeBytes (fun w ->
                            objects w "entries" batch BoardEntry.write
                            number w "last_seq" last
                            flag w "truncated" (batch.Length < entries.Length))

                    if bytes.Length > Spill.inlineLimit && batch.Length > 1 then
                        page (batch.Length / 2)
                    else
                        reply (Encoding.UTF8.GetString bytes)

                doneWith (page 64)
        | "post" ->
            let text = getString "text" root
            let mentions = listOrEmpty "mentions" asString root

            fun () ->
                task {
                    let! posted = b.postBoard mentions text

                    return
                        posted
                        |> Result.map (fun (entry, notified, offline) ->
                            json (fun w ->
                                number w "seq" entry.seq
                                strings w "notified" notified
                                strings w "offline" offline))
                        |> result
                }
        | _ -> invalid "Unknown board operation."

    {
        action = action
        execute = fun _ _ -> execute ()
    }

let private agent b (action: ReviewAction) root =
    let op = getString "op" root
    let action = { action with toolName = "agent." + op }
    let name () = getString "name" root

    match op with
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

        let execute _ =
            task {
                let! child = b.agents.Spawn req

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
            }

        {
            action =
                { action with
                    targetPaths = [ defaultArg req.cwd b.meta.cwd ]
                }
            execute = fun _ -> execute
        }
    | "send"
    | "kill" ->
        let id = name ()

        let perform =
            if op = "send" then
                let text = getString "message" root
                fun () -> b.agents.Send(id, text)
            else
                let cleanup = flagArg "cleanup_worktree" root
                fun () -> b.agents.Kill(id, cleanup)

        {
            action = action
            execute = fun _ _ -> task { let! r = perform () in return result (Result.map (fun () -> "OK") r) }
        }
    | "wait" ->
        let names = tryGetProperty "names" root |> Option.map (items asString)
        let timeout = milliseconds "timeout_ms" root

        let mode =
            match tryGetString "mode" root with
            | None
            | Some "any" -> WaitMode.Any
            | Some "all" -> WaitMode.All
            | Some _ -> invalid "Invalid wait mode."

        let execute ct =
            task {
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
            }

        {
            action = action
            execute = fun _ -> execute
        }
    | _ -> invalid "Unknown agent operation."

let private memory b action root =
    let scope =
        match getString "scope" root with
        | "user" -> MemoryScope.User
        | "project" -> MemoryScope.Project(Memory.projectIdForWorkspace b.meta.cwd)
        | _ -> invalid "Invalid memory scope."

    let show (s: MemorySnapshot) = s.sha256 + "\n" + s.content
    let home = b.review.home

    let execute =
        match getString "op" root with
        | "read" -> fun _ -> Memory.read home scope |> Result.map show |> result
        | "update" when b.meta.readOnly -> fun _ -> error "Read-only session."
        | "update" ->
            let hash, content = tryGetString "sha256" root, getString "content" root

            fun _ ->
                match Memory.update home scope hash content with
                | Ok s -> reply (show s)
                | Error(MemoryError.Conflict s) -> error ("Conflict. Latest memory: " + show s)
                | Error MemoryError.TooLarge -> error "Memory exceeds 8 KiB."
                | Error(MemoryError.Failed e) -> error e
        | _ -> invalid "Invalid memory operation."

    {
        action = action
        execute = fun _ -> execute >> doneWith
    }

let private web b action root =
    let uri = Web.sanitizeUri (getString "url" root) |> Result.defaultWith invalid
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

    let execute ct =
        task {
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
        }

    {
        action = action
        execute = fun _ -> execute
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
            | "mentions"
            | "names" -> """{"type":"array","items":{"type":"string"}}"""
            | "readonly"
            | "worktree"
            | "pty"
            | "background"
            | "eof"
            | "cleanup_worktree" -> """{"type":"boolean"}"""
            | "after_seq"
            | "start_line"
            | "end_line"
            | "wait_ms"
            | "stall_timeout_ms"
            | "notify_after_ms"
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
    let root = b.depth = 0
    let canWrite = not b.meta.readOnly

    let mcp =
        discovered
        |> List.filter (fun t -> canWrite || t.readOnly)
        |> List.sortBy _.qualifiedName

    let tool name concurrency schema prepare =
        let decode (raw: string) =
            let action =
                {
                    toolName = name
                    rawArgs = raw
                    command = None
                    cwd = b.meta.cwd
                    targetPaths = []
                    shellSendContext = None
                    callerIsSubAgent = not root
                    activeProcs = b.processes.ListActive()
                }

            Storage.protect (fun () ->
                parseObject (ReadOnlyMemory(Encoding.UTF8.GetBytes raw)) (fun args ->
                    let prepared = prepare action args
                    // Keep both spellings so aliases cannot evade a sensitive-path check.
                    let targets =
                        prepared.action.targetPaths
                        |> List.collect (fun path ->
                            let real = HostPaths.resolveRealPath path |> Result.defaultWith invalid
                            if path = real then [ path ] else [ path; real ])

                    { prepared with
                        action =
                            { prepared.action with
                                targetPaths = targets
                            }
                    }))
            |> Result.bind id

        let def =
            {
                spec = { name = name; schema = schema }
                concurrency = concurrency
                decode = decode
            }

        bind
            def
            (Some(fun id prepared ->
                invoke
                    b
                    {
                        id = id
                        name = name
                        args = prepared.action.rawArgs
                    }
                    prepared))
        |> Option.get

    [
        tool "read" Parallel (schema "list text search output image" "path pattern id start_line end_line") (read b)
        if canWrite then
            tool "edit" Serial (schema "create replace delete" "!path content old new edits") (edit b)

            tool
                "shell"
                Serial
                (schema
                    "exec send wait kill"
                    "cmd cwd wait_ms pty background notify_after_ms stall_timeout_ms proc_id input eof")
                (shell b)
        tool "board" Serial (schema "read post peers" "after_seq text mentions") (board b)
        if b.depth < Agents.maxDepth then
            tool
                "agent"
                Serial
                (schema
                    "spawn send wait kill"
                    "name task template context worktree cwd model readonly autonomy message names mode timeout_ms cleanup_worktree")
                (agent b)
        tool "note" Serial (schema "" "!content") (fun action args ->
            let text = getString "content" args

            if Encoding.UTF8.GetByteCount text > 4096 || args.GetPropertyCount() <> 1 then
                invalid "Expected only content, up to 4 KiB."

            {
                action = action
                execute = fun _ _ -> doneWith (reply "Saved.")
            })
        if root then
            let ops = if canWrite then "read update" else "read"
            tool "memory" Serial (schema ops "!scope content sha256") (memory b)

            tool "ask_user" Serial (schema "" "!prompt") (fun action args ->
                let prompt = getString "prompt" args

                {
                    action = action
                    execute =
                        fun call ct ->
                            task {
                                let! response = b.approve call prompt ct

                                return
                                    match response with
                                    | Ok() -> reply "Confirmed."
                                    | Error refused -> refused
                            }
                })
        tool "web_fetch" Parallel (schema "" "!url") (web b)
        if not mcp.IsEmpty then
            tool "tool_search" Serial (schema "" "!query") (fun action args ->
                let query = getString "query" args

                {
                    action = action
                    execute =
                        fun _ _ ->
                            b.mcp.SearchTools(query, 32)
                            |> List.filter (fun t -> canWrite || t.readOnly)
                            |> List.map (fun t -> t.qualifiedName + " " + t.description)
                            |> String.concat "\n"
                            |> reply
                            |> doneWith
                })
        for t in mcp do
            tool t.qualifiedName Serial t.inputSchema (fun action _ ->
                {
                    action = action
                    execute =
                        fun _ ct ->
                            task {
                                let! r =
                                    b.mcp.CallTool(t.qualifiedName, action.rawArgs, ct, filesDir = b.review.filesDir)

                                return
                                    match r with
                                    | Ok output -> ToolExecution.Replied output
                                    | Error e -> error e
                            }
                })
    ]
