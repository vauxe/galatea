module internal Galatea.App.ClientViewTestFixture

open System
open System.Collections.Generic
open System.IO
open Expecto
open Galatea.App
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let apply event state =
    ClientTransition.update 0L event state |> fst

let act action = apply (ClientEvent.Act action)

let clock now state =
    ClientTransition.update now ClientEvent.Tick state |> fst

let note notification =
    apply (ClientEvent.Received notification)

let spansText spans =
    spans |> List.map (fun (span: Span) -> span.Text) |> String.concat ""

let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

let session =
    {
        group_id = None
        session = "s"
        selector = "s"
        title = Some "Test"
        preview = ""
        parent = None
        root = "s"
        profile = None
        workspace = WorkspaceSnapshot.Dir("/project", SnapshotAccess.ReadWrite)
        revision = 0L
        instance = "host"
        head = None
        state = SessionRunState.Idle
        stepping = false
        todos = None
        question = None
        binding =
            {
                provider = Some "custom-provider"
                model = "Custom/Model-ID"
                reasoning_effort = Some "high"
                tools = []
                permission_mode = SessionPermissionMode.Auto
            }
        budget_limit = None
        tokens_charged = 12000L
        context =
            {
                estimated_tokens = Some 18000L
                window_tokens = 100000L
            }
    }

let ready () =
    ClientState.create "/project" "s"
    |> note (ServerFrame.Event(HostEvent.Session session))

let typeText text state =
    act (ClientAction.SetEditor(ClientState.composerKey state, TextEditor text)) state

let running () =
    ready ()
    |> clock 1000L
    |> note (
        ServerFrame.Event(
            HostEvent.Session
                { session with
                    state = SessionRunState.Running
                    stepping = true
                }
        )
    )

let drawArranged theme view focused hover width height tree =
    let buffer = CellBuffer(width, height)

    UiDraw.draw theme view focused (HashSet<Arranged>(HashIdentity.Reference)) hover Style.Default buffer tree
    |> ignore

    buffer

let renderClient palette width height dispatch avatar state =
    TerminalClientView.render
        {
            columns = width
            lines = height
            palette = palette
            pulse = 0
            dispatch = dispatch


            terminalLink = None
            nextCompanionDisplay = fun display -> display.Next
            nextCompanionCharacter = None
            renderAvatar =
                if avatar then
                    Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None))
                else
                    None
        }
        state

let drawElement palette width height view focus element =
    let bounds =
        {
            X = 0
            Y = 0
            Width = width
            Height = height
        }

    let arranged = UiLayout.arrange view focus element bounds bounds

    drawArranged (TerminalTheme.theme palette) (UiPrepare.update view arranged) focus ValueNone width height arranged,
    arranged


let drawClient palette width height dispatch avatar (state: ClientSnapshot) =
    let terminal = state.interaction.terminal

    renderClient palette width height dispatch avatar state
    |> drawElement palette width height terminal.View terminal.FocusedKey

let screen (buffer: CellBuffer, tree) =
    Array.init buffer.Height buffer.RowText |> String.concat "\n", tree

let renderWith dispatch width height avatar (state: ClientSnapshot) =
    let state = ClientPresentation.present (Set.singleton state.selected) None state

    let state =
        if avatar then
            { state with
                interaction =
                    { state.interaction with
                        avatar = Some(AvatarInteraction.initial)
                    }
            }
        else
            state

    renderClient palette width height dispatch avatar state
    |> drawElement palette width height UiViewState.Empty state.interaction.terminal.FocusedKey

let render width height avatar state =
    renderWith ignore width height avatar state

let configured (node: Arranged) =
    let focus =
        { new IFocusControl with
            member _.FocusNext() = ()
            member _.FocusPrevious() = ()
            member _.FocusVertical _ = ()
            member _.FocusHorizontal _ = ()
            member _.Focus _ = ()
        }

    let bindings = Bindings(focus, node.Bounds)

    for configure in node.Element.Configure do
        configure bindings

    bindings

let bounds key arranged =
    UiLayout.tryFind (fun node -> node.Element.Key = key) arranged
    |> Option.map _.Bounds
    |> Option.defaultWith (fun () -> failtestf "Missing control %s" key)

let textEntry text =
    {
        id = "body"
        kind = TranscriptKind.AssistantMessage
        summary = TranscriptSummary.plain ""
        text = text
        readFailed = false
        state = ItemState.Streaming
        complete = false
        expanded = true
    }

let editTool change (item: ClientItem) =
    match item.body with
    | ClientItemBody.Tool tool ->
        { item with
            body = ClientItemBody.Tool(change tool)
        }
    | _ -> failtest "Expected a tool item"

let withToolSummary summary =
    editTool (fun tool -> { tool with summary = summary })

let withToolDiff diff =
    editTool (fun tool -> { tool with diff = diff })

let tool id name subject =
    ((ClientConversations.item id ItemKind.Tool name "output" ClientItemSource.Local ItemState.Complete)
     |> editTool (fun tool ->
         { tool with
             identity = ToolIdentity.ofName name
         })
     |> withToolSummary (
         Some
             {
                 action = name
                 subject = Some subject
                 outcome = None
             }
     ))
