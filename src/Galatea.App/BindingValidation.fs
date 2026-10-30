namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime
open ResultWorkflow

/// Validates a Session binding against configured provider, tools, and file authority.
module internal BindingValidation =
    let validate
        (configuration: ProviderConfiguration)
        (access: FileAuthority)
        (tools: ToolAdapter list)
        (binding: SessionBinding)
        =
        result {
            let bounded label (value: string) =
                check
                    (not (String.IsNullOrWhiteSpace value) && Utf8.byteCount value <= 256)
                    (label + " must be nonempty and at most 256 UTF-8 bytes.")

            do! bounded "model" binding.model

            do!
                traverseOption (bounded "reasoning_effort") binding.reasoningEffort
                |> Result.map ignore

            do!
                check
                    (binding.dialect = ProviderJson.dialect configuration)
                    "The binding must use the configured provider dialect."

            do!
                check
                    (configuration.kind <> ProviderKind.Stub || binding.model = configuration.model)
                    "The stub provider supports only its configured model."

            do!
                check
                    (Path.IsPathFullyQualified binding.workingDirectory
                     && Directory.Exists binding.workingDirectory)
                    "workdir must be an existing absolute directory."

            let path includeNotes (requested: string) =
                result {
                    do! check (Path.IsPathFullyQualified requested) "Scope paths must be absolute."
                    let! requested = LocalFilePath.fullPath requested

                    let! authority =
                        FileTools.authorityFor access includeNotes binding requested
                        |> ofOption "Path is outside configured file authority."

                    return!
                        LocalFilePath.resolve FileTools.limits authority (LocalAuthority.root authority) requested
                        |> Result.mapError _.Message
                }

            let! working = LocalFilePath.fullPath binding.workingDirectory

            match access.workspace with
            | WorkspaceAccess.Root _ -> do! path false working |> Result.map ignore
            | _ -> ()

            let! reads = traverse (path true) binding.readScope |> Result.map List.distinct
            let! writes = traverse (path true) binding.writeScope |> Result.map List.distinct
            let available = tools |> List.map (fun tool -> tool.declaration.name) |> Set.ofList
            do! check (Set.isSubset binding.tools available) "The binding selects an unavailable tool."

            return
                { binding with
                    workingDirectory = working
                    readScope = reads
                    writeScope = writes }
        }
