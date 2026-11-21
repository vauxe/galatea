namespace Galatea.App

open System
open System.IO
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

    let private storeDirectory directory = Path.Combine(directory, "agent")

    /// Copies the store; workspaces, configuration, credentials, processes, and remote state are not part of a backup.
    let backup directory destination =
        guardIO (fun () -> Galatea.Agent.Backup.create (storeDirectory directory) (Path.GetFullPath destination))

    let restore directory source =
        guardIO (fun () ->
            result {
                let source = Path.GetFullPath source
                do! Galatea.Agent.Backup.restore source (storeDirectory directory)

                // A restore is an explicit new installation. Use the credential-free
                // profile until the operator configures providers and integrations.
                AgentDirectory.installDefaults directory
            })
