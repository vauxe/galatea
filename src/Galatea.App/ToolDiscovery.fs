namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

module internal ToolDiscovery =
    let private ok =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let create limits (store: Store) (tools: ToolAdapter list) =
        let declaration =
            BuiltinTools.declaration
                "tools"
                "Search authorized tools, then select exact contract keys for following turns. Selection replaces the previous selection. status, recall, open, and tools remain available."
                """{"type":"object","properties":{"query":{"type":"string"},"offset":{"type":"integer","minimum":0},"select":{"type":"array","items":{"type":"string"},"maxItems":32}},"additionalProperties":false}"""

        let body value = Content.text limits value |> ok

        { declaration = declaration
          requiresWrite = false
          bind =
            ToolAdapter.binding
                (BuiltinTools.fingerprint (
                    declaration.contractKey
                    :: (tools |> List.map _.declaration.contractKey |> List.sort)
                ))
                ReplayPolicy.Repeatable
                (fun _ _ -> Ok None)
          reconcile = None
          execute =
            fun context call cancellation ->
                task {
                    cancellation.ThrowIfCancellationRequested()

                    try
                        let root =
                            MachineJson.parseObject "tool discovery arguments" (ExactText.value call.arguments)
                            |> ok

                        for field in root.EnumerateObject() do
                            if not (List.contains field.Name [ "query"; "offset"; "select" ]) then
                                invalidOp ("Unknown argument: " + field.Name)

                        let current =
                            store.Session context.session
                            |> ok
                            |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

                        let authorized =
                            tools
                            |> List.filter (fun tool ->
                                not tool.requiresWrite
                                || (not context.binding.writeScope.IsEmpty && not current.binding.writeScope.IsEmpty))
                            |> List.map _.declaration
                            |> List.filter (fun tool ->
                                Set.contains tool.name context.binding.tools
                                && Set.contains tool.name current.binding.tools)

                        let query =
                            match root.TryGetProperty "query" with
                            | true, value when value.ValueKind <> JsonValueKind.Null ->
                                value.GetString() |> Option.ofObj |> Option.defaultValue ""
                            | _ -> ""

                        let offset =
                            match root.TryGetProperty "offset" with
                            | true, value when value.ValueKind <> JsonValueKind.Null -> value.GetInt32()
                            | _ -> 0

                        if offset < 0 then
                            invalidOp "offset must not be negative."

                        let mutable selected = None

                        match root.TryGetProperty "select" with
                        | true, values when values.ValueKind <> JsonValueKind.Null ->
                            let keys =
                                values.EnumerateArray()
                                |> Seq.map (fun value ->
                                    value.GetString()
                                    |> Option.ofObj
                                    |> Option.defaultWith (fun () -> invalidOp "Select contract keys as strings."))
                                |> Seq.distinct
                                |> Seq.toList

                            if keys.Length > 32 then
                                invalidOp "Select at most 32 tool contracts."

                            let declarations =
                                keys
                                |> List.map (fun key ->
                                    authorized
                                    |> List.tryFind (fun tool -> tool.contractKey = key)
                                    |> Option.defaultWith (fun () ->
                                        invalidOp "Selected contract is unavailable or unauthorized."))

                            if
                                declarations
                                |> List.sumBy (fun tool ->
                                    ExactText.utf8ByteLength tool.inputSchema
                                    + int64 (Utf8.byteCount tool.description)) > 65_536L
                            then
                                invalidOp "Selected declarations exceed the 64 KiB publication limit."

                            store.SelectTools(context.callId, keys) |> ok
                            selected <- Some keys
                        | _ -> ()

                        let matching =
                            authorized
                            |> List.filter (fun tool ->
                                tool.name.Contains(query, StringComparison.OrdinalIgnoreCase)
                                || tool.description.Contains(query, StringComparison.OrdinalIgnoreCase))
                            |> List.sortBy _.name

                        let page = matching |> List.skip (min offset matching.Length) |> List.truncate 16

                        let result =
                            {| tools =
                                page
                                |> List.map (fun tool ->
                                    {| name = tool.name
                                       description = ContentPreview.text 512L tool.description
                                       contract_key = tool.contractKey |})
                               next_offset =
                                if offset + page.Length < matching.Length then
                                    Some(offset + page.Length)
                                else
                                    None
                               selected = selected |}

                        return CallOutcome.Returned(Some(body (JsonSerializer.Serialize result)))
                    with failure ->
                        return CallOutcome.Refused(Problem.create (body failure.Message))
                } }
