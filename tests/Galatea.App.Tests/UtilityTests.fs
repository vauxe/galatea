module Galatea.App.UtilityTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= Format =================

let ``Format.partsText renders text and marks images`` () =
    Expect.equal (Format.partsText [ Text "hello" ]) ("hello") "should be equal"

    Expect.stringContains
        (Format.partsText [ Text "see: "; Image { hash = "h"; mediaType = "image/png" } ])
        ("[image h image/png]")
        "the marker carries the hash so a recalled image remains addressable"

let ``Exec.resolveShell uses a shell override, else a platform default, and is idempotent`` () =
    // an explicit shell + flags win, verbatim
    Expect.equal (Exec.resolveShell "/opt/fish" [ "-c" ]) (("/opt/fish", [ "-c" ])) "should be equal"
    // platform default: some shell + a command flag, and resolving the result again is a no-op (idempotent)
    let prog, argv = Exec.resolveShell "" []
    Expect.isTrue (prog <> "") ("a default shell must be chosen")
    Expect.isNonEmpty (argv) "should be non-empty"
    Expect.equal (Exec.resolveShell prog argv) ((prog, argv)) "should be equal"
    // non-Windows default: a POSIX/bash-style shell invoked with -lc
    if
        not (
            System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform
                System.Runtime.InteropServices.OSPlatform.Windows
        )
    then
        Expect.equal (argv) ([ "-lc" ]) "should be equal"

let ``Program.parseImageCommand splits path and caption, supporting quoted paths with spaces`` () =
    Expect.equal
        (Program.parseImageCommand "@image /tmp/a.png a red bike")
        ("/tmp/a.png", "a red bike")
        "path then caption"

    Expect.equal (Program.parseImageCommand "@image /tmp/a.png") ("/tmp/a.png", "") "no caption → empty"
    Expect.equal (Program.parseImageCommand "@image   /p/q.jpg  hi ") ("/p/q.jpg", "hi") "surrounding space trimmed"

    Expect.equal
        (Program.parseImageCommand "@image \"/tmp/my photo.png\" a red bike")
        ("/tmp/my photo.png", "a red bike")
        "quoted path may contain spaces"

    Expect.equal
        (Program.parseImageCommand "@image \"C:\\Users\\Ada\\My Photos\\a.png\"")
        ("C:\\Users\\Ada\\My Photos\\a.png", "")
        "quoted Windows path may contain spaces"

let ``Program.parseArgs splits --key value flags from unexpected positional args; a valueless trailing flag is ignored``
    ()
    =
    let flags, pos =
        Program.parseArgs
            [| "--role"
               "scholar"
               "/srv/store"
               "--project"
               "/p"
               "--config"
               "/c.json" |]

    Expect.equal (Map.tryFind "role" flags) (Some "scholar") "a --key value pair is read"
    Expect.equal (Map.tryFind "project" flags) (Some "/p") "another pair is read"
    Expect.equal (Map.tryFind "config" flags) (Some "/c.json") "and another"
    Expect.equal pos [ "/srv/store" ] "a bare arg remains an unexpected positional"
    let flags2, pos2 = Program.parseArgs [| "/store"; "--store" |] // trailing valueless flag
    Expect.equal pos2 [ "/store" ] "the positional still parses as unexpected"
    Expect.isFalse (Map.containsKey "store" flags2) "a trailing valueless flag is dropped, not assigned an empty value"
    Expect.equal (Program.parseArgs [||]) (Map.empty, []) "no args → no flags, no positionals"

let ``Program.resolveRole requires an explicit role or configured default and does not auto-pick a lone role`` () =
    let cfgRoot = tmpDir ()
    let prevC = Environment.GetEnvironmentVariable "XDG_CONFIG_HOME"

    try
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", cfgRoot)

        Expect.equal (Program.resolveRole None) None "no explicit role and no default role means no role"

        let scholarRole = Path.Combine(cfgRoot, "galatea", "roles", "scholar")
        Directory.CreateDirectory scholarRole |> ignore
        File.WriteAllText(Path.Combine(scholarRole, "constitution.md"), "I am a configured role.")

        Expect.equal
            (Program.resolveRole None)
            None
            "a lone non-default role is not auto-picked; pass --role scholar explicitly"

        let defaultRole = Path.Combine(cfgRoot, "galatea", "roles", "default")
        Directory.CreateDirectory defaultRole |> ignore
        File.WriteAllText(Path.Combine(defaultRole, "constitution.md"), "I am a configured role.")

        Expect.equal
            (Program.resolveRole None)
            (Some("default", defaultRole))
            "a configured default role is still picked automatically"

        let customRole = Path.Combine(tmpDir (), "custom")
        let expectedName, expectedDir = Layout.roleNameAndDir customRole

        Expect.equal
            (Program.resolveRole (Some customRole))
            (Some(expectedName, expectedDir))
            "an explicit role path remains valid"
    finally
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", prevC)

let ``Program.resolveStore uses only --store or the derived role-project store`` () =
    let project = Path.Combine(tmpDir (), "project")
    let explicitStore = Path.Combine(tmpDir (), "store")

    Expect.equal
        (Program.resolveStore (Some explicitStore) "default" project)
        (Path.GetFullPath explicitStore)
        "--store is the explicit store path"

    Expect.equal
        (Program.resolveStore None "default" project)
        (Layout.derivedStore "default" project)
        "without --store, the store is derived from role and project"

let ``Program.classifyInput routes EOF / blank / image-command / speech`` () =
    Expect.equal (Program.classifyInput null) (Program.Eof) "null is EOF"
    Expect.equal (Program.classifyInput "   ") (Program.Blank) "whitespace-only is blank"
    Expect.equal (Program.classifyInput "@image /a.png hi") (Program.ImageCmd("/a.png", "hi")) "an @image line"
    Expect.equal (Program.classifyInput "hello there") (Program.Say "hello there") "a plain spoken line"

let ``Format.imageMediaTypeOf maps known extensions case-insensitively, None otherwise`` () =
    Expect.equal (Format.imageMediaTypeOf "a.png") (Some "image/png") "png"
    Expect.equal (Format.imageMediaTypeOf "a.jpg") (Some "image/jpeg") "jpg"
    Expect.equal (Format.imageMediaTypeOf "a.jpeg") (Some "image/jpeg") "jpeg"
    Expect.equal (Format.imageMediaTypeOf "a.gif") (Some "image/gif") "gif"
    Expect.equal (Format.imageMediaTypeOf "a.webp") (Some "image/webp") "webp"
    Expect.equal (Format.imageMediaTypeOf "/x/Y.PNG") (Some "image/png") "uppercase extension recognized"
    Expect.equal (Format.imageMediaTypeOf "notes.txt") (None) "non-image extension → None"
    Expect.equal (Format.imageMediaTypeOf "noext") (None) "no extension → None"

let ``Format.jsonFieldOrBare reads a bare keyword or a named string field, honest-empty otherwise`` () =
    Expect.equal (Format.jsonFieldOrBare "query" "weather") ("weather") "bare keyword passes through"
    Expect.equal (Format.jsonFieldOrBare "query" "{\"query\":\"cats\"}") ("cats") "named field read"
    Expect.equal (Format.jsonFieldOrBare "query" "{\"other\":\"x\"}") ("") "missing field → empty"
    Expect.equal (Format.jsonFieldOrBare "query" "{\"query\":5}") ("") "non-string field → empty"
    Expect.equal (Format.jsonFieldOrBare "query" "{bad json") ("") "malformed JSON → empty, never a throw"
    Expect.equal (Format.jsonFieldOrBare "query" null) ("") "null → empty"

let ``Pace.minInterval throttles only with ms>0 within the interval; off and elapsed are no-ops`` () =
    // ms <= 0 → off: the pacer never suspends (an already-completed task). Asserting on synchronous completion rather
    // than wall-clock keeps the test deterministic (no timing flake).
    let off = Pace.minInterval { now = fun () -> Instant 0L } 0L
    Expect.isTrue ((off ()).IsCompletedSuccessfully) "ms<=0 must not throttle"
    // ms > 0 but the clock has already advanced past the interval → no wait
    let clk = ref 0L
    let pacer = Pace.minInterval { now = fun () -> Instant clk.Value } 50L
    clk.Value <- 1000L
    (pacer ()).Wait() // arms last = 1000
    clk.Value <- 5000L // 4000ms elapsed >> the 50ms interval
    Expect.isTrue ((pacer ()).IsCompletedSuccessfully) "no throttle once the interval has elapsed"
    // ms > 0 and called within the interval (clock not advanced) → it suspends to wait
    let within = (Pace.minInterval { now = fun () -> Instant 0L } 120L) ()
    Expect.isFalse (within.IsCompletedSuccessfully) "must throttle when called within the interval"
    within.Wait()


let tests =
    testList
        "Galatea.App.UtilityTests"
        [ testList
              "unit"
              [ testCase
                    "Format.partsText renders text and marks images"
                    ``Format.partsText renders text and marks images``
                testCase
                    "Exec.resolveShell uses a shell override, else a platform default, and is idempotent"
                    ``Exec.resolveShell uses a shell override, else a platform default, and is idempotent``
                testCase
                    "Program.parseImageCommand splits path and caption, supporting quoted paths with spaces"
                    ``Program.parseImageCommand splits path and caption, supporting quoted paths with spaces``
                testCase
                    "Program.parseArgs splits --key value flags from unexpected positional args; a valueless trailing flag is ignored"
                    ``Program.parseArgs splits --key value flags from unexpected positional args; a valueless trailing flag is ignored``
                testCase
                    "Program.resolveRole requires an explicit role or configured default and does not auto-pick a lone role"
                    ``Program.resolveRole requires an explicit role or configured default and does not auto-pick a lone role``
                testCase
                    "Program.resolveStore uses only --store or the derived role-project store"
                    ``Program.resolveStore uses only --store or the derived role-project store``
                testCase
                    "Program.classifyInput routes EOF / blank / image-command / speech"
                    ``Program.classifyInput routes EOF / blank / image-command / speech``
                testCase
                    "Format.imageMediaTypeOf maps known extensions case-insensitively, None otherwise"
                    ``Format.imageMediaTypeOf maps known extensions case-insensitively, None otherwise``
                testCase
                    "Format.jsonFieldOrBare reads a bare keyword or a named string field, honest-empty otherwise"
                    ``Format.jsonFieldOrBare reads a bare keyword or a named string field, honest-empty otherwise``
                testCase
                    "Pace.minInterval throttles only with ms>0 within the interval; off and elapsed are no-ops"
                    ``Pace.minInterval throttles only with ms>0 within the interval; off and elapsed are no-ops`` ] ]
