namespace Galatea.Terminal

module internal UiFocus =
    let rec modalLayer (node: Arranged) =
        let nested = node.Children |> List.choose modalLayer |> List.tryLast

        match nested, node.Element.Node with
        | Some found, _ -> Some found
        | None, Layers layers ->
            List.zip layers node.Children
            |> List.filter (fun (layer, _) -> layer.Modal)
            |> List.tryLast
        | _ -> None

    let scopeOf root =
        let layer = modalLayer root |> Option.map snd |> Option.defaultValue root

        UiLayout.tryFind (fun node -> node.Element.FocusScope) layer
        |> Option.defaultValue layer

    let target key (targets: FocusTarget list) =
        targets |> List.tryFind (fun target -> target.Key = key)

    let region key root =
        UiLayout.path key root
        |> Option.bind (List.tryFindBack (fun node -> node.Element.Region <> ""))
        |> Option.map _.Element.Region

    let resolve (targets: FocusTarget list) (requested: FocusTarget option) fallback (state: UiInteractionState) =
        let key = requested |> Option.map _.Key |> Option.defaultValue state.FocusedKey

        let chosen =
            target key targets
            |> Option.orElseWith (fun () ->
                // A relabeled control keeps its place; otherwise the region chooses.
                targets
                |> List.tryFind (fun target ->
                    target.Region = state.FocusedRegion
                    && target.Bounds.X = state.FocusedBounds.X
                    && target.Bounds.Y = state.FocusedBounds.Y)
                |> Option.orElseWith (fun () -> fallback state.FocusedRegion targets)
                |> Option.orElseWith (fun () -> List.tryHead targets))

        match chosen with
        | Some target when
            target.Key <> state.FocusedKey
            || target.Region <> state.FocusedRegion
            || target.Bounds <> state.FocusedBounds
            ->
            { state with
                FocusedKey = target.Key
                FocusedRegion = target.Region
                FocusedBounds = target.Bounds
            }
        | None when key <> state.FocusedKey -> { state with FocusedKey = key }
        | _ -> state

    let private wrap index delta length =
        let next = (index + delta % length) % length
        if next < 0 then next + length else next

    let move direction (targets: FocusTarget list) (state: UiInteractionState) =
        match targets with
        | [] -> state
        | _ ->
            let length = targets.Length

            let next =
                match targets |> List.tryFindIndex (fun target -> target.Key = state.FocusedKey) with
                | Some index -> wrap index direction length
                | None -> if direction > 0 then 0 else length - 1

            { state with
                FocusedKey = targets[next].Key
            }

    let moveHorizontal delta targets (state: UiInteractionState) =
        match target state.FocusedKey targets with
        | Some current when delta <> 0 && current.Region <> "" ->
            let rowPeers =
                targets
                |> List.filter (fun target -> target.Region = current.Region && target.Bounds.Y = current.Bounds.Y)
                |> List.sortBy _.Bounds.X

            let length = rowPeers.Length

            if length > 1 then
                let index = rowPeers |> List.findIndex (fun target -> target.Key = current.Key)
                let next = wrap index delta length

                { state with
                    FocusedKey = rowPeers[next].Key
                }
            else
                state
        | _ -> state

    let moveVertical delta targets (state: UiInteractionState) =
        match target state.FocusedKey targets with
        | Some current when delta <> 0 && current.Region <> "" ->
            let candidates =
                targets
                |> List.filter (fun target ->
                    target.Region = current.Region
                    && (if delta < 0 then
                            target.Bounds.Y < current.Bounds.Y
                        else
                            target.Bounds.Y > current.Bounds.Y))

            let preferred =
                candidates |> List.filter (fun target -> not target.SkipVerticalNavigation)

            let pool =
                if delta > 0 && preferred.IsEmpty then
                    candidates
                else
                    preferred

            match pool with
            | [] -> state
            | _ ->
                let targetY =
                    if delta < 0 then
                        (pool |> List.maxBy _.Bounds.Y).Bounds.Y
                    else
                        (pool |> List.minBy _.Bounds.Y).Bounds.Y

                let chosen =
                    pool
                    |> List.filter (fun target -> target.Bounds.Y = targetY)
                    |> List.sortBy _.Bounds.X
                    |> List.minBy (fun candidate ->
                        if
                            current.Bounds.X >= candidate.Bounds.X
                            && current.Bounds.X < candidate.Bounds.Right
                        then
                            0
                        else
                            min
                                (abs (candidate.Bounds.X - current.Bounds.X))
                                (abs (candidate.Bounds.Right - current.Bounds.X)))

                { state with FocusedKey = chosen.Key }
        | _ -> state
