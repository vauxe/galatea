namespace Galatea.Runtime

open System
open Galatea.Core

module CheckResults =
    type private Header =
        { kind: string
          requirement: string
          version: string option
          verdict: string }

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

    let content limits (report: CheckReport) =
        let header =
            { kind = "check-result"
              requirement = report.requirement
              version = report.version |> Option.map ContentDigest.toText
              verdict = verdict report.verdict }
            |> Serialization.encode
            |> Utf8.decode
            |> ExactText.tryCreate limits.maxInlineUtf8Bytes
            |> require

        AgentContent.tryCreate limits (ContentPart.Text header :: AgentContent.content report.details)
        |> require

    let decode limits body =
        ContentPart.validate limits (AgentContent.content body) |> require

        match AgentContent.content body with
        | ContentPart.Text header :: details ->
            let header = Serialization.decode<Header> (Utf8.encode (ExactText.value header))

            if header.kind <> "check-result" || String.IsNullOrWhiteSpace header.requirement then
                invalidOp "The check result has no valid requirement."

            if header.verdict = "pass" && header.version.IsNone then
                invalidOp "A passing check must identify its input version."

            { requirement = header.requirement
              version = header.version |> Option.map (ContentDigest.tryParse >> require)
              verdict = parseVerdict header.verdict
              details = AgentContent.tryCreate limits details |> require }
        | _ -> invalidOp "The check result has no receipt."
