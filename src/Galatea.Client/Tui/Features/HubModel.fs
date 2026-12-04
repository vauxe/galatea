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

type HubModel =
    {
        filter: TextEditor
        page: (string * SessionPage) option
        updates: Map<string, SessionListEntry>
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
            updates = Map.empty
            expandedSessions = Set.empty
            focusedRow = None
            hubStart = HubStart.Relevant
            refreshNeeded = false
            attentionOnly = false
            confirmation = None
        }

module HubModel =
    let listKey = "hub:list"
    let cancelKey = "hub:button:detail:cancel-delete"

    let query (model: HubModel) =
        { SessionsQuery.empty with
            include_ended = true
            attention_only = model.attentionOnly
            query = Some(model.filter.Text.Trim())
        }

    let cursor pending (model: HubModel) =
        match model.page with
        | Some(query, page) when not pending && query = model.filter.Text.Trim() -> page.cursor
        | _ -> None

    let current (row: SessionListEntry) (model: HubModel) =
        Map.tryFind row.snapshot.session model.updates |> Option.defaultValue row

    let private retainParents (entries: SessionListEntry list) (updates: Map<string, SessionListEntry>) =
        let parents = entries |> List.choose (fun row -> row.snapshot.parent) |> Set.ofList
        let listed = entries |> List.map _.snapshot.session |> Set.ofList

        updates
        |> Map.filter (fun id _ -> parents.Contains id && not (listed.Contains id))

    let beginQuery model =
        let page =
            model.page
            |> Option.map (fun (key, page) ->
                key,
                { page with
                    entries = page.entries |> List.map (fun row -> current row model)
                })

        { model with
            page = page
            updates =
                page
                |> Option.map (fun (_, p) -> retainParents p.entries model.updates)
                |> Option.defaultValue Map.empty
            refreshNeeded = false
        }

    let accept (query: SessionsQuery) (page: SessionPage) (browser: HubModel) =

        let previous =
            if query.cursor.IsSome then
                browser.page |> Option.map (snd >> _.entries) |> Option.defaultValue []
            else
                []

        let entries =
            previous @ page.entries
            |> List.rev
            |> List.distinctBy _.snapshot.session
            |> List.rev
            |> List.map (fun row -> current row browser)

        let focusedRow, expanded =
            match browser.focusedRow, query.cursor with
            | Some(HubRowId.MoreSessions selected), Some cursor when selected = cursor ->
                let existing = previous |> List.map _.snapshot.session |> Set.ofList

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
            updates = retainParents entries browser.updates
            focusedRow = focusedRow
            expandedSessions = expanded
            page = Some(defaultArg query.query "", { page with entries = entries })
        }

    let needsRefresh (entry: SessionListEntry) model =
        match model.page with
        | Some(query, page) ->
            query <> ""
            || (not model.attentionOnly || entry.priority = 0L)
               && not (
                   page.entries
                   |> List.exists (fun row -> row.snapshot.session = entry.snapshot.session)
               )
        | None -> true

    let updateSummary (entry: SessionListEntry) model =
        let model =
            { model with
                refreshNeeded = model.refreshNeeded || needsRefresh entry model
            }

        match model.page with
        | None -> model
        | Some(_, page) when
            page.entries
            |> List.exists (fun row ->
                row.snapshot.session = entry.snapshot.session
                || (current row model).snapshot.parent = Some entry.snapshot.session)
            ->
            { model with
                updates = Map.add entry.snapshot.session entry model.updates
            }
        | _ -> model

    let remove ids model =
        let keep id = not (Set.contains id ids)

        { model with
            page =
                model.page
                |> Option.map (fun (query, page) ->
                    query,
                    { page with
                        entries = List.filter (fun entry -> keep entry.snapshot.session) page.entries
                    })
            updates = model.updates |> Map.filter (fun key _ -> keep key)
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
