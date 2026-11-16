namespace Galatea.Tui

[<RequireQualifiedAccess>]
type PanelSurface =
    | DockedGate
    | BottomSheet
    | RightDrawer
    | ReferencePopup

[<RequireQualifiedAccess>]
type AvatarLayout =
    | LeftStage of stageColumns: int
    | TopCameo of stageRows: int
    | Hidden

type TerminalLayout =
    { headerRows: int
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
        | PanelKind.Question
        | PanelKind.Rewind
        | PanelKind.Rename
        | PanelKind.Close -> PanelSurface.DockedGate
        | PanelKind.Reference -> PanelSurface.ReferencePopup
        | PanelKind.Reader
        | PanelKind.Files
        | PanelKind.Changes
        | PanelKind.References -> PanelSurface.RightDrawer
        | PanelKind.Call
        | PanelKind.Item
        | PanelKind.Diagnostics
        | PanelKind.Settings
        | PanelKind.Model
        | PanelKind.Setup
        | PanelKind.Sessions
        | PanelKind.Search
        | PanelKind.Status
        | PanelKind.Goal
        | PanelKind.Budget
        | PanelKind.Tools
        | PanelKind.Help
        | PanelKind.Notice -> PanelSurface.BottomSheet

    let isDockedGate name =
        panelSurface name = PanelSurface.DockedGate

    let isBottomSheet name =
        panelSurface name = PanelSurface.BottomSheet

    let isRightDrawer name =
        panelSurface name = PanelSurface.RightDrawer

    let coversConversation (layout: TerminalLayout) (panelOpt: PanelKind option) =
        match panelOpt with
        | Some name ->
            match panelSurface name with
            | PanelSurface.BottomSheet -> true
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

    let avatarStageLayoutForPanel columns rows conversationRows avatarEnabled (panelOpt: PanelKind option) =
        if not avatarEnabled then
            AvatarLayout.Hidden
        else
            match panelOpt with
            | Some name when isBottomSheet name -> AvatarLayout.Hidden
            | Some name when isRightDrawer name ->
                if columns >= 132 && rows >= 18 then
                    AvatarLayout.LeftStage(min 28 (max 24 (columns * 18 / 100)))
                else
                    AvatarLayout.Hidden
            | _ -> avatarStageLayout columns rows conversationRows true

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
          composerRows = composerRows
          composerGapRows = composerGapRows
          supportingRows = supportingRows
          bottomPaddingRows = bottomPaddingRows
          minimumRows = max 6 (essentialRows + 2)
          workRows = workRows
          drawerColumns = drawerColumns }

    /// Keep normal composer decoration and four reading rows when sharing the terminal.
    let minimumConversationRows rows (layout: TerminalLayout) = max 12 (rows - layout.workRows + 5)
