namespace Galatea.App

open System
open Galatea.Core

[<RequireQualifiedAccess>]
type CliMode =
    | Create
    | Open
    | Serve

[<RequireQualifiedAccess>]
type ThreadSelection =
    | Default
    | Existing of ThreadId
    | New

[<RequireQualifiedAccess>]
type CliFailure =
    | MissingMode
    | UnknownMode of string
    | MissingAgent
    | UnexpectedArgument of string
    | UnknownOption of string
    | DuplicateOption of string
    | MissingValue of string
    | InvalidThread of string
    | ThreadOptionNotAllowed
    | ConflictingThreadOptions

type CliError = { reason: CliFailure }

type CliOptions =
    { mode: CliMode
      agentDirectory: string
      thread: ThreadSelection
      workingDirectory: string option }

module Cli =

    let private error reason = Error { reason = reason }

    let private mode =
        function
        | "create" -> Ok CliMode.Create
        | "open" -> Ok CliMode.Open
        | "serve" -> Ok CliMode.Serve
        | value -> error (CliFailure.UnknownMode value)

    let private valueOption name index (arguments: string[]) =
        if
            index + 1 >= arguments.Length
            || arguments[index + 1].StartsWith("--", StringComparison.Ordinal)
        then
            error (CliFailure.MissingValue name)
        else
            let value = arguments[index + 1]

            if String.IsNullOrWhiteSpace value then
                error (CliFailure.MissingValue name)
            else
                Ok value

    let parse (arguments: string[]) =
        if isNull arguments || arguments.Length = 0 then
            error CliFailure.MissingMode
        else
            match mode arguments[0] with
            | Error failure -> Error failure
            | Ok selectedMode ->
                let rec collect index values flags =
                    if index >= arguments.Length then
                        Ok(values, flags)
                    else
                        let token = arguments[index]

                        if not (token.StartsWith("--", StringComparison.Ordinal)) then
                            error (CliFailure.UnexpectedArgument token)
                        else
                            let name = token.Substring 2

                            if Map.containsKey name values || Set.contains name flags then
                                error (CliFailure.DuplicateOption name)
                            else
                                match name with
                                | "new-thread" -> collect (index + 1) values (Set.add name flags)
                                | "agent"
                                | "cwd"
                                | "thread" ->
                                    match valueOption name index arguments with
                                    | Error failure -> Error failure
                                    | Ok value -> collect (index + 2) (Map.add name value values) flags
                                | _ -> error (CliFailure.UnknownOption name)

                match collect 1 Map.empty Set.empty with
                | Error failure -> Error failure
                | Ok(values, flags) ->
                    match Map.tryFind "agent" values with
                    | None -> error CliFailure.MissingAgent
                    | Some agent ->
                        let existingThread = Map.tryFind "thread" values
                        let newThread = Set.contains "new-thread" flags

                        match selectedMode, existingThread, newThread with
                        | CliMode.Create, Some _, _
                        | CliMode.Create, _, true -> error CliFailure.ThreadOptionNotAllowed
                        | (CliMode.Open | CliMode.Serve), Some _, true -> error CliFailure.ConflictingThreadOptions
                        | (CliMode.Open | CliMode.Serve), Some value, false ->
                            match ThreadId.tryParse value with
                            | Error _ -> error (CliFailure.InvalidThread value)
                            | Ok threadId ->
                                Ok
                                    { mode = selectedMode
                                      agentDirectory = agent
                                      thread = ThreadSelection.Existing threadId
                                      workingDirectory = Map.tryFind "cwd" values }
                        | (CliMode.Open | CliMode.Serve), None, true ->
                            Ok
                                { mode = selectedMode
                                  agentDirectory = agent
                                  thread = ThreadSelection.New
                                  workingDirectory = Map.tryFind "cwd" values }
                        | _, None, false ->
                            Ok
                                { mode = selectedMode
                                  agentDirectory = agent
                                  thread = ThreadSelection.Default
                                  workingDirectory = Map.tryFind "cwd" values }
