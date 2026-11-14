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

module internal ItemPanel =
    let renderToolDiagnostics (frame: PanelRenderFrame) (toolDetails: (ClientItem * ClientItem list * bool) option) =
        let readableToolDetails =
            (fun item call records loaded -> frame.details.Read(item, call, records, loaded))

        let diagnostics = frame.panel.name <> PanelKind.Item
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let display = renderDisplay frame

        toolDetails
        |> Option.filter (fun _ -> diagnostics)
        |> Option.iter (fun (callItem, sourceRecords, recordsLoaded) ->
            let call = callItem.call |> Option.bind state.calls.TryFind

            let projection, formatted =
                readableToolDetails callItem call sourceRecords recordsLoaded

            let records =
                projection.records |> List.filter (fun record -> record.id <> callItem.id)

            rows.Add(display ReaderSlot.Diagnostics "Diagnostics" formatted)

            let argumentSource =
                callItem :: projection.records
                |> List.tryFind (fun item -> item.arguments.IsSome || item.fullText.ContainsKey RecordField.Arguments)

            argumentSource
            |> Option.iter (fun source ->
                rows.Add(
                    buttons
                        [ if source.fullText.TryFind RecordField.Arguments |> Option.isNone then
                              button "Load exact arguments" (fun () ->
                                  dispatch (ClientAction.LoadRecordText(source.id, RecordField.Arguments)))
                          button "Copy exact arguments" (fun () ->
                              dispatch (ClientAction.CopyItem(source.id, CopyContent.Record RecordField.Arguments))) ]
                ))

            for record in records do
                let outputField = RecordField.Text

                if
                    record.availability = Some ContentAvailability.Chunked
                    && record.fullText.TryFind outputField |> Option.isNone
                then
                    rows.Add(
                        button ("Load exact output · " + record.id) (fun () ->
                            dispatch (ClientAction.LoadRecordText(record.id, outputField)))
                    )

                if record.availability <> Some ContentAvailability.Unavailable then
                    rows.Add(
                        button ("Copy exact output · " + record.id) (fun () ->
                            dispatch (ClientAction.CopyItem(record.id, CopyContent.Record outputField)))
                    )

                for index, part in List.indexed record.parts do
                    let kind = part.kind

                    if kind = ContentPartKind.Text then
                        let field = RecordField.Part index

                        if record.availability <> Some ContentAvailability.Unavailable then
                            rows.Add(
                                buttons
                                    [ if record.fullText.TryFind field |> Option.isNone then
                                          button (sprintf "Load exact part %d · %s" (index + 1) record.id) (fun () ->
                                              dispatch (ClientAction.LoadRecordText(record.id, field)))
                                      button (sprintf "Copy exact part %d · %s" (index + 1) record.id) (fun () ->
                                          dispatch (ClientAction.CopyItem(record.id, CopyContent.Record field))) ]
                            )
                    elif (part.digest |> Option.defaultValue "") <> "" then
                        let complete = record.contentSlices.TryFind index |> Option.exists _.complete

                        if not complete then
                            rows.Add(
                                button (sprintf "Load content part %d · %s" (index + 1) record.id) (fun () ->
                                    dispatch (ClientAction.LoadContentPart(record.id, index)))
                            ))

    let renderRecordMetadata
        (frame: PanelRenderFrame)
        (retained: ClientItem option)
        (toolDetails: (ClientItem * ClientItem list * bool) option)
        =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let rows = frame.rows
        let display = renderDisplay frame

        if diagnostics && toolDetails.IsNone then
            retained
            |> Option.iter (fun item ->
                let diagnostic =
                    [ "Record: "
                      + (item.record |> Option.map _.value |> Option.defaultValue "unavailable")
                      "Kind: " + item.kind.key
                      "State: "
                      + (if item.state = ItemState.None then
                             "unknown"
                         else
                             item.state.key)
                      "Availability: "
                      + (item.availability |> Option.map _.key |> Option.defaultValue "unspecified")
                      match item.metadata with
                      | Some metadata ->
                          "Metadata:\n"
                          + JsonSerializer.Serialize(
                              metadata,
                              JsonSerializerOptions(WriteIndented = true, NewLine = "\n")
                          )
                      | None -> ()
                      for index, part in List.indexed item.parts do
                          "Part "
                          + string (index + 1)
                          + ":\n"
                          + JsonSerializer.Serialize(part, JsonSerializerOptions(WriteIndented = true, NewLine = "\n")) ]
                    |> String.concat "\n\n"

                rows.Add(display ReaderSlot.Diagnostics "Diagnostics" diagnostic))

    let renderRetainedSource
        (frame: PanelRenderFrame)
        (retained: ClientItem option)
        (sourceItem: ClientItem option)
        sourceText
        (toolDetails: (ClientItem * ClientItem list * bool) option)
        =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let display = renderDisplay frame

        if diagnostics && toolDetails.IsNone then
            let sourceTitle =
                match retained with
                | Some item when
                    item.kind = ItemKind.User
                    || item.kind = ItemKind.Assistant
                    || item.kind = ItemKind.Reply
                    ->
                    "Retained Markdown"
                | Some item when ClientItem.isShell item -> "Literal output"
                | Some item when item.kind = ItemKind.Tool -> "Tool output"
                | _ -> "Retained source"

            rows.Add(
                buttons
                    [ match sourceItem with
                      | Some item when ClientItem.isShell item ->
                          button "Copy output" (fun () ->
                              dispatch (ClientAction.CopyItem(item.id, CopyContent.ShellOutput)))
                      | Some item when
                          item.kind = ItemKind.User
                          || item.kind = ItemKind.Assistant
                          || item.kind = ItemKind.Reply
                          ->
                          button "Copy retained Markdown" (fun () ->
                              dispatch (ClientAction.CopyItem(item.id, CopyContent.Record RecordField.Text)))
                      | Some item ->
                          button "Copy source" (fun () ->
                              dispatch (ClientAction.CopyItem(item.id, CopyContent.Record RecordField.Text)))
                      | None -> () ]
            )

            let readable =
                match sourceItem with
                | Some item when not item.parts.IsEmpty -> ToolPresentation.readableParts (fun _ value -> value) item
                | _ -> sourceText

            if readable <> "" then
                rows.Add(display ReaderSlot.Body sourceTitle readable)
            elif
                (retained
                 |> Option.exists (fun item -> item.availability = Some ContentAvailability.Unavailable))
            then
                rows.Add(text "Retained content is unavailable.")

            sourceItem
            |> Option.iter (fun item ->
                for index, part in List.indexed item.parts do
                    let field = RecordField.Part index
                    let kind = part.kind

                    let name =
                        if kind = ContentPartKind.Text then
                            "Text attachment"
                        else
                            "Attachment"

                    if kind = ContentPartKind.Text && (part.digest |> Option.defaultValue "") <> "" then
                        rows.Add(
                            button ("View full content · " + name) (fun () ->
                                dispatch (ClientAction.LoadRecordText(item.id, field)))
                        )
                    elif kind <> ContentPartKind.Text && (part.digest |> Option.defaultValue "") <> "" then
                        let slice = item.contentSlices.TryFind index

                        if not (slice |> Option.exists _.complete) then
                            rows.Add(
                                button
                                    ((if slice.IsSome then
                                          "More content · "
                                      else
                                          "View attachment · ")
                                     + name)
                                    (fun () -> dispatch (ClientAction.LoadContentPart(item.id, index)))
                            ))

    let renderItemActions
        (frame: PanelRenderFrame)
        (retained: ClientItem option)
        (sourceItem: ClientItem option)
        selectedText
        chunked
        wholeItem
        toolItem
        =
        let current = frame.actions.current

        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatchMany = renderDispatchMany frame
        let dispatch = renderDispatch frame
        let panelState = ClientState.panelState state

        let contextText = panelState.item.text
        let contextId = panelState.item.itemId
        let contextSelected = panelState.item.fromSelection
        let previewSource = ItemCaptureSource.contextWorkspace state

        let contextCode = panelState.item.codeBlock

        let list = renderList frame
        let workspace = renderWorkspace frame
        let control = renderControl frame
        let reading = panel.name = PanelKind.Reader

        let closeAction =
            if reading then
                ClientAction.CloseReader
            elif panel.name = PanelKind.Settings then
                ClientAction.CloseSettings
            else
                ClientAction.ClosePanel


        let openDiagnostics () =
            let latest = current ()

            dispatchMany
                [ ClientAction.OpenPanel PanelKind.Diagnostics
                  match retained |> Option.bind _.call with
                  | Some callId when not ((ClientState.conversation latest).toolDetails.ContainsKey callId) ->
                      ClientState.queryHistory
                          { ConversationQuery.empty with
                              record = Some(RecordId.create callId) }
                          latest
                  | _ -> () ]

        let source =
            ItemCaptureSource.fromContext contextId previewSource contextSelected retained

        if panel.name = PanelKind.Item then
            let copy action () = dispatchMany [ closeAction; action ]

            let copyAction =
                if contextSelected then
                    ClientAction.Copy contextText
                else
                    match sourceItem with
                    | Some item when ClientItem.isShell item -> ClientAction.CopyItem(item.id, CopyContent.ShellOutput)
                    | Some item when not toolItem -> ClientAction.CopyItem(item.id, CopyContent.Record RecordField.Text)
                    | _ -> ClientAction.Copy contextText

            let actionsList =
                [ "copy",
                  (if contextSelected then "Copy selection"
                   elif toolItem then "Copy displayed output"
                   else "Copy message"),
                  copy copyAction
                  match retained with
                  | Some item when
                      item.kind = ItemKind.User
                      && item.state = ItemState.Pending
                      && item.record.IsSome
                      ->
                      "withdraw",
                      "Withdraw pending message",
                      (fun () ->
                          let identity = item.record.Value
                          control (fun session -> ControlRequest.WithdrawInput(session, identity.value)))
                  | _ -> ()
                  match retained with
                  | Some item when
                      item.kind = ItemKind.User
                      && item.record.IsSome
                      && (ClientState.rewindCandidates state
                          |> List.exists (fun candidate -> candidate.id = item.id))
                      ->
                      "rewind",
                      "Rewind before this turn",
                      (fun () -> dispatch (ClientAction.RewindPrompt item.record.Value.value))

                      "fork",
                      "Fork before this turn",
                      (fun () ->
                          let selector = "fork-" + Guid.NewGuid().ToString("N")

                          control (fun session -> ControlRequest.Fork(session, selector, Some item.record.Value.value)))
                  | _ -> ()
                  if not contextSelected then
                      match contextCode with
                      | Some code -> "copy-code", "Copy code", copy (ClientAction.Copy code)
                      | None -> ()
                  "add-selection",
                  "Add to message",
                  (fun () ->
                      if chunked && wholeItem then
                          dispatch (
                              ClientAction.ValidationFailed(
                                  (ClientOperation.Workspace WorkspaceOperation.Capture),
                                  "Open Details to load the full text before attaching it."
                              )
                          )
                      elif selectedText <> "" then
                          workspace (WorkspaceAction.CaptureText(selectedText, source))
                      else
                          dispatch (
                              ClientAction.ValidationFailed(
                                  (ClientOperation.Workspace WorkspaceOperation.Capture),
                                  "Select text before adding a reference."
                              )
                          ))
                  if not contextSelected then
                      if
                          retained
                          |> Option.exists (fun item ->
                              List.contains item.kind [ ItemKind.Tool; ItemKind.Reasoning; ItemKind.Shell ])
                      then
                          "toggle-details",
                          "Expand or collapse",
                          (fun () -> dispatchMany [ closeAction; ClientAction.ToggleDetails contextId ])

                      "details", "Details", openDiagnostics ]

            rows.Add((list actionsList).FixedHeight(actionsList.Length))

    let renderItemParts (frame: PanelRenderFrame) (retained: ClientItem option) toolItem =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let panelState = ClientState.panelState state

        let contextId = panelState.item.itemId
        let selectedPartIndex = panelState.item.selectedPartIndex
        let button = renderButton frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        retained
        |> Option.filter (fun _ -> diagnostics)
        |> Option.iter (fun item ->
            if not toolItem then
                item.arguments
                |> Option.iter (fun value ->
                    rows.Add(text (sprintf "Arguments · %d characters" value.Length))

                    rows.Add(
                        buttons
                            [ button "Load exact arguments" (fun () ->
                                  dispatch (ClientAction.LoadRecordText(contextId, RecordField.Arguments)))
                              button "Copy exact arguments" (fun () ->
                                  dispatch (
                                      ClientAction.CopyItem(contextId, CopyContent.Record RecordField.Arguments)
                                  )) ]
                    ))

            if not item.parts.IsEmpty then
                rows.Add(
                    text (
                        sprintf
                            "Content parts · %d shown / %d total"
                            item.parts.Length
                            (item.partCount |> Option.defaultValue (int64 item.parts.Length))
                    )
                )

                rows.Add(
                    (listNamed
                        PanelListSlot.Parts
                        (item.parts
                         |> List.mapi (fun index part ->
                             let kind = part.kind
                             let media = part.media_type |> Option.defaultValue ""
                             let size = part.byte_length |> Option.defaultValue 0L

                             let label =
                                 if kind = ContentPartKind.Text then
                                     sprintf "%d · text" (index + 1)
                                 else
                                     sprintf "%d · %s · %s · %d bytes" (index + 1) kind.key media size

                             string index, label, fun () -> change (PanelAction.SetPart(Some index)))))
                        .FixedHeight(min 6 (max 2 item.parts.Length))
                )

            match selectedPartIndex with
            | Some index when index >= 0 && index < item.parts.Length ->
                let part = item.parts[index]
                let kind = part.kind
                let digest = part.digest |> Option.defaultValue ""

                if kind = ContentPartKind.Text then
                    let field = RecordField.Part index

                    rows.Add(
                        buttons
                            [ button "Load exact part text" (fun () ->
                                  dispatch (ClientAction.LoadRecordText(contextId, field)))
                              button "Copy exact part text" (fun () ->
                                  dispatch (ClientAction.CopyItem(contextId, CopyContent.Record field))) ]
                    )

                    let content =
                        item.fullText.TryFind field
                        |> Option.defaultValue ((part.text |> Option.defaultValue ""))

                    rows.Add(display (ReaderSlot.Part index) (sprintf "Part %d" (index + 1)) content)
                elif digest <> "" then
                    rows.Add(text ("Retained digest · " + digest))
                    let slice = item.contentSlices.TryFind index

                    if slice |> Option.exists _.complete |> not then
                        rows.Add(
                            button (if slice.IsSome then "More content" else "Load content") (fun () ->
                                dispatch (ClientAction.LoadContentPart(contextId, index)))
                        )

                    match slice with
                    | Some value ->
                        let start = value.range_start
                        let finish = value.range_end
                        let total = value.byte_length

                        rows.Add(
                            text (
                                sprintf
                                    "Exact retained bytes %d–%d / %d%s"
                                    start
                                    finish
                                    total
                                    (if value.complete then
                                         " · complete"
                                     else
                                         " · more available")
                            )
                        )

                        let chunk = value.text

                        if chunk.IsSome then
                            rows.Add(
                                display
                                    (ReaderSlot.Part index)
                                    (sprintf "Retained bytes %d–%d" start finish)
                                    chunk.Value
                            )
                        else
                            rows.Add(
                                display
                                    (ReaderSlot.Part index)
                                    (sprintf "Base64 bytes %d–%d" start finish)
                                    value.base64
                            )
                    | None ->
                        let preview = part.preview |> Option.defaultValue ""

                        if preview <> "" then
                            rows.Add(display (ReaderSlot.Part index) "Reference preview" preview)
                else
                    rows.Add(text "This part has no retained content digest.")
            | _ -> ())

    let itemLinks (selectedText: string) =
        Regex.Matches(selectedText, @"https?://[^\s<>()]+", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds 50.)
        |> Seq.cast<Match>
        |> Seq.map (fun matched -> matched.Value.TrimEnd('.', ',', ';', ':', '!', '?', '"', '\''))
        |> Seq.filter (fun value ->
            match Uri.TryCreate(value, UriKind.Absolute) with
            | true, uri ->
                uri
                |> Option.ofObj
                |> Option.exists (fun found -> found.Scheme = Uri.UriSchemeHttp || found.Scheme = Uri.UriSchemeHttps)
            | _ -> false)
        |> Seq.distinct
        |> Seq.truncate 16
        |> Seq.toList

    let renderItemLinks (frame: PanelRenderFrame) (links: string list) (selectedText: string) =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let rows = frame.rows
        let actions = renderActions frame
        let listNamed = renderListNamed frame

        if diagnostics && not links.IsEmpty then
            rows.Add(
                (listNamed
                    PanelListSlot.Links
                    (links
                     |> List.map (fun url -> url, "Open " + url, fun () -> actions.openLink url)))
                    .FixedHeight(min 3 links.Length)
            )

        let fileLinks =
            Regex.Matches(selectedText, @"\[[^\]]+\]\(([^)]+)\)", RegexOptions.None, TimeSpan.FromMilliseconds 50.)
            |> Seq.cast<Match>
            |> Seq.map (fun matched -> matched.Groups[1].Value.Trim('<', '>'))
            |> Seq.filter (fun target ->
                not (target.Contains("://", StringComparison.Ordinal))
                && not (target.StartsWith('#'))
                && not (target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))
            |> Seq.distinct
            |> Seq.truncate 16
            |> Seq.toList

        if diagnostics && not fileLinks.IsEmpty then
            rows.Add(
                listNamed
                    PanelListSlot.Files
                    (fileLinks
                     |> List.map (fun target ->
                         target, "View current file · " + target, fun () -> actions.openLink target))
            )

    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let view = ClientState.conversation state
        let panelState = ClientState.panelState state

        let contextText = panelState.item.text
        let contextId = panelState.item.itemId
        let contextSelected = panelState.item.fromSelection


        let button = renderButton frame


        let diagnostics = panel.name <> PanelKind.Item

        if diagnostics then
            rows.Add(text contextId)

        let retained = ClientConversations.tryItem contextId view
        let wholeItem = retained.IsSome && not contextSelected
        let toolItem = retained |> Option.exists (fun item -> item.kind = ItemKind.Tool)

        retained
        |> Option.filter (fun _ -> diagnostics)
        |> Option.bind _.call
        |> Option.iter (fun callId ->
            rows.Add(button "Inspect Call" (fun () -> dispatch (ClientAction.OpenCall callId))))

        let sourceItem =
            retained
            |> Option.map (fun item ->
                if item.kind = ItemKind.Tool then
                    item.call
                    |> Option.bind view.toolDetails.TryFind
                    |> Option.defaultValue []
                    |> List.filter (fun record -> record.kind = ItemKind.Observation)
                    |> List.sortByDescending (fun record -> record.recordPosition |> Option.defaultValue 0L)
                    |> List.tryHead
                    |> Option.defaultValue item
                else
                    item)

        let sourceText =
            sourceItem
            |> Option.map (ClientItem.displayText "Output preview unavailable. Load the retained text to inspect it.")
            |> Option.defaultValue contextText

        let toolDetails =
            retained
            |> Option.filter (fun item -> item.kind = ItemKind.Tool)
            |> Option.map (fun item ->
                let records =
                    item.call |> Option.bind view.toolDetails.TryFind |> Option.defaultValue []

                let recordsLoaded = item.call |> Option.exists view.toolDetails.ContainsKey

                item, records, recordsLoaded)

        if diagnostics && toolDetails.IsNone then
            frame.details.Clear()

        renderToolDiagnostics frame toolDetails

        renderRecordMetadata frame retained toolDetails

        let selectedText =
            if wholeItem && not toolItem then
                sourceText
            else
                contextText

        let chunked =
            sourceItem
            |> Option.exists (fun item ->
                (item.availability = Some ContentAvailability.Chunked
                 || item.availability = Some ContentAvailability.Provisional)
                && not (item.fullText.ContainsKey RecordField.Text))

        if diagnostics && chunked then
            rows.Add(text "Preview shown. Copy loads the complete retained text.")

            sourceItem
            |> Option.iter (fun item ->
                rows.Add(
                    button "View full content" (fun () ->
                        dispatch (ClientAction.LoadRecordText(item.id, RecordField.Text)))
                ))

        renderRetainedSource
            frame
            retained
            sourceItem
            sourceText
            (toolDetails: (ClientItem * ClientItem list * bool) option)

        let links = itemLinks selectedText

        renderItemActions frame retained sourceItem selectedText chunked wholeItem toolItem

        renderItemParts frame retained toolItem

        renderItemLinks frame links selectedText
