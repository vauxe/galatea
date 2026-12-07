namespace Galatea.App

open System
open System.Globalization
open System.IO
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Protocol

[<RequireQualifiedAccess>]
type internal SessionSelection =
    | New
    | ContinueWorkdir of AbsolutePath
    | Resume of selector: string

[<RequireQualifiedAccess>]
type internal PrintFormat =
    | Text
    | Json
    | StreamJson

type internal PrintOptions =
    {
        selection: SessionSelection
        format: PrintFormat
        prompt: string option
        binding: BindingRequest
        workdir: AbsolutePath
        budget: int64 option
    }

[<RequireQualifiedAccess>]
type internal CliInvocation =
    | Attach of SessionSelection
    | Print of PrintOptions

type internal MigrateOptions =
    {
        oldDirectory: string
        newDirectory: string
        dryRun: bool
    }

module internal CliArgs =
    let setup =
        function
        | [| "setup" |] -> Ok()
        | _ -> Error "Usage: galatea setup"


    let isHelp (arguments: string array) =
        arguments
        |> Array.takeWhile ((<>) "--")
        |> Array.exists (fun argument -> argument = "--help" || argument = "-h")

    type private Parsed =
        {
            print: bool
            continuing: bool
            resume: string option
            format: PrintFormat option
            prompt: string option
            binding: BindingRequest
            workdir: string option
            budget: int64 option
        }

    let private value (option: string) action =
        function
        | (value: string) :: rest when not (value.StartsWith("-", StringComparison.Ordinal)) ->
            action value |> Result.map (fun parsed -> parsed, rest)
        | _ -> Error(option + " requires a value.")

    let private printFormat =
        function
        | "text" -> Ok PrintFormat.Text
        | "json" -> Ok PrintFormat.Json
        | "stream-json" -> Ok PrintFormat.StreamJson
        | _ -> Error "--output-format must be text, json, or stream-json."

    let private budget (value: string) =
        match Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, tokens when tokens > 0L -> Ok tokens
        | _ -> Error "--max-budget must be a positive integer."

    let private optionName =
        function
        | "-p" -> "--print"
        | "-c" -> "--continue"
        | "-r" -> "--resume"
        | option -> option

    let private parseOption option (parsed: Parsed) rest =
        let setting action =
            value
                option
                (fun text ->
                    Ok
                        { parsed with
                            binding = action parsed.binding text
                        })
                rest

        match option with
        | "--print" -> Ok({ parsed with print = true }, rest)
        | "--continue" -> Ok({ parsed with continuing = true }, rest)
        | "--resume" ->
            value
                option
                (fun text ->
                    RequestChecks.identity "--resume" text
                    |> Result.map (fun selector -> { parsed with resume = Some selector }))
                rest
        | "--output-format" ->
            value
                option
                (fun text ->
                    printFormat text
                    |> Result.map (fun format -> { parsed with format = Some format }))
                rest
        | "--workdir" -> value option (fun text -> Ok { parsed with workdir = Some text }) rest
        | "--provider" -> setting (fun binding text -> { binding with provider = Some text })
        | "--model" -> setting (fun binding text -> { binding with model = Some text })
        | "--effort" ->
            setting (fun binding text ->
                { binding with
                    reasoning_effort = Change.Set text
                })
        | "--permission-mode" ->
            value
                option
                (fun text ->
                    SessionPermissionMode.tryOfKey text
                    |> ofOption "--permission-mode must be auto, ask, plan, or bypass."
                    |> Result.map (fun mode ->
                        { parsed with
                            binding =
                                { parsed.binding with
                                    permission_mode = Some mode
                                }
                        }))
                rest
        | "--max-budget" ->
            value
                option
                (fun text -> budget text |> Result.map (fun tokens -> { parsed with budget = Some tokens }))
                rest
        | _ -> Error("Unknown option: " + option)

    let rec private collect (seen: Set<string>) (parsed: Parsed) =
        function
        | []
        | [ "--" ] -> Ok parsed
        | [ "--"; prompt ] when parsed.prompt.IsNone -> Ok { parsed with prompt = Some prompt }
        | "--" :: _ -> Error "Supply at most one positional prompt."
        | (argument: string) :: rest when argument.StartsWith("-", StringComparison.Ordinal) ->
            let option = optionName argument

            if seen.Contains option then
                Error("Duplicate option: " + argument)
            else
                parseOption option parsed rest
                |> Result.bind (fun (next, tail) -> collect (seen.Add option) next tail)
        | prompt :: rest when parsed.prompt.IsNone -> collect seen { parsed with prompt = Some prompt } rest
        | _ -> Error "Supply at most one positional prompt."

    let validateWorktreeId label id =
        WorktreeId.tryCreate id |> Result.mapError (fun reason -> label + " " + reason)

    let worktrees arguments =
        let usage =
            "Usage: galatea worktrees [list] [--json] or galatea worktrees apply <id> [--workdir <dir>] [--reclaim] [--json] or galatea worktrees prune [--id <id> | --all-sealed] [--json]"

        let rec prune request json =
            function
            | [] -> Ok(request, json)
            | "--json" :: rest when not json -> prune request true rest
            | "--all-sealed" :: rest when request = WorktreeRequest.Prune false ->
                prune (WorktreeRequest.Prune true) json rest
            | "--id" :: rest when request = WorktreeRequest.Prune false ->
                value "--id" (validateWorktreeId "--id") rest
                |> Result.bind (fun (id, rest) -> prune (WorktreeRequest.Reclaim id) json rest)
            | _ -> Error usage

        let rec apply id workdir reclaim json =
            function
            | [] ->
                AbsolutePath.tryCreate (defaultArg workdir (Directory.GetCurrentDirectory()))
                |> Result.bind (fun path ->
                    if Utf8.byteCount path.value > 4096 then
                        Error "--workdir must be at most 4096 UTF-8 bytes."
                    else
                        Ok(WorktreeRequest.Apply(id, path, reclaim), json))
            | "--workdir" :: rest when workdir.IsNone ->
                value "--workdir" (RequestChecks.nonBlank "--workdir" >> Result.bind HostFilePath.fullPath) rest
                |> Result.bind (fun (dir, rest) -> apply id (Some dir) reclaim json rest)
            | "--json" :: rest when not json -> apply id workdir reclaim true rest
            | "--reclaim" :: rest when not reclaim -> apply id workdir true json rest
            | _ -> Error usage

        match Array.toList arguments with
        | "worktrees" :: "apply" :: rest ->
            value "apply" (validateWorktreeId "id") rest
            |> Result.bind (fun (id, rest) -> apply id None false false rest)
        | [ "worktrees" ]
        | [ "worktrees"; "list" ] -> Ok(WorktreeRequest.List(None, None), false)
        | [ "worktrees"; "--json" ]
        | [ "worktrees"; "list"; "--json" ] -> Ok(WorktreeRequest.List(None, None), true)
        | "worktrees" :: "prune" :: rest -> prune (WorktreeRequest.Prune false) false rest
        | _ -> Error usage

    let debugRequest =
        function
        | [| "debug"; "request"; session |]
        | [| "debug"; "request"; session; "--json" |] as args when
            not (session.StartsWith("-", StringComparison.Ordinal))
            ->
            RequestChecks.identity "session" session
            |> Result.map (fun id -> id, args.Length = 4)
        | _ -> Error "Usage: galatea debug request <session> [--json]"

    let migrate arguments =
        let usage = "Usage: galatea migrate <old-dir> <new-dir> [--dry-run]"

        let finish dryRun dirs =
            match dirs with
            | [ oldDir; newDir ] ->
                result {
                    let! oldDir = RequestChecks.nonBlank "<old-dir>" oldDir
                    let! newDir = RequestChecks.nonBlank "<new-dir>" newDir

                    return
                        {
                            oldDirectory = oldDir
                            newDirectory = newDir
                            dryRun = dryRun
                        }
                }
            | _ -> Error usage

        let rec parse dryRun dirs =
            function
            | [] -> finish dryRun (List.rev dirs)
            | "--" :: rest -> finish dryRun (List.rev dirs @ rest)
            | "--dry-run" :: rest when not dryRun -> parse true dirs rest
            | (argument: string) :: _ when argument.StartsWith("-", StringComparison.Ordinal) -> Error usage
            | dir :: rest when List.length dirs < 2 -> parse dryRun (dir :: dirs) rest
            | _ -> Error usage

        match Array.toList arguments with
        | "migrate" :: rest -> parse false [] rest
        | _ -> Error usage

    let parse cwd arguments =
        result {
            let! parsed =
                collect
                    Set.empty
                    {
                        print = false
                        continuing = false
                        resume = None
                        format = None
                        prompt = None
                        binding = BindingRequest.empty
                        workdir = None
                        budget = None
                    }
                    (Array.toList arguments)

            do! check (not parsed.continuing || parsed.resume.IsNone) "--continue and --resume cannot be combined."
            do! check (parsed.print || parsed.format.IsNone) "--output-format requires --print."

            do!
                check
                    (parsed.print
                     || (parsed.prompt.IsNone
                         && parsed.budget.IsNone
                         && parsed.binding = BindingRequest.empty))
                    "A prompt and execution overrides require --print."

            do!
                check
                    (parsed.workdir.IsNone || parsed.print || parsed.continuing)
                    "--workdir requires --print or --continue."

            let! workdir =
                if parsed.print || parsed.continuing then
                    result {
                        let! path = HostFilePath.fullPathFrom cwd (defaultArg parsed.workdir cwd)
                        do! check (Directory.Exists path) ("Working directory does not exist: " + path)
                        let! resolved = HostFilePath.resolveRealPath path
                        return! AbsolutePath.tryCreate resolved
                    }
                else
                    AbsolutePath.tryCreate cwd

            let selection =
                match parsed.resume with
                | Some selector -> SessionSelection.Resume selector
                | None when parsed.continuing -> SessionSelection.ContinueWorkdir workdir
                | None -> SessionSelection.New

            if parsed.print then
                do!
                    RequestChecks.modelOptions
                        parsed.binding.provider
                        parsed.binding.model
                        (Change.apply None parsed.binding.reasoning_effort)

                return
                    CliInvocation.Print
                        {
                            selection = selection
                            format = defaultArg parsed.format PrintFormat.Text
                            prompt = parsed.prompt
                            binding =
                                { parsed.binding with
                                    workdir = parsed.workdir |> Option.map (fun _ -> workdir)
                                }
                            workdir = workdir
                            budget = parsed.budget
                        }
            else
                do! check (selection <> SessionSelection.New) "Specify --print, --continue, or --resume."
                return CliInvocation.Attach selection
        }
