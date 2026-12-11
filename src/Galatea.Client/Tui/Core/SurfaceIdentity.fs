namespace Galatea.Tui

open Galatea.App.Common
open Galatea.Protocol

[<RequireQualifiedAccess>]
type ActiveSurface =
    | Session of key: string
    | Group of groupId: string

    member this.target =
        match this with
        | ActiveSurface.Session key
        | ActiveSurface.Group key -> key

[<RequireQualifiedAccess>]
type RuleGroup =
    | Allow
    | Ask
    | Deny

    member this.key =
        match this with
        | RuleGroup.Allow -> "allow"
        | RuleGroup.Ask -> "ask"
        | RuleGroup.Deny -> "deny"

[<RequireQualifiedAccess>]
type HookGroup =
    | PreToolUse
    | PostToolUse
    | Stop

    member this.key =
        match this with
        | HookGroup.PreToolUse -> "pre_tool_use"
        | HookGroup.PostToolUse -> "post_tool_use"
        | HookGroup.Stop -> "stop"

[<RequireQualifiedAccess>]
type AdmissionState =
    | Unknown
    | NotSent
    | Refused

    member this.label =
        match this with
        | AdmissionState.Unknown -> "unconfirmed"
        | AdmissionState.NotSent -> "not sent"
        | AdmissionState.Refused -> "refused"

[<RequireQualifiedAccess>]
type CopyContent =
    | Record of Galatea.Protocol.RecordField
    | ShellOutput

    member this.source =
        match this with
        | CopyContent.Record field -> field
        | CopyContent.ShellOutput -> Galatea.Protocol.RecordField.Text

[<RequireQualifiedAccess>]
type FocusRegion =
    | Omni
    | Composer
    | Conversation
    | Panel
    | Avatar

    member this.key =
        match this with
        | FocusRegion.Omni -> "omni"
        | FocusRegion.Composer -> "composer"
        | FocusRegion.Conversation -> "conversation"
        | FocusRegion.Panel -> "panel"
        | FocusRegion.Avatar -> "avatar"

    static member ofKey =
        function
        | "omni" -> FocusRegion.Omni
        | ""
        | "composer" -> FocusRegion.Composer
        | "conversation" -> FocusRegion.Conversation
        | "panel" -> FocusRegion.Panel
        | "avatar" -> FocusRegion.Avatar
        | _ -> FocusRegion.Composer

[<RequireQualifiedAccess>]
type AvatarControl =
    | Stage

    member this.key =
        match this with
        | AvatarControl.Stage -> "avatar:stage"

[<RequireQualifiedAccess>]
type ComposerControl =
    | Editor
    | Sharing
    | Todo

    /// Control keys are `<region>:<control>`, so the editor key differs from its region key.
    member this.key =
        match this with
        | ComposerControl.Editor -> "composer:editor"
        | ComposerControl.Sharing -> "composer:sharing"
        | ComposerControl.Todo -> "composer:todo"

    static member tryOfKey key =
        [ ComposerControl.Editor; ComposerControl.Sharing; ComposerControl.Todo ]
        |> List.tryFind (fun control -> control.key = key)

[<RequireQualifiedAccess>]
type OmniControl =
    | Editor
    | Card

    member this.key =
        match this with
        | OmniControl.Editor -> "omni:editor"
        | OmniControl.Card -> "omni:card"

/// Composer state is scoped by conversation and input mode.
[<RequireQualifiedAccess>]
type EditorKey =
    | Message of conversation: string
    | GroupMessage of groupId: string
    | Shell of conversation: string
    | PrivateAnswer of conversation: string * session: string * question: string
    | GroupAnswer of group: string * session: string * question: string

    static member prompt =
        function
        | ActiveSurface.Session key -> EditorKey.Message key
        | ActiveSurface.Group cid -> EditorKey.GroupMessage cid

    static member composer conversation shell =
        if shell then
            EditorKey.Shell conversation
        else
            EditorKey.Message conversation

[<RequireQualifiedAccess>]
type AvailableModelState =
    | Loading of requestId: string * previous: AvailableModel list option
    | Ready of AvailableModel list
    | Failed of reason: string * previous: AvailableModel list option

    member this.models =
        match this with
        | Ready models -> Some models
        | Loading(_, previous)
        | Failed(_, previous) -> previous

type AvailableModelEntry =
    {
        definition: ProviderDto option
        state: AvailableModelState
    }

module internal AvailableModels =
    let candidates (models: AvailableModel list) suggestions =
        [
            for item in models -> item.slug, item.display_name
            for slug in suggestions -> slug, slug
        ]

    let matching query =
        List.filter (fun (slug, name) -> AvailableModel.matches query slug name)

    let finish previous =
        function
        | Ok models -> AvailableModelState.Ready models
        | Error reason -> AvailableModelState.Failed(reason, previous)

    let reconcileEffort support chosen retained =
        match support with
        | ReasoningSupport.Supported(levels, preferred) ->
            chosen
            |> Option.filter (fun value -> List.contains value levels)
            |> Option.defaultValue preferred
            |> Some
        | ReasoningSupport.Unknown -> retained
        | ReasoningSupport.Unsupported -> None
