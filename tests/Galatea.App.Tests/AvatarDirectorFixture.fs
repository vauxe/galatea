module internal Galatea.App.AvatarDirectorFixture

open Galatea.Tui
open Galatea.Avatar

[<NoComparison>]
type Observation =
    {
        snapshot: ClientSnapshot option
        input: Galatea.Avatar.DirectorInput option
    }

    member this.LastModelActivityAt =
        this.snapshot
        |> Option.bind _.director.lastModelActivityMs
        |> Option.map (fun ms -> float ms / 1000.)

    member this.HasError = this.snapshot |> Option.exists _.director.hasError

    member this.ModelActive =
        this.input
        |> Option.exists (fun input -> input.IsThinking || input.IsRunningTool || input.IsStreaming)

    member this.Connected =
        this.snapshot
        |> Option.exists (fun snapshot ->
            snapshot.connected
            && (match snapshot.director.connection with
                | DirectorConnection.AwaitingRefresh _ -> false
                | _ -> true))

    member this.Stepping =
        this.snapshot
        |> Option.exists (fun snapshot ->
            this.Connected
            && (snapshot.director.session
                |> Option.bind snapshot.sessions.detail
                |> Option.exists _.stepping))

    member this.Compacting =
        this.snapshot
        |> Option.exists (fun snapshot -> snapshot.director.compaction.IsSome)

let advance nowMs before (snapshot: ClientSnapshot) =
    let signals =
        AvatarDirectorBridge.advance nowMs (Option.map DirectorInput.project before) (DirectorInput.project snapshot)

    { snapshot with director = signals }

let initial = { snapshot = None; input = None }

let observe now clickRevision inactivitySeconds sleepSeconds snapshot previous =
    let snapshot =
        { snapshot with
            director =
                previous.snapshot
                |> Option.map _.director
                |> Option.defaultValue DirectorSignals.empty
        }

    let committed = advance (int64 (now * 1000.)) previous.snapshot snapshot

    let input =
        AvatarDirectorBridge.observe
            (int64 (now * 1000.))
            now
            clickRevision
            inactivitySeconds
            sleepSeconds
            (DirectorInput.project committed)

    input,
    {
        snapshot = Some committed
        input = Some input
    }

let step input previous current director =
    let identity observation =
        observation.snapshot
        |> Option.map (fun snapshot -> snapshot.active, snapshot.director.session)

    AvatarDirector.step
        input
        (if identity previous <> identity current then
             AvatarDirector.initial
         else
             director)

open System
open System.Runtime.CompilerServices

let private scenarios = ConditionalWeakTable<obj, ClientSnapshot option ref>()

let private prepareScenario owner snapshot =
    let previous = scenarios.GetValue(owner, fun _ -> ref None)

    let snapshot =
        { snapshot with
            director =
                previous.Value
                |> Option.map _.director
                |> Option.defaultValue DirectorSignals.empty
        }

    let next = advance Environment.TickCount64 previous.Value snapshot

    previous.Value <- Some next
    next

type CompanionView with
    member this.RenderBackdropReadyAsync(width, height, avatar, dispatch, palette) =
        task {
            this.RenderBackdrop(width, height, avatar, dispatch, palette) |> ignore
            do! this.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 10.)
            return this.RenderBackdrop(width, height, avatar, dispatch, palette)
        }

    member this.PublishScenario(width, height, avatar, snapshot) =
        this.Publish(width, height, avatar, prepareScenario this snapshot, TerminalTheme.avatarPalette)

type AvatarView with
    member this.PublishScenario(width, height, avatar, snapshot, ?palette, ?scrimsFollow) =
        this.Publish(
            width,
            height,
            avatar,
            prepareScenario this snapshot,
            ?palette = palette,
            ?scrimsFollow = scrimsFollow
        )
