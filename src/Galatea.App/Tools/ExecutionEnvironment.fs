namespace Galatea.App.Tools

open System
open Galatea.App.Common

type internal CommandPlan =
    { program: string
      arguments: string list
      hostWorkingDirectory: string
      terminationIsConclusive: bool }

type ExecutionEnvironment =
    private
    | Host of program: string * arguments: string list
    | DockerSandbox of DockerSandboxBinding

module ExecutionEnvironment =
    let internal createHost program arguments =
        ExecutionEnvironment.Host(program, arguments)

    let createDocker binding =
        ExecutionEnvironment.DockerSandbox binding

    let workingDirectory directory requested =
        // Resolve arguments without inspecting the host filesystem. Paths belong to the selected execution environment.
        let requested = Option.defaultValue "." requested

        if String.IsNullOrWhiteSpace requested || requested.Contains '\000' then
            Error "Invalid command working directory."
        else
            HostFilePath.fullPathFrom directory requested
            |> Result.mapError (fun _ -> "Invalid command working directory.")

    let internal plan workingDirectory command environment =
        match environment with
        | ExecutionEnvironment.Host(program, arguments) ->
            Ok
                { program = program
                  arguments = arguments @ [ command ]
                  hostWorkingDirectory = workingDirectory
                  terminationIsConclusive = true }
        | ExecutionEnvironment.DockerSandbox binding ->
            DockerSandbox.validatePolicy binding
            |> Result.mapError _.Message
            |> Result.map (fun () ->
                { program = DockerSandbox.cli binding
                  arguments = DockerSandbox.execArguments binding workingDirectory command
                  hostWorkingDirectory = DockerSandbox.workspace binding
                  terminationIsConclusive = false })
