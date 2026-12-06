namespace Galatea.Tui

open Galatea.Terminal
open Galatea.Protocol

open PanelWidgets

module internal CallPanel =
    let view palette width height state panel dismiss dispatch (local: CallPanelState) =
        let selectedCall = local.callId
        let view = ClientState.conversation state

        let display =
            PanelWidgets.reader state panel palette width height dismiss dispatch selectedCall

        let grid = kvGrid palette width
        let section = sectionHeader palette width

        let call =
            view.session
            |> Option.bind (fun session -> ClientState.call session local.reference state)

        let resolvedCall = call |> Option.bind (fun call -> call.reference.callId)

        let retained =
            view.items
            |> Map.toList
            |> List.map snd
            |> List.filter (fun item ->
                item.call.IsSome
                && (item.call = local.reference.callId || item.call = resolvedCall))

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
                (grid
                    [
                        yield "Call", emphasized selectedCall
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
                        | None -> ()
                    ])

            yield (section "Details")

            let facts =
                [
                    match
                        call
                        |> Option.bind _.arguments
                        |> Option.orElseWith (fun () -> retained |> List.tryPick _.arguments)
                    with
                    | Some arguments -> yield "Arguments: " + arguments
                    | None -> ()
                    for facts in call |> Option.bind _.facts |> Option.toList do
                        for key, value in RecordProjection.factRows facts do
                            yield key + ": " + value
                    match call |> Option.bind _.problem with
                    | Some problem -> yield "Problem: " + problem
                    | None -> ()
                    yield "Result: " + (call |> Option.bind _.result |> Option.defaultValue "Unavailable")
                ]

            let retainedText =
                retained
                |> List.map (fun item -> item.label + " · " + item.state.key + "\n" + item.text)

            yield (display ReaderSlot.Call "Call" (String.concat "\n" (facts @ retainedText)))

            if call.IsNone && retained.IsEmpty then
                yield (text "Waiting for task details.")

            if unknown then
                yield (text "The task outcome is unknown. Tell the agent what you observed or ask it to check again.")

        }
        |> PanelWidgets.sheet "Tool call" "↑↓ scroll"
