namespace Galatea.Agent

module internal HostHistory =
    let run (store: Store) (config: HostConfig) current arguments cancellation =
        SessionHistory.parse arguments
        |> Result.bind (fun sql -> store.QueryHistory(current, sql, config.inlineChars, cancellation))
        |> function
            | Ok text -> Outcome.Returned [ Part.Text text ]
            | Error reason -> Outcome.Failed reason
        |> SessionHistory.boundOutcome config.inlineChars
