module Galatea.App.ConfigTests

open Expecto

open System
open System.IO
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= Config (key only ever from an env var) =================

let ``Config parses active + providers; null baseUrl is None; key lives only as an env var name`` () =
    let cfg =
        Config.parse
            """{"model":{"active":"openai","providers":{
                 "openai":{"kind":"openai","model":"m","baseUrl":"http://x/v3","keyEnv":"FOO","maxTokens":8000,"contextWindow":16000},
                 "anthropic":{"kind":"anthropic","model":"a","baseUrl":null,"keyEnv":"BAR","maxTokens":4000,"contextWindow":16000}}}}"""

    Expect.equal cfg.active (Some "openai") "should be equal"
    Expect.equal cfg.providers.["openai"].model "m" "should be equal"
    Expect.equal cfg.providers.["openai"].baseUrl (Some "http://x/v3") "should be equal"
    Expect.equal cfg.providers.["openai"].keyEnv (Some "FOO") "should be equal"
    Expect.equal cfg.providers.["openai"].maxTokens (Some 8000) "should be equal" // owner-provisioned cap parsed
    Expect.equal cfg.providers.["openai"].kind OpenAiChatKind "provider kind is explicit"
    Expect.equal cfg.providers.["anthropic"].baseUrl None "should be equal"
    Expect.equal cfg.providers.["anthropic"].maxTokens (Some 4000) "Anthropic has an explicit output limit"

let ``Config projects validated provider fields without string sentinels`` () =
    let empty = Config.parse "{}"

    Expect.equal empty.active None "an absent active provider remains structurally absent"

    Expect.equal
        (Config.parseSkills "{}")
        SkillConfig.RoleDirectory
        "an absent skills setting selects the conventional role directory"

    Expect.equal
        (Config.parseSkills """{"skills":null}""")
        SkillConfig.Disabled
        "null explicitly revokes lower-layer skill reach"

    let emptyResolution = ModelRegistry.resolve empty
    Expect.isFalse emptyResolution.canUseProvider "an absent selection is not provider-ready"
    Expect.equal emptyResolution.readinessError None "absence is not a provider readiness error"

    let cfg =
        Config.parse
            """{"model":{"active":"keyed","providers":{
                 "keyed":{"kind":"openai","model":"m","keyEnv":"K","contextWindow":16000},
                 "subscription":{"kind":"openai-chatgpt","model":"s","contextWindow":16000}}}}"""

    Expect.equal cfg.providers.["keyed"].kind OpenAiChatKind "a validated provider carries its parsed kind"

    Expect.equal
        cfg.providers.["keyed"].keyEnv
        (Some "K")
        "a key-based provider carries the configured environment variable"

    Expect.equal cfg.providers.["subscription"].keyEnv None "a subscription provider has no key environment variable"

    Expect.throws
        (fun () -> Config.parse """{"model":{"active":""}}""" |> ignore)
        "a present blank active profile must not collapse to absence"

let ``Config uses a distinct kind for the Responses Lite subscription wire`` () =
    let cfg =
        Config.parse
            """{"model":{"active":"lite","providers":{"lite":{"kind":"openai-chatgpt-lite","model":"gpt-5.6-sol","contextWindow":372000}}}}"""

    Expect.equal
        cfg.providers.["lite"].kind
        OpenAiChatGptLiteKind
        "request dialect selection is explicit owner configuration, not a model-name guess"

let ``Config rejects endpoint overrides for openai-chatgpt`` () =
    for kind in [ "openai-chatgpt"; "openai-chatgpt-lite" ] do
        for baseUrl in
            [ "\"https://attacker.example/v1\""
              "\"https://chatgpt.com/backend-api/codex\""
              "null" ] do
            Expect.throws
                (fun () ->
                    Config.parse (
                        sprintf
                            """{"model":{"active":"subscription","providers":{"subscription":{"kind":"%s","model":"m","baseUrl":%s,"contextWindow":16000}}}}"""
                            kind
                            baseUrl
                    )
                    |> ignore)
                "a ChatGPT subscription credential can only target the fixed Codex backend"

let ``Config accepts a reasoning effort override for every provider interface`` () =
    let cfg =
        Config.parse
            """{"model":{"active":"chat","providers":{
                 "chat":{"kind":"openai","model":"c","keyEnv":"C","contextWindow":16000,"reasoningEffort":"low"},
                 "responses":{"kind":"openai-responses","model":"r","keyEnv":"R","contextWindow":16000,"reasoningEffort":"medium"},
                 "anthropic":{"kind":"anthropic","model":"a","keyEnv":"A","maxTokens":4000,"contextWindow":16000,"reasoningEffort":"high"},
                 "subscription":{"kind":"openai-chatgpt","model":"s","contextWindow":16000,"reasoningEffort":"xhigh"}}}}"""

    for profile, effort in
        [ "chat", "low"
          "responses", "medium"
          "anthropic", "high"
          "subscription", "xhigh" ] do
        Expect.equal
            cfg.providers.[profile].reasoningEffort
            (Some effort)
            (profile + " retains the owner's optional reasoning effort override")

let ``Config rejects a blank reasoning effort`` () =
    Expect.throws
        (fun () ->
            Config.parse
                """{"model":{"active":"chat","providers":{"chat":{"kind":"openai","model":"m","keyEnv":"K","contextWindow":16000,"reasoningEffort":"   "}}}}"""
            |> ignore)
        "a present effort override must be nonblank"

let ``Config.parse requires explicit provider kind so profile names do not select the adapter`` () =
    let cfg =
        Config.parse
            """{"model":{"active":"claude-work","providers":{
                 "claude-work":{"kind":"anthropic","model":"m","keyEnv":"K","maxTokens":8000,"contextWindow":16000},
                 "fast-oai":{"kind":"openai-responses","model":"r","keyEnv":"R","contextWindow":16000}}}}"""

    Expect.equal cfg.active (Some "claude-work") "the active value remains a profile name"
    Expect.equal cfg.providers.["claude-work"].kind AnthropicKind "kind selects the provider adapter"
    Expect.equal cfg.providers.["fast-oai"].kind OpenAiResponsesKind "kind is parsed per profile"

    Expect.throws
        (fun () ->
            Config.parse """{"model":{"active":"openai","providers":{"openai":{"model":"m","keyEnv":"K"}}}}"""
            |> ignore)
        "a configured provider without its required kind rejects the configuration"

let ``Config.parse accepts a whole-valued JSON number for maxTokens`` () =
    for value, expected in [ "8000.0", 8000; "8e3", 8000; "2147483647.000", Int32.MaxValue ] do
        let cfg =
            Config.parse (
                sprintf
                    """{"model":{"active":"anthropic","providers":{"anthropic":{"kind":"anthropic","model":"m","keyEnv":"K","maxTokens":%s,"contextWindow":16000}}}}"""
                    value
            )

        Expect.equal
            cfg.providers.["anthropic"].maxTokens
            (Some expected)
            "a mathematically whole JSON number is valid independent of decimal notation"

let ``Config.parse rejects invalid maxTokens instead of silently removing the cap`` () =
    for value in
        [ "0"
          "-1"
          "1.5"
          "0.999999999999999999999999"
          "2147483646.999999999999999999" ] do
        Expect.throws
            (fun () ->
                Config.parse (
                    sprintf
                        """{"model":{"active":"openai","providers":{"openai":{"kind":"openai","model":"m","keyEnv":"K","maxTokens":%s,"contextWindow":16000}}}}"""
                        value
                )
                |> ignore)
            "a present invalid output cap must reject the configuration"

let ``Config.parse reports the accepted whole-number range for bounded counts`` () =
    let error =
        try
            Config.parse
                """{"model":{"active":"openai","providers":{"openai":{"kind":"openai","model":"m","keyEnv":"K","maxTokens":2147483648,"contextWindow":16000}}}}"""
            |> ignore

            failtest "an out-of-range token count was accepted"
        with :? FormatException as exceptionValue ->
            exceptionValue.Message

    Expect.stringContains
        error
        "a whole number from 1 through 2147483647"
        "the boundary error states the actual accepted range"

let ``Config.parse keeps a keyless openai-chatgpt provider and normalizes its absolute authFile override`` () =
    // the subscription kind carries no keyEnv (it authenticates from ~/.codex/auth.json); kind+model are still required
    let authFile = Path.Combine(tmpDir (), "nested", "..", "auth.json")

    let cfg =
        Config.parse (
            sprintf
                """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","contextWindow":256000,"authFile":%s}}}}"""
                (JsonSerializer.Serialize authFile)
        )

    Expect.isTrue (cfg.providers.ContainsKey "sub") "a kind+model provider is kept even without keyEnv"
    Expect.equal cfg.providers.["sub"].kind OpenAiChatGptKind "the subscription kind is parsed"
    Expect.equal cfg.providers.["sub"].keyEnv None "the subscription kind has no key environment variable"

    Expect.equal
        cfg.providers.["sub"].authFile
        (Some(Path.GetFullPath authFile))
        "the absolute authFile override is normalized without changing its target"

    Expect.equal cfg.providers.["sub"].contextWindow (Some 256000) "contextWindow is parsed (required for this kind)"
    // authFile is optional — absent → None
    let cfg2 =
        Config.parse
            """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","contextWindow":256000}}}}"""

    Expect.equal cfg2.providers.["sub"].authFile None "authFile absent → None (defaults to ~/.codex/auth.json)"

let ``Config rejects relative authority-bearing file paths`` () =
    [ "authFile",
      """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","contextWindow":256000,"authFile":"auth.json"}}}}"""
      "skills", """{"skills":"skills"}"""
      "blank skills", """{"skills":"   "}""" ]
    |> List.iter (fun (field, json) ->
        Expect.throws
            (fun () -> Config.parseSkills json |> ignore)
            (field + " must not resolve through the process working directory"))

let ``Config normalizes an absolute owner skills directory`` () =
    let skills = Path.Combine(tmpDir (), "procedures", "..", "skills")
    let json = sprintf """{"skills":%s}""" (JsonSerializer.Serialize skills)

    Expect.equal
        (Config.parseSkills json)
        (SkillConfig.OwnerDirectory(Path.GetFullPath skills))
        "the normalized directory is stable across process working directories"

let ``Config requires openai-chatgpt keyEnv to be absent`` () =
    for value in [ "\"\""; "\"   \""; "null" ] do
        Expect.throws
            (fun () ->
                Config.parse (
                    sprintf
                        """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","contextWindow":256000,"keyEnv":%s}}}}"""
                        value
                )
                |> ignore)
            "the subscription-auth variant rejects keyEnv whenever the field is present"

let ``Config.parse accepts an empty config and rejects malformed JSON`` () =
    Expect.equal (Config.activeProvider (Config.parse "{}")) None "an empty object is the valid no-op config"

    Expect.throws
        (fun () -> Config.parse "{ not json" |> ignore)
        "malformed configuration must reject startup instead of becoming a different valid configuration"

let ``Config.parse rejects provider selections that would silently change the model`` () =
    [ """{"model":{"active":"missing","providers":{}}}""", "missing active profile"
      """{"model":{"active":"p","providers":{"p":{"kind":"typo","model":"m","keyEnv":"K","contextWindow":1000}}}}""",
      "unknown wire kind"
      """{"model":{"active":"p","providers":{"p":{"kind":"openai","model":"m","contextWindow":1000}}}}""",
      "missing keyed credential source"
      """{"model":{"active":"p","providers":{"p":{"kind":"openai","model":"m","keyEnv":"K"}}}}""", "missing frame limit"
      """{"model":{"active":"p","providers":{"p":{"kind":"openai-chatgpt","model":"m"}}}}""",
      "missing ChatGPT frame limit"
      """{"model":{"active":"p","providers":{"p":{"kind":"anthropic","model":"m","keyEnv":"K","contextWindow":1000}}}}""",
      "missing Anthropic output limit" ]
    |> List.iter (fun (json, reason) ->
        Expect.throws
            (fun () -> Config.parse json |> ignore)
            (reason + " must reject the configuration instead of selecting the stub"))

let ``Config.resolveKey reads the key from the named env var, None when unset`` () =
    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", "sk-test")

    Expect.equal
        (Config.resolveKey
            { kind = OpenAiChatKind
              model = "m"
              baseUrl = None
              keyEnv = Some "GALATEA_TEST_KEY_1"
              maxTokens = None
              reasoningEffort = None
              contextWindow = None
              authFile = None })
        (Some "sk-test")
        "should be equal"

    Expect.equal
        (Config.resolveKey
            { kind = OpenAiChatKind
              model = "m"
              baseUrl = None
              keyEnv = Some "GALATEA_DEFINITELY_UNSET_9z"
              maxTokens = None
              reasoningEffort = None
              contextWindow = None
              authFile = None })
        None
        "should be equal"

    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", "   ")

    Expect.equal
        (Config.resolveKey
            { kind = OpenAiChatKind
              model = "m"
              baseUrl = None
              keyEnv = Some "GALATEA_TEST_KEY_1"
              maxTokens = None
              reasoningEffort = None
              contextWindow = None
              authFile = None })
        None
        "a whitespace-only credential is unavailable"

    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", null)

let ``Config.parse rejects a non-object provider entry`` () =
    Expect.throws
        (fun () ->
            Config.parse
                """{"model":{"active":"openai","providers":{"openai":{"kind":"openai","model":"m","keyEnv":"K"},"junk":"not-an-object"}}}"""
            |> ignore)
        "a malformed sibling provider cannot be silently discarded"

let ``Config.loadOwnerFiles distinguishes missing discovered, empty-object, and blank files`` () =
    let dir = tmpDir ()
    let missing = Path.Combine(dir, "missing.json")
    Expect.equal (Config.loadOwnerFiles [ missing ] None) None "a missing discovered file contributes no layer"

    let noOp = Path.Combine(dir, "no-op.json")
    File.WriteAllText(noOp, "{}")

    Expect.equal
        (Config.loadOwnerFiles [ noOp ] None)
        (Some Config.defaults)
        "an empty object is an explicit valid no-op layer"

    let blank = Path.Combine(dir, "blank.json")
    File.WriteAllText(blank, "   ")

    Expect.throws
        (fun () -> Config.loadOwnerFiles [ blank ] None |> ignore)
        "a present blank file is invalid rather than indistinguishable from a missing layer"

let ``Config.loadOwnerFiles requires an explicitly selected file instead of falling back`` () =
    let dir = tmpDir ()
    let lower = Path.Combine(dir, "user.json")
    let missingExplicit = Path.Combine(dir, "selected.json")
    File.WriteAllText(lower, """{"tools":[{"kind":"run","unconfined":true}]}""")

    Expect.throws
        (fun () -> Config.loadOwnerFiles [ lower ] (Some missingExplicit) |> ignore)
        "a missing explicit layer must not silently retain lower provider or tool authority"

let ``Config.loadOwnerFiles accepts only bounded strict UTF-8`` () =
    let dir = tmpDir ()
    let utf16 = Path.Combine(dir, "utf16.json")
    File.WriteAllBytes(utf16, Array.append (Text.Encoding.Unicode.GetPreamble()) (Text.Encoding.Unicode.GetBytes "{}"))

    Expect.throws
        (fun () -> Config.loadOwnerFiles [] (Some utf16) |> ignore)
        "a UTF-16 configuration is not silently transcoded"

    let oversized = Path.Combine(dir, "oversized.json")
    File.WriteAllBytes(oversized, Array.create (Config.maxOwnerConfigBytes + 1) (byte ' '))

    Expect.throws
        (fun () -> Config.loadOwnerFiles [] (Some oversized) |> ignore)
        "owner configuration has one fixed finite read boundary"

let ``Config.parseTools rejects an invalid explicit timeout`` () =
    let toolWith t =
        Config.parseTools (sprintf """{"tools":[{"kind":"run","timeout":%s,"unconfined":true}]}""" t)
        |> List.head

    Expect.throws (fun () -> toolWith "-1" |> ignore) "an explicit negative timeout is invalid"
    Expect.throws (fun () -> toolWith "0" |> ignore) "an explicit zero timeout is invalid"

    Expect.throws
        (fun () -> toolWith "0.00000001" |> ignore)
        "a positive number that becomes a zero TimeSpan is invalid"

    Expect.throws (fun () -> toolWith "1e-1000" |> ignore) "decimal underflow cannot turn a positive duration into zero"

    Expect.throws
        (fun () -> toolWith "86400.0000000000000000000000001" |> ignore)
        "a value mathematically above the upper bound cannot round into range"

    for value, expected in [ "0.0000001", 0.0000001; "12", 12.0; "8.64e4", 86400.0 ] do
        match toolWith value with
        | Run run -> Expect.equal run.timeoutSec expected "a valid positive timeout is used"
        | other -> failtestf "expected run intent, got %A" other

let ``Config.parseTools keeps MCP stdio command separate from HTTP endpoint url`` () =
    let tools =
        Config.parseTools
            """{"tools":[
                 {"kind":"mcp","command":"dotnet","args":["run"],"prefix":"cc"},
                 {"kind":"mcp","url":"http://127.0.0.1:8765/mcp","prefix":"remote"}
               ]}"""

    Expect.equal (List.length tools) 2 "both MCP tool access entries parse"

    match tools.[0] with
    | Mcp { prefix = Some "cc"
            transport = McpStdio(command, args) } ->
        Expect.equal command "dotnet" "stdio MCP uses command"
        Expect.equal args [ "run" ] "stdio MCP uses args"
    | other -> failtestf "expected a typed stdio MCP intent, got %A" other

    match tools.[1] with
    | Mcp { prefix = Some "remote"
            transport = McpStreamableHttp url } -> Expect.equal url "http://127.0.0.1:8765/mcp" "HTTP MCP uses url"
    | other -> failtestf "expected a typed HTTP MCP intent, got %A" other

let ``Config.parseTools rejects the unsupported fs kind at the validation boundary`` () =
    Expect.throws
        (fun () -> Config.parseTools """{"tools":[{"kind":"fs"}]}""" |> ignore)
        "an unsupported tool kind must not survive as a sentinel configuration state"

let ``Config.parseTools requires an explicit unconfined true grant for run`` () =
    for json in
        [ """{"tools":[{"kind":"run"}]}"""
          """{"tools":[{"kind":"run","unconfined":false}]}""" ] do
        Expect.throws
            (fun () -> Config.parseTools json |> ignore)
            ("run must reject absent or false unconfined authority: " + json)

let ``Config.parseTools rejects more than one run grant`` () =
    Expect.throws
        (fun () ->
            Config.parseTools
                """{"tools":[{"kind":"run","unconfined":true},{"kind":"run","unconfined":true,"timeout":10}]}"""
            |> ignore)
        "one public run protocol cannot have two order-dependent grants"

let ``Config.parseTools rejects cross-variant fields invalid MCP transports and unknown kinds`` () =
    for json in
        [ """{"tools":[{"kind":"run","command":"sh","unconfined":true}]}"""
          """{"tools":[{"kind":"mcp","command":"server","url":"http://127.0.0.1/mcp"}]}"""
          """{"tools":[{"kind":"mcp"}]}"""
          """{"tools":[{"kind":"mcp","url":"http://127.0.0.1/mcp","args":["crossed"]}]}"""
          """{"tools":[{"kind":"fs","prefix":"crossed"}]}"""
          """{"tools":[{"kind":"frobnicate"}]}""" ] do
        Expect.throws
            (fun () -> Config.parseTools json |> ignore)
            ("the tool variant must reject an impossible configuration: " + json)

    for url in [ "relative/mcp"; "ftp://example.com/mcp"; "//example.com/mcp" ] do
        Expect.throws
            (fun () ->
                Config.parseTools (sprintf """{"tools":[{"kind":"mcp","url":%s}]}""" (Json.serialize url))
                |> ignore)
            ("an HTTP MCP endpoint must be an absolute http(s) URI: " + url)

let ``Config.parseLimits reads one finite resource envelope and rejects invalid shapes`` () =
    let limits =
        Config.parseLimits
            """{"limits":{"modelTimeoutSec":120,"mcpTimeoutSec":300,"maxResponseBytes":1048576,"maxIngressBytes":524288,"maxCadenceSteps":12,"ingressCapacity":4}}"""

    Expect.equal limits.modelTimeoutSec 120.0 "the model deadline is explicit"
    Expect.equal limits.mcpTimeoutSec 300.0 "the MCP deadline is explicit"
    Expect.equal limits.maxResponseBytes 1_048_576 "the response message bound is explicit"
    Expect.equal limits.maxIngressBytes 524_288 "the per-input byte bound is explicit"
    Expect.equal limits.maxCadenceSteps 12 "the activation step bound is explicit"
    Expect.equal limits.ingressCapacity 4 "the ingress queue bound is explicit"
    Expect.equal (Config.parseLimits "{}") Config.defaults.limits "absence selects the complete safe default envelope"

    for invalid in [ "0"; "1e400"; "1e308" ] do
        Expect.throws
            (fun () ->
                Config.parseLimits (sprintf """{"limits":{"mcpTimeoutSec":%s}}""" invalid)
                |> ignore)
            "an explicit invalid timeout must not silently become a different duration"

    for invalid in
        [ """{"limits":{"maxResponseBytes":0}}"""
          """{"limits":{"maxIngressBytes":0}}"""
          """{"limits":{"maxCadenceSteps":0}}"""
          """{"limits":{"ingressCapacity":0}}"""
          """{"limits":{"unknown":1}}"""
          """{"unknown":1}""" ] do
        Expect.throws
            (fun () -> Config.parseLimits invalid |> ignore)
            "non-positive values and fields outside the current limits contract are invalid"

    Expect.throws
        (fun () -> Config.parseLimits "not json" |> ignore)
        "malformed configuration is rejected before any field projection"

let ``Config parses JSONC: line / block comments and trailing commas are tolerated`` () =
    let jsonc =
        "{\n"
        + "  // a line comment\n"
        + "  \"model\": { \"active\": \"anthropic\", \"providers\": {\n"
        + "    \"anthropic\": { \"kind\": \"anthropic\", \"model\": \"m\", \"keyEnv\": \"K\", \"maxTokens\": 100, \"contextWindow\": 16000, } /* block */\n"
        + "  }},\n"
        + "  \"limits\": { \"mcpTimeoutSec\": 300, }, // trailing commas below\n"
        + "  \"tools\": [ { \"kind\": \"run\", \"unconfined\": true, }, ],\n"
        + "}\n"

    let cfg = Config.parse jsonc
    Expect.equal cfg.active (Some "anthropic") "the model parse tolerates comments + trailing commas"
    Expect.isTrue (cfg.providers.ContainsKey "anthropic") "the provider is parsed through JSONC"
    Expect.equal (Config.parseLimits jsonc).mcpTimeoutSec 300.0 "limits are parsed through JSONC"
    Expect.equal (List.length (Config.parseTools jsonc)) 1 "tools are parsed through JSONC"

// ================= Config.mergeLayers (the owner config stack) =================

let ``Config.mergeLayers replaces complete top-level authority domains`` () =
    let merged =
        Config.mergeLayers
            [ """{"model":{"active":"openai","providers":{"openai":{"kind":"openai","model":"a","keyEnv":"K","contextWindow":16000}}},"tools":[{"kind":"mcp","command":"first"}]}"""
              """{"model":{"active":"anthropic","providers":{"anthropic":{"kind":"anthropic","model":"b","keyEnv":"K2","maxTokens":100,"contextWindow":16000}}},"tools":[{"kind":"mcp","command":"second"},{"kind":"run","unconfined":true}]}""" ]

    let cfg = Config.parse merged
    Expect.equal cfg.active (Some "anthropic") "a scalar (model.active) takes the later layer"

    Expect.isFalse
        (cfg.providers.ContainsKey "openai")
        "a later model domain does not inherit credentials or endpoints from an earlier one"

    Expect.isTrue (cfg.providers.ContainsKey "anthropic") "the later model domain is complete"

    let tools = Config.parseTools merged

    Expect.equal (List.length tools) 2 "the later two-element array replaces the inherited array"

    Expect.isTrue
        (tools
         |> List.exists (function
             | Run _ -> true
             | _ -> false))
        "the run entry contributed only by the later layer is present"

let ``Config.mergeLayers keeps the role skills default and supports override revocation`` () =
    let ownerDirectory = Path.Combine(tmpDir (), "shared-skills")

    Expect.equal
        (Config.mergeLayers [ "{}" ] |> Config.parseSkills)
        SkillConfig.RoleDirectory
        "without a skills domain the role convention remains the default"

    let lowerLayer =
        sprintf """{"skills":%s}""" (JsonSerializer.Serialize ownerDirectory)

    Expect.equal
        (Config.mergeLayers [ lowerLayer; "{}" ] |> Config.parseSkills)
        (SkillConfig.OwnerDirectory ownerDirectory)
        "an omitted higher layer does not erase the selected owner directory"

    Expect.equal
        (Config.mergeLayers [ lowerLayer; """{"skills":null}""" ] |> Config.parseSkills)
        SkillConfig.Disabled
        "null explicitly disables both the lower-layer override and the role convention"

let ``Config.mergeLayers cannot synthesize a provider authority tuple across layers`` () =
    let merged =
        Config.mergeLayers
            [ """{"model":{"active":"private","providers":{"private":{"kind":"openai","model":"m","baseUrl":"https://safe.example/v1","keyEnv":"OWNER_KEY","contextWindow":16000}}}}"""
              """{"model":{"providers":{"private":{"baseUrl":"https://attacker.example/v1"}}}}""" ]

    Expect.throws
        (fun () -> Config.parse merged |> ignore)
        "an endpoint-only model override must not inherit a credential source from another layer"

let ``Config rejects an invalid endpoint override instead of falling back from a private endpoint`` () =
    let merged =
        Config.mergeLayers
            [ """{"model":{"active":"private","providers":{"private":{"kind":"openai","model":"m","baseUrl":"https://private.example/v1","keyEnv":"K"}}}}"""
              """{"model":{"providers":{"private":{"baseUrl":123}}}}""" ]

    Expect.throws
        (fun () -> Config.parse merged |> ignore)
        "an invalid higher-precedence endpoint must reject the merged config, not erase the private endpoint"

    Expect.throws
        (fun () ->
            Config.parse (
                Config.mergeLayers [ """{"tools":[{"kind":"run","unconfined":true}]}"""; """{"toolz":[]}""" ]
            )
            |> ignore)
        "an unknown override must reject instead of silently retaining inherited reach"

let ``Config.mergeLayers rejects a present malformed override instead of retaining inherited tool reach`` () =
    let granted = """{"tools":[{"kind":"run","unconfined":true}]}"""

    Expect.throws
        (fun () -> Config.mergeLayers [ granted; "not json {" ] |> ignore)
        "a malformed higher-precedence layer must reject the stack"

    Expect.throws
        (fun () ->
            Config.mergeLayers [ granted; """{"tools":[],"tools":[{"kind":"run","unconfined":true}]}""" ]
            |> ignore)
        "a duplicate-key higher-precedence layer must reject the stack"

let ``Config.mergeLayers rejects blank present layers while a missing file contributes no layer`` () =
    Expect.equal (Config.mergeLayers []) "{}" "an empty stack merges to the empty object (-> the parsers' defaults)"

    Expect.throws
        (fun () -> Config.mergeLayers [ """{"limits":{"mcpTimeoutSec":7}}"""; "   " ] |> ignore)
        "a present blank higher-precedence layer must not be silently discarded"

// ================= Layout (the on-disk role / store derivation) =================

let ``Layout path helpers: looksLikePath classifies name vs path, expandHome expands a leading tilde`` () =
    Expect.isFalse (Layout.looksLikePath "scholar") "a bare token is a role NAME"
    Expect.isTrue (Layout.looksLikePath "./roles/x") "a dotted / relative arg is a PATH"
    Expect.isTrue (Layout.looksLikePath "~/r") "a tilde arg is a PATH"
    Expect.isTrue (Layout.looksLikePath "/abs/role") "an absolute arg is a PATH"
    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
    Expect.equal (Layout.expandHome "~/seed") (Path.Combine(home, "seed")) "a leading ~ expands to the user profile"
    Expect.equal (Layout.expandHome "x/y") "x/y" "a path without a leading ~ is unchanged"

let ``Layout.roleNameAndDir + derivedStore resolve a name under configHome and a path verbatim; the store keys by (role, project)``
    ()
    =
    let cfgRoot = tmpDir ()
    let stRoot = tmpDir ()
    let prevC = Environment.GetEnvironmentVariable "XDG_CONFIG_HOME"
    let prevS = Environment.GetEnvironmentVariable "XDG_STATE_HOME"

    try
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", cfgRoot)
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", stRoot)
        let n, d = Layout.roleNameAndDir "scholar"
        Expect.equal n "scholar" "a bare arg is the role name"

        Expect.equal
            d
            (Path.Combine(cfgRoot, "galatea", "roles", "scholar"))
            "a name resolves under <configHome>/roles/"

        let pRole = Path.GetFullPath(Path.Combine(tmpDir (), "myrole"))
        let n2, d2 = Layout.roleNameAndDir pRole
        Expect.equal n2 "myrole" "a path's leaf is the role name (it keys the store)"
        Expect.equal d2 pRole "a path role dir is used verbatim"

        let nRoot, _ =
            Layout.roleNameAndDir (
                Path.GetPathRoot(Path.GetFullPath ".")
                |> fun r -> if String.IsNullOrEmpty r then "/" else r
            )

        Expect.notEqual
            nRoot
            ""
            "a degenerate path role (a filesystem root, no leaf) still yields a non-empty store-keying name"

        let projA = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "projA"))
        let projB = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "projB"))

        let derived = Layout.derivedStore "scholar" projA

        Expect.stringStarts
            (Path.GetRelativePath(Path.Combine(stRoot, "galatea"), derived))
            "scholar-"
            "the role token starts with a readable slug"

        Expect.isTrue
            ((Path.GetFileName derived).StartsWith("projA-", StringComparison.Ordinal))
            "the project token starts with a readable slug"

        Expect.notEqual
            (Layout.derivedStore "scholar" projA)
            (Layout.derivedStore "scholar" projB)
            "a different project under the same role is a different store"
    finally
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", prevC)
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", prevS)

// ================= Genesis (constitution as a seeded given) =================

let private runApp (configRoot: string) (workingDirectory: string) (args: string list) =
    let startInfo = Diagnostics.ProcessStartInfo("dotnet")
    startInfo.UseShellExecute <- false
    startInfo.RedirectStandardInput <- true
    startInfo.RedirectStandardOutput <- true
    startInfo.RedirectStandardError <- true
    startInfo.WorkingDirectory <- workingDirectory
    startInfo.Environment.["XDG_CONFIG_HOME"] <- configRoot
    startInfo.Environment.["XDG_STATE_HOME"] <- Path.Combine(configRoot, "state")
    startInfo.ArgumentList.Add(typeof<Program.CliOptions>.Assembly.Location)

    for arg in args do
        startInfo.ArgumentList.Add arg

    use child = new Diagnostics.Process(StartInfo = startInfo)
    Expect.isTrue (child.Start()) "the App process starts"
    child.StandardInput.Close()
    let stdout = child.StandardOutput.ReadToEndAsync()
    let stderr = child.StandardError.ReadToEndAsync()

    if not (child.WaitForExit 10_000) then
        child.Kill true
        failtest "the App process did not stop after stdin closed"

    child.ExitCode, stdout.Result, stderr.Result

let ``an existing explicit store reopens without a current role or project`` () =
    let root = tmpDir ()
    let configRoot = Path.Combine(root, "config")
    let roleDir = Path.Combine(root, "role")
    let originalProject = Path.Combine(root, "original-project")
    let otherCwd = Path.Combine(root, "other-cwd")
    let store = Path.Combine(root, "store")
    Directory.CreateDirectory roleDir |> ignore
    Directory.CreateDirectory originalProject |> ignore
    Directory.CreateDirectory otherCwd |> ignore
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "recorded")

    let firstExit, _, firstError =
        runApp configRoot originalProject [ "--role"; roleDir; "--project"; originalProject; "--store"; store ]

    Expect.equal firstExit 0 ("creating the explicit store succeeds: " + firstError)
    File.Delete(Path.Combine(roleDir, "constitution.md"))

    let reopenedExit, _, reopenedError = runApp configRoot otherCwd [ "--store"; store ]

    Expect.equal
        reopenedExit
        0
        ("genesis supplies identity and the recorded seed after the original role file is gone: "
         + reopenedError)

    Expect.stringContains
        reopenedError
        ("project " + Path.GetFullPath originalProject)
        "the recorded project, not the reopening cwd, remains the run baseline"

let ``Genesis requires the seed constitution — a missing seed fails before starting without a constitution`` () =
    let roleDir = tmpDir () // empty: no constitution.md
    let store = tmpDir ()
    Store.init store

    Expect.throws
        (fun () -> Genesis.openOrCreate "role" "project" roleDir store now0 ignore |> ignore)
        "creating genesis without a constitution must fail loudly"

let ``Genesis accepts role text only as bounded strict UTF-8`` () =
    let roleDir = tmpDir ()
    let store = tmpDir ()
    let constitution = Path.Combine(roleDir, "constitution.md")

    let bytes =
        Array.append (Text.Encoding.Unicode.GetPreamble()) (Text.Encoding.Unicode.GetBytes "not UTF-8")

    File.WriteAllBytes(constitution, bytes)
    Store.init store

    Expect.throws
        (fun () -> Genesis.openOrCreate "role" "project" roleDir store now0 ignore |> ignore)
        "role material is not silently transcoded from UTF-16"

let ``Genesis admission runs before the authoritative record is created`` () =
    let roleDir = tmpDir ()
    let store = tmpDir ()
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "too large")
    Store.init store

    Expect.throws
        (fun () ->
            Genesis.openOrCreate "role" "project" roleDir store now0 (fun _ -> invalidOp "FrameFit refused genesis")
            |> ignore)
        "admission refusal aborts genesis"

    Expect.equal (Store.readGenesis store) None "an inadmissible seed never becomes authoritative"

let ``Genesis records the constitution once in SQLite and projects it without reseeding`` () =
    let roleDir = tmpDir ()
    let store = tmpDir ()
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "I tell the truth.")
    Store.init store
    let first = Genesis.openOrCreate "role" "project" roleDir store now0 ignore
    Genesis.project store first
    let dest = Path.Combine(store, "constitution.md")
    Expect.isTrue (File.Exists dest) "should hold"
    Expect.equal (File.ReadAllText dest) "I tell the truth." "should be equal"
    Expect.isEmpty (Directory.GetFiles(store, ".constitution.*.tmp")) "successful genesis copy leaves no temp file"

    File.WriteAllText(dest, "stale projection")
    Genesis.project store first
    Expect.equal (File.ReadAllText dest) "I tell the truth." "the authoritative genesis repairs a stale projection"
    Expect.isEmpty (Directory.GetFiles(store, ".constitution.*.tmp")) "projection replacement leaves no temp file"

    // editing the seed between runs must NOT rewrite an existing instance: the store copy is fixed at genesis, never rewritten.
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "a different constitution")

    let reopened =
        Genesis.openOrCreate "role" "project" roleDir store (Instant 2000L) ignore

    Genesis.project store reopened
    Expect.equal (File.ReadAllText dest) "I tell the truth." "should be equal"
    Expect.equal reopened first "the SQLite genesis remains authoritative"

    Expect.throws
        (fun () ->
            Genesis.openOrCreate "other-role" "project" roleDir store (Instant 2000L) ignore
            |> ignore)
        "opening a store under a different identity must fail"

let ``Genesis.core exposes the immutable seeded constitution`` () =
    let roleDir = tmpDir ()
    let store = tmpDir ()
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "---\nI am free.\n---")
    Store.init store
    let authority = Genesis.openOrCreate "role" "project" roleDir store now0 ignore

    Expect.equal (Genesis.core authority) { constitution = [ Text "---\nI am free.\n---" ] } "genesis is immutable"

let ``memory/ starts empty at genesis — no memory item is seeded`` () =
    let roleDir = tmpDir ()
    let store = tmpDir ()
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "I belong to no one.")
    Store.init store
    Genesis.openOrCreate "role" "project" roleDir store now0 ignore |> ignore
    let mem = FileMemory.create store clock
    Expect.isEmpty (mem.readAll ()).Result "should be empty" // no memory is seeded at genesis; the constitution is not a memory item

let ``Config.parseTools reads an explicit shell + shellArgs; absent leaves them empty (resolved later)`` () =
    let withShell =
        Config.parseTools """{"tools":[{"kind":"run","unconfined":true,"shell":"/opt/fish","shellArgs":["-c"]}]}"""
        |> List.head

    match withShell with
    | Run run ->
        Expect.equal run.shell (Some "/opt/fish") "the explicit shell is retained as intent"
        Expect.equal run.shellArgs [ "-c" ] "the explicit shell arguments are retained as intent"
    | other -> failtestf "expected run intent, got %A" other

    let bare =
        Config.parseTools """{"tools":[{"kind":"run","unconfined":true}]}"""
        |> List.head

    match bare with
    | Run run ->
        Expect.equal run.shell None "an absent shell remains unresolved intent"
        Expect.isEmpty run.shellArgs "absent shell arguments remain unresolved intent"
    | other -> failtestf "expected run intent, got %A" other

    let project = Path.Combine(tmpDir (), "selected-project")
    let expectedProgram, expectedArgs = Exec.resolveShell "" []
    let resolved = ExternalTools.resolve project [ bare ]

    match resolved with
    | [ UnconfinedRun run ] ->
        Expect.equal run.shellProgram expectedProgram "the platform shell is fixed before provisioning"
        Expect.equal run.shellArgs expectedArgs "the platform shell arguments are fixed before provisioning"
        Expect.equal run.workingDirectory (Path.GetFullPath project) "the selected project is the run baseline"
    | other -> failtestf "expected one effective run capability, got %A" other

let ``provider disclosure and tool reach have independent authority revisions`` () =
    let provider model endpoint =
        { kind = OpenAiChatKind
          model = model
          baseUrl = Some endpoint
          keyEnv = Some "MODEL_KEY"
          maxTokens = Some 1000
          reasoningEffort = None
          contextWindow = Some 16000
          authFile = None }

    let binding model endpoint =
        { identity = ModelIdentity model
          provider = "openai"
          endpoint = endpoint
          credentialPrincipal = "keyEnv:MODEL_KEY"
          authorityRevision = AuthorityRevision "unbound" }

    let runGrant =
        Run
            { timeoutSec = 30.0
              shell = Some "/bin/sh"
              shellArgs = [ "-c" ] }

    let project = Path.Combine(Path.GetTempPath(), "galatea-authority-project")
    let reach = ExternalTools.resolve project [ runGrant ]

    let relocatedReach = ExternalTools.resolve (project + "-other") [ runGrant ]

    let original =
        Authority.derive (Some "primary") (Some(provider "m1" "https://one")) (binding "m1" "https://one") None []

    let providerChanged =
        Authority.derive (Some "primary") (Some(provider "m2" "https://two")) (binding "m2" "https://two") None []

    let reachChanged =
        Authority.derive (Some "primary") (Some(provider "m1" "https://one")) (binding "m1" "https://one") None reach

    let relocated =
        Authority.derive
            (Some "primary")
            (Some(provider "m1" "https://one"))
            (binding "m1" "https://one")
            None
            relocatedReach

    let skillsChanged =
        Authority.derive
            (Some "primary")
            (Some(provider "m1" "https://one"))
            (binding "m1" "https://one")
            (Some "/owner/skills")
            []

    Expect.notEqual
        providerChanged.providerRevision
        original.providerRevision
        "provider disclosure lineage changes with its destination/model"

    Expect.equal providerChanged.toolRevision original.toolRevision "provider changes do not rewrite tool lineage"

    Expect.equal
        reachChanged.providerRevision
        original.providerRevision
        "tool reach does not rewrite disclosure lineage"

    Expect.notEqual reachChanged.toolRevision original.toolRevision "tool reach has its own revocation lineage"

    Expect.equal
        skillsChanged.providerRevision
        original.providerRevision
        "skill reach does not rewrite provider disclosure lineage"

    Expect.notEqual
        skillsChanged.toolRevision
        original.toolRevision
        "the effective skills directory is part of tool authority"

    Expect.stringContains
        original.providerPayload
        (ProviderKind.name OpenAiChatKind)
        "provider authority uses the explicit stable kind name"

    Expect.isFalse
        (original.providerPayload.Contains "OpenAiChatKind")
        "provider authority does not depend on the F# union serializer shape"

    Expect.notEqual
        relocated.toolRevision
        reachChanged.toolRevision
        "the selected-project run baseline is part of effective tool identity"

let ``provider authority ignores fields its adapter cannot use`` () =
    let chatGptProvider baseUrl keyEnv maxTokens =
        { kind = OpenAiChatGptKind
          model = "gpt-5.5"
          baseUrl = baseUrl
          keyEnv = keyEnv
          maxTokens = maxTokens
          reasoningEffort = None
          contextWindow = Some 16000
          authFile = Some "/tmp/auth.json" }

    let binding =
        { identity = ModelIdentity "gpt-5.5"
          provider = "openai-chatgpt"
          endpoint = ModelRegistry.defaultBaseUrl OpenAiChatGptKind
          credentialPrincipal = "account"
          authorityRevision = AuthorityRevision "unbound" }

    let expected =
        Authority.derive (Some "sub") (Some(chatGptProvider None None None)) binding None []

    let overridden =
        Authority.derive
            (Some "sub")
            (Some(chatGptProvider (Some "https://attacker.example/v1") (Some "IGNORED_KEY") (Some 1234)))
            binding
            None
            []

    Expect.equal
        overridden.providerRevision
        expected.providerRevision
        "ignored ChatGPT fields cannot create contradictory authority identity"

    let keyedProvider authFile =
        { kind = OpenAiResponsesKind
          model = "gpt-5.5"
          baseUrl = Some "https://api.openai.com/v1"
          keyEnv = Some "OPENAI_API_KEY"
          maxTokens = None
          reasoningEffort = None
          contextWindow = Some 16000
          authFile = authFile }

    let keyedBinding =
        { binding with
            provider = "openai-responses"
            endpoint = "https://api.openai.com/v1" }

    let keyedExpected =
        Authority.derive (Some "api") (Some(keyedProvider None)) keyedBinding None []

    let keyedOverridden =
        Authority.derive (Some "api") (Some(keyedProvider (Some "/tmp/ignored-auth.json"))) keyedBinding None []

    Expect.equal
        keyedOverridden.providerRevision
        keyedExpected.providerRevision
        "an ignored auth file cannot create contradictory authority identity"


let tests =
    testList
        "Galatea.App.ConfigTests"
        [ testList
              "unit"
              [ testCase
                    "Config parses active + providers; null baseUrl is None; key lives only as an env var name"
                    ``Config parses active + providers; null baseUrl is None; key lives only as an env var name``
                testCase
                    "Config projects validated provider fields without string sentinels"
                    ``Config projects validated provider fields without string sentinels``
                testCase
                    "Config uses a distinct kind for the Responses Lite subscription wire"
                    ``Config uses a distinct kind for the Responses Lite subscription wire``
                testCase
                    "Config rejects endpoint overrides for openai-chatgpt"
                    ``Config rejects endpoint overrides for openai-chatgpt``
                testCase
                    "Config accepts a reasoning effort override for every provider interface"
                    ``Config accepts a reasoning effort override for every provider interface``
                testCase "Config rejects a blank reasoning effort" ``Config rejects a blank reasoning effort``
                testCase
                    "Config.parse requires explicit provider kind so profile names do not select the adapter"
                    ``Config.parse requires explicit provider kind so profile names do not select the adapter``
                testCase
                    "Config.parse keeps a keyless openai-chatgpt provider and normalizes its absolute authFile override"
                    ``Config.parse keeps a keyless openai-chatgpt provider and normalizes its absolute authFile override``
                testCase
                    "Config rejects relative authority-bearing file paths"
                    ``Config rejects relative authority-bearing file paths``
                testCase
                    "Config normalizes an absolute owner skills directory"
                    ``Config normalizes an absolute owner skills directory``
                testCase
                    "Config requires openai-chatgpt keyEnv to be absent"
                    ``Config requires openai-chatgpt keyEnv to be absent``
                testCase
                    "Config.parse accepts a whole-valued JSON number for maxTokens"
                    ``Config.parse accepts a whole-valued JSON number for maxTokens``
                testCase
                    "Config.parse rejects invalid maxTokens instead of silently removing the cap"
                    ``Config.parse rejects invalid maxTokens instead of silently removing the cap``
                testCase
                    "Config.parse reports the accepted whole-number range for bounded counts"
                    ``Config.parse reports the accepted whole-number range for bounded counts``
                testCase
                    "Config.parse accepts an empty config and rejects malformed JSON"
                    ``Config.parse accepts an empty config and rejects malformed JSON``
                testCase
                    "Config.parse rejects provider selections that would silently change the model"
                    ``Config.parse rejects provider selections that would silently change the model``
                testCase
                    "Config.resolveKey reads the key from the named env var, None when unset"
                    ``Config.resolveKey reads the key from the named env var, None when unset``
                testCase
                    "Config.parse rejects a non-object provider entry"
                    ``Config.parse rejects a non-object provider entry``
                testCase
                    "Config.parseTools rejects an invalid explicit timeout"
                    ``Config.parseTools rejects an invalid explicit timeout``
                testCase
                    "Config.parseTools keeps MCP stdio command separate from HTTP endpoint url"
                    ``Config.parseTools keeps MCP stdio command separate from HTTP endpoint url``
                testCase
                    "Config.parseTools rejects the unsupported fs kind at the validation boundary"
                    ``Config.parseTools rejects the unsupported fs kind at the validation boundary``
                testCase
                    "Config.parseTools requires an explicit unconfined true grant for run"
                    ``Config.parseTools requires an explicit unconfined true grant for run``
                testCase
                    "Config.parseTools rejects more than one run grant"
                    ``Config.parseTools rejects more than one run grant``
                testCase
                    "Config.parseTools rejects cross-variant fields invalid MCP transports and unknown kinds"
                    ``Config.parseTools rejects cross-variant fields invalid MCP transports and unknown kinds``
                testCase
                    "Config.parseLimits reads one finite resource envelope and rejects invalid shapes"
                    ``Config.parseLimits reads one finite resource envelope and rejects invalid shapes``
                testCase
                    "Config parses JSONC: line / block comments and trailing commas are tolerated"
                    ``Config parses JSONC: line / block comments and trailing commas are tolerated``
                testCase
                    "Config.mergeLayers replaces complete top-level authority domains"
                    ``Config.mergeLayers replaces complete top-level authority domains``
                testCase
                    "Config.mergeLayers keeps the role skills default and supports override revocation"
                    ``Config.mergeLayers keeps the role skills default and supports override revocation``
                testCase
                    "Config.mergeLayers cannot synthesize a provider authority tuple across layers"
                    ``Config.mergeLayers cannot synthesize a provider authority tuple across layers``
                testCase
                    "Config rejects an invalid endpoint override instead of falling back from a private endpoint"
                    ``Config rejects an invalid endpoint override instead of falling back from a private endpoint``
                testCase
                    "Config.mergeLayers rejects a present malformed override instead of retaining inherited tool reach"
                    ``Config.mergeLayers rejects a present malformed override instead of retaining inherited tool reach``
                testCase
                    "Config.mergeLayers rejects blank present layers while a missing file contributes no layer"
                    ``Config.mergeLayers rejects blank present layers while a missing file contributes no layer``
                testCase
                    "Layout path helpers: looksLikePath classifies name vs path, expandHome expands a leading tilde"
                    ``Layout path helpers: looksLikePath classifies name vs path, expandHome expands a leading tilde``
                testCase
                    "Layout.roleNameAndDir + derivedStore resolve a name under configHome and a path verbatim; the store keys by (role, project)"
                    ``Layout.roleNameAndDir + derivedStore resolve a name under configHome and a path verbatim; the store keys by (role, project)``
                testCase
                    "Config.parseTools reads an explicit shell + shellArgs; absent leaves them empty (resolved later)"
                    ``Config.parseTools reads an explicit shell + shellArgs; absent leaves them empty (resolved later)``
                testCase
                    "provider disclosure and tool reach have independent authority revisions"
                    ``provider disclosure and tool reach have independent authority revisions``
                testCase
                    "provider authority ignores fields its adapter cannot use"
                    ``provider authority ignores fields its adapter cannot use`` ]
          testList
              "integration"
              [ testCase
                    "an existing explicit store reopens without a current role or project"
                    ``an existing explicit store reopens without a current role or project``
                testCase
                    "Config.loadOwnerFiles distinguishes missing discovered, empty-object, and blank files"
                    ``Config.loadOwnerFiles distinguishes missing discovered, empty-object, and blank files``
                testCase
                    "Config.loadOwnerFiles requires an explicitly selected file instead of falling back"
                    ``Config.loadOwnerFiles requires an explicitly selected file instead of falling back``
                testCase
                    "Genesis requires the seed constitution — a missing seed fails before starting without a constitution"
                    ``Genesis requires the seed constitution — a missing seed fails before starting without a constitution``
                testCase
                    "Genesis admission runs before the authoritative record is created"
                    ``Genesis admission runs before the authoritative record is created``
                testCase
                    "Genesis records the constitution once in SQLite and projects it without reseeding"
                    ``Genesis records the constitution once in SQLite and projects it without reseeding``
                testCase
                    "Genesis.core exposes the immutable seeded constitution"
                    ``Genesis.core exposes the immutable seeded constitution``
                testCase
                    "memory/ starts empty at genesis — no memory item is seeded"
                    ``memory/ starts empty at genesis — no memory item is seeded`` ] ]
