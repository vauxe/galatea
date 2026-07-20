module Galatea.App.LiveEndToEndTests

open System
open System.IO
open System.Threading
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport

let private responseText (response: ModelResponse) =
    response.parts
    |> List.choose (function
        | ModelContent(Text text) -> Some text
        | ModelContent(Referenced reference) -> Some(ContentRef.render reference)
        | ModelContent(Image _) -> None
        | ModelToolCall _ -> None)
    |> String.concat ""

let private responseCalls (response: ModelResponse) =
    response.parts
    |> List.choose (function
        | ModelContent _ -> None
        | ModelToolCall call -> Some call)

let ``LIVE opt-in provider returns an accepted response shape`` () =
    if Environment.GetEnvironmentVariable "GALATEA_E2E_LLM" <> "1" then
        skiptest "set GALATEA_E2E_LLM=1 and GALATEA_E2E_CONFIG=<absolute config path>"

    let configPath = Environment.GetEnvironmentVariable "GALATEA_E2E_CONFIG"

    if
        String.IsNullOrWhiteSpace configPath
        || not (Path.IsPathFullyQualified configPath)
    then
        failtest "GALATEA_E2E_CONFIG must be an absolute path"

    let cfg = File.ReadAllText configPath |> Config.parse
    let resolved = ModelRegistry.resolve cfg
    Expect.isTrue resolved.canUseProvider (resolved.readinessError |> Option.defaultValue "provider is unavailable")

    use modelSession =
        modelSessionFromConfig (FileBlobStore.create (tmpDir ())) ignore cfg

    let model = modelSession.Model

    let prompt =
        { system = [ Text "Reply briefly and truthfully." ]
          elision = None
          recent =
            [ { source = Some(SemanticSeq 1L)
                role = User(Principal "live-test")
                content = [ MessagePart.Content(Text "Say hello in one short sentence.") ]
                artifact = None } ]
          catalog = ToolCatalog.create []
          basedOn = SemanticSeq 1L
          frameDigest = Digest "live-test" }

    use cancellation = new CancellationTokenSource(TimeSpan.FromMinutes 2.0)
    let response = model.respond prompt cancellation.Token |> _.GetAwaiter().GetResult()
    Expect.isFalse (String.IsNullOrWhiteSpace(responseText response)) "the real provider produced reply text"
    Expect.isEmpty (responseCalls response) "no tools were offered"

let tests =
    testList
        "Galatea.App.LiveEndToEndTests"
        [ testList
              "live"
              [ testCase
                    "LIVE opt-in provider returns an accepted response shape"
                    ``LIVE opt-in provider returns an accepted response shape`` ] ]
