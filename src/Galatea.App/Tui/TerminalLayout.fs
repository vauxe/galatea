namespace Galatea.Tui

open Galatea.Avatar

[<RequireQualifiedAccess>]
type PanelSurface =
    | DockedGate
    | BottomSheet
    | ReferencePopup

[<RequireQualifiedAccess>]
type AvatarLayout =
    | LeftStage of stageColumns: int
    | TopCameo of stageRows: int
    | FullStage
    | Hidden

type TerminalLayout =
    { headerRows: int
      composerRows: int
      composerGapRows: int
      supportingRows: int
      bottomPaddingRows: int
      minimumRows: int
      workRows: int }

module TerminalLayout =
    let isBrowser name =
        name = PanelKind.Sessions || name = PanelKind.Search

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
        | PanelKind.Model
        | PanelKind.Setup
        | PanelKind.Sessions
        | PanelKind.Search
        | PanelKind.Status
        | PanelKind.Budget
        | PanelKind.Tools
        | PanelKind.Help
        | PanelKind.Notice -> PanelSurface.BottomSheet

    let isDockedGate name =
        panelSurface name = PanelSurface.DockedGate

    let isBottomSheet name =
        panelSurface name = PanelSurface.BottomSheet

    let coversConversation (panelOpt: PanelKind option) = panelOpt |> Option.exists isBottomSheet

    let avatarStageLayout columns rows conversationRows avatarEnabled =
        if not avatarEnabled then
            AvatarLayout.Hidden
        elif columns >= 110 && rows >= 18 then
            AvatarLayout.LeftStage(min 112 (max 32 (min (columns - 66) (columns * 44 / 100))))
        elif columns >= 60 && rows - conversationRows >= 12 then
            AvatarLayout.TopCameo(min (max 14 (rows / 2)) (rows - conversationRows))
        else
            AvatarLayout.Hidden

    let avatarStageLayoutForPanel columns rows conversationRows avatarEnabled (panelOpt: PanelKind option) =
        if not avatarEnabled then
            AvatarLayout.Hidden
        else
            match panelOpt with
            | Some name when isBottomSheet name -> AvatarLayout.Hidden
            | _ -> avatarStageLayout columns rows conversationRows true

    let avatarStageLayoutForModeWithDialog
        (mode: AvatarStageMode)
        columns
        rows
        conversationRows
        avatarEnabled
        omniVisible
        (panelOpt: PanelKind option)
        fullDialogOpen
        =
        if not avatarEnabled then
            AvatarLayout.Hidden
        else
            match mode with
            | AvatarStageMode.Split -> avatarStageLayoutForPanel columns rows conversationRows true panelOpt
            | AvatarStageMode.Cinema ->
                match panelOpt with
                | Some name when isBottomSheet name -> AvatarLayout.Hidden
                | _ ->
                    let dialogRows = max conversationRows (min 15 (rows * 25 / 100))

                    if columns >= 60 && rows - dialogRows >= 12 then
                        AvatarLayout.TopCameo(rows - dialogRows)
                    else
                        avatarStageLayout columns rows conversationRows true
            | AvatarStageMode.Full ->
                if omniVisible || panelOpt.IsSome then
                    avatarStageLayoutForPanel columns rows conversationRows true panelOpt
                elif fullDialogOpen then
                    let dialogRows = max conversationRows (min 14 (rows * 25 / 100))

                    if columns >= 60 && rows - dialogRows >= 10 then
                        AvatarLayout.TopCameo(rows - dialogRows)
                    else
                        avatarStageLayout columns rows conversationRows true
                elif columns >= 20 && rows >= 8 then
                    AvatarLayout.FullStage
                else
                    AvatarLayout.Hidden

    let avatarStageLayoutForMode
        (mode: AvatarStageMode)
        columns
        rows
        conversationRows
        avatarEnabled
        omniVisible
        (panelOpt: PanelKind option)
        =
        avatarStageLayoutForModeWithDialog mode columns rows conversationRows avatarEnabled omniVisible panelOpt false

    /// Reserve actual chrome before choosing a readable arrangement. Layout is
    /// derived from terminal cells; it never owns document or navigation state.
    let calculate rows draftRows supporting shell jump =
        let supportingRows = if rows >= 12 || supporting then 1 else 0

        let essentialRows =
            1 + supportingRows + (if shell then 1 else 0) + (if jump then 1 else 0)

        // Reclaim decoration before reducing the four-row reading area.
        let spare = rows - essentialRows - 5
        let composerGapRows = if rows >= 12 && spare >= 2 then 1 else 0
        let bottomPaddingRows = if rows >= 12 && spare >= 3 then 1 else 0

        let available =
            max 0 (rows - essentialRows - 2 * composerGapRows - bottomPaddingRows)

        let composerRows = max 1 (min (min 6 draftRows) (available - 4))
        let workRows = max 0 (available - composerRows)

        { headerRows = 1
          composerRows = composerRows
          composerGapRows = composerGapRows
          supportingRows = supportingRows
          bottomPaddingRows = bottomPaddingRows
          minimumRows = max 6 (essentialRows + 2)
          workRows = workRows }

    /// Keep normal composer decoration and four reading rows when sharing the terminal.
    let minimumConversationRows rows (layout: TerminalLayout) = max 12 (rows - layout.workRows + 5)
