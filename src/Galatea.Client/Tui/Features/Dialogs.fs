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
type RenameMsg = Edit of TextEditor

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

    let private button (scope: PanelKeyScope) key label activate =
        Ui.button label activate
        |> Ui.key (scope.key key)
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

        let update (RenameMsg.Edit editor) (state: RenameState) =
            {
                title = editor
                original = state.original
            }

        /// `submit` renames to the current title, or dismisses an unedited one.
        let view (context: PanelRenderContext<RenameMsg>) submit copy dismiss session state =
            let edit = RenameMsg.Edit >> context.dispatch
            let editor = state.title

            let entry =
                Ui.editor (Ui.lineInput context.palette " ▸ " editor edit)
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

                    TerminalKeys.configurePointerCopy copy bindings
                    TerminalKeys.configureEditorAccept submit bindings
                    bindings.Bind(KeyPress.Of Key.Up, fun () -> bindings.Focus.FocusVertical -1)
                    bindings.Bind(KeyPress.Of Key.Down, fun () -> bindings.Focus.FocusVertical 1))

            let labelWidth = min 10 (max 6 (context.width / 6))

            { presentation
                  "Rename"
                  "Enter rename"
                  [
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
                      button context.scope "rename" "Rename" submit
                  ] with
                header = PanelHeader.Title("Rename", session)
                bindShortcuts = fun bindings -> TerminalKeys.bind bindings "Ctrl+S" submit
            }

    module Close =
        let meta =
            { PanelMeta.standard with
                destructive = true
            }

        let focusCandidates = [ "confirm" ]

        let view (context: PanelRenderContext<'msg>) (confirm: 'msg) session =
            let labelWidth = min 12 (max 11 (context.width / 6))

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
                    button context.scope "confirm" "Close Session" (fun () -> context.dispatch confirm)
                ]

    module Leave =
        let meta =
            { PanelMeta.standard with
                destructive = true
            }

        let focusCandidates = [ "keep"; "stop" ]

        let view (context: PanelRenderContext<'msg>) (leave: bool -> 'msg) =
            presentation
                "Leave"
                "Enter confirm"
                [
                    Ui.wrapped
                        "Background tasks are running. Rejoin with galatea attach. Stopping tasks stops the host and disconnects other windows."
                    Ui.flow
                        [
                            button context.scope "keep" "Leave running" (fun () -> context.dispatch (leave false))
                            button context.scope "stop" "Stop tasks & exit" (fun () -> context.dispatch (leave true))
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
