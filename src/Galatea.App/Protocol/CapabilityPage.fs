namespace Galatea.Protocol

open System.Text.Json
open Galatea.App.Common.ResultWorkflow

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

module CapabilityPage =
    open ReplyChecks

    let private entry (path: string) (item: CapabilityEntry) : Result<CapabilityEntry, string> =
        result {
            let! _ = nonBlank path "id" item.id
            let! _ = nonBlank path "kind" item.kind.key
            let! _ = nonBlank path "name" item.name
            return item
        }

    let private page (value: CapabilityPage) : Result<CapabilityPage, string> =
        result {
            let! _ = nonBlank "$" "session_id" value.session_id
            let! _ = nonBlank "$" "version" value.version
            let! _ = nonBlank "$.binding" "model" value.binding.model
            let! _ = nonBlank "$.binding" "workdir" value.binding.workdir
            do! check (value.entries.Length <= 100) "$.entries exceeds its entry limit."
            let! entries = traverseAt "$" "entries" entry value.entries

            do!
                check
                    ((entries |> List.map _.id |> Set.ofList).Count = entries.Length)
                    "$.entries repeats a capability entry."

            let! cursor = nonBlankCursor "$" "cursor" value.cursor
            do! check (cursor.IsNone || not entries.IsEmpty) "$.cursor makes no progress."
            return { value with cursor = cursor }
        }

    /// Decodes a capability page. Error paths start at `$`.
    let decode (root: JsonElement) : Result<CapabilityPage, string> =
        wire<CapabilityPage> "$" root |> Result.bind page
