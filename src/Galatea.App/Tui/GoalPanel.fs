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

module internal GoalPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let panelState = ClientState.panelState state

        let draftFor = renderDraftFor frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame
        let entry = renderEntry frame
        let control = renderControl frame
        let display = renderDisplay frame

        let snapshot = ClientState.selectedSession state
        let goal = snapshot |> Option.bind _.goal

        let content =
            match goal with
            | None when selectedMetadataMissing -> "Goal information is unavailable until Session details load."
            | None -> "No goal is recorded for this Session."
            | Some goal ->
                String.concat
                    "\n"
                    [ "Objective: " + goal.objective
                      "Revision: " + string<int64> goal.revision
                      "State: " + goal.state.key
                      "Reason: " + (if goal.reason = "" then "Unavailable" else goal.reason)
                      "Observations: "
                      + (if goal.evidence.IsEmpty then
                             "None"
                         else
                             goal.evidence |> List.map _.value |> String.concat ", ") ]

        rows.Add(display ReaderSlot.Goal "Goal" content)

        goal
        |> Option.iter (fun currentGoal ->
            if not currentGoal.evidence.IsEmpty then
                rows.Add(text "Observations")

                for source in currentGoal.evidence do
                    rows.Add(
                        button ("Open evidence · " + source.value) (fun () ->
                            dispatch (ClientAction.OpenEvidence source))
                    ))

        let editable =
            snapshot
            |> Option.exists (fun selected -> selected.parent.IsNone && selected.state <> SessionRunState.Ended)

        if editable then
            if panelState.goalEdit.isEditing then
                let liveRevision = goal |> Option.map _.revision

                if panelState.goalEdit.NeedsReview liveRevision then
                    rows.Add(
                        text
                            "The recorded goal changed while this draft was open. Review the current definition above before applying your draft."
                    )

                rows.Add(entry "Objective" PanelField.GoalObjective (draftFor PanelField.GoalObjective))

                if panelState.goalEdit.baseRevision <> liveRevision then
                    rows.Add(button "Review current definition" (fun () -> dispatch ClientAction.ReviewGoalEdit))
                else
                    rows.Add(button "Apply goal" (fun () -> dispatch ClientAction.ApplyGoalEdit))

                rows.Add(button "Keep current goal" (fun () -> change (PanelAction.CancelGoalEdit)))
            else
                rows.Add(
                    button (if goal.IsSome then "Edit goal" else "Set goal") (fun () ->
                        dispatch ClientAction.BeginGoalEdit)
                )

            if goal.IsSome then
                rows.Add(text "Clear goal stops automatic continuation; it does not cancel admitted actions.")

                rows.Add(
                    button "Clear goal" (fun () ->
                        control (fun session ->
                            ControlRequest.Goal
                                { session = session
                                  expected_revision = goal.Value.revision
                                  definition = None }))
                )

                rows.Add(text "Stop work cancels this Session and its descendants; effects may be uncertain.")
                rows.Add(button "Stop work" (fun () -> dispatch (ClientAction.StopAgent)))
        elif snapshot |> Option.exists (fun selected -> selected.parent.IsSome) then
            rows.Add(
                text "This child goal is part of its parent assignment. Change the assignment from the parent Session."
            )
