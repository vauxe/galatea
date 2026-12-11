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

type internal MigrateOptions =
    {
        oldDirectory: string
        newDirectory: string
        dryRun: bool
    }

[<RequireQualifiedAccess>]
type internal AuthAction =
    | Login of requestConsent: bool
    | Status
    | Models
    | Logout

[<RequireQualifiedAccess>]
type internal CliInvocation =
    | Help
    | Usage
    | Open
    | Setup
    | Attach of SessionSelection
    | Print of PrintOptions
    | Auth of action: AuthAction * path: string option
    | Backup of destination: string
    | Restore of source: string
    | Migrate of MigrateOptions
    | Worktrees of request: WorktreeRequest * json: bool
    | Status of watch: bool * json: bool
    | Delete of session: string * force: bool
    | List
    | Stop of selector: string option
    | Host of background: bool

module internal CliArgs =
    let private isOption (argument: string) =
        argument.StartsWith("-", StringComparison.Ordinal)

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
        | value :: rest when not (isOption value) -> action value |> Result.map (fun parsed -> parsed, rest)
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
        | argument :: rest when isOption argument ->
            let option = optionName argument

            if seen.Contains option then
                Error("Duplicate option: " + argument)
            else
                parseOption option parsed rest
                |> Result.bind (fun (next, tail) -> collect (seen.Add option) next tail)
        | prompt :: rest when parsed.prompt.IsNone -> collect seen { parsed with prompt = Some prompt } rest
        | _ -> Error "Supply at most one positional prompt."

    let private validateWorktreeId label id =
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
        | [ "worktrees"; "list" ] -> Ok(WorktreeRequest.List None, false)
        | [ "worktrees"; "--json" ]
        | [ "worktrees"; "list"; "--json" ] -> Ok(WorktreeRequest.List None, true)
        | "worktrees" :: "prune" :: rest -> prune (WorktreeRequest.Prune false) false rest
        | _ -> Error usage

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
            | argument :: _ when isOption argument -> Error usage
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

    let private auth action path =
        let parsedAction =
            match action with
            | "login" -> Ok(AuthAction.Login false)
            | "consent" -> Ok(AuthAction.Login true)
            | "status" -> Ok AuthAction.Status
            | "models" -> Ok AuthAction.Models
            | "logout" -> Ok AuthAction.Logout
            | _ -> Error "Unknown authentication action. Run galatea auth --help for available commands."

        result {
            let! action = parsedAction

            match path with
            | Some(file: string) when not (Path.IsPathFullyQualified file) ->
                return! Error "Authentication file must be absolute."
            | _ -> return CliInvocation.Auth(action, path)
        }

    let command arguments =
        match Array.toList arguments with
        | [ "help" ]
        | [ "auth" ] -> Ok CliInvocation.Help
        | _ when isHelp arguments -> Ok CliInvocation.Help
        | [] -> Ok CliInvocation.Open
        | [ "setup" ] -> Ok CliInvocation.Setup
        | "setup" :: _ -> Error "Usage: galatea setup"
        | [ "auth"; action ] -> auth action None
        | [ "auth"; action; path ] -> auth action (Some path)
        | [ "attach" ] -> Ok(CliInvocation.Attach SessionSelection.New)
        | [ "attach"; selector ] when not (isOption selector) ->
            Ok(CliInvocation.Attach(SessionSelection.Resume selector))
        | "attach" :: _ -> Error "Usage: galatea attach [session]"
        | [ "backup"; destination ] when not (isOption destination) -> Ok(CliInvocation.Backup destination)
        | "backup" :: _ -> Error "Usage: galatea backup <destination>"
        | [ "restore"; source ] when not (isOption source) -> Ok(CliInvocation.Restore source)
        | "restore" :: _ -> Error "Usage: galatea restore <source>"
        | "migrate" :: _ -> migrate arguments |> Result.map CliInvocation.Migrate
        | "worktrees" :: _ -> worktrees arguments |> Result.map CliInvocation.Worktrees
        | [ "status" ] -> Ok(CliInvocation.Status(false, false))
        | [ "status"; "--watch" ] -> Ok(CliInvocation.Status(true, false))
        | [ "status"; "--json" ] -> Ok(CliInvocation.Status(false, true))
        | [ "status"; "--json"; "--watch" ]
        | [ "status"; "--watch"; "--json" ] -> Ok(CliInvocation.Status(true, true))
        | "status" :: _ -> Error "Usage: galatea status [--watch] [--json]"
        | [ "delete"; session ] when not (isOption session) -> Ok(CliInvocation.Delete(session, false))
        | [ "delete"; "--force"; session ]
        | [ "delete"; session; "--force" ] when not (isOption session) -> Ok(CliInvocation.Delete(session, true))
        | "delete" :: _ -> Error "Usage: galatea delete <session> [--force]"
        | [ "list" ] -> Ok CliInvocation.List
        | [ "stop" ] -> Ok(CliInvocation.Stop None)
        | [ "stop"; selector ] when not (isOption selector) -> Ok(CliInvocation.Stop(Some selector))
        | "stop" :: _ -> Error "Usage: galatea stop [session]"
        | [ "host" ] -> Ok(CliInvocation.Host false)
        | [ "host"; "--background" ] -> Ok(CliInvocation.Host true)
        | args when List.exists isOption args -> parse (Directory.GetCurrentDirectory()) arguments
        | _ -> Ok CliInvocation.Usage
