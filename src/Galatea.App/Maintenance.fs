namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime

module internal Maintenance =

    let backup directory destination =
        try
            if not (File.Exists(Path.Combine(directory, "store", "agent.sqlite"))) then
                invalidOp "There is no store to back up."

            let config = Config.load directory |> Result.defaultWith invalidOp

            use store =
                Store.openDirectory (Path.Combine(directory, "store"))
                |> Result.defaultWith invalidOp

            let notes =
                config.notesRoot |> Option.defaultValue (Path.Combine(directory, "notes"))

            Backup.create store notes (Path.GetFullPath destination)
        with failure ->
            Error failure.Message

    let restore directory source =
        try
            let limits =
                { maxParts = 32
                  maxInlineUtf8Bytes = 65_536L
                  maxReferencedBytes = 64L * 1024L * 1024L
                  maxPreviewUtf8Bytes = 4096L }

            Backup.restore limits (Path.GetFullPath source) directory
            |> Result.defaultWith invalidOp
            // A restore is an explicit new installation. Use the credential-free
            // profile until the operator configures providers and integrations.
            AgentDirectory.installDefaults directory
            Ok()
        with failure ->
            Error failure.Message
