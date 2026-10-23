namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime

module internal ClientBinding =
    let workspaceWritable (access: FileAuthority) (binding: SessionBinding) =
        binding.writeScope
        |> List.exists (fun path ->
            if LocalFilePath.within (LocalAuthority.root access.notes) path then
                false
            else
                FileTools.authorityFor access false binding path
                |> Option.exists (fun authority ->
                    LocalFilePath.resolve FileTools.limits authority (LocalAuthority.root authority) path
                    |> Result.isOk))

    let validate
        (configuration: ProviderConfiguration)
        (access: FileAuthority)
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

            if configuration.kind = ProviderKind.Stub && binding.model <> configuration.model then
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

            let path includeNotes (requested: string) =
                if not (Path.IsPathFullyQualified requested) then
                    invalidOp "Scope paths must be absolute."

                let requested = Path.GetFullPath requested

                let authority =
                    FileTools.authorityFor access includeNotes binding requested
                    |> Option.defaultWith (fun () -> invalidOp "Path is outside configured file authority.")

                LocalFilePath.resolve FileTools.limits authority (LocalAuthority.root authority) requested
                |> require

            let working = Path.GetFullPath binding.workingDirectory

            match access.workspace with
            | WorkspaceAccess.Root _ -> path false working |> ignore
            | _ -> ()

            let reads = binding.readScope |> List.map (path true) |> List.distinct
            let writes = binding.writeScope |> List.map (path true) |> List.distinct
            let available = tools |> List.map (fun tool -> tool.declaration.name) |> Set.ofList

            if not (Set.isSubset binding.tools available) then
                invalidOp "The binding selects an unavailable tool."

            Ok
                { binding with
                    workingDirectory = working
                    readScope = reads
                    writeScope = writes }
        with failure ->
            Error failure.Message
