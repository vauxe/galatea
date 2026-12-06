namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type HubConfirmation =
    | CloseSession of session: string
    | ApplyWorktree of session: string * worktreeId: string * targetDir: string
    | ReclaimWorktree of session: string * worktreeId: string
    | DeleteSession of session: string * force: bool
    | ForceSubtree of session: string

[<RequireQualifiedAccess>]
type HubRowId =
    | Group of string
    | Session of string
    | Presets
    | NewGroup
    | MoreSessions of string

[<RequireQualifiedAccess>]
type HubStart =
    | Relevant
    | Groups
    | Sessions

type HubPage =
    private
        {
            ordered: string list
            members: Set<string>
            next: string option
        }

    member this.ids = this.ordered
    member this.cursor = this.next
    member this.contains id = this.members.Contains id

    static member create ids cursor =
        {
            ordered = ids
            members = Set.ofList ids
            next = cursor
        }

[<NoComparison>]
type HubModel =
    {
        filter: TextEditor
        page: (string * HubPage) option
        changed: Set<string>
        expandedSessions: Set<string>
        focusedRow: HubRowId option
        hubStart: HubStart
        refreshNeeded: bool
        attentionOnly: bool
        confirmation: HubConfirmation option
    }

    static member Empty =
        {
            filter = EmptyEditor.value
            page = None
            changed = Set.empty
            expandedSessions = Set.empty
            focusedRow = None
            hubStart = HubStart.Relevant
            refreshNeeded = false
            attentionOnly = false
            confirmation = None
        }

module HubModel =
    let listKey = PanelList.Hub.terminalKey
    let cancelKey = "hub:button:detail:cancel-delete"

    let query (model: HubModel) =
        { SessionsQuery.empty with
            include_ended = true
            attention_only = model.attentionOnly
            query = Some(model.filter.Text.Trim())
        }
        |> SessionsQuery.normalize

    let cursor pending (model: HubModel) =
        match model.page with
        | Some(query, page) when not pending && query = model.filter.Text.Trim() -> page.cursor
        | _ -> None

    let beginQuery model =
        { model with
            changed = Set.empty
            refreshNeeded = false
        }

    let rows (index: SessionIndex) (model: HubModel) =
        model.page
        |> Option.map (snd >> _.ids >> List.choose index.row)
        |> Option.defaultValue []

    let orderedIds (entries: SessionListEntry list) =
        let order (item: SessionListEntry) =
            item.priority, -(item.last_activity), item.snapshot.session


        let known = entries |> List.map _.snapshot.session |> Set.ofList
        let children = entries |> List.groupBy _.snapshot.parent |> Map.ofList

        // Only roots have a family rank. Their reachable subtrees are disjoint.
        let rec family (item: SessionListEntry) =
            let priority, activity, _ = order item

            let children =
                children.TryFind(Some item.snapshot.session) |> Option.defaultValue []

            ((priority, activity), children)
            ||> List.fold (fun (priority, activity) child ->
                let p, a = family child
                min p priority, min a activity)

        entries
        |> List.sortBy (fun row ->
            if row.snapshot.parent |> Option.exists known.Contains then
                order row
            else
                let p, a = family row in p, a, row.snapshot.session)
        |> List.map _.snapshot.session

    let accept (query: SessionsQuery) (page: SessionPage) (index: SessionIndex) (browser: HubModel) =
        let previous =
            if query.cursor.IsSome then
                browser.page |> Option.map (snd >> _.ids) |> Option.defaultValue []
            else
                []

        let incoming = page.entries |> List.map _.snapshot.session
        let ids = previous @ incoming |> List.distinct
        let entries = ids |> List.choose index.row

        let focusedRow, expanded =
            match browser.focusedRow, query.cursor with
            | Some(HubRowId.MoreSessions selected), Some cursor when selected = cursor ->
                let existing = Set.ofList previous

                let firstNew =
                    page.entries
                    |> List.tryFind (fun entry -> not (existing.Contains entry.snapshot.session))

                match firstNew with
                | Some entry ->
                    let parents =
                        entries
                        |> List.map (fun row -> row.snapshot.session, row.snapshot.parent)
                        |> Map.ofList

                    let rec ancestors id seen =
                        match parents.TryFind id |> Option.flatten with
                        | Some parent when parents.ContainsKey parent && not (Set.contains parent seen) ->
                            ancestors parent (Set.add parent seen)
                        | _ -> seen

                    let id = entry.snapshot.session

                    Some(HubRowId.Session id), Set.union browser.expandedSessions (ancestors id Set.empty)
                | None -> page.cursor |> Option.map HubRowId.MoreSessions, browser.expandedSessions
            | _ -> browser.focusedRow, browser.expandedSessions

        { browser with
            changed = Set.empty
            focusedRow = focusedRow
            expandedSessions = expanded
            page = Some(defaultArg query.query "", HubPage.create (orderedIds entries) page.cursor)
        }

    let needsRefresh (entry: SessionListEntry) model =
        match model.page with
        | Some(query, page) ->
            query <> ""
            || (not model.attentionOnly || entry.priority = 0L)
               && not (page.contains entry.snapshot.session)
        | None -> true

    let updateSummary pending (entry: SessionListEntry) model =
        { model with
            changed =
                if pending then
                    model.changed.Add entry.snapshot.session
                else
                    model.changed
            refreshNeeded = model.refreshNeeded || needsRefresh entry model
        }

    let remove ids model =
        let keep id = not (Set.contains id ids)

        { model with
            page =
                model.page
                |> Option.map (fun (query, page) -> query, HubPage.create (List.filter keep page.ids) page.cursor)
            changed = Set.difference model.changed ids
            expandedSessions = Set.difference model.expandedSessions ids
            confirmation =
                model.confirmation
                |> Option.filter (function
                    | HubConfirmation.CloseSession id
                    | HubConfirmation.ApplyWorktree(id, _, _)
                    | HubConfirmation.DeleteSession(id, _)
                    | HubConfirmation.ReclaimWorktree(id, _)
                    | HubConfirmation.ForceSubtree id -> keep id)
        }
