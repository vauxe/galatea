module Galatea.App.ConfigTests

open Expecto

open System
open System.IO
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= Config (key only ever from an env var) =================

let ``Config parses active + providers; null baseUrl is None; key lives only as an env var name`` () =
    let cfg =
        Config.parse
            """{"model":{"active":"openai","providers":{
                 "openai":{"kind":"openai","model":"m","baseUrl":"http://x/v3","keyEnv":"FOO","maxTokens":8000},
                 "anthropic":{"kind":"anthropic","model":"a","baseUrl":null,"keyEnv":"BAR"}}}}"""

    Expect.equal cfg.active "openai" "should be equal"
    Expect.equal cfg.providers.["openai"].model "m" "should be equal"
    Expect.equal cfg.providers.["openai"].baseUrl (Some "http://x/v3") "should be equal"
    Expect.equal cfg.providers.["openai"].keyEnv "FOO" "should be equal"
    Expect.equal cfg.providers.["openai"].maxTokens (Some 8000) "should be equal" // owner-provisioned cap parsed
    Expect.equal cfg.providers.["openai"].kind "openai" "provider kind is explicit"
    Expect.equal cfg.providers.["anthropic"].baseUrl None "should be equal"
    Expect.equal cfg.providers.["anthropic"].maxTokens None "should be equal" // absent → None (the runtime imposes none)

let ``Config.parse requires explicit provider kind so profile names do not select the wire dialect`` () =
    let cfg =
        Config.parse
            """{"model":{"active":"claude-work","providers":{
                 "claude-work":{"kind":"anthropic","model":"m","keyEnv":"K","maxTokens":8000},
                 "fast-oai":{"kind":"openai-responses","model":"r","keyEnv":"R"}}}}"""

    Expect.equal cfg.active "claude-work" "the active value remains a profile name"
    Expect.equal cfg.providers.["claude-work"].kind "anthropic" "kind selects the provider dialect"
    Expect.equal cfg.providers.["fast-oai"].kind "openai-responses" "kind is parsed per profile"

    let missingKind =
        Config.parse """{"model":{"active":"openai","providers":{"openai":{"model":"m","keyEnv":"K"}}}}"""

    Expect.isFalse (missingKind.providers.ContainsKey "openai") "a provider without kind is skipped"

let ``Config.parse reads a float-written maxTokens as an int (a config typo is not silently dropped to stub)`` () =
    let cfg =
        Config.parse
            """{"model":{"active":"anthropic","providers":{"anthropic":{"kind":"anthropic","model":"m","keyEnv":"K","maxTokens":8000.0}}}}"""

    Expect.equal
        cfg.providers.["anthropic"].maxTokens
        (Some 8000)
        "a float maxTokens (8000.0) truncates to Some 8000, not None (which would demote Anthropic to the stub)"

let ``Config.parse ignores non-positive maxTokens`` () =
    let cfg =
        Config.parse
            """{"model":{"active":"zero","providers":{
                 "zero":{"kind":"anthropic","model":"m","keyEnv":"K","maxTokens":0},
                 "negative":{"kind":"openai","model":"m","keyEnv":"K","maxTokens":-1}
               }}}"""

    Expect.equal cfg.providers.["zero"].maxTokens None "zero is not a usable output cap"
    Expect.equal cfg.providers.["negative"].maxTokens None "negative output caps are ignored"

let ``Config.parse keeps a keyless openai-chatgpt provider (subscription auth) and reads its authFile override`` () =
    // the subscription kind carries no keyEnv (it authenticates from ~/.codex/auth.json); kind+model are still required
    let cfg =
        Config.parse
            """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","contextWindow":256000,"authFile":"/tmp/a.json"}}}}"""

    Expect.isTrue (cfg.providers.ContainsKey "sub") "a kind+model provider is kept even without keyEnv"
    Expect.equal cfg.providers.["sub"].kind "openai-chatgpt" "the subscription kind is parsed"
    Expect.equal cfg.providers.["sub"].keyEnv "" "no keyEnv is fine for the subscription kind (defaults to empty)"
    Expect.equal cfg.providers.["sub"].authFile (Some "/tmp/a.json") "the authFile override is parsed"
    Expect.equal cfg.providers.["sub"].contextWindow (Some 256000) "contextWindow is parsed (required for this kind)"
    // authFile is optional — absent → None
    let cfg2 =
        Config.parse
            """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","contextWindow":256000}}}}"""

    Expect.equal cfg2.providers.["sub"].authFile None "authFile absent → None (defaults to ~/.codex/auth.json)"

let ``Config.parse is tolerant: malformed / incomplete JSON degrades to a stub config, never throws (never crashes startup)``
    ()
    =
    // each of these would have crashed the unguarded parser; now they degrade to { active=""; providers=empty } → stub
    for bad in
        [ "{ not json"
          "{}"
          """{"model":{}}"""
          """{"model":{"active":"x"}}"""
          """{"model":{"active":"x","providers":{"p":{"model":"m"}}}}""" ] do
        let cfg = Config.parse bad
        Expect.equal (Config.activeProvider cfg) None "should be equal" // no resolvable provider → the stub model runs, the loop still starts
    // a well-formed provider still parses; a sibling missing model/keyEnv is skipped, not fatal
    let cfg =
        Config.parse
            """{"model":{"active":"openai","providers":{"openai":{"kind":"openai","model":"m","keyEnv":"K"},"broken":{"model":"m"}}}}"""

    Expect.equal cfg.active "openai" "should be equal"
    Expect.isTrue (cfg.providers.ContainsKey "openai") "should hold"
    Expect.isFalse (cfg.providers.ContainsKey "broken") "should not hold"

let ``Config.resolveKey reads the key from the named env var, None when unset`` () =
    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", "sk-test")

    Expect.equal
        (Config.resolveKey
            { kind = "openai"
              model = "m"
              baseUrl = None
              keyEnv = "GALATEA_TEST_KEY_1"
              maxTokens = None
              reasoningEffort = None
              contextWindow = None
              authFile = None })
        (Some "sk-test")
        "should be equal"

    Expect.equal
        (Config.resolveKey
            { kind = "openai"
              model = "m"
              baseUrl = None
              keyEnv = "GALATEA_DEFINITELY_UNSET_9z"
              maxTokens = None
              reasoningEffort = None
              contextWindow = None
              authFile = None })
        None
        "should be equal"

    Environment.SetEnvironmentVariable("GALATEA_TEST_KEY_1", null)

let ``Config.parse skips a non-object provider entry without losing the whole config`` () =
    let cfg =
        Config.parse
            """{"model":{"active":"openai","providers":{"openai":{"kind":"openai","model":"m","keyEnv":"K"},"junk":"not-an-object"}}}"""

    Expect.equal cfg.active "openai" "should be equal" // the config survives — not dropped to the stub
    Expect.isTrue (cfg.providers.ContainsKey "openai") "should hold" // the valid provider is kept
    Expect.isFalse (cfg.providers.ContainsKey "junk") "should not hold" // the non-object entry is skipped, never fatal

let ``Config.load tolerates an unreadable path — degrades to the stub config, never throws (never crashes startup)``
    ()
    =
    // the read itself (not just the parse) must be tolerant: an unreadable / vanished / locked file → "" → empty config
    let cfg = Config.load "/no/such/dir/definitely-absent-galatea-config.json"
    Expect.equal (Config.activeProvider cfg) None "should be equal"

let ``Config.parseTools rejects a non-positive timeout (falls back to the default, never a 0/negative TimeSpan)`` () =
    let toolWith t =
        Config.parseTools (sprintf """{"tools":[{"kind":"run","timeout":%s}]}""" t)
        |> List.head

    Expect.equal (toolWith "-1").timeoutSec 30.0 "should be equal" // negative → default (a negative TimeSpan throws in CancellationTokenSource)
    Expect.equal (toolWith "0").timeoutSec 30.0 "should be equal" // zero → default (a zero TimeSpan cancels instantly, failing every run)
    Expect.equal (toolWith "12").timeoutSec 12.0 "should be equal" // a valid positive timeout is used

let ``Config.parseTools keeps MCP stdio command separate from HTTP endpoint url`` () =
    let tools =
        Config.parseTools
            """{"tools":[
                 {"kind":"mcp","command":"dotnet","args":["run"],"prefix":"cc"},
                 {"kind":"mcp","url":"http://127.0.0.1:8765/mcp","prefix":"remote"}
               ]}"""

    Expect.equal (List.length tools) 2 "both MCP tool access entries parse"
    let stdio = tools.[0]
    Expect.equal stdio.command "dotnet" "stdio MCP uses command"
    Expect.equal stdio.commandArgs [ "run" ] "stdio MCP uses args"
    Expect.equal stdio.url "" "stdio MCP leaves url empty"
    let http = tools.[1]
    Expect.equal http.command "" "HTTP MCP leaves command empty"
    Expect.isEmpty http.commandArgs "HTTP MCP has no stdio args"
    Expect.equal http.url "http://127.0.0.1:8765/mcp" "HTTP MCP uses url"

let ``Config.parseMcpTimeoutSec reads the optional MCP timeout; 600 default when absent / malformed / non-positive``
    ()
    =
    Expect.equal (Config.parseMcpTimeoutSec """{"mcpTimeoutSec":300}""") 300.0 "explicit value is read"
    Expect.equal (Config.parseMcpTimeoutSec """{"model":{"active":"x","providers":{}}}""") 600.0 "absent -> default 600"

    Expect.equal
        (Config.parseMcpTimeoutSec """{"mcpTimeoutSec":0}""")
        600.0
        "non-positive -> default (a 0s deadline would cancel instantly)"

    Expect.equal
        (Config.parseMcpTimeoutSec """{"mcpTimeoutSec":1e400}""")
        600.0
        "non-finite (Infinity) -> default, never a FromSeconds overflow crash"

    Expect.equal
        (Config.parseMcpTimeoutSec """{"mcpTimeoutSec":1e308}""")
        86400.0
        "huge finite -> clamped to 24h (under the FromSeconds / CancelAfter limits)"

    Expect.equal (Config.parseMcpTimeoutSec "not json") 600.0 "malformed -> default"

let ``Config parses JSONC: line / block comments and trailing commas are tolerated`` () =
    let jsonc =
        "{\n"
        + "  // a line comment\n"
        + "  \"model\": { \"active\": \"anthropic\", \"providers\": {\n"
        + "    \"anthropic\": { \"kind\": \"anthropic\", \"model\": \"m\", \"keyEnv\": \"K\", \"maxTokens\": 100, } /* block */\n"
        + "  }},\n"
        + "  \"mcpTimeoutSec\": 300, // trailing commas below\n"
        + "  \"tools\": [ { \"kind\": \"run\", \"unconfined\": true, }, ],\n"
        + "}\n"

    let cfg = Config.parse jsonc
    Expect.equal cfg.active "anthropic" "the model parse tolerates comments + trailing commas"
    Expect.isTrue (cfg.providers.ContainsKey "anthropic") "the provider is parsed through JSONC"
    Expect.equal (Config.parseMcpTimeoutSec jsonc) 300.0 "mcpTimeoutSec is parsed through JSONC"
    Expect.equal (List.length (Config.parseTools jsonc)) 1 "tools are parsed through JSONC"

// ================= Config.mergeLayers (the fixed config stack) =================

let ``Config.mergeLayers deep-merges objects while later scalars and arrays replace earlier values`` () =
    let merged =
        Config.mergeLayers
            [ """{"model":{"active":"openai","providers":{"openai":{"kind":"openai","model":"a","keyEnv":"K"}}},"tools":[{"kind":"mcp","command":"first"}]}"""
              """{"model":{"active":"anthropic","providers":{"anthropic":{"kind":"anthropic","model":"b","keyEnv":"K2"}}},"tools":[{"kind":"mcp","command":"second"},{"kind":"run","unconfined":true}]}""" ]

    let cfg = Config.parse merged
    Expect.equal cfg.active "anthropic" "a scalar (model.active) takes the later layer"

    Expect.isTrue
        (cfg.providers.ContainsKey "openai" && cfg.providers.ContainsKey "anthropic")
        "objects deep-merge: providers from both layers survive"

    let tools = Config.parseTools merged

    Expect.equal (List.length tools) 2 "the later two-element array replaces the inherited array"

    Expect.isTrue
        (tools |> List.exists (fun t -> t.kind = "run"))
        "the run entry contributed only by the later layer is present"

let ``Config.mergeLayers skips a blank / unparseable / non-object layer; the empty stack is an empty object`` () =
    Expect.equal (Config.mergeLayers []) "{}" "an empty stack merges to the empty object (-> the parsers' defaults)"

    let merged =
        Config.mergeLayers [ ""; "   "; "not json {"; """{"mcpTimeoutSec":7}""" ]

    Expect.equal (Config.parseMcpTimeoutSec merged) 7.0 "the one valid layer survives"

    Expect.equal
        (Config.mergeLayers [ "[1,2,3]"; """{"mcpTimeoutSec":9}""" ]
         |> Config.parseMcpTimeoutSec)
        9.0
        "a non-object root contributes no keys"

let ``Config.mergeLayers drops a duplicate-key layer ATOMICALLY — no half-applied key leaks into the merge`` () =
    // System.Text.Json parses lazily, so a duplicate key errors only when its object materializes. The merge must
    // surface that BEFORE touching the accumulator, so a malformed layer is skipped WHOLE (never partially applied).
    let merged =
        Config.mergeLayers
            [ """{"mcpTimeoutSec":5,"model":{"active":"openai","providers":{}}}"""
              """{"mcpTimeoutSec":99,"model":{"active":"a","active":"b"}}""" ]

    Expect.equal
        (Config.parseMcpTimeoutSec merged)
        5.0
        "the duplicate-key layer is dropped whole — its timeout never half-applies"

    Expect.equal (Config.parse merged).active "openai" "the earlier valid layer is left intact by the dropped layer"

// ================= Layout (the on-disk role / store derivation) =================

let ``Layout path helpers: sanitizeProject drops separators, looksLikePath classifies name vs path, expandHome expands a leading tilde``
    ()
    =
    let proj = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "galatea-proj-x"))
    let tok = Layout.sanitizeProject proj

    Expect.isFalse
        (tok.Contains "/" || tok.Contains "\\" || tok.Contains ":")
        "no separator / drive colon survives in the store token"

    Expect.stringContains
        tok
        "galatea-proj-x"
        "the project's own name is preserved in the token (distinct projects stay distinct)"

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

let ``Genesis requires the seed constitution — a missing seed fails before starting without a constitution`` () =
    let roleDir = tmpDir () // empty: no constitution.md
    let store = tmpDir ()
    Store.init store

    Expect.throws
        (fun () -> Genesis.openOrCreate false "role" "project" roleDir store now0 ignore |> ignore)
        "creating genesis without a constitution must fail loudly"

let ``Genesis admission runs before the authoritative record is created`` () =
    let roleDir = tmpDir ()
    let store = tmpDir ()
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "too large")
    Store.init store

    Expect.throws
        (fun () ->
            Genesis.openOrCreate false "role" "project" roleDir store now0 (fun _ ->
                invalidOp "FrameFit refused genesis")
            |> ignore)
        "admission refusal aborts genesis"

    Expect.equal (Store.readGenesis store) None "an inadmissible seed never becomes authoritative"

let ``Genesis records the constitution once in SQLite and projects it without reseeding`` () =
    let roleDir = tmpDir ()
    let store = tmpDir ()
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "I tell the truth.")
    Store.init store
    let first = Genesis.openOrCreate false "role" "project" roleDir store now0 ignore
    Genesis.project store first
    let dest = Path.Combine(store, "constitution.md")
    Expect.isTrue (File.Exists dest) "should hold"
    Expect.equal (File.ReadAllText dest) "I tell the truth." "should be equal"
    Expect.isEmpty (Directory.GetFiles(store, ".constitution.*.tmp")) "successful genesis copy leaves no temp file"
    // editing the seed between runs must NOT rewrite an existing instance: the store copy is fixed at genesis, never rewritten.
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "a different constitution")

    let reopened =
        Genesis.openOrCreate false "other-role" "other-project" roleDir store (Instant 2000L) ignore

    Genesis.project store reopened
    Expect.equal (File.ReadAllText dest) "I tell the truth." "should be equal"
    Expect.equal reopened first "the SQLite genesis remains authoritative"

let ``Genesis.frame combines authoritative constitution with current pinned projection`` () =
    let roleDir = tmpDir ()
    let store = tmpDir ()
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "---\nI am free.\n---")
    Store.init store
    let authority = Genesis.openOrCreate true "role" "project" roleDir store now0 ignore

    Expect.equal
        (Genesis.frame authority [ Text "profile" ])
        { constitution = [ Text "---\nI am free.\n---" ]
          pinned = [ Text "profile" ] }
        "the frame is derived from authoritative genesis and current pinned state"

let ``memory/ starts empty at genesis — no memory item is seeded`` () =
    let roleDir = tmpDir ()
    let store = tmpDir ()
    File.WriteAllText(Path.Combine(roleDir, "constitution.md"), "I belong to no one.")
    Store.init store
    Genesis.openOrCreate false "role" "project" roleDir store now0 ignore |> ignore
    let mem = FileMemory.create store clock
    Expect.isEmpty (mem.readAll ()).Result "should be empty" // no memory is seeded at genesis; the constitution is not a memory item

let ``Config.parseTools reads an explicit shell + shellArgs; absent leaves them empty (resolved later)`` () =
    let withShell =
        Config.parseTools """{"tools":[{"kind":"run","unconfined":true,"shell":"/opt/fish","shellArgs":["-c"]}]}"""
        |> List.head

    Expect.equal withShell.shell "/opt/fish" "should be equal"
    Expect.equal withShell.shellArgs [ "-c" ] "should be equal"

    let bare =
        Config.parseTools """{"tools":[{"kind":"run","unconfined":true}]}"""
        |> List.head

    Expect.equal bare.shell "" "should be equal" // "" → Exec.resolveShell picks the platform default at run time
    Expect.isEmpty bare.shellArgs "should be empty"


let tests =
    testList
        "Galatea.App.ConfigTests"
        [ testList
              "unit"
              [ testCase
                    "Config parses active + providers; null baseUrl is None; key lives only as an env var name"
                    ``Config parses active + providers; null baseUrl is None; key lives only as an env var name``
                testCase
                    "Config.parse requires explicit provider kind so profile names do not select the wire dialect"
                    ``Config.parse requires explicit provider kind so profile names do not select the wire dialect``
                testCase
                    "Config.parse keeps a keyless openai-chatgpt provider (subscription auth) and reads its authFile override"
                    ``Config.parse keeps a keyless openai-chatgpt provider (subscription auth) and reads its authFile override``
                testCase
                    "Config.parse reads a float-written maxTokens as an int (a config typo is not silently dropped to stub)"
                    ``Config.parse reads a float-written maxTokens as an int (a config typo is not silently dropped to stub)``
                testCase "Config.parse ignores non-positive maxTokens" ``Config.parse ignores non-positive maxTokens``
                testCase
                    "Config.parse is tolerant: malformed / incomplete JSON degrades to a stub config, never throws (never crashes startup)"
                    ``Config.parse is tolerant: malformed / incomplete JSON degrades to a stub config, never throws (never crashes startup)``
                testCase
                    "Config.resolveKey reads the key from the named env var, None when unset"
                    ``Config.resolveKey reads the key from the named env var, None when unset``
                testCase
                    "Config.parse skips a non-object provider entry without losing the whole config"
                    ``Config.parse skips a non-object provider entry without losing the whole config``
                testCase
                    "Config.parseTools rejects a non-positive timeout (falls back to the default, never a 0/negative TimeSpan)"
                    ``Config.parseTools rejects a non-positive timeout (falls back to the default, never a 0/negative TimeSpan)``
                testCase
                    "Config.parseTools keeps MCP stdio command separate from HTTP endpoint url"
                    ``Config.parseTools keeps MCP stdio command separate from HTTP endpoint url``
                testCase
                    "Config.parseMcpTimeoutSec reads the optional MCP timeout; 600 default when absent / malformed / non-positive"
                    ``Config.parseMcpTimeoutSec reads the optional MCP timeout; 600 default when absent / malformed / non-positive``
                testCase
                    "Config parses JSONC: line / block comments and trailing commas are tolerated"
                    ``Config parses JSONC: line / block comments and trailing commas are tolerated``
                testCase
                    "Config.mergeLayers deep-merges objects while later scalars and arrays replace earlier values"
                    ``Config.mergeLayers deep-merges objects while later scalars and arrays replace earlier values``
                testCase
                    "Config.mergeLayers skips a blank / unparseable / non-object layer; the empty stack is an empty object"
                    ``Config.mergeLayers skips a blank / unparseable / non-object layer; the empty stack is an empty object``
                testCase
                    "Config.mergeLayers drops a duplicate-key layer ATOMICALLY — no half-applied key leaks into the merge"
                    ``Config.mergeLayers drops a duplicate-key layer ATOMICALLY — no half-applied key leaks into the merge``
                testCase
                    "Layout path helpers: sanitizeProject drops separators, looksLikePath classifies name vs path, expandHome expands a leading tilde"
                    ``Layout path helpers: sanitizeProject drops separators, looksLikePath classifies name vs path, expandHome expands a leading tilde``
                testCase
                    "Config.parseTools reads an explicit shell + shellArgs; absent leaves them empty (resolved later)"
                    ``Config.parseTools reads an explicit shell + shellArgs; absent leaves them empty (resolved later)`` ]
          testList
              "integration"
              [ testCase
                    "Config.load tolerates an unreadable path — degrades to the stub config, never throws (never crashes startup)"
                    ``Config.load tolerates an unreadable path — degrades to the stub config, never throws (never crashes startup)``
                testCase
                    "Layout.roleNameAndDir + derivedStore resolve a name under configHome and a path verbatim; the store keys by (role, project)"
                    ``Layout.roleNameAndDir + derivedStore resolve a name under configHome and a path verbatim; the store keys by (role, project)``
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
                    "Genesis.frame combines authoritative constitution with current pinned projection"
                    ``Genesis.frame combines authoritative constitution with current pinned projection``
                testCase
                    "memory/ starts empty at genesis — no memory item is seeded"
                    ``memory/ starts empty at genesis — no memory item is seeded`` ] ]
