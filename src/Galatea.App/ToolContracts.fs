namespace Galatea.App

open Galatea.Core
open Galatea.Runtime
open System.Text.Json
open System.Text.Json.Nodes

/// Shared declaration construction for built-in tools.
module internal ToolContracts =
    type Operation =
        { name: string
          required: string list
          optional: string list }

    let declaration name description schema =
        ToolDeclaration.create
            name
            description
            (ExactText.tryCreate 65_536L schema
             |> Result.mapError _.Message
             |> Result.defaultWith invalidOp)

    /// Capture the published field contract once. Each adapter still validates field values.
    let objectArguments (declaration: ToolDeclaration) =
        use schema = JsonDocument.Parse(ExactText.value declaration.inputSchema)

        let allowed =
            schema.RootElement.GetProperty("properties").EnumerateObject()
            |> Seq.map _.Name
            |> Set.ofSeq

        let required =
            match schema.RootElement.TryGetProperty "required" with
            | true, fields ->
                fields.EnumerateArray()
                |> Seq.map (fun field -> field.GetString() |> nonNull)
                |> Seq.toList
            | _ -> []

        fun arguments ->
            MachineJson.parseObject (declaration.name + " arguments") (ExactText.value arguments)
            |> Result.bind (fun root ->
                match
                    root.EnumerateObject()
                    |> Seq.tryFind (fun field -> not (allowed.Contains field.Name))
                with
                | Some field -> Error("Unknown argument: " + field.Name)
                | None ->
                    match required |> List.tryFind (fun field -> not (fst (root.TryGetProperty field))) with
                    | Some field -> Error("Missing argument: " + field)
                    | None -> Ok root)

    // The same field sets describe the model contract and reject invalid operations before execution.
    let operationDeclaration name description (schema: string) (operations: Operation list) =
        let root = (JsonNode.Parse(schema) |> nonNull).AsObject()
        let properties = (root["properties"] |> nonNull).AsObject()
        let variants = JsonArray()

        for operation in operations do
            let fields = JsonObject()
            fields["operation"] <- JsonSerializer.SerializeToNode {| ``const`` = operation.name |}

            for field in operation.required @ operation.optional do
                // Types and bounds live once in the root; each branch only selects permitted fields.
                properties[field] |> nonNull |> ignore
                fields[field] <- JsonObject()

            let variant = JsonObject()
            variant["properties"] <- fields
            variant["required"] <- JsonSerializer.SerializeToNode("operation" :: operation.required)
            variant["additionalProperties"] <- JsonValue.Create false
            variants.Add variant

        properties["operation"] <-
            JsonSerializer.SerializeToNode(
                {| ``type`` = "string"
                   ``enum`` = operations |> List.map _.name |}
            )

        root["oneOf"] <- variants
        declaration name description (root.ToJsonString())

    let parseOperation tool (operations: Operation list) input =
        MachineJson.parseObject (tool + " arguments") (ExactText.value input)
        |> Result.bind (fun root ->
            match root.TryGetProperty "operation" with
            | true, value when value.ValueKind = JsonValueKind.String ->
                match
                    operations
                    |> List.tryFind (fun operation -> operation.name = (value.GetString() |> nonNull))
                with
                | None ->
                    Error(
                        "field 'operation' must be one of: "
                        + (operations |> List.map _.name |> String.concat ", ")
                    )
                | Some operation ->
                    let allowed = "operation" :: operation.required @ operation.optional

                    let unknown =
                        root.EnumerateObject()
                        |> Seq.tryFind (fun field -> not (List.contains field.Name allowed))

                    let missing =
                        operation.required
                        |> List.tryFind (fun field -> not (fst (root.TryGetProperty field)))

                    match unknown, missing with
                    | Some field, _ ->
                        Error(
                            tool
                            + " "
                            + operation.name
                            + " does not accept field '"
                            + field.Name
                            + "'. Allowed fields: "
                            + String.concat ", " allowed
                        )
                    | _, Some field -> Error(tool + " " + operation.name + " requires field '" + field + "'.")
                    | _ -> Ok root
            | _ -> Error "field 'operation' is required and must be a string")

    let diagnosticText tool code reason =
        JsonSerializer.Serialize
            {| status = "refused"
               tool = tool
               code = code
               reason = UnicodeText.prefixUtf8Bytes 512L reason
               next_action =
                if code = "invalid_arguments" then
                    "Correct the indicated arguments before calling this tool again."
                else
                    "Review the reason and current state before choosing another action." |}

    let refusal limits tool code reason =
        diagnosticText tool code reason
        |> Content.text limits
        |> Result.defaultWith (fun _ -> Content.text limits "{\"status\":\"refused\"}" |> Result.defaultWith invalidOp)
        |> Problem.create
