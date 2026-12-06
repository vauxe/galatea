namespace Galatea.Tui

open Galatea.Terminal
open Galatea.Protocol

[<NoComparison>]
type RenameState =
    {
        title: TextEditor
        original: string
    }

    member this.edited = this.title.Text <> this.original

[<RequireQualifiedAccess>]
[<NoComparison>]
type RenameMsg =
    | Edit of TextEditor
    | Submit
    | Copy of string
    | Dismiss

[<RequireQualifiedAccess>]
type CloseMsg = Confirm

[<RequireQualifiedAccess>]
type LeaveMsg = Leave of stopTasks: bool

[<RequireQualifiedAccess>]
type BtwMsg = Answer of string

type BtwState =
    {
        question: string
        answer: string option
    }

module internal Dialogs =
    let compact = PanelSurface.Dock(Some 7)

    let private presentation title hint body =
        {
            surface = compact
            header = PanelHeader.Title(title, "")
            body = body
            pinnedActions = []
            readers = Map.empty
            hint = hint
            bindShortcuts = ignore
        }

    let private button (context: PanelRenderContext<_>) key label message =
        Ui.button label (fun () -> context.dispatch message)
        |> Ui.key (context.scope.key key)
        |> Ui.bind TerminalKeys.configureControl

    module Rename =
        let init title =
            {
                title = TextEditor title
                original = title
            }

        let syncTitle title (state: RenameState) =
            if not state.edited && state.title.Text <> title then
                init title
            else
                state

        let focusCandidates = [ "title"; "rename" ]

        let update message state =
            match message with
            | RenameMsg.Edit editor ->
                {
                    title = editor
                    original = state.original
                },
                PanelOutcome.Stay
            | RenameMsg.Submit when not state.edited -> state, PanelOutcome.Route HostIntent.Dismiss
            | RenameMsg.Submit -> state, PanelOutcome.Route(HostIntent.RenameSession state.title.Text)
            | RenameMsg.Copy text -> state, PanelOutcome.Route(HostIntent.Copy text)
            | RenameMsg.Dismiss -> state, PanelOutcome.Route HostIntent.Dismiss

        let view (context: PanelRenderContext<RenameMsg>) session state =
            let submit () = context.dispatch RenameMsg.Submit
            let edit = RenameMsg.Edit >> context.dispatch
            let dismiss () = context.dispatch RenameMsg.Dismiss
            let editor = state.title

            let entry =
                Ui.editor
                    {
                        Editor = editor
                        OnChange = edit
                        Prompt = " ▸ "
                        PromptStyle = TerminalTheme.foreground context.palette.Accent
                        ShowPlaceholderWhenFocused = false
                        Placeholder = ""
                        Wrap = false
                        Multiline = false
                        MinimumRows = 1
                        MaximumRows = 1
                    }
                |> Ui.key (context.scope.key "title")
                |> Ui.fixedHeight 1
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureEditing
                        editor
                        edit
                        dismiss
                        (fun () -> edit (editor.DeleteForward()))
                        dismiss
                        bindings

                    TerminalKeys.configurePointerCopy (RenameMsg.Copy >> context.dispatch) bindings
                    TerminalKeys.configureEditorAccept submit bindings
                    bindings.Bind(KeyPress.Of Key.Up, fun () -> bindings.Focus.FocusVertical -1)
                    bindings.Bind(KeyPress.Of Key.Down, fun () -> bindings.Focus.FocusVertical 1))

            let width = context.width

            let labelWidth =
                if width < 40 then
                    max 1 (width / 3)
                else
                    min 28 (max 24 (width / 3))

            { presentation
                  "Rename"
                  "Enter rename"
                  [
                      Ui.spans
                          Clip
                          [
                              [
                                  TerminalTheme.fieldLabelSpan context.palette "Current Session: "
                                  Ui.span
                                      (DisplayText.sanitize true (Some '�') session)
                                      (TerminalTheme.foreground context.palette.Foreground)
                              ]
                          ]
                      Ui.horizontal
                          [
                              Ui.styled (TerminalTheme.fieldLabel context.palette) "Title"
                              |> Ui.fixedWidth labelWidth
                              entry |> TerminalTheme.inputWell context.palette |> Ui.fillWidth
                          ]
                      |> Ui.fixedHeight 1
                      if
                          int64 (System.Text.Encoding.UTF8.GetByteCount state.original) >
                              SessionDetail.maxTitleBytes - 4L
                      then
                          Ui.text
                              $"Showing up to {SessionDetail.maxTitleBytes} title bytes. Editing replaces the full title."
                      button context "rename" "Rename" RenameMsg.Submit
                  ] with
                bindShortcuts = fun bindings -> TerminalKeys.bind bindings "Ctrl+S" submit
            }

    module Close =
        let meta =
            { PanelMeta.standard with
                destructive = true
            }

        let focusCandidates = [ "confirm" ]

        let update CloseMsg.Confirm =
            PanelOutcome.Route HostIntent.CloseSession

        let view (context: PanelRenderContext<CloseMsg>) session =
            let labelWidth =
                min 36 (max 28 (context.width / 3)) |> min (max 1 (context.width - 12))

            presentation
                "Close session"
                "Enter confirm"
                [
                    Ui.horizontal
                        [
                            Ui.spans Clip [ [ TerminalTheme.fieldLabelSpan context.palette "  Session" ] ]
                            |> Ui.fixedWidth labelWidth
                            Ui.spans
                                Wrap
                                [
                                    [
                                        Ui.span
                                            (DisplayText.sanitize true (Some '�') session)
                                            (TerminalTheme.foreground context.palette.Accent)
                                    ]
                                ]
                            |> Ui.fillWidth
                        ]
                    Ui.spans
                        Wrap
                        [
                            [
                                TerminalTheme.secondary
                                    context.palette
                                    "Stops active work and child Sessions; conversation history stays saved."
                            ]
                        ]
                    button context "confirm" "Close Session" CloseMsg.Confirm
                ]

    module Leave =
        let meta =
            { PanelMeta.standard with
                destructive = true
            }

        let focusCandidates = [ "keep"; "stop" ]

        let update (LeaveMsg.Leave stop) =
            PanelOutcome.Route(HostIntent.Leave stop)

        let view (context: PanelRenderContext<LeaveMsg>) =
            presentation
                "Leave"
                "Enter confirm"
                [
                    Ui.wrapped "Background tasks are still running."
                    Ui.wrapped "Reattach later with galatea attach."
                    Ui.wrapped "Stopping tasks also stops the host and disconnects other windows."
                    Ui.flow
                        [
                            button context "keep" "Leave running" (LeaveMsg.Leave false)
                            button context "stop" "Stop tasks & exit" (LeaveMsg.Leave true)
                        ]
                ]

    module Btw =
        let surface = PanelSurface.Dock None
        let init question = { question = question; answer = None }
        let update (BtwMsg.Answer answer) (state: BtwState) = { state with answer = Some answer }
        let focusCandidates = [ "scroll" ]

        let view (state: BtwState) =
            { presentation
                  "Side question"
                  ""
                  [
                      yield Ui.wrapped (DisplayText.sanitize true None state.question)
                      for answer in Option.toList state.answer do
                          yield Ui.wrapped (DisplayText.sanitize true None answer)
                  ] with
                surface = surface
            }
