namespace Galatea.Agent

open System
open System.Text
open System.Text.Json

module internal SessionHistory =
    let spec =
        { name = BuiltInTool.SessionHistory
          description =
            "Query sessions, messages, messages_fts and tasks with one read-only SQLite statement. Use $session_id and $workdir for the current Session. The read-only allowlist includes json_each and json_valid, for example SELECT j.key FROM messages m CROSS JOIN json_each(m.body) j WHERE m.session_id = $session_id AND json_valid(m.body). Results have row and character limits, a two-second timeout, and cannot contain BLOBs."
          schema =
            """{"type":"object","properties":{"sql":{"type":"string","description":"Nonblank SQL without NUL, up to 16384 UTF-8 bytes.","minLength":1,"maxLength":16384}},"required":["sql"],"additionalProperties":false}""" }

    let parse arguments =
        let decode (root: JsonElement) =
            if root.TryGetProperty("action") |> fst then
                Error """Use {"sql":"SELECT ..."} for session_history."""
            elif root.EnumerateObject() |> Seq.exists (fun p -> not (p.NameEquals "sql")) then
                Error "session_history accepts only 'sql'."
            elif root.EnumerateObject() |> Seq.length <> 1 then
                Error "session_history requires exactly one 'sql' field."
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

    let boundOutcome maxChars outcome =
        let bound = TextBoundary.prefix (max 0 maxChars)

        match outcome with
        | Outcome.Failed reason -> Outcome.Failed(bound reason)
        | Outcome.Denied reason -> Outcome.Denied(bound reason)
        | Outcome.Unknown reason -> Outcome.Unknown(bound reason)
        | _ -> outcome
