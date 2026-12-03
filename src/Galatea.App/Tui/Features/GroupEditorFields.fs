namespace Galatea.Tui

[<RequireQualifiedAccess>]
type GroupHeaderField =
    | Title
    | Archived
    | PresetName
    | TargetDirectory


[<RequireQualifiedAccess>]
type GroupMemberField =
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
    | Group of GroupHeaderField
    | Member of draft: int * GroupMemberField

    member this.key =
        match this with
        | GroupField.Group GroupHeaderField.PresetName -> "group:preset"
        | GroupField.Group GroupHeaderField.TargetDirectory -> "group:target"
        | GroupField.Group GroupHeaderField.Title -> "group:title"
        | GroupField.Group GroupHeaderField.Archived -> "group:archived"
        | GroupField.Member(index, field) ->
            let name =
                match field with
                | GroupMemberField.Handle -> "handle"
                | GroupMemberField.Workdir -> "workdir"
                | GroupMemberField.Profile -> "profile"
                | GroupMemberField.Provider -> "provider"
                | GroupMemberField.Model -> "model"
                | GroupMemberField.Effort -> "effort"
                | GroupMemberField.RolePrompt -> "role-prompt"
                | GroupMemberField.Workspace -> "workspace"
                | GroupMemberField.Coordinator -> "coordinator"

            "group-member:" + string<int> index + ":" + name
