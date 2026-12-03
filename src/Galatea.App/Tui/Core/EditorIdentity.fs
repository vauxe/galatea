namespace Galatea.Tui

/// Composer state is scoped by conversation and input mode.
[<RequireQualifiedAccess>]
type EditorKey =
    | Message of conversation: string
    | ChannelMessage of channelId: string
    | Shell of conversation: string
    | PrivateAnswer of conversation: string * session: string * question: string
    | GroupAnswer of group: string * session: string * question: string

    static member prompt =
        function
        | ActiveSurface.Session key -> EditorKey.Message key
        | ActiveSurface.Channel cid -> EditorKey.ChannelMessage cid

    static member composer conversation shell =
        if shell then
            EditorKey.Shell conversation
        else
            EditorKey.Message conversation

module internal PanelKeys =
    let list panel slot =
        ({ panel = panel; slot = slot }: ListSelection).terminalKey

    let button (panel: PanelKind) (local: string) = panel.key + ":button:" + local
    let entry (panel: PanelKind) (field: FormField) = panel.key + ":entry:" + field.key
    let scroll (panel: PanelKind) (local: string) = panel.key + ":scroll:" + local
