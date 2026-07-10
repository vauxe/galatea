module Galatea.App.SpawnTests

open Expecto

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport

let private authorityRevision = AuthorityRevision "spawn-test-authority"

let private response text calls artifact =
    ModelResponse.ofParts
        ((if text = "" then [] else [ ModelText text ])
         @ (calls |> List.map ModelToolCall))
        artifact

let private binding () =
    { identity = ModelIdentity "spawn-test-model"
      provider = "test"
      endpoint = "local"
      credentialPrincipal = "none"
      authorityRevision = authorityRevision }

// the text content of a recent tail (the brief reaches a child as a User message)
let private recentText (recent: Message list) =
    recent
    |> List.collect (fun message ->
        message.content
        |> List.choose (function
            | MessagePart.Content part -> Some part
            | _ -> None))
    |> Format.partsText

// a model that echoes whatever reached the child (so we can see the brief landed), then rests.
let private echoModel: ModelClient =
    { binding = binding
      respond = fun prompt _ -> Task.FromResult(response ("child saw: " + recentText prompt.recent) [] None) }

// a model that delegates ONCE, then reports what came back — so the depth guard's "too deep" refusal (raised when a
// child would nest past maxDepth) bubbles up the chain to the top, proving the depth guard fired.
let private recursingModel: ModelClient =
    { binding = binding
      respond =
        fun p _ ->
            let seen =
                p.recent
                |> List.collect (fun t -> t.content)
                |> List.map (function
                    | MessagePart.Content(Text x) -> x
                    | MessagePart.ToolResult(_, Returned ps) -> Format.partsText ps
                    | MessagePart.ToolResult(_, Refused r) -> refusalText r
                    | MessagePart.ToolResult(_, Uncertain u) -> u.detail
                    | _ -> "")
                |> String.concat "\n"

            let r =
                if seen.Contains "too deep" || seen.Contains "depth limit reached" then
                    response "depth limit reached" [] None // a child's report (or the refusal) came back → pass it up
                else
                    response
                        ""
                        [ { tool = ToolName "spawn"
                            args = ToolArgs "{\"task\":\"go deeper\"}" } ]
                        None

            Task.FromResult r }

// build a spawn handler whose children get a shared tool map containing only spawn (so recursion works), driven by `model`.
let private spawnWith (model: ModelClient) : ToolRegistry.Handler =
    let sharedTools: Map<string, ToolDefinition * ToolRegistry.Handler> ref =
        ref Map.empty

    let dependencies: Spawn.Dependencies =
        { model = model
          blobs = blobsIn ()
          clock = clock
          toolAccess = []
          budget = fun () -> { chars = 8000 }
          modelTimeout = TimeSpan.FromSeconds 5.0
          toolTimeout = TimeSpan.FromSeconds 5.0
          authorityRevision = authorityRevision
          authorityPayload = "spawn-test-authority"
          sharedTools = sharedTools }

    let h = Spawn.handler dependencies
    sharedTools.Value <- Map.ofList [ "spawn", (Spawn.schema, h) ]
    h

let ``joined spawn runs a child to rest on the brief and returns its expressed result`` () =
    let h = spawnWith echoModel

    match (h (ToolArgs "{\"task\": \"summarize the report\"}")).Result with
    | Returned p -> Expect.stringContains (Format.partsText p) "summarize the report" "should contain" // the brief reached the child; its output came back
    | Refused e -> failwith (refusalText e)
    // a missing task refuses honestly
    match (h (ToolArgs "{}")).Result with
    | Refused m -> Expect.stringContains (refusalText m) "task" "should contain"
    | Returned _ -> failwith "spawn with no task must refuse"

let ``spawn passes the context handed to it into the child's brief`` () =
    let h = spawnWith echoModel

    match (h (ToolArgs "{\"task\": \"do the thing\", \"context\": \"the secret is plover\"}")).Result with
    | Returned p -> Expect.stringContains (Format.partsText p) "plover" "should contain" // the given context is in the child's view
    | Refused e -> failwith (refusalText e)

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

    let result = (spawnWith model) (ToolArgs "{\"task\":\"pin this\"}")

    match result.Result with
    | Returned parts -> Expect.stringContains (Format.partsText parts) "child-pin" "child pin is furnished"
    | outcome -> failwithf "unexpected spawn outcome: %A" outcome

let ``spawn recursion is depth-bounded — the depth guard refuses past the limit, never fork-bombs`` () =
    let h = spawnWith recursingModel
    let t = h (ToolArgs "{\"task\": \"recurse\"}")

    Expect.isTrue
        (t.Wait(TimeSpan.FromSeconds 20.0))
        "spawn must terminate under the depth guard, never recurse forever"
    // the depth guard must have fired: its "too deep" refusal bubbled up the chain
    match t.Result with
    | Returned p ->
        Expect.stringContains
            (Format.partsText p)
            "depth limit reached"
            "the depth guard's refusal must bubble to the top — proving maxDepth bounded the recursion"
    | Refused m ->
        Expect.stringContains (refusalText m) "too deep" "the top spawn itself was refused at the depth limit"

let ``spawn refuses background work because only joined children have an honest lifetime`` () =
    let h = spawnWith echoModel

    match (h (ToolArgs "{\"task\": \"background-marker-xyz\", \"background\": true}")).Result with
    | Refused refusal -> Expect.stringContains (refusalText refusal) "background" "the removed mode is explicit"
    | Returned _ -> failwith "spawn must not promise a result beyond the joined child lifetime"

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
                    "spawned child furnishes its own pinned memory on the next model call"
                    ``spawned child furnishes its own pinned memory on the next model call``
                testCase
                    "spawn recursion is depth-bounded — the depth guard refuses past the limit, never fork-bombs"
                    ``spawn recursion is depth-bounded — the depth guard refuses past the limit, never fork-bombs``
                testCase
                    "spawn refuses background work because only joined children have an honest lifetime"
                    ``spawn refuses background work because only joined children have an honest lifetime`` ] ]
