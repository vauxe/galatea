namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime

module internal ClientBinding =
    let validate
        (configuration: ProviderConfiguration)
        (workspace: LocalAuthority option)
        (authorities: LocalAuthority list)
        (tools: ToolAdapter list)
        (binding: SessionBinding)
        =
        try
            let bounded label (value: string) =
                if String.IsNullOrWhiteSpace value || Utf8.byteCount value > 256 then
                    invalidOp (label + " must be nonempty and at most 256 UTF-8 bytes.")

            bounded "model" binding.model
            binding.reasoningEffort |> Option.iter (bounded "reasoning_effort")

            if binding.dialect <> ProviderJson.dialect configuration then
                invalidOp "The binding must use the configured provider dialect."

            if configuration.kind = "stub" && binding.model <> configuration.model then
                invalidOp "The stub provider supports only its configured model."

            if
                not (
                    Path.IsPathFullyQualified binding.workingDirectory
                    && Directory.Exists binding.workingDirectory
                )
            then
                invalidOp "workdir must be an existing absolute directory."

            let require =
                function
                | Ok value -> value
                | Error error -> invalidOp (sprintf "%A" error)

            let path allowed (requested: string) =
                if not (Path.IsPathFullyQualified requested) then
                    invalidOp "Scope paths must be absolute."

                let requested = Path.GetFullPath requested

                let authority =
                    allowed
                    |> List.sortByDescending (LocalAuthority.root >> String.length)
                    |> List.tryFind (fun authority -> LocalFilePath.within (LocalAuthority.root authority) requested)
                    |> Option.defaultWith (fun () -> invalidOp "Path is outside configured file authority.")

                LocalFiles.resolve FileTools.limits authority (LocalAuthority.root authority) requested
                |> require

            let working = Path.GetFullPath binding.workingDirectory
            workspace |> Option.iter (fun authority -> path [ authority ] working |> ignore)
            let reads = binding.readScope |> List.map (path authorities) |> List.distinct
            let writes = binding.writeScope |> List.map (path authorities) |> List.distinct
            let available = tools |> List.map (fun tool -> tool.declaration.name) |> Set.ofList

            if not (Set.isSubset binding.tools available) then
                invalidOp "The binding selects an unavailable tool."

            let workspaceWrite =
                workspace
                |> Option.exists (fun authority ->
                    writes
                    |> List.exists (fun requested ->
                        LocalFiles.resolve FileTools.limits authority (LocalAuthority.root authority) requested
                        |> Result.isOk))

            let offered =
                binding.tools
                |> Set.filter (fun name ->
                    let adapter = tools |> List.find (fun tool -> tool.declaration.name = name)

                    not adapter.requiresWrite
                    || (name = "apply_patch" && not writes.IsEmpty)
                    || workspaceWrite)

            Ok
                { binding with
                    workingDirectory = working
                    readScope = reads
                    writeScope = writes
                    tools = offered }
        with failure ->
            Error failure.Message
