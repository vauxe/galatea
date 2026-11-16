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

module internal CallPanel =
    let view (frame: PanelRenderFrame) =

        let state = frame.state
        let rows = frame.rows
        let view = ClientState.conversation state
        let panelState = ClientState.panelState state

        let selectedCall = panelState.selectedCall
        let display = renderDisplay frame

        let call = state.calls.TryFind selectedCall

        let retained =
            view.toolDetails.TryFind selectedCall
            |> Option.defaultValue []
            |> List.sortByDescending (fun record -> record.recordPosition |> Option.defaultValue 0L)

        let blockedBySession =
            ClientState.selectedSession state
            |> Option.exists (fun selected -> List.contains selectedCall selected.blocked_calls)

        let blocked =
            match call with
            | Some current -> current.state = CallRunState.Blocked
            | None -> blockedBySession

        let targetName =
            call |> Option.map _.target.name |> Option.defaultValue "Unavailable"

        let stateLabel =
            call
            |> Option.map _.state.key
            |> Option.defaultValue (
                if blocked then
                    "blocked (Session snapshot)"
                else
                    "Unavailable"
            )

        let approvalLabel =
            call
            |> Option.bind _.approval
            |> Option.map (fun approval ->
                TranscriptPresentation.approvalLabel approval + " (" + approval.reviewer + ")")

        rows.Add(
            renderKvGrid
                frame
                [ yield "Call", selectedCall
                  yield "Target", targetName
                  yield "State", stateLabel
                  yield
                      "Session",
                      (call
                       |> Option.map _.session
                       |> Option.defaultValue (
                           ClientState.selectedSession state
                           |> Option.map _.session
                           |> Option.defaultValue "Unavailable"
                       ))
                  match approvalLabel with
                  | Some label -> yield "Approval", label
                  | None -> () ]
        )

        rows.Add(renderSectionHeader frame "Details")

        let facts =
            [ match call |> Option.bind _.problem with
              | Some problem -> yield "Problem: " + problem
              | None -> ()
              yield "Result: " + (call |> Option.bind _.result |> Option.defaultValue "Unavailable") ]

        let retainedText =
            retained
            |> List.map (fun item -> item.label + " · " + item.state.key + "\n" + item.text)

        rows.Add(display ReaderSlot.Call "Call" (String.concat "\n" (facts @ retainedText)))

        if call.IsNone && retained.IsEmpty then
            rows.Add(text "Loading retained Call details, or the source is unavailable.")

        if blocked then
            rows.Add(
                text
                    "The original outcome remains unknown. Describe new observations in a message or request a new inspection tool call."
            )
