module Galatea.App.ConfigExampleTests

open Expecto

open System
open System.IO
open Galatea.App

let rec private findUp (dir: string) (name: string) =
    if File.Exists(Path.Combine(dir, name)) then
        Some dir
    else
        match Directory.GetParent dir with
        | null -> None
        | parent -> findUp parent.FullName name


// Guard the SHIPPED example config: it is JSONC (// comments + trailing commas), so it must parse through the real
// Config parsers. Catches any future syntax slip in the example that a build wouldn't (the file isn't compiled).
let ``the shipped galatea.config.example.json parses as JSONC`` () =
    match findUp AppContext.BaseDirectory "galatea.slnx" with
    | None -> skiptest "repo root not found"
    | Some root ->
        let path = Path.Combine(root, "galatea.config.example.json")
        Expect.isTrue (File.Exists path) "the example config should exist at the repo root"
        let json = File.ReadAllText path
        let cfg = Config.parse json
        Expect.equal cfg.active (Some "anthropic") "the example's active provider parses (JSONC comments tolerated)"
        Expect.isTrue (cfg.providers.ContainsKey "anthropic") "the example's anthropic provider parses"

        for name, kind in
            [ "anthropic", AnthropicKind
              "openai", OpenAiChatKind
              "openai-responses", OpenAiResponsesKind ] do
            let provider = Map.find name cfg.providers
            Expect.equal provider.kind kind "the example uses explicit provider kind"
            Expect.isSome provider.contextWindow "every external provider declares its required contextWindow"

            Expect.isTrue
                (provider.keyEnv
                 |> Option.exists (fun keyEnv -> keyEnv.StartsWith "REPLACE_WITH_"))
                "the example uses placeholder key env names until filled in"

        Expect.isSome (Map.find "anthropic" cfg.providers).maxTokens "the Anthropic profile declares maxTokens"
        // the subscription kind is keyless (authenticates from the codex session), so it is guarded separately
        Expect.isTrue (cfg.providers.ContainsKey "openai-chatgpt") "the example's ChatGPT-subscription provider parses"
        let sub = Map.find "openai-chatgpt" cfg.providers
        Expect.equal sub.kind OpenAiChatGptKind "the subscription kind is explicit"

        Expect.equal sub.keyEnv None "the subscription kind carries no keyEnv (it uses the codex login session)"

        Expect.isSome sub.contextWindow "the example sets the required contextWindow for the subscription kind"
        Expect.isEmpty (Config.parseTools json) "the copyable example layer adds no external tools"

        Expect.equal
            (Config.parseLimits json)
            Config.defaults.limits
            "the example declares the complete default envelope"


let tests =
    testList
        "Galatea.App.ConfigExampleTests"
        [ testList
              "unit"
              [ testCase
                    "the shipped galatea.config.example.json parses as JSONC"
                    ``the shipped galatea.config.example.json parses as JSONC`` ] ]
