module Galatea.App.ConfigExampleTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.RuntimeEndToEndSupport


// Guard the SHIPPED example config: it is JSONC (// comments + trailing commas), so it must parse through the real
// Config parsers. Catches any future syntax slip in the example that a build wouldn't (the file isn't compiled).
let ``the shipped galatea.config.example.json parses as JSONC`` () =
    match findUp (AppContext.BaseDirectory) "galatea.slnx" with
    | None -> skiptest "repo root not found"
    | Some root ->
        let path = Path.Combine(root, "galatea.config.example.json")
        Expect.isTrue (File.Exists path) "the example config should exist at the repo root"
        let json = File.ReadAllText path
        let cfg = Config.parse json
        Expect.equal cfg.active "anthropic" "the example's active provider parses (JSONC comments tolerated)"
        Expect.isTrue (cfg.providers.ContainsKey "anthropic") "the example's anthropic provider parses"
        for name in [ "anthropic"; "openai"; "openai-responses" ] do
            let provider = Map.find name cfg.providers
            Expect.equal provider.kind (Some name) "the example uses explicit provider kind even when profile names are legacy-compatible"
            Expect.isTrue (provider.keyEnv.StartsWith "REPLACE_WITH_") "the example uses placeholder key env names until filled in"
        Expect.isEmpty (Config.parseTools json) "the copyable example layer adds no world tools"
        Expect.equal (Config.parseMcpTimeoutSec json) 600.0 "the example's mcpTimeoutSec parses"


let tests =
    testList "Galatea.App.ConfigExampleTests" [
        testList "e2e" [
            testCase "the shipped galatea.config.example.json parses as JSONC" ``the shipped galatea.config.example.json parses as JSONC``
        ]
    ]
