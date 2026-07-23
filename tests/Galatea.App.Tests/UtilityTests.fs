module Galatea.App.UtilityTests

open Expecto

open System
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= Format =================

let ``Format.partsText renders text and marks images`` () =
    Expect.equal (Format.partsText [ Text "hello" ]) "hello" "should be equal"

    Expect.stringContains
        (Format.partsText
            [ Text "see: "
              Image
                  { hash = "h"
                    mediaType = "image/png"
                    byteLength = 42L } ])
        "[image h image/png 42]"
        "the marker carries the hash so a recalled image remains addressable"

let ``Exec.resolveShell uses a shell override, else a platform default, and is idempotent`` () =
    // an explicit shell + flags win, verbatim
    Expect.equal (Exec.resolveShell "/opt/fish" [ "-c" ]) ("/opt/fish", [ "-c" ]) "should be equal"
    // platform default: some shell + a command flag, and resolving the result again is a no-op (idempotent)
    let prog, argv = Exec.resolveShell "" []
    Expect.isTrue (prog <> "") "a default shell must be chosen"
    Expect.isNonEmpty argv "should be non-empty"
    Expect.equal (Exec.resolveShell prog argv) (prog, argv) "should be equal"
    // non-Windows default: a POSIX/bash-style shell invoked with -lc
    if not (Runtime.InteropServices.RuntimeInformation.IsOSPlatform Runtime.InteropServices.OSPlatform.Windows) then
        Expect.equal argv [ "-lc" ] "should be equal"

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

let ``Program.parseArgs returns one typed interpretation of a valid command line`` () =
    Expect.equal
        (Program.parseArgs
            [| "--role"
               "scholar"
               "--project"
               "/p"
               "--store"
               "/s"
               "--config"
               "/c.json" |])
        { role = Some "scholar"
          project = Some "/p"
          store = Some "/s"
          config = Some "/c.json" }
        "every supported option has exactly one typed destination"

    Expect.equal
        (Program.parseArgs [||])
        { role = None
          project = None
          store = None
          config = None }
        "an empty command line has no explicit selections"

let ``Program.parseArgs rejects ambiguous command lines instead of continuing`` () =
    [ [| "--confg"; "revoke.json" |], "an unknown option"
      [| "--config=revoke.json" |], "an unsupported equals form"
      [| "--config" |], "a missing value"
      [| "--role"; "one"; "--role"; "two" |], "a duplicate option"
      [| "unexpected" |], "a positional argument" ]
    |> List.iter (fun (argv, reason) ->
        Expect.throws (fun () -> Program.parseArgs argv |> ignore) (reason + " must reject the complete invocation"))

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

let ``Program resolves an existing explicit store only from its recorded genesis`` () =
    let roleDir = Path.Combine(tmpDir (), "recorded-role")
    let project = Path.Combine(tmpDir (), "recorded-project") |> Path.GetFullPath

    let genesis: GenesisRecord =
        { roleIdentity = "scholar"
          projectIdentity = project
          constitutionSource = Path.Combine(roleDir, "constitution.md") |> Path.GetFullPath
          constitution = "recorded constitution"
          profileSource = None
          profile = None
          createdAt = Instant 1L }

    let resolved = Program.resolveExistingExplicitInstance None None genesis

    Expect.equal resolved.roleIdentity "scholar" "the recorded role identity is authoritative"
    Expect.equal resolved.roleDir (Path.GetFullPath roleDir) "the recorded constitution source owns role-local inputs"
    Expect.equal resolved.project project "the recorded project is the run baseline"

    Expect.equal
        (Program.resolveExistingExplicitInstance (Some "scholar") (Some project) genesis)
        resolved
        "matching CLI selectors are optional assertions, not new identity sources"

let ``Program rejects selectors or recorded paths that conflict with an existing explicit store`` () =
    let roleDir = Path.Combine(tmpDir (), "recorded-role")
    let project = Path.Combine(tmpDir (), "recorded-project") |> Path.GetFullPath

    let genesis: GenesisRecord =
        { roleIdentity = "scholar"
          projectIdentity = project
          constitutionSource = Path.Combine(roleDir, "constitution.md") |> Path.GetFullPath
          constitution = "recorded constitution"
          profileSource = None
          profile = None
          createdAt = Instant 1L }

    Expect.throws
        (fun () -> Program.resolveExistingExplicitInstance (Some "other") None genesis |> ignore)
        "a different --role must not retarget an existing store"

    Expect.throws
        (fun () ->
            Program.resolveExistingExplicitInstance None (Some(Path.Combine(tmpDir (), "other-project"))) genesis
            |> ignore)
        "a different --project must not retarget an existing store"

    let malformed =
        { genesis with
            constitutionSource = "constitution.md" }

    Expect.throws
        (fun () -> Program.resolveExistingExplicitInstance None None malformed |> ignore)
        "a relative recorded source must fail closed instead of falling back to the current role"

let ``Program.resolveSkillsDirectory uses the role convention with explicit disable and override`` () =
    let roleDir = tmpDir ()
    let roleSkills = Path.Combine(roleDir, "skills")
    let ownerSkills = Path.Combine(tmpDir (), "shared-skills")

    Expect.equal
        (Program.resolveSkillsDirectory roleDir SkillConfig.RoleDirectory)
        None
        "an absent optional role skills directory is an empty source"

    Directory.CreateDirectory roleSkills |> ignore

    Expect.equal
        (Program.resolveSkillsDirectory roleDir SkillConfig.RoleDirectory)
        (Some roleSkills)
        "the conventional role skills directory works without owner config"

    Expect.equal
        (Program.resolveSkillsDirectory roleDir SkillConfig.Disabled)
        None
        "an explicit null disables role-local skills"

    Expect.equal
        (Program.resolveSkillsDirectory roleDir (SkillConfig.OwnerDirectory ownerSkills))
        (Some ownerSkills)
        "an explicit owner directory overrides the role convention"

let ``Program.ownerConfigFiles never grants authority from an implicitly selected project`` () =
    let project = Path.Combine(tmpDir (), "untrusted-project")
    let explicit = Path.Combine(project, "owner-selected.json")
    let implicitFiles, implicitRequired = Program.ownerConfigFiles None
    let explicitFiles, explicitRequired = Program.ownerConfigFiles (Some explicit)

    Expect.isFalse
        (implicitFiles
         |> List.exists (fun path -> path.StartsWith(project, StringComparison.Ordinal)))
        "selecting a project does not add project-local authority files"

    Expect.equal implicitRequired None "without --config only optional user-root files are considered"

    Expect.equal
        explicitRequired
        (Some(Path.GetFullPath explicit))
        "an owner may still select any config file explicitly"

    Expect.throws
        (fun () -> Program.ownerConfigFiles (Some "") |> ignore)
        "an explicit but empty --config value is rejected"

let ``Layout rejects relative XDG roots instead of resolving them through the current directory`` () =
    let previousConfig = Environment.GetEnvironmentVariable "XDG_CONFIG_HOME"
    let previousState = Environment.GetEnvironmentVariable "XDG_STATE_HOME"

    try
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", ".project-config")
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", ".project-state")

        Expect.throws
            (fun () -> Layout.configHome () |> ignore)
            "a relative config root must never discover authority under the current project"

        Expect.throws
            (fun () -> Layout.stateHome () |> ignore)
            "a relative state root must never place an instance under the current project"
    finally
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previousConfig)
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", previousState)

let ``Program.classifyInput routes EOF / blank / image-command / speech`` () =
    Expect.equal (Program.classifyInput null) Program.Eof "null is EOF"
    Expect.equal (Program.classifyInput "   ") Program.Blank "whitespace-only is blank"
    Expect.equal (Program.classifyInput "@image /a.png hi") (Program.ImageCmd("/a.png", "hi")) "an @image line"
    Expect.equal (Program.classifyInput "hello there") (Program.Say "hello there") "a plain spoken line"

let ``Format.imageMediaTypeOf maps known extensions case-insensitively, None otherwise`` () =
    Expect.equal (Format.imageMediaTypeOf "a.png") (Some "image/png") "png"
    Expect.equal (Format.imageMediaTypeOf "a.jpg") (Some "image/jpeg") "jpg"
    Expect.equal (Format.imageMediaTypeOf "a.jpeg") (Some "image/jpeg") "jpeg"
    Expect.equal (Format.imageMediaTypeOf "a.gif") (Some "image/gif") "gif"
    Expect.equal (Format.imageMediaTypeOf "a.webp") (Some "image/webp") "webp"
    Expect.equal (Format.imageMediaTypeOf "/x/Y.PNG") (Some "image/png") "uppercase extension recognized"
    Expect.equal (Format.imageMediaTypeOf "notes.txt") None "non-image extension → None"
    Expect.equal (Format.imageMediaTypeOf "noext") None "no extension → None"

let ``HttpBody.readUtf8 enforces the byte limit without truncating`` () =
    use stream = new MemoryStream(Text.Encoding.UTF8.GetBytes "12345")
    use content = new StreamContent(stream)

    let error =
        try
            HttpBody.readUtf8 4 content CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> ignore

            failtest "a response larger than the configured byte limit must fail"
        with :? InvalidDataException as error ->
            error

    Expect.stringContains error.Message "4 bytes" "the failure reports the actual boundary"

let ``HttpBody.readUtf8 rejects malformed UTF-8`` () =
    use stream = new MemoryStream([| 0xC3uy; 0x28uy |])
    use content = new StreamContent(stream)

    Expect.throws
        (fun () ->
            HttpBody.readUtf8 8 content CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> ignore)
        "external HTTP bytes must decode as strict UTF-8"

let ``provider token metadata is optional and never invalidates a response`` () =
    use valid = JsonDocument.Parse """{"input_tokens":11,"missing":null}"""

    use malformed =
        JsonDocument.Parse """{"negative":-1,"fractional":1.5,"text":"11"}"""

    Expect.equal
        (ModelCommon.tryTokenProp valid.RootElement "input_tokens")
        (Some 11L)
        "a non-negative provider count is available to the estimator"

    Expect.equal (ModelCommon.tryTokenProp valid.RootElement "missing") None "a null required count is unavailable"

    Expect.equal (ModelCommon.tryTokenProp valid.RootElement "absent") None "an absent required count is unavailable"

    Expect.equal
        (ModelCommon.optionalTokenProp valid.RootElement "missing")
        (Some 0L)
        "a null optional count contributes zero"

    Expect.equal
        (ModelCommon.optionalTokenProp valid.RootElement "absent")
        (Some 0L)
        "an absent optional count contributes zero"

    for name in [ "negative"; "fractional"; "text" ] do
        Expect.equal
            (ModelCommon.tryTokenProp malformed.RootElement name)
            None
            "malformed accounting metadata is ignored rather than failing semantic content"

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
                    "Program.parseArgs returns one typed interpretation of a valid command line"
                    ``Program.parseArgs returns one typed interpretation of a valid command line``
                testCase
                    "Program.parseArgs rejects ambiguous command lines instead of continuing"
                    ``Program.parseArgs rejects ambiguous command lines instead of continuing``
                testCase
                    "Program.resolveRole requires an explicit role or configured default and does not auto-pick a lone role"
                    ``Program.resolveRole requires an explicit role or configured default and does not auto-pick a lone role``
                testCase
                    "Program.resolveStore uses only --store or the derived role-project store"
                    ``Program.resolveStore uses only --store or the derived role-project store``
                testCase
                    "Program resolves an existing explicit store only from its recorded genesis"
                    ``Program resolves an existing explicit store only from its recorded genesis``
                testCase
                    "Program rejects selectors or recorded paths that conflict with an existing explicit store"
                    ``Program rejects selectors or recorded paths that conflict with an existing explicit store``
                testCase
                    "Program.resolveSkillsDirectory uses the role convention with explicit disable and override"
                    ``Program.resolveSkillsDirectory uses the role convention with explicit disable and override``
                testCase
                    "Program.ownerConfigFiles never grants authority from an implicitly selected project"
                    ``Program.ownerConfigFiles never grants authority from an implicitly selected project``
                testCase
                    "Layout rejects relative XDG roots instead of resolving them through the current directory"
                    ``Layout rejects relative XDG roots instead of resolving them through the current directory``
                testCase
                    "Program.classifyInput routes EOF / blank / image-command / speech"
                    ``Program.classifyInput routes EOF / blank / image-command / speech``
                testCase
                    "Format.imageMediaTypeOf maps known extensions case-insensitively, None otherwise"
                    ``Format.imageMediaTypeOf maps known extensions case-insensitively, None otherwise``
                testCase
                    "HttpBody.readUtf8 enforces the byte limit without truncating"
                    ``HttpBody.readUtf8 enforces the byte limit without truncating``
                testCase "HttpBody.readUtf8 rejects malformed UTF-8" ``HttpBody.readUtf8 rejects malformed UTF-8``
                testCase
                    "provider token metadata is optional and never invalidates a response"
                    ``provider token metadata is optional and never invalidates a response`` ] ]
