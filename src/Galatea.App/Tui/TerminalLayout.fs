namespace Galatea.Tui

[<RequireQualifiedAccess>]
type ReaderLayout =
    | Beside of conversationColumns: int
    | Below of conversationRows: int
    | Single

type TerminalLayout =
    { composerRows: int
      composerGapRows: int
      supportingRows: int
      bottomPaddingRows: int
      minimumRows: int
      workRows: int
      reader: ReaderLayout
      pickerWidth: int
      pickerRows: int }

module TerminalLayout =
    let isFileBrowser name =
        name = PanelKind.Files || name = PanelKind.Changes

    let isBrowser name =
        isFileBrowser name || name = PanelKind.Sessions || name = PanelKind.Search

    let isWorkArea name =
        List.contains
            name
            [ PanelKind.Diagnostics
              PanelKind.Question
              PanelKind.Help
              PanelKind.Status
              PanelKind.Tools
              PanelKind.Call
              PanelKind.Notice
              PanelKind.Preferences
              PanelKind.Goal
              PanelKind.Budget
              PanelKind.Rewind
              PanelKind.Compact
              PanelKind.Pause
              PanelKind.Resume
              PanelKind.Cancel
              PanelKind.End
              PanelKind.Close
              PanelKind.Setup ]

    let isInline name = name = PanelKind.Rename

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
        // The reader's heading and controls occupy three rows in either layout.
        let contentRows = max 0 (workRows - 3)

        let reader =
            if columns >= 109 && contentRows >= 10 then
                ReaderLayout.Beside(max 48 (min 84 (min (columns - 61) (columns * 2 / 5))))
            elif contentRows >= 21 then
                ReaderLayout.Below(max 8 (min (contentRows - 13) (contentRows * 2 / 5)))
            else
                ReaderLayout.Single

        { composerRows = composerRows
          composerGapRows = composerGapRows
          supportingRows = supportingRows
          bottomPaddingRows = bottomPaddingRows
          minimumRows = max 6 (essentialRows + 2)
          workRows = workRows
          reader = reader
          pickerWidth = max 1 (min 72 columns)
          pickerRows = max 1 (min 18 workRows) }

    /// Keep normal composer decoration and four reading rows when sharing the terminal.
    let minimumConversationRows rows (layout: TerminalLayout) = max 12 (rows - layout.workRows + 4)
