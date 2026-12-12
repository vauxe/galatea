namespace Galatea.App

open Galatea.Core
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
    | Fork of source: SessionSelection * title: string option

    member this.continuationDirectory =
        match this with
        | SessionSelection.ContinueWorkdir directory
        | SessionSelection.Fork(SessionSelection.ContinueWorkdir directory, _) -> Some directory
        | _ -> None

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
        creation: SessionSetup
        jsonSchema: string option
        command: CommandIdentity option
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
    | Open of SessionSetup
    | Setup
    | Attach of SessionSelection * BindingRequest
    | Print of PrintOptions
    | NewCommand
    | Result of storeId: string * query: RunRequest
    | Auth of action: AuthAction * path: string option
    | PendingApply
    | ReconcileApply of claim: string
    | PendingEdits
    | ReconcileEdit of taskId: string * expected: string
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
            fork: bool
            format: PrintFormat option
            prompt: string option
            binding: BindingRequest
            workdir: string option
            budget: int64 option
            creation: SessionSetup
            jsonSchema: string option
            command: CommandIdentity option
        }

    let private value option inlineValue rest action =
        let parse text tail =
            action text |> Result.map (fun parsed -> parsed, tail)

        match inlineValue, rest with
        | Some text, tail -> parse text tail
        | None, text :: tail when not (isOption text) -> parse text tail
        | _ -> Error(option + " requires a value.")

    let private commandIdentity (raw: string) =
        match raw.Split('/') with
        | [| storeId; commandId |] when Guid.TryParseExact(storeId, "N") |> fst ->
            RequestChecks.identity "Command ID" commandId
            |> Result.map (fun _ ->
                {
                    storeId = storeId
                    commandId = commandId
                })
        | _ -> Error "Use a store-scoped ID from galatea new-command."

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
        | "-w" -> "--worktree"
        | "-n" -> "--name"
        | option -> option

    let private repeatableOption =
        function
        | "--add-dir"
        | "--add-dir-ro" -> true
        | _ -> false

    let private existingDirectory cwd label path =
        result {
            let! path = HostFilePath.fullPathFrom cwd path
            do! check (Directory.Exists path) ($"{label} does not exist: {path}")
            let! resolved = HostFilePath.resolveRealPath path
            return! AbsolutePath.tryCreate resolved
        }

    let private parseOption cwd argument option inlineValue (parsed: Parsed) rest =
        let optionValue = value option inlineValue rest

        let switch next =
            match inlineValue with
            | Some _ -> Error(option + " does not take a value.")
            | None -> Ok(next, rest)

        let setting action =
            optionValue (fun text ->
                Ok
                    { parsed with
                        binding = action parsed.binding text
                    })

        let setSessionPrompt raw text =
            result {
                do!
                    check
                        parsed.creation.instructions.IsNone
                        "--system-prompt and --append-system-prompt cannot be combined."

                do! RequestChecks.instructionText option text

                return
                    { parsed with
                        creation =
                            { parsed.creation with
                                instructions = Some text
                                raw_prompt = Some raw
                            }
                    }
            }

        match option with
        | "--print" -> switch { parsed with print = true }
        | "--continue" -> switch { parsed with continuing = true }
        | "--fork" -> switch { parsed with fork = true }
        | "--name" ->
            optionValue (fun title ->
                result {
                    let! title = RequestChecks.nonBlank "--name" title

                    do!
                        check
                            (RequestChecks.utf8Length title
                             |> Option.exists (fun length -> length <= SessionSummary.maxDisplayBytes))
                            $"--name must be valid UTF-8 and at most {SessionSummary.maxDisplayBytes} bytes."

                    return
                        { parsed with
                            creation =
                                { parsed.creation with
                                    title = Some title
                                }
                        }
                })
        | "--worktree" ->
            switch
                { parsed with
                    creation =
                        { parsed.creation with
                            worktree = Some true
                        }
                }
        | "--resume" ->
            optionValue (fun text ->
                RequestChecks.identity "--resume" text
                |> Result.map (fun selector -> { parsed with resume = Some selector }))
        | "--output-format" ->
            optionValue (fun text ->
                printFormat text
                |> Result.map (fun format -> { parsed with format = Some format }))
        | "--workdir" -> optionValue (fun text -> Ok { parsed with workdir = Some text })
        | "--add-dir"
        | "--add-dir-ro" ->
            let access =
                if option = "--add-dir" then
                    WorkspaceAccess.ReadWrite
                else
                    WorkspaceAccess.ReadOnly

            optionValue (fun text ->
                result {
                    let extraDirs = defaultArg parsed.creation.extra_dirs []

                    do!
                        check
                            (extraDirs.Length < ClientLimits.maxExtraDirs)
                            $"Specify at most {ClientLimits.maxExtraDirs} extra directories."

                    let! text = RequestChecks.nonBlank option text
                    let! path = existingDirectory cwd "Extra directory" text

                    do!
                        check
                            (not (isNull (Path.GetDirectoryName path.value)))
                            $"Extra directory '{path.value}' must be a non-root path."

                    do!
                        check
                            (extraDirs
                             |> List.forall (fun { path = other } -> not (HostFilePath.samePath path.value other)))
                            $"Extra directory '{path.value}' duplicates another extra directory."

                    return
                        { parsed with
                            creation =
                                { parsed.creation with
                                    extra_dirs = Some({ path = path.value; access = access } :: extraDirs)
                                }
                        }
                })
        | "--provider" -> setting (fun binding text -> { binding with provider = Some text })
        | "--model" -> setting (fun binding text -> { binding with model = Some text })
        | "--command-id" ->
            optionValue (fun text ->
                commandIdentity text
                |> Result.map (fun key -> { parsed with command = Some key }))
        | "--json-schema" -> optionValue (fun text -> Ok { parsed with jsonSchema = Some text })
        | "--effort" ->
            setting (fun binding text ->
                { binding with
                    reasoning_effort = Change.Set text
                })
        | "--profile" ->
            optionValue (fun text ->
                RequestChecks.profileName option text
                |> Result.map (fun profile ->
                    { parsed with
                        creation =
                            { parsed.creation with
                                profile = Some profile
                            }
                    }))
        | "--system-prompt" -> optionValue (setSessionPrompt true)
        | "--append-system-prompt" -> optionValue (setSessionPrompt false)
        | "--tools" ->
            optionValue (fun text ->
                let names =
                    if text = "" then
                        []
                    else
                        text.Split(',') |> Array.map _.Trim() |> Array.toList

                let tools = Some names

                RequestChecks.toolNames option tools
                |> Result.map (fun () ->
                    { parsed with
                        binding = { parsed.binding with tools = tools }
                    }))
        | "--escalation" ->
            optionValue (fun text ->
                EscalationPolicy.tryOfKey text
                |> ofOption "--escalation must be auto, ask, or deny."
                |> Result.map (fun policy ->
                    { parsed with
                        binding =
                            { parsed.binding with
                                escalation = Some policy
                            }
                    }))
        | "--permission-mode" ->
            optionValue (fun text ->
                PermissionMode.tryOfKey text
                |> ofOption "--permission-mode must be plan, default, or bypass."
                |> Result.map (fun mode ->
                    { parsed with
                        binding =
                            { parsed.binding with
                                permission_mode = Some mode
                            }
                    }))
        | "--max-budget" ->
            optionValue (fun text -> budget text |> Result.map (fun tokens -> { parsed with budget = Some tokens }))
        | _ -> Error("Unknown option: " + argument)

    let rec private collect cwd (seen: Set<string>) (parsed: Parsed) =
        function
        | []
        | [ "--" ] -> Ok parsed
        | [ "--"; prompt ] when parsed.prompt.IsNone -> Ok { parsed with prompt = Some prompt }
        | "--" :: _ -> Error "Supply at most one positional prompt."
        | argument :: rest when isOption argument ->
            let option, inlineValue =
                match argument.Split('=', 2) with
                | [| option; text |] -> optionName option, Some text
                | _ -> optionName argument, None

            if seen.Contains option && not (repeatableOption option) then
                Error("Duplicate option: " + argument)
            else
                parseOption cwd argument option inlineValue parsed rest
                |> Result.bind (fun (next, tail) -> collect cwd (seen.Add option) next tail)
        | prompt :: rest when parsed.prompt.IsNone -> collect cwd seen { parsed with prompt = Some prompt } rest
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
                value "--id" None rest (validateWorktreeId "--id")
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
                value "--workdir" None rest (RequestChecks.nonBlank "--workdir" >> Result.bind HostFilePath.fullPath)
                |> Result.bind (fun (dir, rest) -> apply id (Some dir) reclaim json rest)
            | "--json" :: rest when not json -> apply id workdir reclaim true rest
            | "--reclaim" :: rest when not reclaim -> apply id workdir true json rest
            | _ -> Error usage

        match Array.toList arguments with
        | "worktrees" :: "apply" :: rest ->
            value "apply" None rest (validateWorktreeId "id")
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
                    cwd
                    Set.empty
                    {
                        print = false
                        continuing = false
                        resume = None
                        fork = false
                        format = None
                        prompt = None
                        binding = BindingRequest.empty
                        workdir = None
                        budget = None
                        creation = SessionSetup.empty
                        jsonSchema = None
                        command = None
                    }
                    (Array.toList arguments)

            let headless = parsed.print
            let reusing = parsed.continuing || parsed.resume.IsSome
            let worktree = parsed.creation.worktree = Some true

            let creationOptions =
                parsed.creation.profile.IsSome || parsed.creation.instructions.IsSome

            do! check (not parsed.continuing || parsed.resume.IsNone) "--continue and --resume cannot be combined."

            do! check (not parsed.fork || reusing) "--fork requires --continue or --resume."
            do! check (not parsed.fork || not worktree) "--fork cannot be combined with --worktree."
            do! check (not worktree || not reusing) "--worktree cannot be combined with --continue or --resume."

            do!
                check
                    (not reusing || parsed.fork || parsed.creation.title.IsNone)
                    "--name with --continue or --resume requires --fork. To rename an existing Session, use /rename."

            do!
                check
                    (not creationOptions || not reusing)
                    "--profile, --system-prompt, and --append-system-prompt require a new Session."

            do!
                check
                    (headless || not reusing || parsed.creation.extra_dirs.IsNone)
                    "--add-dir and --add-dir-ro with --continue or --resume require --print."

            do! check (headless || parsed.format.IsNone) "--output-format requires --print."
            do! check (headless || parsed.command.IsNone) "--command-id requires --print."
            do! check (parsed.command.IsNone || not parsed.fork) "Fork before using --command-id."
            do! check (headless || parsed.jsonSchema.IsNone) "--json-schema requires --print."

            do!
                parsed.jsonSchema
                |> traverseOption (
                    JsonSchema.validateSchema
                    >> Result.mapError (fun reason -> "--json-schema: " + reason)
                )
                |> Result.map ignore

            do!
                RequestChecks.modelOptions
                    parsed.binding.provider
                    parsed.binding.model
                    (Change.apply None parsed.binding.reasoning_effort)

            let modelOverride =
                parsed.binding.provider.IsSome
                || parsed.binding.model.IsSome
                || parsed.binding.reasoning_effort <> Change.Keep

            do!
                check
                    (headless
                     || (parsed.prompt.IsNone
                         && parsed.budget.IsNone
                         && not creationOptions
                         && parsed.binding.tools.IsNone))
                    "A prompt, budget, creation options and tool overrides require --print."

            do!
                check
                    (headless || not modelOverride || parsed.resume.IsSome)
                    "Model overrides require --print or --resume."

            do!
                check
                    (parsed.workdir.IsNone || headless || reusing)
                    "--workdir requires --print, --resume or --continue."

            let extraDirs = defaultArg parsed.creation.extra_dirs []

            let! workdir =
                if
                    headless
                    || parsed.continuing
                    || parsed.workdir.IsSome
                    || worktree
                    || not extraDirs.IsEmpty
                then
                    existingDirectory cwd "Working directory" (defaultArg parsed.workdir cwd)
                else
                    AbsolutePath.tryCreate cwd

            if
                not reusing
                && not worktree
                && (extraDirs
                    |> List.exists (fun { path = path } -> HostFilePath.samePath workdir.value path))
            then
                return! Error $"An extra directory duplicates the working directory '{workdir.value}'."

            let selection =
                let source =
                    match parsed.resume with
                    | Some selector -> SessionSelection.Resume selector
                    | None when parsed.continuing -> SessionSelection.ContinueWorkdir workdir
                    | None -> SessionSelection.New

                if parsed.fork then
                    SessionSelection.Fork(source, parsed.creation.title)
                else
                    source

            let creation =
                { parsed.creation with
                    extra_dirs = parsed.creation.extra_dirs |> Option.map List.rev
                }

            let binding =
                { parsed.binding with
                    workdir =
                        if parsed.continuing then
                            None
                        else
                            parsed.workdir |> Option.map (fun _ -> workdir)
                }

            if headless then
                let options =
                    {
                        selection = selection
                        format = defaultArg parsed.format PrintFormat.Text
                        prompt = parsed.prompt
                        binding =
                            { binding with
                                extra_dirs = if reusing then creation.extra_dirs else None
                            }
                        workdir = workdir
                        budget = parsed.budget
                        creation = if reusing then SessionSetup.empty else creation
                        jsonSchema = parsed.jsonSchema
                        command = parsed.command
                    }

                return CliInvocation.Print options
            elif selection = SessionSelection.New then
                do!
                    check
                        (worktree
                         || creation.extra_dirs.IsSome
                         || creation.title.IsSome
                         || parsed.binding <> BindingRequest.empty)
                        "Specify --print, --continue, --resume, --worktree, --name, or an extra directory."

                let binding =
                    { parsed.binding with
                        workdir = if worktree then Some workdir else None
                        extra_dirs = creation.extra_dirs
                    }

                return CliInvocation.Open(SessionSetup.withBinding binding creation)
            else
                return CliInvocation.Attach(selection, binding)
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
        | [] -> Ok(CliInvocation.Open SessionSetup.empty)
        | [ "setup" ] -> Ok CliInvocation.Setup
        | "setup" :: _ -> Error "Usage: galatea setup"
        | [ "auth"; action ] -> auth action None
        | [ "auth"; action; path ] -> auth action (Some path)
        | [ "attach" ] -> Ok(CliInvocation.Attach(SessionSelection.New, BindingRequest.empty))
        | [ "attach"; selector ] when not (isOption selector) ->
            Ok(CliInvocation.Attach(SessionSelection.Resume selector, BindingRequest.empty))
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
        | [ "pending-apply" ] -> Ok CliInvocation.PendingApply
        | [ "reconcile-apply"; claim ] when Guid.TryParseExact(claim, "N") |> fst ->
            Ok(CliInvocation.ReconcileApply claim)
        | "reconcile-apply" :: _ -> Error "Usage: galatea reconcile-apply <claim-id>"
        | [ "pending-edits" ] -> Ok CliInvocation.PendingEdits
        | [ "reconcile-edit"; id; expected ] when
            Guid.TryParseExact(id, "N") |> fst
            && (expected = "missing"
                || (expected.Length = 64 && Seq.forall Uri.IsHexDigit expected))
            ->
            Ok(CliInvocation.ReconcileEdit(id, expected))
        | "reconcile-edit" :: _ -> Error "Usage: galatea reconcile-edit <task-id> <sha256|missing>"
        | [ "new-command" ] -> Ok CliInvocation.NewCommand
        | [ "result"; raw ] ->
            commandIdentity raw
            |> Result.map (fun key ->
                CliInvocation.Result(key.storeId, RunRequest.Lookup(RunKey.Command key.commandId)))
        | [ "result"; "--input"; raw ] ->
            commandIdentity raw
            |> Result.map (fun key -> CliInvocation.Result(key.storeId, RunRequest.Lookup(RunKey.Input key.commandId)))
        | [ "resume-run"; raw ] ->
            commandIdentity raw
            |> Result.map (fun key -> CliInvocation.Result(key.storeId, RunRequest.Resume(key.storeId, key.commandId)))
        | [ "list" ] -> Ok CliInvocation.List
        | [ "stop" ] -> Ok(CliInvocation.Stop None)
        | [ "stop"; selector ] when not (isOption selector) -> Ok(CliInvocation.Stop(Some selector))
        | "stop" :: _ -> Error "Usage: galatea stop [session]"
        | [ "host" ] -> Ok(CliInvocation.Host false)
        | [ "host"; "--background" ] -> Ok(CliInvocation.Host true)
        | "host" :: _ -> Error "Usage: galatea host [--background]"
        | args when List.exists isOption args -> parse (Directory.GetCurrentDirectory()) arguments
        | _ -> Ok CliInvocation.Usage
