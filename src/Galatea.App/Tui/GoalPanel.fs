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
        let panelState = ClientState.panelState state

        let draftFor = renderDraftFor frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame
        let control = renderControl frame
        let display = renderDisplay frame

        let snapshot = ClientState.selectedSession state
        let goal = snapshot |> Option.bind _.goal

        rows.Add(renderInspectorTabs frame)

        if selectedMetadataMissing then
            rows.Add(mutedNote frame "Goal information is unavailable until Session details load.")
        else
            rows.Add(renderSectionHeader frame "Session Goal")

            match goal with
            | Some currentGoal ->
                rows.Add(
                    renderKvGrid
                        frame
                        [ "State", currentGoal.state.key
                          "Revision", string<int64> currentGoal.revision
                          "Evidence", string<int> currentGoal.evidence.Length
                          if currentGoal.reason <> "" then
                              "Reason", currentGoal.reason ]
                )

                rows.Add(renderSectionHeader frame "Objective")
                rows.Add(display ReaderSlot.Goal "Goal" currentGoal.objective)
            | None ->
                rows.Add(renderKvGrid frame [ "State", "None"; "Summary", "No goal is recorded for this Session." ])

                rows.Add(mutedNote frame "Goals keep the agent working across turns until the objective is met.")

        goal
        |> Option.iter (fun currentGoal ->
            if not currentGoal.evidence.IsEmpty then
                rows.Add(renderSectionHeader frame "Observations")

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
                        mutedNote
                            frame
                            "The recorded goal changed while this draft was open. Review the current definition above before applying your draft."
                    )

                let submitGoal () =
                    if panelState.goalEdit.baseRevision <> liveRevision then
                        dispatch ClientAction.ReviewGoalEdit
                    else
                        dispatch ClientAction.ApplyGoalEdit

                rows.Add(
                    renderEntryAccept
                        frame
                        "Objective"
                        PanelField.GoalObjective
                        (draftFor PanelField.GoalObjective)
                        submitGoal
                )

                if panelState.goalEdit.baseRevision <> liveRevision then
                    rows.Add(
                        buttons [ button "Review current definition" (fun () -> dispatch ClientAction.ReviewGoalEdit) ]
                    )
            else
                rows.Add(
                    buttons
                        [ button (if goal.IsSome then "Edit goal" else "Set goal") (fun () ->
                              dispatch ClientAction.BeginGoalEdit)
                          match goal with
                          | Some currentGoal ->
                              button "Clear goal" (fun () ->
                                  control (fun session ->
                                      ControlRequest.Goal
                                          { session = session
                                            expected_revision = currentGoal.revision
                                            definition = None }))

                              button "Stop work" (fun () -> dispatch ClientAction.StopAgent)
                          | None -> () ]
                )
        elif snapshot |> Option.exists (fun selected -> selected.parent.IsSome) then
            rows.Add(mutedNote frame "Managed by parent Session.")

        rows.Add(
            renderMenuHint
                frame
                (if editable && panelState.goalEdit.isEditing then
                     "Enter save · Esc cancel · ←→ switch tab"
                 else
                     "←→ switch tab · Esc back")
        )
