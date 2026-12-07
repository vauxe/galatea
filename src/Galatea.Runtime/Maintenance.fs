namespace Galatea.App

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open Microsoft.Data.Sqlite
open Galatea.App.Backend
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

type internal WorkspaceMigrationReport =
    {
        oldDirectory: string
        newDirectory: string
        dryRun: bool
        sessions: Galatea.Agent.MigratedSession list
        memory: MemoryMigrationEntry list
        permissionReminders: PermissionRuleReminder list
    }

module internal Maintenance =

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

            if rename (staged, destination) <> 0 then
                let failure = Win32Exception(Marshal.GetLastPInvokeError())
                return! Error failure.Message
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
                    copyStore (Galatea.Agent.Backup.stage ignore) source parent (fun staged ->
                        publishCopy staged destination)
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
                    copyStore (Galatea.Agent.Backup.stage Galatea.Agent.Store.Validate) source parent (fun staged ->
                        result {
                            use! _claim = BackendDiscovery.claimSupervisor directory
                            do! emptyDestination store
                            AgentDirectory.installDefaults directory
                            return! publishCopy staged store
                        })
            })

    let private distinctDirectoryPairs (plan: Galatea.Agent.StoreMigrationPlan) =
        let rootPair = plan.oldDirectory, plan.newDirectory

        let subPairs =
            plan.sessions
            |> List.map (fun session -> session.oldPath, session.newPath)
            |> List.filter (fun pair -> pair <> rootPair)
            |> List.distinct
            |> List.sortBy fst

        rootPair :: subPairs

    let private planMemoryMigration (dataRoot: string) (plan: Galatea.Agent.StoreMigrationPlan) =
        result {
            let memoryRoot = Path.Combine(dataRoot, "memory")

            match Galatea.UnixFileStatus.pathStatus memoryRoot with
            | None -> return []
            | Some entry when int entry.mode &&& 0xf000 <> 0x4000 ->
                return! Error "The memory directory must be a regular directory without symbolic links."
            | Some _ ->
                let pairs = distinctDirectoryPairs plan

                let rec loop (plannedTargets: Set<string>) (acc: MemoryMigrationEntry list) =
                    function
                    | [] -> Ok(List.rev acc)
                    | (oldWorkspace, newWorkspace) :: rest ->
                        result {
                            let! oldMemDir = AgentInstructions.resolveMemoryDirectory dataRoot oldWorkspace

                            match Galatea.UnixFileStatus.pathStatus oldMemDir with
                            | None -> return! loop plannedTargets acc rest
                            | Some entry when int entry.mode &&& 0xf000 <> 0x4000 ->
                                return!
                                    Error
                                        $"Source memory directory '{oldMemDir}' must be a regular directory without links."
                            | Some _ ->
                                let oldMemFile = Path.Combine(oldMemDir, "MEMORY.md")

                                match Galatea.UnixFileStatus.pathStatus oldMemFile with
                                | None -> return! loop plannedTargets acc rest
                                | Some entry when int entry.mode &&& 0xf000 <> 0x8000 ->
                                    return!
                                        Error $"Source memory file '{oldMemFile}' must be a regular file without links."
                                | Some _ ->
                                    let! newMemDir = AgentInstructions.resolveMemoryDirectory dataRoot newWorkspace
                                    let newMemFile = Path.Combine(newMemDir, "MEMORY.md")

                                    if
                                        HostFilePath.samePath oldMemDir newMemDir || plannedTargets.Contains newMemDir
                                    then
                                        let entry =
                                            {
                                                oldWorkspace = oldWorkspace
                                                newWorkspace = newWorkspace
                                                sourcePath = oldMemFile
                                                targetPath = newMemFile
                                                status = MemoryMigrationStatus.SkippedExisting
                                            }

                                        return! loop plannedTargets (entry :: acc) rest
                                    else
                                        match Galatea.UnixFileStatus.pathStatus newMemDir with
                                        | Some entry when int entry.mode &&& 0xf000 <> 0x4000 ->
                                            return!
                                                Error
                                                    $"Destination memory directory '{newMemDir}' must be a regular directory without links."
                                        | None ->
                                            let entry =
                                                {
                                                    oldWorkspace = oldWorkspace
                                                    newWorkspace = newWorkspace
                                                    sourcePath = oldMemFile
                                                    targetPath = newMemFile
                                                    status = MemoryMigrationStatus.Copied
                                                }

                                            return! loop (plannedTargets.Add newMemDir) (entry :: acc) rest
                                        | Some _ ->
                                            match Galatea.UnixFileStatus.pathStatus newMemFile with
                                            | None ->
                                                let entry =
                                                    {
                                                        oldWorkspace = oldWorkspace
                                                        newWorkspace = newWorkspace
                                                        sourcePath = oldMemFile
                                                        targetPath = newMemFile
                                                        status = MemoryMigrationStatus.Copied
                                                    }

                                                return! loop (plannedTargets.Add newMemDir) (entry :: acc) rest
                                            | Some entry when int entry.mode &&& 0xf000 = 0x8000 ->
                                                let entry =
                                                    {
                                                        oldWorkspace = oldWorkspace
                                                        newWorkspace = newWorkspace
                                                        sourcePath = oldMemFile
                                                        targetPath = newMemFile
                                                        status = MemoryMigrationStatus.SkippedExisting
                                                    }

                                                return! loop plannedTargets (entry :: acc) rest
                                            | Some _ ->
                                                return!
                                                    Error
                                                        $"Destination memory file '{newMemFile}' must be a regular file without links."
                        }

                return! loop Set.empty [] pairs
        }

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

    let private isLeadingTokenBoundary (c: char) =
        match c with
        | ' '
        | '\t'
        | '\n'
        | '\r'
        | '\''
        | '"'
        | '='
        | ':'
        | '('
        | ';'
        | '&'
        | '|' -> true
        | _ -> false

    let private isTrailingTokenBoundary (c: char) =
        match c with
        | '/'
        | ' '
        | '\t'
        | '\n'
        | '\r'
        | '\''
        | '"'
        | ';'
        | '&'
        | '|'
        | ')'
        | '*'
        | ':' -> true
        | _ -> false

    let private containsBoundedPath (needle: string) (text: string) =
        let mutable index = text.IndexOf(needle, 0, StringComparison.Ordinal)
        let mutable found = false

        while index >= 0 && not found do
            let after = index + needle.Length

            let leadingOk = index = 0 || isLeadingTokenBoundary text[index - 1]
            let trailingOk = after = text.Length || isTrailingTokenBoundary text[after]

            if leadingOk && trailingOk then
                found <- true
            else
                index <- text.IndexOf(needle, index + 1, StringComparison.Ordinal)

        found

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
                (oldCandidates @ tildeCandidates)
                |> List.exists (fun needle -> containsBoundedPath needle pattern)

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

                        let migrateFiles plan commit =
                            result {
                                let! entries = planMemoryMigration dataRoot plan

                                if
                                    dryRun
                                    || not (entries |> List.exists (fun e -> e.status = MemoryMigrationStatus.Copied))
                                then
                                    do! commit ()
                                    return entries
                                else
                                    return!
                                        SafeFs.withCopyRollback (Path.Combine(dataRoot, "memory")) (fun copy ->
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
                                cwd = cwd
                            )

                        return
                            {
                                oldDirectory = plan.oldDirectory
                                newDirectory = plan.newDirectory
                                dryRun = dryRun
                                sessions = plan.sessions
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
