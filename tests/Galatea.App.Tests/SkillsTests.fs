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
    AgentContent.tryCreate limits [ ContentPart.Text(exact limits.maxInlineUtf8Bytes value) ]
    |> requireOk "state content"

let private resultText =
    function
    | CallOutcome.Returned(Some content) ->
        match AgentContent.content content with
        | [ ContentPart.Text text ] -> ExactText.value text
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

    registration.handler.execute
        (Galatea.TestSupport.attemptContext "skill-operation")
        (CapabilityCall.Tool request)
        CancellationToken.None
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
    File.WriteAllText(Path.Combine(skillDirectory, "guide.md"), "Package guide.")
    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let workingDirectory =
        exact 16_384L root |> NonBlankText.tryCreate |> requireOk "working directory"

    try
        use store =
            AgentSession.create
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
            registration.handler.replayPolicy
            ReplayPolicy.Repeatable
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

        Expect.stringContains
            (invoke
                resolved.content
                registration
                "{\"operation\":\"resource\",\"name\":\"review\",\"path\":\"guide.md\"}"
             |> resultText)
            "Package guide."
            "any confined Agent Skills resource can be loaded"

        File.AppendAllText(Path.Combine(skillDirectory, "SKILL.md"), "changed\n")

        match invoke resolved.content registration "{\"operation\":\"load\",\"name\":\"review\"}" with
        | CallOutcome.Refused problem ->
            let reason =
                match problem |> Problem.detail |> AgentContent.content with
                | [ ContentPart.Text text ] -> ExactText.value text
                | _ -> ""

            Expect.stringContains reason "changed after activation" "one run keeps one exact skill contract"
        | result -> failtestf "changed instructions returned %A" result
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let ``skill catalog pages every activated package`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-skills-page-test-" + Guid.NewGuid().ToString("N"))

    let skillsDirectory = Path.Combine(root, "skills")
    let storeDirectory = Path.Combine(root, "store")
    Directory.CreateDirectory skillsDirectory |> ignore

    for index in 0..64 do
        let name = sprintf "skill-%02d" index
        let directory = Path.Combine(skillsDirectory, name)
        Directory.CreateDirectory directory |> ignore

        File.WriteAllText(
            Path.Combine(directory, "SKILL.md"),
            sprintf "---\nname: %s\ndescription: Package %d.\n---\n\nInstructions.\n" name index
        )

    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    try
        use store =
            AgentSession.create
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "seed")
                (exact 16_384L root |> NonBlankText.tryCreate |> requireOk "working directory")
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let registration =
            Skills.create skillsDirectory resolved.content (fun () -> 2L) store
            |> requireOk "skills"
            |> Option.defaultWith (fun () -> failtest "valid skills were not published")

        use catalog =
            JsonDocument.Parse(
                invoke resolved.content registration "{\"operation\":\"catalog\",\"offset\":64}"
                |> resultText
            )

        Expect.equal
            (catalog.RootElement.GetProperty("skills").[0].GetProperty("name").GetString())
            "skill-64"
            "pagination reaches every activated package"
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let ``skill activation skips invalid discovered skills`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-skills-invalid-test-" + Guid.NewGuid().ToString("N"))

    let skillsDirectory = Path.Combine(root, "skills")
    let validDirectory = Path.Combine(skillsDirectory, "valid")
    let invalidDirectory = Path.Combine(skillsDirectory, "invalid")
    let storeDirectory = Path.Combine(root, "store")
    Directory.CreateDirectory validDirectory |> ignore
    Directory.CreateDirectory invalidDirectory |> ignore

    File.WriteAllText(
        Path.Combine(validDirectory, "SKILL.md"),
        "---\nname: valid # YAML comments are valid\ndescription: \""
        + String.replicate 1024 "界"
        + "\"\nmetadata:\n  author: galatea\n---\n\nUse it.\n"
    )

    File.WriteAllText(Path.Combine(invalidDirectory, "SKILL.md"), "missing frontmatter")
    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    try
        use store =
            AgentSession.create
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "seed")
                (exact 16_384L root |> NonBlankText.tryCreate |> requireOk "working directory")
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let activation =
            Skills.activate [ skillsDirectory ] resolved.content (fun () -> 2L) store
            |> requireOk "skills"

        Expect.equal activation.names [ "valid" ] "valid YAML and character-counted descriptions remain available"
        Expect.equal activation.notices.Length 1 "the invalid discovered skill is reported"
        Expect.stringContains activation.notices.Head.reason "frontmatter" "the report keeps the exact cause"
        Expect.isSome activation.registration "the valid skill is still published"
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
                    ``skills publish a stable catalog and reject changed instructions``
                testCase "skill catalog pages every activated package" ``skill catalog pages every activated package``
                testCase
                    "skill activation skips invalid discovered skills"
                    ``skill activation skips invalid discovered skills`` ] ]
