namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal WorkspacePanel =
    let renderDirectoryChange (frame: PanelRenderFrame) action =
        let state = frame.state
        let dispatch = renderDispatch frame

        state.activePanel
        |> Option.iter (fun id -> dispatch (ClientAction.UpdateDirectory(id, action)))

    let renderDirectory (frame: PanelRenderFrame) name cursor =
        let panel = frame.panel
        let showIgnored = panel.view.showIgnored
        let workspace = renderWorkspace frame

        workspace (WorkspaceAction.List(name, cursor, 128, showIgnored))

    let renderOpenDirectory (frame: PanelRenderFrame) name =
        let changeDirectory = renderDirectoryChange frame
        let directory = renderDirectory frame

        changeDirectory (DirectoryAction.Expand name)
        directory name None

    let renderWorkspaceToolbar (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let ellipsis = frame.ellipsis
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let pageModel = renderPageModel frame
        let changePage = renderChangePage frame
        let directoryRoot = panel.tree.root

        let path = ClientEditors.pageText panel PanelField.Path "." frame.state
        let fileSearch = panel.view.fileSearch
        let fileSearchDirectory = panel.view.fileSearchDirectory
        let fileSearchResult = panel.searchSource
        let showIgnored = panel.view.showIgnored
        let workspaceOptions = panel.view.workspaceOptions
        let button = renderButton frame
        let pageEntry = renderPageEntry frame
        let workspace = renderWorkspace frame
        let reading = panel.name = PanelKind.Reader
        let readerActions = panel.name = PanelKind.ReaderActions

        let payload =
            if readerActions then
                ClientState.readerPanel state |> Option.bind _.data
            else
                panel.data

        let workspaceReply = payload |> Option.bind ClientPanelData.workspace

        let searchPage =
            workspaceReply
            |> Option.bind (function
                | WorkspaceReply.Search page -> Some page
                | _ -> None)

        let refresh = renderRefresh frame

        let changeDirectory = renderDirectoryChange frame
        let openDirectory = renderOpenDirectory frame

        if panel.name = PanelKind.Files then
            rows.Add(
                if not reading && not readerActions then
                    renderPageEntryAccept frame "Path or name" PanelField.Path path (fun () ->
                        dispatch (ClientAction.SearchReferences actions.target))
                else
                    pageEntry "Path or name" PanelField.Path path
            )

        if not reading && not readerActions then

            if panel.name = PanelKind.Files && (searchPage.IsSome) then
                let source =
                    fileSearchResult
                    |> Option.map (fun (query, directory) -> "“" + query + "” in " + directory)
                    |> Option.defaultValue "an earlier search"

                let stale =
                    fileSearchResult
                    |> Option.exists (fun (query, directory) -> query <> fileSearch || directory <> fileSearchDirectory)

                rows.Add(
                    text (
                        (if stale then
                             "Previous search results for "
                         else
                             "Search results for ")
                        + source
                    )
                )

                if stale then
                    let requested = "“" + fileSearch + "” in " + fileSearchDirectory

                    if panel.request.IsSome then
                        rows.Add(text ("Searching " + requested + ellipsis))
                    elif panel.notice.IsSome then
                        rows.Add(text ("Search for " + requested + " failed; previous results remain visible."))

            rows.Add(
                buttons
                    [ if panel.name = PanelKind.Changes then
                          button "Files" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Files))
                          button "Refresh" refresh
                      else
                          if searchPage.IsSome then
                              button "Files" (fun () ->
                                  openDirectory (if directoryRoot = "" then "." else directoryRoot))

                          button "Changes" (fun () ->
                              changePage (PanelAction.SetWorkspaceOptions false)
                              dispatch (ClientAction.OpenPanel PanelKind.Changes))

                          button (if workspaceOptions then "Hide options" else "Options") (fun () ->
                              changePage (PanelAction.SetWorkspaceOptions(not (pageModel ()).workspaceOptions))) ]
            )

            if workspaceOptions && panel.name <> PanelKind.Changes then
                rows.Add(
                    buttons
                        [ button "Refresh" refresh
                          button (if showIgnored then "Hide ignored" else "Show ignored") (fun () ->
                              changePage (PanelAction.SetShowIgnored(not (pageModel ()).showIgnored))
                              changeDirectory DirectoryAction.Clear
                              openDirectory (if directoryRoot = "" then "." else directoryRoot))

                          button "Browse path" (fun () ->
                              changeDirectory (DirectoryAction.SetRoot "")

                              openDirectory path)
                          if panel.name = PanelKind.Files then
                              button "Create directory" (fun () -> workspace (WorkspaceAction.Mkdir(path)))

                              button "Use directory" (fun () ->
                                  dispatch (ClientAction.SetBinding(Some path, None, None))) ]
                )

    let renderWorkspacePosition (frame: PanelRenderFrame) file =
        let actions = frame.actions

        let fieldText =
            (fun field fallback ->
                ClientEditors.panelText frame.actions.target field fallback (frame.actions.current ()))

        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame

        let lineValue = ClientEditors.panelText actions.target PanelField.Line "" state
        let button = renderButton frame
        let entry = renderEntry frame
        let workspace = renderWorkspace frame

        let offsetField = PanelField.ByteOffset file
        let offsetDraft () = fieldText offsetField ""
        rows.Add(entry "Go to byte" offsetField (offsetDraft ()))

        rows.Add(
            button "Go" (fun () ->
                match Int32.TryParse(offsetDraft ()) with
                | true, position when position >= 0 ->
                    workspace (WorkspaceAction.Preview(file, PreviewPosition.Offset((int64 position)), 8192))
                | _ ->
                    dispatch (
                        ClientAction.ValidationFailed(
                            (ClientOperation.Workspace WorkspaceOperation.Preview),
                            "Enter a nonnegative byte offset."
                        )
                    ))
        )

        rows.Add(entry "Go to line" PanelField.Line lineValue)

        rows.Add(
            button "Go to line" (fun () ->
                match Int32.TryParse(fieldText PanelField.Line "") with
                | true, position when position > 0 ->
                    workspace (WorkspaceAction.Preview(file, PreviewPosition.Line position, 8192))
                | _ ->
                    dispatch (
                        ClientAction.ValidationFailed(
                            (ClientOperation.Workspace WorkspaceOperation.Preview),
                            "Enter a positive line number."
                        )
                    ))
        )

    let renderWorkspacePreview (frame: PanelRenderFrame) =
        let savedReader =
            (fun key -> (frame.actions.current ()).interaction.readers.TryFind key)

        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let workspace = renderWorkspace frame
        let loadDiff = renderLoadDiff frame
        let reading = panel.name = PanelKind.Reader
        let readerActions = panel.name = PanelKind.ReaderActions

        let payload =
            if readerActions then
                ClientState.readerPanel state |> Option.bind _.data
            else
                panel.data

        let workspaceText = payload |> Option.bind ClientPanelData.workspaceText

        let display = renderDisplay frame

        match workspaceText with
        | None -> ()
        | Some page ->
            let isDiff = page.comparison.IsSome
            let file = page.path
            let sourceText = defaultArg page.text ""
            let offset = page.rangeStart
            let ending = page.rangeEnd
            let total = page.totalBytes
            let comparison = defaultArg (page.comparison |> Option.map _.key) ""
            let line = defaultArg page.lineStart 0L

            if not reading then
                rows.Add(
                    text (
                        if isDiff then
                            sprintf
                                "%s · %s · bytes %d / %d%s"
                                file
                                comparison
                                ending
                                total
                                (if ending < total then
                                     " · more available"
                                 else
                                     " · complete")
                        else
                            sprintf
                                "%s · %s · bytes %d–%d / %d%s"
                                file
                                (defaultArg page.mediaType "")
                                offset
                                ending
                                total
                                (if line > 0L then sprintf " · line %d" line else "")
                    )
                )

            let source = ItemCaptureSource.fromWorkspace page

            if not reading then
                rows.Add(
                    buttons
                        [ button "Add to message" (fun () ->
                              let selection =
                                  match savedReader (ReaderKey.Panel(state.selected, PanelKind.Reader, None)) with
                                  | Some reader -> reader.Selection |> Option.filter (fun (a, b) -> a <> b)
                                  | _ -> None

                              let fields =
                                  match selection with
                                  | Some(a, b) ->
                                      let start = min a.Offset b.Offset
                                      let finish = max a.Offset b.Offset
                                      let captured = sourceText.Substring(start, finish - start)

                                      let byteStart =
                                          Encoding.UTF8.GetByteCount(sourceText.Substring(0, start)) |> int64

                                      let byteEnd = byteStart + int64 (Encoding.UTF8.GetByteCount captured)

                                      let provenance =
                                          ItemCaptureSource.fromWorkspace
                                              { page with
                                                  rangeStart = offset + byteStart
                                                  rangeEnd = offset + byteEnd }

                                      WorkspaceAction.CaptureText(captured, provenance)
                                  | None when isDiff -> WorkspaceAction.CaptureText(sourceText, source)
                                  | None ->
                                      WorkspaceAction.CaptureFile(
                                          file,
                                          offset,
                                          Some(int (max 1L (ending - offset))),
                                          Some page.version
                                      )

                              if sourceText <> "" then
                                  workspace fields
                              else
                                  dispatch (
                                      ClientAction.ValidationFailed(
                                          (ClientOperation.Workspace WorkspaceOperation.Capture),
                                          "This preview has no text to attach."
                                      )
                                  ))
                          button "Previous" (fun () ->
                              if not isDiff then
                                  workspace (
                                      WorkspaceAction.Preview(
                                          file,
                                          PreviewPosition.Offset((max 0L (offset - 8192L))),
                                          8192
                                      )
                                  ))
                          button "Next" (fun () ->
                              if not isDiff then
                                  workspace (WorkspaceAction.Preview(file, PreviewPosition.Offset(ending), 8192))) ]
                )

                if isDiff && ending < total then
                    rows.Add(button "More diff" (fun () -> loadDiff file ending))

                if not isDiff then
                    renderWorkspacePosition frame file

            if not readerActions then
                if sourceText <> "" then
                    rows.Add(display ReaderSlot.Source file sourceText)
                else
                    rows.Add(
                        text
                            "Binary or empty preview; text is unavailable. Open the file in an external editor for full content."
                    )

    let rec renderDirectoryTree (frame: PanelRenderFrame) depth directoryPath =
        let current = frame.actions.current
        let preferences = (fun () -> (frame.actions.current ()).interaction.preferences)

        let panel = frame.panel
        let changePage = renderChangePage frame
        let directories = panel.tree.pages

        let expandedDirectories = panel.tree.expanded
        let workspace = renderWorkspace frame

        let changeDirectory = renderDirectoryChange frame
        let directory = renderDirectory frame
        let openDirectory = renderOpenDirectory frame


        if depth > 12 then
            []
        else
            match directories.TryFind directoryPath with
            | None -> []
            | Some page ->
                let items = page.items
                let cursor = defaultArg page.cursor ""

                let listed =
                    items
                    |> List.collect (fun item ->
                        let file = item.path
                        let isDirectory = item.directory
                        let git = item.git

                        let marks =
                            [ if (git |> Option.exists _.staged) then
                                  "S"
                              if (git |> Option.exists _.unstaged) then
                                  "M"
                              if (git |> Option.exists _.untracked) then
                                  "?"
                              if (git |> Option.exists _.conflicted) then
                                  "!" ]
                            |> String.concat ""

                        let prefix =
                            String.replicate depth "  "
                            + (if isDirectory then
                                   (if (preferences ()).simpleSymbols then
                                        if expandedDirectories.Contains file then "[-] " else "[+] "
                                    elif expandedDirectories.Contains file then
                                        "▾ "
                                    else
                                        "▸ ")
                               else
                                   "  ")

                        let label = prefix + item.name + (if marks = "" then "" else " [" + marks + "]")

                        let action () =
                            changePage (PanelAction.SetFieldText(PanelField.Path, file))

                            if isDirectory then
                                if
                                    (current ()).panel
                                    |> Option.exists (fun panel -> panel.tree.expanded.Contains file)
                                then
                                    changeDirectory (DirectoryAction.Collapse file)
                                else
                                    openDirectory file

                            else
                                workspace (WorkspaceAction.Preview(file, PreviewPosition.Offset 0L, 8192))

                        (file, label, action)
                        :: (if isDirectory && expandedDirectories.Contains file then
                                renderDirectoryTree frame (depth + 1) file
                            else
                                []))

                listed
                @ (if cursor = "" then
                       []
                   else
                       [ "more:" + directoryPath,
                         String.replicate depth "  " + "More in " + directoryPath,
                         fun () -> directory directoryPath (Some cursor) ])

    let renderWorkspaceListing (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let pageModel = renderPageModel frame
        let changePage = renderChangePage frame
        let fileBrowser = TerminalLayout.isFileBrowser panel.name

        let gitStatusEntries =
            panel.gitStatus |> Option.map _.entries |> Option.defaultValue []

        let directoryRoot = panel.tree.root

        let gitStatusCursor =
            panel.gitStatus |> Option.bind _.cursor |> Option.defaultValue ""

        let fileSearch = panel.view.fileSearch
        let fileSearchDirectory = panel.view.fileSearchDirectory
        let staged = panel.view.staged

        let button = renderButton frame
        let list = renderList frame
        let workspace = renderWorkspace frame
        let loadDiff = renderLoadDiff frame
        let reading = panel.name = PanelKind.Reader
        let readerActions = panel.name = PanelKind.ReaderActions

        let payload =
            if readerActions then
                ClientState.readerPanel state |> Option.bind _.data
            else
                panel.data

        let workspaceReply = payload |> Option.bind ClientPanelData.workspace

        let searchPage =
            workspaceReply
            |> Option.bind (function
                | WorkspaceReply.Search page -> Some page
                | _ -> None)


        let tree = renderDirectoryTree frame

        if not reading && not readerActions then
            let values =
                if panel.name = PanelKind.Changes then
                    gitStatusEntries
                    |> List.sortBy _.path
                    |> List.map (fun item ->
                        let file = item.path

                        file,
                        item.index + item.worktree + " " + file,
                        fun () ->
                            changePage (PanelAction.SetFieldText(PanelField.Path, file))
                            loadDiff file 0L)
                elif searchPage.IsSome then
                    (searchPage |> Option.map _.hits |> Option.defaultValue [])
                    |> List.map (fun item ->
                        let file = item.path

                        (String.concat
                            "\u0000"
                            [ file
                              item.kind.key
                              string (defaultArg item.line 0L)
                              string (defaultArg item.column 0L) ]),
                        file + " " + defaultArg item.preview "",
                        fun () ->
                            changePage (PanelAction.SetFieldText(PanelField.Path, file))

                            workspace (WorkspaceAction.Preview(file, PreviewPosition.Offset 0L, 8192)))
                elif directoryRoot = "" then
                    []
                else
                    tree 0 directoryRoot

            if panel.name = PanelKind.Changes then
                rows.Add(
                    button
                        (if staged then
                             "Diff: HEAD → index"
                         else
                             "Diff: index → working tree")
                        (fun () -> changePage (PanelAction.SetStaged(not (pageModel ()).staged)))
                )

            if fileBrowser then
                rows.Add(list values)

            elif not values.IsEmpty then
                rows.Add(list values)

            if panel.name = PanelKind.Changes then
                if gitStatusCursor <> "" then
                    rows.Add(
                        button "More changes" (fun () ->

                            workspace (WorkspaceAction.GitStatus(".", Some gitStatusCursor, 50)))
                    )

            let continuation =
                searchPage |> Option.bind _.continuation |> Option.defaultValue ""

            if continuation <> "" then
                rows.Add(
                    button "More matches" (fun () ->
                        workspace (
                            WorkspaceAction.Search(
                                fileSearchDirectory,
                                fileSearch,
                                WorkspaceSearchMode.Paths,
                                Some continuation,
                                50
                            )
                        ))
                )

    let view (frame: PanelRenderFrame) =
        renderWorkspaceToolbar frame
        renderWorkspacePreview frame
        renderWorkspaceListing frame
