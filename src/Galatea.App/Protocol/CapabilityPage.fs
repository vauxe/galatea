namespace Galatea.Protocol

open System
open System.Text.Json
open Galatea.App.ResultWorkflow

type CapabilityEntry =
    { id: string
      kind: CapabilityKind
      name: string
      description: string
      source: string option
      contract_key: string option
      selected: bool option
      available: bool option
      activation: ActivationState option
      reason: string option
      shortened: bool }

type CapabilityPage =
    { session_id: string
      version: string
      binding: BindingSnapshot
      entries: CapabilityEntry list
      cursor: string option }

/// Shape of a capability page. Field names are the JSON member names.
/// The host omits a member that has no value, so those members are `option` fields.
module CapabilityWire =
    type Entry =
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

    type Page =
        { session_id: string
          version: string
          binding: SnapshotWire.Binding
          entries: Entry list
          cursor: string option }

module CapabilityPage =
    open ReplyChecks

    let private entry (path: string) (wire: CapabilityWire.Entry) : Result<CapabilityEntry, string> =
        result {
            let! id = nonBlank path "id" wire.id
            let! kind = nonBlank path "kind" wire.kind
            let! name = nonBlank path "name" wire.name

            return
                { id = id
                  kind = CapabilityKind.ofKey kind
                  name = name
                  description = wire.description
                  source = wire.source
                  contract_key = wire.contract_key
                  selected = wire.selected
                  available = wire.available
                  activation = wire.activation |> Option.map ActivationState.ofKey
                  reason = wire.reason
                  shortened = wire.shortened }
        }

    let private binding (wire: SnapshotWire.Binding) : Result<BindingSnapshot, string> =
        result {
            let! model = nonBlank "$.binding" "model" wire.model
            let! workdir = nonBlank "$.binding" "workdir" wire.workdir

            return
                { model = model
                  reasoning_effort = wire.reasoning_effort
                  workdir = workdir
                  tools = wire.tools }
        }

    let private page (wire: CapabilityWire.Page) : Result<CapabilityPage, string> =
        result {
            let! sessionId = nonBlank "$" "session_id" wire.session_id
            let! version = nonBlank "$" "version" wire.version
            let! binding = binding wire.binding
            do! check (wire.entries.Length <= 100) "$.entries exceeds its entry limit."
            let! entries = traverseAt "$" "entries" entry wire.entries

            do!
                check
                    ((entries |> List.map _.id |> Set.ofList).Count = entries.Length)
                    "$.entries repeats a capability entry."

            let! cursor = nonBlankCursor "$" "cursor" wire.cursor
            do! check (cursor.IsNone || not entries.IsEmpty) "$.cursor makes no progress."

            return
                { session_id = sessionId
                  version = version
                  binding = binding
                  entries = entries
                  cursor = cursor }
        }

    /// Decodes a capability page. Error paths start at `$`.
    let decode (root: JsonElement) : Result<CapabilityPage, string> =
        wire<CapabilityWire.Page> "$" root |> Result.bind page
