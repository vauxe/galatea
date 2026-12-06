namespace Galatea.Agent

open System
open System.Runtime.ExceptionServices
open System.Threading
open StoreSql
open StoreSessions

[<AutoOpen>]
module internal StoreFixture =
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
            let ids = id :: (store.Descendants id |> List.map _.id)

            match store.DeleteDirectories ids with
            | Ok() -> store.DeleteRows(id, DateTimeOffset.UnixEpoch)
            | Error failure ->
                ExceptionDispatchInfo.Throw failure
                raise failure
