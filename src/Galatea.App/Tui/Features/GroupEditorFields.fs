namespace Galatea.Tui

[<RequireQualifiedAccess>]
type ChannelField =
    | Title
    | Archived
    | PresetName
    | TargetDirectory


[<RequireQualifiedAccess>]
type ChannelMemberField =
    | Handle
    | Workdir
    | Profile
    | Provider
    | Model
    | Effort
    | RolePrompt
    | Workspace
    | Coordinator


[<RequireQualifiedAccess>]
type GroupField =
    | Group of ChannelField
    | Member of draft: int * ChannelMemberField

    member this.key =
        match this with
        | GroupField.Group ChannelField.PresetName -> "group:preset"
        | GroupField.Group ChannelField.TargetDirectory -> "group:target"
        | GroupField.Group ChannelField.Title -> "group:title"
        | GroupField.Group ChannelField.Archived -> "group:archived"
        | GroupField.Member(index, field) ->
            let name =
                match field with
                | ChannelMemberField.Handle -> "handle"
                | ChannelMemberField.Workdir -> "workdir"
                | ChannelMemberField.Profile -> "profile"
                | ChannelMemberField.Provider -> "provider"
                | ChannelMemberField.Model -> "model"
                | ChannelMemberField.Effort -> "effort"
                | ChannelMemberField.RolePrompt -> "role-prompt"
                | ChannelMemberField.Workspace -> "workspace"
                | ChannelMemberField.Coordinator -> "coordinator"

            "group-member:" + string<int> index + ":" + name
