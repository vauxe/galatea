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
        expandedSessions: Set<string>
        focusedRow: HubRowId option
        hubStart: HubStart
        attentionOnly: bool
        confirmation: HubConfirmation option
    }

    static member Empty =
        {
            filter = EmptyEditor.value
            page = None
            expandedSessions = Set.empty
            focusedRow = None
            hubStart = HubStart.Relevant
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
            focusedRow = focusedRow
            expandedSessions = expanded
            page = Some(defaultArg query.query "", { page with entries = entries })
        }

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
