namespace Galatea.Tui

open System
open System.Globalization
open Galatea.Protocol
open Galatea.Terminal

open PanelWidgets

module internal ContextPanel =
    let private percent part whole =
        if whole > 0L then
            (100M * decimal part / decimal whole).ToString("0.#", CultureInfo.InvariantCulture)
            + "%"
        else
            "—"

    let internal tokens count =
        if count >= 1_000_000L then
            ClientChrome.formatTokens count
        elif count >= 1000L then
            (float count / 1000.).ToString("0.0", CultureInfo.InvariantCulture) + "k"
        else
            string<int64> count

    let internal segments cells (value: ContextBreakdownSnapshot) =
        let window = max 1L value.context_window
        let reserved = max 0L (min window value.reserved_output)
        let usable = window - reserved
        let used = min usable (max 0L value.estimated_input)

        let categories =
            [
                '▓', max 0L value.system_instructions_tokens
                '█', max 0L (value.builtin_tools_tokens + value.mcp_tools_tokens)
                '▒', max 0L (value.user_tokens + value.assistant_tokens + value.summary_and_notices_tokens)
                '▥', max 0L value.tool_results_tokens
            ]

        let total = categories |> List.sumBy snd |> max 1L

        let portions =
            [
                for glyph, count in categories do
                    yield glyph, decimal count / decimal total * decimal used
                yield '░', decimal (usable - used)
                yield '╳', decimal reserved
            ]

        let mutable edge = 0M
        let mutable previous = 0

        [
            for glyph, portion in portions do
                edge <- edge + portion
                let finish = int (Decimal.Round(decimal cells * edge / decimal window)) |> min cells
                let count = max 0 (finish - previous)
                previous <- finish
                yield glyph, count
        ]

    let private segmentColor (palette: TerminalPalette) glyph =
        let index = "▓█▒▥".IndexOf(char glyph)

        if index < 0 then
            palette.Muted
        else
            palette.ChartColors[index]

    let private bar (context: PanelRenderContext<ContextMsg>) value =
        let cells = max 8 (min 40 (context.width - 2))
        let palette = context.palette

        let spans =
            [
                Ui.span "[" (TerminalTheme.foreground palette.Muted)
                for glyph, count in segments cells value do
                    Ui.span (String(glyph, count)) (TerminalTheme.foreground (segmentColor palette glyph))
                Ui.span
                    ("]  "
                     + tokens value.context_window
                     + " window · "
                     + tokens value.reserved_output
                     + " reserved output")
                    (TerminalTheme.foreground palette.Muted)
            ]

        Ui.spans Wrap [ spans ]

    let view (context: PanelRenderContext<ContextMsg>) (state: ClientSnapshot) loading breakdown =
        let actions =
            [
                "C", "c compact now", "compact", "Compact", ContextMsg.Compact, ClientAction.CompactContext None
                "T", "t manage tools", "browse-tools", "Tools", ContextMsg.BrowseTools, ClientAction.BrowseTools
            ]
            |> List.filter (fun (_, _, _, _, _, action) -> (CommandRegistry.reason state action).IsNone)

        let note value =
            Ui.spans Wrap [ [ TerminalTheme.secondary context.palette (safeDisplay value) ] ]

        let section = sectionHeader context.palette context.width
        let grid = kvGrid context.palette context.width

        let counts rows =
            grid (List.map (fun (label, count) -> label, plain (tokens count)) rows)

        let body =
            [

                match breakdown with
                | None ->
                    let message =
                        if state.activeGroup.IsSome then
                            "Open a private Session to inspect its context."
                        elif (ClientState.conversation state).session.IsNone then
                            "Send a message to inspect context usage."
                        elif not state.connected then
                            "Reconnect to inspect context usage."
                        elif loading then
                            "Loading context usage…"
                        else
                            "Context usage is unavailable."

                    yield note message
                | Some value ->
                    yield bar context value

                    let breakdown =
                        [
                            "▓ System instructions", value.system_instructions_tokens
                            "█ Built-in tools", value.builtin_tools_tokens
                            "█ MCP tools", value.mcp_tools_tokens
                            "▒ User & assistant", value.user_tokens + value.assistant_tokens
                            "▥ Tool results", value.tool_results_tokens
                            "▒ Summaries & notices", value.summary_and_notices_tokens
                            "· Microcompacted", int64 value.microcompacted_results
                            "Image parts", int64 value.image_parts
                        ]
                        |> List.map (fun (label, count) -> label, plain (tokens count))

                    let spend =
                        [
                            "Input", plain (tokens value.spent.input)
                            "Output", plain (tokens value.spent.output)
                            "Cache read", plain (tokens value.spent.cache_read)
                            "Cache write", plain (tokens value.spent.cache_write)
                            "Cache hit", plain (percent value.spent.cache_read value.spent.input)
                        ]

                    yield section "Breakdown"

                    let legend (label: string) =
                        if "▓█▒▥".Contains label[0] then
                            [
                                TerminalTheme.fieldLabelSpan context.palette "  "
                                Ui.span
                                    (string label[0])
                                    (TerminalTheme.foreground (segmentColor context.palette label[0]))
                                TerminalTheme.fieldLabelSpan context.palette (label.Substring 1)
                            ]
                        else
                            [ TerminalTheme.fieldLabelSpan context.palette ("  " + label) ]

                    yield kvGridWithLabels context.palette context.width legend breakdown
                    yield section "Session spend"
                    yield grid spend

                    for audit in Option.toList value.cache_audit do
                        yield
                            note (
                                "Estimated prior-input shortfall "
                                + tokens audit.estimated_prior_input_shortfall
                                + " tokens"
                            )

                    if value.anchored_to_reported then
                        yield note "Total anchored to provider-reported input. Categories are approximate."

                    if not value.top_consumers.IsEmpty then
                        yield section "Largest consumers"

                        yield
                            counts (
                                value.top_consumers
                                |> List.map (fun consumer -> consumer.label, consumer.estimated_tokens)
                            )

            ]

        let title, summary =
            match breakdown with
            | Some value ->
                let input = max 0L value.estimated_input
                let usable = max 0L value.usable_window
                let usage = if usable > 0L then percent input usable else "0%"

                let rate =
                    match value.cache_audit |> Option.bind _.latest_hit_rate with
                    | Some rate -> rate.ToString("0.#%", CultureInfo.InvariantCulture)
                    | None -> percent value.spent.cache_read value.spent.input

                sprintf "Context · %s (%d / %d usable)" usage input usable, "cache " + rate
            | None -> "Context", ""

        {
            surface = PanelSurface.Sheet
            header = PanelHeader.Title(title, summary)
            body = body
            pinnedActions =
                [
                    if not actions.IsEmpty then
                        yield
                            Ui.flow
                                [
                                    for _, _, key, label, message, _ in actions ->
                                        PanelWidgets.button context.scope key label (fun () -> context.dispatch message)
                                ]
                ]
            readers = Map.empty
            hint = actions |> List.map (fun (_, hint, _, _, _, _) -> hint) |> String.concat " · "
            bindShortcuts =
                fun bindings ->
                    for shortcut, _, _, _, message, _ in actions do
                        bindings.Bind(shortcut, fun () -> context.dispatch message)
        }
