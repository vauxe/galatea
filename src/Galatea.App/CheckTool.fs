namespace Galatea.App

open System
open System.Threading
open Galatea.Core
open Galatea.Runtime

module internal CheckTool =

    let private select (checks: Map<string, ToolRequest * ToolAdapter>) (call: ToolRequest) =
        let arguments =
            MachineJson.parseObject "check arguments" (ExactText.value call.arguments)
            |> Failures.require

        if arguments.EnumerateObject() |> Seq.exists (fun field -> field.Name <> "name") then
            invalidOp "check accepts only a configured name."

        let name = arguments.GetProperty "name" |> JsonValue.asString

        let request, adapter =
            checks
            |> Map.tryFind name
            |> Option.defaultWith (fun () -> invalidOp "Unknown configured check.")

        name, adapter, request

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
                      arguments = ExactText.tryCreate 65_536L arguments |> Failures.require },
                    adapter
                | CheckConfiguration.Command(command, workdir) ->
                    let adapter =
                        commandCheck
                        |> Option.defaultWith (fun () ->
                            invalidOp "Command checks require a configured Docker Sandbox.")

                    let arguments = System.Text.Json.Nodes.JsonObject()
                    arguments.Add("operation", System.Text.Json.Nodes.JsonValue.Create "run")
                    arguments.Add("command", System.Text.Json.Nodes.JsonValue.Create(ExactText.value command))

                    workdir
                    |> Option.iter (fun value -> arguments.Add("cwd", System.Text.Json.Nodes.JsonValue.Create value))

                    { name = "shell"
                      arguments = ExactText.tryCreate 65_536L (arguments.ToJsonString()) |> Failures.require },
                    adapter)

        let declaration =
            ToolContracts.declaration
                "check"
                ("Run a configured check for feedback. Use the returned observations when deciding progress. Available checks: "
                 + (configuration |> Map.keys |> String.concat ", "))
                """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"],"additionalProperties":false}"""

        let body text =
            Content.text limits text |> Failures.require

        let problem text = body text |> Problem.create

        let resources id call =
            try
                let _, adapter, request = select checks call

                ToolAdapter.resources id request adapter
            with
            | :? StoreFailure -> reraise ()
            | failure -> Error failure.Message

        let dispatch (context: OperationContext) call (cancellation: CancellationToken) =
            task {
                let selected =
                    try
                        let _name, adapter, request = select checks call

                        let current =
                            store.Session context.session
                            |> Failures.require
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

                        Ok(adapter, request)
                    with
                    | :? StoreFailure -> reraise ()
                    | failure -> Error failure.Message

                match selected with
                | Error reason -> return CallOutcome.Refused(problem reason)
                | Ok(adapter, request) -> return! adapter.execute context request cancellation
            }

        { declaration = declaration
          isAvailable = fun _ -> true
          resources = resources

          execute = dispatch }
