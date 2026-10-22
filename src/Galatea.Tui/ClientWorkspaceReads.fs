namespace Galatea.Tui

open System
open System.IO
open Galatea.Protocol

/// Validate workspace responses before they can change client state.
module internal ClientWorkspaceReads =
    let private validate pending (page: WorkspaceText) (state: ClientSnapshot) =
        match pending.request with
        | Request.Execute(_, RequestOperation.Workspace operation, request) ->
            let view = state.conversations[pending.target]
            let path = ClientJson.text "path" request
            let expectedPath = Path.GetFullPath((if path = "" then "." else path), view.workdir)
            let offset = ClientJson.number "offset" request
            let diff = operation = WorkspaceOperation.GitDiff

            let maximum =
                ClientJson.field "maximum_bytes" request
                |> Option.map (fun _ -> ClientJson.number "maximum_bytes" request)
                |> Option.defaultValue (if diff then 65_536L else 8192L)

            let expectedVersion = ClientJson.text "expected_version" request

            let line =
                ClientJson.field "line" request
                |> Option.map (fun _ -> ClientJson.number "line" request)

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
            elif diff && expectedVersion <> "" && page.version <> expectedVersion then
                Error "Diff changed; refresh its first page."
            elif
                diff
                && (page.comparison = Some "HEAD to index") <> ClientJson.flag "staged" request
            then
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
                    expectedVersion <> ""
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

    let private validateResponse (pending: PendingRequest) operation request data (state: ClientSnapshot) =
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

        let expectedPath () =
            require
                (String.Equals(
                    resolve (ClientJson.text "path" request),
                    resolve (ClientJson.text "path" data),
                    if OperatingSystem.IsWindows() then
                        StringComparison.OrdinalIgnoreCase
                    else
                        StringComparison.Ordinal
                ))
                "Workspace response refers to a different path."

        let cursor = ClientJson.text "cursor" request

        let pageLimit fallback =
            ClientJson.field "page_size" request
            |> Option.map (fun _ -> ClientJson.number "page_size" request)
            |> Option.defaultValue fallback

        match operation with
        | WorkspaceOperation.List ->
            expectedPath ()
            let items = ClientJson.array "items" data
            require (int64 items.Length <= pageLimit 128L) "Directory page exceeds the requested limit."

            if cursor <> "" then
                let previous = model.directories.TryFind(ClientJson.text "path" data)

                require
                    (previous |> Option.exists (fun (_, saved) -> saved = cursor))
                    "Directory continuation has no matching page; refresh the directory."

                require (ClientJson.text "cursor" data <> cursor) "Directory continuation makes no progress."
        | WorkspaceOperation.GitStatus ->
            let entries = ClientJson.array "entries" data
            require (int64 entries.Length <= pageLimit 128L) "Git page exceeds the requested limit."
            let count = int64 entries.Length
            let total = ClientJson.number "total_entries" data

            let accumulated =
                if cursor = "" then
                    count
                else
                    let previous = model.browserData.TryFind "changes"

                    require
                        (cursor = model.gitStatusCursor && previous.IsSome)
                        "Git continuation has no matching page; refresh Changes."

                    let previous = previous.Value

                    require
                        ([ "repository"; "source_version" ]
                         |> List.forall (fun name -> ClientJson.text name previous = ClientJson.text name data)
                         && ClientJson.number "total_entries" previous = total)
                        "Git status changed; refresh Changes."

                    require
                        (entries
                         |> List.forall (fun entry ->
                             not (model.gitStatusEntries.ContainsKey(ClientJson.text "path" entry))))
                        "Git continuation repeats an earlier entry."

                    require (ClientJson.text "cursor" data <> cursor) "Git continuation makes no progress."
                    int64 model.gitStatusEntries.Count + count

            require
                (accumulated <= total
                 && (not (ClientJson.flag "complete" data) || accumulated = total))
                "Git page disagrees with the accumulated total."
        | WorkspaceOperation.Search ->
            require
                (int64 (ClientJson.array "hits" data).Length <= pageLimit 50L)
                "Search page exceeds the requested limit."
        | WorkspaceOperation.Mkdir -> expectedPath ()
        | WorkspaceOperation.Capture ->
            let length = ClientJson.number "byte_length" data

            match ClientJson.field "text" request with
            | Some selected ->
                require
                    (not (ClientJson.flag "source_verified" data))
                    "Text capture cannot claim a verified file source."

                require
                    (length = int64 (
                        System.Text.Encoding.UTF8.GetByteCount(selected.GetString() |> Option.ofObj |> Option.get)
                    ))
                    "Capture size differs from the selected text."

                require
                    (System.Text.Json.JsonElement.DeepEquals(request.GetProperty "source", data.GetProperty "source"))
                    "Capture source differs from the selection."

                require
                    (ClientJson.text "source_version" data = ClientJson.text "version" (request.GetProperty "source"))
                    "Capture version differs from the selection."
            | None ->
                expectedPath ()
                require (ClientJson.flag "source_verified" data) "File capture requires a verified source."

                require
                    (ClientJson.number "range_start" data = ClientJson.number "offset" request)
                    "Capture range differs from the requested offset."

                let maximum =
                    ClientJson.field "maximum_bytes" request
                    |> Option.map (fun _ -> ClientJson.number "maximum_bytes" request)

                require (maximum |> Option.forall (fun value -> length <= value)) "Capture exceeds the requested limit."
                let version = ClientJson.text "expected_version" request

                require
                    (version = "" || version = ClientJson.text "source_version" data)
                    "Captured file changed; refresh its preview."
        | _ -> ()

        Ok()

    let prepare event (state: ClientSnapshot) =
        match event with
        | ClientEvent.Received(Notification.Query("workspace", id, data)) ->
            match state.pending.TryFind id with
            | Some pending ->
                match pending.request with
                | Request.Execute(_, RequestOperation.Workspace operation, request) ->
                    let decoded =
                        try
                            if operation = WorkspaceOperation.Preview || operation = WorkspaceOperation.GitDiff then
                                WorkspaceText.tryDecode operation data
                                |> Result.bind (fun page -> validate pending page state)
                                |> Result.map Some
                            else
                                WorkspaceResponse.tryValidate operation data
                                |> Result.bind (fun () -> validateResponse pending operation request data state)
                                |> Result.map (fun () -> None)
                        with
                        | :? ArgumentException
                        | :? NotSupportedException
                        | :? PathTooLongException -> Error "Workspace response has an invalid file identity."
                        | :? InvalidOperationException as error -> Error error.Message
                        | :? Collections.Generic.KeyNotFoundException ->
                            Error "Workspace response has no matching source."

                    match decoded with
                    | Ok page -> event, page
                    | Error text ->
                        ClientEvent.Received(
                            Notification.Problem
                                { id = Some id
                                  session = None
                                  text = text }
                        ),
                        None
                | _ -> event, None
            | None -> event, None
        | _ -> event, None
