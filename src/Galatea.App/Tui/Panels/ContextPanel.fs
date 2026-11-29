namespace Galatea.Tui

open System
open System.Globalization
open Galatea.Protocol
open Galatea.Terminal

open PanelControls

module internal ContextPanel =
    let private percent part whole =
        if whole > 0L then
            (100M * decimal part / decimal whole).ToString("0.#", CultureInfo.InvariantCulture)
            + "%"
        else
            "—"

    let internal tokens count =
        if count >= 1000L then
            (float count / 1000.).ToString("0.0", CultureInfo.InvariantCulture) + "k"
        else
            string<int64> count

    let internal segments cells (value: ContextBreakdownSnapshot) =
        let window = max 1L value.context_window
        let reserved = max 0L (min window value.reserved_output)
        let usable = window - reserved
        let used = min usable (max 0L value.estimated_input)

        let categories =
            [ '▓', max 0L value.system_instructions_tokens
              '█', max 0L (value.builtin_tools_tokens + value.mcp_tools_tokens)
              '▒', max 0L (value.user_tokens + value.assistant_tokens + value.summary_and_notices_tokens)
              '▥', max 0L value.tool_results_tokens ]

        let total = categories |> List.sumBy snd |> max 1L

        let portions =
            [ for glyph, count in categories do
                  yield glyph, decimal count / decimal total * decimal used
              yield '░', decimal (usable - used)
              yield '╳', decimal reserved ]

        let mutable edge = 0M
        let mutable previous = 0

        [ for glyph, portion in portions do
              edge <- edge + portion
              let finish = int (Decimal.Round(decimal cells * edge / decimal window)) |> min cells
              let count = max 0 (finish - previous)
              previous <- finish
              yield glyph, count ]

    let private bar frame value =
        let cells = max 8 (min 40 (frame.width - 2))
        let palette = frame.palette

        let spans =
            [ Ui.span "[" (TerminalTheme.foreground palette.Muted)
              for glyph, count in segments cells value do
                  let color =
                      match glyph with
                      | '▓' -> palette.SecondaryAccent
                      | '█' -> palette.Accent
                      | '▒' -> palette.Foreground
                      | '▥' -> palette.Literal
                      | _ -> palette.Muted

                  Ui.span (String(glyph, count)) (TerminalTheme.foreground color)
              Ui.span
                  ("]  "
                   + tokens value.context_window
                   + " window · "
                   + tokens value.reserved_output
                   + " reserved output")
                  (TerminalTheme.foreground palette.Muted) ]

        Ui.spans Wrap [ spans ]

    let private controls (frame: PanelRenderFrame) =
        [ "C", PanelButton.Compact, "Compact", ClientAction.CompactContext None
          "T", PanelButton.BrowseTools, "Tools", ClientAction.BrowseTools ]
        |> List.filter (fun (_, _, _, action) -> (CommandAvailability.reason frame.state action).IsNone)

    let bindControls frame (bindings: Bindings) =
        for key, _, _, action in controls frame do
            bindings.Bind(key, fun () -> renderDispatch frame action)

    let view (frame: PanelRenderFrame) breakdown =
        let counts rows =
            renderKvGrid frame (List.map (fun (label, count) -> label, plain (tokens count)) rows)

        PanelContent.build {

            match breakdown with
            | None ->
                let message =
                    if frame.state.activeChannel.IsSome then
                        "Open a private Session to inspect its context."
                    elif (ClientState.conversation frame.state).session.IsNone then
                        "Send a message to inspect context usage."
                    elif not frame.state.connected then
                        "Reconnect to inspect context usage."
                    elif frame.panel.request.IsSome then
                        "Loading context usage…"
                    else
                        "Context usage is unavailable."

                yield mutedNote frame message
            | Some value ->
                yield bar frame value

                let breakdown =
                    [ "▓ System instructions", value.system_instructions_tokens
                      "█ Built-in tools", value.builtin_tools_tokens
                      "█ MCP tools", value.mcp_tools_tokens
                      "▒ User & assistant", value.user_tokens + value.assistant_tokens
                      "▥ Tool results", value.tool_results_tokens
                      "▒ Summaries & notices", value.summary_and_notices_tokens
                      "· Microcompacted", int64 value.microcompacted_results
                      "Image parts", int64 value.image_parts ]
                    |> List.map (fun (label, count) -> label, plain (tokens count))

                let spend =
                    [ "Input", plain (tokens value.spent.input)
                      "Output", plain (tokens value.spent.output)
                      "Cache read", plain (tokens value.spent.cache_read)
                      "Cache write", plain (tokens value.spent.cache_write)
                      "Cache hit", plain (percent value.spent.cache_read value.spent.input) ]

                yield renderSectionHeader frame "Breakdown"
                yield renderKvGrid frame breakdown
                yield renderSectionHeader frame "Session spend"
                yield renderKvGrid frame spend

                for audit in Option.toList value.cache_audit do
                    yield
                        mutedNote
                            frame
                            ("Estimated prior-input shortfall "
                             + tokens audit.estimated_prior_input_shortfall
                             + " tokens")

                if value.anchored_to_reported then
                    yield mutedNote frame "Total anchored to provider-reported input. Categories are approximate."

                if not value.top_consumers.IsEmpty then
                    yield renderSectionHeader frame "Largest consumers"

                    yield
                        counts (
                            value.top_consumers
                            |> List.map (fun consumer -> consumer.label, consumer.estimated_tokens)
                        )

            let actions = controls frame

            if not actions.IsEmpty then
                yield
                    renderActions
                        frame
                        [ for _, button, label, action in actions ->
                              renderButton frame button label (fun () -> renderDispatch frame action) ]
        }
