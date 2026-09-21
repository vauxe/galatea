namespace Galatea.App

open System
open Galatea.Core

[<RequireQualifiedAccess>]
type CliMode =
    | Open
    | Serve

[<RequireQualifiedAccess>]
type ThreadSelection =
    | Existing of ThreadId
    | New

[<RequireQualifiedAccess>]
type CliFailure =
    | UnknownMode of string
    | UnexpectedArgument of string
    | UnknownOption of string
    | DuplicateOption of string
    | MissingValue of string
    | InvalidThread of string
    | ConflictingThreadOptions

type CliError = { reason: CliFailure }

type CliOptions =
    { mode: CliMode
      thread: ThreadSelection
      workingDirectory: string option }

module Cli =

    let private error reason = Error { reason = reason }

    let private mode =
        function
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
        let selectedMode, start =
            if arguments.Length = 0 || arguments[0].StartsWith("--", StringComparison.Ordinal) then
                Ok CliMode.Open, 0
            else
                mode arguments[0], 1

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
                        | "cwd"
                        | "thread" ->
                            match valueOption name index arguments with
                            | Error failure -> Error failure
                            | Ok value -> collect (index + 2) (Map.add name value values) flags
                        | _ -> error (CliFailure.UnknownOption name)

        selectedMode
        |> Result.bind (fun selectedMode ->
            collect start Map.empty Set.empty
            |> Result.bind (fun (values, flags) ->
                let thread =
                    match Map.tryFind "thread" values, Set.contains "new-thread" flags with
                    | Some _, true -> error CliFailure.ConflictingThreadOptions
                    | Some value, false ->
                        ThreadId.tryParse value
                        |> Result.map ThreadSelection.Existing
                        |> Result.mapError (fun _ -> { reason = CliFailure.InvalidThread value })
                    | None, _ -> Ok ThreadSelection.New

                thread
                |> Result.map (fun thread ->
                    { mode = selectedMode
                      thread = thread
                      workingDirectory = Map.tryFind "cwd" values })))
