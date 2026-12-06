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

    type private Button = string -> string -> ItemMsg -> Element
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
                    yield (display ReaderSlot.Diagnostics "Diagnostics" (ToolPresentation.detailText item))

                    if
                        item.diff
                        |> Option.exists (fun preview ->
                            not preview.complete && not (item.fullText.ContainsKey RecordField.Diff))
                    then
                        yield (button "load-diff" "View full diff" (ItemMsg.LoadText(item.id, RecordField.Diff)))

                    if item.arguments.IsSome || item.fullText.ContainsKey RecordField.Arguments then
                        yield
                            (buttons
                                [
                                    if not (item.fullText.ContainsKey RecordField.Arguments) then
                                        button
                                            "load-arguments"
                                            "Load exact arguments"
                                            (ItemMsg.LoadText(item.id, RecordField.Arguments))
                                    button
                                        "copy-arguments"
                                        "Copy exact arguments"
                                        (ItemMsg.CopyRecord(item.id, CopyContent.Record RecordField.Arguments))
                                ])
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

                    yield (display ReaderSlot.Diagnostics "Diagnostics" diagnostic)
        }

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
                    | Some item when item.kind = ItemKind.Tool -> "Tool output"
                    | _ -> "Saved text"

                yield
                    (buttons
                        [
                            match retained with
                            | Some item when ClientItem.isShell item ->
                                button
                                    "copy-output"
                                    "Copy output"
                                    (ItemMsg.CopyRecord(item.id, CopyContent.ShellOutput))
                            | Some item when item.kind = ItemKind.User || item.kind = ItemKind.Assistant ->
                                button
                                    "copy-markdown"
                                    "Copy Markdown"
                                    (ItemMsg.CopyRecord(item.id, CopyContent.Record(ClientItem.textField item)))
                            | Some item ->
                                button
                                    "copy-source"
                                    "Copy source"
                                    (ItemMsg.CopyRecord(item.id, CopyContent.Record(ClientItem.textField item)))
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
                        | HistoryPart.Saved _ when not (item.fullText.ContainsKey(RecordField.Part index)) ->
                            yield
                                (button
                                    (partKey "view" item.id index)
                                    "View full text attachment"
                                    (ItemMsg.LoadText(item.id, RecordField.Part index)))
                        | _ -> ()
        }

    let private renderItemActions
        state
        (context: PanelRenderContext<ItemMsg>)
        (local: ItemPanelState)
        (retained: ClientItem option)
        selectedText
        chunked
        wholeItem
        toolItem
        =
        let dispatch = context.dispatch
        let inspection = local.inspection
        let contextText = inspection.text
        let contextId = inspection.itemId
        let contextSelected = inspection.fromSelection
        let contextCode = inspection.codeBlock

        [
            if local.mode = ItemMode.Actions then
                let copyAction =
                    if contextSelected then
                        ItemMsg.Copy contextText
                    else
                        match retained with
                        | Some item when ClientItem.isShell item -> ItemMsg.CopyRecord(item.id, CopyContent.ShellOutput)
                        | Some item when not toolItem ->
                            ItemMsg.CopyRecord(item.id, CopyContent.Record(ClientItem.textField item))
                        | _ -> ItemMsg.Copy contextText

                let actionsList =
                    [
                        "copy",
                        (if contextSelected then "Copy selection"
                         elif toolItem then "Copy displayed output"
                         else "Copy message"),
                        (fun () -> dispatch copyAction)
                        match retained with
                        | Some({
                                   body = ClientItemBody.User _
                                   record = Some identity
                               } as item) when
                            ClientState.rewindCandidates state
                            |> List.exists (fun candidate -> candidate.id = item.id)
                            ->
                            "rewind", "Rewind before this turn", (fun () -> dispatch (ItemMsg.Rewind identity.value))

                            "fork", "Fork before this turn", (fun () -> dispatch (ItemMsg.Fork identity.value))
                        | _ -> ()
                        if not contextSelected then
                            match contextCode with
                            | Some code -> "copy-code", "Copy code", (fun () -> dispatch (ItemMsg.Copy code))
                            | None -> ()
                        "add-selection",
                        "Add to message",
                        (fun () ->
                            if chunked && wholeItem then
                                dispatch (ItemMsg.Notice "Open Details to load the full text before adding it.")
                            elif selectedText <> "" then
                                let quoted =
                                    selectedText.Replace("\r\n", "\n").Split('\n')
                                    |> Array.map (fun line -> "> " + line)
                                    |> String.concat "\n"

                                dispatch (ItemMsg.AddExcerpt(quoted + "\n"))
                            else
                                dispatch (ItemMsg.Notice "Select text before adding it."))
                        if not contextSelected then
                            if
                                retained
                                |> Option.exists (fun item ->
                                    List.contains item.kind [ ItemKind.Tool; ItemKind.Reasoning; ItemKind.Shell ])
                            then
                                "toggle-details",
                                "Expand or collapse",
                                (fun () -> dispatch (ItemMsg.ToggleDetails contextId))

                            "details", "Details", fun () -> dispatch ItemMsg.Details
                    ]

                yield
                    PanelWidgets.list
                        context.scope
                        "actions"
                        actionsList.Length
                        local.selected
                        (ItemMsg.Select >> dispatch)
                        actionsList
        ]

    let private renderItemParts
        (context: PanelRenderContext<ItemMsg>)
        (local: ItemPanelState)
        (button: Button)
        (display: Reader)
        (retained: ClientItem option)
        toolItem
        =
        let dispatch = context.dispatch
        let inspection = local.inspection
        let contextId = inspection.itemId
        let selectedPartIndex = inspection.selectedPartIndex

        PanelContent.build {

            for item in Option.toList retained do
                if not toolItem then
                    for value in item.arguments |> Option.toList do
                        yield (text ($"Arguments · {value.Length} characters"))

                        yield
                            (buttons
                                [
                                    button
                                        "load-arguments"
                                        "Load exact arguments"
                                        (ItemMsg.LoadText(contextId, RecordField.Arguments))
                                    button
                                        "copy-arguments"
                                        "Copy exact arguments"
                                        (ItemMsg.CopyRecord(contextId, CopyContent.Record RecordField.Arguments))
                                ])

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

                            string<int> index, label, fun () -> dispatch (ItemMsg.SelectPart index))

                    yield
                        PanelWidgets.list context.scope "parts" 6 (Option.map string<int> selectedPartIndex) ignore rows

                match selectedPartIndex with
                | Some index when index >= 0 && index < item.parts.Length ->
                    match item.parts[index] with
                    | HistoryPart.Text preview
                    | HistoryPart.Saved(_, preview, _) ->
                        let field = RecordField.Part index

                        yield
                            (buttons
                                [
                                    button
                                        (partKey "load" item.id index)
                                        "Load exact part text"
                                        (ItemMsg.LoadText(contextId, field))
                                    button
                                        (partKey "copy" item.id index)
                                        "Copy exact part text"
                                        (ItemMsg.CopyRecord(contextId, CopyContent.Record field))
                                ])

                        let content = item.fullText.TryFind field |> Option.defaultValue preview
                        yield (display (ReaderSlot.Part index) ($"Part {(index + 1)}") content)
                    | HistoryPart.Image(reference, _, _) ->
                        yield
                            Ui.spans
                                Clip
                                [
                                    [
                                        TerminalTheme.fieldLabelSpan context.palette "Saved file · "
                                        Ui.span
                                            (safeDisplay reference)
                                            (TerminalTheme.foreground context.palette.Foreground)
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

    let private renderItemLinks (context: PanelRenderContext<ItemMsg>) (local: ItemPanelState) (links: string list) =
        [
            if not links.IsEmpty then
                yield
                    PanelWidgets.list
                        context.scope
                        "links"
                        3
                        local.selected
                        (ItemMsg.Select >> context.dispatch)
                        (links
                         |> List.map (fun url -> url, "Open " + url, fun () -> context.dispatch (ItemMsg.OpenLink url)))
        ]

    let view
        (context: PanelRenderContext<ItemMsg>)
        (state: ClientSnapshot)
        panel
        dismiss
        dispatchReader
        (local: ItemPanelState)
        =
        let dispatch = context.dispatch
        let view = ClientState.conversation state
        let inspection = local.inspection

        let contextText = inspection.text
        let contextId = inspection.itemId
        let contextSelected = inspection.fromSelection

        let button key label message =
            let loading =
                match message with
                | ItemMsg.LoadText(entry, field) -> ClientReads.loadingOffset state.selected entry field state
                | _ -> None

            match loading with
            | Some bytes -> text (if bytes > 0L then $"Loading… {bytes} bytes" else "Loading…")
            | None -> PanelWidgets.button context.scope key label (fun () -> dispatch message)

        let diagnostics = local.mode = ItemMode.Diagnostics

        let display =
            PanelWidgets.reader
                state
                panel
                context.palette
                context.width
                context.height
                dismiss
                dispatchReader
                contextId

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
                yield (button "inspect-call" "Inspect Call" (ItemMsg.InspectCall callId))

            let sourceItem = retained

            let sourceText =
                sourceItem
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
                sourceItem
                |> Option.exists (fun item ->
                    ClientItem.needsTextRead item
                    && not (item.fullText.ContainsKey(ClientItem.textField item)))

            if diagnostics && chunked then
                yield (text "Preview shown. Copy includes the full text.")

                for item in sourceItem |> Option.toList do
                    yield
                        (button "load-text" "View full content" (ItemMsg.LoadText(item.id, ClientItem.textField item)))

            yield! renderRetainedSource diagnostics button display retained sourceText toolDetails

            let links = itemLinks selectedText

            yield! renderItemActions state context local retained selectedText chunked wholeItem toolItem

            if diagnostics then
                yield! renderItemParts context local button display retained toolItem
                yield! renderItemLinks context local links
        }
        |> PanelWidgets.sheet
            (if diagnostics then "Diagnostics" else "Message actions")
            (if diagnostics then "↑↓ scroll" else "↑↓ action · Enter run")
