namespace Galatea.App

open System
open System.Text.Json
open System.Threading
open Galatea.Core
open Galatea.Runtime

module internal ShellCommandCheck =
    let private require =
        function
        | Ok value -> value
        | Error reason -> invalidOp (sprintf "%A" reason)

    let create localLimits limits authority (store: Store) (backend: ShellWorker.Backend) =
        let declaration =
            BuiltinTools.declaration "shell" "Execute a configured command check in the sandbox." "{}"

        let body value = Content.text limits value |> require
        let problem value = Problem.create (body value)

        let request (call: ToolRequest) =
            let value =
                MachineJson.parseObject "command check arguments" (ExactText.value call.arguments)
                |> require

            for field in value.EnumerateObject() do
                if field.Name <> "command" && field.Name <> "workdir" then
                    invalidOp "Unknown command check field."

            let command = value.GetProperty "command" |> ProviderJson.asString

            if String.IsNullOrWhiteSpace command then
                invalidOp "A command check needs a command."

            command, ProviderJson.optionalString value "workdir"

        let result snapshot =
            let bytes = ShellSnapshot.output snapshot

            let reference =
                store.RetainContent(limits.maxReferencedBytes, "application/octet-stream", None, bytes)
                |> require

            let conclusive =
                match ShellSnapshot.commandState snapshot, ShellSnapshot.captureState snapshot with
                | ShellCommandState.Exited _, ShellCaptureState.Complete -> ShellSnapshot.ownershipComplete snapshot
                | _ -> false

            let decoded =
                try
                    Some(Utf8.decode bytes)
                with :? System.Text.DecoderFallbackException ->
                    None

            let receipts =
                if not conclusive || decoded.IsNone then
                    []
                else
                    decoded.Value.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.choose (fun line ->
                        match MachineJson.parseObject "command check receipt" line with
                        | Ok value when fst (value.TryGetProperty "verdict") -> Some(Some value, line)
                        | Error _ when line.TrimStart().StartsWith("{", StringComparison.Ordinal) -> Some(None, line)
                        | _ -> None)
                    |> Array.toList

            let contradictory =
                match ShellSnapshot.commandState snapshot with
                | ShellCommandState.Exited code when code <> 0 ->
                    receipts
                    |> List.exists (fun (value, _) ->
                        value |> Option.bind (fun item -> ProviderJson.optionalString item "verdict") = Some "pass")
                | _ -> false

            let receiptText = receipts |> List.map snd
            let inlineBytes = receiptText |> List.sumBy (Utf8.byteCount >> int64)

            let parts =
                if
                    contradictory
                    || receiptText.IsEmpty
                    || receipts.Length + 1 > limits.maxParts
                    || inlineBytes > limits.maxInlineUtf8Bytes
                then
                    [ ContentPart.Text(
                          ExactText.tryCreate
                              limits.maxInlineUtf8Bytes
                              "The command did not produce a complete, consistent check receipt; inspect its retained output."
                          |> require
                      ) ]
                else
                    receiptText
                    |> List.map (fun value ->
                        ContentPart.Text(ExactText.tryCreate limits.maxInlineUtf8Bytes value |> require))

            AgentContent.tryCreate limits (parts @ [ ContentPart.Reference reference ])
            |> require

        let dispatch recovering (context: AttemptContext) call (cancellation: CancellationToken) =
            task {
                try
                    let command, requested = request call

                    let root = LocalAuthority.root (ShellAuthority.local authority)

                    let permits (binding: SessionBinding) =
                        Set.contains "shell" binding.tools
                        && (binding.readScope |> List.exists (fun scope -> LocalFilePath.within scope root))
                        && (binding.writeScope |> List.exists (fun scope -> LocalFilePath.within scope root))

                    let session = ShellWorker.deriveSession context.callId

                    let! launched =
                        task {
                            if recovering then
                                match store.Call context.callId with
                                | Ok original when original.session = context.session ->
                                    if backend.SessionExists session then
                                        return Ok()
                                    else
                                        return
                                            Error(
                                                ShellBackendFailure.Indeterminate
                                                    "The command check's shell session record is unavailable."
                                            )
                                | _ ->
                                    return
                                        Error(
                                            ShellBackendFailure.Indeterminate
                                                "The original command check Call is unavailable."
                                        )
                            else
                                let current =
                                    store.Session context.session
                                    |> require
                                    |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

                                if not (permits context.binding && permits current.binding) then
                                    return
                                        Error(
                                            ShellBackendFailure.Refused
                                                "Command checks require shell authority over the entire sandbox workspace."
                                        )
                                else
                                    let directory =
                                        LocalFilePath.resolve
                                            localLimits
                                            (ShellAuthority.local authority)
                                            context.binding.workingDirectory
                                            (Option.defaultValue "." requested)
                                        |> Result.mapError (fun failure -> sprintf "%A" failure.reason)
                                        |> require

                                    if not (System.IO.Directory.Exists directory) then
                                        invalidOp "Command check working directory does not exist."

                                    if backend.SessionExists session then
                                        return Ok()
                                    else
                                        let! started =
                                            backend.StartAsync(context.callId, directory, command, 0, cancellation)

                                        return started |> Result.map ignore
                        }

                    match launched with
                    | Error(ShellBackendFailure.Refused reason) -> return CallOutcome.Refused(problem reason)
                    | Error(ShellBackendFailure.Indeterminate reason) ->
                        return CallOutcome.Indeterminate(problem reason)
                    | Ok() ->
                        let mutable completed = None

                        while completed.IsNone do
                            cancellation.ThrowIfCancellationRequested()
                            let! observed = backend.CompletionAsync(context.callId, session, cancellation)

                            match observed with
                            | Ok None -> ()
                            | other -> completed <- Some other

                        match completed.Value with
                        | Ok(Some snapshot) ->
                            match ShellSnapshot.commandState snapshot with
                            | ShellCommandState.Lost reason -> return CallOutcome.Indeterminate(problem reason)
                            | _ -> return CallOutcome.Returned(ToolOutput.Content(Some(result snapshot)))
                        | Error(ShellBackendFailure.Refused reason) -> return CallOutcome.Refused(problem reason)
                        | Error(ShellBackendFailure.Indeterminate reason) ->
                            return CallOutcome.Indeterminate(problem reason)
                        | _ -> return CallOutcome.Indeterminate(problem "Command completion is unavailable.")
                with
                | :? StoreFailure as failure -> return raise failure
                | failure -> return CallOutcome.Indeterminate(problem failure.Message)
            }

        { declaration = declaration
          isAvailable = fun session -> ToolAdapter.writable session.binding
          bind =
            fun id call ->
                try
                    request call |> ignore

                    Ok(
                        BuiltinTools.fingerprint (
                            [ declaration.contractKey
                              ExactText.value call.arguments
                              LocalAuthority.root (ShellAuthority.local authority) ]
                            @ ShellAuthority.fingerprintMaterial authority
                            @ LocalAuthority.excluded (ShellAuthority.local authority)
                        ),
                        ReplayPolicy.AtMostOnce,
                        Some("shell:" + ShellWorker.deriveSession id)
                    )
                with failure ->
                    Error failure.Message
          reconcile = Some(dispatch true)
          execute = dispatch false }
