namespace Galatea.Tui

open System
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal ItemPanel =
    let renderToolDiagnostics (frame: PanelRenderFrame) (toolItem: ClientItem option) =
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let display = renderDisplay frame

        PanelContent.build {

            if frame.panel.name <> PanelKind.Item then
                for item in Option.toList toolItem do
                    yield (display ReaderSlot.Diagnostics "Diagnostics" (ToolPresentation.detailText item))

                    if
                        item.diff
                        |> Option.exists (fun preview ->
                            not preview.complete && not (item.fullText.ContainsKey RecordField.Diff))
                    then
                        yield
                            (button PanelButton.LoadDiff "View full diff" (fun () ->
                                dispatch (ClientAction.LoadRecordText(item.id, RecordField.Diff))))

                    if item.arguments.IsSome || item.fullText.ContainsKey RecordField.Arguments then
                        yield
                            (buttons
                                [ if not (item.fullText.ContainsKey RecordField.Arguments) then
                                      button PanelButton.LoadArguments "Load exact arguments" (fun () ->
                                          dispatch (ClientAction.LoadRecordText(item.id, RecordField.Arguments)))
                                  button PanelButton.CopyArguments "Copy exact arguments" (fun () ->
                                      dispatch (
                                          ClientAction.CopyItem(item.id, CopyContent.Record RecordField.Arguments)
                                      )) ])
        }

    let renderRecordMetadata (frame: PanelRenderFrame) (retained: ClientItem option) (toolDetails: ClientItem option) =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let display = renderDisplay frame

        PanelContent.build {

            if diagnostics && toolDetails.IsNone then
                for item in retained |> Option.toList do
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
                              "Part " + string<int> (index + 1) + ":\n" + HostJson.serialize part ]
                        |> String.concat "\n\n"

                    yield (display ReaderSlot.Diagnostics "Diagnostics" diagnostic)
        }

    let renderRetainedSource
        (frame: PanelRenderFrame)
        (retained: ClientItem option)
        (sourceItem: ClientItem option)
        sourceText
        (toolDetails: ClientItem option)
        =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let display = renderDisplay frame

        PanelContent.build {

            if diagnostics && toolDetails.IsNone then
                let sourceTitle =
                    match retained with
                    | Some item when item.kind = ItemKind.User || item.kind = ItemKind.Assistant -> "Saved Markdown"
                    | Some item when ClientItem.isShell item -> "Literal output"
                    | Some item when item.kind = ItemKind.Tool -> "Tool output"
                    | _ -> "Saved text"

                yield
                    (buttons
                        [ match sourceItem with
                          | Some item when ClientItem.isShell item ->
                              button PanelButton.CopyOutput "Copy output" (fun () ->
                                  dispatch (ClientAction.CopyItem(item.id, CopyContent.ShellOutput)))
                          | Some item when item.kind = ItemKind.User || item.kind = ItemKind.Assistant ->
                              button PanelButton.CopyMarkdown "Copy Markdown" (fun () ->
                                  dispatch (
                                      ClientAction.CopyItem(item.id, CopyContent.Record(ClientItem.textField item))
                                  ))
                          | Some item ->
                              button PanelButton.CopySource "Copy source" (fun () ->
                                  dispatch (
                                      ClientAction.CopyItem(item.id, CopyContent.Record(ClientItem.textField item))
                                  ))
                          | None -> () ])

                let readable =
                    match sourceItem with
                    | Some item when not item.parts.IsEmpty ->
                        ToolPresentation.readableParts (fun _ value -> value) item
                    | _ -> sourceText

                if readable <> "" then
                    yield (display ReaderSlot.Body sourceTitle readable)

                for item in sourceItem |> Option.toList do
                    for index, part in List.indexed item.parts do
                        match part with
                        | HistoryPart.Saved _ when not (item.fullText.ContainsKey(RecordField.Part index)) ->
                            yield
                                (button
                                    (PanelButton.LoadPartText(item.id, index))
                                    "View full text attachment"
                                    (fun () -> dispatch (ClientAction.LoadRecordText(item.id, RecordField.Part index))))
                        | _ -> ()
        }

    let renderItemActions
        (frame: PanelRenderFrame)
        (retained: ClientItem option)
        (sourceItem: ClientItem option)
        selectedText
        chunked
        wholeItem
        toolItem
        =

        let state = frame.state
        let panel = frame.panel
        let dispatchMany = renderDispatchMany frame
        let dispatch = renderDispatch frame
        let inspection = frame.panel.inspection

        let contextText = inspection.text
        let contextId = inspection.itemId
        let contextSelected = inspection.fromSelection

        let contextCode = inspection.codeBlock

        let list = renderList frame
        let closeAction = ClientAction.ClosePanel

        let openDiagnostics () =
            dispatchMany [ ClientAction.OpenPanel PanelKind.Diagnostics ]

        [ if panel.name = PanelKind.Item then
              let copy action () = dispatchMany [ closeAction; action ]

              let copyAction =
                  if contextSelected then
                      ClientAction.Copy contextText
                  else
                      match sourceItem with
                      | Some item when ClientItem.isShell item ->
                          ClientAction.CopyItem(item.id, CopyContent.ShellOutput)
                      | Some item when not toolItem ->
                          ClientAction.CopyItem(item.id, CopyContent.Record(ClientItem.textField item))
                      | _ -> ClientAction.Copy contextText

              let actionsList =
                  [ "copy",
                    (if contextSelected then "Copy selection"
                     elif toolItem then "Copy displayed output"
                     else "Copy message"),
                    copy copyAction
                    match retained with
                    | Some({ body = ClientItemBody.User _
                             record = Some identity } as item) when
                        ClientState.rewindCandidates state
                        |> List.exists (fun candidate -> candidate.id = item.id)
                        ->
                        "rewind",
                        "Rewind before this turn",
                        (fun () -> dispatch (ClientAction.RewindPrompt identity.value))

                        "fork",
                        "Fork before this turn",
                        (fun () -> dispatch (ClientAction.ForkBeforePrompt identity.value))
                    | _ -> ()
                    if not contextSelected then
                        match contextCode with
                        | Some code -> "copy-code", "Copy code", copy (ClientAction.Copy code)
                        | None -> ()
                    "add-selection",
                    "Add to message",
                    (fun () ->
                        if chunked && wholeItem then
                            dispatch (ClientAction.Notice "Open Details to load the full text before adding it.")
                        elif selectedText <> "" then
                            // The excerpt joins the draft as quoted text; nothing is captured separately.
                            let quoted =
                                selectedText.Replace("\r\n", "\n").Split('\n')
                                |> Array.map (fun line -> "> " + line)
                                |> String.concat "\n"

                            dispatchMany [ closeAction; ClientAction.InsertComposerText(quoted + "\n") ]
                        else
                            dispatch (ClientAction.Notice "Select text before adding it."))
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

              yield ((list actionsList).FixedHeight(actionsList.Length)) ]

    let renderItemParts (frame: PanelRenderFrame) (retained: ClientItem option) toolItem =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let dispatch = renderDispatch frame
        let change = renderChangePage frame
        let inspection = frame.panel.inspection

        let contextId = inspection.itemId
        let selectedPartIndex = inspection.selectedPartIndex
        let button = renderButton frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        PanelContent.build {

            for item in retained |> Option.filter (fun _ -> diagnostics) |> Option.toList do
                if not toolItem then
                    for value in item.arguments |> Option.toList do
                        yield (text (sprintf "Arguments · %d characters" value.Length))

                        yield
                            (buttons
                                [ button PanelButton.LoadArguments "Load exact arguments" (fun () ->
                                      dispatch (ClientAction.LoadRecordText(contextId, RecordField.Arguments)))
                                  button PanelButton.CopyArguments "Copy exact arguments" (fun () ->
                                      dispatch (
                                          ClientAction.CopyItem(contextId, CopyContent.Record RecordField.Arguments)
                                      )) ])

                if not item.parts.IsEmpty then
                    yield
                        (text (
                            sprintf
                                "Content parts · %d shown / %d total"
                                item.parts.Length
                                (item.partCount |> Option.defaultValue (int64 item.parts.Length))
                        ))

                    yield
                        ((listNamed
                            PanelListSlot.Parts
                            (item.parts
                             |> List.mapi (fun index part ->
                                 let label =
                                     match part with
                                     | HistoryPart.Text _ -> sprintf "%d · text" (index + 1)
                                     | HistoryPart.Image(_, media, size) ->
                                         sprintf "%d · image · %s · %d bytes" (index + 1) media (defaultArg size 0L)
                                     | HistoryPart.Saved(_, _, size) ->
                                         sprintf "%d · saved text · %d bytes" (index + 1) (defaultArg size 0L)

                                 string<int> index, label, fun () -> change (PanelAction.SetPart(Some index)))))
                            .FixedHeight(min 6 (max 2 item.parts.Length)))

                match selectedPartIndex with
                | Some index when index >= 0 && index < item.parts.Length ->
                    match item.parts[index] with
                    | HistoryPart.Text preview
                    | HistoryPart.Saved(_, preview, _) ->
                        let field = RecordField.Part index

                        yield
                            (buttons
                                [ button (PanelButton.LoadPartText(item.id, index)) "Load exact part text" (fun () ->
                                      dispatch (ClientAction.LoadRecordText(contextId, field)))
                                  button (PanelButton.CopyPartText(item.id, index)) "Copy exact part text" (fun () ->
                                      dispatch (ClientAction.CopyItem(contextId, CopyContent.Record field))) ])

                        let content = item.fullText.TryFind field |> Option.defaultValue preview
                        yield (display (ReaderSlot.Part index) (sprintf "Part %d" (index + 1)) content)
                    | HistoryPart.Image(reference, _, _) -> yield (text ("Saved file · " + reference))
                | _ -> ()
        }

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

    let renderItemLinks (frame: PanelRenderFrame) (links: string list) =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let listNamed = renderListNamed frame

        [ if diagnostics && not links.IsEmpty then
              yield
                  ((listNamed
                      PanelListSlot.Links
                      (links
                       |> List.map (fun url ->
                           url, "Open " + url, fun () -> renderDispatch frame (ClientAction.OpenLink url))))
                      .FixedHeight(min 3 links.Length)) ]

    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let view = ClientState.conversation state
        let inspection = frame.panel.inspection

        let contextText = inspection.text
        let contextId = inspection.itemId
        let contextSelected = inspection.fromSelection

        let button = renderButton frame

        let diagnostics = panel.name <> PanelKind.Item

        PanelContent.build {
            if diagnostics then
                yield (text contextId)

            let retained = ClientConversations.tryItem contextId view
            let wholeItem = retained.IsSome && not contextSelected
            let toolItem = retained |> Option.exists (fun item -> item.kind = ItemKind.Tool)

            for callId in
                retained
                |> Option.filter (fun _ -> diagnostics)
                |> Option.bind _.call
                |> Option.toList do
                yield
                    (button PanelButton.InspectCall "Inspect Call" (fun () -> dispatch (ClientAction.OpenCall callId)))

            let sourceItem = retained

            let sourceText =
                sourceItem
                |> Option.map (ClientItem.displayText "Preview unavailable. Open the full output to read it.")
                |> Option.defaultValue contextText

            let toolDetails = retained |> Option.filter (fun item -> item.kind = ItemKind.Tool)

            yield! renderToolDiagnostics frame toolDetails

            yield! renderRecordMetadata frame retained toolDetails

            let selectedText =
                if wholeItem && not toolItem then
                    sourceText
                else
                    contextText

            let chunked =
                sourceItem
                |> Option.exists (fun item ->
                    item.availability = Some ContentAvailability.Chunked
                    && not (item.fullText.ContainsKey(ClientItem.textField item)))

            if diagnostics && chunked then
                yield (text "Preview shown. Copy includes the full text.")

                for item in sourceItem |> Option.toList do
                    yield
                        (button PanelButton.LoadText "View full content" (fun () ->
                            dispatch (ClientAction.LoadRecordText(item.id, ClientItem.textField item))))

            yield! renderRetainedSource frame retained sourceItem sourceText toolDetails

            let links = itemLinks selectedText

            yield! renderItemActions frame retained sourceItem selectedText chunked wholeItem toolItem

            yield! renderItemParts frame retained toolItem

            yield! renderItemLinks frame links

            yield
                renderMenuHint
                    frame
                    (if diagnostics then
                         "↑↓ scroll · Esc back"
                     else
                         "↑↓ action · Enter run · Esc close")
        }
