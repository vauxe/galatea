namespace Galatea.Tui

[<RequireQualifiedAccess>]
type PanelSurface =
    | DockedGate
    | BottomSheet
    | ReferencePopup
    | InlineShortcuts

type TerminalLayout =
    { headerRows: int
      composerRows: int
      composerGapRows: int
      attachmentRows: int
      shortcutRows: int
      supportingRows: int
      minimumRows: int
      workRows: int }

module TerminalLayout =
    let panelSurface =
        function
        | PanelKind.ModelPicker
        | PanelKind.Btw
        | PanelKind.PromptHistory
        | PanelKind.Question
        | PanelKind.Rewind
        | PanelKind.Rename
        | PanelKind.Close
        | PanelKind.Leave -> PanelSurface.DockedGate
        | PanelKind.Reference -> PanelSurface.ReferencePopup
        | PanelKind.Help -> PanelSurface.InlineShortcuts
        | PanelKind.Call
        | PanelKind.Item
        | PanelKind.Diagnostics
        | PanelKind.QuickSetup
        | PanelKind.Settings
        | PanelKind.SettingsDetail
        | PanelKind.Channels
        | PanelKind.ChannelDetail
        | PanelKind.Profiles
        | PanelKind.ProfileDetail
        | PanelKind.PathPicker
        | PanelKind.Sessions
        | PanelKind.Search
        | PanelKind.Status
        | PanelKind.Context
        | PanelKind.Tools
        | PanelKind.Notice -> PanelSurface.BottomSheet

    let isDockedGate name =
        panelSurface name = PanelSurface.DockedGate

    let isBottomSheet name =
        panelSurface name = PanelSurface.BottomSheet

    let hasDrawer (panel: PanelKind option) = panel |> Option.exists isBottomSheet

    let sheetHeight available =
        let available = max 0 available
        min available (max 12 (available * 3 / 4))

    let avatarBackdropActive columns rows avatarEnabled =
        avatarEnabled && columns >= 20 && rows >= 8

    let companionBackdropActive columns rows companionEnabled =
        companionEnabled && Galatea.Avatar.CompanionRenderer.shouldRender columns rows

    /// Reserve actual chrome before choosing a readable arrangement. Layout is
    /// derived from terminal cells; it never owns document or navigation state.
    let shortcutColumns columns rows =
        if columns < 52 || rows < 14 then 1
        elif columns < 80 then 2
        else 3

    let shortcutRows columns rows =
        let columns = shortcutColumns columns rows
        min (12 / columns) (max 1 (rows - 7))

    let calculate rows draftRows =
        let supportingRows = if rows >= 7 then 1 else 0
        let composerGapRows = if rows >= 6 then 1 else 0
        let available = max 0 (rows - supportingRows - composerGapRows)

        let composerRows = max 1 (min (min 6 draftRows) (available - 4))
        let workRows = max 0 (available - composerRows)

        { headerRows = 0
          composerRows = composerRows
          composerGapRows = composerGapRows
          attachmentRows = 0
          shortcutRows = 0
          supportingRows = supportingRows
          minimumRows = 5
          workRows = workRows }
