namespace Galatea.Agent

open System
open System.Text
open System.Text.Json
open System.Text.Json.Serialization

/// A task record. `output` names the file its output streams to, relative to the Session directory.
type TaskRecord =
    { id: TaskId
      session: SessionId
      turn: MessageId
      callId: string
      name: string
      arguments: string
      state: TaskState
      output: FileRef
      startedAt: DateTimeOffset option
      finishedAt: DateTimeOffset option }

/// What recovery does for one Session.
type RecoveryPlan =
    { settle: (TaskId * Outcome) list
      results: (string * TaskReply) list
      notices: (TaskId * Part list) list }

/// A client's request identity and a digest of its content. Redelivering the same identity with the
/// same digest returns the original message; a different digest is a conflict the caller reports.
type ClientRequest = { id: string; digest: string }

/// A message with its storage sequence. Sequences increase in arrival order across the store;
/// queued input has a sequence from its arrival but no place in the tree until it is attached.
type StoredMessage =
    { sequence: int64
      queued: bool
      message: Message }

type SessionSummaryRecord =
    { session: Session
      firstUserParts: Part list option
      lastActivityAt: DateTimeOffset
      unfinishedTasks: TaskRecord list }

[<RequireQualifiedAccess>]
type MessageKind =
    | User
    | Assistant
    | Result
    | Summary
    | Notice
    | Agent
    | Task
    | Harness

module internal MessageKind =
    let private byKind =
        Map.ofList
            [ MessageKind.User, "user"
              MessageKind.Assistant, "assistant"
              MessageKind.Result, "result"
              MessageKind.Summary, "summary"
              MessageKind.Notice, "notice"
              MessageKind.Agent, "agent"
              MessageKind.Task, "task"
              MessageKind.Harness, "harness" ]

    let private byName =
        byKind |> Map.toSeq |> Seq.map (fun (kind, name) -> name, kind) |> Map.ofSeq

    let names = byName |> Map.keys |> Seq.toList
    let name kind = byKind[kind]
    let parse name = Map.tryFind name byName

type MessageSearchFilter =
    { sessionFilter: Session -> bool
      includeClosed: bool
      rootsOnly: bool
      kinds: MessageKind list option
      errorsOnly: bool
      since: DateTimeOffset option
      until: DateTimeOffset option
      query: string }

module internal MessageClassification =
    let kind =
        function
        | MessageBody.Input(Source.User, _) -> MessageKind.User
        | MessageBody.Input(Source.Agent _, _) -> MessageKind.Agent
        | MessageBody.Input(Source.Task _, _) -> MessageKind.Task
        | MessageBody.Assistant _ -> MessageKind.Assistant
        | MessageBody.Summary _ -> MessageKind.Summary
        | MessageBody.Input(Source.Harness _, _) -> MessageKind.Harness
        | MessageBody.Result _ -> MessageKind.Result
        | MessageBody.Notice _ -> MessageKind.Notice

    let hasError =
        function
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Failed _ | Outcome.Denied _ | Outcome.Unknown _)) -> true
        | _ -> false

module internal MessageSearch =
    let private quote (text: string) =
        "\"" + text.Replace("\"", "\"\"") + "\""

    // FTS5 folds an older Unicode repertoire. Include every ordinal casing of a seed
    // trigram when a literal contains non-ASCII cased text; tryMatch checks the full body.
    let private casings =
        lazy
            ([ for code in 0..0x10FFFF do
                   if Rune.IsValid code then
                       let rune = Rune code
                       let upper = Rune.ToUpperInvariant rune

                       if rune <> upper then
                           yield upper, rune ]
             |> List.groupBy fst
             |> List.map (fun (upper, forms) -> upper, upper :: List.map snd forms)
             |> Map.ofList)

    let private phrase (query: string) =
        let seed = query.EnumerateRunes() |> Seq.truncate 3 |> Seq.toList

        if seed.Length < 3 || query.Contains '\000' then
            None
        elif
            query.EnumerateRunes()
            |> Seq.exists (fun r -> not r.IsAscii && (Rune.ToUpperInvariant r <> r || Rune.ToLowerInvariant r <> r))
        then
            let forms rune =
                casings.Value
                |> Map.tryFind (Rune.ToUpperInvariant rune)
                |> Option.defaultValue [ rune ]

            let alternatives =
                seed
                |> List.fold
                    (fun prefixes rune ->
                        [ for prefix: string in prefixes do
                              for form in forms rune -> prefix + form.ToString() ])
                    [ "" ]

            query :: alternatives
            |> List.distinct
            |> List.map quote
            |> String.concat " OR "
            |> Some
        else
            Some(quote query)

    let sql (filter: MessageSearchFilter) =
        let candidate = phrase filter.query
        let literal = candidate.IsNone && filter.query <> ""

        let conditions =
            [ "m.queued = 0"
              "m.session_id IN (SELECT value FROM json_each(@sessions))"
              if candidate.IsSome then
                  "messages_fts MATCH @ftsQuery"
              elif literal then
                  "contains_ordinal_ignore_case(messages_fts.body_text, @literal)"
              if filter.kinds.IsSome then
                  "m.kind IN (SELECT value FROM json_each(@kinds))"
              if filter.errorsOnly then
                  "m.has_error = 1"
              if filter.since.IsSome then
                  "m.created_at >= @since"
              if filter.until.IsSome then
                  "m.created_at <= @until" ]
            |> String.concat " AND "

        let source, sequence =
            if candidate.IsSome then
                "messages_fts CROSS JOIN messages m ON m.seq = messages_fts.rowid", "messages_fts.rowid"
            elif literal then
                "messages m NOT INDEXED CROSS JOIN messages_fts ON messages_fts.rowid = m.seq", "m.seq"
            else
                "messages m NOT INDEXED", "m.seq"

        (if literal then
             Some("@literal", filter.query)
         else
             candidate |> Option.map (fun query -> "@ftsQuery", query)),
        $"SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body FROM %s{source} WHERE %s{conditions} ORDER BY %s{sequence} DESC;"

module internal StorePath =
    let resultCallId = "$." + nameof MessageBody.Result + "[0]"

    let assistantModel =
        "$."
        + nameof MessageBody.Assistant
        + "[0]."
        + nameof Unchecked.defaultof<AssistantTurn>.model

    let assistantUsage =
        "$."
        + nameof MessageBody.Assistant
        + "[0]."
        + nameof Unchecked.defaultof<AssistantTurn>.usage

module internal Json =
    let options =
        let options = JsonSerializerOptions()

        JsonFSharpOptions.Default().WithUnionExternalTag().WithUnionUnwrapFieldlessTags().AddToJsonSerializerOptions
            options

        options

    let write value =
        JsonSerializer.Serialize(value, options)

    let read<'T> (text: string) =
        match JsonSerializer.Deserialize(text, typeof<'T>, options) with
        | null -> raise (JsonException "A stored value is null.")
        | value -> unbox<'T> value
