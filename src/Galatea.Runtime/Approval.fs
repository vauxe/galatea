namespace Galatea.Runtime

open System
open System.IO
open System.Text.Json
open Galatea.Core

[<RequireQualifiedAccess>]
type ApprovalMode =
    | Model
    | User

/// A review decision; reusable authority also requires an explicit backend-owned task scope.
type ToolApproval =
    { reviewer: string
      status: string
      rationale: string
      position: int64 }

type ApprovalDecision =
    { status: string
      rationale: string }

    member this.allowed = this.status = "approved"

/// Transient reviewer progress; only existing approval states are persisted.
[<RequireQualifiedAccess>]
type ApprovalProgress =
    | Continue
    | Refresh
    | Finished of ApprovalDecision

/// One admitted reviewer request and the resources reserved before provider dispatch.
type ApprovalTurn =
    { call: Call
      request: TurnRequest
      tokenReservation: int64
      refreshed: bool }

module ApprovalDecision =
    let deny reason =
        { status = "denied"
          rationale = reason }

    let failed reason =
        { status = "failed"
          rationale = reason }

    let cancelled reason =
        { status = "cancelled"
          rationale = reason }

    let parse (response: TurnResponse) =
        try
            if response.stopReason <> StopReason.Natural then
                invalidOp "Reviewer did not finish normally."

            let text =
                match response.items with
                | [ ModelItem.Text content ] ->
                    match AgentContent.parts content with
                    | [ ContentPart.Text text ] -> ExactText.value text
                    | _ -> invalidOp "Reviewer must return one text response."
                | _ -> invalidOp "Reviewer must return one JSON response without tool calls."

            if Utf8.byteCount text > 4096 then
                invalidOp "Reviewer response exceeds 4096 UTF-8 bytes."

            use doc = JsonDocument.Parse text

            let fields =
                doc.RootElement.EnumerateObject() |> Seq.map _.Name |> Seq.sort |> Seq.toList

            if fields <> [ "outcome"; "rationale" ] then
                invalidOp "Invalid reviewer response fields."

            let rationale =
                doc.RootElement.GetProperty("rationale").GetString()
                |> Option.ofObj
                |> Option.defaultValue ""

            if String.IsNullOrWhiteSpace rationale then
                invalidOp "Reviewer must explain its decision."

            match doc.RootElement.GetProperty("outcome").GetString() with
            | "allow" ->
                { status = "approved"
                  rationale = rationale }
            | "deny" -> deny rationale
            | _ -> invalidOp "Reviewer must return allow or deny."
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException
        | :? ArgumentException as error -> failed ("Review failed: " + error.Message)

module ToolApprovalReview =
    /// Deterministic identity prevents duplicate reviewer invocations.
    let callId approval =
        CallId.derive [ "host-review"; CallId.toText approval ]
        |> Result.mapError _.Message
        |> Result.defaultWith invalidOp
