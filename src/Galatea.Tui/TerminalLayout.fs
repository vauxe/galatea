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
      workRows: int
      reader: ReaderLayout
      pickerWidth: int
      pickerRows: int }

module TerminalLayout =
    let isFileBrowser name = name = "files" || name = "changes"

    let isBrowser name =
        isFileBrowser name || name = "sessions" || name = "search"

    let isWorkArea name =
        List.contains
            name
            [ "diagnostics"
              "help"
              "status"
              "tools"
              "call"
              "notice"
              "preferences"
              "goal"
              "budget"
              "compact"
              "pause"
              "resume"
              "cancel"
              "end"
              "close"
              "setup" ]

    let isInline name = name = "rename"

    /// Reserve actual chrome before choosing a readable arrangement. Layout is
    /// derived from terminal cells; it never owns document or navigation state.
    let calculate columns rows draftRows supporting reference shell jump =
        // Symmetric input padding separates the editor from surrounding content.
        let composerGapRows = if rows >= 12 then 1 else 0
        let bottomPaddingRows = if rows >= 12 then 1 else 0

        let fixedRows =
            1
            + 2 * composerGapRows
            + bottomPaddingRows
            + (if reference then 1 else 0)
            + (if shell then 1 else 0)
            + (if jump then 1 else 0)

        // Keep input and status anchored when a notice or action hint changes.
        // Tiny windows reclaim the row unless it carries contextual information.
        let supportingRows = if rows >= 12 || supporting then 1 else 0
        let available = max 1 (rows - fixedRows - supportingRows)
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
          workRows = workRows
          reader = reader
          pickerWidth = max 1 (min 72 columns)
          pickerRows = max 1 (min 18 workRows) }
