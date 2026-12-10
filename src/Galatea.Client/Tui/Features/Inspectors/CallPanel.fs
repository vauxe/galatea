namespace Galatea.Tui

open Galatea.Terminal
open Galatea.Protocol

open PanelWidgets

module internal CallPanel =
    let view (frame: PanelRenderFrame) (local: CallPanelState) =
        let state = frame.state
        let selectedCall = local.callId
        let view = ClientState.conversation state
        let display = PanelWidgets.reader frame selectedCall
        let grid = kvGrid frame.palette frame.width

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

            if call.IsNone && retained.IsEmpty then
                yield PanelWidgets.note frame.palette "Waiting for task details."
            else
                let arguments =
                    call
                    |> Option.bind _.arguments
                    |> Option.orElseWith (fun () ->
                        retained
                        |> List.tryPick (fun item ->
                            item.fullText.TryFind RecordField.Arguments |> Option.orElse item.arguments))

                let details =
                    [
                        yield
                            ToolPresentation.detailText
                                arguments
                                (call |> Option.bind _.result)
                                (call |> Option.bind _.problem)
                                None
                        for facts in call |> Option.bind _.facts |> Option.toList do
                            yield
                                RecordProjection.factRows facts
                                |> List.map (fun (key, value) -> key + ": " + value)
                                |> String.concat "\n"
                        for item in retained do
                            yield item.label + " · " + item.state.key + "\n" + item.text
                    ]

                yield display ReaderSlot.Call "" (details |> List.filter ((<>) "") |> String.concat "\n\n")

            if unknown then
                yield
                    PanelWidgets.attentionNote
                        frame.palette
                        "The task outcome is unknown. Tell the agent what you observed or ask it to check again."

        }
        |> PanelWidgets.present (PanelHeader.Title("Tool call", "")) "↑↓ scroll" ignore
