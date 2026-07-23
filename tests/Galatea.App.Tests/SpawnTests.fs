module Galatea.App.SpawnTests

open Expecto

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport

let private providerAuthority = AuthorityRevision "spawn-test-provider-authority"
let private toolAuthority = AuthorityRevision "spawn-test-tool-authority"

let private response text calls artifact =
    ModelResponse.ofParts
        ((if text = "" then [] else [ ModelContent(Text text) ])
         @ (calls |> List.map ModelToolCall))
        artifact

let private binding =
    { identity = ModelIdentity "spawn-test-model"
      provider = "test"
      endpoint = "local"
      credentialPrincipal = "none"
      authorityRevision = providerAuthority }

// The text content of a recent tail (the brief reaches a child as a user message).
let private recentText (recent: Message list) =
    recent
    |> List.collect (fun message ->
        message.content
        |> List.choose (function
            | MessagePart.Content part -> Some part
            | _ -> None))
    |> Format.partsText

// A model that echoes whatever reached the child, then rests.
let private echoModel: ModelClient =
    { binding = binding
      respond = fun prompt _ -> Task.FromResult(response ("child saw: " + recentText prompt.recent) [] None) }

// A model that delegates once, then reports what came back, so the depth refusal bubbles to the top.
let private recursingModel: ModelClient =
    { binding = binding
      respond =
        fun prompt _ ->
            let seen =
                prompt.recent
                |> List.collect _.content
                |> List.map (function
                    | MessagePart.Content(Text text) -> text
                    | MessagePart.ToolResult(_, Returned returned) -> Format.partsText returned.content
                    | MessagePart.ToolResult(_, Refused refusal) -> refusalText refusal
                    | MessagePart.ToolResult(_, Uncertain uncertainty) -> uncertainty.detail
                    | _ -> "")
                |> String.concat "\n"

            let result =
                if seen.Contains "too deep" || seen.Contains "depth limit reached" then
                    response "depth limit reached" [] None
                else
                    response
                        ""
                        [ { tool = ToolName "spawn"
                            args = ToolArgs "{\"task\":\"go deeper\"}" } ]
                        None

            Task.FromResult result }

// Build the spawn runtime children receive, containing only spawn beyond their own inward built-ins. The child's
// surface itself comes from the one Wiring assembly, exactly as production wiring passes it.
let private spawnWithModelSession (modelSession: unit -> ModelRegistry.ModelSession) : ToolRuntime =
    let blobs = blobsIn ()
    let admissionCapacity = { units = 8000 }

    let rec spawnEntry depth =
        Spawn.entry
            { modelSession = modelSession
              blobs = blobs
              clock = clock
              admissionCapacity = admissionCapacity
              contextTarget = None
              modelTimeout = TimeSpan.FromSeconds 5.0
              reconcileTimeout = TimeSpan.FromSeconds 5.0
              maxCadenceSteps = 100
              providerAuthorityRevision = providerAuthority
              providerAuthorityPayload = "spawn-test-provider-authority"
              toolAuthorityRevision = toolAuthority
              toolAuthorityPayload = "spawn-test-tool-authority"
              depth = depth
              childTools =
                Wiring.childTools blobs admissionCapacity toolAuthority (fun () ->
                    Map.ofList [ "spawn", spawnEntry (depth + 1) ]) }

    ToolRegistry.createWithAuthority toolAuthority (Map.ofList [ "spawn", spawnEntry 0 ])

let private spawnWithSession (modelSession: unit -> ModelClient) =
    spawnWithModelSession (fun () -> new ModelRegistry.ModelSession(modelSession (), ignore))

let private spawnWith (model: ModelClient) = spawnWithSession (fun () -> model)

let ``joined spawn runs a child to rest on the brief and returns its expressed result`` () =
    let tools = spawnWith echoModel

    match callTool tools (ToolName "spawn") (ToolArgs "{\"task\": \"summarize the report\"}") with
    | Returned returned ->
        Expect.stringContains (Format.partsText returned.content) "summarize the report" "should contain"
    | Refused refusal -> failwith (refusalText refusal)

    match callTool tools (ToolName "spawn") (ToolArgs "{}") with
    | Refused refusal -> Expect.stringContains (refusalText refusal) "task" "should contain"
    | Returned _ -> failwith "spawn with no task must refuse"

    match callTool tools (ToolName "spawn") (ToolArgs "{\"task\":\"summarize\",\"context\":1}") with
    | Refused refusal -> Expect.equal refusal.code "invalid_args" "invalid context is not silently removed"
    | Returned _ -> failwith "spawn must refuse a malformed context before creating a child"

    match callTool tools (ToolName "spawn") (ToolArgs "{\"task\":\"summarize\",\"background\":true}") with
    | Refused refusal -> Expect.equal refusal.code "invalid_args" "unknown fields follow the closed schema"
    | Returned _ -> failwith "spawn must refuse fields outside its joined contract"

let ``spawn passes the context handed to it into the child's brief`` () =
    let tools = spawnWith echoModel

    match
        callTool
            tools
            (ToolName "spawn")
            (ToolArgs "{\"task\": \"do the thing\", \"context\": \"the secret is plover\"}")
    with
    | Returned returned -> Expect.stringContains (Format.partsText returned.content) "plover" "should contain"
    | Refused refusal -> failwith (refusalText refusal)

let ``each spawned instance gets its own model transport session`` () =
    let sessions = ref 0
    let closed = ref 0

    let tools =
        spawnWithModelSession (fun () ->
            sessions.Value <- sessions.Value + 1
            new ModelRegistry.ModelSession(echoModel, fun () -> closed.Value <- closed.Value + 1))

    for task in [ "first"; "second" ] do
        match
            callTool
                tools
                (ToolName "spawn")
                (ToolArgs(sprintf "{\"task\":%s}" (System.Text.Json.JsonSerializer.Serialize task)))
        with
        | Returned _ -> ()
        | Refused refusal -> failwith (refusalText refusal)

    Expect.equal sessions.Value 2 "parent and sibling children cannot share provider continuation state"
    Expect.equal closed.Value 2 "each child closes its transport session before returning"

let ``spawned child furnishes its own pinned memory on the next model call`` () =
    let calls = ref 0

    let model: ModelClient =
        { binding = binding
          respond =
            fun prompt _ ->
                calls.Value <- calls.Value + 1

                if calls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "remember"
                                args = ToolArgs "{\"content\":\"child-pin\",\"pin\":true}" } ]
                            None
                    )
                else
                    Task.FromResult(response ("child system: " + Format.partsText prompt.system) [] None) }

    match callTool (spawnWith model) (ToolName "spawn") (ToolArgs "{\"task\":\"pin this\"}") with
    | Returned returned ->
        Expect.stringContains (Format.partsText returned.content) "child-pin" "child pin is furnished"
    | outcome -> failwithf "unexpected spawn outcome: %A" outcome

let ``spawned child exact recall reads its own semantic history`` () =
    let calls = ref 0

    let model: ModelClient =
        { binding = binding
          respond =
            fun prompt _ ->
                calls.Value <- calls.Value + 1

                if calls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "recall"
                                args = ToolArgs "{\"scope\":\"history\"}" } ]
                            None
                    )
                else
                    let recalled =
                        prompt.recent
                        |> List.collect _.content
                        |> List.choose (function
                            | MessagePart.ToolResult(_, Returned returned) -> Some(Format.partsText returned.content)
                            | MessagePart.ToolResult(_, Refused refusal) -> Some(refusalText refusal)
                            | MessagePart.ToolResult(_, Uncertain uncertainty) -> Some uncertainty.detail
                            | _ -> None)
                        |> String.concat "\n"

                    Task.FromResult(response ("child recalled: " + recalled) [] None) }

    match callTool (spawnWith model) (ToolName "spawn") (ToolArgs "{\"task\":\"child-history-marker\"}") with
    | Returned returned ->
        Expect.stringContains
            (Format.partsText returned.content)
            "child-history-marker"
            "the child can recover its exact brief from its own semantic store"
    | outcome -> failwithf "unexpected child recall outcome: %A" outcome

let ``spawn recursion is depth-bounded — the depth guard refuses past the limit, never fork-bombs`` () =
    let task =
        invokeTool (spawnWith recursingModel) (ToolName "spawn") (ToolArgs "{\"task\": \"recurse\"}")

    Expect.isTrue
        (task.Wait(TimeSpan.FromSeconds 20.0))
        "spawn must terminate under the depth guard, never recurse forever"

    match task.Result with
    | Returned returned ->
        Expect.stringContains
            (Format.partsText returned.content)
            "depth limit reached"
            "the depth guard's refusal must bubble to the top — proving maxDepth bounded the recursion"
    | Refused refusal ->
        Expect.stringContains (refusalText refusal) "too deep" "the top spawn itself was refused at the depth limit"

let tests =
    testList
        "Galatea.App.SpawnTests"
        [ testList
              "unit"
              [ testCase
                    "joined spawn runs a child to rest on the brief and returns its expressed result"
                    ``joined spawn runs a child to rest on the brief and returns its expressed result``
                testCase
                    "spawn passes the context handed to it into the child's brief"
                    ``spawn passes the context handed to it into the child's brief``
                testCase
                    "each spawned instance gets its own model transport session"
                    ``each spawned instance gets its own model transport session``
                testCase
                    "spawned child furnishes its own pinned memory on the next model call"
                    ``spawned child furnishes its own pinned memory on the next model call``
                testCase
                    "spawned child exact recall reads its own semantic history"
                    ``spawned child exact recall reads its own semantic history``
                testCase
                    "spawn recursion is depth-bounded — the depth guard refuses past the limit, never fork-bombs"
                    ``spawn recursion is depth-bounded — the depth guard refuses past the limit, never fork-bombs`` ] ]
