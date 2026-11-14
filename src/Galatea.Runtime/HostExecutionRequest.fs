namespace Galatea.Runtime

open System
open System.IO
open System.Text.Json
open Galatea.Core
open Galatea.Json

/// Shape of the `permissions` argument. The field name is the JSON member name.
/// Host execution always has unrestricted backend account access, so the only valid value is true.
type HostAccessArguments = { unrestricted: bool }

module HostAccess =
    /// The only access host execution can have.
    let granted = { unrestricted = true }

    let describe = "Unrestricted backend account access and inherited environment."

    let validate (access: HostAccessArguments option) =
        match access with
        | Some { unrestricted = true } -> Ok()
        | _ ->
            Error
                "Host execution requires explicit permissions.unrestricted:true and approval. Per-command resource grants are not supported. Use the task's configured Docker Sandbox."

type HostExecutionRequest =
    { command: string
      workingDirectory: string
      reason: string }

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
          permissions: HostAccessArguments option
          wait_ms: int option }

    /// Shape of a host `interact` request. Field names are the JSON member names.
    type HostInteractArguments =
        { operation: string
          session: string
          input: string option
          eof: bool option
          reason: string
          wait_ms: int option }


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
            HostAccess.validate dto.permissions
            |> Result.bind (fun () ->
                if not (Path.IsPathFullyQualified cwd) then
                    Error "$.cwd must be absolute."
                elif Utf8.byteCount raw > 8192 then
                    Error "Host command arguments exceed 8192 UTF-8 bytes."
                else
                    let request: HostExecutionRequest =
                        { command = command
                          workingDirectory = cwd
                          reason = reason }

                    Ok request))

    let decode (arguments: ExactText) =
        let raw = ExactText.value arguments
        StrictJson.decode<HostRunArguments> raw |> Result.bind (validateRun raw)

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
                HostAccess.describe
                action.workspace
                request.workingDirectory
                request.reason
                request.command

        if Utf8.byteCount text > maximumQuestionBytes then
            invalidOp "The complete host approval question exceeds its presentation limit."

        { id = id
          text = text
          options = [ "Deny"; HostExecutionRequest.approvalAnswer ] }
