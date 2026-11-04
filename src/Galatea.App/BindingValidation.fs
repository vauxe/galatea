namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime
open ResultWorkflow

/// Validates a Session binding against configured provider and tools.
module internal BindingValidation =
    let validate (configuration: ProviderConfiguration) (tools: ToolAdapter list) (binding: SessionBinding) =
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

            let available = tools |> List.map (fun tool -> tool.declaration.name) |> Set.ofList
            do! check (Set.isSubset binding.tools available) "The binding selects an unavailable tool."

            let! working = HostFilePath.fullPath binding.workingDirectory

            return
                { binding with
                    workingDirectory = working }
        }
