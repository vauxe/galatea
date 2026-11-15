namespace Galatea.Tui

[<RequireQualifiedAccess>]
type PanelSurface =
    | DockedGate
    | RightDrawer
    | ReferencePopup
    | CenteredModal

[<RequireQualifiedAccess>]
type AvatarLayout =
    | LeftStage of stageColumns: int
    | TopCameo of stageRows: int
    | Hidden

type TerminalLayout =
    { headerRows: int
      horizonRows: int
      composerRows: int
      composerGapRows: int
      supportingRows: int
      bottomPaddingRows: int
      minimumRows: int
      workRows: int
      drawerColumns: int option }

module TerminalLayout =
    let isFileBrowser name =
        name = PanelKind.Files || name = PanelKind.Changes

    let isBrowser name =
        isFileBrowser name || name = PanelKind.Sessions || name = PanelKind.Search

    let panelSurface =
        function
        | PanelKind.Question -> PanelSurface.DockedGate
        | PanelKind.Reference -> PanelSurface.ReferencePopup
        | PanelKind.Reader
        | PanelKind.Files
        | PanelKind.Changes
        | PanelKind.Call
        | PanelKind.Item
        | PanelKind.Diagnostics -> PanelSurface.RightDrawer
        | PanelKind.Settings
        | PanelKind.Model
        | PanelKind.Setup
        | PanelKind.References
        | PanelKind.Sessions
        | PanelKind.Search
        | PanelKind.Status
        | PanelKind.Goal
        | PanelKind.Budget
        | PanelKind.Tools
        | PanelKind.Help
        | PanelKind.Notice
        | PanelKind.Preferences
        | PanelKind.Rename
        | PanelKind.Close
        | PanelKind.Rewind -> PanelSurface.CenteredModal

    let isDockedGate name =
        panelSurface name = PanelSurface.DockedGate

    let isRightDrawer name =
        panelSurface name = PanelSurface.RightDrawer

    let isCenteredModal name =
        panelSurface name = PanelSurface.CenteredModal

    let coversConversation (layout: TerminalLayout) (panelOpt: PanelKind option) =
        match panelOpt with
        | Some name ->
            match panelSurface name with
            | PanelSurface.CenteredModal -> true
            | PanelSurface.RightDrawer -> layout.drawerColumns.IsNone
            | PanelSurface.DockedGate
            | PanelSurface.ReferencePopup -> false
        | None -> false

    let avatarStageLayout columns rows conversationRows avatarEnabled =
        if not avatarEnabled then
            AvatarLayout.Hidden
        elif columns >= 110 && rows >= 18 then
            AvatarLayout.LeftStage(min 38 (max 28 (columns * 26 / 100)))
        elif columns >= 60 && rows - conversationRows >= 12 then
            AvatarLayout.TopCameo(min 14 (rows - conversationRows))
        else
            AvatarLayout.Hidden

    /// Reserve actual chrome before choosing a readable arrangement. Layout is
    /// derived from terminal cells; it never owns document or navigation state.
    let calculate columns rows draftRows supporting reference shell jump =
        let supportingRows = if rows >= 12 || supporting then 1 else 0

        let essentialRows =
            1
            + supportingRows
            + (if reference then 1 else 0)
            + (if shell then 1 else 0)
            + (if jump then 1 else 0)

        // Reclaim decoration before reducing the four-row reading area.
        let spare = rows - essentialRows - 5
        let composerGapRows = if rows >= 12 && spare >= 2 then 1 else 0
        let bottomPaddingRows = if rows >= 12 && spare >= 3 then 1 else 0

        let available =
            max 0 (rows - essentialRows - 2 * composerGapRows - bottomPaddingRows)

        let composerRows = max 1 (min (min 6 draftRows) (available - 4))
        let workRows = max 0 (available - composerRows)

        let drawerColumns =
            if columns >= 108 && workRows >= 10 then
                Some(min 68 (max 42 (columns * 44 / 100)))
            else
                None

        { headerRows = 1
          horizonRows = composerGapRows
          composerRows = composerRows
          composerGapRows = composerGapRows
          supportingRows = supportingRows
          bottomPaddingRows = bottomPaddingRows
          minimumRows = max 6 (essentialRows + 2)
          workRows = workRows
          drawerColumns = drawerColumns }

    /// Keep normal composer decoration and four reading rows when sharing the terminal.
    let minimumConversationRows rows (layout: TerminalLayout) = max 12 (rows - layout.workRows + 5)
