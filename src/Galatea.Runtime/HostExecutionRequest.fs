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

    let decode (root: JsonElement) =
        let names = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

        if
            names.Length <> (Set.ofList names).Count
            || names
               |> List.exists (fun n -> not (List.contains n [ "read"; "write"; "network"; "unrestricted" ]))
        then
            invalidOp "Invalid permission fields."

        let paths (name: string) =
            match root.TryGetProperty name with
            | false, _ -> []
            | true, value ->
                let paths =
                    value.EnumerateArray()
                    |> Seq.map (fun item -> item.GetString() |> nonNull)
                    |> Seq.toList

                if paths.Length > 32 then
                    invalidOp "At most 32 paths are permitted per access mode."

                paths
                |> List.map (fun path ->
                    if
                        String.IsNullOrWhiteSpace path
                        || path.Contains '\000'
                        || not (Path.IsPathFullyQualified path)
                    then
                        invalidOp "Permission paths must be absolute, nonempty paths without NUL."

                    Path.GetFullPath path)
                |> List.distinct
                |> List.sort

        let flag (name: string) =
            match root.TryGetProperty name with
            | false, _ -> false
            | true, value -> value.GetBoolean()

        let permissions =
            { read = paths "read"
              write = paths "write"
              network = flag "network"
              unrestricted = flag "unrestricted" }

        if
            permissions.unrestricted
            && (not permissions.read.IsEmpty
                || not permissions.write.IsEmpty
                || permissions.network)
        then
            invalidOp "Unrestricted mode cannot be combined with resource grants."

        permissions

    let describe permissions =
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

    // Retained arguments keep their original meaning. Never widen an old restricted request.
    let requireAccountAccess request =
        if request.permissions.unrestricted then
            Ok request
        else
            Error
                "Per-command resource grants are no longer supported. Use the task's configured Docker Sandbox. Host execution requires explicit permissions.unrestricted:true and approval."

    let decode (arguments: ExactText) =
        try
            use document = JsonDocument.Parse(ExactText.value arguments)
            let root = document.RootElement
            let fields = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList
            let required = [ "command"; "cwd"; "operation"; "reason"; "target" ]
            let allowed = [ "wait_ms"; "permissions" ] @ required

            if
                fields.Length <> (Set.ofList fields).Count
                || not (required |> List.forall (fun name -> List.contains name fields))
                || not (fields |> List.forall (fun name -> List.contains name allowed))
            then
                invalidOp
                    "Host run requires operation, target, command, cwd, reason, and optional permissions and wait_ms."

            let text name =
                let value = root.GetProperty(name: string).GetString() |> nonNull

                if String.IsNullOrWhiteSpace value || value.Contains '\000' then
                    invalidOp (name + " must be nonempty text without NUL.")

                value

            if text "operation" <> "run" || text "target" <> "host" then
                invalidOp "Expected run with target host."

            let request =
                { command = text "command"
                  workingDirectory = text "cwd"
                  reason = text "reason"
                  permissions =
                    match root.TryGetProperty "permissions" with
                    | false, _ -> HostPermissions.restricted
                    | true, value -> HostPermissions.decode value }

            if not (Path.IsPathFullyQualified request.workingDirectory) then
                invalidOp "Host cwd must be absolute."

            if Utf8.byteCount (ExactText.value arguments) > 8192 then
                invalidOp "Host command arguments exceed 8192 UTF-8 bytes."

            Ok request
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException
        | :? ArgumentException as error -> Error error.Message

    let decodeForExecution arguments =
        decode arguments |> Result.bind requireAccountAccess

    let decodeInput (arguments: ExactText) =
        try
            use document = JsonDocument.Parse(ExactText.value arguments)
            let root = document.RootElement
            let fields = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

            if
                fields.Length <> (Set.ofList fields).Count
                || fields
                   |> List.exists (fun field ->
                       not (List.contains field [ "operation"; "session"; "input"; "eof"; "reason"; "wait_ms" ]))
            then
                invalidOp "Invalid host input fields."

            if root.GetProperty("operation").GetString() <> "interact" then
                invalidOp "Expected interact."

            let reason = root.GetProperty("reason").GetString() |> nonNull

            if String.IsNullOrWhiteSpace reason then
                invalidOp "Host input needs a reason."

            let input =
                { session = root.GetProperty("session").GetString() |> nonNull
                  text =
                    match root.TryGetProperty "input" with
                    | false, _ -> ""
                    | true, value -> value.GetString() |> nonNull
                  eof =
                    match root.TryGetProperty "eof" with
                    | false, _ -> false
                    | true, value -> value.GetBoolean() }

            if Utf8.byteCount input.text > 4096 || Utf8.byteCount reason > 1024 then
                invalidOp "Host input or reason exceeds its review limit."

            if not input.eof && not (List.contains "input" fields) then
                invalidOp "No input or EOF was requested."

            Ok(input, reason)
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException
        | :? ArgumentException as error -> Error error.Message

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
