module Galatea.App.ToolAdapterTests

open Galatea.App.Common
open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open FsCheck
open FsCheck.FSharp
open SkiaSharp
open Galatea.App.Backend
open Galatea.App.Fixtures
open Galatea.App.Providers
open Galatea.App.Tools
open Galatea.Agent

type private Harness =
    { context: ToolContext
      directory: string
      sessionDirectory: string
      output: unit -> string }

let private harness (root: string) =
    let directory = Path.Combine(root, "work")
    let sessionDirectory = Path.Combine(root, "session")
    Directory.CreateDirectory directory |> ignore
    Directory.CreateDirectory sessionDirectory |> ignore
    let buffer = StringBuilder()

    let context: ToolContext =
        { session = SessionId "session"
          directory = directory
          sessionDirectory = sessionDirectory
          write = fun text -> lock buffer (fun () -> buffer.Append text |> ignore)
          save =
            fun name bytes ->
                let relative = Path.Combine("files", name)
                let path = Path.Combine(sessionDirectory, relative)
                Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
                File.WriteAllBytes(path, bytes)
                FileRef relative }

    { context = context
      directory = directory
      sessionDirectory = sessionDirectory
      output = fun () -> lock buffer (fun () -> buffer.ToString()) }

let private scope (h: Harness) : ToolScope =
    { directory = h.directory
      sessionDirectory = h.sessionDirectory }

let private args (value: obj) = JsonSerializer.Serialize value

let private run (adapter: ToolAdapter) (h: Harness) (value: obj) =
    adapter.run h.context (args value) CancellationToken.None

let private returnedText outcome =
    match outcome with
    | Outcome.Returned parts ->
        parts
        |> List.choose (function
            | Part.Text text -> Some text
            | _ -> None)
        |> String.concat "\n"
    | other -> failtestf "Expected a returned outcome; received %A" other

let private failedText outcome =
    match outcome with
    | Outcome.Failed text -> text
    | other -> failtestf "Expected a failed outcome; received %A" other

let private fileCase name (action: Harness -> Task<unit>) =
    testCaseTask name (fun () -> withDirectory "galatea-tools-" (fun root -> action (harness root)))

let private png () =
    use bitmap = new SKBitmap(8, 4)
    bitmap.Erase SKColors.Coral
    use data = bitmap.Encode(SKEncodedImageFormat.Png, 100)
    data.ToArray()

let private quote (text: string) =
    "'" + text.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'"

let private alive pid =
    try
        use child = Process.GetProcessById pid
        not child.HasExited
    with :? ArgumentException ->
        false

let private readTests =
    [ fileCase "read numbers lines and honors offset and limit"
      <| fun h ->
          task {
              File.WriteAllText(Path.Combine(h.directory, "a.txt"), "one\ntwo\nthree\nfour\n")
              let! all = run Composition.readFile h {| path = "a.txt" |}
              Expect.equal (returnedText all) "     1\tone\n     2\ttwo\n     3\tthree\n     4\tfour\n" "all lines"

              let! window =
                  run
                      Composition.readFile
                      h
                      {| path = "a.txt"
                         offset = 2
                         limit = 2 |}

              Expect.equal
                  (returnedText window)
                  "     2\ttwo\n     3\tthree\n(More lines follow. Continue with offset 4.)\n"
                  "a window names the next offset"

              let! past = run Composition.readFile h {| path = "a.txt"; offset = 9 |}
              Expect.stringContains (failedText past) "past the end" "an offset past the end is refused"
          }

      fileCase "read resolves Session files under the Session directory"
      <| fun h ->
          task {
              Directory.CreateDirectory(Path.Combine(h.sessionDirectory, "tasks")) |> ignore
              File.WriteAllText(Path.Combine(h.sessionDirectory, "tasks", "t1.out"), "task output\n")
              let! outcome = run Composition.readFile h {| path = "tasks/t1.out" |}
              Expect.equal (returnedText outcome) "     1\ttask output\n" "the task output file is read"

              let! missing = run Composition.readFile h {| path = "tasks/none.out" |}

              Expect.stringContains
                  (failedText missing)
                  (Path.Combine(h.directory, "tasks"))
                  "absent Session files resolve in the working directory"
          }

      fileCase "read saves images with a text-only startup model and requests apply image capability"
      <| fun h ->
          task {
              let bytes = png ()
              File.WriteAllBytes(Path.Combine(h.directory, "pixel.png"), bytes)

              let config =
                  Config.parse """{"model":{"kind":"stub"}}""" |> Result.defaultWith failtest

              let! started = Composition.services h.directory config CancellationToken.None
              let services = started |> Result.defaultWith failtest
              let read = services.tools |> List.find (fun tool -> tool.spec.name = "read")
              let! outcome = run read h {| path = "pixel.png" |}
              do! services.close ()

              match outcome with
              | Outcome.Returned [ Part.Text text; Part.Image(FileRef file, mediaType) ] ->
                  Expect.stringContains text "8x4" "the description has the dimensions"
                  Expect.equal mediaType "image/png" "the media type is kept"
                  let saved = File.ReadAllBytes(Path.Combine(h.sessionDirectory, file))
                  Expect.equal saved bytes "the prepared image is saved in the Session"

                  let settings: Settings =
                      { model = config.model.model
                        effort = None
                        directory = h.directory
                        tools = Set.empty
                        mode = PermissionMode.Default }

                  let textOnly = RequestModel.resolve config.model settings

                  let vision =
                      RequestModel.resolve
                          { config.model with
                              kind = ProviderKind.Responses }
                          { settings with model = "gpt-5.5" }

                  let images = Map.ofList [ (h.context.session, FileRef file), Ok saved ]
                  let reply = TaskReply.Finished outcome
                  let textBlocks = Blocks.ofReply textOnly images h.context.session reply
                  Expect.isFalse (Blocks.hasImage textBlocks) "a text-only request omits the saved image"
                  Expect.stringContains (Blocks.joinedText textBlocks) text "the description is still sent"

                  Expect.equal
                      (Blocks.ofReply vision images h.context.session reply)
                      [ Block.Text text; Block.Image(mediaType, saved) ]
                      "a vision-capable Session request presents the same saved image"
              | other -> failtestf "unexpected image outcome: %A" other
          }

      fileCase "read and edit reject invalid UTF-8 beyond the requested window"
      <| fun h ->
          task {
              let path = Path.Combine(h.directory, "text.txt")
              let bytes = Array.concat [ "first\n"B; Array.create 8192 (byte 'x'); [| 0xffuy |] ]
              File.WriteAllBytes(path, bytes)

              let! reading = run Composition.readFile h {| path = path; limit = 1 |}
              Expect.stringContains (failedText reading) "not UTF-8 text" "read validates the entire input"

              let! editing =
                  run
                      FileTools.edit
                      h
                      {| path = path
                         old_string = "first"
                         new_string = "second" |}

              Expect.stringContains (failedText editing) "not UTF-8 text" "edit uses the same validation"
              Expect.equal (File.ReadAllBytes path) bytes "invalid bytes survive refusal"
          }

      fileCase "read refuses directories, missing files, and binary files"
      <| fun h ->
          task {
              File.WriteAllBytes(Path.Combine(h.directory, "blob.bin"), [| 1uy; 0uy; 2uy |])
              let! directory = run Composition.readFile h {| path = "." |}
              let! missing = run Composition.readFile h {| path = "none.txt" |}
              let! binary = run Composition.readFile h {| path = "blob.bin" |}
              Expect.stringContains (failedText directory) "directory" "directories are refused"
              Expect.stringContains (failedText missing) "not found" "missing files are refused"
              Expect.stringContains (failedText binary) "binary" "binary files are refused"
          } ]

module private Fifo =
    [<DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)>]
    extern int create(string path, uint32 mode)

let private fifoTests =
    [ fileCase "read and edit promptly refuse a FIFO without a writer"
      <| fun h ->
          task {
              if not (OperatingSystem.IsLinux()) then
                  skiptest "This FIFO fixture uses Linux."

              let path = Path.Combine(h.directory, "pipe")
              Expect.equal (Fifo.create (path, 0o600u)) 0 "FIFO created"

              let! reading =
                  Task
                      .Run<Outcome>(fun () -> run Composition.readFile h {| path = path |})
                      .WaitAsync(TimeSpan.FromSeconds 2.)

              Expect.stringContains (failedText reading) "seekable" "read refuses nonseekable input"

              let! editing =
                  Task
                      .Run<Outcome>(fun () ->
                          run
                              FileTools.edit
                              h
                              {| path = path
                                 old_string = "a"
                                 new_string = "b" |})
                      .WaitAsync(TimeSpan.FromSeconds 2.)

              Expect.stringContains (failedText editing) "seekable" "edit refuses nonseekable input"
          } ]

let private editTests =
    [ fileCase "edit replaces a unique occurrence and preserves the rest"
      <| fun h ->
          task {
              let path = Path.Combine(h.directory, "code.txt")
              File.WriteAllText(path, "let a = 1\nlet b = 2\n")

              let! outcome =
                  run
                      FileTools.edit
                      h
                      {| path = "code.txt"
                         old_string = "b = 2"
                         new_string = "b = 3" |}

              Expect.stringContains (returnedText outcome) "replaced 1 occurrence" "one replacement"
              Expect.equal (File.ReadAllText path) "let a = 1\nlet b = 3\n" "the file changed exactly"
          }

      fileCase "edit refuses missing and ambiguous text unless replace_all"
      <| fun h ->
          task {
              let path = Path.Combine(h.directory, "code.txt")
              File.WriteAllText(path, "x x x")

              let! missing =
                  run
                      FileTools.edit
                      h
                      {| path = "code.txt"
                         old_string = "y"
                         new_string = "z" |}

              let! ambiguous =
                  run
                      FileTools.edit
                      h
                      {| path = "code.txt"
                         old_string = "x"
                         new_string = "z" |}

              Expect.stringContains (failedText missing) "not found" "absent text is refused"
              Expect.stringContains (failedText ambiguous) "occurs 3 times" "ambiguous text is refused"
              Expect.equal (File.ReadAllText path) "x x x" "refusals leave the file unchanged"

              let! all =
                  run
                      FileTools.edit
                      h
                      {| path = "code.txt"
                         old_string = "x"
                         new_string = "z"
                         replace_all = true |}

              Expect.stringContains (returnedText all) "replaced 3 occurrences" "every occurrence is replaced"
              Expect.equal (File.ReadAllText path) "z z z" "replace_all edits every occurrence"
          }

      fileCase "edit refuses an oversized file before decoding it"
      <| fun h ->
          task {
              let path = Path.Combine(h.directory, "large.txt")
              let length = 20L * 1024L * 1024L + 1L

              do
                  use file = File.Create path
                  file.SetLength length

              let! editing =
                  run
                      FileTools.edit
                      h
                      {| path = path
                         old_string = "a"
                         new_string = "b" |}

              Expect.stringContains (failedText editing) "exceeds the configured limit" "edit is bounded"
              Expect.equal (FileInfo(path).Length) length "the refusal leaves the file intact"
          }

      fileCase "write creates parent directories and overwrites"
      <| fun h ->
          task {
              let! created =
                  run
                      FileTools.write
                      h
                      {| path = "nested/dir/new.txt"
                         content = "first" |}

              let path = Path.Combine(h.directory, "nested", "dir", "new.txt")
              Expect.stringContains (returnedText created) "Created" "a new file is created"
              Expect.equal (File.ReadAllText path) "first" "the content is written"
              let! replaced = run FileTools.write h {| path = path; content = "second" |}
              Expect.stringContains (returnedText replaced) "Overwrote" "an existing file is overwritten"
              Expect.equal (File.ReadAllText path) "second" "the new content replaces the old"
          } ]

let private targetTests =
    [ fileCase "targets resolve what each call acts on"
      <| fun h ->
          task {
              let s = scope h
              Directory.CreateDirectory(Path.Combine(h.sessionDirectory, "results")) |> ignore
              File.WriteAllText(Path.Combine(h.sessionDirectory, "results", "r.txt"), "saved")

              Expect.equal
                  (Composition.readFile.target s (args {| path = "src/a.fs" |}))
                  (Ok(Target.Path(Path.Combine(h.directory, "src", "a.fs"))))
                  "relative reads resolve in the working directory"

              Expect.equal
                  (Composition.readFile.target s (args {| path = "results/r.txt" |}))
                  (Ok(Target.Path(Path.Combine(h.sessionDirectory, "results", "r.txt"))))
                  "Session files resolve in the Session directory"

              Expect.equal
                  (FileTools.edit.target
                      s
                      (args
                          {| path = "../outside.txt"
                             old_string = "a"
                             new_string = "b" |}))
                  (Ok(Target.Path(Path.GetFullPath(Path.Combine(h.directory, "..", "outside.txt")))))
                  "edit targets are normalized"

              Expect.equal
                  (FileTools.write.target s (args {| path = "tasks/t.out"; content = "" |}))
                  (Ok(Target.Path(Path.Combine(h.directory, "tasks", "t.out"))))
                  "writes never resolve to Session files"

              Expect.equal
                  ((ShellTool.create ShellBackend.Host).target s (args {| command = "git status && ls" |}))
                  (Ok(Target.Command "git status && ls"))
                  "shell targets the command"

              Expect.isError
                  (Composition.readFile.target s """{"path":"a","extra":1}""")
                  "unknown arguments are refused"

              Expect.isError
                  ((ShellTool.create ShellBackend.Host).target s (args {| command = "ls"; timeout_ms = 0 |}))
                  "timeouts are positive"

              Expect.isError (FileTools.edit.target s "[]") "arguments must be an object"
          } ]

let private skillTests =
    [ fileCase "skill lists installed Skills and loads one"
      <| fun h ->
          task {
              let skills = Path.Combine(h.directory, "skills")
              let demo = Path.Combine(skills, "demo")
              Directory.CreateDirectory demo |> ignore

              File.WriteAllText(
                  Path.Combine(demo, "SKILL.md"),
                  "---\nname: demo\ndescription: Demonstrates Skills.\n---\nFollow the demo steps.\n"
              )

              match SkillTool.create [ skills ] (Path.Combine(h.directory, "plugins")) [] with
              | Error reason -> failtestf "Skill activation failed: %s" reason
              | Ok(None, _) -> failtest "the Skill tool was not created"
              | Ok(Some adapter, notices) ->
                  Expect.isEmpty notices "no notices"
                  Expect.equal adapter.kind ToolKind.Harness "skill is a harness tool"
                  Expect.stringContains adapter.spec.description "demo: Demonstrates Skills." "the catalog is described"
                  let! listed = run adapter h (obj ())
                  Expect.stringContains (returnedText listed) "- demo: Demonstrates Skills." "the catalog is listed"
                  let! loaded = run adapter h {| name = "demo" |}
                  Expect.stringContains (returnedText loaded) "Follow the demo steps." "the instructions are loaded"
                  Expect.stringContains (returnedText loaded) demo "the Skill directory is named"
                  let! unknown = run adapter h {| name = "other" |}
                  Expect.stringContains (failedText unknown) "Unknown Skill" "unknown Skills are refused"

                  do
                      use file = File.OpenWrite(Path.Combine(demo, "SKILL.md"))
                      file.SetLength(256L * 1024L + 1L)

                  let! oversized = run adapter h {| name = "demo" |}

                  Expect.stringContains
                      (failedText oversized)
                      "exceeds the configured limit"
                      "load bounds files after discovery"
          }

      fileCase "no skill tool is created without installed Skills"
      <| fun h ->
          task {
              match
                  SkillTool.create [ Path.Combine(h.directory, "none") ] (Path.Combine(h.directory, "plugins")) []
              with
              | Ok(None, []) -> ()
              | other -> failtestf "unexpected activation: %A" other
          } ]

let private mcpClient (calls: Collections.Generic.List<string>) : McpClient =
    let json (raw: string) =
        use document = JsonDocument.Parse raw
        document.RootElement.Clone()

    let image = Convert.ToBase64String(png ())

    { call =
        fun method parameters _ ->
            task {
                calls.Add method

                match method with
                | "initialize" ->
                    return
                        json
                            """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}"""
                | "tools/list" ->
                    return
                        json
                            """{"tools":[{"name":"echo","description":"Echo text.","inputSchema":{"type":"object","properties":{"text":{"type":"string"}}}}]}"""
                | "tools/call" ->
                    let request = JsonSerializer.SerializeToElement parameters

                    let text =
                        request.GetProperty("arguments").GetProperty("text").GetString() |> nonNull

                    if text = "fail" then
                        return json """{"isError":true,"content":[{"type":"text","text":"tool failed"}]}"""
                    else
                        return
                            json (
                                """{"content":[{"type":"text","text":"""
                                + JsonSerializer.Serialize text
                                + """},{"type":"image","mimeType":"image/webp","data":"""
                                + JsonSerializer.Serialize image
                                + "}]}"
                            )
                | value -> return failwithf "unexpected MCP method %s" value
            }
      notify = fun _ _ -> Task.FromResult()
      isClosed = fun () -> false
      dispose = ignore }

let private mcpOptions =
    { prefix = "srv"
      auth = None
      required = true
      discoveryTimeout = TimeSpan.FromSeconds 5.
      callTimeout = TimeSpan.FromSeconds 5.
      transport = McpMountTransport.Http(4096, "https://example.test/mcp") }

let private mcpTests =
    [ fileCase "MCP tools are named per server and return saved media"
      <| fun h ->
          task {
              let calls = Collections.Generic.List<string>()

              let prepareImage =
                  Galatea.App.Media.ImagePreparation.tryPrepareHigh
                  >> Result.map (fun image -> image.mediaType, image.bytes)

              let! mount =
                  McpToolAdapters.mountClient prepareImage mcpOptions (fun () -> mcpClient calls) CancellationToken.None

              try
                  let adapter = List.exactlyOne mount.tools
                  Expect.equal adapter.spec.name "mcp__srv__echo" "tools are named mcp__<server>__<tool>"
                  Expect.equal adapter.spec.description "Echo text." "the description is kept"
                  Expect.stringContains adapter.spec.schema "\"text\"" "the schema is kept"
                  Expect.equal adapter.kind ToolKind.External "MCP tools are external"

                  Expect.equal
                      (adapter.target (scope h) (args {| text = "x" |}))
                      (Ok Target.Nothing)
                      "MCP tools have no target"

                  Expect.isError (adapter.target (scope h) "[]") "arguments must be an object"

                  let! outcome = run adapter h {| text = "hello" |}

                  match outcome with
                  | Outcome.Returned [ Part.Text "hello"; Part.Image(FileRef file, "image/png") ] ->
                      Expect.isTrue (File.Exists(Path.Combine(h.sessionDirectory, file))) "the image is saved"
                  | other -> failtestf "unexpected MCP outcome: %A" other

                  let! failed = run adapter h {| text = "fail" |}
                  Expect.equal (failedText failed) "tool failed" "an MCP error result fails the call"

                  Expect.equal
                      (List.ofSeq calls)
                      [ "initialize"; "tools/list"; "tools/call"; "tools/call" ]
                      "one handshake serves every call"
              finally
                  mount.close ()
          }

      fileCase "MCP replacement waits for initialization and closing interrupts it"
      <| fun h ->
          task {
              for closeDuringHandshake in [ false; true ] do
                  let calls = Collections.Generic.List<string>()
                  let mutable expired = false

                  let first =
                      { mcpClient calls with
                          isClosed = fun () -> expired }

                  let initializing =
                      TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                  let release =
                      TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                  let mutable disposed = false
                  let replacement = mcpClient calls

                  let next =
                      { replacement with
                          call =
                              fun method parameters cancellation ->
                                  task {
                                      if method = "initialize" then
                                          initializing.SetResult()
                                          do! release.Task

                                      return! replacement.call method parameters cancellation
                                  }
                          dispose =
                              fun () ->
                                  disposed <- true
                                  release.TrySetException(ObjectDisposedException "replacement") |> ignore }

                  let connect () = if expired then next else first
                  let prepareImage bytes = Ok("image/png", bytes)
                  let! mount = McpToolAdapters.mountClient prepareImage mcpOptions connect CancellationToken.None

                  try
                      expired <- true
                      let tool = List.exactlyOne mount.tools
                      let original = run tool h {| text = "one" |}
                      do! initializing.Task.WaitAsync(TimeSpan.FromSeconds 2.)
                      let waiting = run tool h {| text = "two" |}
                      Expect.isFalse waiting.IsCompleted "another invocation cannot use the handshaking client"

                      if closeDuringHandshake then
                          mount.close ()
                          Expect.isTrue disposed "closing disposes the handshaking client"

                          for request in [ original; waiting ] do
                              try
                                  let! _ = request.WaitAsync(TimeSpan.FromSeconds 2.)
                                  failtest "The invocation must fail during shutdown."
                              with :? ObjectDisposedException ->
                                  ()
                      else
                          release.SetResult()
                          let! _ = original.WaitAsync(TimeSpan.FromSeconds 2.)
                          let! _ = waiting.WaitAsync(TimeSpan.FromSeconds 2.)

                          Expect.equal
                              (List.ofSeq calls)
                              [ "initialize"; "tools/list"; "initialize"; "tools/call"; "tools/call" ]
                              "both invocations run after the replacement handshake"
                  finally
                      mount.close ()
          }

      fileCase "a tool set without optional tools has the file tools"
      <| fun h ->
          task {
              let options =
                  { shell = None
                    fileRead = Composition.readFile
                    prepareImage = fun _ -> failwith "No MCP tools were mounted."
                    mcp = []
                    skillDirectories = [ Path.Combine(h.directory, "skills") ]
                    pluginsDirectory = Path.Combine(h.directory, "plugins")
                    plugins = [] }

              match! ToolSet.create options CancellationToken.None with
              | Error reason -> failtestf "tool set failed: %s" reason
              | Ok tools ->
                  use _ =
                      { new IDisposable with
                          member _.Dispose() =
                              (tools :> IAsyncDisposable).DisposeAsync().AsTask().Wait() }

                  Expect.equal (tools.tools |> List.map _.spec.name) [ "read"; "edit"; "write" ] "file tools only"

                  Expect.equal
                      (tools.tools |> List.map _.kind)
                      [ ToolKind.Read; ToolKind.Edit; ToolKind.Edit ]
                      "file tool kinds"
          } ]

let private unixShell () =
    if OperatingSystem.IsWindows() then
        skiptest "The shell fixtures use a Unix shell."

let private shellRun backend (h: Harness) (value: obj) cancellation =
    (ShellTool.create backend).run h.context (args value) cancellation

let private shellTests =
    [ fileCase "shell streams output to the task output as it arrives"
      <| fun h ->
          task {
              unixShell ()

              let pending =
                  shellRun ShellBackend.Host h {| command = "echo first; sleep 3; echo second" |} CancellationToken.None

              let! streamed =
                  Galatea.TestSupport.TestWait.Until(
                      (fun () -> h.output().Contains("first", StringComparison.Ordinal)),
                      TimeSpan.FromSeconds 10.
                  )

              Expect.isTrue streamed "the first line reaches the output before exit"
              Expect.isFalse pending.IsCompleted "the command is still running"
              let! outcome = pending
              Expect.equal (returnedText outcome) "first\nsecond\nExit code: 0" "the result has the combined output"
              Expect.equal (h.output ()) "first\nsecond\n" "the output file has every line"
          }

      fileCase "shell reports exit codes with combined stdout and stderr in the working directory"
      <| fun h ->
          task {
              unixShell ()

              let! outcome =
                  shellRun ShellBackend.Host h {| command = "pwd; echo err >&2; exit 3" |} CancellationToken.None

              let text = returnedText outcome
              Expect.stringContains text h.directory "the command runs in the working directory"
              Expect.stringContains text "err\n" "stderr is combined"
              Expect.isTrue (text.EndsWith("Exit code: 3", StringComparison.Ordinal)) "the exit code is reported"
          }

      fileCase "shell terminates a command at its timeout"
      <| fun h ->
          task {
              unixShell ()
              let elapsed = Stopwatch.StartNew()

              let! outcome =
                  shellRun
                      ShellBackend.Host
                      h
                      {| command = "echo started; sleep 30"
                         timeout_ms = 500 |}
                      CancellationToken.None

              let text = failedText outcome
              Expect.stringContains text "started" "output before the timeout is kept"
              Expect.stringContains text "timed out after 500 ms" "the timeout is reported"
              Expect.isLessThan elapsed.Elapsed (TimeSpan.FromSeconds 15.) "the command does not run to completion"
          }

      fileCase "shell cancellation kills the process tree"
      <| fun h ->
          task {
              if not (OperatingSystem.IsLinux()) then
                  skiptest "Process tree ownership is verified on Linux."

              let pidFile = Path.Combine(h.directory, "child.pid")
              use cancellation = new CancellationTokenSource()

              let pending =
                  shellRun
                      ShellBackend.Host
                      h
                      {| command = $"sleep 60 & echo $! > %s{quote pidFile}; wait" |}
                      cancellation.Token

              let! started =
                  Galatea.TestSupport.TestWait.Until(
                      (fun () -> File.Exists pidFile && (Int32.TryParse(File.ReadAllText pidFile) |> fst)),
                      TimeSpan.FromSeconds 10.
                  )

              Expect.isTrue started "the background child started"
              let pid = int (File.ReadAllText pidFile)
              cancellation.Cancel()

              do!
                  Galatea.TestSupport.throwsTask<OperationCanceledException>
                      (fun () ->
                          task {
                              let! _ = pending.WaitAsync(TimeSpan.FromSeconds 15.)
                              return ()
                          })
                      "cancellation propagates after the process stops"

              let! stopped = Galatea.TestSupport.TestWait.Until((fun () -> not (alive pid)), TimeSpan.FromSeconds 10.)
              Expect.isTrue stopped "the background child was killed"
          }

      fileCase "shell runs commands through the Docker Sandbox client"
      <| fun h ->
          task {
              if not (OperatingSystem.IsLinux()) then
                  skiptest "Sandbox command fixtures require Linux."

              let root = Path.GetDirectoryName h.directory |> nonNull
              let remote = Path.Combine(root, "sandbox")
              let data = Path.Combine(root, "data")
              let cli = Path.Combine(root, "sbx")
              Directory.CreateDirectory remote |> ignore
              Directory.CreateDirectory data |> ignore

              File.WriteAllText(
                  cli,
                  "#!/bin/sh\n[ \"$1\" = exec ] && [ \"$2\" = -i ] && [ \"$3\" = --workdir ] || exit 70\ncd "
                  + quote remote
                  + " || exit 71\nshift 5\nexec \"$@\"\n"
              )

              File.SetUnixFileMode(cli, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

              let runner _ arguments =
                  let stdout =
                      match arguments with
                      | [ "version" ] -> "fixture"
                      | [ "ls"; "--json" ] ->
                          JsonSerializer.Serialize
                              [| {| name = "fixture"
                                    agent = "shell"
                                    status = "running"
                                    workspace = h.directory |} |]
                      | [ "policy"; "ls"; "fixture"; "--json" ] -> "{\"rules\":[]}"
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
                        workspace = h.directory }
                  |> requireOk "sandbox activation"

              let! outcome =
                  shellRun
                      (ShellBackend.DockerSandbox binding)
                      h
                      {| command = "pwd; echo sandboxed" |}
                      CancellationToken.None

              let text = returnedText outcome
              Expect.stringContains text remote "the command ran through the sandbox client"
              Expect.stringContains text "sandboxed\nExit code: 0" "the sandbox output is returned"
              Expect.stringContains (h.output ()) "sandboxed" "the sandbox output is streamed"
          } ]

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(300).WithEndSize(30).WithQuietOnSuccess(true)

let private text (alphabet: char list) minimum maximum =
    gen {
        let! length = Gen.choose (minimum, maximum)
        let! characters = Gen.listOfLength length (Gen.elements alphabet)
        return String(Array.ofList characters)
    }

let private replaceCase =
    gen {
        let! source = text [ 'a'; 'b' ] 0 10
        let! oldText = text [ 'a'; 'b' ] 1 3
        let! newText = text [ 'a'; 'b'; 'c' ] 0 3
        return source, oldText, newText
    }
    |> Arb.fromGen

let private windowCase =
    gen {
        let! count = Gen.choose (0, 20)
        let! offset = Gen.choose (1, 25)
        let! limit = Gen.choose (1, 25)
        return List.init count (fun index -> $"line %d{index + 1}"), offset, limit
    }
    |> Arb.fromGen

let private segmentsCase =
    Gen.choose (1, 6)
    |> Gen.bind (fun length -> Gen.listOfLength length (Gen.elements [ "a"; "b"; "."; ".." ]))
    |> Arb.fromGen

let private root = TestPaths.absolutePath "/work/root"

/// An independent oracle: walk the segments from `/work/root`, stopping at the filesystem root.
let private walk (segments: string list) =
    segments
    |> List.fold
        (fun components segment ->
            match segment with
            | "." -> components
            | ".." -> List.truncate (max 0 (List.length components - 1)) components
            | name -> components @ [ name ])
        [ "work"; "root" ]

let private pathOf (components: string list) =
    TestPaths.absolutePath ("/" + String.concat "/" components)

let private propertyTests =
    [ testCase "replace_all replaces every occurrence and a unique replace needs exactly one"
      <| fun () ->
          Check.One(
              config,
              Prop.forAll replaceCase (fun (source, oldText, newText) ->
                  let count = FileText.occurrences source oldText

                  let grown (edited: string) n =
                      edited.Length = source.Length + n * (newText.Length - oldText.Length)

                  let all =
                      match FileText.replace source oldText newText Occurrences.All with
                      | Error EditRefusal.NotFound -> count = 0
                      | Ok(edited, n) -> n = count && n > 0 && grown edited n
                      | Error(EditRefusal.Ambiguous _) -> false

                  let unique =
                      match FileText.replace source oldText newText Occurrences.Unique with
                      | Error EditRefusal.NotFound -> count = 0
                      | Error(EditRefusal.Ambiguous n) -> n = count && count > 1
                      | Ok(edited, n) ->
                          let index = source.IndexOf(oldText, StringComparison.Ordinal)

                          count = 1
                          && n = 1
                          && grown edited 1
                          && edited.StartsWith(source.Substring(0, index), StringComparison.Ordinal)
                          && edited.EndsWith(source.Substring(index + oldText.Length), StringComparison.Ordinal)

                  all && unique)
          )

      testCase "a read window selects lines offset through offset plus limit minus one"
      <| fun () ->
          Check.One(
              config,
              Prop.forAll windowCase (fun (lines, offset, limit) ->
                  let count = lines.Length

                  match FileText.window offset limit lines with
                  | LineWindow.Empty -> count = 0
                  | LineWindow.PastEnd n -> n = count && count > 0 && offset > count
                  | LineWindow.Lines(shown, next) ->
                      let last = min count (offset + limit - 1)

                      shown = [ for number in offset..last -> number, lines[number - 1] ]
                      && next = (if count >= offset + limit then
                                     Some(offset + limit)
                                 else
                                     None))
          )

      testCase "relative paths resolve like a walk from the working directory"
      <| fun () ->
          Check.One(
              config,
              Prop.forAll segmentsCase (fun segments ->
                  let components = walk segments
                  let expected = pathOf components
                  let inside = List.truncate 2 components = [ "work"; "root" ]

                  ToolPaths.resolve root (String.concat "/" segments) = Ok expected
                  && Permissions.within root expected = inside)
          )

      testCase "Session-folder paths resolve to the Session directory only for existing files inside it"
      <| fun () ->
          let session = TestPaths.absolutePath "/data/session"

          let s: ToolScope =
              { directory = root
                sessionDirectory = session }

          Check.One(
              config,
              Prop.forAll segmentsCase (fun segments ->
                  let path = String.concat "/" ("tasks" :: segments)
                  let inWorkingDirectory = ToolPaths.resolve root path
                  let candidate = Path.GetFullPath(Path.Combine(session, path))

                  let expected =
                      if Permissions.within session candidate then
                          Ok candidate
                      else
                          inWorkingDirectory

                  ToolPaths.resolveReadable (fun _ -> false) s path = inWorkingDirectory
                  && ToolPaths.resolveReadable (fun _ -> true) s path = expected)
          )

      testCase "shell outcomes report the exit, timeout, owner failure, and capture loss"
      <| fun () ->
          Expect.equal
              (ShellTool.outcome "" ShellCaptureEnd.Complete (ShellEnd.Exited 0))
              (Outcome.Returned [ Part.Text "(no output)\nExit code: 0" ])
              "an empty successful command"

          Expect.equal
              (ShellTool.outcome "out" ShellCaptureEnd.PipeHeldOpen (ShellEnd.Exited 2))
              (Outcome.Returned
                  [ Part.Text
                        "out\n[Output capture stopped: a background process kept the output pipe open.]\nExit code: 2" ])
              "a held pipe is noted before the exit code"

          Expect.stringContains
              (failedText (ShellTool.outcome "x" ShellCaptureEnd.Complete (ShellEnd.TimedOut(500, false))))
              "sandbox process may still be running"
              "an inconclusive timeout says so"

          match ShellTool.outcome "x" (ShellCaptureEnd.Failed "broken") (ShellEnd.OwnerFailed "lost") with
          | Outcome.Unknown text ->
              Expect.stringContains text "[Output capture failed: broken]" "capture failure is noted"
              Expect.stringContains text "process owner failed: lost" "owner failure is unknown"
          | other -> failtestf "unexpected outcome: %A" other

      testCase "argument parsers refuse invalid input as values"
      <| fun () ->
          Expect.isError (ShellTool.parse """{"command":"  "}""") "blank commands"
          Expect.isError (ShellTool.parse """{"command":"ls","timeout_ms":0}""") "timeouts start at 1"

          match ShellTool.parse """{"command":"ls"}""" with
          | Ok request -> Expect.isNone request.timeoutMs "without timeout_ms a command has no time bound"
          | Error reason -> failtest reason

          Expect.isError (ShellTool.parse """{"command":"ls","command":"pwd"}""") "duplicate members"
          Expect.isError (FileTools.parseEdit """{"path":"a","old_string":"x","new_string":"x"}""") "identical edits"
          Expect.isError (FileTools.parseEdit """{"path":"a","old_string":"","new_string":"x"}""") "empty old_string"
          Expect.isError (FileTools.parseRead """{"path":"a","offset":0}""") "offsets start at 1"
          Expect.isError (FileTools.parseRead """{"path":"a","offset":"2"}""") "wrong JSON types are refused"
          Expect.isError (FileTools.parseWrite """{"path":"a"}""") "content is required"

          match FileTools.parseRead """{"path":"a"}""" with
          | Ok request -> Expect.equal (request.offset, request.limit) (1, 2000) "read defaults"
          | Error reason -> failtest reason

      testCase "MCP results convert content, errors, and structured content"
      <| fun () ->
          let parse (raw: string) =
              use document = JsonDocument.Parse raw
              McpToolAdapters.resultItems (document.RootElement.Clone())

          match parse """{"isError":true,"content":[{"type":"text","text":"bad"}],"structuredContent":{"a":1}}""" with
          | Ok(true, [ McpToolAdapters.Item.Text "bad"; McpToolAdapters.Item.Text structured ]) ->
              Expect.equal structured """{"a":1}""" "structured content follows the content"
          | other -> failtestf "unexpected conversion: %A" other

          match parse """{"content":[{"type":"resource","resource":{"uri":"x"}}]}""" with
          | Ok(false, [ McpToolAdapters.Item.Text json ]) ->
              Expect.stringContains json "\"uri\"" "unknown kinds are shown as JSON"
          | other -> failtestf "unexpected conversion: %A" other

          Expect.isError (parse """{"content":"text"}""") "content must be an array"
          Expect.isError (parse """{"isError":"yes"}""") "isError must be a boolean"

          Expect.isError
              (parse """{"content":[{"type":"image","data":"%%%","mimeType":"image/png"}]}""")
              "invalid base64"

          Expect.isError
              (parse """{"content":[{"type":"text","text":"\ud800"}]}""")
              "an unpaired surrogate is invalid text"

      testCase "MCP media limits apply to the decoded byte count"
      <| fun () ->
          let encoded = Convert.ToBase64String(Array.zeroCreate<byte> (20 * 1024 * 1024 + 1))

          let response =
              JsonSerializer.SerializeToElement
                  {| content =
                      [| {| ``type`` = "image"
                            mimeType = "image/png"
                            data = encoded |} |] |}

          match McpToolAdapters.resultItems response with
          | Error reason -> Expect.stringContains reason "20971520-byte limit" "decoded payload limit"
          | Ok _ -> failtest "An oversized decoded payload was accepted." ]

let tests =
    testList
        "tool adapters"
        [ testList "unit" (propertyTests @ readTests @ editTests @ targetTests @ skillTests @ mcpTests)
          testList "integration" (fifoTests @ shellTests) ]
