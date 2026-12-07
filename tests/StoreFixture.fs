namespace Galatea.Agent

open System
open System.Threading
open StoreSql
open StoreSessions

[<AutoOpen>]
module internal StoreFixture =
    let listedSessions (store: Store) includeClosed session =
        let rows, _ =
            store.ListingPage(Set.empty, includeClosed, (fun _ -> true), session, None, None, None, 30)

        rows |> List.map (fun (summary, _, _) -> summary)

    let listedSession store (SessionId id) =
        listedSessions store true (Some id) |> List.exactlyOne

    type Store with
        member store.SeedAgentChild(settings, parent, origin, prompt, now, context, ?id, ?autoClose) =
            let child = defaultArg id (SessionId(newId ()))

            store.WithChildFork(
                parent,
                origin,
                context,
                CancellationToken.None,
                fun fork ->
                    store.CommitChildSession(
                        settings,
                        parent,
                        origin,
                        prompt,
                        defaultArg autoClose false,
                        now,
                        fork,
                        child
                    )
            )

        member store.UpdateSession(SessionId id as session, change: Session -> Session) =
            store.WriteTransaction(fun transaction ->
                match sessionIn transaction session with
                | None -> Ok None
                | Some current ->
                    let changed = change current

                    let next =
                        { changed with
                            settings = sessionSettings current.parent changed.settings
                        }

                    execute
                        transaction
                        "UPDATE sessions SET title = @title, settings = @settings, worktree_id=@worktree, workspace_path=@directory, workspace_access=@access, spent = @spent, budget = @budget, closed = @closed WHERE id = @id;"
                        (workspaceParameters next.settings.workspace
                         @ [
                             "@title", optional next.title
                             "@settings", box (StoreJson.encodeSettings next.settings)
                             "@spent", box (StoreJson.encodeUsage next.spent)
                             "@budget", optional next.budget
                             "@closed", box (if next.closed then 1L else 0L)
                             "@id", box id
                         ])
                    |> ignore

                    Ok(Some next))
            |> Result.defaultWith invalidOp

        member store.DeleteSeededSession id =
            let deleted = store.DeleteRows id
            store.ReclaimDeletedDirectories()
            deleted
