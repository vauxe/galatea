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
    task {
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
                (Config.parse
                    """{"model":{"kind":"openai-responses","model":"gpt-6.1-sol","key_env":"IMAGE_TEST_KEY"}}"""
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
                task {
                    return!
                        (executePrepared
                            tool
                            context
                            { name = name
                              arguments = ExactText.tryCreate 131_072L (JsonSerializer.Serialize arguments) |> ok }
                            cancellation)

                }

            return! action workspace remote store invoke (fun () -> changedPolicy <- true)
        finally
            Directory.Delete(root, true)

    }

let private fixtureWithCapabilities capabilities environment cancellation action =
    task { return! fixtureWithModel "test" capabilities environment cancellation action }

let private imageCapabilities =
    { ProviderKind.defaultCapabilities ProviderKind.Responses with
        imageInput = Some true
        imageDetailOriginal = Some true }

let private fixtureWithCancellation environment cancellation action =
    task { return! fixtureWithCapabilities imageCapabilities environment cancellation action }

let private fixture action =
    task { return! fixtureWithCancellation ExecutionEnvironment.createDocker CancellationToken.None action }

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
              [ testCaseTask "view_image uses an explicitly supplied host environment"
                <| fun () ->
                    task {
                        do!
                            fixtureWithCancellation
                                (fun _ -> ExecutionEnvironment.createHostForTests "/this-command-must-not-run" [])
                                CancellationToken.None
                                (fun host _ store invoke _ ->
                                    task {
                                        File.WriteAllBytes(Path.Combine(host, "image.png"), png)
                                        let! awaited4 = invoke "view_image" (box {| path = "image.png" |})
                                        let image = awaited4 |> returned

                                        match AgentContent.parts image with
                                        | [ ContentPart.Image(reference, _) ] ->
                                            return
                                                Expect.equal
                                                    (store.ReadContent(reference, 0L, png.Length, png.Length) |> ok)
                                                    png
                                                    "selected environment supplies image bytes"
                                        | other -> return failtestf "Expected image content: %A" other
                                    })

                    }

                testCaseTask "view_image resolves the Session model instead of the configured default"
                <| fun () ->
                    task {
                        for model, expected in
                            [ "gpt-6.1-sol", ImageDetail.Original; "unknown-model", ImageDetail.High ] do
                            do!
                                fixtureWithModel
                                    model
                                    (ProviderKind.defaultCapabilities ProviderKind.Responses)
                                    (fun _ -> ExecutionEnvironment.createHostForTests "/this-command-must-not-run" [])
                                    CancellationToken.None
                                    (fun host _ _ invoke _ ->
                                        task {
                                            File.WriteAllBytes(Path.Combine(host, "image.png"), png)
                                            let! awaited6 = invoke "view_image" {| path = "image.png" |}
                                            let image = awaited6 |> returned

                                            match AgentContent.parts image with
                                            | [ ContentPart.Image(_, detail) ] ->
                                                return
                                                    Expect.equal
                                                        detail
                                                        expected
                                                        "Session model determines image detail"
                                            | other -> return failtestf "Expected image content: %A" other
                                        })

                    }

                testCaseTask "view_image reads sandbox bytes as media and quotes file names"
                <| fun () ->
                    task {
                        do!
                            fixture (fun host remote store invoke _ ->
                                task {
                                    let name = "a'$(touch injected).png"
                                    File.WriteAllText(Path.Combine(host, name), "host bytes must not be read")
                                    File.WriteAllBytes(Path.Combine(remote, name), png)
                                    let! awaited8 = invoke "view_image" {| path = name |}
                                    let body = awaited8 |> returned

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

                                    return
                                        Expect.isFalse
                                            (File.Exists(Path.Combine(remote, "injected")))
                                            "path is not shell code"
                                })

                    }

                testCaseTask "view_image rejects missing non-image and oversized content"
                <| fun () ->
                    task {
                        do!
                            fixture (fun host remote _ invoke _ ->
                                task {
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
                                        let! awaited10 = invoke "view_image" {| path = path |}

                                        match awaited10 with
                                        | CallOutcome.Failed _ -> ()
                                        | other -> failtestf "Expected bounded read failure for %s: %A" path other

                                    return ()
                                })

                    }

                testCaseTask "view_image refuses a changed policy before accessing files"
                <| fun () ->
                    task {
                        do!
                            fixture (fun _ remote _ invoke changePolicy ->
                                task {
                                    File.WriteAllBytes(Path.Combine(remote, "image.png"), png)
                                    changePolicy ()
                                    let! awaited12 = invoke "view_image" {| path = "image.png" |}

                                    match awaited12 with
                                    | CallOutcome.Refused _ -> return ()
                                    | other -> return failtestf "Policy drift must refuse execution: %A" other
                                })

                    }

                testCaseTask "view_image stops its local command client on cancellation"
                <| fun () ->
                    task {
                        use cancellation = new CancellationTokenSource()

                        do!
                            fixtureWithCancellation
                                ExecutionEnvironment.createDocker
                                cancellation.Token
                                (fun _ remote _ invoke _ ->
                                    task {
                                        let cli = Path.Combine(Path.GetDirectoryName remote |> nonNull, "sbx")
                                        let pidFile = Path.Combine(remote, "started")

                                        File.WriteAllText(
                                            cli,
                                            "#!/bin/sh\nprintf '%s' $$ > " + quote pidFile + "\nsleep 30\n"
                                        )

                                        let pending =
                                            Task.Run<CallOutcome<AgentContent option>>(fun () ->
                                                task { return! invoke "view_image" {| path = "image.png" |} })

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let! awaited1 =
                                                            Galatea.TestSupport.TestWait.Until(
                                                                (fun () ->
                                                                    File.Exists pidFile
                                                                    && (File.ReadAllText pidFile).Length > 0),
                                                                TimeSpan.FromSeconds 5.
                                                            )

                                                        Expect.isTrue (awaited1) "sandbox client started"
                                                        let pid = File.ReadAllText pidFile |> int
                                                        cancellation.Cancel()

                                                        do!
                                                            (Galatea.TestSupport.throwsTask<OperationCanceledException>
                                                                (fun () ->
                                                                    task {
                                                                        let! _ =
                                                                            pending.WaitAsync(
                                                                                TimeSpan.FromSeconds 10.
                                                                            )

                                                                        return ()
                                                                    })
                                                                "cancellation propagates after cleanup")

                                                        let alive =
                                                            try
                                                                use client = Process.GetProcessById pid
                                                                not client.HasExited
                                                            with :? ArgumentException ->
                                                                false

                                                        return Expect.isFalse alive "local command client has stopped"
                                                    })
                                                (fun () ->
                                                    task {
                                                        cancellation.Cancel()

                                                        try
                                                            let! _ = pending.WaitAsync(TimeSpan.FromSeconds 10.)

                                                            return ()
                                                        with :? OperationCanceledException ->
                                                            return ()
                                                    }))
                                    })

                    }

                testCaseTask "view_image stops its local command client when either output stream exceeds its limit"
                <| fun () ->
                    task {
                        for redirect in [ ""; " >&2" ] do
                            use cancellation = new CancellationTokenSource()

                            do!
                                fixtureWithCancellation
                                    ExecutionEnvironment.createDocker
                                    cancellation.Token
                                    (fun _ remote _ invoke _ ->
                                        task {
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

                                            let pending =
                                                Task.Run<CallOutcome<AgentContent option>>(fun () ->
                                                    task { return! invoke "view_image" {| path = "image.png" |} })

                                            return!
                                                (Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            let! awaited4 =
                                                                pending.WaitAsync(TimeSpan.FromSeconds 10.)

                                                            match awaited4 with
                                                            | CallOutcome.Failed problem ->
                                                                Expect.stringContains
                                                                    (Content.preview problem.detail)
                                                                    "exceeds the tool limit"
                                                                    "overflow remains an execution failure"
                                                            | other ->
                                                                failtestf "Expected output limit failure: %A" other

                                                            let pid = File.ReadAllText pidFile |> int

                                                            let alive =
                                                                try
                                                                    use client = Process.GetProcessById pid
                                                                    not client.HasExited
                                                                with :? ArgumentException ->
                                                                    false

                                                            return
                                                                Expect.isFalse
                                                                    alive
                                                                    "overflow stops the command before its deadline"
                                                        })
                                                    (fun () ->
                                                        task {
                                                            cancellation.Cancel()

                                                            try
                                                                let! _ = pending.WaitAsync(TimeSpan.FromSeconds 10.)

                                                                return ()
                                                            with :? OperationCanceledException ->
                                                                return ()
                                                        }))
                                        })

                    }

                testCaseTask "view_image refuses text-only models before environment access"
                <| fun () ->
                    task {
                        do!
                            fixtureWithCapabilities
                                { imageCapabilities with
                                    imageInput = Some false
                                    imageDetailOriginal = Some false }
                                ExecutionEnvironment.createDocker
                                CancellationToken.None
                                (fun _ remote _ invoke _ ->
                                    task {
                                        let marker = Path.Combine(remote, "read-attempted")
                                        let cli = Path.Combine(Path.GetDirectoryName remote |> nonNull, "sbx")
                                        File.WriteAllText(cli, "#!/bin/sh\ntouch " + quote marker + "\nexit 74\n")
                                        let! awaited18 = invoke "view_image" {| path = "image.png" |}

                                        match awaited18 with
                                        | CallOutcome.Refused problem ->
                                            Expect.stringContains
                                                (Content.preview problem.detail)
                                                "does not support image inputs"
                                                "capability refusal is explicit"
                                        | other -> failtestf "Expected model capability refusal: %A" other

                                        return
                                            Expect.isFalse (File.Exists marker) "filesystem backend was never invoked"
                                    })

                    }

                testCaseTask "view_image selects detail from model support budget policy and requested hint"
                <| fun () ->
                    task {
                        for supported, unified, hint, expected in
                            [ true, false, None, ImageDetail.High
                              true, false, Some "high", ImageDetail.High
                              true, false, Some "original", ImageDetail.Original
                              true, true, None, ImageDetail.Original
                              true, true, Some "high", ImageDetail.Original
                              true, true, Some "original", ImageDetail.Original
                              false, true, Some "original", ImageDetail.High
                              false, false, Some "original", ImageDetail.High ] do
                            do!
                                fixtureWithCapabilities
                                    { imageCapabilities with
                                        imageDetailOriginal = Some supported
                                        unifiedImageBudget = unified }
                                    ExecutionEnvironment.createDocker
                                    CancellationToken.None
                                    (fun _ remote store invoke _ ->
                                        task {
                                            File.WriteAllBytes(Path.Combine(remote, "image.png"), png)

                                            let arguments =
                                                match hint with
                                                | None -> box {| path = "image.png" |}
                                                | Some detail ->
                                                    box
                                                        {| path = "image.png"
                                                           detail = detail |}

                                            let! awaited20 = invoke "view_image" arguments
                                            let body = awaited20 |> returned

                                            match AgentContent.parts body with
                                            | [ ContentPart.Image(reference, detail) ] ->
                                                Expect.equal detail expected "detail follows model capability"

                                                return
                                                    Expect.equal
                                                        (store.ReadContent(reference, 0L, png.Length, png.Length) |> ok)
                                                        png
                                                        "original bytes remain available for future preparation"
                                            | other -> return failtestf "Expected detailed image content: %A" other
                                        })

                    }

                testCaseTask "view_image rejects unknown and invalid arguments"
                <| fun () ->
                    task {
                        do!
                            fixture (fun _ _ _ invoke _ ->
                                task {
                                    let! awaited25 =
                                        task {
                                            let! awaited22 = invoke "view_image" (box {| path = "x"; extra = true |})
                                            awaited22 |> ignore
                                            let! awaited23 = invoke "view_image" (box {| path = "\000" |})
                                            awaited23 |> ignore
                                            return! invoke "view_image" (box {| path = "x"; detail = "low" |})
                                        }

                                    let results = [ awaited25 ]

                                    for result in results do
                                        match result with
                                        | CallOutcome.Refused _ -> ()
                                        | other -> failtestf "Invalid tool arguments must refuse: %A" other

                                    return ()
                                })

                    } ] ]
