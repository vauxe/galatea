namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type SessionDeletion =
    | Confirm of session: string * force: bool
    | ForceSubtree of session: string

[<RequireQualifiedAccess>]
type RoomTemplate =
    | Roleplay
    | Roundtable
    | Blank

[<RequireQualifiedAccess>]
type WorkspaceRowId =
    | Room of string
    | Session of string
    | NewRoom of RoomTemplate
    | MoreSessions of string

[<RequireQualifiedAccess>]
type WorkspaceStart =
    | Relevant
    | Rooms
    | Sessions

type WorkspaceModel =
    { filter: TextEditor
      page: (string * SessionPage) option
      expandedSessions: Set<string>
      focusedRow: WorkspaceRowId option
      workspaceStart: WorkspaceStart
      attentionOnly: bool
      deletion: SessionDeletion option }

    static member Empty =
        { filter = EmptyEditor.value
          page = None
          expandedSessions = Set.empty
          focusedRow = None
          workspaceStart = WorkspaceStart.Relevant
          attentionOnly = false
          deletion = None }

module WorkspaceModel =
    let listKey = "workspace:list"
    let cancelKey = "workspace:button:detail:cancel-delete"

    let query (model: WorkspaceModel) =
        { SessionsQuery.empty with
            include_ended = true
            attention_only = model.attentionOnly
            query = Some(model.filter.Text.Trim()) }

    let cursor pending (model: WorkspaceModel) =
        match model.page with
        | Some(query, page) when not pending && query = model.filter.Text.Trim() -> page.cursor
        | _ -> None

    let accept (query: SessionsQuery) (page: SessionPage) (browser: WorkspaceModel) =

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
            | Some(WorkspaceRowId.MoreSessions selected), Some cursor when selected = cursor ->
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

                    Some(WorkspaceRowId.Session id), Set.union browser.expandedSessions (ancestors id Set.empty)
                | None -> page.cursor |> Option.map WorkspaceRowId.MoreSessions, browser.expandedSessions
            | _ -> browser.focusedRow, browser.expandedSessions

        { browser with
            focusedRow = focusedRow
            expandedSessions = expanded
            page = Some(defaultArg query.query "", { page with entries = entries }) }

    let remove ids model =
        let keep id = not (Set.contains id ids)

        { model with
            page =
                model.page
                |> Option.map (fun (query, page) ->
                    query,
                    { page with
                        entries = List.filter (fun entry -> keep entry.snapshot.session) page.entries })
            expandedSessions = Set.difference model.expandedSessions ids
            deletion =
                model.deletion
                |> Option.filter (function
                    | SessionDeletion.Confirm(id, _)
                    | SessionDeletion.ForceSubtree id -> keep id) }
