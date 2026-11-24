namespace Galatea.Agent

open System.IO

module internal HostHistory =
    let run (store: Store) (config: HostConfig) stepping estimateContext (current: Session) arguments =
        let inspect target (session: Session, counts, path, tasks) =
            let stepping: Set<SessionId> = stepping ()

            let stateOf (session: Session) tasks =
                Loop.sessionState session tasks (stepping.Contains session.id)

            let children =
                let byParent = store.Descendants target |> List.groupBy _.parent |> Map.ofList

                let rec walk parent depth =
                    seq {
                        for child in Map.tryFind (Some parent) byParent |> Option.defaultValue [] do
                            yield depth, child
                            yield! walk child.id (depth + 1)
                    }

                walk target 1
                |> Seq.truncate (SessionHistory.descendantLimit + 1)
                |> Seq.map (fun (depth, child) -> depth, child, stateOf child (store.UnfinishedTasks child.id))
                |> List.ofSeq

            let output task =
                let (FileRef relative) = task.output
                let full = Path.GetFullPath(Path.Combine(store.SessionDirectory target, relative))
                task, if File.Exists full then full else relative

            SessionHistory.formatInspect
                config.inlineChars
                session
                (stateOf session tasks)
                counts
                (estimateContext session path)
                (config.contextWindow session.settings)
                children
                (SessionHistory.recentTasks tasks |> List.map output)

        SessionHistory.parse current arguments
        |> Result.bind (function
            | SessionHistory.Request.List options ->
                let summaries =
                    store.ObserveSummaries(
                        includeClosed = options.includeClosed,
                        rootsOnly = options.rootsOnly,
                        ?since = options.since,
                        ?until = options.until
                    )

                let stepping = stepping ()
                Ok(SessionHistory.formatList config.inlineChars current.id stepping options summaries)
            | SessionHistory.Request.Search options ->
                let filter =
                    { sessionFilter =
                        fun session ->
                            options.workdir
                            |> Option.forall (fun directory -> Permissions.within directory session.settings.directory)
                      includeClosed = options.includeClosed
                      rootsOnly = options.rootsOnly
                      kinds = options.kinds
                      errorsOnly = options.errorsOnly
                      since = options.since
                      until = options.until
                      query = options.query }

                let hits, hasMore =
                    store.SearchMessages(filter, SessionHistory.tryMatchMessage options.query, options.limit)

                Ok(SessionHistory.formatSearch config.inlineChars current.id hits hasMore)
            | SessionHistory.Request.Inspect target ->
                match store.ObserveInspection target with
                | Some inspection -> Ok(inspect target inspection)
                | None -> Error "No Session with that ID exists."
            | SessionHistory.Request.Read options ->
                match store.ReadHistory(options.target, options.activeBranchOnly, SessionHistory.anchor options) with
                | None -> Error "No Session with that ID exists."
                | Some messages -> SessionHistory.formatRead config.inlineChars options messages)
        |> function
            | Ok text -> Outcome.Returned [ Part.Text text ]
            | Error reason -> Outcome.Failed reason
