namespace Galatea.Tui

open Galatea.Protocol

[<RequireQualifiedAccess>]
type DetailSource =
    | Read
    | Live

[<RequireQualifiedAccess>]
type SessionObservation =
    | Unseen
    | Cached of SessionDetail option
    | Current of DetailSource * SessionDetail

type SessionEntry =
    {
        parent: string option
        observation: SessionObservation
        listed: SessionListEntry option
    }

    static member Empty =
        {
            parent = None
            observation = SessionObservation.Unseen
            listed = None
        }

    member this.detail =
        match this.observation with
        | SessionObservation.Unseen -> None
        | SessionObservation.Cached detail -> detail
        | SessionObservation.Current(_, detail) -> Some detail

    member this.summary =
        this.listed
        |> Option.map _.snapshot
        |> Option.orElseWith (fun () -> this.detail |> Option.map SessionSummary.ofDetail)

type SessionIndex =
    {
        entries: Map<string, SessionEntry>
        detailedIds: Set<string>
    }

    static member Empty =
        {
            entries = Map.empty
            detailedIds = Set.empty
        }

    member this.entry id =
        this.entries.TryFind id |> Option.defaultValue SessionEntry.Empty

    member this.detail id = (this.entry id).detail

    member this.details = this.detailedIds |> Seq.choose this.detail

    member this.live id =
        match (this.entry id).observation with
        | SessionObservation.Current(DetailSource.Live, _) -> true
        | _ -> false

    member this.confirmed id =
        match (this.entry id).observation with
        | SessionObservation.Current _ -> true
        | _ -> false

    member this.row id = (this.entry id).listed

    member private this.store id entry =
        let entries = this.entries.Add(id, entry)

        match entry.parent with
        | Some parent when not (entries.ContainsKey parent) -> entries.Add(parent, SessionEntry.Empty)
        | _ -> entries

    member this.observe source (detail: SessionDetail) =
        let entry = this.entry detail.session

        let source =
            if source = DetailSource.Read && this.live detail.session then
                DetailSource.Live
            else
                source

        {
            detailedIds = this.detailedIds.Add detail.session
            entries =
                this.store
                    detail.session
                    ({ entry with
                        parent = detail.parent
                        observation = SessionObservation.Current(source, detail)
                    })
        }

    member this.list(row: SessionListEntry) =
        let id = row.snapshot.session

        { this with
            entries =
                this.store
                    id
                    ({ this.entry id with
                        parent = row.snapshot.parent
                        listed = Some row
                    })
        }

    member this.recordParents(rows: HostSessionStatus list) =
        let entries =
            (this.entries, rows)
            ||> List.fold (fun entries row ->
                match row.parent with
                | Some parent ->
                    entries
                    |> Map.change row.session (fun entry ->
                        Some
                            { defaultArg entry SessionEntry.Empty with
                                parent = Some parent
                            })
                | None -> entries)

        { this with entries = entries }

    member this.remove ids =
        {
            entries = Set.fold (fun (entries: Map<_, _>) id -> entries.Remove id) this.entries ids
            detailedIds = Set.difference this.detailedIds ids
        }

    member this.invalidate id =
        let entry = this.entry id

        match entry.observation with
        | SessionObservation.Current(_, detail) ->
            let cached =
                { entry with
                    observation = SessionObservation.Cached(Some detail)
                }

            { this with
                entries = this.entries.Add(id, cached)
            }
        | _ -> this

    member this.disconnect() =
        {
            detailedIds = this.detailedIds
            entries =
                this.entries
                |> Map.map (fun _ entry ->
                    { entry with
                        observation = SessionObservation.Cached entry.detail
                    })
        }
