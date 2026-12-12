namespace Galatea.Tui

open Galatea.Core
open Galatea.Protocol

/// Semantic operation identity, independent of display text and request IDs.
[<RequireQualifiedAccess>]
type ClientOperation =
    | Message
    | Answer
    | Sessions
    | Rename
    | Btw
    | Control
    | Profiles
    | HostStatus
    | GroupManagement
    | GroupList
    | GroupHistory
    | GroupPost
    | GroupSubscription
    | GroupAnswer
    | Worktrees
    | DeleteSession
    | History
    | Context
    | Configuration
    | SessionMetadata
    | Search
    | RecordText
    | Copy
    | ClipboardImage
    | ExternalEditor
    | ProjectMemory
    | ExtraDirectories
    | Budget
    | Binding
    | Shell
    | Retry
    | Recovery
    | Notice
    | Preferences
    | ThemeDiscovery
    | Avatar
    | Settings of SettingsOperation

    member this.isGroup =
        match this with
        | ClientOperation.GroupManagement
        | ClientOperation.GroupList
        | ClientOperation.GroupHistory
        | ClientOperation.GroupPost
        | ClientOperation.GroupSubscription
        | ClientOperation.GroupAnswer -> true
        | _ -> false

    static member ofHistory(request: HistoryRead) =
        match request.view with
        | HistoryReadView.InputDraft _ -> ClientOperation.Control
        | HistoryReadView.Context -> ClientOperation.Context
        | HistoryReadView.RecordText _ -> ClientOperation.RecordText
        | HistoryReadView.Conversation query when query.query.IsSome -> ClientOperation.Search
        | HistoryReadView.Conversation _ -> ClientOperation.History

    static member ofRequest request =
        match request with
        | Request.Message _ -> ClientOperation.Message
        | Request.Answer _ -> ClientOperation.Answer
        | Request.Run _
        | Request.GetSession _
        | Request.ContinueSession _ -> ClientOperation.SessionMetadata
        | Request.Sessions _ -> ClientOperation.Sessions
        | Request.Rename _ -> ClientOperation.Rename
        | Request.Btw _ -> ClientOperation.Btw
        | Request.Control _ -> ClientOperation.Control
        | Request.ReadHistory(_, request) -> ClientOperation.ofHistory request
        | Request.Settings(_, request) -> ClientOperation.Settings(SettingsRequest.operation request)
        | Request.GroupPreset _ -> ClientOperation.GroupManagement
        | Request.Profile _ -> ClientOperation.Profiles
        | Request.HostStatus _ -> ClientOperation.HostStatus
        | Request.Worktree _ -> ClientOperation.Worktrees
        | Request.DeleteSession _ -> ClientOperation.DeleteSession
        | Request.Group(_, GroupRequest.List _) -> ClientOperation.GroupList
        | Request.Group(_, GroupRequest.History _) -> ClientOperation.GroupHistory
        | Request.Group(_, GroupRequest.Post _) -> ClientOperation.GroupPost
        | Request.Group _ -> ClientOperation.GroupManagement
        | Request.SubscribeSession _
        | Request.Subscribe _
        | Request.QuitAgent _ -> ClientOperation.Control

[<RequireQualifiedAccess>]
type RequestSource =
    | Answer of session: string * question: string
    | Operation
    | RecordText of record: RecordId * entry: string * field: RecordField

[<RequireQualifiedAccess>]
type DefaultSaveSection =
    | Model
    | Permissions

module DefaultSaveSection =
    let ofConfiguration =
        function
        | ConfigurationSection.Model _ -> Some DefaultSaveSection.Model
        | ConfigurationSection.Permissions _ -> Some DefaultSaveSection.Permissions
        | _ -> None

[<RequireQualifiedAccess>]
type FeedbackOwner =
    | Connection
    | Server of session: string option
    | StartupNotice of instance: string * index: int
    | Global of action: ClientOperation
    | ChatDefaultSave of DefaultSaveSection
    | Local of target: string * action: ClientOperation
    | Message of target: string * id: string
    | Request of target: string * operation: ClientOperation * source: RequestSource

/// One unresolved condition per owning operation surface, not a notification history.
type ClientCondition =
    {
        occurrence: string
        target: string option
        text: string
        dismissed: bool
        order: int64
    }

[<RequireQualifiedAccess>]
type NoticeSeverity =
    | InProgress
    | Confirmation of int64
    | Attention

type ClientProgress =
    {
        text: string
        details: bool
        severity: NoticeSeverity
    }

type ClientFeedback =
    {
        conditions: Map<FeedbackOwner, ClientCondition>
        actionOwner: FeedbackOwner option
        current: FeedbackOwner option
        progress: ClientProgress option
        sequence: int64
    }

    member this.transient = this.progress |> Option.map _.text

    member this.notice =
        this.current
        |> Option.bind this.conditions.TryFind
        |> Option.filter (fun condition -> not condition.dismissed)
        |> Option.map _.text
        |> Option.orElse this.transient

module ClientFeedback =
    [<Literal>]
    let unconfiguredModelHint = "No model configured · Enter or /setup"

    let defaultsSavedNotice = "Configuration saved"

    let actionTransient (feedback: ClientFeedback) =
        feedback.transient
        |> Option.filter (fun t -> t <> "" && t <> unconfiguredModelHint)

    let empty =
        {
            conditions = Map.empty
            actionOwner = None
            current = None
            progress = None
            sequence = 0L
        }

    let report owner occurrence target text feedback =
        let same =
            feedback.conditions.TryFind owner
            |> Option.filter (fun condition -> condition.occurrence = occurrence)

        let sequence = feedback.sequence + 1L

        let condition =
            {
                occurrence = occurrence
                target = target
                text = text
                dismissed = same |> Option.exists _.dismissed
                order = same |> Option.map _.order |> Option.defaultValue sequence
            }

        { feedback with
            conditions = feedback.conditions.Add(owner, condition)
            sequence = sequence
            progress = None
        }

    let resolve owner feedback =
        { feedback with
            conditions = feedback.conditions.Remove owner
        }

    let progress text feedback =
        { feedback with
            progress =
                Some
                    {
                        text = text
                        details = true
                        severity = NoticeSeverity.InProgress
                    }
        }

    let attention text feedback =
        { feedback with
            progress =
                Some
                    {
                        text = text
                        details = true
                        severity = NoticeSeverity.Attention
                    }
        }

    let private confirmation details text feedback =
        let id = feedback.sequence + 1L

        { feedback with
            sequence = id
            progress =
                Some
                    {
                        text = text
                        details = details
                        severity = NoticeSeverity.Confirmation id
                    }
        }

    let confirm text feedback = confirmation true text feedback

    let permissionMode (mode: PermissionMode) feedback =
        confirmation false ($"Permission mode: {mode.key}.") feedback

    let confirmationId feedback =
        feedback.progress
        |> Option.bind (fun progress ->
            match progress.severity with
            | NoticeSeverity.Confirmation id -> Some id
            | _ -> None)

    let expire id feedback =
        if confirmationId feedback = Some id then
            { feedback with progress = None }
        else
            feedback

    let clearConfirmation feedback =
        match confirmationId feedback with
        | Some id -> expire id feedback
        | None -> feedback

    let dismiss feedback =
        match feedback.current with
        | Some owner ->
            { feedback with
                conditions =
                    feedback.conditions
                    |> Map.change owner (Option.map (fun c -> { c with dismissed = true }))
                progress = None
            }
        | None -> { feedback with progress = None }

    let selectWhere visible target feedback =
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
            |> List.filter (fun (owner, condition) -> visible owner && not condition.dismissed)
            |> List.sortBy (fun (owner, condition) ->
                priority owner condition, Some owner <> feedback.current, condition.order)
            |> List.tryHead

        { feedback with
            current = selected |> Option.map fst
        }

    let select target feedback =
        selectWhere (fun _ -> true) target feedback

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
