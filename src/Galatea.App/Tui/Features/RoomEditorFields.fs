namespace Galatea.Tui

[<RequireQualifiedAccess>]
type ChannelField =
    | Title
    | Mode
    | Archived


[<RequireQualifiedAccess>]
type ChannelMemberField =
    | Handle
    | Workdir
    | RolePrompt
    | ChatOnly


[<RequireQualifiedAccess>]
type RoomField =
    | Room of ChannelField
    | Member of draft: int * ChannelMemberField

    member this.key =
        match this with
        | RoomField.Room ChannelField.Title -> "room:title"
        | RoomField.Room ChannelField.Mode -> "room:mode"
        | RoomField.Room ChannelField.Archived -> "room:archived"
        | RoomField.Member(index, field) ->
            let name =
                match field with
                | ChannelMemberField.Handle -> "handle"
                | ChannelMemberField.Workdir -> "workdir"
                | ChannelMemberField.RolePrompt -> "role"
                | ChannelMemberField.ChatOnly -> "chat-only"

            "room-member:" + string<int> index + ":" + name
