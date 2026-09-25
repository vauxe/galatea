namespace Galatea.Tui

[<RequireQualifiedAccess>]
type ReaderLayout =
    | Beside of conversationColumns: int
    | Below of conversationRows: int
    | Single

type TerminalLayout =
    { composerRows: int
      composerBorder: bool
      noticeRows: int
      workRows: int
      reader: ReaderLayout
      pickerWidth: int
      pickerRows: int }

module TerminalLayout =
    let isFileBrowser name = name = "files" || name = "changes"

    /// Reserve actual chrome before choosing a readable arrangement. Layout is
    /// derived from terminal cells; it never owns document or navigation state.
    let calculate columns rows draftRows notice reference shell jump =
        let fixedRows =
            1
            + (if reference then 1 else 0)
            + (if shell then 1 else 0)
            + (if jump then 1 else 0)

        let noticeRows = if notice then 1 else 0
        let available = max 1 (rows - fixedRows - noticeRows)
        let border = available >= 7
        let borderRows = if border then 2 else 0
        let composerRows = max 1 (min (min 6 draftRows) (available - borderRows - 4))
        let workRows = max 0 (available - borderRows - composerRows)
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
          composerBorder = border
          noticeRows = noticeRows
          workRows = workRows
          reader = reader
          pickerWidth = max 1 (min 72 columns)
          pickerRows = max 1 (min 18 workRows) }
