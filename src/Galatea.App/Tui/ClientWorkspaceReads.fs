namespace Galatea.Tui

open System
open System.IO
open Galatea.Protocol

/// Validate workspace responses before they can change client state.
module internal ClientWorkspaceReads =
    let private validate pending (page: WorkspaceText) (state: ClientSnapshot) =
        match pending.request with
        | Request.Workspace(_, request) ->
            let view = state.conversations[pending.target]
            let path = WorkspaceAction.path request.action
            let expectedPath = Path.GetFullPath((if path = "" then "." else path), view.workdir)

            let diff, offset, maximum, expectedVersion, line, staged =
                match request.action with
                | WorkspaceAction.Preview(_, PreviewPosition.Offset offset, maximum) ->
                    false, offset, int64 maximum, None, None, false
                | WorkspaceAction.Preview(_, PreviewPosition.Line line, maximum) ->
                    false, 0L, int64 maximum, None, Some(int64 line), false
                | WorkspaceAction.GitDiff(_, staged, offset, maximum, version) ->
                    true, offset, int64 maximum, version, None, staged
                | _ -> invalidOp "Expected a preview or diff request."

            let samePath =
                String.Equals(
                    page.path,
                    expectedPath,
                    if OperatingSystem.IsWindows() then
                        StringComparison.OrdinalIgnoreCase
                    else
                        StringComparison.Ordinal
                )

            if not samePath then
                Error "Workspace response refers to a different file."
            elif page.rangeEnd - page.rangeStart > maximum then
                Error "Workspace response exceeds the requested byte limit."
            elif not diff && page.lineStart <> line then
                Error "Preview response does not match the requested line."
            elif
                line.IsNone
                && (page.rangeStart < offset
                    || page.rangeStart - offset > (if diff then 0L else 3L)
                    || page.rangeEnd - offset > maximum)
            then
                Error "Workspace response does not match the requested range."
            elif diff && (expectedVersion |> Option.exists ((<>) page.version)) then
                Error "Diff changed; refresh its first page."
            elif diff && (page.comparison = Some "HEAD to index") <> staged then
                Error "Diff response does not match the requested comparison."
            elif diff && offset > 0L then
                match
                    (ClientPanels.pending pending.target (Request.id pending.request) state
                     |> Option.bind _.data
                     |> Option.orElseWith (fun () ->
                         view.reader
                         |> Option.filter (fun reader -> reader.request = Some(Request.id pending.request))
                         |> Option.bind _.data))
                    |> Option.bind ClientPanelData.workspaceText
                with
                | Some previous when
                    expectedVersion.IsSome
                    && previous.path = page.path
                    && previous.version = page.version
                    && previous.comparison = page.comparison
                    && previous.totalBytes = page.totalBytes
                    && previous.rangeEnd = page.rangeStart
                    ->
                    Ok
                        { page with
                            rangeStart = previous.rangeStart
                            text = Some(defaultArg previous.text "" + defaultArg page.text "") }
                | _ -> Error "Diff continuation has no matching first page; refresh the diff."
            else
                Ok page
        | _ -> Error "Workspace response has no matching request."

    let private validateResponse (pending: PendingRequest) action reply (state: ClientSnapshot) =
        let require condition message =
            if not condition then
                invalidOp message

        let view = state.conversations[pending.target]

        let model =
            state.panelModels.TryFind pending.target
            |> Option.defaultValue TerminalPanelModel.empty

        let resolve path =
            Path.GetFullPath((if path = "" then "." else path), view.workdir)
            |> Path.TrimEndingDirectorySeparator

        let expectedPath path =
            require
                (String.Equals(
                    resolve (WorkspaceAction.path action),
                    resolve path,
                    if OperatingSystem.IsWindows() then
                        StringComparison.OrdinalIgnoreCase
                    else
                        StringComparison.Ordinal
                ))
                "Workspace response refers to a different path."

        match action, reply with
        | WorkspaceAction.List(_, cursor, limit, _), WorkspaceReply.List page ->
            expectedPath page.path
            require (page.items.Length <= limit) "Directory page exceeds the requested limit."

            if cursor.IsSome then
                require
                    (model.directories.TryFind page.path
                     |> Option.exists (fun (_, saved) -> Some saved = cursor))
                    "Directory continuation has no matching page; refresh the directory."

                require (page.cursor <> cursor) "Directory continuation makes no progress."
        | WorkspaceAction.GitStatus(_, cursor, limit), WorkspaceReply.GitStatus page ->
            require (page.entries.Length <= limit) "Git page exceeds the requested limit."
            let count = int64 page.entries.Length

            let accumulated =
                if cursor.IsNone then
                    count
                else
                    let previous =
                        model.browserData.TryFind "changes"
                        |> Option.bind (function
                            | WorkspaceReply.GitStatus page -> Some page
                            | _ -> None)

                    require
                        (cursor = Some model.gitStatusCursor && previous.IsSome)
                        "Git continuation has no matching page; refresh Changes."

                    let previous = previous.Value

                    require
                        (previous.repository = page.repository
                         && previous.source_version = page.source_version
                         && previous.total_entries = page.total_entries)
                        "Git status changed; refresh Changes."

                    require
                        (page.entries
                         |> List.forall (fun entry -> not (model.gitStatusEntries.ContainsKey entry.path)))
                        "Git continuation repeats an earlier entry."

                    require (page.cursor <> cursor) "Git continuation makes no progress."
                    int64 model.gitStatusEntries.Count + count

            require
                (accumulated <= page.total_entries
                 && (not page.complete || accumulated = page.total_entries))
                "Git page disagrees with the accumulated total."
        | WorkspaceAction.Search(_, _, _, _, limit), WorkspaceReply.Search page ->
            require (page.hits.Length <= limit) "Search page exceeds the requested limit."
        | WorkspaceAction.Mkdir _, WorkspaceReply.Mkdir(path, _) -> expectedPath path
        | WorkspaceAction.CaptureText(text, source), WorkspaceReply.Capture capture ->
            require (capture.origin = CaptureOrigin.Text source) "Capture source differs from the selection."

            require
                (capture.byte_length = int64 (System.Text.Encoding.UTF8.GetByteCount text))
                "Capture size differs from the selected text."
        | WorkspaceAction.CaptureFile(_, offset, maximum, version), WorkspaceReply.Capture capture ->
            match capture.origin with
            | CaptureOrigin.File(path, first, _) ->
                expectedPath path
                require (first = offset) "Capture range differs from the requested offset."
            | _ -> invalidOp "File capture requires a verified source."

            require
                (maximum |> Option.forall (fun value -> capture.byte_length <= int64 value))
                "Capture exceeds the requested limit."

            require
                (version |> Option.forall (fun value -> Some value = capture.sourceVersion))
                "Captured file changed; refresh its preview."
        | _ -> invalidOp "Workspace response has no matching operation."

        Ok reply

    let prepare event (state: ClientSnapshot) =
        match event with
        | ClientEvent.Received(Notification.Workspace(id, reply)) ->
            match state.pending.TryFind id with
            | Some pending ->
                match pending.request with
                | Request.Workspace(_, request) ->
                    let decoded =
                        try
                            match reply with
                            | WorkspaceReply.Preview page ->
                                validate pending page state |> Result.map WorkspaceReply.Preview
                            | WorkspaceReply.GitDiff(repository, page) ->
                                validate pending page state
                                |> Result.map (fun page -> WorkspaceReply.GitDiff(repository, page))
                            | _ -> validateResponse pending request.action reply state
                        with
                        | :? ArgumentException
                        | :? NotSupportedException
                        | :? PathTooLongException -> Error "Workspace response has an invalid file identity."
                        | :? InvalidOperationException as error -> Error error.Message
                        | :? Collections.Generic.KeyNotFoundException ->
                            Error "Workspace response has no matching source."

                    match decoded with
                    | Ok reply -> ClientEvent.Received(Notification.Workspace(id, reply))
                    | Error text ->
                        ClientEvent.Received(
                            Notification.Problem
                                { id = Some id
                                  session = None
                                  text = text }
                        )
                | _ -> event
            | None -> event
        | _ -> event
