namespace Galatea.Tui

[<RequireQualifiedAccess>]
type ActiveSurface =
    | Session of key: string
    | Channel of channelId: string

    member this.target =
        match this with
        | ActiveSurface.Session key
        | ActiveSurface.Channel key -> key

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
