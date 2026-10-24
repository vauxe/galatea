module Galatea.App.CheckFixtures

open System
open System.Text.Json
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

[<RequireQualifiedAccess>]
type CheckVerdict =
    | Pass
    | Fail
    | Unknown

module CheckResults =
    let parseVerdict =
        function
        | "pass" -> CheckVerdict.Pass
        | "fail" -> CheckVerdict.Fail
        | _ -> CheckVerdict.Unknown

type CheckReport =
    { checkName: string
      verdict: CheckVerdict
      details: AgentContent }

let report body : CheckReport =
    let text =
        AgentContent.parts body
        |> List.tryPick (function
            | ContentPart.Text value -> Some(ExactText.value value)
            | _ -> None)
        |> Option.defaultValue "{}"

    use json = JsonDocument.Parse text

    { checkName =
        JsonValue.optionalString json.RootElement "requirement"
        |> Option.defaultValue ""
      verdict =
        JsonValue.optionalString json.RootElement "verdict"
        |> Option.defaultValue "unknown"
        |> CheckResults.parseVerdict
      details = body }

let returned =
    function
    | CallOutcome.Returned(ToolOutput.Content(Some body)) -> report body
    | other -> failtestf "Expected check content, got %A" other

type ReviewObservation =
    { call: CallId
      checkName: string
      verdict: CheckVerdict
      text: string }

// Test-model interpretation of ordinary child history. Runtime does not compute these verdicts.
let reviewResults (store: Store) parent =
    let observations = store.Observations() |> ok

    store.Calls()
    |> ok
    |> List.choose (fun (call, _) ->
        match call.target with
        | CallTarget.Tool(tool, _) when call.session = parent && tool.name = "check" ->
            let child = SessionId.derive [ "child"; CallId.toText call.id ] |> ok

            match store.Session child |> ok with
            | Some _ when (store.SessionState child |> ok) = "idle" ->
                let final =
                    store.Calls()
                    |> ok
                    |> List.map fst
                    |> List.filter (fun c -> c.session = child && c.target = CallTarget.Model)
                    |> List.choose (fun model -> observations |> List.tryFind (fun a -> a.id = model.id))
                    |> List.sortByDescending _.position
                    |> List.tryPick (fun a ->
                        match a.outcome with
                        | Some(CallOutcome.Returned(InvocationOutput.Model response)) -> Some response
                        | _ -> None)

                let raw =
                    final
                    |> Option.map (fun response ->
                        response.items
                        |> List.choose (function
                            | ModelItem.Text body -> Some(Content.preview body)
                            | _ -> None)
                        |> String.concat "")
                    |> Option.defaultValue ""

                let verdict =
                    try
                        use json = JsonDocument.Parse raw

                        json.RootElement.GetProperty("verdict").GetString()
                        |> Option.ofObj
                        |> Option.defaultValue "unknown"
                        |> CheckResults.parseVerdict
                    with _ ->
                        CheckVerdict.Unknown

                use arguments = JsonDocument.Parse(ExactText.value tool.arguments)

                Some
                    { call = call.id
                      checkName =
                        arguments.RootElement.GetProperty("name").GetString()
                        |> Option.ofObj
                        |> Option.defaultValue ""
                      verdict = verdict
                      text = raw }
            | _ -> None
        | _ -> None)
