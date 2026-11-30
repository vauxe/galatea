namespace Galatea.Agent

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

type internal ToolCatalog(config: HostConfig) =
    let adapterMap tools =
        tools |> List.map (fun adapter -> adapter.spec.name, adapter) |> Map.ofList

    let childAdapters writable tools =
        tools
        |> List.filter (fun tool ->
            tool.kind = ToolKind.Read
            || tool.kind = ToolKind.Shell
            || tool.kind = ToolKind.Harness
            || (writable && tool.kind = ToolKind.Edit))
        |> adapterMap

    let derive (snapshot: ToolSnapshot) =
        let plan =
            snapshot.planTools
            |> List.filter (fun tool -> tool.kind <> ToolKind.Edit)
            |> adapterMap

        snapshot,
        (adapterMap snapshot.tools,
         plan,
         childAdapters false snapshot.childTools,
         childAdapters true snapshot.writableChildTools)

    let gate = obj ()
    let mutable cached = derive (config.toolSnapshot ())

    let current () =
        lock gate (fun () ->
            let next = config.toolSnapshot ()
            let previous, maps = cached

            if obj.ReferenceEquals(next, previous) then
                maps
            else
                let entry = derive next
                cached <- entry
                snd entry)

    static member Find(adapters: Map<string, ToolAdapter>, name) =
        match name with
        | BuiltInTool.Agent
        | BuiltInTool.AgentSend -> Some(ToolKind.Agent, None)
        | BuiltInTool.TaskStop
        | BuiltInTool.SessionQuery
        | BuiltInTool.Todo
        | BuiltInTool.AskUser -> Some(ToolKind.Harness, None)
        | _ -> adapters.TryFind name |> Option.map (fun adapter -> adapter.kind, Some adapter)

    member _.Adapters(session: Session) =
        let root, plan, readOnly, writable = current ()

        match session.settings.mode, session.lineage with
        | PermissionMode.Plan, SessionLineage.Root _ -> plan
        | PermissionMode.Plan, SessionLineage.Child _
        | _, SessionLineage.Child(_, _, false) -> readOnly
        | _, SessionLineage.Root _ -> root
        | _, SessionLineage.Child(_, _, true) -> writable

    member _.ChildAdapters(writable) =
        let _, _, readOnly, write = current ()
        if writable then write else readOnly

module internal HostTools =
    let builtins =
        [ { name = BuiltInTool.Agent
            description =
              "Start a child agent in the background. It shares your directory read-only by default. An explicit workdir grants local writes in an existing independent subdirectory and keeps the shell offline. Its final answer arrives as a notification."
            schema =
              """{"type":"object","properties":{"prompt":{"type":"string"},"tools":{"type":"array","items":{"type":"string"}},"workdir":{"type":"string","description":"Existing independent subdirectory, absolute or relative to this Session."}},"required":["prompt"]}""" }
          { name = BuiltInTool.AgentSend
            description = "Send a follow-up message to a child agent Session."
            schema =
              """{"type":"object","properties":{"session":{"type":"string"},"message":{"type":"string"}},"required":["session","message"]}""" }
          { name = BuiltInTool.TaskStop
            description = "Stop a background task."
            schema = """{"type":"object","properties":{"task":{"type":"string"}},"required":["task"]}""" }
          { name = BuiltInTool.AskUser
            description =
              "Ask the user a question when a decision belongs to them. The current turn waits for the user and receives their answer as this call’s result. Offer up to 6 short options (60 characters each) when they help; the user can always answer in their own words."
            schema =
              """{"type":"object","properties":{"question":{"type":"string"},"options":{"type":"array","items":{"type":"string"}}},"required":["question"]}""" }
          { name = BuiltInTool.Todo
            description = "Replace the Session checklist."
            schema =
              """{"type":"object","additionalProperties":false,"required":["items"],"properties":{"items":{"type":"array","description":"Replace the whole checklist in order. Supply 0 to 12 items. Use [] to clear it.","items":{"type":"object","additionalProperties":false,"required":["title","status"],"properties":{"title":{"type":"string","description":"A nonblank single-line title of at most 200 UTF-8 bytes."},"status":{"type":"string","enum":["pending","in_progress","done","skipped","failed"]}}}}}}""" }
          SessionQuery.spec ]

    let builtInNames = builtins |> List.map _.name |> Set.ofList
    let usesLeafSlot (name: string) = not (builtInNames.Contains name)

    let agentArguments arguments =
        let parse (root: JsonElement) =
            let parseDirectory =
                match
                    root.EnumerateObject()
                    |> Seq.filter (fun field -> field.NameEquals "workdir")
                    |> Seq.truncate 2
                    |> List.ofSeq
                with
                | [] -> Ok None
                | [ field ] ->
                    let value = field.Value

                    match ToolArguments.tryText value with
                    | Some path when not (String.IsNullOrWhiteSpace path) && not (path.Contains '\u0000') ->
                        Ok(Some path)
                    | _ -> Error "agent 'workdir' must be a nonblank directory path."
                | _ -> Error "agent 'workdir' can only be specified once."

            ToolArguments.requiredText BuiltInTool.Agent root "prompt"
            |> Result.bind (fun prompt -> parseDirectory |> Result.map (fun directory -> prompt, directory))
            |> Result.bind (fun (prompt, directory) ->
                let error = Error "agent 'tools' must be an array of strings."

                match root.TryGetProperty "tools" with
                | false, _ -> Ok(prompt, None, directory)
                | true, value when value.ValueKind = JsonValueKind.Array ->
                    let mutable items = value.EnumerateArray()
                    let mutable tools = Ok Set.empty

                    while Result.isOk tools && items.MoveNext() do
                        match ToolArguments.tryText items.Current with
                        | Some name -> tools <- Result.map (Set.add name) tools
                        | None -> tools <- error

                    tools |> Result.map (fun selected -> prompt, Some selected, directory)
                | _ -> error)

        ToolArguments.parse BuiltInTool.Agent parse arguments

    let writeSaved sessionDirectory files =
        for relative: string, text: string in files do
            let path = Path.Combine(sessionDirectory, relative)
            let directory = Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull)

            let temporary =
                Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".galatea.tmp")

            let stream =
                new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)

            let mutable moved = false

            try
                do
                    use stream = stream
                    stream.Write(Encoding.UTF8.GetBytes text)
                    stream.Flush(flushToDisk = true)

                File.Move(temporary, path, overwrite = true)
                moved <- true
            finally
                if not moved then
                    File.Delete temporary

    let context (current: Session) (task: TaskRecord) sessionDirectory write commitObservation reviewedPath yieldTurn =
        let (TaskId taskId) = task.id

        let savedDirectory =
            lazy (Directory.CreateDirectory(Path.Combine(sessionDirectory, "files")))

        let mutable saves = 0

        { session = current.id
          turn = task.turn
          settings = current.settings
          directory = current.settings.directory
          sessionDirectory = sessionDirectory
          reviewedPath = reviewedPath
          commitObservation = commitObservation
          yieldTurn = yieldTurn
          write = write
          save =
            fun name bytes ->
                let sequence = Interlocked.Increment(&saves)

                let relative =
                    Path.Combine("files", $"%s{taskId}-%d{sequence}-%s{Path.GetFileName name}")

                savedDirectory.Value |> ignore

                use stream =
                    new FileStream(Path.Combine(sessionDirectory, relative), FileMode.CreateNew)

                stream.Write bytes
                FileRef relative }

    let hostScopeDisabled config target =
        match target with
        | Target.Command(CommandScope.Unsandboxed, _) -> not (config.allowUnsandboxed ())
        | _ -> false

    let hostScopeDisabledReason =
        "Unsandboxed commands are disabled by permissions.allow_unsandboxed."

    let decide
        (store: Store)
        (config: HostConfig)
        (classifier: Classifier option)
        (acquire: CancellationToken -> Task<Result<IDisposable, string>>)
        (track: Task -> unit)
        depth
        (current: Session)
        (call: ToolCall)
        tool
        (cancellation: CancellationToken)
        =
        let scope =
            { directory = current.settings.directory
              sessionDirectory = store.SessionDirectory current.id
              readablePaths = []
              protectedPaths = []
              home = config.home }

        task {
            let subject =
                match tool with
                | None -> Error "This tool is not available."
                | Some(kind, adapter) ->
                    let target =
                        match adapter with
                        | Some(adapter: ToolAdapter) ->
                            adapter.target
                                { directory = current.settings.directory
                                  sessionDirectory = store.SessionDirectory current.id }
                                call.arguments
                        | _ -> Ok Target.Nothing

                    target
                    |> Result.map (fun target ->
                        { tool = call.name
                          kind = kind
                          target = target })

            match subject with
            | Error message -> return Decision.Deny message, None, Target.Nothing
            | Ok _ when
                (call.name = BuiltInTool.Agent || call.name = BuiltInTool.AgentSend)
                && depth () >= config.maxDepth
                ->
                return Decision.Deny "The child agent depth limit has been reached.", None, Target.Nothing
            | Ok _ when not (current.settings.tools.Contains call.name) ->
                return Decision.Deny "This tool is not selected for the Session.", None, Target.Nothing
            | Ok { target = Target.Command(CommandScope.Unsandboxed, _) } when current.parent.IsSome ->
                return Decision.Deny "Child sessions cannot use unsandboxed shell.", None, Target.Nothing
            | Ok { target = Target.Command(CommandScope.NetworkSandbox, _) } when current.parent.IsSome ->
                return Decision.Deny "Child sessions cannot use network-enabled shell.", None, Target.Nothing
            | Ok subject when hostScopeDisabled config subject.target ->
                return Decision.Deny hostScopeDisabledReason, None, subject.target
            | Ok subject ->

                let! decision, usage =
                    task {
                        match
                            config.permissionScope scope
                            |> Result.bind (fun scope ->
                                match current.workspaceWrite, subject.kind, subject.target with
                                | true, _, _ when scope.directory <> current.settings.directory ->
                                    Error "The writable child workdir no longer resolves to its bound path."
                                | true, ToolKind.Edit, Target.Path path when
                                    not (Permissions.within scope.directory path)
                                    || List.exists (fun root -> Permissions.within root path) scope.protectedPaths
                                    ->
                                    Error "Child file writes must stay within its workdir and outside protected paths."
                                | _ -> Ok(Permissions.decide current.settings.mode (config.rules ()) scope subject)),
                            classifier
                        with
                        | Ok Decision.Classify, None -> return Decision.Ask, None
                        | Ok Decision.Classify, Some classify ->
                            use timeout = CancellationTokenSource.CreateLinkedTokenSource cancellation
                            timeout.CancelAfter config.classifierTimeout

                            let request =
                                { settings = current.settings
                                  userMessages = Loop.userRequests 5 (store.Path current.id)
                                  call = call
                                  subject = subject }

                            let token = timeout.Token

                            let! verdict =
                                task {
                                    try
                                        match! acquire token with
                                        | Error reason -> return Error reason
                                        | Ok lease ->
                                            let judged =
                                                task {
                                                    use _lease = lease
                                                    token.ThrowIfCancellationRequested()

                                                    let! verdict =
                                                        task {
                                                            try
                                                                return! classify request token
                                                            // boundary: Classifier failures require a human decision.
                                                            with failure ->
                                                                return Error failure.Message
                                                        }

                                                    verdict
                                                    |> Result.iter (fun (_, usage) -> store.AddSpend(current.id, usage))

                                                    return verdict
                                                }

                                            track judged

                                            judged.ContinueWith(
                                                (fun (failed: Task<_>) -> failed.Exception |> ignore),
                                                TaskContinuationOptions.OnlyOnFaulted
                                            )
                                            |> ignore

                                            return! judged.WaitAsync token
                                    with :? OperationCanceledException when token.IsCancellationRequested ->
                                        return Error "The classifier was cancelled or timed out."
                                }

                            return Loop.classified verdict
                        | Ok decision, _ -> return decision, None
                        | Error reason, _ -> return Decision.Deny reason, None
                    }

                return decision, usage, subject.target
        }

    /// Waits for completion, the inline deadline, or an interrupt, then answers the call exactly once.
    let reply
        waitEnded
        (record: TaskRecord)
        (completed: Task)
        (inlineWait: TimeSpan)
        (cancellation: CancellationToken)
        =
        task {
            if not completed.IsCompleted then
                use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                let! _ = Task.WhenAny(completed, Task.Delay(inlineWait, deadline.Token))
                deadline.Cancel()

            return
                match waitEnded record.id with
                | Report.Inline outcome -> TaskReply.Finished outcome
                | Report.Background
                | Report.Notify _
                | Report.None -> TaskReply.Started(record.id, record.output)
        }

    let recentPaths (adapters: Map<string, ToolAdapter>) directory sessionDirectory path =
        let scope =
            { directory = directory
              sessionDirectory = sessionDirectory }

        let target (call: ToolCall) =
            adapters
            |> Map.tryFind call.name
            |> Option.bind (fun adapter ->
                match adapter.target scope call.arguments with
                | Ok(Target.Path path) -> Some path
                | _ -> None)

        Loop.recentTouchedFiles 10 target path
