namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal CallPanel =
    let view (frame: PanelRenderFrame) selectedCall =

        let state = frame.state
        let view = ClientState.conversation state
        let display = renderDisplay frame

        let call =
            view.session
            |> Option.bind (fun session -> ClientState.call session selectedCall state)

        let resolvedCall = call |> Option.map _.call

        let retained =
            view.items
            |> Map.toList
            |> List.map snd
            |> List.filter (fun item -> item.call = Some selectedCall || (item.call.IsSome && item.call = resolvedCall))

        let unknown =
            (call |> Option.exists (fun call -> call.state = CallRunState.Unknown))
            || (retained |> List.exists (fun item -> item.state = ItemState.Unknown))

        let targetName =
            call |> Option.map _.target.name |> optionalValue (attention "Unavailable")

        let stateValue =
            match call with
            | Some call ->
                let tone =
                    match call.state with
                    | CallRunState.Blocked -> PanelTone.Attention
                    | _ -> PanelTone.Accent

                panelValue tone call.state.key
            | None -> attention "Unavailable"

        let approvalLabel =
            call
            |> Option.filter _.awaitingApproval
            |> Option.map (fun _ -> TranscriptPresentation.awaitingApproval)

        PanelContent.build {

            yield
                (renderKvGrid
                    frame
                    [ yield "Call", emphasized selectedCall
                      yield "Target", targetName
                      yield "State", stateValue
                      yield
                          "Session",
                          (call
                           |> Option.map _.session
                           |> Option.orElseWith (fun () -> ClientState.selectedSession state |> Option.map _.session)
                           |> optionalValue (attention "Unavailable"))
                      match approvalLabel with
                      | Some label -> yield "Approval", emphasized label
                      | None -> () ])

            yield (renderSectionHeader frame "Details")

            let facts =
                [ match
                      call
                      |> Option.bind _.arguments
                      |> Option.orElseWith (fun () -> retained |> List.tryPick _.arguments)
                  with
                  | Some arguments -> yield "Arguments: " + arguments
                  | None -> ()
                  match call |> Option.bind _.problem with
                  | Some problem -> yield "Problem: " + problem
                  | None -> ()
                  yield "Result: " + (call |> Option.bind _.result |> Option.defaultValue "Unavailable") ]

            let retainedText =
                retained
                |> List.map (fun item -> item.label + " · " + item.state.key + "\n" + item.text)

            yield (display ReaderSlot.Call "Call" (String.concat "\n" (facts @ retainedText)))

            if call.IsNone && retained.IsEmpty then
                yield (text "Waiting for task details.")

            if unknown then
                yield (text "The task outcome is unknown. Tell the agent what you observed or ask it to check again.")

            yield renderMenuHint frame "↑↓ scroll · Esc back"
        }
