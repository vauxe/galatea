namespace Galatea.Tui

[<RequireQualifiedAccess>]
type PanelSurface =
    | DockedGate
    | BottomSheet
    | ReferencePopup

type TerminalLayout =
    { headerRows: int
      composerRows: int
      composerGapRows: int
      attachmentRows: int
      supportingRows: int
      bottomPaddingRows: int
      minimumRows: int
      workRows: int }

module TerminalLayout =
    let panelSurface =
        function
        | PanelKind.Question
        | PanelKind.Rewind
        | PanelKind.Rename
        | PanelKind.Close
        | PanelKind.Leave -> PanelSurface.DockedGate
        | PanelKind.Reference -> PanelSurface.ReferencePopup
        | PanelKind.Call
        | PanelKind.Item
        | PanelKind.Diagnostics
        | PanelKind.Settings
        | PanelKind.SettingsDetail
        | PanelKind.Channels
        | PanelKind.ChannelDetail
        | PanelKind.Profiles
        | PanelKind.ProfileDetail
        | PanelKind.ModelPicker
        | PanelKind.PathPicker
        | PanelKind.Sessions
        | PanelKind.Search
        | PanelKind.PromptHistory
        | PanelKind.Status
        | PanelKind.Context
        | PanelKind.Tools
        | PanelKind.Btw
        | PanelKind.Help
        | PanelKind.Notice -> PanelSurface.BottomSheet

    let isDockedGate name =
        panelSurface name = PanelSurface.DockedGate

    let isBottomSheet name =
        panelSurface name = PanelSurface.BottomSheet

    let hasDrawer (panel: PanelKind option) = panel |> Option.exists isBottomSheet

    let drawerHeight lines headerRows naturalRows =
        let available = max 0 (lines - headerRows - 1)
        let maxDrawerRows = max 6 available
        min available (max 6 (min naturalRows maxDrawerRows))

    let avatarBackdropActive columns rows avatarEnabled =
        avatarEnabled && columns >= 20 && rows >= 8

    /// Reserve actual chrome before choosing a readable arrangement. Layout is
    /// derived from terminal cells; it never owns document or navigation state.
    let calculate rows draftRows supporting shell jump =
        let supportingRows = if rows >= 8 || supporting then 1 else 0

        let essentialRows =
            1 + supportingRows + (if shell then 1 else 0) + (if jump then 1 else 0)

        // Reclaim decoration before reducing the four-row reading area.
        let spare = rows - essentialRows - 5
        let composerGapRows = 1
        let bottomPaddingRows = if rows >= 12 && spare >= 3 then 1 else 0

        let available = max 0 (rows - essentialRows - bottomPaddingRows)

        let composerRows = max 1 (min (min 6 draftRows) (available - 4))
        let workRows = max 0 (available - composerRows)

        { headerRows = 0
          composerRows = composerRows
          composerGapRows = composerGapRows
          attachmentRows = 0
          supportingRows = supportingRows
          bottomPaddingRows = bottomPaddingRows
          minimumRows = max 6 (essentialRows + 2)
          workRows = workRows }
