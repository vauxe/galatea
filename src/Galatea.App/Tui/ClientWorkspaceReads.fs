namespace Galatea.Tui

open Galatea.Protocol
open Galatea.App.ResultWorkflow

/// Match workspace replies to their requests before they can change client state.
/// The host validates paths, limits, ranges, and capture provenance; the client
/// checks only what depends on its own state.
module internal ClientWorkspaceReads =
    /// A diff continuation extends the page this client already holds.
    let private continueDiff (pending: PendingRequest) action (page: WorkspaceText) (state: ClientSnapshot) =
        match action with
        | WorkspaceAction.GitDiff(_, _, offset, _, _) when offset > 0L ->
            match
                ClientPanels.pending pending.target (Request.id pending.request) state
                |> Option.bind _.data
                |> Option.bind ClientPanelData.workspaceText
            with
            | Some previous when previous.version = page.version && previous.rangeEnd = page.rangeStart ->
                Ok
                    { page with
                        rangeStart = previous.rangeStart
                        text = Some(defaultArg previous.text "" + defaultArg page.text "") }
            | _ -> Error "Diff continuation has no matching first page; refresh the diff."
        | _ -> Ok page

    /// A page continuation must extend a page that this client's panel still holds.
    let private continuePage (pending: PendingRequest) action reply (state: ClientSnapshot) =
        let panel = pending.view |> Option.bind state.panels.TryFind

        match action, reply with
        | WorkspaceAction.List(_, Some cursor, _, _), WorkspaceReply.List page ->
            check
                (panel
                 |> Option.bind (fun panel -> panel.tree.pages.TryFind page.path)
                 |> Option.exists (fun saved -> saved.cursor = Some cursor))
                "Directory continuation has no matching page; refresh the directory."
        | WorkspaceAction.GitStatus(_, Some cursor, _), WorkspaceReply.GitStatus page ->
            check
                (panel
                 |> Option.bind _.gitStatus
                 |> Option.exists (fun previous ->
                     previous.cursor = Some cursor && previous.source_version = page.source_version))
                "Git continuation has no matching page; refresh Changes."
        | _ -> Ok()

    let prepare event (state: ClientSnapshot) =
        match event with
        | ClientEvent.Received(Notification.Workspace(id, reply)) ->
            match state.pending.TryFind id with
            | Some({ request = Request.Workspace(_, request) } as pending) ->
                let matched =
                    result {
                        do!
                            check
                                (state.conversations.ContainsKey pending.target)
                                "Workspace response has no matching source."

                        do!
                            check
                                (WorkspaceAction.operation request.action = WorkspaceReply.operation reply)
                                "Workspace response has no matching operation."

                        match reply with
                        | WorkspaceReply.GitDiff(repository, page) ->
                            let! page = continueDiff pending request.action page state
                            return WorkspaceReply.GitDiff(repository, page)
                        | _ ->
                            do! continuePage pending request.action reply state
                            return reply
                    }

                match matched with
                | Ok reply -> ClientEvent.Received(Notification.Workspace(id, reply))
                | Error text ->
                    ClientEvent.Received(
                        Notification.Problem
                            { id = Some id
                              session = None
                              code = ProblemCode.InvalidRequest
                              text = text }
                    )
            | _ -> event
        | _ -> event
