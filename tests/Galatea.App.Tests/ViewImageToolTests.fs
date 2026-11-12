module Galatea.App.ViewImageToolTests

open System
open System.IO
open System.Diagnostics
open System.Threading.Tasks
open System.Text.Json
open System.Threading
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 8
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 65_536L
      maxPreviewUtf8Bytes = 4096L }

let private png =
    Convert.FromBase64String
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"

let private quote (text: string) =
    "'" + text.Replace("'", "'\"'\"'") + "'"

let private executePrepared (adapter: ToolAdapter) (context: OperationContext) request cancellation =
    match adapter.prepare context.callId request with
    | Ok prepared -> prepared.run context cancellation
    | Error reason -> Task.FromResult(CallOutcome.Refused(Problem.create (Content.text limits reason |> ok)))

let private fixtureWithModel model capabilities environment cancellation action =
    if not (OperatingSystem.IsLinux()) then
        skiptest "Sandbox command fixtures require Linux."

    let root = TestPaths.temporaryPath "galatea-sandbox-files-"
    let workspace = Path.Combine(root, "host")
    let remote = Path.Combine(root, "sandbox")
    let data = Path.Combine(root, "data")
    let cli = Path.Combine(root, "sbx")
    Directory.CreateDirectory workspace |> ignore
    Directory.CreateDirectory remote |> ignore
    Directory.CreateDirectory data |> ignore

    try
        File.WriteAllText(
            cli,
            "#!/bin/sh\n[ \"$1\" = exec ] && [ \"$2\" = -i ] && [ \"$3\" = --workdir ] || exit 70\ncd "
            + quote remote
            + " || exit 71\nshift 5\nexec \"$@\"\n"
        )

        File.SetUnixFileMode(cli, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
        let mutable changedPolicy = false

        let runner _ arguments =
            let stdout =
                match arguments with
                | [ "version" ] -> "fixture"
                | [ "ls"; "--json" ] ->
                    JsonSerializer.Serialize
                        [| {| name = "fixture"
                              agent = "shell"
                              status = "running"
                              workspace = workspace |} |]
                | [ "policy"; "ls"; "fixture"; "--json" ] ->
                    if changedPolicy then
                        "{\"rules\":[1]}"
                    else
                        "{\"rules\":[]}"
                | other -> failtestf "Unexpected activation request: %A" other

            Ok
                { exitCode = 0
                  stdout = stdout
                  stderr = "" }

        let binding =
            DockerSandbox.activateWith
                runner
                data
                { cli = cli
                  name = "fixture"
                  workspace = workspace }
            |> ok

        use store = Store.openDirectory (Path.Combine(data, "store")) |> ok

        let configuration =
            (Config.parse """{"model":{"kind":"openai-responses","model":"gpt-6.1-sol","key_env":"IMAGE_TEST_KEY"}}"""
             |> ok)
                .model

        let tool =
            ViewImageTool.create
                limits
                store
                (environment binding)
                { configuration with
                    capabilities = capabilities }

        let context =
            { session = SessionId.ofSelector "fixture" |> ok
              binding =
                { model = model
                  dialect = "test"
                  reasoningEffort = None
                  workingDirectory = workspace
                  tools = set [ "view_image" ] }
              callId = CallId.derive [ "sandbox-files" ] |> ok
              deadline = Instant Int64.MaxValue
              stream = ignore
              observeUsage = ignore }

        let invoke name (arguments: objnull) =
            executePrepared
                tool
                context
                { name = name
                  arguments = ExactText.tryCreate 131_072L (JsonSerializer.Serialize arguments) |> ok }
                cancellation
            |> fun pending -> pending.GetAwaiter().GetResult()

        action workspace remote store invoke (fun () -> changedPolicy <- true)
    finally
        Directory.Delete(root, true)

let private fixtureWithCapabilities capabilities environment cancellation action =
    fixtureWithModel "test" capabilities environment cancellation action

let private imageCapabilities =
    { ProviderKind.defaultCapabilities ProviderKind.Responses with
        imageInput = Some true
        imageDetailOriginal = Some true }

let private fixtureWithCancellation environment cancellation action =
    fixtureWithCapabilities imageCapabilities environment cancellation action

let private fixture action =
    fixtureWithCancellation ExecutionEnvironment.createDocker CancellationToken.None action

let private returned =
    function
    | CallOutcome.Returned(Some content) -> content
    | other -> failtestf "Expected returned content, got %A" other

let tests =
    testList
        "view image"
        [ testList
              "unit"
              [ testCase "view_image advertises optional detail for either budget policy"
                <| fun () ->
                    let directory = TestPaths.temporaryPath "galatea-image-schema-"

                    try
                        use store = Store.openDirectory directory |> ok

                        let configuration =
                            (Config.parse
                                """{"model":{"kind":"openai-responses","model":"fixture","key_env":"IMAGE_TEST_KEY"}}"""
                             |> ok)
                                .model

                        let environment = ExecutionEnvironment.createHostForTests "/unused" []

                        for unified in [ false; true ] do
                            let tool =
                                ViewImageTool.create
                                    limits
                                    store
                                    environment
                                    { configuration with
                                        capabilities =
                                            { imageCapabilities with
                                                unifiedImageBudget = unified } }

                            use schema = JsonDocument.Parse(ExactText.value tool.declaration.inputSchema)
                            let root = schema.RootElement
                            let detail = root.GetProperty("properties").GetProperty("detail")

                            Expect.equal
                                (detail.GetProperty("enum").EnumerateArray()
                                 |> Seq.map (fun value -> value.GetString() |> nonNull)
                                 |> Seq.toList)
                                [ "high"; "original" ]
                                "both hints are advertised"

                            Expect.equal
                                (root.GetProperty("required").EnumerateArray()
                                 |> Seq.map (fun value -> value.GetString() |> nonNull)
                                 |> Seq.toList)
                                [ "path" ]
                                "detail remains optional"
                    finally
                        if Directory.Exists directory then
                            Directory.Delete(directory, true) ]
          testList
              "integration"
              [ testCase "view_image uses an explicitly supplied host environment"
                <| fun () ->
                    fixtureWithCancellation
                        (fun _ -> ExecutionEnvironment.createHostForTests "/this-command-must-not-run" [])
                        CancellationToken.None
                        (fun host _ store invoke _ ->
                            File.WriteAllBytes(Path.Combine(host, "image.png"), png)
                            let image = invoke "view_image" (box {| path = "image.png" |}) |> returned

                            match AgentContent.parts image with
                            | [ ContentPart.Image(reference, _) ] ->
                                Expect.equal
                                    (store.ReadContent(reference, 0L, png.Length, png.Length) |> ok)
                                    png
                                    "selected environment supplies image bytes"
                            | other -> failtestf "Expected image content: %A" other)

                testCase "view_image resolves the Session model instead of the configured default"
                <| fun () ->
                    for model, expected in [ "gpt-6.1-sol", ImageDetail.Original; "unknown-model", ImageDetail.High ] do
                        fixtureWithModel
                            model
                            (ProviderKind.defaultCapabilities ProviderKind.Responses)
                            (fun _ -> ExecutionEnvironment.createHostForTests "/this-command-must-not-run" [])
                            CancellationToken.None
                            (fun host _ _ invoke _ ->
                                File.WriteAllBytes(Path.Combine(host, "image.png"), png)
                                let image = invoke "view_image" {| path = "image.png" |} |> returned

                                match AgentContent.parts image with
                                | [ ContentPart.Image(_, detail) ] ->
                                    Expect.equal detail expected "Session model determines image detail"
                                | other -> failtestf "Expected image content: %A" other)

                testCase "view_image reads sandbox bytes as media and quotes file names"
                <| fun () ->
                    fixture (fun host remote store invoke _ ->
                        let name = "a'$(touch injected).png"
                        File.WriteAllText(Path.Combine(host, name), "host bytes must not be read")
                        File.WriteAllBytes(Path.Combine(remote, name), png)
                        let body = invoke "view_image" {| path = name |} |> returned

                        match AgentContent.parts body with
                        | [ ContentPart.Image(reference, _) ] ->
                            Expect.equal
                                (ExactContentRef.mediaType reference)
                                "image/png"
                                "image is model-visible media"

                            Expect.equal
                                (store.ReadContent(reference, 0L, png.Length, png.Length) |> ok)
                                png
                                "exact sandbox bytes retained"
                        | other -> failtestf "Expected image media: %A" other

                        Expect.isFalse (File.Exists(Path.Combine(remote, "injected"))) "path is not shell code")

                testCase "view_image rejects missing non-image and oversized content"
                <| fun () ->
                    fixture (fun host remote _ invoke _ ->
                        File.WriteAllBytes(Path.Combine(host, "missing.png"), png)
                        File.WriteAllText(Path.Combine(remote, "text.png"), "not an image")
                        File.WriteAllBytes(Path.Combine(remote, "broken.png"), png[..15])

                        File.WriteAllBytes(
                            Path.Combine(remote, "corrupt.png"),
                            Convert.FromBase64String
                                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aN1cAAAAASUVORK5CYII="
                        )

                        File.WriteAllBytes(
                            Path.Combine(remote, "large.png"),
                            Array.append png (Array.zeroCreate<byte> 65_536)
                        )

                        for path in [ "missing.png"; "text.png"; "broken.png"; "corrupt.png"; "large.png" ] do
                            match invoke "view_image" {| path = path |} with
                            | CallOutcome.Failed _ -> ()
                            | other -> failtestf "Expected bounded read failure for %s: %A" path other)

                testCase "view_image refuses a changed policy before accessing files"
                <| fun () ->
                    fixture (fun _ remote _ invoke changePolicy ->
                        File.WriteAllBytes(Path.Combine(remote, "image.png"), png)
                        changePolicy ()

                        match invoke "view_image" {| path = "image.png" |} with
                        | CallOutcome.Refused _ -> ()
                        | other -> failtestf "Policy drift must refuse execution: %A" other)

                testCase "view_image stops its local command client on cancellation"
                <| fun () ->
                    use cancellation = new CancellationTokenSource()

                    fixtureWithCancellation
                        ExecutionEnvironment.createDocker
                        cancellation.Token
                        (fun _ remote _ invoke _ ->
                            let cli = Path.Combine(Path.GetDirectoryName remote |> nonNull, "sbx")
                            let pidFile = Path.Combine(remote, "started")
                            File.WriteAllText(cli, "#!/bin/sh\nprintf '%s' $$ > " + quote pidFile + "\nsleep 30\n")
                            let pending = Task.Run(fun () -> invoke "view_image" {| path = "image.png" |})

                            try
                                Expect.isTrue
                                    (SpinWait.SpinUntil(
                                        (fun () -> File.Exists pidFile && (File.ReadAllText pidFile).Length > 0),
                                        TimeSpan.FromSeconds 5.
                                    ))
                                    "sandbox client started"

                                let pid = File.ReadAllText pidFile |> int
                                cancellation.Cancel()

                                Expect.throwsT<OperationCanceledException>
                                    (fun () ->
                                        pending.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult() |> ignore)
                                    "cancellation propagates after cleanup"

                                let alive =
                                    try
                                        use client = Process.GetProcessById pid
                                        not client.HasExited
                                    with :? ArgumentException ->
                                        false

                                Expect.isFalse alive "local command client has stopped"
                            finally
                                cancellation.Cancel()

                                try
                                    pending.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult() |> ignore
                                with :? OperationCanceledException ->
                                    ())

                testCase "view_image stops its local command client when either output stream exceeds its limit"
                <| fun () ->
                    for redirect in [ ""; " >&2" ] do
                        use cancellation = new CancellationTokenSource()

                        fixtureWithCancellation
                            ExecutionEnvironment.createDocker
                            cancellation.Token
                            (fun _ remote _ invoke _ ->
                                let cli = Path.Combine(Path.GetDirectoryName remote |> nonNull, "sbx")
                                let pidFile = Path.Combine(remote, "started")

                                File.WriteAllText(
                                    cli,
                                    "#!/bin/sh\nprintf '%s' $$ > "
                                    + quote pidFile
                                    + "\nhead -c 70000 /dev/zero"
                                    + redirect
                                    + "\nexec sleep 30\n"
                                )

                                let pending = Task.Run(fun () -> invoke "view_image" {| path = "image.png" |})

                                try
                                    match pending.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult() with
                                    | CallOutcome.Failed problem ->
                                        Expect.stringContains
                                            (Content.preview problem.detail)
                                            "exceeds the tool limit"
                                            "overflow remains an execution failure"
                                    | other -> failtestf "Expected output limit failure: %A" other

                                    let pid = File.ReadAllText pidFile |> int

                                    let alive =
                                        try
                                            use client = Process.GetProcessById pid
                                            not client.HasExited
                                        with :? ArgumentException ->
                                            false

                                    Expect.isFalse alive "overflow stops the command before its deadline"
                                finally
                                    cancellation.Cancel()

                                    try
                                        pending.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult() |> ignore
                                    with :? OperationCanceledException ->
                                        ())

                testCase "view_image refuses text-only models before environment access"
                <| fun () ->
                    fixtureWithCapabilities
                        { imageCapabilities with
                            imageInput = Some false
                            imageDetailOriginal = Some false }
                        ExecutionEnvironment.createDocker
                        CancellationToken.None
                        (fun _ remote _ invoke _ ->
                            let marker = Path.Combine(remote, "read-attempted")
                            let cli = Path.Combine(Path.GetDirectoryName remote |> nonNull, "sbx")
                            File.WriteAllText(cli, "#!/bin/sh\ntouch " + quote marker + "\nexit 74\n")

                            match invoke "view_image" {| path = "image.png" |} with
                            | CallOutcome.Refused problem ->
                                Expect.stringContains
                                    (Content.preview problem.detail)
                                    "does not support image inputs"
                                    "capability refusal is explicit"
                            | other -> failtestf "Expected model capability refusal: %A" other

                            Expect.isFalse (File.Exists marker) "filesystem backend was never invoked")

                testCase "view_image selects detail from model support budget policy and requested hint"
                <| fun () ->
                    for supported, unified, hint, expected in
                        [ true, false, None, ImageDetail.High
                          true, false, Some "high", ImageDetail.High
                          true, false, Some "original", ImageDetail.Original
                          true, true, None, ImageDetail.Original
                          true, true, Some "high", ImageDetail.Original
                          true, true, Some "original", ImageDetail.Original
                          false, true, Some "original", ImageDetail.High
                          false, false, Some "original", ImageDetail.High ] do
                        fixtureWithCapabilities
                            { imageCapabilities with
                                imageDetailOriginal = Some supported
                                unifiedImageBudget = unified }
                            ExecutionEnvironment.createDocker
                            CancellationToken.None
                            (fun _ remote store invoke _ ->
                                File.WriteAllBytes(Path.Combine(remote, "image.png"), png)

                                let arguments =
                                    match hint with
                                    | None -> box {| path = "image.png" |}
                                    | Some detail ->
                                        box
                                            {| path = "image.png"
                                               detail = detail |}

                                let body = invoke "view_image" arguments |> returned

                                match AgentContent.parts body with
                                | [ ContentPart.Image(reference, detail) ] ->
                                    Expect.equal detail expected "detail follows model capability"

                                    Expect.equal
                                        (store.ReadContent(reference, 0L, png.Length, png.Length) |> ok)
                                        png
                                        "original bytes remain available for future preparation"
                                | other -> failtestf "Expected detailed image content: %A" other)

                testCase "view_image rejects unknown and invalid arguments"
                <| fun () ->
                    fixture (fun _ _ _ invoke _ ->
                        let results =
                            [ invoke "view_image" (box {| path = "x"; extra = true |})
                              invoke "view_image" (box {| path = "\000" |})
                              invoke "view_image" (box {| path = "x"; detail = "low" |}) ]

                        for result in results do
                            match result with
                            | CallOutcome.Refused _ -> ()
                            | other -> failtestf "Invalid tool arguments must refuse: %A" other) ] ]
