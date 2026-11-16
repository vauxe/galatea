namespace Galatea.Tui

open Galatea.Protocol

/// Semantic operation identity, independent of display text and request IDs.
[<RequireQualifiedAccess>]
type ClientOperation =
    | Message
    | Answer
    | Sessions
    | Rename
    | Control
    | History
    | Configuration
    | SessionMetadata
    | Search
    | Detail
    | Goal
    | QuitAgent
    | RecordText
    | ContentBytes
    | Copy
    | Budget
    | Binding
    | Shell
    | References
    | Retry
    | Recovery
    | Notice
    | Settings of SettingsOperation
    | Workspace of WorkspaceOperation

    static member ofHistory(request: HistoryRead) =
        match request.view with
        | HistoryReadView.InputDraft _ -> ClientOperation.Control
        | HistoryReadView.RecordText _ -> ClientOperation.RecordText
        | HistoryReadView.ContentBytes _ -> ClientOperation.ContentBytes
        | HistoryReadView.Conversation query when query.record.IsSome -> ClientOperation.Detail
        | HistoryReadView.Conversation query when query.query.IsSome -> ClientOperation.Search
        | HistoryReadView.Conversation _ -> ClientOperation.History

    static member ofRequest request =
        match request with
        | Request.Message _ -> ClientOperation.Message
        | Request.Answer _ -> ClientOperation.Answer
        | Request.Diagnostics _ -> ClientOperation.History
        | Request.Sessions _ -> ClientOperation.Sessions
        | Request.Rename _ -> ClientOperation.Rename
        | Request.Control(_, ControlRequest.Goal _) -> ClientOperation.Goal
        | Request.Control _ -> ClientOperation.Control
        | Request.ReadHistory(_, request) -> ClientOperation.ofHistory request
        | Request.Settings(_, request) -> ClientOperation.Settings(SettingsRequest.operation request)
        | Request.Workspace(_, request) -> ClientOperation.Workspace(WorkspaceAction.operation request.action)
        | Request.QuitAgent _ -> ClientOperation.QuitAgent

[<RequireQualifiedAccess>]
type RequestSource =
    | Answer of question: string
    | Operation
    | SettingsPanel of PanelKind
    | RecordText of record: RecordId * entry: string option * field: RecordField
    | Content of digest: string
    | Directory of path: string
    | TextCapture of CaptureSource
    | FileCapture of path: string * offset: int64 * maximum: int option

[<RequireQualifiedAccess>]
type FeedbackOwner =
    | Connection
    | Preferences
    | HistoryLimit
    | Server of session: string option
    | Local of target: string * action: ClientOperation
    | Message of target: string * id: string
    | Request of target: string * operation: ClientOperation * source: RequestSource

/// One unresolved condition per owning operation surface, not a notification history.
type ClientCondition =
    { occurrence: string
      target: string option
      text: string
      dismissed: bool
      order: int64 }

type ClientFeedback =
    { conditions: Map<FeedbackOwner, ClientCondition>
      actionOwner: FeedbackOwner option
      current: FeedbackOwner option
      transient: string option
      sequence: int64 }

    member this.notice =
        this.current
        |> Option.bind this.conditions.TryFind
        |> Option.filter (fun condition -> not condition.dismissed)
        |> Option.map _.text
        |> Option.orElse this.transient

module ClientFeedback =
    [<Literal>]
    let demoEchoNotice = "Demo echo · /settings"

    let actionTransient (feedback: ClientFeedback) =
        feedback.transient |> Option.filter (fun t -> t <> "" && t <> demoEchoNotice)

    let empty =
        { conditions = Map.empty
          actionOwner = None
          current = None
          transient = None
          sequence = 0L }

    let report owner occurrence target text feedback =
        let same =
            feedback.conditions.TryFind owner
            |> Option.filter (fun condition -> condition.occurrence = occurrence)

        let sequence = feedback.sequence + 1L

        let condition =
            { occurrence = occurrence
              target = target
              text = text
              dismissed = same |> Option.exists _.dismissed
              order = same |> Option.map _.order |> Option.defaultValue sequence }

        { feedback with
            conditions = feedback.conditions.Add(owner, condition)
            sequence = sequence
            transient = None }

    let resolve owner feedback =
        { feedback with
            conditions = feedback.conditions.Remove owner }

    let progress text feedback = { feedback with transient = Some text }

    let dismiss feedback =
        match feedback.current with
        | Some owner ->
            { feedback with
                conditions =
                    feedback.conditions
                    |> Map.change owner (Option.map (fun c -> { c with dismissed = true }))
                transient = None }
        | None -> { feedback with transient = None }

    let select target feedback =
        let priority owner condition =
            if owner = FeedbackOwner.Connection then
                0
            elif
                feedback.actionOwner = Some owner
                && (condition.target.IsNone || condition.target = Some target)
            then
                1
            elif condition.target = Some target then
                2
            else
                3

        let selected =
            feedback.conditions
            |> Map.toList
            |> List.filter (fun (_, condition) -> not condition.dismissed)
            |> List.sortBy (fun (owner, condition) ->
                priority owner condition, Some owner <> feedback.current, condition.order)
            |> List.tryHead

        { feedback with
            current = selected |> Option.map fst }

    let details (feedback: ClientFeedback) =
        let conditions = feedback.conditions |> Map.toList |> List.sortBy (snd >> _.order)

        match conditions with
        | [] -> feedback.notice |> Option.defaultValue "No unresolved notices."
        | [ _, condition ] -> condition.text
        | _ ->
            conditions
            |> List.map (fun (_, condition) ->
                (condition.target |> Option.defaultValue "Client") + ": " + condition.text)
            |> String.concat "\n\n"
