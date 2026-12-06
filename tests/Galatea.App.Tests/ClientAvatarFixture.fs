module internal Galatea.App.ClientAvatarFixture

open Galatea.App.AvatarDirectorFixture
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App.ImageFixture
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

let ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%O" error

let act action state =
    ClientTransition.update 0L (ClientEvent.Act action) state |> fst

let receive notification state =
    ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

let observe now state tracker =
    AvatarDirectorFixture.observe now 0 0. 30. state tracker

let palette = TerminalTheme.avatarPalette

let interaction = AvatarInteraction.initial

let session stepping =
    {
        group_id = None
        revision = 0L
        instance = "fixture"
        session = "main"
        selector = "main"
        title = None
        preview = ""
        parent = None
        root = "main"
        profile = None
        workspace = WorkspaceSnapshot.Dir("/tmp", SnapshotAccess.ReadWrite)
        head = None
        state =
            if stepping then
                SessionRunState.Running
            else
                SessionRunState.Idle
        stepping = stepping
        todos = None
        question = None
        binding =
            {
                provider = Some "test"
                model = "deepseek-reasoner"
                reasoning_effort = None
                tools = []
                permission_mode = SessionPermissionMode.Auto
            }
        budget_limit = None
        tokens_charged = 0L
        context =
            {
                estimated_tokens = Some 0L
                window_tokens = 1000L
            }
    }

let state stepping =
    let initial = ClientState.create "/tmp" "main"
    let current = session stepping

    { initial with
        connection = ConnectionState.Connected
        sessions = QueryResponseFixtures.cached [ "main", current ]
        conversations =
            initial.conversations.Add("main", ((initial.conversations["main"]) |> ConversationState.bind "main"))
    }

let item id kind status text tool =
    ({
        id = id
        label = id
        textContent = ClientText.ofString text
        source = ClientItemSource.Local
        state = status
        call = None
        turn = None
        record = None
        parts = []
        availability = None
        partCount = None
        fullText = Map.empty
        body = ClientItemBody.create kind text
     }
     |> fun item ->
         match item.body, tool with
         | ClientItemBody.Tool body, Some name ->
             { item with
                 body =
                     ClientItemBody.Tool
                         { body with
                             identity = ToolIdentity.ofName name
                         }
             }
         | _ -> item)

let withItems (items: ClientItem list) (snapshot: ClientSnapshot) =
    ClientConversations.change
        "main"
        (fun view ->
            { view with
                timeline =
                    List.fold
                        (fun timeline item -> ConversationTimeline.put item timeline)
                        ConversationTimeline.Empty
                        items
            })
        snapshot

let settle (snapshot: ClientSnapshot) =
    { snapshot with
        sessions = snapshot.sessions.observe DetailSource.Read (session false)
    }

let waitFor label condition =
    task {
        let timer = Stopwatch.StartNew()

        while not (condition ()) do
            if timer.Elapsed.TotalSeconds > 5. then
                failtestf "Timed out: %s" label

            do! Task.Delay 10
    }

type Packs(?installed: bool) =
    let root = TestPaths.temporaryPath "m5b-"
    let companions = Path.Combine(root, "companions")

    let add id color =
        let directory = Path.Combine(companions, id)
        Directory.CreateDirectory directory |> ignore
        let bitmap = RgbaBitmap(32, 48)
        fillRect bitmap (RectF(8.f, 2.f, 28.f, 48.f)) color
        let bytes = png bitmap
        File.WriteAllBytes(Path.Combine(directory, "pose.png"), bytes)
        File.WriteAllBytes(Path.Combine(directory, "proud.png"), bytes)
        File.WriteAllText(Path.Combine(directory, "LICENSE.txt"), "Synthetic test art. MIT.")

        let json =
            """{"schema_version":1,"id":"ID","display_name":"Fixture","author":"Test","license":"MIT","license_file":"LICENSE.txt","model_match":["ID"],"canvas":{"width":32,"height":48},"face_rect":{"x":8,"y":4,"width":16,"height":12,"rotation_deg":0},"poses":{"natural":"pose.png","proud":"proud.png","doze":"pose.png"}}"""

        File.WriteAllText(Path.Combine(directory, "pack.json"), json.Replace("ID", id))

    do
        Directory.CreateDirectory companions |> ignore

        if defaultArg installed true then
            add "deepseek" Colors.coral
            add "claude" Colors.coral

    member _.Root = root
    member _.Directory = companions

    member _.Add(id, ?color) = add id (defaultArg color Colors.coral)

    member _.Preferences = Path.Combine(root, "tui.json")

    interface IDisposable with
        member _.Dispose() = Directory.Delete(root, true)

let companionState model =
    let snapshot = state false

    let detail = session false

    let detail =
        { detail with
            binding = { detail.binding with model = model }
        }

    { snapshot with
        sessions = snapshot.sessions.observe DetailSource.Read detail
    }

let selectCompanion mode (snapshot: ClientSnapshot) =
    { snapshot with
        preferences =
            { snapshot.preferences with
                companion =
                    { snapshot.preferences.companion with
                        Mode = mode
                    }
            }
    }

let renderAsync (view: CompanionScenario) avatar snapshot width height =
    view.PublishScenario(width, height, avatar, snapshot)
    view.RenderBackdropReadyAsync(width, height, avatar, ignore, palette)

let draw width height element =
    let bounds =
        { Rect.Empty with
            Width = width
            Height = height
        }

    let layout = UiLayout.arrange UiViewState.Empty "" element bounds bounds
    let cells = CellBuffer(width, height)

    let theme = TerminalTheme.theme palette
    let path = System.Collections.Generic.HashSet<Arranged>(HashIdentity.Reference)

    UiDraw.draw theme UiViewState.Empty "" path ValueNone theme.Text cells layout
    |> ignore

    cells

let expectPlaceholder width height element =
    let cells = draw width height (Option.get element)
    let struct (struct (r, g, b), _) = TerminalTheme.stageColors palette

    for x, y in [ 0, 0; width / 2, height / 2; width - 1, height - 1 ] do
        Expect.equal cells[x, y].Text " " "placeholder is blank"
        Expect.equal cells[x, y].Style.Background (Rgb(r, g, b)) "placeholder uses the stage background"

let changeRevision (packs: Packs) id =
    let manifest = Path.Combine(packs.Directory, id, "pack.json")
    File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("Fixture", "Updated fixture"))

let elementBindings (element: Element) =
    let focus =
        { new IFocusControl with
            member _.FocusNext() = ()
            member _.FocusPrevious() = ()
            member _.FocusVertical _ = ()
            member _.FocusHorizontal _ = ()
            member _.Focus _ = ()
        }

    let bindings = Bindings(focus)
    element.Configure |> List.iter (fun configure -> configure bindings)
    bindings

let click column row bounds (bindings: Bindings) =
    bindings.Click.Value
        {
            Column = column
            Row = row
            LocalColumn = column - bounds.X
            LocalRow = row - bounds.Y
            Bounds = bounds
            Button = Left
            Modifiers = Modifiers.None
            ClickCount = 1
        }

type Renderer(?settledFrames: SemaphoreSlim, ?firstFrameRelease: Task) =
    let requests = ConcurrentQueue<FrameRequest>()
    let mutable disposals = 0
    let mutable lateRequests = 0
    member _.Requests = requests.ToArray()
    member _.Disposals = Volatile.Read(&disposals)
    member _.LateRequests = Volatile.Read(&lateRequests)

    interface IAvatarRenderer with
        member _.Description = "synthetic"
        member _.IsSoftware = false
        member _.ModelHeight = 10.f
        member _.Pan(_, _, _, _, scene) = scene

        member _.Render(request, token) =
            task {
                if Volatile.Read(&disposals) > 0 then
                    Interlocked.Increment(&lateRequests) |> ignore

                requests.Enqueue request

                match firstFrameRelease with
                | Some release when requests.Count = 1 -> do! release.WaitAsync token
                | _ -> ()

                match settledFrames with
                | Some gate when request.IsSettledSleep -> do! gate.WaitAsync token
                | _ -> ()

                let frame = new CellFrame(request.Columns, request.Rows)

                for i in 0 .. request.Columns * request.Rows - 1 do
                    let offset = i * 5
                    frame.Buffer[offset] <- 0x20u
                    frame.Buffer[offset + 1] <- 0u
                    frame.Buffer[offset + 2] <- 0u
                    frame.Buffer[offset + 3] <- 0u
                    frame.Buffer[offset + 4] <- 0u

                return RenderedViewport.Frame frame
            }

        member this.CloseAsync _ =
            task { (this :> IDisposable).Dispose() }

    interface IDisposable with
        member _.Dispose() =
            Interlocked.Increment(&disposals) |> ignore

let switchTo target stepping (snapshot: ClientSnapshot) =
    let current =
        { session stepping with
            session = target
            root = target
        }

    { snapshot with
        active = ActiveSurface.Session target
        sessions = snapshot.sessions.observe DetailSource.Read (current)
        conversations =
            snapshot.conversations.Add(
                target,
                { snapshot.conversations["main"] with
                    timeline = ConversationTimeline.Empty
                }
            )
    }
