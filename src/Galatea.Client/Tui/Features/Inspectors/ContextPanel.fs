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
                     + ClientChrome.formatTokens value.context_window
                     + " window · "
                     + ClientChrome.formatTokens value.reserved_output
                     + " reserved output")
                    (TerminalTheme.foreground palette.Muted)
            ]

        Ui.spans Wrap [ spans ]

    let view (context: PanelRenderContext<ContextMsg>) (state: ClientSnapshot) loading breakdown =
        let actions =
            [
                "C", "c compact now", ContextMsg.Compact, ClientAction.CompactContext None
                "T", "t manage tools", ContextMsg.BrowseTools, ClientAction.BrowseTools
            ]
            |> List.filter (fun (_, _, _, action) -> (CommandRegistry.reason state action).IsNone)

        let section = sectionHeader context.palette context.width
        let grid = kvGrid context.palette context.width

        let counts rows =
            grid (List.map (fun (label, count) -> label, plain (ClientChrome.formatTokens count)) rows)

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

                    yield PanelWidgets.note context.palette message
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
                        ]
                        |> List.map (fun (label, count) -> label, plain (ClientChrome.formatTokens count))

                    let spend =
                        [
                            "Input", plain (ClientChrome.formatTokens value.spent.input)
                            "Output", plain (ClientChrome.formatTokens value.spent.output)
                            "Cache read", plain (ClientChrome.formatTokens value.spent.cache_read)
                            "Cache write", plain (ClientChrome.formatTokens value.spent.cache_write)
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

                    yield
                        kvGridWithLabels
                            context.palette
                            context.width
                            legend
                            (breakdown
                             @ [
                                 "· Microcompacted", plain ($"{value.microcompacted_results} results")
                                 "· Image parts", plain (string<int> value.image_parts)
                             ])

                    yield section "Session spend"
                    yield grid spend

                    for audit in Option.toList value.cache_audit do
                        yield
                            PanelWidgets.note
                                context.palette
                                ("Estimated prior-input shortfall "
                                 + ClientChrome.formatTokens audit.estimated_prior_input_shortfall
                                 + " tokens")

                    if value.anchored_to_reported then
                        yield PanelWidgets.note context.palette "Provider input total · estimated breakdown"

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

                $"Context · {usage} ({ClientChrome.formatTokens input} / {ClientChrome.formatTokens usable} usable)",
                "cache " + rate
            | None -> "Context", ""

        {
            surface = PanelSurface.Sheet
            header = PanelHeader.Title(title, summary)
            body = body
            pinnedActions = []
            readers = Map.empty
            hint =
                if actions.IsEmpty then
                    "↑↓ scroll"
                else
                    actions |> List.map (fun (_, hint, _, _) -> hint) |> String.concat " · "
            bindShortcuts =
                fun bindings ->
                    for shortcut, _, message, _ in actions do
                        bindings.Bind(shortcut, fun () -> context.dispatch message)
        }
