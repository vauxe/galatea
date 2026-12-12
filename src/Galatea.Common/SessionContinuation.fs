namespace Galatea.App.Common

open Galatea.Protocol

module internal SessionContinuation =
    let matchesContinuationDirectory workdir path =
        HostFilePath.resolveRealPath path = Ok workdir

    let verifyContinuation workdir candidate =
        candidate
        |> Option.filter (fun (detail: SessionDetail) ->
            detail.parent.IsNone
            && detail.root = detail.session
            && detail.group_id.IsNone
            && detail.state <> SessionRunState.Closed
            && (WorkspaceSnapshot.directory detail.workspace
                |> Option.exists (matchesContinuationDirectory workdir)))
        |> ResultWorkflow.ofOption ("The selected Session is no longer open and eligible in " + workdir + ".")
