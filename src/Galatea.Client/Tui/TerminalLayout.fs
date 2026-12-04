namespace Galatea.Tui

type TerminalLayout =
    {
        composerRows: int
        composerGapRows: int
        attachmentRows: int
        todoRows: int
        shortcutRows: int
        supportingRows: int
        minimumRows: int
        workRows: int
    }

module TerminalLayout =
    let panelSurface (page: PanelPage) = page.surface

    let isDockedGate page =
        match panelSurface page with
        | PanelSurface.Dock _ -> true
        | _ -> false

    let isBottomSheet page = panelSurface page = PanelSurface.Sheet

    let hasDrawer (panel: ClientPanel option) =
        panel
        |> Option.exists (fun panel -> panel.state.meta.transcriptOverlay = TranscriptOverlay.Cover)

    let sheetHeight available =
        let available = max 0 available
        min available (max 12 (available * 3 / 4))

    let pmxBackdropActive columns rows =
        columns >= 20
        && rows >= 6
        && Galatea.Avatar.WorkerProtocol.validDimensions columns rows

    /// Reserve actual chrome before choosing a readable arrangement. Layout is
    /// derived from terminal cells; it never owns document or navigation state.
    let shortcutRows rows = min 13 (max 1 (rows - 7))

    let calculate rows draftRows =
        let supportingRows = if rows >= 7 then 1 else 0
        let composerGapRows = if rows >= 6 then 1 else 0
        let available = max 0 (rows - supportingRows - composerGapRows)

        let composerRows = max 1 (min (min 6 draftRows) (available - 4))
        let workRows = max 0 (available - composerRows)

        {
            composerRows = composerRows
            composerGapRows = composerGapRows
            attachmentRows = 0
            todoRows = 0
            shortcutRows = 0
            supportingRows = supportingRows
            minimumRows = 5
            workRows = workRows
        }
