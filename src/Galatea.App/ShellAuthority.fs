namespace Galatea.App

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type ShellAuthorityFailure =
    | WorkspaceMismatch

    member this.Message =
        match this with
        | ShellAuthorityFailure.WorkspaceMismatch -> "The sandbox workspace must match the local file root."

[<RequireQualifiedAccess>]
type private ShellTarget =
    | Host of program: string * arguments: string list
    | DockerSandbox of DockerSandboxBinding

type ShellAuthority =
    private
        { targetValue: ShellTarget
          localValue: LocalAuthority }

module ShellAuthority =

    let internal createHostForTests program arguments local =
        { targetValue = ShellTarget.Host(program, arguments)
          localValue = local }

    let tryCreateDocker binding local =
        if
            not (String.Equals(DockerSandbox.workspace binding, LocalAuthority.root local, LocalFilePath.comparison))
        then
            Error ShellAuthorityFailure.WorkspaceMismatch
        else
            Ok
                { targetValue = ShellTarget.DockerSandbox binding
                  localValue = local }

    let local authority = authority.localValue

    let fingerprintMaterial authority =
        match authority.targetValue with
        | ShellTarget.Host(program, arguments) ->
            "host" :: program :: (arguments |> List.map (fun value -> "arg=" + value))
        | ShellTarget.DockerSandbox binding -> [ "docker-sandbox"; binding |> DockerSandbox.fingerprint ]

    let internal plan workingDirectory command authority =
        match authority.targetValue with
        | ShellTarget.Host(program, arguments) ->
            Ok
                { program = program
                  arguments = arguments @ [ command ]
                  hostWorkingDirectory = workingDirectory
                  terminationIsConclusive = true }
        | ShellTarget.DockerSandbox binding ->
            DockerSandbox.validatePolicy binding
            |> Result.mapError Failures.describe
            |> Result.map (fun () ->
                { program = DockerSandbox.cli binding
                  arguments = DockerSandbox.execArguments binding workingDirectory command
                  hostWorkingDirectory = DockerSandbox.workspace binding
                  terminationIsConclusive = false })

    let description authority =
        match authority.targetValue with
        | ShellTarget.Host _ -> "configured host process"
        | ShellTarget.DockerSandbox _ -> "Docker Sandbox"
