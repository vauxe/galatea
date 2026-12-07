namespace Galatea.Agent

open System
open System.Text
open System.Text.Json

module internal SessionQuery =
    let spec =
        {
            name = BuiltInTool.SessionQuery
            description =
                "Run one read-only SQLite query over Session history. Load the galatea-query Skill for table columns, allowed functions, and examples."
            schema =
                """{"type":"object","properties":{"sql":{"type":"string","description":"Nonblank SQL without NUL, up to 16384 UTF-8 bytes.","minLength":1,"maxLength":16384}},"required":["sql"],"additionalProperties":false}"""
        }

    let parse arguments =
        let decode (root: JsonElement) =
            if root.TryGetProperty("action") |> fst then
                Error """Use {"sql":"SELECT ..."} for session_query."""
            elif root.EnumerateObject() |> Seq.exists (fun p -> not (p.NameEquals "sql")) then
                Error "session_query accepts only 'sql'."
            elif root.EnumerateObject() |> Seq.length <> 1 then
                Error "session_query requires exactly one 'sql' field."
            else
                match ToolArguments.text root "sql" with
                | Some sql when
                    not (String.IsNullOrWhiteSpace sql)
                    && not (sql.Contains '\000')
                    && Encoding.UTF8.GetByteCount sql <= HistoryQuery.sqlBytes
                    ->
                    Ok sql
                | _ -> Error "Expected nonblank SQL without NUL, up to 16384 UTF-8 bytes."

        ToolArguments.parse spec.name decode arguments

    let run (store: Store) current maxChars arguments cancellation =
        parse arguments
        |> Result.bind (fun sql -> store.QueryHistory(current, sql, maxChars, cancellation))
        |> function
            | Ok text -> Outcome.Returned [ Part.Text text ]
            | Error reason -> Outcome.Failed reason

    let boundOutcome maxChars outcome =
        let bound = TextBoundary.prefix (max 0 maxChars)

        match outcome with
        | Outcome.Failed reason -> Outcome.Failed(bound reason)
        | Outcome.Denied reason -> Outcome.Denied(bound reason)
        | Outcome.Unknown reason -> Outcome.Unknown(bound reason)
        | _ -> outcome
