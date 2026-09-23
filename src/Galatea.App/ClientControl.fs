namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

module internal ClientControl =
    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let private text (request: JsonElement) name =
        let value = request.GetProperty(name: string)

        if value.ValueKind <> JsonValueKind.String then
            invalidOp (name + " must be text.")

        value.GetString()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp (name + " is required."))

    let resolveSession (store: Store) (source: InputSource) (selected: string) =
        let identity =
            match SessionId.tryParse selected with
            | Ok id -> id
            | Error _ -> SessionId.derive [ source.principal; source.channel; selected ] |> require

        store.Session identity
        |> require
        |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

    let admit limits (store: Store) source isOperator validateBinding id (request: JsonElement) =
        try
            let control = text request "control"

            let fields =
                match control with
                | "resolve" -> [ "call"; "resolution"; "text" ]
                | "budget" -> [ "session"; "tokens" ]
                | "bind" ->
                    [ "session"
                      "model"
                      "reasoning_effort"
                      "workdir"
                      "tools"
                      "read_scope"
                      "write_scope" ]
                | "goal" -> [ "session"; "objective"; "requirements"; "deadline"; "clear" ]
                | _ -> [ "session" ]

            let allowed = set ([ "kind"; "id"; "control" ] @ fields)

            if
                request.EnumerateObject()
                |> Seq.exists (fun field -> not (Set.contains field.Name allowed))
            then
                invalidOp "Unknown control field."

            let now = Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

            if control = "resolve" then
                let call = text request "call" |> CallId.tryParse |> require
                let evidence = text request "text" |> Content.text limits |> require

                let resolution =
                    match text request "resolution" with
                    | "retry" -> BlockedCallResolution.Retry(Problem.create evidence)
                    | "returned" -> BlockedCallResolution.Returned(Some evidence)
                    | "failed" -> BlockedCallResolution.Failed(Problem.create evidence)
                    | _ -> invalidOp "resolution must be retry, returned, or failed."

                store.Resolve(limits, call, id, source, resolution, now, isOperator = isOperator)
            else
                let session = (resolveSession store source (text request "session")).id

                let value =
                    match control with
                    | "compact" -> SessionControl.Compact
                    | "pause" -> SessionControl.Pause
                    | "resume" -> SessionControl.Resume
                    | "cancel" -> SessionControl.Cancel
                    | "close" -> SessionControl.Close
                    | "goal" ->
                        match request.TryGetProperty "clear" with
                        | true, clear ->
                            if
                                clear.ValueKind <> JsonValueKind.True
                                || [ "objective"; "requirements"; "deadline" ]
                                   |> List.exists (fun name -> fst (request.TryGetProperty name))
                            then
                                invalidOp
                                    "Clearing a goal requires clear:true and no objective, requirements, or deadline."

                            SessionControl.Goal None
                        | _ ->
                            let objective =
                                text request "objective"
                                |> ExactText.tryCreate limits.maxInlineUtf8Bytes
                                |> require

                            let requiredChecks =
                                match request.TryGetProperty "requirements" with
                                | false, _ -> Set.empty
                                | true, value when value.ValueKind = JsonValueKind.Array ->
                                    value.EnumerateArray()
                                    |> Seq.map (fun item ->
                                        if item.ValueKind <> JsonValueKind.String then
                                            invalidOp "A requirement must be text."

                                        let name = item.GetString() |> Option.ofObj |> Option.defaultValue ""

                                        if String.IsNullOrWhiteSpace name || Utf8.byteCount name > 256 then
                                            invalidOp "A requirement must be nonempty and at most 256 UTF-8 bytes."

                                        name)
                                    |> Set.ofSeq
                                | _ -> invalidOp "requirements must be an array."

                            let deadline =
                                match request.TryGetProperty "deadline" with
                                | false, _ -> None
                                | true, _ ->
                                    match
                                        DateTimeOffset.TryParseExact(
                                            text request "deadline",
                                            [| "yyyy-MM-dd'T'HH:mm:ss'Z'"; "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'" |],
                                            Globalization.CultureInfo.InvariantCulture,
                                            Globalization.DateTimeStyles.AssumeUniversal
                                            ||| Globalization.DateTimeStyles.AdjustToUniversal
                                        )
                                    with
                                    | true, instant -> Some(Instant(instant.ToUnixTimeMilliseconds()))
                                    | _ -> invalidOp "deadline must be an ISO 8601 UTC instant ending in Z."

                            SessionControl.Goal(
                                Some
                                    { objective = objective
                                      requiredChecks = requiredChecks
                                      deadline = deadline }
                            )
                    | "bind" ->
                        let strings name =
                            ProviderJson.field request name
                            |> Option.map (ProviderJson.items >> List.map ProviderJson.asString)

                        let change =
                            { model = ProviderJson.optionalString request "model"
                              reasoningEffort =
                                ProviderJson.field request "reasoning_effort"
                                |> Option.map (fun value ->
                                    if value.ValueKind = JsonValueKind.Null then
                                        None
                                    else
                                        Some(ProviderJson.asString value))
                              workingDirectory = ProviderJson.optionalString request "workdir"
                              tools = strings "tools" |> Option.map Set.ofList
                              readScope = strings "read_scope"
                              writeScope = strings "write_scope" }

                        if change = BindingChange.empty then
                            invalidOp "bind requires an execution setting to change."

                        SessionControl.Bind change
                    | "budget" -> SessionControl.Budget(request.GetProperty("tokens").GetInt64())
                    | _ -> invalidOp "Unsupported control."

                store.ApplyControl(
                    limits,
                    session,
                    id,
                    source,
                    value,
                    now,
                    isOperator = isOperator,
                    validateBinding = validateBinding
                )
        with failure ->
            Error failure.Message
