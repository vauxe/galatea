namespace Galatea.Protocol

open System
open System.Text.Json

type CapabilityEntry =
    { id: string
      kind: string
      name: string
      description: string
      source: string option
      contract_key: string option
      selected: bool option
      available: bool option
      activation: string option
      reason: string option
      shortened: bool }

type CapabilityPage =
    { session_id: string
      version: string
      binding: BindingSnapshot
      entries: CapabilityEntry list
      cursor: string option }

module CapabilityPage =
    let decode (root: JsonElement) =
        try
            let require condition message =
                if not condition then
                    invalidOp message

            let fields names (value: JsonElement) =
                require (value.ValueKind = JsonValueKind.Object) "Capability data must be an object."
                WireJson.fields "capability" (Set.ofList names) value

            let required name value =
                let text = WireJson.text value name
                require (not (String.IsNullOrWhiteSpace text)) (name + " must not be empty.")
                text

            let array name (value: JsonElement) =
                let items = value.GetProperty(name: string)
                require (items.ValueKind = JsonValueKind.Array) (name + " must be an array.")
                items.EnumerateArray() |> Seq.toList

            let optionalFlag name (value: JsonElement) =
                match value.TryGetProperty(name: string) with
                | false, _ -> None
                | true, item when item.ValueKind = JsonValueKind.Null -> None
                | true, item -> Some(item.GetBoolean())

            let entry value =
                fields
                    [ "id"
                      "kind"
                      "name"
                      "description"
                      "source"
                      "contract_key"
                      "selected"
                      "available"
                      "activation"
                      "reason"
                      "shortened" ]
                    value

                let kind = required "kind" value
                require (List.contains kind [ "tool"; "skill"; "mcp" ]) "Unknown capability kind."

                { id = required "id" value
                  kind = kind
                  name = required "name" value
                  description = WireJson.text value "description"
                  source = WireJson.optionalText value "source"
                  contract_key = WireJson.optionalText value "contract_key"
                  selected = optionalFlag "selected" value
                  available = optionalFlag "available" value
                  activation = WireJson.optionalText value "activation"
                  reason = WireJson.optionalText value "reason"
                  shortened = value.GetProperty("shortened").GetBoolean() }

            fields [ "session_id"; "version"; "binding"; "entries"; "cursor" ] root
            let binding = root.GetProperty "binding"
            fields [ "model"; "reasoning_effort"; "workdir"; "tools"; "read_scope"; "write_scope" ] binding

            let strings name =
                array name binding
                |> List.map (fun item ->
                    require (item.ValueKind = JsonValueKind.String) (name + " must contain text.")
                    item.GetString() |> nonNull)

            let entries = array "entries" root |> List.map entry
            require (entries.Length <= 100) "Capability page exceeds its entry limit."
            require ((entries |> List.map _.id |> Set.ofList).Count = entries.Length) "Duplicate capability entry."
            let cursor = WireJson.optionalText root "cursor"
            require (cursor |> Option.forall (String.IsNullOrWhiteSpace >> not)) "Capability cursor must not be empty."
            require (cursor.IsNone || not entries.IsEmpty) "Capability page makes no progress."

            Ok
                { session_id = required "session_id" root
                  version = required "version" root
                  binding =
                    { model = required "model" binding
                      reasoning_effort = WireJson.optionalText binding "reasoning_effort"
                      workdir = required "workdir" binding
                      tools = strings "tools"
                      read_scope = strings "read_scope"
                      write_scope = strings "write_scope" }
                  entries = entries
                  cursor = cursor }
        with
        | :? InvalidOperationException as error -> Error error.Message
        | :? Collections.Generic.KeyNotFoundException as error -> Error error.Message
