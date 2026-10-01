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

    let content limits (report: CheckReport) =
        let header =
            { kind = "check-result"
              requirement = report.requirement
              version = report.version |> Option.map ContentDigest.toText
              verdict = verdict report.verdict
              call = None }
            |> Serialization.encode
            |> Utf8.decode
            |> ExactText.tryCreate limits.maxInlineUtf8Bytes
            |> require

        AgentContent.tryCreate limits (ContentPart.Text header :: AgentContent.parts report.details)
        |> require

    let receipt body =
        match AgentContent.parts body with
        | ContentPart.Text header :: _ ->
            let header = Serialization.decode<Header> (Utf8.encode (ExactText.value header))

            if header.kind <> "check-result" || String.IsNullOrWhiteSpace header.requirement then
                invalidOp "The check result has no valid requirement."

            if header.verdict = "pass" && header.version.IsNone then
                invalidOp "A passing check must identify its input version."

            header.requirement,
            header.version |> Option.map (ContentDigest.tryParse >> require),
            parseVerdict header.verdict
        | _ -> invalidOp "The check result has no receipt."

    let decode limits body =
        ContentPart.validateAll limits (AgentContent.parts body) |> require
        let requirement, version, verdict = receipt body

        { requirement = requirement
          version = version
          verdict = verdict
          details = AgentContent.parts body |> List.tail |> AgentContent.tryCreate limits |> require }

    let identifyCall limits call body =
        let requirement, version, result = receipt body

        let header =
            { kind = "check-result"
              requirement = requirement
              version = version |> Option.map ContentDigest.toText
              verdict = verdict result
              call = Some(CallId.toText call) }
            |> Serialization.encode
            |> Utf8.decode
            |> ExactText.tryCreate limits.maxInlineUtf8Bytes
            |> require

        AgentContent.tryCreate limits (ContentPart.Text header :: (AgentContent.parts body |> List.tail))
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
