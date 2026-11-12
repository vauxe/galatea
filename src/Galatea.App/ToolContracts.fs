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

    // The field sets describe the model contract; each tool's argument records must list the same fields.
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
