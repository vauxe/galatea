namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ResultWorkflow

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

    let backup directory destination =
        guardIO (fun () ->
            result {
                do!
                    check
                        (File.Exists(Path.Combine(directory, "store", "agent.sqlite")))
                        "There is no store to back up."

                let! config = Config.load directory
                use! store = Store.openDirectory (Path.Combine(directory, "store"))

                let notes =
                    config.notesRoot |> Option.defaultValue (Path.Combine(directory, "notes"))

                return! Backup.create store notes (Path.GetFullPath destination)
            })

    let restore directory source =
        guardIO (fun () ->
            result {
                let limits =
                    { maxParts = 32
                      maxInlineUtf8Bytes = 65_536L
                      maxReferencedBytes = 64L * 1024L * 1024L
                      maxPreviewUtf8Bytes = 4096L }

                do! Backup.restore limits (Path.GetFullPath source) directory
                // A restore is an explicit new installation. Use the credential-free
                // profile until the operator configures providers and integrations.
                AgentDirectory.installDefaults directory
            })
