module Galatea.App.SkillsTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private exact maximum value =
    ExactText.tryCreate maximum value |> requireOk "exact text"

let private stateContent limits value =
    StateContent.tryCreate limits [ AgentContent.Text(exact limits.maxInlineUtf8Bytes value) ]
    |> requireOk "state content"

let private resultText =
    function
    | EffectResult.Returned(Some content) ->
        match StateContent.content content with
        | [ AgentContent.Text text ] -> ExactText.value text
        | _ -> failtest "skill result was not one text value"
    | result -> failtestf "skill returned %A" result

let private invoke limits registration arguments =
    let registry =
        ToolRegistry.tryCreate 1 4096L 16_384L [ registration ]
        |> requireOk "tool registry"

    let contract =
        registry
        |> ToolRegistry.publications
        |> List.exactlyOne
        |> ToolPublication.contract

    let request = ToolRequest.create contract (stateContent limits arguments)

    registration.handler.execute "skill-operation" (Effect.CallTool request) CancellationToken.None
    |> fun pending -> pending.GetAwaiter().GetResult()

let ``skills publish a stable catalog and reject changed instructions`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-skills-test-" + Guid.NewGuid().ToString("N"))

    let skillDirectory = Path.Combine(root, "skills", "review")
    let storeDirectory = Path.Combine(root, "store")
    Directory.CreateDirectory skillDirectory |> ignore

    let body =
        "---\nname: review\ndescription: Review a change.\n---\n\nCheck the evidence.\n"

    File.WriteAllText(Path.Combine(skillDirectory, "SKILL.md"), body)
    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let workingDirectory =
        exact 16_384L root |> NonBlankText.tryCreate |> requireOk "working directory"

    try
        use store =
            AgentSession.create
                HostConfig.defaults.maximumThreads
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "seed")
                workingDirectory
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let registration =
            Skills.create (Path.Combine(root, "skills")) resolved.content (fun () -> 2L) store
            |> requireOk "skills"
            |> Option.defaultWith (fun () -> failtest "valid skills were not published")

        Expect.equal
            registration.handler.policy
            AttemptPolicy.Repeatable
            "skill reads can safely resume after an interrupted attempt"

        use catalog =
            JsonDocument.Parse(invoke resolved.content registration "{\"operation\":\"catalog\"}" |> resultText)

        Expect.equal
            (catalog.RootElement.GetProperty("skills").[0].GetProperty("name").GetString())
            "review"
            "catalog exposes the activated package"

        Expect.stringContains
            (invoke resolved.content registration "{\"operation\":\"load\",\"name\":\"review\"}"
             |> resultText)
            "Check the evidence."
            "load returns the exact activated instructions"

        File.AppendAllText(Path.Combine(skillDirectory, "SKILL.md"), "changed\n")

        match invoke resolved.content registration "{\"operation\":\"load\",\"name\":\"review\"}" with
        | EffectResult.Refused content ->
            let reason =
                match StateContent.content content with
                | [ AgentContent.Text text ] -> ExactText.value text
                | _ -> ""

            Expect.stringContains reason "changed after activation" "one run keeps one exact skill contract"
        | result -> failtestf "changed instructions returned %A" result
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let tests =
    testList
        "Galatea.App.SkillsTests"
        [ testList
              "integration"
              [ testCase
                    "skills publish a stable catalog and reject changed instructions"
                    ``skills publish a stable catalog and reject changed instructions`` ] ]
