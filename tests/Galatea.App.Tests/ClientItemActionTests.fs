module Galatea.App.ClientItemActionTests

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.Protocol
open Galatea.App.TerminalInteractionTests
open Galatea.Tui
open Galatea.Terminal

let private item id kind text availability =
    { id = id
      kind = kind
      label = "Agent"
      tool = None
      textContent = ClientText.ofString text
      source = ClientItemSource.Record 1L
      state = ItemState.Complete
      call = None
      turn = None

      record = Some(RecordId.create ("record:" + id))
      arguments = None
      summary = None
      parts = []
      availability = availability
      partCount = None
      fullText = Map.empty
      contentSlices = Map.empty
      metadata = None }

let private waitUntil (presentation: TestPresentation) (cancellation: CancellationToken) description condition =
    task {
        while not (condition ()) do
            if cancellation.IsCancellationRequested then
                failtestf "Timed out waiting for %s. Screen: %s" description presentation.Screen

            do! Task.Delay(20, cancellation)

        return ()
    }

let private focusActions (presentation: TestPresentation) cancellation =
    task {
        let focused () =
            presentation.FocusedNode
            |> Option.exists (fun node -> node.MetricName = "item:list")

        let mutable observations = 0

        while not (focused ()) && observations < 12 do
            presentation.Push "\t"
            do! Task.Delay(30, cancellation)
            observations <- observations + 1

        return Expect.isTrue (focused ()) "the item action list is keyboard reachable"
    }

let private withItemMenu source selected contextText code check =
    task {
        let initial = ClientState.create "/project" "draft"
        let conversation = ClientState.conversation initial |> ConversationItems.put source

        let conversation =
            { conversation with
                session = Some "session" }

        let panel =
            { saveOnClose = true
              view = PanelViewState.Empty
              viewIdentity = 0L
              owner = "draft"
              state = PanelState.create PanelKind.Item |> PanelState.withData (None)
              request = None
              notice = None }

        let model =
            { ConversationPanelState.empty with
                item =
                    { ItemInspectionState.empty with
                        itemId = source.id
                        text = contextText
                        fromSelection = selected
                        codeBlock = code } }

        let mutable state =
            { initial with
                conversations = initial.conversations.Add("draft", conversation)
                activePanel = Some 1L
                viewSequence = 1L
                panels = initial.panels.Add(1L, panel)
                panelStates = initial.panelStates.Add("draft", model) }

        let gate = obj ()
        let current () = lock gate (fun () -> state)
        let seen = ConcurrentQueue<ClientAction>()
        let effects = ConcurrentQueue<ClientEffect>()
        let mutable invalidate = ignore

        let dispatch action =
            seen.Enqueue action

            lock gate (fun () ->
                let next, emitted = ClientTransition.update 100 24 (ClientEvent.Act action) state
                state <- next

                for effect in emitted do
                    effects.Enqueue effect)

            invalidate ()

        let panels =
            TerminalPanels
                { target = "draft"
                  current = current
                  dispatch = dispatch
                  palette = (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
                  openLink = ignore
                  reconnect = ignore
                  revealResult = ignore }

        let presentation = TestPresentation(80, 18)
        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

        let app, running =
            startView
                presentation
                (fun () ->
                    let snapshot = current ()

                    if snapshot.panel.IsSome then
                        panels.Render(snapshot)
                    else
                        Ui.empty)
                cancellation.Token

        invalidate <- app.Invalidate

        use _viewLifetime =
            { new IAsyncDisposable with
                member _.DisposeAsync() = ValueTask(stopView app running :> Task) }

        try
            do! presentation.WaitFor("Add to message", cancellation.Token)
            return! check presentation seen effects current cancellation.Token
        finally
            ()
    }

let private activateAction (presentation: TestPresentation) cancellation index =
    task {
        do! focusActions presentation cancellation

        for _ in 1..index do
            presentation.Push "\u001b[B"

        return presentation.Push "\r"
    }

let private copied effects =
    effects
    |> Seq.choose (function
        | ClientEffect.Copy text -> Some text
        | _ -> None)
    |> Seq.toArray

let tests =
    testList
        "item actions"
        [ testList
              "integration"
              [ testCaseTask "withdraw uses retained input identity and requires it"
                <| fun () ->
                    task {
                        for identity in [ Some "raw:input:record"; None ] do
                            let source =
                                { item "input:display:input:slot" ItemKind.User "pending" None with
                                    state = ItemState.Pending
                                    record = identity |> Option.map RecordId.create }

                            do!
                                withItemMenu source false "pending" None (fun presentation _ effects _ cancellation ->
                                    task {
                                        Expect.equal
                                            (presentation.Screen.Contains "Withdraw pending message")
                                            identity.IsSome
                                            "display ids never create authority to withdraw"

                                        match identity with
                                        | None -> return ()
                                        | Some expected ->
                                            do! activateAction presentation cancellation 1

                                            let withdrawal () =
                                                effects.ToArray()
                                                |> Array.tryPick (function
                                                    | ClientEffect.Send(Request.Control(_,
                                                                                        ControlRequest.WithdrawInput(session,
                                                                                                                     input))) ->
                                                        Some(session, input)
                                                    | _ -> None)

                                            do!
                                                waitUntil presentation cancellation "withdraw request" (fun () ->
                                                    (withdrawal ()).IsSome)


                                            return
                                                Expect.equal
                                                    (withdrawal ())
                                                    (Some("session", expected))
                                                    "raw identity is passed unchanged"
                                    })

                    }
                testCaseTask "historical message actions use retained identities for rewind and fork"
                <| fun () ->
                    task {
                        for fork in [ false; true ] do
                            let source =
                                { item "input:display" ItemKind.User "original prompt" None with
                                    record = Some(RecordId.create "retained-input")
                                    metadata =
                                        Some
                                            { ItemMetadata.empty with
                                                starts_turn = Some true } }

                            do!
                                withItemMenu
                                    source
                                    false
                                    "original prompt"
                                    None
                                    (fun presentation _ effects _ cancellation ->
                                        task {
                                            Expect.stringContains
                                                presentation.Screen
                                                "Rewind before this turn"
                                                "rewind is available"

                                            Expect.stringContains
                                                presentation.Screen
                                                "Fork before this turn"
                                                "fork is available"

                                            do! activateAction presentation cancellation (if fork then 2 else 1)


                                            let request () =
                                                effects.ToArray()
                                                |> Array.tryPick (function
                                                    | ClientEffect.Send(Request.Control(_, control)) ->
                                                        Some(Choice1Of2 control)
                                                    | ClientEffect.Send(Request.ReadHistory(_,
                                                                                            { session = session
                                                                                              view = HistoryReadView.InputDraft input })) ->
                                                        Some(Choice2Of2(session, input.value))
                                                    | _ -> None)

                                            do!
                                                waitUntil presentation cancellation "history selection" (fun () ->
                                                    (request ()).IsSome)


                                            match request () with
                                            | Some(Choice1Of2(ControlRequest.Fork(session, selector, Some input))) when
                                                fork
                                                ->
                                                Expect.equal session "session" "source Session"
                                                Expect.equal input "retained-input" "retained boundary"
                                                return Expect.isTrue (selector.StartsWith "fork-") "new selector"
                                            | Some(Choice2Of2(session, input)) when not fork ->
                                                return
                                                    Expect.equal
                                                        (session, input)
                                                        ("session", "retained-input")
                                                        "explicit rewind boundary"
                                            | actual -> return failtestf "Unexpected control: %A" actual
                                        })

                    }
                testCaseTask "complete message has one copy action that copies its source without opening details"
                <| fun () ->
                    task {
                        let source = "A **bold** retained answer"

                        do!
                            withItemMenu
                                (item "reply" ItemKind.Assistant source None)
                                false
                                source
                                None
                                (fun presentation seen effects current cancellation ->
                                    task {
                                        Expect.stringContains
                                            presentation.Screen
                                            "Copy message"
                                            "message copy is visible"

                                        Expect.stringContains
                                            presentation.Screen
                                            "Add to message"
                                            "reference action is visible"

                                        Expect.stringContains
                                            presentation.Screen
                                            "Details"
                                            "diagnostics remain reachable"

                                        Expect.isFalse
                                            (presentation.Screen.Contains(
                                                "Copy retained Markdown",
                                                StringComparison.Ordinal
                                            ))
                                            "the duplicate Markdown action is absent"

                                        Expect.isFalse
                                            (presentation.Screen.Contains(source, StringComparison.Ordinal))
                                            "the compact action menu does not repeat the message body"

                                        do! activateAction presentation cancellation 0

                                        do!
                                            waitUntil presentation cancellation "message source copy" (fun () ->
                                                effects.Count = 1)


                                        Expect.equal
                                            (copied (effects.ToArray()))
                                            [| source |]
                                            "copy uses retained message source"

                                        Expect.isNone (current ()).panel "copy closes the item menu"

                                        return
                                            Expect.isFalse
                                                (seen.ToArray()
                                                 |> Array.exists (function
                                                     | ClientAction.OpenPanel PanelKind.Diagnostics -> true
                                                     | _ -> false))
                                                "copy does not open diagnostics"
                                    })

                    }
                testCaseTask "selected text offers only selection actions and copies the selected range"
                <| fun () ->
                    task {
                        do!
                            withItemMenu
                                (item "reply" ItemKind.Assistant "whole message" None)
                                true
                                "selected words"
                                (Some "code without fences")
                                (fun presentation _ effects _ cancellation ->
                                    task {
                                        Expect.stringContains
                                            presentation.Screen
                                            "Copy selection"
                                            "selection copy is visible"

                                        Expect.stringContains
                                            presentation.Screen
                                            "Add to message"
                                            "selection can be attached"

                                        for hidden in [ "Copy message"; "Copy code"; "Details"; "Expand or collapse" ] do
                                            Expect.isFalse
                                                (presentation.Screen.Contains(hidden, StringComparison.Ordinal))
                                                (hidden + " is absent for a selection")

                                        do! activateAction presentation cancellation 0

                                        do!
                                            waitUntil presentation cancellation "selection copy" (fun () ->
                                                effects.Count = 1)


                                        return
                                            Expect.equal
                                                (copied (effects.ToArray()))
                                                [| "selected words" |]
                                                "selection stays scoped"
                                    })

                    }
                testCaseTask "chunked message requests complete retained text instead of copying its preview"
                <| fun () ->
                    task {
                        do!
                            withItemMenu
                                (item "reply" ItemKind.Assistant "bounded preview" (Some ContentAvailability.Chunked))
                                false
                                "bounded preview"
                                None
                                (fun presentation _ effects current cancellation ->
                                    task {
                                        do! activateAction presentation cancellation 0

                                        do!
                                            waitUntil presentation cancellation "record text request" (fun () ->
                                                effects.Count = 1)


                                        let sent =
                                            effects.ToArray()
                                            |> Array.tryPick (function
                                                | ClientEffect.Send(HistoryRequest(_, body)) -> Some body
                                                | _ -> None)

                                        Expect.isSome sent "copy requests a retained read"

                                        Expect.equal
                                            (ClientJson.text "view" sent.Value)
                                            "record_text"
                                            "read asks for exact text"

                                        Expect.equal
                                            (ClientJson.text "record" sent.Value)
                                            "record:reply"
                                            "read targets the message record"

                                        Expect.isEmpty (copied (effects.ToArray())) "preview is not copied"

                                        return
                                            Expect.isSome
                                                (current ()).pendingCopy
                                                "copy remains pending until the complete source arrives"
                                    })

                    }
                testCaseTask "code action copies literal content without Markdown fences"
                <| fun () ->
                    task {
                        let code = "let answer = 42\n"

                        do!
                            withItemMenu
                                (item "reply" ItemKind.Assistant ("```fsharp\n" + code + "```") None)
                                false
                                "rendered code"
                                (Some code)
                                (fun presentation _ effects _ cancellation ->
                                    task {
                                        Expect.stringContains presentation.Screen "Copy code" "code action is visible"
                                        do! activateAction presentation cancellation 1

                                        do!
                                            waitUntil presentation cancellation "literal code copy" (fun () ->
                                                effects.Count = 1)


                                        return
                                            Expect.equal (copied (effects.ToArray())) [| code |] "fences are excluded"
                                    })

                    }
                testCaseTask "tool actions distinguish displayed output from disclosure and diagnostics"
                <| fun () ->
                    task {
                        do!
                            withItemMenu
                                (item "tool" ItemKind.Tool "retained raw output" None)
                                false
                                "displayed output"
                                None
                                (fun presentation seen effects _ cancellation ->
                                    task {
                                        Expect.stringContains
                                            presentation.Screen
                                            "Copy displayed output"
                                            "copy scope is named"

                                        Expect.stringContains
                                            presentation.Screen
                                            "Expand or collapse"
                                            "tool disclosure is visible"

                                        Expect.stringContains
                                            presentation.Screen
                                            "Details"
                                            "tool diagnostics are visible"

                                        do! activateAction presentation cancellation 0

                                        do!
                                            waitUntil presentation cancellation "displayed output copy" (fun () ->
                                                effects.Count = 1)


                                        Expect.equal
                                            (copied (effects.ToArray()))
                                            [| "displayed output" |]
                                            "tool copy uses the displayed projection"

                                        return
                                            Expect.isFalse
                                                (seen.ToArray()
                                                 |> Array.exists (function
                                                     | ClientAction.ToggleDetails _
                                                     | ClientAction.OpenPanel PanelKind.Diagnostics -> true
                                                     | _ -> false))
                                                "copy does not disclose or inspect the tool"
                                    })

                    } ] ]
