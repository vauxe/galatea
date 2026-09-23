namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime

module internal Maintenance =
    let private require =
        function
        | Ok value -> value
        | Error detail -> invalidOp detail

    let backup directory destination =
        try
            if not (File.Exists(Path.Combine(directory, "store", "agent.sqlite"))) then
                invalidOp "There is no store to back up."

            let config = Config.load directory |> require
            use store = Store.openDirectory (Path.Combine(directory, "store")) |> require
            let shells = Path.Combine(store.Directory, "shell-sessions")

            let unresolvedShell =
                store.ActiveCalls()
                |> require
                |> List.exists (fun (call, state) ->
                    (state = "running" || state = "blocked")
                    && (call.exclusionKey
                        |> Option.exists (fun key -> key.StartsWith("shell:", StringComparison.Ordinal))))

            if unresolvedShell then
                invalidOp "Reconcile unresolved shell Calls before creating a portable backup."

            if Directory.Exists shells then
                for path in Directory.EnumerateDirectories shells do
                    ShellWorker.reconcileConsumption store path
                    let state = ShellWorkerStore.readState path

                    if
                        state.status = "running"
                        || state.status = "starting"
                        || not state.ownershipComplete
                        || ShellWorkerStore.readConsumed path < state.capturedBytes
                    then
                        invalidOp
                            "Finish shell commands, collect their output, and reconcile their effects before creating a portable backup."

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

            Backup.restore limits (Path.GetFullPath source) directory |> require
            // A restore is an explicit new installation. Use the credential-free
            // profile until the operator configures providers and integrations.
            AgentDirectory.installDefaults directory
            Ok()
        with failure ->
            Error failure.Message
