namespace Galatea.Agent

open System
open System.Threading
open StoreSql
open StoreSessions

[<AutoOpen>]
module internal StoreFixture =
    let listedSessions (store: Store) includeClosed =
        let rows, _ =
            store.ListingPage(Set.empty, includeClosed, (fun _ -> true), None, None, 100_000)

        rows |> List.map (fun (summary, _, _) -> summary)

    let listedSession store id =
        listedSessions store true
        |> List.find (fun (summary: SessionSummaryRecord) -> summary.session.id = id)

    type Store with
        /// Creates a Session. A child shares its parent's root; a missing parent is refused. A caller-chosen `id`
        /// names files, so it must be a plain, unused file name.
        member store.CreateSession
            (
                settings: Settings,
                lineage: SessionLineage,
                title: string option,
                now: DateTimeOffset,
                ?id: SessionId,
                ?budget: int64,
                ?activatedTools: Set<string>
            ) =
            store.WriteTransaction(fun transaction ->
                let inherited =
                    match lineage with
                    | SessionLineage.Child _ -> Set.empty
                    | SessionLineage.Root _ -> Set.intersect settings.tools (defaultArg activatedTools Set.empty)

                createSession transaction settings lineage title now id budget false inherited)

        /// Points the Session at an earlier message and can detach queued reports without deleting them.
        member store.MoveHead(session, head: MessageId option, ?detachQueued: MessageId list) =
            store.Write(fun transaction -> StoreMessages.moveHead transaction session head (defaultArg detachQueued []))

        /// The attached head-to-root path, including messages behind a Summary.
        member store.ActiveBranch(id: SessionId) =
            store.ReadTransaction(fun transaction -> StoreMessages.pathIn transaction id None true true)

        /// Every message of a Session with its sequence, attached or queued, in arrival order.
        member store.Log(id: SessionId) =
            store.ReadTransaction(fun transaction -> StoreMessages.logIn transaction id)

        member store.RegisterWorktree(wt: WorktreeRef, owner: SessionId option, now: DateTimeOffset) =
            store.WriteTransaction(fun transaction -> StoreWorktrees.register transaction wt owner now)

        member store.ListGroups() =
            store.ReadTransaction(fun transaction ->
                query transaction "SELECT id FROM groups ORDER BY updated_at DESC,id" [] (fun r ->
                    GroupId(r.GetString 0))
                |> List.choose (GroupRows.get transaction))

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
                        child,
                        TaskId(newId ())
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
                        """UPDATE sessions SET title=@title, settings=@settings, worktree_id=@worktree,
                                  workspace_path=@directory, workspace_access=@access, extra_dirs=@extraDirs,
                                  spent=@spent, budget=@budget, closed=@closed WHERE id=@id;"""
                        (workspaceParameters next.settings.workspace
                         @ [
                             "@title", optional next.title
                             "@settings", box (StoreJson.encodeSettings next.settings)
                             "@extraDirs", box (StoreJson.encodeExtraDirs next.settings.extraDirs)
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

    type Host with
        /// Admits an empty root Session through the host admission boundary; clients create roots with input.
        member host.CreateSession
            (
                store: Store,
                settings: Settings,
                ?title: string,
                ?id: SessionId,
                ?selector: string,
                ?budget: int64,
                ?activatedTools: Set<string>
            ) =
            host.Runtime.Admit(fun () ->
                store.CreateSession(
                    settings,
                    SessionLineage.Root selector,
                    title,
                    DateTimeOffset.UtcNow,
                    ?id = id,
                    ?budget = budget,
                    ?activatedTools = activatedTools
                ))

        member host.CreateGroup(id, title, members: GroupMemberEdit list) =
            host.CreatePreparedGroup(id, title, fun () -> members)

        member host.EditGroup(id, edit: GroupEdit) =
            host.EditPreparedGroup(id, fun () -> edit)

        /// Whether the Session's attached Group wake still owes its reply post.
        member host.IsGroupTurnActive(id) =
            host.Runtime.Run(fun () ->
                host.Runtime.GroupTurn id
                |> Option.exists (fun turn -> turn.post <> GroupTurnPost.Settled))
