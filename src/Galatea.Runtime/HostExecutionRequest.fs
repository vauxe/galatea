namespace Galatea.Runtime

open System
open System.IO
open System.Text.Json
open Galatea.Core

/// Retained permission profiles include historical native requests; new execution requires explicit account access.
type HostPermissions =
    { read: string list
      write: string list
      network: bool
      unrestricted: bool }

module HostPermissions =
    let restricted =
        { read = []
          write = []
          network = false
          unrestricted = false }

    /// Shape of the `permissions` argument. Field names are the JSON member names.
    /// The restricted members `read`, `write`, and `network` remain readable for retained requests.
    type HostPermissionsArguments =
        { read: string list option
          write: string list option
          network: bool option
          unrestricted: bool option }


    let private validatePaths path (paths: string list option) =
        match paths with
        | None -> Ok []
        | Some paths when paths.Length > 32 -> Error(path + " must contain at most 32 paths.")
        | Some paths ->
            let invalid =
                paths
                |> List.tryFindIndex (fun item ->
                    String.IsNullOrWhiteSpace item
                    || item.Contains '\000'
                    || not (Path.IsPathFullyQualified item))

            match invalid with
            | Some index -> Error(sprintf "%s[%d] must be an absolute, nonempty path without NUL." path index)
            | None -> paths |> List.map Path.GetFullPath |> List.distinct |> List.sort |> Ok

    let internal validate path (dto: HostPermissionsArguments) =
        validatePaths (path + ".read") dto.read
        |> Result.bind (fun read ->
            validatePaths (path + ".write") dto.write
            |> Result.bind (fun write ->
                let permissions: HostPermissions =
                    { read = read
                      write = write
                      network = Option.defaultValue false dto.network
                      unrestricted = Option.defaultValue false dto.unrestricted }

                if
                    permissions.unrestricted
                    && (not read.IsEmpty || not write.IsEmpty || permissions.network)
                then
                    Error(path + ".unrestricted cannot be combined with resource grants.")
                else
                    Ok permissions))

    let decode (root: JsonElement) =
        StrictJson.decodeElement<HostPermissionsArguments> root
        |> Result.bind (validate "$")

    let describe (permissions: HostPermissions) =
        if permissions.unrestricted then
            "Unrestricted backend account access and inherited environment."
        else
            sprintf
                "Native sandbox; network %s. Extra read: %s. Extra write: %s. Backend credentials are not inherited."
                (if permissions.network then "enabled" else "disabled")
                (String.concat ", " permissions.read)
                (String.concat ", " permissions.write)

type HostExecutionRequest =
    { command: string
      workingDirectory: string
      reason: string
      permissions: HostPermissions }

type HostInput =
    { session: string
      text: string
      eof: bool }

/// Transient view of retained Call arguments. Only workspace and launch references are durable metadata.
[<RequireQualifiedAccess>]
type HostExecutionAction =
    | Run of request: HostExecutionRequest * workspace: string
    | Input of launch: CallId * request: HostExecutionRequest * workspace: string * input: HostInput

    member this.request =
        match this with
        | Run(request, _)
        | Input(_, request, _, _) -> request

    member this.workspace =
        match this with
        | Run(_, workspace)
        | Input(_, _, workspace, _) -> workspace

    member this.launch =
        match this with
        | Run _ -> None
        | Input(launch, _, _, _) -> Some launch

    member this.input =
        match this with
        | Run _ -> None
        | Input(_, _, _, input) -> Some input

module HostExecutionRequest =
    let approvalAnswer = "Approve once"

    /// Shape of a host `run` request. Field names are the JSON member names.
    type HostRunArguments =
        { operation: string
          target: string
          command: string
          cwd: string
          reason: string
          permissions: HostPermissions.HostPermissionsArguments option
          wait_ms: int option }

    /// Shape of a host `interact` request. Field names are the JSON member names.
    type HostInteractArguments =
        { operation: string
          session: string
          input: string option
          eof: bool option
          reason: string
          wait_ms: int option }


    // Retained arguments keep their original meaning. Never widen an old restricted request.
    let requireAccountAccess (request: HostExecutionRequest) =
        if request.permissions.unrestricted then
            Ok request
        else
            Error
                "Per-command resource grants are no longer supported. Use the task's configured Docker Sandbox. Host execution requires explicit permissions.unrestricted:true and approval."

    let private text path (value: string) =
        if String.IsNullOrWhiteSpace value || value.Contains '\000' then
            Error(path + " must be nonempty text without NUL.")
        else
            Ok value

    let private validateRun (raw: string) (dto: HostRunArguments) =
        text "$.operation" dto.operation
        |> Result.bind (fun operation ->
            text "$.target" dto.target
            |> Result.bind (fun target ->
                if operation <> "run" || target <> "host" then
                    Error "$.operation must be run with $.target host."
                else
                    Ok()))
        |> Result.bind (fun () ->
            text "$.command" dto.command
            |> Result.bind (fun command ->
                text "$.cwd" dto.cwd
                |> Result.bind (fun cwd ->
                    text "$.reason" dto.reason |> Result.map (fun reason -> command, cwd, reason))))
        |> Result.bind (fun (command, cwd, reason) ->
            match dto.permissions |> Option.map (HostPermissions.validate "$.permissions") with
            | Some(Error error) -> Error error
            | permissions ->
                if not (Path.IsPathFullyQualified cwd) then
                    Error "$.cwd must be absolute."
                elif Utf8.byteCount raw > 8192 then
                    Error "Host command arguments exceed 8192 UTF-8 bytes."
                else
                    let request: HostExecutionRequest =
                        { command = command
                          workingDirectory = cwd
                          reason = reason
                          permissions =
                            match permissions with
                            | Some(Ok value) -> value
                            | _ -> HostPermissions.restricted }

                    Ok request)

    let decode (arguments: ExactText) =
        let raw = ExactText.value arguments
        StrictJson.decode<HostRunArguments> raw |> Result.bind (validateRun raw)

    let decodeForExecution arguments =
        decode arguments |> Result.bind requireAccountAccess

    let private validateInput (dto: HostInteractArguments) =
        if dto.operation <> "interact" then
            Error "$.operation must be interact."
        elif String.IsNullOrWhiteSpace dto.reason then
            Error "$.reason must explain the input."
        else
            let input =
                { session = dto.session
                  text = Option.defaultValue "" dto.input
                  eof = Option.defaultValue false dto.eof }

            if Utf8.byteCount input.text > 4096 || Utf8.byteCount dto.reason > 1024 then
                Error "$.input or $.reason exceeds its review limit."
            elif not input.eof && dto.input.IsNone then
                Error "$.input or $.eof must be provided."
            else
                Ok(input, dto.reason)

    let decodeInput (arguments: ExactText) =
        StrictJson.decode<HostInteractArguments> (ExactText.value arguments)
        |> Result.bind validateInput

module HostExecutionAction =
    // Independent presentation bound; launch arguments plus full stdin and scope fit without truncation.
    let maximumQuestionBytes = 32_768

    let question id (action: HostExecutionAction) =
        let request = action.request

        let effect =
            match action.input with
            | None -> "Run this command once"
            | Some input ->
                sprintf "Send this exact input once to process %s (EOF: %b):\n%s" input.session input.eof input.text

        let text =
            sprintf
                "%s on the backend host (%s)?\n%s\nWorkspace: %s\nDirectory: %s\nReason: %s\nCommand:\n%s"
                effect
                Environment.MachineName
                (HostPermissions.describe request.permissions)
                action.workspace
                request.workingDirectory
                request.reason
                request.command

        if Utf8.byteCount text > maximumQuestionBytes then
            invalidOp "The complete host approval question exceeds its presentation limit."

        { id = id
          text = text
          options = [ "Deny"; HostExecutionRequest.approvalAnswer ] }
