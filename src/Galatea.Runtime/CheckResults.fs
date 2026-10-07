namespace Galatea.Runtime

open System
open Galatea.Core

module CheckResults =
    type private Header =
        { kind: string
          requirement: string
          version: string option
          verdict: string
          call: string option }

    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let verdict =
        function
        | CheckVerdict.Pass -> "pass"
        | CheckVerdict.Fail -> "fail"
        | CheckVerdict.Unknown -> "unknown"

    let parseVerdict =
        function
        | "pass" -> CheckVerdict.Pass
        | "fail" -> CheckVerdict.Fail
        | "unknown" -> CheckVerdict.Unknown
        | _ -> invalidOp "Invalid check verdict."

    let private reviewVerdictField = "verdict"
    let private reviewReasonField = "reason"

    let reviewOutputInstructions =
        let verdicts =
            String.concat ", " [ verdict CheckVerdict.Pass; verdict CheckVerdict.Fail ]
            + ", or "
            + verdict CheckVerdict.Unknown

        $"Return only a JSON object with %s{reviewVerdictField} (%s{verdicts}) and a nonempty %s{reviewReasonField}. Return unknown if the evidence is insufficient."

    let header call (report: CheckReport) =
        { kind = "check-result"
          requirement = report.requirement
          version = report.version |> Option.map ContentDigest.toText
          verdict = verdict report.verdict
          call = call |> Option.map CallId.toText }
        |> Serialization.encode
        |> Utf8.decode
        |> ExactText.tryCreate Int64.MaxValue
        |> require

    let content call (report: CheckReport) =
        // Compose Runtime metadata with details whose presentation already owns its limits.
        AgentContent.tryCreate
            { maxParts = Int32.MaxValue
              maxInlineUtf8Bytes = Int64.MaxValue
              maxReferencedBytes = Int64.MaxValue
              maxPreviewUtf8Bytes = Int64.MaxValue }
            (ContentPart.Text(header call report) :: AgentContent.parts report.details)
        |> require

    let reviewVerdict limits (response: TurnResponse option) =
        try
            let response =
                response
                |> Option.defaultWith (fun () -> invalidOp "The reviewer returned no final response.")

            if response.stopReason <> StopReason.Natural then
                invalidOp "The review did not finish."

            let raw =
                response.items
                |> List.collect (function
                    | ModelItem.Text body ->
                        AgentContent.parts body
                        |> List.map (function
                            | ContentPart.Text text -> ExactText.value text
                            | _ -> invalidOp "The review must return JSON text.")
                    | _ -> invalidOp "The review must return a final verdict without tool calls.")
                |> String.concat ""

            ExactText.tryCreate limits.maxInlineUtf8Bytes raw |> require |> ignore
            use document = System.Text.Json.JsonDocument.Parse raw
            let root = document.RootElement
            let fields = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

            if
                fields.Length <> 2
                || Set.ofList fields <> set [ reviewVerdictField; reviewReasonField ]
            then
                invalidOp $"The review must return %s{reviewVerdictField} and %s{reviewReasonField} only."

            let reason =
                root.GetProperty(reviewReasonField).GetString()
                |> Option.ofObj
                |> Option.defaultValue ""

            if String.IsNullOrWhiteSpace reason then
                invalidOp "The review must explain its verdict."

            parseVerdict (
                root.GetProperty(reviewVerdictField).GetString()
                |> Option.ofObj
                |> Option.defaultValue ""
            ),
            reason
        with failure ->
            CheckVerdict.Unknown, failure.Message
