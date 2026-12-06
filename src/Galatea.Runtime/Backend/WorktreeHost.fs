namespace Galatea.App.Backend

open System
open System.Collections.Concurrent
open System.ComponentModel
open System.Diagnostics
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module internal WorktreeHost =
    let root data =
        result {
            let! data = HostFilePath.resolveRealPath data
            let data = Path.TrimEndingDirectorySeparator data
            let parent = Directory.GetParent data

            let path =
                match Option.ofObj parent with
                | Some directory when not (isNull directory.Parent) ->
                    Path.Combine(directory.FullName, Path.GetFileName data + "-worktrees")
                | _ ->
                    let hash =
                        Encoding.UTF8.GetBytes data |> SHA256.HashData |> Convert.ToHexStringLower

                    Path.Combine(Path.GetTempPath(), "galatea-worktrees-" + hash)

            let! actual = HostFilePath.resolveRealPath path

            do!
                check
                    (HostFilePath.samePath actual path
                     && not (HostFilePath.within data actual || HostFilePath.within actual data))
                    "The managed worktree root must be separate from Galatea data and free of links."

            return actual
        }

    let private capture (reader: StreamReader) ct =
        task {
            let text = StringBuilder()
            let buffer = Array.zeroCreate<char> 4096
            let mutable reading = true
            let mutable truncated = false

            while reading do
                let! n = reader.ReadAsync(buffer.AsMemory(), ct)
                reading <- n > 0
                let retained = min n (16384 - text.Length)
                truncated <- truncated || n > retained
                text.Append(buffer, 0, retained) |> ignore

            return text.ToString().TrimEnd('\r', '\n'), truncated
        }

    let private capturePatch (stream: Stream) (file: string) ct =
        task {
            // Close the pipe even if the temporary file fails, so the Git child can exit.
            use stream = stream
            use output = File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)
            let limit = 16L * 1024L * 1024L
            let buffer = Array.zeroCreate<byte> 65536
            let mutable overflow = false
            let mutable reading = true

            while reading && not overflow do
                let! count = stream.ReadAsync(buffer.AsMemory(), ct)
                reading <- count > 0
                overflow <- overflow || output.Length + int64 count > limit

                if reading && not overflow then
                    do! output.WriteAsync(buffer.AsMemory(0, count), ct)

            return "", overflow
        }

    let private runGit directory acceptEmpty index patch arguments (ct: CancellationToken) =
        task {
            let info =
                ProcessStartInfo(
                    "git",
                    WorkingDirectory = directory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                )

            for key in info.Environment.Keys |> Seq.toArray do
                if
                    key <> "PATH"
                    && key <> "LANG"
                    && not (key.StartsWith("LC_", StringComparison.Ordinal))
                then
                    info.Environment.Remove key |> ignore

            info.Environment["GIT_CONFIG_NOSYSTEM"] <- "1"
            info.Environment["GIT_CONFIG_GLOBAL"] <- "/dev/null"
            info.Environment["GIT_TERMINAL_PROMPT"] <- "0"
            info.Environment["GIT_ASKPASS"] <- "/usr/bin/false"

            index |> Option.iter (fun path -> info.Environment["GIT_INDEX_FILE"] <- path)

            for setting in
                [
                    "core.hooksPath=/dev/null"
                    "core.fsmonitor=false"
                    "core.sshCommand=/usr/bin/false"
                    "protocol.ext.allow=never"
                    "core.pager=cat"
                    "diff.external="
                    "filter.lfs.clean="
                    "filter.lfs.smudge="
                    "filter.lfs.process="
                ] do
                info.ArgumentList.Add "-c"
                info.ArgumentList.Add setting

            for arg in [ "--no-optional-locks"; "--no-pager" ] @ arguments do
                info.ArgumentList.Add arg

            try
                ct.ThrowIfCancellationRequested()
                use child = new Process(StartInfo = info)

                if not (child.Start()) then
                    raise (IOException "Could not start Git.")

                use _stop =
                    ct.Register(fun () ->
                        try
                            child.Kill(true)
                        with
                        | :? InvalidOperationException when child.HasExited -> ()
                        | :? Win32Exception -> ())

                let output =
                    match patch with
                    | Some file -> capturePatch child.StandardOutput.BaseStream file ct
                    | None -> capture child.StandardOutput ct

                let errors = capture child.StandardError ct

                let finished =
                    Task.WhenAll(child.WaitForExitAsync(), output :> Task, errors :> Task)

                try
                    do! finished.WaitAsync ct
                with
                // boundary: Git cancellation must wait for the process and pipes before releasing its files.
                | _ when ct.IsCancellationRequested ->
                    do!
                        finished
                            .WaitAsync(ResourceCleanup.timeout)
                            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing)

                    finished.ContinueWith(
                        (fun (work: Task) -> work.Exception |> ignore),
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted
                        ||| TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    )
                    |> ignore

                    ct.ThrowIfCancellationRequested()

                let out, truncated = output.Result
                let err, _ = errors.Result
                ct.ThrowIfCancellationRequested()

                return
                    if patch.IsSome && truncated then
                        Error "Worktree patch exceeds the 16 MiB apply limit."
                    elif acceptEmpty && truncated then
                        Error "Git filter configuration exceeds the inspection limit."
                    elif child.ExitCode = 0 then
                        Ok out
                    elif acceptEmpty && child.ExitCode = 1 && err = "" then
                        Ok ""
                    else
                        Error("Git: " + err)
            with
            | :? Win32Exception
            | :? IOException
            | :? UnauthorizedAccessException as error -> return Error error.Message
        }

    let private git directory arguments ct =
        runGit directory false None None arguments ct

    let gitCommonDir directory ct =
        task {
            let! result =
                git directory [ "rev-parse"; "--path-format=absolute"; "--git-common-dir" ] ct

            return result |> Result.bind HostFilePath.resolveRealPath |> Result.toOption
        }

    let private filterOverrides directory ct =
        task {
            let! keys =
                runGit
                    directory
                    true
                    None
                    None
                    [
                        "config"
                        "--includes"
                        "--null"
                        "--name-only"
                        "--get-regexp"
                        @"^filter\..*\.(clean|smudge|process)$"
                    ]
                    ct

            match keys with
            | Error reason -> return Error reason
            | Ok keys ->
                let keys =
                    keys.Split(char 0, StringSplitOptions.RemoveEmptyEntries) |> Array.distinct
                // Git splits -c assignments at the first equals sign.
                if keys |> Array.exists (fun key -> key.Contains '=') then
                    return Error "Git filter name cannot be overridden safely."
                else
                    let settings =
                        [
                            for key in keys do
                                yield key + "="
                                yield key.Substring(0, key.LastIndexOf('.') + 1) + "required=false"
                        ]

                    let overrides =
                        settings |> List.distinct |> List.collect (fun setting -> [ "-c"; setting ])

                    return Ok overrides
        }

    let private filteredGitOutput directory index patch arguments ct =
        task {
            match! filterOverrides directory ct with
            | Ok overrides -> return! runGit directory false index patch (overrides @ arguments) ct
            | Error reason -> return Error reason
        }

    let private filteredGit directory arguments ct =
        filteredGitOutput directory None None arguments ct

    let private forget (store: Store) id =
        store.MarkUnclaimedWorktreeForReclaim(id, DateTimeOffset.UtcNow)
        |> Result.bind (fun () -> check (store.RemoveReclaimedWorktree id) "Worktree registration changed.")

    let ownedPath data (wt: WorktreeRef) =
        result {
            let! root = root data
            let! path = HostFilePath.resolveRealPath wt.path

            do!
                check
                    (HostFilePath.samePath (Path.GetDirectoryName path |> Option.ofObj |> Option.defaultValue "") root
                     && HostFilePath.samePath path wt.path
                     && Path.GetFileName path = wt.id)
                    "Invalid managed worktree location."

            return path
        }

    let private foreignRepository =
        "Managed worktree belongs to a different Git repository."

    let private pointer path =
        BoundedIO.readDirectFile 16384 "Git worktree pointer" path
        |> Encoding.UTF8.GetString
        |> fun text -> text.TrimEnd('\r', '\n')

    let private verifyCheckoutRepo (wt: WorktreeRef) path ct =
        task {
            let! common =
                git path [ "rev-parse"; "--path-format=absolute"; "--git-common-dir" ] ct

            let expected =
                if Directory.Exists wt.repoRoot then
                    HostFilePath.resolveRealPath wt.repoRoot
                else
                    HostFilePath.fullPath wt.repoRoot

            let matches =
                match common |> Result.bind HostFilePath.resolveRealPath, expected with
                | Ok actual, Ok expected -> HostFilePath.samePath actual expected
                | Error _, Ok expected when not (Directory.Exists wt.repoRoot) ->
                    BoundedIO.tryFile (fun () ->
                        let reference = pointer (Path.Combine(path, ".git"))

                        reference.StartsWith("gitdir: ", StringComparison.Ordinal)
                        && (HostFilePath.fullPathFrom path (reference.Substring(8))
                            |> Result.exists (fun target ->
                                not (HostFilePath.samePath expected target)
                                && HostFilePath.within expected target)))
                    |> Result.defaultValue false
                | _ -> false

            return check matches foreignRepository
        }

    let private adminEntry common path =
        BoundedIO.tryFile (fun () ->
            let entries = Path.Combine(common, "worktrees")
            let target = Path.Combine(path, ".git")

            if HostFilePath.isLink entries then
                raise (IOException "The Git worktree administration directory is a symbolic link.")

            if Directory.Exists entries then
                Directory.EnumerateDirectories entries
                |> Seq.tryFind (fun entry ->
                    let gitdir = Path.Combine(entry, "gitdir")

                    not (HostFilePath.isLink entry)
                    && File.Exists gitdir
                    && HostFilePath.samePath (Path.GetFullPath(pointer gitdir, entry)) target)
            else
                None)
        |> Result.mapError _.Message

    let private removeCheckout data (wt: WorktreeRef) ct =
        task {
            match ownedPath data wt with
            | Error reason -> return Error reason
            | Ok path when Directory.Exists path ->
                match! verifyCheckoutRepo wt path ct with
                | Error reason -> return Error reason
                | Ok() when Directory.Exists wt.repoRoot ->
                    let! removed =
                        git wt.repoRoot [ "--git-dir"; wt.repoRoot; "worktree"; "remove"; "--force"; path ] ct

                    return Result.map ignore removed
                | Ok() ->
                    return
                        BoundedIO.tryFile (fun () -> Directory.Delete(path, true))
                        |> Result.mapError _.Message
            | Ok path ->
                return
                    adminEntry wt.repoRoot path
                    |> Result.bind (fun entry ->
                        BoundedIO.tryFile (fun () -> entry |> Option.iter (fun dir -> Directory.Delete(dir, true)))
                        |> Result.mapError _.Message)
        }

    let acquireWorktree data (store: Store) (maxActive: int option) (_: SessionId) repo ct =
        task {
            match! git repo [ "rev-parse"; "--show-toplevel" ] ct with
            | Error reason -> return Error("A Git working tree is required. " + reason)
            | Ok repo ->
                let! common = git repo [ "rev-parse"; "--git-common-dir" ] ct
                let! head = git repo [ "rev-parse"; "--verify"; "HEAD^{commit}" ] ct

                match common, head with
                | Error reason, _
                | _, Error reason -> return Error reason
                | Ok common, Ok commit ->
                    let registered =
                        result {
                            let! folder = root data
                            let! commonDir = HostFilePath.resolveRealPath (Path.GetFullPath(common, repo))
                            let id = Guid.NewGuid().ToString("N")

                            let wt =
                                {
                                    id = id
                                    path = Path.Combine(folder, id)
                                    repoRoot = commonDir
                                    baseCommit = commit
                                }

                            do!
                                check
                                    (not (HostFilePath.within repo wt.path))
                                    "Managed worktrees must be outside the source repository."

                            Directory.CreateDirectory(
                                folder,
                                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                            )
                            |> ignore

                            do!
                                check
                                    (not (Path.Exists wt.path) && isNull (FileInfo(wt.path).LinkTarget))
                                    "The managed worktree path already exists."

                            do! store.ReserveWorktree(wt, DateTimeOffset.UtcNow, ?maxActive = maxActive)
                            return wt
                        }

                    match registered with
                    | Error reason -> return Error reason
                    | Ok wt ->
                        let mutable activated = false

                        let rollback () =
                            task {
                                if not activated then
                                    let! removed = removeCheckout data wt CancellationToken.None

                                    removed
                                    |> Result.bind (fun () -> forget store wt.id)
                                    |> Result.defaultWith (fun reason -> raise (IOException reason))
                            }

                        use _checkout =
                            { new IAsyncDisposable with
                                member _.DisposeAsync() = ValueTask(rollback ())
                            }

                        match!
                            filteredGit repo [ "worktree"; "add"; "--no-checkout"; "--detach"; wt.path; commit ] ct
                        with
                        | Error reason -> return Error reason
                        | Ok _ ->
                            // Conditional Git configuration can differ inside the newly registered checkout.
                            match! filteredGit wt.path [ "read-tree"; "--reset"; "-u"; "HEAD" ] ct with
                            | Error reason -> return Error reason
                            | Ok _ ->
                                let result = store.ActivateWorktree(wt.id, DateTimeOffset.UtcNow)
                                activated <- Result.isOk result
                                return Result.map (fun () -> wt) result
        }

    let private checkoutStatus path ignored ct =
        filteredGit
            path
            ([ "status"; "--porcelain"; "--untracked-files=normal" ]
             @ (if ignored then [ "--ignored=matching" ] else []))
            ct

    let private checkoutHead path ct =
        filteredGit path [ "rev-parse"; "--verify"; "HEAD^{commit}" ] ct

    let private cleanTarget target ct =
        task {
            match! checkoutStatus target false ct with
            | Ok "" -> return Ok()
            | Ok _ ->
                return
                    Error "Target repository has uncommitted changes. Commit or stash them before applying a worktree."
            | Error reason -> return Error reason
        }

    // Different sealed worktrees can apply concurrently to the same repository checkout.
    let private applyingTargets =
        ConcurrentDictionary<string, byte>(StringComparer.FromComparison Galatea.HostPaths.comparison)

    let private applyPatch (wt: WorktreeRef) target patch ct =
        task {
            if not (applyingTargets.TryAdd(target, 0uy)) then
                return Error "Another worktree is being applied to the target repository."
            else
                try
                    match! cleanTarget target ct with
                    | Error reason -> return Error reason
                    | Ok() ->
                        match! filterOverrides target ct with
                        | Error reason -> return Error reason
                        | Ok overrides ->
                            let apply options cancellation =
                                git
                                    target
                                    (overrides
                                     @ [
                                         "-c"
                                         "core.autocrlf=false"
                                         "-c"
                                         "apply.ignoreWhitespace=no"
                                         "apply"
                                         "--whitespace=nowarn"
                                     ]
                                     @ options
                                     @ [ patch ])
                                    cancellation

                            match! apply [ "--check" ] ct with
                            | Error diagnostic ->
                                match! checkoutHead target ct with
                                | Ok head when head <> wt.baseCommit ->
                                    return
                                        Error
                                            $"Worktree base %s{wt.baseCommit} differs from target HEAD %s{head}. %s{diagnostic} Merge manually from %s{wt.path}."
                                | _ -> return Error diagnostic
                            | Ok _ ->
                                ct.ThrowIfCancellationRequested()
                                return! apply [] CancellationToken.None
                finally
                    applyingTargets.TryRemove target |> ignore
        }

    let private applyChanges (wt: WorktreeRef) path target ct =
        task {
            let temp = Directory.CreateTempSubdirectory("galatea-apply-")
            let index = Path.Combine(temp.FullName, "index")
            let patch = Path.Combine(temp.FullName, "changes.patch")

            let staged output args =
                filteredGitOutput path (Some index) output ([ "-c"; "core.autocrlf=false" ] @ args) ct

            let diff options =
                [
                    "-c"
                    "diff.noprefix=false"
                    "-c"
                    "diff.mnemonicPrefix=false"
                    "diff"
                    "--ignore-submodules=none"
                    "--no-ext-diff"
                    "--no-textconv"
                    "--no-color"
                ]
                @ options
                @ [ "--cached"; wt.baseCommit; "--" ]

            let prepareIndex () =
                task {
                    match! git path [ "rev-parse"; "--git-path"; "index" ] ct with
                    | Error reason -> return Error reason
                    | Ok realIndex ->
                        let source = Path.GetFullPath(realIndex, path)

                        if File.Exists source then
                            File.Copy(source, index)
                            return Ok ""
                        else
                            return! staged None [ "read-tree"; "HEAD" ]
                }

            let checkModes name =
                task {
                    // Raw mode records can exceed the diagnostic output limit.
                    let raw = Path.Combine(temp.FullName, name)

                    match! staged (Some raw) (diff [ "--raw"; "--no-renames" ]) with
                    | Error reason -> return Error reason
                    | Ok _ when
                        File.ReadLines raw
                        |> Seq.exists (fun line ->
                            line.StartsWith(":160000 ", StringComparison.Ordinal)
                            || line.IndexOf(" 160000 ", StringComparison.Ordinal) = 7)
                        ->
                        return
                            Error(
                                "Worktree contains submodule commit changes that cannot be applied safely as a working-tree patch. Inspect or merge the sealed worktree manually at "
                                + path
                                + "."
                            )
                    | Ok _ -> return Ok()
                }

            let stageChanges () =
                task {
                    match! prepareIndex () with
                    | Error reason -> return Error reason
                    | Ok _ ->
                        // add --all can erase a staged gitlink when its checkout is absent.
                        match! checkModes "staged-modes" with
                        | Error reason -> return Error reason
                        | Ok() ->
                            match! staged None [ "add"; "--all" ] with
                            | Error reason -> return Error reason
                            | Ok _ -> return! checkModes "working-modes"
                }

            try
                match! stageChanges () with
                | Error reason -> return Error reason
                | Ok() ->
                    match! staged (Some patch) (diff [ "--binary"; "-U3"; "--src-prefix=a/"; "--dst-prefix=b/" ]) with
                    | Error reason -> return Error reason
                    | Ok _ when FileInfo(patch).Length = 0L -> return Error "No non-ignored changes to apply."
                    | Ok _ ->
                        match! staged None (diff [ "--stat" ]) with
                        | Error reason -> return Error reason
                        | Ok stat ->
                            let! applied = applyPatch wt target patch ct
                            return applied |> Result.map (fun _ -> stat)
            finally
                temp.Delete true
        }

    let applyWorktree data (wt: WorktreeRef) (targetDir: string) (ct: CancellationToken) =
        task {
            let paths =
                result {
                    let! path = ownedPath data wt
                    do! check (Directory.Exists path) "Managed worktree checkout is missing."
                    let pointer = Path.Combine(path, ".git")
                    do! check (File.Exists pointer && not (HostFilePath.isLink pointer)) foreignRepository
                    let! target = HostFilePath.resolveRealPath targetDir
                    let! full = HostFilePath.fullPath targetDir

                    do!
                        check
                            (Directory.Exists target
                             && HostFilePath.samePath target (Path.TrimEndingDirectorySeparator full))
                            "Target must be an existing directory without symbolic links."

                    let! managedRoot = root data

                    do!
                        check
                            (not (HostFilePath.within managedRoot target))
                            "Cannot apply a worktree into a host-managed worktree directory."

                    return path, target
                }

            match paths with
            | Error reason -> return Error reason
            | Ok(path, target) ->
                match! verifyCheckoutRepo wt path ct with
                | Error reason -> return Error reason
                | Ok() ->
                    let! common =
                        git target [ "rev-parse"; "--path-format=absolute"; "--git-common-dir" ] ct

                    match common |> Result.bind HostFilePath.resolveRealPath with
                    | Error reason -> return Error reason
                    | Ok repo when not (HostFilePath.samePath repo wt.repoRoot) -> return Error foreignRepository
                    | Ok _ ->
                        // Git apply from a subdirectory silently skips patches outside that directory.
                        match! git target [ "rev-parse"; "--show-toplevel" ] ct with
                        | Error reason -> return Error reason
                        | Ok top when not (HostFilePath.samePath target top) ->
                            return Error "Target must be the root of a Git working tree."
                        | Ok _ ->
                            match! cleanTarget target ct with
                            | Error reason -> return Error reason
                            | Ok() ->
                                try
                                    return! applyChanges wt path target ct
                                with
                                | :? IOException
                                | :? UnauthorizedAccessException as error -> return Error error.Message
        }

    let sealWorktree data (wt: WorktreeRef) ct =
        task {
            match ownedPath data wt with
            | Error reason -> return Error reason
            | Ok path when not (Directory.Exists path) -> return Ok { diffSummary = None; clean = false }
            | Ok path ->
                match! verifyCheckoutRepo wt path ct with
                | Error reason -> return Error reason
                | Ok() ->
                    let! head = checkoutHead path ct
                    let! status = checkoutStatus path false ct
                    let! statusAll = checkoutStatus path true ct

                    let! diff =
                        filteredGit path [ "diff"; "--no-ext-diff"; "--no-textconv"; "--stat"; wt.baseCommit; "--" ] ct

                    return
                        result {
                            let! head = head
                            let! status = status
                            let! statusAll = statusAll
                            let! diff = diff

                            match [ status; diff ] |> List.filter ((<>) "") with
                            | [] when head = wt.baseCommit && statusAll = "" ->
                                return { diffSummary = None; clean = true }
                            | changes ->
                                let summary =
                                    if changes.IsEmpty && statusAll <> "" then
                                        statusAll
                                    elif changes.IsEmpty then
                                        $"HEAD %s{head} (base %s{wt.baseCommit})"
                                    else
                                        String.concat "\n" changes

                                return
                                    {
                                        diffSummary = Some(UnicodeText.prefixUtf8Bytes 16384L summary)
                                        clean = false
                                    }
                        }
        }

    let private containedInSource repo head ct =
        task {
            // Older records point to the source checkout instead of its common Git directory.
            match! filteredGit repo [ "rev-parse"; "--path-format=absolute"; "--git-common-dir" ] ct with
            | Error _ -> return false
            | Ok common ->
                let source args =
                    filteredGit common ([ "--git-dir"; common ] @ args) ct

                match! source [ "branch"; "--contains"; head ] with
                | Ok branches when branches <> "" -> return true
                | _ ->
                    let! ancestor = source [ "merge-base"; "--is-ancestor"; head; "HEAD" ]
                    return Result.isOk ancestor
        }

    let private inspectMissing (wt: WorktreeRecord) path ct =
        task {
            match adminEntry wt.repoRoot path with
            | Ok None -> return WorktreeStatus.Missing, None
            | Error _ -> return WorktreeStatus.Unmerged, None
            | Ok(Some entry) when
                Path.Exists(Path.Combine(entry, "locked"))
                || HostFilePath.isLink (Path.Combine(entry, "locked"))
                ->
                return WorktreeStatus.Dirty, None
            | Ok(Some entry) ->
                match BoundedIO.tryFile (fun () -> pointer (Path.Combine(entry, "HEAD"))) with
                | Error _ -> return WorktreeStatus.Unmerged, None
                | Ok head ->
                    let revision =
                        if head.StartsWith("ref: ", StringComparison.Ordinal) then
                            head.Substring(5)
                        else
                            head

                    let! commit =
                        git
                            wt.repoRoot
                            [
                                "--git-dir"
                                wt.repoRoot
                                "rev-parse"
                                "--verify"
                                "--end-of-options"
                                revision + "^{commit}"
                            ]
                            ct

                    match commit with
                    | Error _ -> return WorktreeStatus.Unmerged, None
                    | Ok commit when commit = wt.baseCommit -> return WorktreeStatus.Missing, Some 0
                    | Ok commit ->
                        let! merged = containedInSource wt.repoRoot commit ct

                        let! count =
                            git wt.repoRoot [ "rev-list"; "--count"; wt.baseCommit + ".." + commit ] ct

                        let ahead =
                            count
                            |> Result.toOption
                            |> Option.bind (fun n ->
                                match Int32.TryParse(n, CultureInfo.InvariantCulture) with
                                | true, value -> Some value
                                | _ -> None)

                        return
                            (if merged then
                                 WorktreeStatus.Missing
                             else
                                 WorktreeStatus.Unmerged),
                            ahead
        }

    let inspectWorktree data (wt: WorktreeRecord) (ct: CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()

            if wt.state = WorktreeState.Reclaimed then
                return WorktreeStatus.Reclaimed, None
            else
                match ownedPath data wt.reference with
                | Error _ -> return WorktreeStatus.Foreign, None
                | Ok path when not (Directory.Exists path) ->
                    if wt.state = WorktreeState.Creating then
                        return WorktreeStatus.Creating, None
                    else
                        return! inspectMissing wt path ct
                | Ok path ->
                    match! verifyCheckoutRepo wt.reference path ct with
                    | Error _ -> return WorktreeStatus.Foreign, None
                    | Ok() when wt.state = WorktreeState.Creating -> return WorktreeStatus.Creating, None
                    | Ok() ->
                        try
                            let! count = filteredGit path [ "rev-list"; "--count"; wt.baseCommit + "..HEAD" ] ct

                            let ahead =
                                match count with
                                | Ok text ->
                                    match Int32.TryParse(text, CultureInfo.InvariantCulture) with
                                    | true, value -> Some value
                                    | _ -> None
                                | Error _ -> None

                            if wt.state = WorktreeState.Active then
                                return WorktreeStatus.Active, ahead
                            else
                                let! status = checkoutStatus path true ct
                                let! head = checkoutHead path ct

                                match status, head with
                                | Ok "", Ok head when head = wt.baseCommit -> return WorktreeStatus.Clean, Some 0
                                | Ok "", Ok head ->
                                    let! merged = containedInSource wt.repoRoot head ct

                                    let status =
                                        if merged then
                                            WorktreeStatus.Merged
                                        else
                                            WorktreeStatus.Unmerged

                                    return status, ahead
                                | _ -> return WorktreeStatus.Dirty, ahead
                        with
                        | :? IOException
                        | :? UnauthorizedAccessException ->
                            let status =
                                if wt.state = WorktreeState.Active then
                                    WorktreeStatus.Active
                                else
                                    WorktreeStatus.Dirty

                            return status, None
        }

    let safeToPrune =
        function
        | WorktreeStatus.Clean
        | WorktreeStatus.Merged
        | WorktreeStatus.Missing -> true
        | _ -> false

    let verifyPrunable data row ct =
        task {
            let! status, _ = inspectWorktree data row ct
            return check (safeToPrune status) "Worktree is no longer safe to prune."
        }

    let reclaimWorktree data (wt: WorktreeRef) ct =
        match root data with
        | Error reason -> Task.FromResult(Error reason)
        | Ok root when not (HostFilePath.within root wt.path) -> Task.FromResult(Ok())
        | Ok _ -> removeCheckout data wt ct

    let discardUnclaimedAsync data (store: Store) (wt: WorktreeRef) =
        task {
            match
                store.MarkUnclaimedWorktreeForReclaim(wt.id, DateTimeOffset.UtcNow)
                |> Result.bind (fun () -> ownedPath data wt)
            with
            | Error reason -> return Error reason
            | Ok path ->
                let! clean =
                    if Directory.Exists path then
                        filteredGit
                            path
                            [ "status"; "--porcelain"; "--untracked-files=normal"; "--ignored=matching" ]
                            CancellationToken.None
                    else
                        Task.FromResult(Ok "")

                match clean with
                | Error reason -> return Error reason
                | Ok changes when changes <> "" -> return Error("Preserved modified unclaimed worktree: " + path)
                | Ok _ ->
                    let! removed = removeCheckout data wt CancellationToken.None

                    return
                        removed
                        |> Result.bind (fun () ->
                            check (store.RemoveReclaimedWorktree wt.id) "Worktree registration changed during cleanup.")
        }

    let private reconcileCreating store worktreeId (path: string) =
        let inspect () =
            let attributes =
                try
                    Some(File.GetAttributes path)
                with
                | :? FileNotFoundException
                | :? DirectoryNotFoundException -> None

            match attributes with
            | None -> forget store worktreeId |> Result.map (fun () -> None)
            | Some attrs when
                attrs.HasFlag FileAttributes.Directory
                && not (attrs.HasFlag FileAttributes.ReparsePoint)
                && Seq.isEmpty (Directory.EnumerateFileSystemEntries path)
                ->
                Directory.Delete path
                forget store worktreeId |> Result.map (fun () -> None)
            | _ -> Ok(Some("Preserved incomplete managed worktree: " + path))

        BoundedIO.tryFile inspect |> Result.mapError _.Message |> Result.bind id

    let reconcileStartup data (store: Store) (ct: CancellationToken) =
        task {
            root data |> Result.defaultWith invalidOp |> ignore
            let notices = ResizeArray<string>()

            let reconcileSealed (wt: WorktreeRecord) =
                task {
                    let marked =
                        if wt.state = WorktreeState.Active then
                            store.SealWorktree(wt.id, None, DateTimeOffset.UtcNow)
                        else
                            Ok()

                    match marked with
                    | Error reason -> return Error reason
                    | Ok() ->
                        match! sealWorktree data wt.reference ct with
                        | Error reason -> return Error reason
                        | Ok seal ->
                            match store.SealWorktree(wt.id, seal.diffSummary, DateTimeOffset.UtcNow) with
                            | Error reason -> return Error reason
                            | Ok() when not seal.clean -> return Ok seal
                            | Ok() ->
                                match store.TryBeginAutoReclaimWorktree(wt.id, DateTimeOffset.UtcNow) with
                                | Error reason -> return Error reason
                                | Ok false -> return Ok seal
                                | Ok true ->
                                    // Finish the physical removal and record it once reclamation is reserved.
                                    match! reclaimWorktree data wt.reference CancellationToken.None with
                                    | Error reason -> return Error reason
                                    | Ok() ->
                                        return
                                            store.MarkWorktreeReclaimed(wt.id, DateTimeOffset.UtcNow)
                                            |> Result.map (fun () -> seal)
                }

            for wt in store.ListWorktrees() do
                ct.ThrowIfCancellationRequested()

                if wt.state <> WorktreeState.Reclaimed then
                    match ownedPath data wt.reference with
                    | Error reason ->
                        if wt.state = WorktreeState.Active || wt.state = WorktreeState.Creating then
                            store.SealWorktree(wt.id, None, DateTimeOffset.UtcNow)
                            |> Result.defaultWith invalidOp

                            notices.Add("Sealed worktree outside this host's managed root: " + wt.path + ". " + reason)
                        else
                            notices.Add(reason + " " + wt.path)
                    | Ok path when wt.state = WorktreeState.Creating && wt.ownerSession.IsNone ->
                        match reconcileCreating store wt.id path with
                        | Ok notice -> Option.iter notices.Add notice
                        | Error reason -> notices.Add("Could not reconcile managed worktree " + path + ": " + reason)
                    | Ok path when
                        (wt.state = WorktreeState.Active && wt.ownerSession.IsNone)
                        || (wt.state = WorktreeState.Sealed
                            && wt.diffSummary.IsNone
                            && Directory.Exists path)
                        ->
                        match! reconcileSealed wt with
                        | Error reason -> notices.Add("Could not reconcile managed worktree " + path + ": " + reason)
                        | Ok seal when wt.ownerSession.IsNone && not seal.clean ->
                            notices.Add("Preserved unclaimed worktree for inspection: " + path)
                        | _ -> ()
                    | Ok path when
                        wt.ownerSession.IsNone
                        || wt.state = WorktreeState.Creating
                        || wt.state = WorktreeState.ReclaimPending
                        ->
                        notices.Add("Preserved managed worktree requiring inspection: " + path)
                    | Ok path when Directory.Exists path ->
                        match! filteredGit path [ "status"; "--porcelain" ] ct with
                        | Ok "" -> ()
                        | Ok _ -> notices.Add("Preserved dirty managed worktree: " + path)
                        | Error reason -> notices.Add("Could not inspect managed worktree " + path + ": " + reason)
                    | Ok path -> notices.Add("Managed worktree directory is missing: " + path)

            return List.ofSeq notices
        }
