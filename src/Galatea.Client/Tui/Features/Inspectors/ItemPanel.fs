namespace Galatea.Tui

open Galatea.App.Common
open System
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

open PanelWidgets

module internal ItemPanel =
    let private webLink =
        Regex(
            @"https?://[^\s<>()]+",
            RegexOptions.IgnoreCase
            ||| RegexOptions.CultureInvariant
            ||| RegexOptions.NonBacktracking,
            TimeSpan.FromMilliseconds 50.
        )

    type private Button = string -> string -> ClientAction -> Element
    type private Reader = ReaderSlot -> string -> string -> PanelContent

    let metadataText (startsTurn: bool option) (awaitingApproval: bool) (shell: ShellMetadata option) =
        JsonCodec.writeString JsonCodec.indented (fun w ->
            let range (first: int, last: int) =
                w.WriteStartObject()
                w.WriteNumber("Item1", first)
                w.WriteNumber("Item2", last)
                w.WriteEndObject()

            w.WriteStartObject()
            w.WritePropertyName "starts_turn"

            match startsTurn with
            | Some value -> w.WriteBooleanValue value
            | None -> w.WriteNullValue()

            w.WriteBoolean("awaiting_approval", awaitingApproval)
            w.WritePropertyName "shell"

            match shell with
            | None -> w.WriteNullValue()
            | Some shell ->
                w.WriteStartObject()

                match shell with
                | ShellMetadata.Running command ->
                    w.WriteString("$type", "Running")
                    w.WriteString("command", command)
                | ShellMetadata.Completed value ->
                    w.WriteString("$type", "Completed")
                    w.WriteStartObject "Item"
                    w.WriteString("command", value.command)
                    w.WriteString("outcome", Option.toObj value.outcome)
                    w.WriteStartArray "warnings"

                    for warning in value.warnings do
                        w.WriteStringValue warning

                    w.WriteEndArray()
                    w.WritePropertyName "outputRange"
                    range value.outputRange
                    w.WriteEndObject()
                | ShellMetadata.Retained value ->
                    w.WriteString("$type", "Retained")
                    w.WritePropertyName "outputRange"

                    match value with
                    | Some pair -> range pair
                    | None -> w.WriteNullValue()

                w.WriteEndObject()

            w.WriteEndObject())

    let private renderToolDiagnostics diagnostics (button: Button) (display: Reader) (toolItem: ClientItem option) =

        PanelContent.build {

            if diagnostics then
                for item in Option.toList toolItem do
                    let arguments =
                        item.fullText.TryFind RecordField.Arguments |> Option.orElse item.arguments

                    let output = item.fullText.TryFind RecordField.Text |> Option.defaultValue item.text

                    let result, problem =
                        match item.state with
                        | ItemState.Failed
                        | ItemState.Refused
                        | ItemState.Interrupted
                        | ItemState.Unknown -> None, Some output
                        | _ -> Some output, None

                    yield
                        display
                            ReaderSlot.Diagnostics
                            ""
                            (ToolPresentation.detailText arguments result problem (ToolPresentation.diffText item))

                    if
                        item.diff
                        |> Option.exists (fun preview ->
                            not preview.complete && not (item.fullText.ContainsKey RecordField.Diff))
                    then
                        yield
                            (button
                                "load-diff"
                                "View full diff"
                                (ClientAction.LoadRecordText(item.id, RecordField.Diff)))

        }

    let private renderRecordMetadata
        diagnostics
        (display: Reader)
        (retained: ClientItem option)
        (toolDetails: ClientItem option)
        =

        PanelContent.build {

            if diagnostics && toolDetails.IsNone then
                for item in retained |> Option.toList do
                    let diagnostic =
                        [
                            "Record: "
                            + (item.record |> Option.map _.value |> Option.defaultValue "unavailable")
                            "Kind: " + item.kind.key
                            "State: "
                            + (if item.state = ItemState.None then
                                   "unknown"
                               else
                                   item.state.key)
                            "Availability: "
                            + (item.availability |> Option.map _.key |> Option.defaultValue "unspecified")
                            if item.startsTurn.IsSome || item.awaitingApproval || item.shell.IsSome then
                                "Metadata:\n" + metadataText item.startsTurn item.awaitingApproval item.shell
                            for index, part in List.indexed item.parts do
                                "Part "
                                + string<int>(index + 1)
                                + ":\n"
                                + Galatea.App.Common.JsonCodec.encodeToString ProtocolCodecs.historyPart part
                        ]
                        |> String.concat "\n\n"

                    yield (display ReaderSlot.Diagnostics "" diagnostic)
        }

    let private select frame = PanelMsg.Item >> send frame

    let private partKey action id index =
        action + "-part-text:" + id + ":" + string<int> index

    let private renderRetainedSource
        diagnostics
        (button: Button)
        (display: Reader)
        (retained: ClientItem option)
        sourceText
        (toolDetails: ClientItem option)
        =
        PanelContent.build {

            if diagnostics && toolDetails.IsNone then
                let sourceTitle =
                    match retained with
                    | Some item when item.kind = ItemKind.User || item.kind = ItemKind.Assistant -> "Saved Markdown"
                    | Some item when ClientItem.isShell item -> "Literal output"
                    | _ -> "Saved text"

                yield
                    (buttons
                        [
                            match retained with
                            | Some item when ClientItem.isShell item ->
                                button
                                    "copy-output"
                                    "Copy output"
                                    (ClientAction.CopyItem(item.id, CopyContent.ShellOutput))
                            | Some item when item.kind = ItemKind.User || item.kind = ItemKind.Assistant ->
                                button
                                    "copy-markdown"
                                    "Copy Markdown"
                                    (ClientAction.CopyItem(item.id, CopyContent.Record(ClientItem.textField item)))
                            | Some item ->
                                button
                                    "copy-source"
                                    "Copy source"
                                    (ClientAction.CopyItem(item.id, CopyContent.Record(ClientItem.textField item)))
                            | None -> ()
                        ])

                let readable =
                    match retained with
                    | Some item when not item.parts.IsEmpty ->
                        ToolPresentation.readableParts (fun _ value -> value) item
                    | _ -> sourceText

                if readable <> "" then
                    yield (display ReaderSlot.Body sourceTitle readable)

                for item in Option.toList retained do
                    for index, part in List.indexed item.parts do
                        match part with
                        | HistoryPart.Saved _ when not (item.fullText.ContainsKey(RecordField.part index)) ->
                            yield
                                (button
                                    (partKey "view" item.id index)
                                    "View full text attachment"
                                    (ClientAction.LoadRecordText(item.id, RecordField.part index)))
                        | _ -> ()
        }

    let private renderItemActions
        state
        (frame: PanelRenderFrame)
        (local: ItemPanelState)
        (retained: ClientItem option)
        selectedText
        chunked
        wholeItem
        toolItem
        =
        let dispatch = renderDispatch frame

        let dismissThen action =
            renderDispatchMany frame [ ClientAction.ClosePanel; action ]

        let inspection = local.inspection
        let contextText = inspection.text
        let contextId = inspection.itemId
        let contextSelected = inspection.fromSelection
        let contextCode = inspection.codeBlock

        [
            if local.mode = ItemMode.Actions then
                let copyAction =
                    if contextSelected then
                        ClientAction.Copy contextText
                    else
                        match retained with
                        | Some item when ClientItem.isShell item ->
                            ClientAction.CopyItem(item.id, CopyContent.ShellOutput)
                        | Some item when not toolItem ->
                            ClientAction.CopyItem(item.id, CopyContent.Record(ClientItem.textField item))
                        | _ -> ClientAction.Copy contextText

                let actionsList =
                    [
                        "copy",
                        (if contextSelected then "Copy selection"
                         elif toolItem then "Copy displayed output"
                         else "Copy message"),
                        (fun () -> dismissThen copyAction)
                        match retained with
                        | Some({
                                   body = ClientItemBody.User _
                                   record = Some identity
                               } as item) when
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
                            | Some code -> "copy-code", "Copy code", (fun () -> dismissThen (ClientAction.Copy code))
                            | None -> ()
                        if selectedText <> "" && not (chunked && wholeItem) then
                            "add-selection",
                            "Add to message",
                            (fun () ->
                                let quoted =
                                    selectedText.Replace("\r\n", "\n").Split('\n')
                                    |> Array.map (fun line -> "> " + line)
                                    |> String.concat "\n"

                                dismissThen (ClientAction.InsertComposerText(quoted + "\n")))
                        if not contextSelected then
                            if
                                retained
                                |> Option.exists (fun item ->
                                    List.contains item.kind [ ItemKind.Tool; ItemKind.Reasoning; ItemKind.Shell ])
                            then
                                "toggle-details",
                                "Expand or collapse",
                                (fun () -> dismissThen (ClientAction.ToggleDetails contextId))

                            "details", "Details", fun () -> dispatch (ClientAction.OpenPanel PanelKind.Diagnostics)
                    ]

                yield
                    PanelWidgets.list
                        (frame.panel.ControlKey "actions")
                        actionsList.Length
                        local.selected
                        (ItemMsg.Select >> select frame)
                        Map.empty
                        []
                        actionsList
        ]

    let private renderItemParts
        (frame: PanelRenderFrame)
        (local: ItemPanelState)
        (button: Button)
        (display: Reader)
        (retained: ClientItem option)
        toolItem
        =
        let selectPart = ItemMsg.SelectPart >> select frame
        let inspection = local.inspection
        let selectedPartIndex = inspection.selectedPartIndex

        PanelContent.build {

            for item in Option.toList retained do
                let exact = item.fullText.TryFind RecordField.Arguments

                for value in exact |> Option.orElse item.arguments |> Option.toList do
                    if not toolItem then
                        yield text $"Arguments · {value.Length} characters"

                    yield
                        buttons
                            [
                                if exact.IsNone then
                                    button
                                        "load-arguments"
                                        "Load exact arguments"
                                        (ClientAction.LoadRecordText(item.id, RecordField.Arguments))
                                button
                                    "copy-arguments"
                                    "Copy exact arguments"
                                    (ClientAction.CopyItem(item.id, CopyContent.Record RecordField.Arguments))
                            ]

                if not item.parts.IsEmpty then
                    yield
                        (text (
                            $"Content parts · {item.parts.Length} shown / {(item.partCount |> Option.defaultValue (int64 item.parts.Length))} total"
                        ))

                    let rows =
                        item.parts
                        |> List.mapi (fun index part ->
                            let label =
                                match part with
                                | HistoryPart.Text _ -> $"{(index + 1)} · text"
                                | HistoryPart.Image(_, media, size) ->
                                    $"{(index + 1)} · image · {media} · {(defaultArg size 0L)} bytes"
                                | HistoryPart.Saved(_, _, size) ->
                                    $"{(index + 1)} · saved text · {(defaultArg size 0L)} bytes"

                            string<int> index, label, fun () -> selectPart index)

                    yield
                        PanelWidgets.list
                            (frame.panel.ControlKey "parts")
                            6
                            (Option.map string<int> selectedPartIndex)
                            (int >> selectPart)
                            Map.empty
                            []
                            rows

                match selectedPartIndex with
                | Some index when index >= 0 && index < item.parts.Length ->
                    match item.parts[index] with
                    | HistoryPart.Text preview
                    | HistoryPart.Saved(_, preview, _) ->
                        let field = RecordField.part index

                        yield
                            (buttons
                                [
                                    if not (item.fullText.ContainsKey field) then
                                        button
                                            (partKey "load" item.id index)
                                            "Load exact part text"
                                            (ClientAction.LoadRecordText(item.id, field))
                                    button
                                        (partKey "copy" item.id index)
                                        "Copy exact part text"
                                        (ClientAction.CopyItem(item.id, CopyContent.Record field))
                                ])

                        let content = item.fullText.TryFind field |> Option.defaultValue preview
                        yield (display (ReaderSlot.Part index) ($"Part {(index + 1)}") content)
                    | HistoryPart.Image(reference, _, _) ->
                        yield
                            Ui.spans
                                Clip
                                [
                                    [
                                        TerminalTheme.fieldLabelSpan frame.palette "Saved file · "
                                        Ui.span
                                            (safeDisplay reference)
                                            (TerminalTheme.foreground frame.palette.Foreground)
                                    ]
                                ]
                | _ -> ()
        }

    let private itemLinks (selectedText: string) =
        webLink.Matches selectedText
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

    let private renderItemLinks (frame: PanelRenderFrame) (local: ItemPanelState) (links: string list) =
        [
            if not links.IsEmpty then
                yield
                    PanelWidgets.list
                        (frame.panel.ControlKey "links")
                        3
                        local.selected
                        (ItemMsg.Select >> select frame)
                        Map.empty
                        []
                        (links
                         |> List.map (fun url ->
                             url, "Open " + url, (fun () -> renderDispatch frame (ClientAction.OpenLink url))))
        ]

    let view (frame: PanelRenderFrame) (local: ItemPanelState) =
        let state = frame.state
        let view = ClientState.conversation state
        let inspection = local.inspection

        let contextText = inspection.text
        let contextId = inspection.itemId
        let contextSelected = inspection.fromSelection

        let button key label message =
            let loading =
                match message with
                | ClientAction.LoadRecordText(entry, field) ->
                    ClientReads.loadingOffset state.selected entry field state
                | _ -> None

            match loading with
            | Some bytes -> text (if bytes > 0L then $"Loading… {bytes} bytes" else "Loading…")
            | None -> PanelWidgets.button frame.panel.keyScope key label (fun () -> renderDispatch frame message)

        let diagnostics = local.mode = ItemMode.Diagnostics

        let display = PanelWidgets.reader frame contextId

        PanelContent.build {
            let retained = ClientConversations.tryItem contextId view
            let wholeItem = retained.IsSome && not contextSelected
            let toolItem = retained |> Option.exists (fun item -> item.kind = ItemKind.Tool)

            for callId in
                retained
                |> Option.filter (fun _ -> diagnostics)
                |> Option.bind _.call
                |> Option.toList do
                yield (button "inspect-call" "Inspect Call" (ClientAction.OpenCall(CallRef.Call callId)))

            let sourceText =
                retained
                |> Option.map (ClientItem.displayText "Preview unavailable. Open the full output to read it.")
                |> Option.defaultValue contextText

            let toolDetails = retained |> Option.filter (fun item -> item.kind = ItemKind.Tool)

            yield! renderToolDiagnostics diagnostics button display toolDetails

            yield! renderRecordMetadata diagnostics display retained toolDetails

            let selectedText =
                if wholeItem && not toolItem then
                    sourceText
                else
                    contextText

            let chunked =
                retained
                |> Option.exists (fun item ->
                    ClientItem.needsTextRead item
                    && not (item.fullText.ContainsKey(ClientItem.textField item)))

            if diagnostics && chunked then
                yield (text "Preview shown. Copy includes the full text.")

                for item in retained |> Option.toList do
                    yield
                        (button
                            "load-text"
                            "View full content"
                            (ClientAction.LoadRecordText(item.id, ClientItem.textField item)))

            yield! renderRetainedSource diagnostics button display retained sourceText toolDetails

            yield! renderItemActions state frame local retained selectedText chunked wholeItem toolItem

            if diagnostics then
                yield! renderItemParts frame local button display retained toolItem
                yield! renderItemLinks frame local (itemLinks selectedText)
        }
        |> PanelWidgets.present
            frame.panel.state.surface
            (PanelHeader.Title((if diagnostics then "Diagnostics" else "Message actions"), ""))
            (if diagnostics then
                 "↑↓ scroll · Tab actions"
             else
                 "↑↓ action · Enter run")
            ignore
