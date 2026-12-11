namespace Galatea.Tui

open System
open System.Text
open Galatea.Protocol

// Display values the client derives from stored messages and tasks. None of them travels on the protocol.

module internal DisplayText =
    let sanitize preserveLayout replacement (text: string) =
        let allowed c =
            not (Char.IsControl c) || (preserveLayout && (c = '\n' || c = '\t'))

        let rec allAllowed index =
            index = text.Length || (allowed text[index] && allAllowed (index + 1))

        if allAllowed 0 then
            text
        else
            let output = StringBuilder(text.Length)

            for c in text do
                if allowed c then
                    output.Append c |> ignore
                else
                    replacement |> Option.iter (fun value -> output.Append(value: char) |> ignore)

            output.ToString()

[<RequireQualifiedAccess>]
type ItemKind =
    | Context
    | User
    | Assistant
    | Reasoning
    | Shell
    | Tool
    | Message
    /// A compaction summary that starts the model's active context.
    | Summary
    | Notice

    member this.key =
        match this with
        | ItemKind.Context -> "context"
        | ItemKind.User -> "user"
        | ItemKind.Assistant -> "assistant"
        | ItemKind.Reasoning -> "reasoning"
        | ItemKind.Shell -> "shell"
        | ItemKind.Tool -> "tool"
        | ItemKind.Message -> "message"
        | ItemKind.Summary -> "summary"
        | ItemKind.Notice -> "notice"

[<RequireQualifiedAccess>]
type ItemState =
    | None
    | Complete
    | Returned
    | Admitted
    | Included
    | Running
    | Streaming
    | Sending
    | Sharing
    | Shared
    | LocalOnly
    | NotShared
    | Unconfirmed
    | Interrupted
    | Failed
    | Blocked
    | Unknown
    | Refused

    member this.key =
        match this with
        | ItemState.None -> ""
        | ItemState.Complete -> "complete"
        | ItemState.Returned -> "returned"
        | ItemState.Admitted -> "queued"
        | ItemState.Included -> "included"
        | ItemState.Running -> "running"
        | ItemState.Streaming -> "streaming"
        | ItemState.Sending -> "sending"
        | ItemState.Sharing -> "sharing"
        | ItemState.Shared -> "shared"
        | ItemState.LocalOnly -> "local only"
        | ItemState.NotShared -> "not shared"
        | ItemState.Unconfirmed -> "unconfirmed"
        | ItemState.Interrupted -> "interrupted"
        | ItemState.Failed -> "failed"
        | ItemState.Blocked -> "blocked"
        | ItemState.Unknown -> "unknown"
        | ItemState.Refused -> "refused"

[<RequireQualifiedAccess>]
type ContentAvailability =
    | Exact
    | Chunked
    | ReadFailed
    | Partial

    member this.key =
        match this with
        | ContentAvailability.Exact -> "exact"
        | ContentAvailability.Chunked -> "chunked"
        | ContentAvailability.ReadFailed -> "read_failed"
        | ContentAvailability.Partial -> "partial"

[<RequireQualifiedAccess>]
type CallRunState =
    | Unknown
    | Admitted
    | Running
    | Settled
    | Blocked

    member this.key =
        match this with
        | CallRunState.Unknown -> "unknown"
        | CallRunState.Admitted -> "queued"
        | CallRunState.Running -> "running"
        | CallRunState.Settled -> "finished"
        | CallRunState.Blocked -> "blocked"

[<RequireQualifiedAccess>]
type ToolIdentity =
    | Unspecified
    | ReadFile
    | LoadSkill
    | FetchWeb
    | Mcp of string
    | Other of string

    member this.name =
        match this with
        | ToolIdentity.Unspecified -> ""
        | ToolIdentity.ReadFile -> "read"
        | ToolIdentity.LoadSkill -> "skill"
        | ToolIdentity.FetchWeb -> "web_fetch"
        | ToolIdentity.Mcp name
        | ToolIdentity.Other name -> name

module ToolIdentity =
    let ofName name =
        match name with
        | "read" -> ToolIdentity.ReadFile
        | "skill" -> ToolIdentity.LoadSkill
        | "web_fetch" -> ToolIdentity.FetchWeb
        | name when
            name.StartsWith("mcp_", StringComparison.Ordinal)
            || name.StartsWith("mcp/", StringComparison.Ordinal)
            ->
            ToolIdentity.Mcp name
        | name -> ToolIdentity.Other name

[<RequireQualifiedAccess>]
type CallTargetView =
    | Model
    | Tool of ToolIdentity

    member this.name =
        match this with
        | CallTargetView.Model -> "model"
        | CallTargetView.Tool identity -> identity.name

    member this.isModel = this = CallTargetView.Model

type ShellCompletion =
    {
        command: string
        outcome: string option
        warnings: string list
        outputRange: int * int
    }

[<RequireQualifiedAccess>]
type ShellMetadata =
    | Running of command: string
    | Completed of ShellCompletion
    | Retained of outputRange: (int * int) option

[<RequireQualifiedAccess>]
[<NoComparison>]
type ClientText =
    | Complete of string
    | Segmented of newestFirst: string list * length: int * materialized: Lazy<string>

module ClientText =
    let private flatten (newestFirst: string list) (length: int) =
        let result = StringBuilder(length)

        for text in List.rev newestFirst do
            result.Append(text) |> ignore

        result.ToString()

    let ofString (text: string) = ClientText.Complete text

    let length content =
        match content with
        | ClientText.Complete text -> text.Length
        | ClientText.Segmented(_, length, _) -> length

    let append (text: string) content =
        if String.IsNullOrEmpty text then
            content
        else
            let newestFirst, length =
                match content with
                | ClientText.Complete previous when previous.Length = 0 -> [ text ], text.Length
                | ClientText.Complete previous -> [ text; previous ], previous.Length + text.Length
                | ClientText.Segmented(newestFirst, length, _) -> text :: newestFirst, length + text.Length

            ClientText.Segmented(newestFirst, length, lazy (flatten newestFirst length))

    let materialize content =
        match content with
        | ClientText.Complete text -> text
        | ClientText.Segmented(_, _, materialized) -> materialized.Value

    let internal sameSource expected actual =
        obj.ReferenceEquals(expected, actual)
        || match expected, actual with
           | ClientText.Complete left, ClientText.Complete right -> obj.ReferenceEquals(left, right)
           | ClientText.Complete text, ClientText.Segmented(_, _, materialized) when materialized.IsValueCreated ->
               obj.ReferenceEquals(text, materialized.Value)
           | _ -> false

    let internal lastCharacter content =
        let lastSegment =
            match content with
            | ClientText.Complete text -> text
            | ClientText.Segmented(last :: _, _, _) -> last
            | ClientText.Segmented([], _, _) -> ""

        if lastSegment.Length = 0 then
            None
        else
            Some lastSegment[lastSegment.Length - 1]

    /// Prove an append from shared segment ancestry without reading either
    /// revision's materialized string. An unrelated replacement is not proof,
    /// even if its contents happen to have the same prefix.
    let tryAppended previous current =
        if obj.ReferenceEquals(previous, current) then
            Some ""
        else
            match previous, current with
            | ClientText.Complete before, ClientText.Complete after when obj.ReferenceEquals(before, after) -> Some ""
            | _, ClientText.Segmented(chunks, total, _) when total >= length previous ->
                let rec takeAdded (remaining: string list) added suffix =
                    match remaining with
                    | chunk :: tail when added > 0 && chunk.Length <= added ->
                        takeAdded tail (added - chunk.Length) (chunk :: suffix)
                    | _ -> remaining, added, suffix

                let remaining, added, suffix = takeAdded chunks (total - length previous) []

                let shared =
                    match previous, remaining with
                    | ClientText.Segmented(before, _, _), _ -> obj.ReferenceEquals(before, remaining)
                    | ClientText.Complete "", [] -> true
                    | ClientText.Complete before, [ retained ] -> obj.ReferenceEquals(before, retained)
                    | _ -> false

                if added = 0 && shared then
                    Some(String.concat "" suffix)
                else
                    None
            | _ -> None

/// Merge authority: delivery ordering and retained record positions are separate domains.
[<RequireQualifiedAccess>]
type ClientItemSource =
    | Local
    | Record of int64

/// A displayed entry and the retained record that supplies its content.
type RetainedEntry = { record: RecordId; entry: string }

[<RequireQualifiedAccess>]
type ToolOutput =
    | Text
    | Shell of ShellMetadata

type ToolItemBody =
    {
        identity: ToolIdentity
        arguments: string option
        summary: ToolSummary option
        diff: TextPreview option
        awaitingApproval: bool
        fieldAvailability: Map<RecordField, ContentAvailability>
        output: ToolOutput
    }

[<RequireQualifiedAccess>]
type NoticeDisposition =
    | Failure
    | Interrupted

module NoticeDisposition =
    let ofText =
        function
        | "Interrupted."
        | "Compaction interrupted." -> NoticeDisposition.Interrupted
        | _ -> NoticeDisposition.Failure

[<RequireQualifiedAccess>]
type ClientItemBody =
    | User of startsTurn: bool option
    | Assistant
    | Reasoning
    | Tool of ToolItemBody
    | Shell of ShellMetadata
    | CapturedShell of ShellMetadata
    | Context
    | Message
    | Summary
    | Notice of NoticeDisposition

module ClientItemBody =
    let create kind text =
        match kind with
        | ItemKind.User -> ClientItemBody.User None
        | ItemKind.Assistant -> ClientItemBody.Assistant
        | ItemKind.Reasoning -> ClientItemBody.Reasoning
        | ItemKind.Tool ->
            ClientItemBody.Tool
                {
                    identity = ToolIdentity.Unspecified
                    arguments = None
                    summary = None
                    diff = None
                    awaitingApproval = false
                    fieldAvailability = Map.ofList [ RecordField.Arguments, ContentAvailability.Exact ]
                    output = ToolOutput.Text
                }
        | ItemKind.Shell -> ClientItemBody.Shell(ShellMetadata.Retained None)
        | ItemKind.Context -> ClientItemBody.Context
        | ItemKind.Message -> ClientItemBody.Message
        | ItemKind.Summary -> ClientItemBody.Summary
        | ItemKind.Notice -> ClientItemBody.Notice(NoticeDisposition.ofText text)

[<NoComparison>]
type ClientItem =
    {
        id: string
        body: ClientItemBody
        label: string
        textContent: ClientText
        source: ClientItemSource
        state: ItemState
        call: string option
        turn: string option

        record: RecordId option
        parts: HistoryPart list
        availability: ContentAvailability option
        partCount: int64 option
        fullText: Map<RecordField, string>
    }

    member this.kind =
        match this.body with
        | ClientItemBody.User _ -> ItemKind.User
        | ClientItemBody.Assistant -> ItemKind.Assistant
        | ClientItemBody.Reasoning -> ItemKind.Reasoning
        | ClientItemBody.Tool _ -> ItemKind.Tool
        | ClientItemBody.Shell _ -> ItemKind.Shell
        | ClientItemBody.Context
        | ClientItemBody.CapturedShell _ -> ItemKind.Context
        | ClientItemBody.Message -> ItemKind.Message
        | ClientItemBody.Summary -> ItemKind.Summary
        | ClientItemBody.Notice _ -> ItemKind.Notice

    member this.toolIdentity =
        match this.body with
        | ClientItemBody.Tool { identity = ToolIdentity.Unspecified } -> None
        | ClientItemBody.Tool tool -> Some tool.identity
        | _ -> None

    member this.arguments =
        match this.body with
        | ClientItemBody.Tool tool -> tool.arguments
        | _ -> None

    member this.summary =
        match this.body with
        | ClientItemBody.Tool tool -> tool.summary
        | _ -> None

    member this.diff =
        match this.body with
        | ClientItemBody.Tool tool -> tool.diff
        | _ -> None

    member this.startsTurn =
        match this.body with
        | ClientItemBody.User starts -> starts
        | _ -> None

    member this.awaitingApproval =
        match this.body with
        | ClientItemBody.Tool tool -> tool.awaitingApproval
        | _ -> false

    member this.shell =
        match this.body with
        | ClientItemBody.Shell shell
        | ClientItemBody.CapturedShell shell
        | ClientItemBody.Tool { output = ToolOutput.Shell shell } -> Some shell
        | _ -> None

    member this.tool = this.toolIdentity |> Option.map _.name

    member this.text = ClientText.materialize this.textContent

    member this.retained =
        this.record |> Option.map (fun record -> { record = record; entry = this.id })

    member this.recordPosition =
        match this.source with
        | ClientItemSource.Record position -> Some position
        | _ -> None

module ClientItem =
    let kind value (item: ClientItem) =
        let body =
            match value, item.body with
            | ItemKind.Shell, ClientItemBody.CapturedShell shell -> ClientItemBody.Shell shell
            | ItemKind.Context, ClientItemBody.Shell shell -> ClientItemBody.CapturedShell shell
            | _ -> ClientItemBody.create value item.text

        { item with body = body }

    let textField (item: ClientItem) =
        if item.kind = ItemKind.Reasoning then
            RecordField.Reasoning
        else
            RecordField.Text

    let needsTextRead (item: ClientItem) =
        item.availability = Some ContentAvailability.Chunked
        || item.availability = Some ContentAvailability.ReadFailed

    let fieldAvailability field (item: ClientItem) =
        if item.fullText.ContainsKey field then
            Some ContentAvailability.Exact
        else
            match item.body, field with
            | ClientItemBody.Tool tool, RecordField.Arguments -> tool.fieldAvailability.TryFind field
            | ClientItemBody.Tool tool, RecordField.Diff ->
                tool.fieldAvailability.TryFind field
                |> Option.orElseWith (fun () ->
                    item.diff
                    |> Option.map (fun diff ->
                        if diff.complete then
                            ContentAvailability.Exact
                        else
                            ContentAvailability.Chunked))
            | _ -> item.availability

    let setFieldAvailability field value (item: ClientItem) =
        match item.body with
        | ClientItemBody.Tool tool when field <> textField item ->
            { item with
                body =
                    ClientItemBody.Tool
                        { tool with
                            fieldAvailability = tool.fieldAvailability.Add(field, value)
                        }
            }
        | _ -> { item with availability = Some value }

    let missingToolFields (item: ClientItem) =
        [
            RecordField.Arguments
            RecordField.Text
            if item.diff.IsSome then
                RecordField.Diff
        ]
        |> List.filter (fun field ->
            match fieldAvailability field item with
            | Some ContentAvailability.Chunked
            | Some ContentAvailability.ReadFailed -> true
            | _ -> false)

    let hasConversationBody (item: ClientItem) =
        item.kind = ItemKind.User || item.kind = ItemKind.Assistant

    let private bodyFields (item: ClientItem) =
        let count = item.partCount |> Option.defaultValue 0L |> int

        match item.parts with
        | [] when count = 0 -> Seq.singleton RecordField.Text
        | [ HistoryPart.Text _ ] when count <= 1 -> Seq.singleton RecordField.Text
        | parts ->
            seq {
                for index, part in List.indexed parts do
                    match part with
                    | HistoryPart.Text _ -> yield RecordField.part index
                    | HistoryPart.Saved(_, preview, _) when
                        int64 (Encoding.UTF8.GetByteCount preview)
                        >= ClientLimits.recordPartPreviewUtf8Bytes - 3L
                        ->
                        yield RecordField.part index
                    | HistoryPart.Image _
                    | HistoryPart.Saved _ -> ()

                for index = parts.Length to count - 1 do
                    yield RecordField.part index
            }

    let missingBodyField (item: ClientItem) =
        bodyFields item
        |> Seq.tryFind (fun field -> not (item.fullText.ContainsKey field))

    let isShell (item: ClientItem) =
        match item.body with
        | ClientItemBody.Shell _
        | ClientItemBody.CapturedShell _ -> true
        | _ -> false

    /// Output coordinates count UTF-16 characters in the complete sourced message.
    let outputText (item: ClientItem) (text: string) =
        if item.kind = ItemKind.Shell then
            Ok text
        else
            let range =
                item.shell
                |> Option.bind (function
                    | ShellMetadata.Completed capture -> Some capture.outputRange
                    | ShellMetadata.Retained range -> range
                    | ShellMetadata.Running _ -> None)

            match range with
            | Some(offset, length) when
                offset >= 0
                && length >= 0
                && offset <= text.Length
                && length <= text.Length - offset
                ->
                Ok(text.Substring(offset, length))
            | _ -> Error "The complete command output is unavailable."

    let displayText unavailable (item: ClientItem) =
        let text = item.fullText.TryFind(textField item) |> Option.defaultValue item.text

        if isShell item then
            outputText item text |> Result.defaultValue unavailable
        else
            text

[<RequireQualifiedAccess>]
type CallRef =
    | Call of string
    | Task of string

    member this.label =
        match this with
        | CallRef.Call call -> call
        | CallRef.Task id -> "task/" + id

    member this.callId =
        match this with
        | CallRef.Call call -> Some call
        | CallRef.Task _ -> None

/// A model step or tool call as the client tracks it, derived from tasks and streamed steps.
type CallSnapshot =
    {
        session: string
        reference: CallRef
        target: CallTargetView
        state: CallRunState
        sequence: int64

        arguments: string option
        result: string option
        problem: string option
        summary: ToolSummary option
        facts: TaskFactsSnapshot option
        /// The task waits for the user's permission answer; this says nothing about whether it ran.
        awaitingApproval: bool
    }

    member this.call = this.reference.label
