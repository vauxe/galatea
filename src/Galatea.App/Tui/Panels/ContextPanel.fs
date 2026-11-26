namespace Galatea.Tui

open System
open System.Globalization
open Galatea.Protocol

open PanelControls

module internal ContextPanel =
    let private percent part whole =
        if whole > 0L then
            (100M * decimal part / decimal whole).ToString("0.#", CultureInfo.InvariantCulture)
            + "%"
        else
            "—"

    let private tokens count = string<int64> count

    let private usage (value: ContextBreakdownSnapshot) =
        let input = max 0L value.estimated_input
        let usable = max 0L value.usable_window

        let filled =
            if usable > 0L then
                int (min 10M (Decimal.Round(10M * decimal input / decimal usable)))
            elif input > 0L then
                10
            else
                0

        $"[%s{String('█', filled)}%s{String('░', 10 - filled)}] %s{percent input usable} · %d{input} / %d{usable} (%d{value.context_window} window)"

    let view (frame: PanelRenderFrame) breakdown =
        let dispatch = renderDispatch frame
        let button = renderButton frame

        let counts rows =
            renderKvGrid frame (List.map (fun (label, count) -> label, plain (tokens count)) rows)

        [ yield renderInspectorTabs frame

          match breakdown with
          | None ->
              let text =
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

              yield mutedNote frame text
          | Some value ->
              yield renderSectionHeader frame "Context usage"
              yield mutedNote frame (usage value)

              for audit in Option.toList value.cache_audit do
                  let latest =
                      audit.latest_hit_rate
                      |> Option.map (fun rate -> rate.ToString("0.#%", CultureInfo.InvariantCulture))
                      |> Option.defaultValue "—"

                  yield
                      mutedNote
                          frame
                          $"Latest cache hit %s{latest} · estimated prior-input shortfall %d{audit.estimated_prior_input_shortfall} tokens"

              if value.anchored_to_reported then
                  yield mutedNote frame "Total anchored to provider-reported input. Categories are approximate."

              yield
                  buttons
                      [ button PanelButton.CompactContext "Compact now" (fun () ->
                            dispatch (ClientAction.CompactContext None))
                        button PanelButton.ManageTools "Manage tools" (fun () -> dispatch ClientAction.BrowseTools) ]

              yield
                  counts
                      [ "Reserved output", value.reserved_output
                        "System instructions", value.system_instructions_tokens
                        "Built-in tools", value.builtin_tools_tokens
                        "MCP tools", value.mcp_tools_tokens
                        "User messages", value.user_tokens
                        "Assistant turns", value.assistant_tokens
                        "Tool results", value.tool_results_tokens
                        "Summaries & notices", value.summary_and_notices_tokens
                        "Microcompacted results", int64 value.microcompacted_results
                        "Image parts", int64 value.image_parts ]

              yield renderSectionHeader frame "Session spend"

              yield
                  renderKvGrid
                      frame
                      [ "Input", plain (tokens value.spent.input)
                        "Output", plain (tokens value.spent.output)
                        "Cache hit", plain (percent value.spent.cache_read value.spent.input)
                        "Cache read", plain (tokens value.spent.cache_read)
                        "Cache write", plain (tokens value.spent.cache_write) ]

              if not value.top_consumers.IsEmpty then
                  yield renderSectionHeader frame "Largest consumers"

                  yield
                      counts (
                          value.top_consumers
                          |> List.map (fun consumer -> consumer.label, consumer.estimated_tokens)
                      ) ]
