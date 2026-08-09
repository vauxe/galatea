namespace Galatea.App

open System.Text.Json
open Galatea.Core

module ToolResult =

    let size content =
        content
        |> StateContent.content
        |> List.sumBy (function
            | AgentContent.Text text -> ExactText.utf8ByteLength text
            | AgentContent.Media reference
            | AgentContent.Reference reference -> ExactContentRef.byteLength reference)

    let tryText (contentLimits: ContentLimits) maximum value =
        ExactText.tryCreate (min contentLimits.maxInlineUtf8Bytes maximum) value
        |> Result.toOption
        |> Option.bind (fun text ->
            StateContent.tryCreate contentLimits [ AgentContent.Text text ]
            |> Result.toOption)
        |> Option.filter (fun content -> size content <= maximum)

    let text maximum contentLimits fallback value =
        tryText contentLimits maximum value
        |> Option.orElseWith (fun () -> tryText contentLimits maximum fallback)
        |> Option.defaultWith (fun () -> invalidOp "validated tool-result capacity became unusable")

    let diagnostic maximum contentLimits status reason =
        JsonSerializer.Serialize {| status = status; reason = reason |}
        |> text maximum contentLimits "{\"status\":\"unavailable\"}"
