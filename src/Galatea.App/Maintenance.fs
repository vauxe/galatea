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

module internal Maintenance =

    /// Failures of path and file operations; everything else is a defect and propagates.
    let private guardIO (body: unit -> Result<'a, string>) =
        try
            body ()
        with
        | :? IOException as failure -> Error failure.Message
        | :? UnauthorizedAccessException as failure -> Error failure.Message
        | :? ArgumentException as failure -> Error failure.Message
        | :? NotSupportedException as failure -> Error failure.Message
        | :? SqliteException as failure -> Error failure.Message

    let private hasStore directory =
        File.Exists(Path.Combine(directory, "agent.sqlite"))

    let private emptyDestination destination =
        check
            (if Directory.Exists destination then
                 Directory.EnumerateFileSystemEntries destination |> Seq.isEmpty
             else
                 not (File.Exists destination))
            "The destination must be absent or empty."

    let private separate left right =
        result {
            let! realLeft = HostFilePath.resolveRealPath left
            let! realRight = HostFilePath.resolveRealPath right

            let overlaps left right =
                HostFilePath.within left right || HostFilePath.within right left

            do!
                check
                    (not (overlaps left right || overlaps realLeft realRight))
                    "The store and backup directories must be separate."
        }

    [<DllImport("libc", SetLastError = true)>]
    extern int private rename(string source, string destination)

    let private publishCopy staged destination =
        result {
            do! emptyDestination destination

            if rename (staged, destination) <> 0 then
                let failure = Win32Exception(Marshal.GetLastPInvokeError())
                return! Error failure.Message
        }

    let private copyStore copy mode source parent publish =
        result {
            let staged = Path.Combine(parent, ".galatea-copy-" + Guid.NewGuid().ToString("N"))

            Directory.CreateDirectory(
                staged,
                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
            )
            |> ignore

            try
                do! copy source staged
                ChannelDatabase.copy mode source staged
                return! publish staged
            finally
                if Directory.Exists staged then
                    Directory.Delete(staged, recursive = true)
        }

    /// Copies the store; workspaces, configuration, credentials, processes, and remote state are not part of a backup.
    let backup directory destination =
        guardIO (fun () ->
            result {
                let! directory = HostFilePath.fullPath directory |> Result.map Path.TrimEndingDirectorySeparator

                let! destination =
                    HostFilePath.fullPath destination
                    |> Result.map Path.TrimEndingDirectorySeparator

                let source = Config.storeDirectory directory
                do! check (hasStore source) "There is no store to back up."
                do! separate source destination
                use! _claim = BackendDiscovery.claimSupervisor directory
                do! emptyDestination destination
                let parent = Path.GetDirectoryName destination |> nonNull

                return!
                    copyStore Galatea.Agent.Backup.create SqliteOpenMode.ReadWrite source parent (fun staged ->
                        publishCopy staged destination)
            })

    let restore directory source =
        guardIO (fun () ->
            result {
                let! source = HostFilePath.fullPath source |> Result.map Path.TrimEndingDirectorySeparator
                let! directory = HostFilePath.fullPath directory |> Result.map Path.TrimEndingDirectorySeparator
                do! check (hasStore source) "The source is not a store backup."
                do! separate source directory
                let store = Config.storeDirectory directory
                do! emptyDestination store

                let parent =
                    if Directory.Exists directory then
                        directory
                    else
                        Path.GetDirectoryName directory |> nonNull

                return!
                    copyStore Galatea.Agent.Backup.restore SqliteOpenMode.ReadOnly source parent (fun staged ->
                        result {
                            use! _claim = BackendDiscovery.claimSupervisor directory
                            do! emptyDestination store
                            AgentDirectory.installDefaults directory
                            return! publishCopy staged store
                        })
            })
