namespace Galatea.App

open System
open System.Text.Json
open System.Threading
open Galatea.Core
open Galatea.Runtime

module internal CheckTool =
    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let private select (checks: Map<string, ToolRequest * ToolAdapter>) (call: ToolRequest) =
        let arguments =
            MachineJson.parseObject "check arguments" (ExactText.value call.arguments)
            |> require

        if arguments.EnumerateObject() |> Seq.exists (fun field -> field.Name <> "name") then
            invalidOp "check accepts only a configured name."

        let name = arguments.GetProperty "name" |> ProviderJson.asString

        let request, adapter =
            checks
            |> Map.tryFind name
            |> Option.defaultWith (fun () -> invalidOp "Unknown configured check.")

        name, adapter, request

    let private observation name body =
        let candidates =
            AgentContent.parts body
            |> List.choose (function
                | ContentPart.Text text ->
                    let raw = ExactText.value text

                    match MachineJson.parseObject "check receipt" raw with
                    | Ok value when value.TryGetProperty "verdict" |> fst -> Some(Ok value)
                    | Error error when raw.TrimStart().StartsWith("{", StringComparison.Ordinal) -> Some(Error error)
                    | _ -> None
                | _ -> None)

        let observations =
            candidates
            |> List.map (fun candidate ->
                let value = require candidate

                let verdict =
                    value.GetProperty "verdict"
                    |> ProviderJson.asString
                    |> CheckResults.parseVerdict

                let version =
                    ProviderJson.optionalString value "version"
                    |> Option.map (ContentDigest.tryParse >> require)

                let requirement = ProviderJson.optionalString value "requirement"

                if requirement |> Option.exists ((<>) name) then
                    invalidOp "The checker returned a different requirement."

                if verdict = CheckVerdict.Pass && version.IsNone then
                    invalidOp "The checker did not identify the version it examined."

                verdict, version)
            |> List.distinct

        match observations with
        | [ observation ] -> observation
        | _ -> invalidOp "The checker must return a consistent verdict and input version."

    let create
        commandCheck
        reviewCheck
        limits
        (store: Store)
        (tools: ToolAdapter list)
        (configuration: Map<string, CheckConfiguration>)
        =
        let registry =
            tools |> List.map (fun tool -> tool.declaration.name, tool) |> Map.ofList

        let checks =
            configuration
            |> Map.map (fun name config ->
                match config with
                | CheckConfiguration.Tool(name, arguments) ->
                    let adapter =
                        registry
                        |> Map.tryFind name
                        |> Option.defaultWith (fun () -> invalidOp ("Configured checker is unavailable: " + name))

                    { name = name; arguments = arguments }, adapter
                | CheckConfiguration.Review(rubric, files, preset) ->
                    let adapter =
                        reviewCheck
                        |> Option.defaultWith (fun () -> invalidOp "Review checks require local file authority.")

                    let arguments =
                        System.Text.Json.JsonSerializer.Serialize
                            {| requirement = name
                               rubric = ExactText.value rubric
                               files = files
                               preset = preset |}

                    { name = "delegate"
                      arguments = ExactText.tryCreate 65_536L arguments |> require },
                    adapter
                | CheckConfiguration.Command(command, workdir) ->
                    let adapter =
                        commandCheck
                        |> Option.defaultWith (fun () ->
                            invalidOp "Command checks require a configured Docker Sandbox.")

                    let arguments = System.Text.Json.Nodes.JsonObject()
                    arguments.Add("command", System.Text.Json.Nodes.JsonValue.Create(ExactText.value command))

                    workdir
                    |> Option.iter (fun value ->
                        arguments.Add("workdir", System.Text.Json.Nodes.JsonValue.Create value))

                    { name = "shell"
                      arguments = ExactText.tryCreate 65_536L (arguments.ToJsonString()) |> require },
                    adapter)

        let declaration =
            BuiltinTools.declaration
                "check"
                ("Run a configured check. A pass identifies the input version examined. Available checks: "
                 + (configuration |> Map.keys |> String.concat ", "))
                """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"],"additionalProperties":false}"""

        let body text = Content.text limits text |> require
        let problem text = body text |> Problem.create

        let bind id call =
            try
                let name, adapter, request = select checks call

                ToolAdapter.bind id request adapter
                |> Result.map (fun (fingerprint, policy, key) ->
                    BuiltinTools.fingerprint
                        [ "check:v1"
                          name
                          request.name
                          ExactText.value request.arguments
                          fingerprint ],
                    policy,
                    key)
            with failure ->
                Error failure.Message

        let report name content =
            let verdict, version, details =
                match content with
                | None -> CheckVerdict.Unknown, None, body "The checker returned no receipt."
                | Some content ->
                    try
                        let verdict, version = observation name content
                        verdict, version, content
                    with failure ->
                        let explanation =
                            ContentPart.Text(
                                ExactText.tryCreate
                                    limits.maxInlineUtf8Bytes
                                    ("The check is inconclusive: " + failure.Message)
                                |> require
                            )

                        let details =
                            AgentContent.tryCreate limits (explanation :: AgentContent.parts content)
                            |> Result.defaultValue content

                        CheckVerdict.Unknown, None, details

            let report =
                { requirement = name
                  version = version
                  verdict = verdict
                  details = details }

            try
                try
                    CheckResults.content limits report
                with _ ->
                    let reference =
                        store.RetainContent(
                            limits.maxReferencedBytes,
                            "application/json",
                            None,
                            Json.serialize details |> Utf8.encode
                        )
                        |> require

                    let parts =
                        ContentPart.Reference reference
                        :: (AgentContent.references details |> List.map ContentPart.Reference)

                    let retained = AgentContent.tryCreate limits parts |> require
                    CheckResults.content limits { report with details = retained }
            with _ ->
                // A result that cannot be retained is not usable passing evidence.
                CheckResults.content
                    limits
                    { requirement = name
                      version = None
                      verdict = CheckVerdict.Unknown
                      details = body "The checker returned a result too large to record as check evidence." }

        let dispatch reconcile (context: AttemptContext) call (cancellation: CancellationToken) =
            task {
                let selected =
                    try
                        let name, adapter, request = select checks call

                        if not reconcile then
                            let current =
                                store.Session context.session
                                |> require
                                |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

                            if
                                not (
                                    ToolAdapter.available
                                        { current with
                                            binding = context.binding }
                                        adapter
                                    && ToolAdapter.available current adapter
                                )
                            then
                                invalidOp "The Session does not grant the configured checker's authority."

                        Ok(name, adapter, request)
                    with
                    | :? StoreFailure -> reraise ()
                    | failure -> Error failure.Message

                match selected with
                | Error reason -> return CallOutcome.Refused(problem reason)
                | Ok(name, adapter, request) ->
                    match
                        (if reconcile then
                             adapter.reconcile
                         else
                             Some adapter.execute)
                    with
                    | None ->
                        return
                            CallOutcome.Indeterminate(
                                problem "The configured checker cannot reconcile an unknown effect."
                            )
                    | Some execute ->
                        let! outcome = execute context request cancellation

                        return
                            match outcome with
                            | CallOutcome.Returned content -> CallOutcome.Returned(Some(report name content))
                            | CallOutcome.Refused reason -> CallOutcome.Refused reason
                            | CallOutcome.Failed reason -> CallOutcome.Failed reason
                            | CallOutcome.RetryAt(due, reason) -> CallOutcome.RetryAt(due, reason)
                            | CallOutcome.Indeterminate reason -> CallOutcome.Indeterminate reason
            }

        { declaration = declaration
          isAvailable = fun _ -> true
          bind = bind
          reconcile = Some(dispatch true)
          execute = dispatch false }
