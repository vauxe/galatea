namespace Galatea.App

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open Microsoft.Data.Sqlite
open Microsoft.Win32.SafeHandles
open Galatea
open Galatea.Agent.StoreWorktreeExtensions
open Galatea.App.Backend
open Galatea.App.Tools
open Galatea.App.Transport
open Galatea.App.Common
open ResultWorkflow

[<RequireQualifiedAccess>]
type internal MemoryMigrationStatus =
    | Copied
    | SkippedExisting

type internal MemoryMigrationEntry =
    {
        oldWorkspace: string
        newWorkspace: string
        sourcePath: string
        targetPath: string
        status: MemoryMigrationStatus
    }

type internal PermissionRuleReminder = { section: string; rule: string }

type internal SessionMigrationEntry =
    {
        identity: string
        workspace: (string * string) option
        remappedExtraDirs: (string * string) list
    }

type internal WorkspaceMigrationReport =
    {
        oldDirectory: string
        newDirectory: string
        dryRun: bool
        sessions: SessionMigrationEntry list
        memory: MemoryMigrationEntry list
        permissionReminders: PermissionRuleReminder list
    }

module internal Maintenance =
    open Galatea.Agent.StoreMigrationExtensions

    /// Failures of path and file operations; everything else is a defect and propagates.
    let private guardIO (body: unit -> Result<'a, string>) =
        try
            body ()
        with
        | :? InvalidDataException
        | :? IOException as failure -> Error failure.Message
        | :? UnauthorizedAccessException as failure -> Error failure.Message
        | :? ArgumentException as failure -> Error failure.Message
        | :? NotSupportedException as failure -> Error failure.Message
        | :? SqliteException as failure -> Error failure.Message

    let private hasStore directory =
        File.Exists(Path.Combine(directory, "galatea.sqlite"))

    // Patches run in-process. Exclusive supervisor ownership proves the old writer is gone.
    let private withStoppedStore directory action =
        guardIO (fun () ->
            result {
                let source = Config.storeDirectory directory
                do! check (hasStore source) "No Galatea store exists."
                use! _claim = BackendDiscovery.claimSupervisor directory
                use store = Galatea.Agent.Store.Open source
                return! action store
            })

    let pendingApply directory =
        withStoppedStore directory (fun store -> Ok(store.PendingApply()))

    let reconcileApply directory claim =
        withStoppedStore directory (fun store ->
            check (store.FinishApply claim) "There is no outstanding checkout apply with this claim ID.")

    let pendingEdits directory =
        withStoppedStore directory (fun store -> Ok(store.PendingEdits()))

    let reconcileEdit directory id expected =
        withStoppedStore directory (fun store ->
            result {
                let! path =
                    store.EditPath id |> ofOption "There is no outstanding edit with this ID."

                let! actual = ApplyPatchTool.revision path

                let matches =
                    match actual with
                    | Galatea.Agent.EditRevision.Missing -> expected = "missing"
                    | Galatea.Agent.EditRevision.Sha256 sha ->
                        String.Equals(sha, expected, StringComparison.OrdinalIgnoreCase)

                do!
                    check
                        matches
                        "The current file does not match the inspected SHA-256 or missing state. The edit remains outstanding."

                do! check (store.ReconcileEdit(id, path)) "The outstanding edit changed."
            })

    let private emptyDestination destination =
        check
            (if Directory.Exists destination then
                 Directory.EnumerateFileSystemEntries destination |> Seq.isEmpty
             else
                 not (File.Exists destination))
            "The destination must be absent or empty."

    let private separate left right =
        check
            (not (HostFilePath.within left right || HostFilePath.within right left))
            "The store and backup directories must be separate."

    [<DllImport("libc", SetLastError = true)>]
    extern int private rename(string source, string destination)

    let private publishCopy staged destination =
        result {
            do! emptyDestination destination

            Galatea.UnixFileStatus.syncDirectory staged

            if rename (staged, destination) <> 0 then
                let failure = Win32Exception(Marshal.GetLastPInvokeError())
                return! Error failure.Message

            Galatea.UnixFileStatus.syncDirectory (Path.GetDirectoryName destination |> nonNull)
        }

    let internal copyStore copy source parent publish =
        result {
            Directory.CreateDirectory parent |> ignore

            let container =
                Path.Combine(parent, ".galatea-copy-" + Guid.NewGuid().ToString("N"))

            Galatea.UnixFileStatus.createPrivateDirectory container

            try
                let staged = Path.Combine(container, "store")
                Galatea.UnixFileStatus.createPrivateDirectory staged
                do! copy source staged
                return! publish staged
            finally
                Directory.Delete(container, recursive = true)
        }

    /// Copies the store; workspaces, configuration, credentials, processes, and remote state are not part of a backup.
    let backup directory destination =
        guardIO (fun () ->
            result {
                let! directory =
                    HostFilePath.fullPath directory |> Result.map Path.TrimEndingDirectorySeparator

                let! destination =
                    HostFilePath.fullPath destination
                    |> Result.map Path.TrimEndingDirectorySeparator

                let source = Config.storeDirectory directory
                do! check (hasStore source) "There is no galatea.sqlite store to back up."
                do! separate source destination
                use! _claim = BackendDiscovery.claimSupervisor directory
                do! emptyDestination destination
                let parent = Path.GetDirectoryName destination |> nonNull

                return!
                    copyStore
                        (Galatea.Agent.Backup.stage Galatea.Agent.StoreCopy.Snapshot)
                        source
                        parent
                        (fun staged -> publishCopy staged destination)
            })

    let restore directory source =
        guardIO (fun () ->
            result {
                let! source =
                    HostFilePath.fullPath source |> Result.map Path.TrimEndingDirectorySeparator

                let! directory =
                    HostFilePath.fullPath directory |> Result.map Path.TrimEndingDirectorySeparator

                do! check (hasStore source) "The backup must contain a regular galatea.sqlite file."
                do! separate source directory
                let store = Config.storeDirectory directory
                do! emptyDestination store

                let parent =
                    if Directory.Exists directory then
                        directory
                    else
                        Path.GetDirectoryName directory |> nonNull

                return!
                    copyStore (Galatea.Agent.Backup.stage Galatea.Agent.StoreCopy.Restore) source parent (fun staged ->
                        result {
                            use! _claim = BackendDiscovery.claimSupervisor directory
                            do! emptyDestination store

                            do
                                use restored = Galatea.Agent.Store.Open staged
                                restored.PrepareRestore()

                            AgentDirectory.installDefaults directory
                            return! publishCopy staged store
                        })
            })

    let private distinctDirectoryPairs (plan: Galatea.Agent.StoreMigrationPlan) =
        let rootPair = plan.oldDirectory, plan.newDirectory

        let subPairs =
            plan.sessions
            |> List.choose _.workspace
            |> List.filter (fun pair -> pair <> rootPair)
            |> List.distinct
            |> List.sortBy fst

        rootPair :: subPairs

    let private memoryFileExists role directory path =
        match Galatea.UnixFileStatus.pathStatus directory with
        | None -> Ok false
        | Some entry when entry.mode &&& 0xf000us <> 0x4000us ->
            Error $"{role} memory directory '{directory}' must be a regular directory without links."
        | Some _ ->
            match Galatea.UnixFileStatus.pathStatus path with
            | None -> Ok false
            | Some entry when entry.mode &&& 0xf000us = 0x8000us -> Ok true
            | Some _ -> Error $"{role} memory file '{path}' must be a regular file without links."

    let private planMemoryMigration (dataRoot: string) (plan: Galatea.Agent.StoreMigrationPlan) =
        let memoryRoot = Path.Combine(dataRoot, "memory")

        match Galatea.UnixFileStatus.pathStatus memoryRoot with
        | None -> Ok []
        | Some entry when entry.mode &&& 0xf000us <> 0x4000us ->
            Error "The memory directory must be a regular directory without symbolic links."
        | Some _ ->
            let rec collect (plannedTargets: Set<string>) acc =
                function
                | [] -> Ok(List.rev acc)
                | (oldWorkspace, newWorkspace) :: rest ->
                    result {
                        let oldMemory = ProjectMemory.forBoundWorkspace dataRoot oldWorkspace
                        let! oldMemDir = oldMemory.ResolveDirectory()
                        let! exists = memoryFileExists "Source" oldMemDir oldMemory.Path

                        if not exists then
                            return! collect plannedTargets acc rest
                        else
                            let newMemory = ProjectMemory.forBoundWorkspace dataRoot newWorkspace
                            let! newMemDir = newMemory.ResolveDirectory()

                            let! skip =
                                if HostFilePath.samePath oldMemDir newMemDir || plannedTargets.Contains newMemDir then
                                    Ok true
                                else
                                    memoryFileExists "Destination" newMemDir newMemory.Path

                            let status, targets =
                                if skip then
                                    MemoryMigrationStatus.SkippedExisting, plannedTargets
                                else
                                    MemoryMigrationStatus.Copied, plannedTargets.Add newMemDir

                            let entry =
                                {
                                    oldWorkspace = oldWorkspace
                                    newWorkspace = newWorkspace
                                    sourcePath = oldMemory.Path
                                    targetPath = newMemory.Path
                                    status = status
                                }

                            return! collect targets (entry :: acc) rest
                    }

            collect Set.empty [] (distinctDirectoryPairs plan)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private mkdirat(int parent, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, uint32 mode)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private linkat(
        int parent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name,
        int targetParent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string target,
        int flags
    )

    let private openDirectoryNoFollow parent name =
        let flags = UnixFileStatus.openFlags ()
        UnixFileStatus.openat (parent, name, flags.openDirectory ||| flags.noFollow)

    let private directoryRemovalFlag = if OperatingSystem.IsMacOS() then 0x80 else 0x200

    let private unlinkOwned parent name expected flags =
        if UnixFileStatus.matchesAt parent name expected then
            if UnixFileStatus.unlinkat (parent, name, flags) = 0 then
                true
            else
                let error = Marshal.GetLastPInvokeError()
                let notEmpty = if OperatingSystem.IsMacOS() then 66 else 39

                if error <> 2 && (flags = 0 || (error <> notEmpty && error <> 17)) then
                    UnixFileStatus.failIo "remove copied file or directory" error

                false
        else
            false

    let private removeOwned parent name expected flags =
        if unlinkOwned parent name expected flags then
            UnixFileStatus.sync parent

    let private copyFileBelowNoOverwrite root register sourceDirectory targetDirectory name =
        let flags = UnixFileStatus.openFlags ()

        use source =
            new SafeFileHandle(
                nativeint (openDirectoryNoFollow root sourceDirectory |> UnixFileStatus.checkOpenDescriptor),
                true
            )

        use input = UnixFileStatus.withDescriptor source (fun fd -> SafeFs.openAt fd name)
        let sourceMode = File.GetUnixFileMode input.SafeFileHandle

        let targetFd = openDirectoryNoFollow root targetDirectory

        let targetFd =
            if targetFd < 0 && Marshal.GetLastPInvokeError() = 2 then
                if mkdirat (root, targetDirectory, 0o700u) = 0 then
                    match UnixFileStatus.statusAt root targetDirectory with
                    | Some created when created.mode &&& 0xf000us = 0x4000us ->
                        register (fun () -> removeOwned root targetDirectory created directoryRemovalFlag)
                        UnixFileStatus.sync root
                    | _ -> raise (IOException $"Created directory '{targetDirectory}' changed unexpectedly.")
                else
                    let error = Marshal.GetLastPInvokeError()

                    if error <> 17 then
                        UnixFileStatus.failIo "create directory" error

                openDirectoryNoFollow root targetDirectory
            else
                targetFd

        use target =
            new SafeFileHandle(nativeint (UnixFileStatus.checkOpenDescriptor targetFd), true)

        let targetEntry = (UnixFileStatus.statusHandle target).Value

        UnixFileStatus.withDescriptor target (fun targetFd ->
            let destinationExists () =
                match UnixFileStatus.statusAt targetFd name with
                | Some entry when entry.mode &&& 0xf000us = 0x8000us -> true
                | Some _ -> raise (IOException $"Destination '{name}' must be a regular file without links.")
                | None -> false

            if destinationExists () then
                false
            else
                let temporary = "." + Guid.NewGuid().ToString("N") + ".galatea.tmp"

                let fd =
                    UnixFileStatus.openAtCreate
                        targetFd
                        temporary
                        (flags.writeOnly
                         ||| flags.closeOnExec
                         ||| flags.create
                         ||| flags.exclusive
                         ||| flags.noFollow)
                        0o600
                    |> UnixFileStatus.checkOpenDescriptor

                use handle = new SafeFileHandle(nativeint fd, true)
                let created = (UnixFileStatus.statusHandle handle).Value

                try
                    use output = new FileStream(handle, FileAccess.Write)
                    input.CopyTo output
                    File.SetUnixFileMode(output.SafeFileHandle, sourceMode)
                    output.Flush true

                    if not (UnixFileStatus.matchesAt targetFd temporary created) then
                        raise (IOException "Prepared temporary file changed before publication.")

                    if linkat (targetFd, temporary, targetFd, name, 0) = 0 then
                        register (fun () ->
                            if UnixFileStatus.matchesAt root targetDirectory targetEntry then
                                use parent =
                                    new SafeFileHandle(
                                        nativeint (
                                            openDirectoryNoFollow root targetDirectory
                                            |> UnixFileStatus.checkOpenDescriptor
                                        ),
                                        true
                                    )

                                if
                                    UnixFileStatus.statusHandle parent
                                    |> Option.exists (UnixFileStatus.sameEntry targetEntry)
                                then
                                    UnixFileStatus.withDescriptor parent (fun fd -> removeOwned fd name created 0))

                        true
                    else
                        let error = Marshal.GetLastPInvokeError()

                        if error = 17 && destinationExists () then
                            false
                        else
                            UnixFileStatus.failIo "publish file" error
                finally
                    unlinkOwned targetFd temporary created 0 |> ignore
                    UnixFileStatus.sync targetFd)

    /// Keeps successful copies only if the operation that uses them succeeds.
    let private withCopyRollback root action =
        SafeFs.withFileParent root (fun parent name ->
            use directory =
                new SafeFileHandle(
                    nativeint (openDirectoryNoFollow parent name |> UnixFileStatus.checkOpenDescriptor),
                    true
                )

            UnixFileStatus.withDescriptor directory (fun fd ->
                let mutable undo = []
                let register remove = undo <- remove :: undo
                let mutable keep = false

                try
                    let result = action (copyFileBelowNoOverwrite fd register)
                    keep <- Result.isOk result
                    result
                finally
                    if not keep then
                        let mutable failure = None

                        for remove in undo do
                            try
                                remove ()
                            with
                            | :? IOException
                            | :? UnauthorizedAccessException as error ->
                                if failure.IsNone then
                                    failure <-
                                        Some(System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture error)

                        failure |> Option.iter (fun error -> error.Throw())))

    let private executeMemoryMigration copy (entries: MemoryMigrationEntry list) =
        entries
        |> List.map (fun entry ->
            match entry.status with
            | MemoryMigrationStatus.SkippedExisting -> entry
            | MemoryMigrationStatus.Copied ->
                let sourceDirName =
                    Path.GetFileName(Path.GetDirectoryName entry.sourcePath |> nonNull)

                let targetDirName =
                    Path.GetFileName(Path.GetDirectoryName entry.targetPath |> nonNull)

                let copied = copy sourceDirName targetDirName "MEMORY.md"

                { entry with
                    status =
                        if copied then
                            MemoryMigrationStatus.Copied
                        else
                            MemoryMigrationStatus.SkippedExisting
                })

    let private matchesPathPrefix (prefix: string) (candidate: string) =
        candidate.Length >= prefix.Length
        && candidate.StartsWith(prefix, StringComparison.Ordinal)
        && (candidate.Length = prefix.Length
            || candidate[prefix.Length] = '/'
            || candidate[prefix.Length] = '*')

    let private ruleReferencesOldDirectory
        (oldCandidates: string list)
        (tildeCandidates: string list)
        (rule: Galatea.Agent.Rule)
        =
        match rule.pattern with
        | None -> false
        | Some pattern ->
            if pattern.StartsWith("//", StringComparison.Ordinal) then
                let absolute = pattern.Substring 1
                oldCandidates |> List.exists (fun prefix -> matchesPathPrefix prefix absolute)
            else
                tildeCandidates |> List.exists (fun prefix -> matchesPathPrefix prefix pattern)

    let private findPermissionReminders (directory: string) (cwd: string) (oldDirectory: string) (resolvedOld: string) =
        let configPath = Config.configurationPath directory

        if not (File.Exists configPath) then
            []
        else
            match Config.load directory with
            | Error _ -> []
            | Ok config ->
                let rawFullOld =
                    HostFilePath.fullPathFrom cwd oldDirectory
                    |> Result.map Path.TrimEndingDirectorySeparator
                    |> Result.toOption

                let oldCandidates =
                    [
                        resolvedOld
                        match rawFullOld with
                        | Some raw when raw <> resolvedOld -> raw
                        | _ -> ()
                    ]

                let homeCandidates =
                    let rawHome = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

                    if String.IsNullOrEmpty rawHome then
                        []
                    else
                        let trimmed = Path.TrimEndingDirectorySeparator rawHome

                        match HostFilePath.resolveRealPath trimmed with
                        | Ok resolved when resolved <> trimmed -> [ trimmed; resolved ]
                        | _ -> [ trimmed ]

                let tildeCandidates =
                    [
                        for home in homeCandidates do
                            for candidate in oldCandidates do
                                if
                                    candidate.Length > home.Length
                                    && candidate.StartsWith(home, StringComparison.Ordinal)
                                    && candidate[home.Length] = '/'
                                then
                                    yield "~" + candidate.Substring home.Length
                    ]
                    |> List.distinct

                [
                    "allow", config.permissions.rules.allow
                    "ask", config.permissions.rules.ask
                    "deny", config.permissions.rules.deny
                ]
                |> List.collect (fun (section, rules) ->
                    rules
                    |> List.choose (fun rule ->
                        if ruleReferencesOldDirectory oldCandidates tildeCandidates rule then
                            Some
                                {
                                    section = section
                                    rule = Galatea.Agent.Permissions.format rule
                                }
                        else
                            None))

    let private sessionEntry (session: Galatea.Agent.MigratedSession) : SessionMigrationEntry =
        {
            identity = Galatea.Agent.StoreMigration.formatSessionIdentity session.id session.selector
            workspace = session.workspace
            remappedExtraDirs = session.remappedExtraDirs
        }

    /// Offline migration of Session workspace paths and workspace MEMORY.md files from `oldDirectory` to `newDirectory`.
    let migrateWithCwd directory cwd oldDirectory newDirectory dryRun =
        guardIO (fun () ->
            result {
                let! directory =
                    HostFilePath.fullPath directory |> Result.map Path.TrimEndingDirectorySeparator

                let source = Config.storeDirectory directory
                do! check (HostFilePath.hasDatabase source) "There is no galatea.sqlite store to migrate."

                let migrateLocked () =
                    result {
                        let! dataRoot = HostFilePath.resolveRealPath directory
                        let! worktreeRoot = WorktreeHost.root dataRoot

                        let! tempRoot = SessionTemp.root dataRoot
                        let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
                        let! credentials = PathPolicy.credentials home dataRoot

                        let migrateFiles (plan: Galatea.Agent.StoreMigrationPlan) commit =
                            result {
                                for session in plan.sessions do
                                    for _, path in Option.toList session.workspace do
                                        do! PathPolicy.validateWorkdir credentials.deniedPaths tempRoot path

                                    for _, path in session.remappedExtraDirs do
                                        do!
                                            PathPolicy.validateExtra
                                                credentials.deniedPaths
                                                dataRoot
                                                (Some worktreeRoot)
                                                tempRoot
                                                path

                                let! entries = planMemoryMigration dataRoot plan

                                if
                                    dryRun
                                    || not (entries |> List.exists (fun e -> e.status = MemoryMigrationStatus.Copied))
                                then
                                    do! commit ()
                                    return entries
                                else
                                    return!
                                        withCopyRollback (Path.Combine(dataRoot, "memory")) (fun copy ->
                                            let copied = executeMemoryMigration copy entries
                                            commit () |> Result.map (fun () -> copied))
                            }

                        let! plan, memory =
                            Galatea.Agent.Store.MigrateWorkspace(
                                source,
                                oldDirectory,
                                newDirectory,
                                dryRun,
                                migrateFiles,
                                cwd = cwd,
                                protectedDirectories = PathPolicy.extraExclusions dataRoot (Some worktreeRoot) tempRoot
                            )

                        return
                            {
                                oldDirectory = plan.oldDirectory
                                newDirectory = plan.newDirectory
                                dryRun = dryRun
                                sessions = List.map sessionEntry plan.sessions
                                memory = memory
                                permissionReminders =
                                    findPermissionReminders directory cwd oldDirectory plan.oldDirectory
                            }
                    }

                if dryRun then
                    return! BackendDiscovery.inspectWithoutSupervisor directory migrateLocked
                else
                    use! _claim = BackendDiscovery.claimSupervisor directory
                    return! migrateLocked ()
            })

    let migrate directory oldDirectory newDirectory dryRun =
        migrateWithCwd directory (Directory.GetCurrentDirectory()) oldDirectory newDirectory dryRun
