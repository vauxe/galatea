namespace Galatea.Tui

open System
open System.IO
open Galatea.Protocol
open Galatea.App.ResultWorkflow

/// Validate workspace responses before they can change client state.
module internal ClientWorkspaceReads =
    let private resolve workdir path =
        try
            Ok(Path.GetFullPath((if path = "" then "." else path), workdir))
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? PathTooLongException -> Error "Workspace response has an invalid file identity."

    let private samePath left right =
        String.Equals(
            left,
            right,
            if OperatingSystem.IsWindows() then
                StringComparison.OrdinalIgnoreCase
            else
                StringComparison.Ordinal
        )

    let private validate
        (pending: PendingRequest)
        action
        (page: WorkspaceText)
        (view: Conversation)
        (state: ClientSnapshot)
        =
        result {
            let! expectedPath = resolve view.workdir (WorkspaceAction.path action)

            do! check (samePath page.path expectedPath) "Workspace response refers to a different file."

            let byteLimit maximum =
                check
                    (page.rangeEnd - page.rangeStart <= int64 maximum)
                    "Workspace response exceeds the requested byte limit."

            let offsetRange offset maximum alignment =
                check
                    (page.rangeStart >= offset
                     && page.rangeStart - offset <= alignment
                     && page.rangeEnd - offset <= int64 maximum)
                    "Workspace response does not match the requested range."

            match action with
            | WorkspaceAction.Preview(_, position, maximum) ->
                do! byteLimit maximum

                match position with
                | PreviewPosition.Offset offset ->
                    do! check page.lineStart.IsNone "Preview response does not match the requested line."
                    do! offsetRange offset maximum 3L
                | PreviewPosition.Line line ->
                    do! check (page.lineStart = Some(int64 line)) "Preview response does not match the requested line."

                return page
            | WorkspaceAction.GitDiff(_, staged, offset, maximum, expectedVersion) ->
                do! byteLimit maximum
                do! offsetRange offset maximum 0L
                do! check (expectedVersion |> Option.forall ((=) page.version)) "Diff changed; refresh its first page."

                do!
                    check
                        ((page.comparison = Some DiffComparison.HeadToIndex) = staged)
                        "Diff response does not match the requested comparison."

                if offset = 0L then
                    return page
                else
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
                        return
                            { page with
                                rangeStart = previous.rangeStart
                                text = Some(defaultArg previous.text "" + defaultArg page.text "") }
                    | _ -> return! Error "Diff continuation has no matching first page; refresh the diff."
            | _ -> return! Error "Expected a preview or diff request."
        }

    let private validateResponse (pending: PendingRequest) action reply (view: Conversation) (state: ClientSnapshot) =
        result {
            let panel = pending.view |> Option.bind state.panels.TryFind

            let expectedPath path =
                result {
                    let! expected = resolve view.workdir (WorkspaceAction.path action)
                    let! actual = resolve view.workdir path

                    return!
                        check
                            (samePath
                                (Path.TrimEndingDirectorySeparator expected)
                                (Path.TrimEndingDirectorySeparator actual))
                            "Workspace response refers to a different path."
                }

            match action, reply with
            | WorkspaceAction.List(_, cursor, limit, _), WorkspaceReply.List page ->
                do! expectedPath page.path
                do! check (page.items.Length <= limit) "Directory page exceeds the requested limit."

                if cursor.IsSome then
                    do!
                        check
                            (panel
                             |> Option.bind (fun panel -> panel.tree.pages.TryFind page.path)
                             |> Option.exists (fun saved -> saved.cursor = cursor))
                            "Directory continuation has no matching page; refresh the directory."

                    do! check (page.cursor <> cursor) "Directory continuation makes no progress."
            | WorkspaceAction.GitStatus(_, cursor, limit), WorkspaceReply.GitStatus page ->
                do! check (page.entries.Length <= limit) "Git page exceeds the requested limit."
                let count = int64 page.entries.Length

                let! accumulated =
                    if cursor.IsNone then
                        Ok count
                    else
                        result {
                            let! previous =
                                panel
                                |> Option.bind _.gitStatus
                                |> Option.filter (fun page -> page.cursor = cursor)
                                |> ofOption "Git continuation has no matching page; refresh Changes."

                            do!
                                check
                                    (previous.repository = page.repository
                                     && previous.source_version = page.source_version
                                     && previous.total_entries = page.total_entries)
                                    "Git status changed; refresh Changes."

                            let entries = previous.entries |> List.map _.path |> Set.ofList

                            do!
                                check
                                    (page.entries |> List.forall (fun entry -> not (entries.Contains entry.path)))
                                    "Git continuation repeats an earlier entry."

                            do! check (page.cursor <> cursor) "Git continuation makes no progress."
                            return int64 entries.Count + count
                        }

                do!
                    check
                        (accumulated <= page.total_entries
                         && (not page.complete || accumulated = page.total_entries))
                        "Git page disagrees with the accumulated total."
            | WorkspaceAction.Search(_, _, _, _, limit), WorkspaceReply.Search page ->
                do! check (page.hits.Length <= limit) "Search page exceeds the requested limit."
            | WorkspaceAction.Mkdir _, WorkspaceReply.Mkdir(path, _) -> do! expectedPath path
            | WorkspaceAction.CaptureText(text, source), WorkspaceReply.Capture capture ->
                do! check (capture.origin = CaptureOrigin.Text source) "Capture source differs from the selection."

                do!
                    check
                        (capture.byte_length = int64 (System.Text.Encoding.UTF8.GetByteCount text))
                        "Capture size differs from the selected text."
            | WorkspaceAction.CaptureFile(_, offset, maximum, version), WorkspaceReply.Capture capture ->
                match capture.origin with
                | CaptureOrigin.File(path, first, _) ->
                    do! expectedPath path
                    do! check (first = offset) "Capture range differs from the requested offset."
                | _ -> return! Error "File capture requires a verified source."

                do!
                    check
                        (maximum |> Option.forall (fun value -> capture.byte_length <= int64 value))
                        "Capture exceeds the requested limit."

                do!
                    check
                        (version |> Option.forall (fun value -> Some value = capture.sourceVersion))
                        "Captured file changed; refresh its preview."
            | _ -> return! Error "Workspace response has no matching operation."

            return reply
        }

    let prepare event (state: ClientSnapshot) =
        match event with
        | ClientEvent.Received(Notification.Workspace(id, reply)) ->
            match state.pending.TryFind id with
            | Some pending ->
                match pending.request with
                | Request.Workspace(_, request) ->
                    let decoded =
                        result {
                            let! view =
                                state.conversations.TryFind pending.target
                                |> ofOption "Workspace response has no matching source."

                            do!
                                check
                                    (WorkspaceAction.operation request.action = WorkspaceReply.operation reply)
                                    "Workspace response has no matching operation."

                            match reply with
                            | WorkspaceReply.Preview page ->
                                return!
                                    validate pending request.action page view state
                                    |> Result.map WorkspaceReply.Preview
                            | WorkspaceReply.GitDiff(repository, page) ->
                                return!
                                    validate pending request.action page view state
                                    |> Result.map (fun page -> WorkspaceReply.GitDiff(repository, page))
                            | _ -> return! validateResponse pending request.action reply view state
                        }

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
