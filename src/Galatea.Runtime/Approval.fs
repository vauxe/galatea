namespace Galatea.Runtime

open System
open Galatea.Core

[<RequireQualifiedAccess>]
type ApprovalMode =
    | Model
    | User

/// A review decision; reusable authority also requires an explicit backend-owned task scope.
type ToolApproval =
    { reviewer: string
      status: ApprovalStatus
      rationale: string
      position: int64 }

type ApprovalDecision =
    { status: ApprovalStatus
      rationale: string }

    member this.allowed =
        match this.status with
        | ApprovalStatus.Approved -> true
        | ApprovalStatus.Reviewing
        | ApprovalStatus.AwaitingUser
        | ApprovalStatus.Denied
        | ApprovalStatus.Failed
        | ApprovalStatus.Cancelled -> false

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
    /// Shape of the reviewer's JSON response. Field names are the JSON member names.
    type ReviewerResponse = { outcome: string; rationale: string }

    let deny reason =
        { status = ApprovalStatus.Denied
          rationale = reason }

    let failed reason =
        { status = ApprovalStatus.Failed
          rationale = reason }

    let cancelled reason =
        { status = ApprovalStatus.Cancelled
          rationale = reason }

    let private reviewText (response: TurnResponse) =
        if response.stopReason <> StopReason.Natural then
            Error "Reviewer did not finish normally."
        else
            match response.items with
            | [ ModelItem.Text content ] ->
                match AgentContent.parts content with
                | [ ContentPart.Text text ] ->
                    let text = ExactText.value text

                    if Utf8.byteCount text > 4096 then
                        Error "Reviewer response exceeds 4096 UTF-8 bytes."
                    else
                        Ok text
                | _ -> Error "Reviewer must return one text response."
            | _ -> Error "Reviewer must return one JSON response without tool calls."

    let private decide (dto: ReviewerResponse) =
        if String.IsNullOrWhiteSpace dto.rationale then
            Error "$.rationale must explain the decision."
        else
            match dto.outcome with
            | "allow" ->
                Ok
                    { status = ApprovalStatus.Approved
                      rationale = dto.rationale }
            | "deny" -> Ok(deny dto.rationale)
            | _ -> Error "$.outcome must be allow or deny."

    let parse (response: TurnResponse) =
        reviewText response
        |> Result.bind StrictJson.decode<ReviewerResponse>
        |> Result.bind decide
        |> Result.defaultWith (fun reason -> failed ("Review failed: " + reason))


module ToolApprovalReview =
    /// Deterministic identity prevents duplicate reviewer invocations.
    let callId approval =
        CallId.derive [ "host-review"; CallId.toText approval ]
        |> Result.mapError _.Message
        |> Result.defaultWith invalidOp
