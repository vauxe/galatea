module Galatea.App.ToolAdapterTests

open Galatea.App.Common
open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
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
      tracker: FileTracker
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
          settings =
            { providerProfile = None
              instructions = None
              model = ""
              effort = None
              directory = Path.GetTempPath()
              tools = Set.empty
              mode = PermissionMode.Auto }
          directory = directory
          sessionDirectory = sessionDirectory
          reviewedPath = None
          commitObservation = fun commit -> commit ()
          yieldTurn = ignore
          write = fun text -> lock buffer (fun () -> buffer.Append text |> ignore)
          save =
            fun name bytes ->
                let relative = Path.Combine("files", name)
                let path = Path.Combine(sessionDirectory, relative)
                Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
                File.WriteAllBytes(path, bytes)
                FileRef relative }

    { context = context
      tracker = FileTracker()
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

let private readTests =
    [ fileCase "read numbers lines and honors offset and limit"
      <| fun h ->
          task {
              File.WriteAllText(Path.Combine(h.directory, "a.txt"), "one\ntwo\nthree\nfour\n")
              let! all = run (Composition.readFile h.tracker) h {| path = "a.txt" |}
              Expect.equal (returnedText all) "     1\tone\n     2\ttwo\n     3\tthree\n     4\tfour\n" "all lines"

              let! window =
                  run
                      (Composition.readFile h.tracker)
                      h
                      {| path = "a.txt"
                         offset = 2
                         limit = 2 |}

              Expect.equal
                  (returnedText window)
                  "     2\ttwo\n     3\tthree\n(More lines follow. Continue with offset 4.)\n"
                  "a window names the next offset"

              let! past = run (Composition.readFile h.tracker) h {| path = "a.txt"; offset = 9 |}
              Expect.stringContains (failedText past) "past the end" "an offset past the end is refused"
          }

      fileCase "read resolves Session files under the Session directory"
      <| fun h ->
          task {
              Directory.CreateDirectory(Path.Combine(h.sessionDirectory, "tasks")) |> ignore
              File.WriteAllText(Path.Combine(h.sessionDirectory, "tasks", "t1.out"), "task output\n")
              let! outcome = run (Composition.readFile h.tracker) h {| path = "tasks/t1.out" |}
              Expect.equal (returnedText outcome) "     1\ttask output\n" "the task output file is read"

              let! missing = run (Composition.readFile h.tracker) h {| path = "tasks/none.out" |}

              Expect.stringContains
                  (failedText missing)
                  (Path.Combine(h.directory, "tasks"))
                  "absent Session files resolve in the working directory"
          }

      fileCase "read saves images on an unconfigured host and requests can include them"
      <| fun h ->
          task {
              let bytes = png ()
              File.WriteAllBytes(Path.Combine(h.directory, "pixel.png"), bytes)

              let config = Config.parse """{}""" |> Result.defaultWith failtest

              let! started =
                  Composition.services h.directory (ClientSettings.State(h.directory, config)) CancellationToken.None

              let services = started |> Result.defaultWith failtest

              let settings: Settings =
                  { providerProfile = None
                    instructions = None
                    model = ""
                    effort = None
                    directory = h.directory
                    tools = Set.empty
                    mode = PermissionMode.Ask }

              let! unconfigured =
                  (services.model settings).stream
                      { settings = settings
                        instructions = ""
                        tools = []
                        messages = [] }
                      (fun _ _ -> failtest "unconfigured provider emitted a delta")
                      CancellationToken.None

              match unconfigured with
              | Error error ->
                  Expect.equal error.kind ProviderErrorKind.Authentication "setup error"
                  Expect.isFalse error.started "no upstream request"
                  Expect.stringContains error.message "/config" "setup guidance"
              | Ok _ -> failtest "unconfigured host returned a model reply"

              let read = services.tools |> List.find (fun tool -> tool.spec.name = "read")
              let! outcome = run read h {| path = "pixel.png" |}
              do! services.close ()

              match outcome with
              | Outcome.Returned [ Part.Text text; Part.Image(FileRef file, mediaType) ] ->
                  Expect.stringContains text "8x4" "the description has the dimensions"
                  Expect.equal mediaType "image/png" "the media type is kept"
                  let saved = File.ReadAllBytes(Path.Combine(h.sessionDirectory, file))
                  Expect.equal saved bytes "the prepared image is saved in the Session"

                  let provider =
                      (Config.parse
                          """{"providers":{"openai":{"kind":"openai","key_env":"IMAGE_TEST_KEY"}},"model":{"provider":"openai","model":"gpt-5.5"}}"""
                       |> Result.defaultWith failtest)
                          .model.Value

                  let vision = RequestModel.resolve provider settings

                  let images = Map.ofList [ (h.context.session, FileRef file), Ok saved ]
                  let reply = TaskReply.Finished outcome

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

              let! reading = run (Composition.readFile h.tracker) h {| path = path; limit = 1 |}
              Expect.stringContains (failedText reading) "not UTF-8 text" "read validates the entire input"

              let! editing =
                  run
                      (FileTools.edit h.tracker)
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
              let! directory = run (Composition.readFile h.tracker) h {| path = "." |}
              let! missing = run (Composition.readFile h.tracker) h {| path = "none.txt" |}
              let! binary = run (Composition.readFile h.tracker) h {| path = "blob.bin" |}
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
                      .Run<Outcome>(fun () -> run (Composition.readFile h.tracker) h {| path = path |})
                      .WaitAsync(TimeSpan.FromSeconds 2.)

              Expect.stringContains (failedText reading) "seekable" "read refuses nonseekable input"

              let! editing =
                  Task
                      .Run<Outcome>(fun () ->
                          run
                              (FileTools.edit h.tracker)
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
                      (FileTools.edit h.tracker)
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
                      (FileTools.edit h.tracker)
                      h
                      {| path = "code.txt"
                         old_string = "y"
                         new_string = "z" |}

              let! ambiguous =
                  run
                      (FileTools.edit h.tracker)
                      h
                      {| path = "code.txt"
                         old_string = "x"
                         new_string = "z" |}

              Expect.stringContains (failedText missing) "not found" "absent text is refused"
              Expect.stringContains (failedText ambiguous) "occurs 3 times" "ambiguous text is refused"
              Expect.equal (File.ReadAllText path) "x x x" "refusals leave the file unchanged"

              let! all =
                  run
                      (FileTools.edit h.tracker)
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
                      (FileTools.edit h.tracker)
                      h
                      {| path = path
                         old_string = "a"
                         new_string = "b" |}

              Expect.stringContains (failedText editing) "exceeds the configured limit" "edit is bounded"
              Expect.equal (FileInfo(path).Length) length "the refusal leaves the file intact"
          }

      fileCase "atomic edit and write preserve executable permissions and remove their temporary files"
      <| fun h ->
          task {
              let path = Path.Combine(h.directory, "script.sh")
              let mode = enum<UnixFileMode> 0o755
              File.WriteAllText(path, "#!/bin/sh\necho before\n")

              if not (OperatingSystem.IsWindows()) then
                  File.SetUnixFileMode(path, mode)

              let verify text =
                  Expect.equal (File.ReadAllText path) text "complete replacement"
                  Expect.isEmpty (Directory.GetFiles(h.directory, "*.galatea.tmp")) "no temporary files"

                  if not (OperatingSystem.IsWindows()) then
                      Expect.equal (File.GetUnixFileMode path) mode "executable mode is retained"

              let! edited =
                  run
                      (FileTools.edit h.tracker)
                      h
                      {| path = path
                         old_string = "before"
                         new_string = "edited" |}

              returnedText edited |> ignore
              verify "#!/bin/sh\necho edited\n"

              let! written =
                  run
                      (FileTools.write h.tracker)
                      h
                      {| path = path
                         content = "#!/bin/sh\necho written\n" |}

              returnedText written |> ignore
              verify "#!/bin/sh\necho written\n"
          }

      fileCase "write creates parent directories and overwrites"
      <| fun h ->
          task {
              let! created =
                  run
                      (FileTools.write h.tracker)
                      h
                      {| path = "nested/dir/new.txt"
                         content = "first" |}

              let path = Path.Combine(h.directory, "nested", "dir", "new.txt")
              Expect.stringContains (returnedText created) "Created" "a new file is created"
              Expect.equal (File.ReadAllText path) "first" "the content is written"
              let! replaced = run (FileTools.write h.tracker) h {| path = path; content = "second" |}
              Expect.stringContains (returnedText replaced) "Overwrote" "an existing file is overwritten"
              Expect.equal (File.ReadAllText path) "second" "the new content replaces the old"
          } ]

let private fileTrackingTests =
    let pathOf (h: Harness) =
        Path.Combine(h.directory, "tracked.txt")

    let read h =
        run (Composition.readFile h.tracker) h {| path = pathOf h |}

    let write h text =
        run (FileTools.write h.tracker) h {| path = pathOf h; content = text |}

    let edit h oldText newText =
        run
            (FileTools.edit h.tracker)
            h
            {| path = pathOf h
               old_string = oldText
               new_string = newText |}

    let otherSession h =
        { h with
            context =
                { h.context with
                    session = SessionId "other" } }

    let observed h =
        task {
            let! result = read h
            returnedText result |> ignore
        }

    let expectChanged outcome =
        Expect.stringContains
            (failedText outcome)
            "modified externally or by another Session"
            "the result explains why the Session must read again"

    [ fileCase "edit and write detect an external replacement with the same size and timestamp"
      <| fun h ->
          task {
              let path = pathOf h
              File.WriteAllText(path, "keep a")
              let timestamp = File.GetLastWriteTimeUtc path
              do! observed h
              File.WriteAllText(path, "keep b")
              File.SetLastWriteTimeUtc(path, timestamp)

              let! edited = edit h "keep" "lose"
              expectChanged edited
              let! written = write h "replacement"
              expectChanged written
              Expect.equal (File.ReadAllText path) "keep b" "the external contents survive"
          }

      fileCase "write refuses to recreate a tracked file deleted externally"
      <| fun h ->
          task {
              let path = pathOf h
              File.WriteAllText(path, "original")
              do! observed h
              File.Delete path
              let! outcome = write h "replacement"
              Expect.stringContains (failedText outcome) "deleted on disk" "the missing file is reported"
              Expect.isFalse (File.Exists path) "the file stays deleted"
          }

      fileCase "first writes and edits can modify files a Session never observed"
      <| fun h ->
          task {
              let path = pathOf h
              File.WriteAllText(path, "original")
              let! overwritten = write h "written"
              returnedText overwritten |> ignore
              let other = otherSession h
              let! edited = edit other "written" "edited"
              returnedText edited |> ignore
              Expect.equal (File.ReadAllText path) "edited" "both first modifications succeed"

              File.Delete path

              let fresh =
                  { h with
                      context =
                          { h.context with
                              session = SessionId "fresh" } }

              let! created = write fresh "created"
              returnedText created |> ignore
              Expect.equal (File.ReadAllText path) "created" "an unobserved path can be created"
          }

      fileCase "own edits refresh the fingerprint and a metadata-only touch is accepted"
      <| fun h ->
          task {
              let path = pathOf h
              File.WriteAllText(path, "first")
              do! observed h
              let! first = edit h "first" "second"
              returnedText first |> ignore
              File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch)
              let! second = edit h "second" "third"
              returnedText second |> ignore
              Expect.equal (File.ReadAllText path) "third" "both edits take effect"
          }

      fileCase "an edit by another Session is visible to the first Session's fingerprint check"
      <| fun h ->
          task {
              let path = pathOf h
              File.WriteAllText(path, "keep first")
              do! observed h
              let! other = edit (otherSession h) "first" "second"
              returnedText other |> ignore
              let! stale = edit h "keep" "lose"
              expectChanged stale
              Expect.equal (File.ReadAllText path) "keep second" "only the other Session's edit takes effect"
          }

      fileCase "rereading refreshes the fingerprint after an external change"
      <| fun h ->
          task {
              let path = pathOf h
              File.WriteAllText(path, "first")
              do! observed h
              File.WriteAllText(path, "external")
              do! observed h
              let! result = edit h "external" "edited"
              returnedText result |> ignore
              Expect.equal (File.ReadAllText path) "edited" "the newer observation allows the edit"
          }

      fileCase "clearing one Session discards only its fingerprints"
      <| fun h ->
          task {
              let path = pathOf h
              File.WriteAllText(path, "first")
              do! observed h
              let other = otherSession h
              do! observed other
              File.WriteAllText(path, "external")
              h.tracker.ClearSession h.context.session
              let! edited = edit h "external" "edited"
              returnedText edited |> ignore
              let! stale = write other "overwrite"
              expectChanged stale
              Expect.equal (File.ReadAllText path) "edited" "the other Session retains its fingerprint"
          }

      fileCase "parallel writes to the same observed file allow exactly one replacement"
      <| fun h ->
          task {
              let path = pathOf h
              File.WriteAllText(path, "first")
              do! observed h
              let other = otherSession h
              do! observed other

              let start =
                  TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

              let replace session content =
                  task {
                      do! start.Task
                      return! write session content
                  }

              let writes = Task.WhenAll [ replace h "left"; replace other "right" ]
              start.SetResult()
              let! outcomes = writes

              match outcomes with
              | [| Outcome.Returned _; stale |] ->
                  expectChanged stale
                  Expect.equal (File.ReadAllText path) "left" "the first Session won"
              | [| stale; Outcome.Returned _ |] ->
                  expectChanged stale
                  Expect.equal (File.ReadAllText path) "right" "the second Session won"
              | _ -> failtestf "Expected exactly one successful write, got %A" outcomes
          } ]

let private targetTests =
    [ fileCase "targets resolve what each call acts on"
      <| fun h ->
          task {
              let s = scope h
              Directory.CreateDirectory(Path.Combine(h.sessionDirectory, "results")) |> ignore
              File.WriteAllText(Path.Combine(h.sessionDirectory, "results", "r.txt"), "saved")

              Expect.equal
                  ((Composition.readFile h.tracker).target s (args {| path = "src/a.fs" |}))
                  (Ok(Target.Path(Path.Combine(h.directory, "src", "a.fs"))))
                  "relative reads resolve in the working directory"

              Expect.equal
                  ((Composition.readFile h.tracker).target s (args {| path = "results/r.txt" |}))
                  (Ok(Target.Path(Path.Combine(h.sessionDirectory, "results", "r.txt"))))
                  "Session files resolve in the Session directory"

              Expect.equal
                  ((FileTools.edit h.tracker).target
                      s
                      (args
                          {| path = "../outside.txt"
                             old_string = "a"
                             new_string = "b" |}))
                  (Ok(Target.Path(Path.GetFullPath(Path.Combine(h.directory, "..", "outside.txt")))))
                  "edit targets are normalized"

              Expect.equal
                  ((FileTools.write h.tracker).target s (args {| path = "tasks/t.out"; content = "" |}))
                  (Ok(Target.Path(Path.Combine(h.directory, "tasks", "t.out"))))
                  "writes never resolve to Session files"

              Expect.equal
                  (ShellTool.target
                      (ShellAccess.Workspace NetworkAccess.Offline)
                      (args {| command = "git status && ls" |}))
                  (Ok(Target.Command "git status && ls"))
                  "shell targets the command"

              Expect.isError
                  ((Composition.readFile h.tracker).target s """{"path":"a","extra":1}""")
                  "unknown arguments are refused"

              Expect.isError
                  (ShellTool.target
                      (ShellAccess.Workspace NetworkAccess.Offline)
                      (args {| command = "ls"; timeout_ms = 0 |}))
                  "timeouts are positive"

              Expect.isError ((FileTools.edit h.tracker).target s "[]") "arguments must be an object"
          } ]

let private socketDiscovery =
    fileCase "offline socket discovery skips unrelated looping paths"
    <| fun h ->
        task {
            let loop = Path.Combine(h.sessionDirectory, "loop")
            Directory.CreateSymbolicLink(loop, "loop") |> ignore

            let path = Path.Combine(h.directory, "valid.sock")

            use socket =
                new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

            socket.Bind(UnixDomainSocketEndPoint path)

            let policy =
                { workdir = h.directory
                  tempDirectory = h.directory
                  dataDirectory = h.sessionDirectory
                  readOnlyPaths = []
                  hiddenSockets = []
                  access = ShellAccess.Workspace NetworkAccess.Offline }

            let listing file =
                "0: 00000002 00000000 00010000 0001 01 1 " + file

            Expect.equal
                (Sandbox.hostSockets [ listing loop; listing (Path.Combine(loop, "stale.sock")); listing path ] policy)
                (HostFilePath.resolveRealPath path |> Result.map List.singleton)
                "a healthy socket still gets masked"
        }

let private sandboxTests =
    [ testCase "host socket discovery only skips unconnectable errno values"
      <| fun () ->
          for errno in [ 2; 13; 20 ] do
              Expect.equal (Sandbox.socketPathError errno) (Ok None) "missing or inaccessible"

          if OperatingSystem.IsLinux() then
              for errno in [ 36; 40 ] do
                  Expect.equal (Sandbox.socketPathError errno) (Ok None) "overlong or looping"

          for errno in [ 5; 12; 24; 116 ] do
              Expect.isError (Sandbox.socketPathError errno) "an unexpected filesystem failure refuses the sandbox"
      fileCase "symlink resolution spends one budget across parents and targets"
      <| fun h ->
          task {
              let path index =
                  Path.Combine(h.directory, $"s%d{index}")

              Directory.CreateSymbolicLink(path 0, ".") |> ignore

              for index in 1..12 do
                  let prior = $"s%d{index - 1}"
                  Directory.CreateSymbolicLink(path index, prior + "/" + prior) |> ignore

              let root = HostFilePath.resolveRealPath h.directory
              Expect.equal (HostFilePath.resolveRealPath (path 4)) root "31 expansions still fit"
              Expect.isError (HostFilePath.resolveRealPath (path 5)) "63 expansions exceed 40"
              let timer = Stopwatch.StartNew()
              Expect.isError (HostFilePath.resolveRealPath (path 12)) "must stop at 40 expansions"
              Expect.isLessThan timer.Elapsed (TimeSpan.FromSeconds 3.) "bounded lookup"
          }

      testCase "bubblewrap mounts writable paths before nested read-only paths"
      <| fun () ->
          let policy =
              { workdir = "/project space"
                tempDirectory = "/scratch"
                dataDirectory = "/project space/state"
                readOnlyPaths = [ "/project space/.git/hooks" ]
                hiddenSockets = [ "/home/service.sock" ]
                access = ShellAccess.Workspace NetworkAccess.Offline }

          Expect.equal
              (Sandbox.bubblewrapArguments policy [ "/bin/bash"; "-c"; "echo ok" ])
              [ "--ro-bind"
                "/"
                "/"
                "--bind"
                "/project space"
                "/project space"
                "--bind"
                "/scratch"
                "/scratch"
                "--bind"
                "/project space/.git"
                "/project space/.git"
                "--dev"
                "/dev"
                "--proc"
                "/proc"
                "--unshare-net"
                "--unshare-ipc"
                "--seccomp"
                "3"
                "--ro-bind-try"
                "/project space/.git/hooks"
                "/project space/.git/hooks"
                "--ro-bind"
                "/dev/null"
                "/home/service.sock"
                "--tmpfs"
                "/project space/state"
                "--remount-ro"
                "/project space/state"
                "--tmpfs"
                "/run"
                "--remount-ro"
                "/run"
                "--chdir"
                "/project space"
                "--new-session"
                "--die-with-parent"
                "--unshare-pid"
                "--"
                "/bin/bash"
                "-c"
                "echo ok" ]
              "the argument vector preserves each path and command"

      testCase "Seatbelt escapes paths and denies writes to nested protected paths"
      <| fun () ->
          let policy =
              { workdir = "/project with \"quotes\" and \\slash"
                tempDirectory = "/private/var/temp"
                dataDirectory = "/project with \"quotes\" and \\slash/state"
                readOnlyPaths = [ "/project/.git/hooks" ]
                hiddenSockets = []
                access = ShellAccess.Workspace NetworkAccess.Offline }

          let expected =
              [ "(version 1)"
                "(allow default)"
                "(deny file-write*)"
                "(deny network*)"
                """(allow network-bind (local ip "localhost:*"))"""
                """(allow network-inbound (local ip "localhost:*"))"""
                """(allow network-outbound (remote ip "localhost:*"))"""
                "(allow system-socket (socket-domain AF_UNIX))"
                """(allow network-bind (local unix-socket (subpath "/private/var/temp")))"""
                """(allow network-outbound (remote unix-socket (subpath "/private/var/temp")))"""
                """(allow file-write* (subpath "/project with \"quotes\" and \\slash") (subpath "/private/var/temp") (literal "/dev/null"))"""
                """(deny file-write* (subpath "/project/.git/hooks"))"""
                """(deny file-read* file-write* (subpath "/project with \"quotes\" and \\slash/state"))"""
                """(deny network-outbound (remote unix-socket (subpath "/project with \"quotes\" and \\slash/state")))""" ]
              |> String.concat "\n"

          Expect.equal (Sandbox.seatbeltProfile policy) expected "the full profile preserves rule order and escaping"

      testCase "Linux refuses activation when bubblewrap is unavailable"
      <| fun () ->
          let tried = ResizeArray<string>()

          let missing path =
              tried.Add path
              false

          let activation = Sandbox.requireLinux missing "/first:/second" "/state"
          Expect.sequenceEqual tried [ "/first/bwrap"; "/second/bwrap"; "/usr/bin/bwrap" ] "PATH and system location"

          Expect.equal
              (Result.map ignore activation)
              (Error
                  "bubblewrap (bwrap) is required on Linux and WSL2. Install it (for example: sudo apt install bubblewrap) and restart Galatea.")
              "activation requires an install"

      fileCase "the sandbox resolves links in the workspace, temp, and protected paths"
      <| fun h ->
          task {
              let root = (Directory.GetParent h.directory |> nonNull).FullName

              let actualHooks =
                  Directory.CreateDirectory(Path.Combine(h.directory, "hooks-target")).FullName

              let git = Directory.CreateDirectory(Path.Combine(h.directory, ".git")).FullName
              let workLink = Path.Combine(root, "work-link")
              let tempLink = Path.Combine(root, "temp-link")
              let dataLink = Path.Combine(h.directory, "data-link")
              let state = Directory.CreateDirectory(Path.Combine(root, "state")).FullName

              Directory.CreateSymbolicLink(Path.Combine(git, "hooks"), "../hooks-target")
              |> ignore

              Directory.CreateSymbolicLink(workLink, "work") |> ignore
              Directory.CreateSymbolicLink(tempLink, "session") |> ignore
              Directory.CreateSymbolicLink(dataLink, "../state") |> ignore

              Expect.equal
                  (Sandbox.policy (ShellAccess.Workspace NetworkAccess.Offline) dataLink workLink tempLink)
                  (Ok
                      { workdir = h.directory
                        tempDirectory = h.sessionDirectory
                        dataDirectory = state
                        readOnlyPaths = [ actualHooks ]
                        hiddenSockets = []
                        access = ShellAccess.Workspace NetworkAccess.Offline })
                  "links resolve before mounting writable or protected paths"
          }

      fileCase "child workdirs resolve relative and absolute paths and reject escapes"
      <| fun h ->
          task {
              let root = (Directory.GetParent h.directory |> nonNull).FullName
              let clone = Directory.CreateDirectory(Path.Combine(h.directory, "clone")).FullName
              let state = Directory.CreateDirectory(Path.Combine(h.directory, "state")).FullName

              let hooks =
                  Directory.CreateDirectory(Path.Combine(h.directory, "clone", ".git", "hooks")).FullName

              let other = Directory.CreateDirectory(Path.Combine(root, "work-other")).FullName
              let file = Path.Combine(h.directory, "file")
              File.WriteAllText(file, "file")

              Directory.CreateSymbolicLink(Path.Combine(h.directory, "alias"), clone)
              |> ignore

              Directory.CreateSymbolicLink(Path.Combine(h.directory, "escape"), other)
              |> ignore

              let validate = HostFilePath.childDirectory state h.directory
              let canonical = HostFilePath.resolveRealPath clone
              Expect.equal (validate "clone/") canonical "relative directory"
              Expect.equal (validate clone) canonical "absolute directory"

              for path in
                  [ "."
                    h.directory
                    "file"
                    "absent"
                    "../work-other"
                    other
                    "alias"
                    "escape"
                    hooks
                    state ] do
                  Expect.isError (validate path) path
          } ]

let private pathPermissionTests =
    [ fileCase "read, edit and write resolve symlinks before deciding workspace permissions"
      <| fun h ->
          task {
              let root = (Directory.GetParent h.directory |> nonNull).FullName
              let outside = Path.Combine(root, "outside.txt")
              let link = Path.Combine(h.directory, "linked-file")
              let data = Path.Combine(h.directory, "state")
              File.WriteAllText(outside, "content")
              File.CreateSymbolicLink(link, "../outside.txt") |> ignore

              Directory.CreateSymbolicLink(Path.Combine(h.directory, "linked-dir"), "..")
              |> ignore

              let permissions =
                  { directory = h.directory
                    sessionDirectory = h.sessionDirectory
                    readablePaths = []
                    home = root
                    protectedPaths = Sandbox.protectedPaths data h.directory |> requireOk "protected paths" }

              let check mode (adapter: ToolAdapter) arguments path decision =
                  let target =
                      adapter.target (scope h) (args arguments) |> requireOk "permission target"

                  Expect.equal target (Target.Path path) "the permission target uses the resolved path"

                  Expect.equal
                      (Permissions.decide
                          mode
                          Permissions.empty
                          permissions
                          { tool = adapter.spec.name
                            kind = adapter.kind
                            target = target })
                      decision
                      adapter.spec.name

              let checkEdit path expected decision =
                  check
                      PermissionMode.Ask
                      (FileTools.edit h.tracker)
                      {| path = path
                         old_string = "a"
                         new_string = "b" |}
                      expected
                      decision

              checkEdit "inside.txt" (Path.Combine(h.directory, "inside.txt")) Decision.Allow
              checkEdit "../outside.txt" outside Decision.Ask
              checkEdit "linked-file" outside Decision.Ask
              checkEdit ".git/hooks/pre-commit" (Path.Combine(h.directory, ".git/hooks/pre-commit")) Decision.Ask
              checkEdit "state/config.json" (Path.Combine(data, "config.json")) Decision.Ask

              check
                  PermissionMode.Ask
                  (FileTools.write h.tracker)
                  {| path = "linked-dir/new/sub/file"
                     content = "" |}
                  (Path.Combine(root, "new/sub/file"))
                  Decision.Ask

              check PermissionMode.Ask (Composition.readFile h.tracker) {| path = "linked-file" |} outside Decision.Ask
          }

      fileCase "a queued file write refuses a target changed by a symlink"
      <| fun h ->
          task {
              let root = (Directory.GetParent h.directory |> nonNull).FullName
              let outside = Path.Combine(root, "outside.txt")
              let destination = Path.Combine(h.directory, "destination.txt")
              File.WriteAllText(outside, "unchanged")

              let arguments =
                  args
                      {| path = "destination.txt"
                         content = "updated" |}

              let target =
                  (FileTools.write h.tracker).target (scope h) arguments
                  |> requireOk "write target"

              Expect.equal target (Target.Path destination) "the new file was reviewed inside the workspace"

              File.CreateSymbolicLink(destination, outside) |> ignore

              let! outcome =
                  (FileTools.write h.tracker).run
                      { h.context with
                          reviewedPath = Some destination }
                      arguments
                      CancellationToken.None

              Expect.stringContains
                  (failedText outcome)
                  "resolved path changed"
                  "a changed destination requires a new call"

              Expect.equal (File.ReadAllText outside) "unchanged" "the external file is untouched"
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

              match SkillTool.create [ skills ] with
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
              match SkillTool.create [ Path.Combine(h.directory, "none") ] with
              | Ok(None, []) -> ()
              | other -> failtestf "unexpected activation: %A" other
          } ]

let private mountPolicyTests =
    [ fileCase "ToolSet continues after optional MCP failure and rejects required MCP failure"
      <| fun h ->
          task {
              let sandbox =
                  Sandbox.requireLinux (fun _ -> true) "/usr/bin" h.sessionDirectory
                  |> requireOk "workspace sandbox"

              let invalid =
                  { prefix = "fixture"
                    required = false
                    auth = None
                    discoveryTimeout = TimeSpan.FromSeconds 3.
                    callTimeout = TimeSpan.FromSeconds 3.
                    transport = McpMountTransport.Stdio(4_194_304, "/bin/sh", [ "-c"; "exit 1" ], Set.empty) }

              let options =
                  { shell = sandbox
                    shellEnvironment = fun _ -> Set.empty, Set.empty
                    mcpEnvironment = ExecutionEnvironment.keepEnvironment Set.empty
                    fileRead = Composition.readFile
                    prepareImage = fun _ -> failtest "The mount has no tools."
                    mcp = [ invalid ]
                    skillDirectories = [] }

              let! optional = ToolSet.create options CancellationToken.None
              use available = optional |> Result.defaultWith failtest

              Expect.equal
                  (available.tools |> List.map _.spec.name)
                  [ "read"; "edit"; "write"; "shell" ]
                  "local tools remain available"

              Expect.stringStarts (List.exactlyOne available.notices) "MCP fixture:" "optional startup notice"

              let! required =
                  ToolSet.create
                      { options with
                          mcp = [ { invalid with required = true } ] }
                      CancellationToken.None

              match required with
              | Error reason -> Expect.stringStarts reason "Required MCP fixture:" "required failure stops startup"
              | Ok tools ->
                  do! tools.close ()
                  failtest "A required failed mount was accepted."
          } ]

let private optionalToolTests =
    [ fileCase "MCP results save prepared images and show structured, error, and unsupported content"
      <| fun h ->
          task {
              let prepareImage =
                  Galatea.App.Media.ImagePreparation.tryPrepareHigh
                  >> Result.map (fun image -> image.mediaType, image.bytes)

              let result raw =
                  JsonSerializer.Deserialize<ModelContextProtocol.Protocol.CallToolResult>(raw: string)
                  |> nonNull
                  |> McpToolAdapters.outcome prepareImage h.context "echo"

              let image = Convert.ToBase64String(png ())

              let response =
                  """{"content":[{"type":"text","text":"hello"},{"type":"image","mimeType":"image/png","data":"%s"},{"type":"audio","mimeType":"audio/wav","data":"YQ=="},{"type":"resource_link","name":"item","uri":"file:///item"}],"structuredContent":{"a":1}}"""
                  |> fun format -> format.Replace("%s", image)

              match result response with
              | Outcome.Returned [ Part.Text "hello"
                                   Part.Image(FileRef file, "image/png")
                                   Part.Text audio
                                   Part.Text link
                                   Part.Text structured ] ->
                  Expect.isTrue (File.Exists(Path.Combine(h.sessionDirectory, file))) "the image is saved"
                  Expect.stringContains audio "audio/wav" "audio is summarized"
                  Expect.stringContains link "file:///item" "the resource link is visible"
                  Expect.equal structured """{"a":1}""" "structured content follows content"
              | other -> failtestf "unexpected MCP outcome: %A" other

              let failed =
                  result """{"isError":true,"content":[{"type":"text","text":"bad"}],"structuredContent":{"a":1}}"""

              Expect.equal (failedText failed) "bad\n{\"a\":1}" "the remote error includes its structured detail"

              let oversized =
                  Convert.ToBase64String(Array.zeroCreate<byte> (20 * 1024 * 1024 + 1))

              let tooLarge =
                  result (
                      """{"content":[{"type":"image","mimeType":"image/png","data":"%s"}]}""".Replace("%s", oversized)
                  )

              Expect.stringContains (returnedText tooLarge) "20 MiB limit" "the decoded size is bounded"

              let unsupported =
                  result """{"content":[{"type":"image","mimeType":"image/png","data":"YQ=="}]}"""

              Expect.stringContains (returnedText unsupported) "could not be prepared" "invalid images become notes"
          }

      fileCase "a tool set without optional tools has the file tools and sandboxed shell"
      <| fun h ->
          task {
              let sandbox =
                  Sandbox.requireLinux (fun _ -> true) "/usr/bin" h.sessionDirectory
                  |> requireOk "workspace sandbox"

              let options =
                  { shell = sandbox
                    shellEnvironment = fun _ -> Set.empty, Set.empty
                    mcpEnvironment = ExecutionEnvironment.keepEnvironment Set.empty
                    fileRead = Composition.readFile
                    prepareImage = fun _ -> failwith "No MCP tools were mounted."
                    mcp = []
                    skillDirectories = [ Path.Combine(h.directory, "skills") ] }

              match! ToolSet.create options CancellationToken.None with
              | Error reason -> failtestf "tool set failed: %s" reason
              | Ok tools ->
                  use _ =
                      { new IDisposable with
                          member _.Dispose() =
                              (tools :> IAsyncDisposable).DisposeAsync().AsTask().Wait() }

                  Expect.equal
                      (tools.tools |> List.map _.spec.name)
                      [ "read"; "edit"; "write"; "shell" ]
                      "required tools"

                  Expect.equal
                      (tools.tools |> List.map _.kind)
                      [ ToolKind.Read; ToolKind.Edit; ToolKind.Edit; ToolKind.Shell ]
                      "required tool kinds"
          } ]

let private shellRun (h: Harness) (value: obj) cancellation =
    let sandbox = Sandbox.require h.sessionDirectory |> requireOk "workspace sandbox"

    (ShellTool.create sandbox (fun _ -> Set.empty, Set.empty) (ShellAccess.Workspace NetworkAccess.Offline)).run
        h.context
        (args value)
        cancellation

let private shellPassEnvironment =
    fileCase "shell pass_env changes live and restores values inside the sandbox" (fun h ->
        task {
            let data = Path.Combine(h.directory, "runtime")
            AgentDirectory.initialize data
            let path = Config.configurationPath data

            File.WriteAllText(
                path,
                """{"providers":{"configured":{"kind":"openai","key_env":"GALATEA_SHELL_TEST_ALLOWED"}}}"""
            )

            let configuration =
                ClientSettings.State(data, Config.load data |> requireOk "config")

            let! services = Composition.services data configuration CancellationToken.None
            let services = services |> requireOk "services"

            use _services =
                { new IAsyncDisposable with
                    member _.DisposeAsync() = ValueTask(services.close ()) }

            let shell = services.tools |> List.find (fun tool -> tool.spec.name = "shell")
            let allowed = "GALATEA_SHELL_TEST_ALLOWED"
            let hidden = "GALATEA_SHELL_TEST_HIDDEN"

            let previous =
                Environment.GetEnvironmentVariable allowed, Environment.GetEnvironmentVariable hidden

            let value = "fixture value with quotes ' \" and newline\nlast"
            let prefix = """test -z "${GALATEA_SHELL_TEST_HIDDEN+x}" && """
            let absent = prefix + """test -z "${GALATEA_SHELL_TEST_ALLOWED+x}" """

            try
                Environment.SetEnvironmentVariable(allowed, value)
                Environment.SetEnvironmentVariable(hidden, "filtered")
                let! before = run shell h {| command = absent |}
                Expect.stringContains (returnedText before) "Exit code: 0" "credentials are stripped by default"

                let initial = configuration.Get None |> requireOk "settings"

                configuration.Update(
                    initial.version,
                    [ Galatea.Protocol.ConfigurationSection.Shell(Some { pass_env = Some [ allowed ] }) ]
                )
                |> requireOk "shell update"
                |> ignore

                let! after = run shell h {| command = prefix + """printf '%s\n' "$GALATEA_SHELL_TEST_ALLOWED" """ |}

                Expect.equal
                    (returnedText after)
                    (value + "\nExit code: 0")
                    "same adapter passes the exact opted-in value"

                let view = configuration.Get None |> requireOk "settings with shell"

                let blocked: Galatea.Protocol.HookCommandDto =
                    { command = "printf 'live hook refused'; exit 2"
                      timeout_ms = None
                      matcher = Some "shell" }

                configuration.Update(
                    view.version,
                    [ Galatea.Protocol.ConfigurationSection.Hooks(
                          Some
                              { pre_tool_use = Some [ blocked ]
                                post_tool_use = None
                                stop = None }
                      ) ]
                )
                |> requireOk "hook update"
                |> ignore

                let! outcome = run shell h {| command = "true" |}
                Expect.equal outcome (Outcome.Denied "live hook refused") "same adapter evaluates the new hook"
            finally
                Environment.SetEnvironmentVariable(allowed, fst previous)
                Environment.SetEnvironmentVariable(hidden, snd previous)
        })

let private shellBoundary =
    testSequenced (
        fileCase "shell enforces network access, read-only child writes, and credential filtering" (fun h ->
            task {
                use listener = new TcpListener(IPAddress.Loopback, 0)
                listener.Start()
                let port = (listener.LocalEndpoint :?> IPEndPoint).Port
                let sandbox = Sandbox.require h.sessionDirectory |> requireOk "workspace sandbox"

                let regular =
                    ShellTool.create
                        sandbox
                        (fun _ -> set [ "CC" ], Set.empty)
                        (ShellAccess.Workspace NetworkAccess.Offline)

                let child =
                    ShellTool.create sandbox (fun _ -> set [ "CC" ], Set.empty) ShellAccess.ReadOnly

                let command = $"curl --silent --show-error --max-time 2 telnet://127.0.0.1:%d{port}"

                let initialCC = Environment.GetEnvironmentVariable "CC"
                let initialToken = Environment.GetEnvironmentVariable "GALATEA_TEST_API_TOKEN"

                try
                    Environment.SetEnvironmentVariable("CC", "configured-secret")
                    Environment.SetEnvironmentVariable("GALATEA_TEST_API_TOKEN", "common-secret")

                    let! offline =
                        run
                            regular
                            h
                            {| command =
                                """test -z "$CC" && test -z "$GALATEA_TEST_API_TOKEN" && test -n "$PATH" && printf built > local && """
                                + command |}

                    Expect.stringContains (returnedText offline) "Exit code: 7" "offline connection fails"

                    Expect.equal
                        (File.ReadAllText(Path.Combine(h.directory, "local")))
                        "built"
                        "offline workspace writes and base environment work"

                    let! denied =
                        run
                            child
                            h
                            {| command = "find . -name local; if touch unintended; then exit 90; fi; " + command |}

                    let output = returnedText denied
                    Expect.stringContains output "./local" "read-only shell can inspect the workspace"
                    Expect.stringContains output "Exit code: 7" "child has no network"
                    Expect.isFalse (File.Exists(Path.Combine(h.directory, "unintended"))) "kernel blocks child writes"

                    use local =
                        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                    let socketPath = Path.Combine(h.directory, "local.sock")
                    local.Bind(UnixDomainSocketEndPoint socketPath)
                    local.Listen 1

                    let! localConnection =
                        run
                            child
                            h
                            {| command =
                                $"curl --silent --show-error --max-time 2 --unix-socket '%s{socketPath}' http://localhost/" |}

                    Expect.stringContains
                        (returnedText localConnection)
                        "Exit code: 7"
                        "offline socket calls cannot reach a host service"

                    let! incompatible = run child h {| command = "true"; network = true |}
                    Expect.stringContains (failedText incompatible) "network" "child rejects the network argument"

                    let accepted = listener.AcceptTcpClientAsync()
                    let running = run regular h {| command = command; network = true |}
                    use! connection = accepted.WaitAsync(TimeSpan.FromSeconds 5.)
                    connection.Dispose()
                    let! online = running

                    Expect.stringContains
                        (returnedText online)
                        "Exit code: 0"
                        "explicit network access reaches the listener"
                finally
                    Environment.SetEnvironmentVariable("CC", initialCC)
                    Environment.SetEnvironmentVariable("GALATEA_TEST_API_TOKEN", initialToken)
            })
    )

let private shellTests =
    [ shellPassEnvironment
      fileCase "shell streams output to the task output as it arrives"
      <| fun h ->
          task {

              let pending =
                  shellRun h {| command = "echo first; sleep 3; echo second" |} CancellationToken.None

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

              let! outcome = shellRun h {| command = "pwd; echo err >&2; exit 3" |} CancellationToken.None

              let text = returnedText outcome
              Expect.stringContains text h.directory "the command runs in the working directory"
              Expect.stringContains text "err\n" "stderr is combined"
              Expect.isTrue (text.EndsWith("Exit code: 3", StringComparison.Ordinal)) "the exit code is reported"
          }

      fileCase "shell terminates a command at its timeout"
      <| fun h ->
          task {
              let elapsed = Stopwatch.StartNew()

              let! outcome =
                  shellRun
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

              let marker = Path.Combine(h.directory, "child.ready")
              let held = Path.Combine(h.directory, "child.lock")
              use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

              let command =
                  "flock -F "
                  + quote held
                  + """ /bin/sh -c 'touch "$1"; exec sleep 60' fixture """
                  + quote marker
                  + " & wait"

              let pending = shellRun h {| command = command |} cancellation.Token

              do! Fixtures.eventually 10. "the sandboxed background child starts" (fun () -> File.Exists marker)
              Expect.isFalse (Fixtures.lockReleased held) "the child holds the lock before cancellation"
              cancellation.Cancel()

              do!
                  Galatea.TestSupport.throwsTask<OperationCanceledException>
                      (fun () ->
                          task {
                              let! _ = pending.WaitAsync(TimeSpan.FromSeconds 15.)
                              return ()
                          })
                      "cancellation propagates after the process stops"

              do! Fixtures.eventually 5. "the background child releases its lock" (fun () -> Fixtures.lockReleased held)
          }

      testSequenced (
          fileCase "bubblewrap allows workspace and temporary writes and protects host paths"
          <| fun h ->
              task {
                  if not (OperatingSystem.IsLinux()) then
                      skiptest "This integration test requires bubblewrap on Linux."

                  let root = (Directory.GetParent h.directory |> nonNull).FullName
                  let outside = Path.Combine(root, "outside.txt")

                  let hooks =
                      Directory.CreateDirectory(Path.Combine(h.directory, ".git", "hooks")).FullName

                  let state = Path.Combine(h.directory, "state")
                  let data = Directory.CreateDirectory(Path.Combine(state, "galatea")).FullName
                  let hook = Path.Combine(hooks, "pre-commit")
                  let config = Path.Combine(data, "config.json")
                  let hostSocket = Path.Combine(data, "host.sock")

                  use host =
                      new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                  host.Bind(UnixDomainSocketEndPoint hostSocket)
                  host.Listen 1
                  let alias = Path.Combine(root, "linked-workdir")
                  Directory.CreateSymbolicLink(alias, h.directory) |> ignore
                  File.WriteAllText(outside, "outside")
                  File.WriteAllText(hook, "hook")
                  File.WriteAllText(config, "config")
                  let scratch = Directory.CreateTempSubdirectory("bwrap-")
                  let temp = scratch.FullName
                  let previous = Environment.GetEnvironmentVariable "TMPDIR"

                  try
                      Environment.SetEnvironmentVariable("TMPDIR", temp)
                      let sandbox = Sandbox.require data |> requireOk "workspace sandbox"

                      let shell =
                          ShellTool.create
                              sandbox
                              (fun _ -> Set.empty, Set.empty)
                              (ShellAccess.Workspace NetworkAccess.Offline)

                      Expect.equal shell.kind ToolKind.Shell "shell is always sandboxed"

                      let command =
                          [ "printf inside > inside.txt || exit 1"
                            """printf temp > "$TMPDIR/temp.txt" && test "$(cat "$TMPDIR/temp.txt")" = temp || exit 2"""
                            """printf 'temp:%s\n' "$TMPDIR" """
                            "if mv state moved-state; then exit 4; fi"
                            for path in [ outside; hook ] do
                                $"if printf changed > %s{quote path}; then exit 3; fi"
                            $"python3 - %s{quote config} %s{quote hostSocket} <<'PY'\n"
                            + """import ctypes
import errno
import os
import socket
import sys

assert not os.path.exists(sys.argv[1])
for operation in (lambda: open(sys.argv[1]), lambda: open(sys.argv[1], "w"),
                  lambda: socket.socket(socket.AF_UNIX).connect(sys.argv[2])):
    try:
        operation()
    except OSError as failure:
        assert failure.errno in (errno.ENOENT, errno.EROFS, errno.EACCES), failure
    else:
        raise AssertionError("the command reached Galatea data")

with socket.socket() as external:
    external.settimeout(1)
    assert external.connect_ex(("198.51.100.1", 80)) == errno.ENETUNREACH

for family, address in [(socket.AF_INET, ("127.0.0.1", 0)),
                        (socket.AF_UNIX, os.path.join(os.environ["TMPDIR"], "local.sock"))]:
    with socket.socket(family) as listener, socket.socket(family) as client:
        listener.settimeout(1)
        client.settimeout(1)
        listener.bind(address)
        listener.listen()
        client.connect(listener.getsockname())
        connection, _ = listener.accept()
        with connection:
            client.sendall(b"local")
            assert connection.recv(5) == b"local"

libc = ctypes.CDLL(None, use_errno=True)
assert libc.syscall(425, 1, ctypes.byref(ctypes.create_string_buffer(128))) == -1
assert ctypes.get_errno() == errno.EPERM
PY"""
                            "test $? -eq 0" ]
                          |> String.concat "\n"

                      let! outcome =
                          shell.run
                              { h.context with directory = alias }
                              (args
                                  {| command = command
                                     timeout_ms = 5000 |})
                              CancellationToken.None

                      let output = returnedText outcome
                      Expect.stringContains output "Exit code: 0" "only the authorized writes succeeded"

                      Expect.equal
                          (output.Split("Read-only file system").Length - 1)
                          2
                          "all protected writes report EROFS"

                      Expect.equal
                          (File.ReadAllText(Path.Combine(h.directory, "inside.txt")))
                          "inside"
                          "workspace write"

                      let tempPath =
                          output.Split('\n')
                          |> Array.find (fun line -> line.StartsWith("temp:", StringComparison.Ordinal))

                      Expect.isFalse
                          (Directory.Exists(tempPath.Substring 5))
                          "the private temporary directory is released"

                      Expect.equal (File.ReadAllText outside) "outside" "host file stays intact"
                      Expect.equal (File.ReadAllText hook) "hook" "hooks stay intact"
                      Expect.equal (File.ReadAllText config) "config" "application data stays intact"
                      let worktree = Directory.CreateDirectory(Path.Combine(root, "worktree")).FullName
                      File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: /example/worktree")

                      let! outcome =
                          shell.run
                              { h.context with directory = worktree }
                              (args {| command = "printf worktree > created.txt" |})
                              CancellationToken.None

                      Expect.stringContains (returnedText outcome) "Exit code: 0" "the .git file permits shell startup"
                      Expect.equal (File.ReadAllText(Path.Combine(worktree, "created.txt"))) "worktree" "worktree write"
                  finally
                      Environment.SetEnvironmentVariable("TMPDIR", previous)
                      scratch.Delete(true)
              }
      ) ]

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

      testCase "shell capture keeps its head, wrapped tail and exact omitted count"
      <| fun () ->
          let retained = StringBuilder()
          let capture = ShellCapture(10, fun chunk -> retained.Append(chunk) |> ignore)
          capture.Add "012"
          capture.Add "345678"
          Expect.equal capture.Text "012345678" "the whole output fits"
          capture.Add "9abcdefghijk"
          capture.Add "lm"

          Expect.equal
              capture.Text
              "01234\n[... 13 characters omitted; the task output file holds the full output ...]\nijklm"
              "a large chunk and subsequent wrap retain only the newest tail"

          Expect.equal (retained.ToString()) "0123456789abcdefghijklm" "every chunk reaches the output sink"

      testCase "shell outcomes report the exit, timeout, process failure, and capture loss"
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
              (failedText (ShellTool.outcome "x" ShellCaptureEnd.Complete (ShellEnd.TimedOut 500)))
              "its process tree was terminated"
              "a local timeout terminates the process tree"

          match ShellTool.outcome "x" (ShellCaptureEnd.Failed "broken") (ShellEnd.ProcessFailed "lost") with
          | Outcome.Unknown text ->
              Expect.stringContains text "[Output capture failed: broken]" "capture failure is noted"
              Expect.stringContains text "process failed: lost" "process failure is unknown"
          | other -> failtestf "unexpected outcome: %A" other

      testCase "shell background is an optional boolean and controls the inline wait"
      <| fun () ->
          let sandbox =
              Sandbox.requireLinux (fun _ -> true) "/usr/bin" (Path.GetTempPath())
              |> requireOk "fixture sandbox"

          let adapter =
              ShellTool.create sandbox (fun _ -> Set.empty, Set.empty) (ShellAccess.Workspace NetworkAccess.Offline)

          for arguments, background in
              [ """{"command":"ls"}""", false
                """{"command":"ls","background":false}""", false
                """{"command":"ls","background":true}""", true ] do
              let request =
                  ShellTool.parse (ShellAccess.Workspace NetworkAccess.Offline) arguments
                  |> Result.defaultWith failtest

              Expect.equal request.background background arguments

              let wait =
                  if background then
                      TimeSpan.Zero
                  else
                      TimeSpan.FromSeconds 3.

              Expect.equal (adapter.inlineWait arguments) wait "the wait follows the request"

          for value in [ "null"; "0"; JsonSerializer.Serialize "true"; "{}"; "[]" ] do
              let arguments = """{"command":"ls","background":""" + value + "}"

              Expect.equal
                  (ShellTool.parse (ShellAccess.Workspace NetworkAccess.Offline) arguments)
                  (Error "'background' must be a boolean.")
                  arguments

      testCase "argument parsers refuse invalid input as values"
      <| fun () ->
          Expect.isError
              (ShellTool.parse (ShellAccess.Workspace NetworkAccess.Offline) """{"command":"  "}""")
              "blank commands"

          Expect.isError
              (ShellTool.parse (ShellAccess.Workspace NetworkAccess.Offline) """{"command":"ls","timeout_ms":0}""")
              "timeouts start at 1"

          match ShellTool.parse (ShellAccess.Workspace NetworkAccess.Offline) """{"command":"ls"}""" with
          | Ok request -> Expect.isNone request.timeoutMs "without timeout_ms a command has no time bound"
          | Error reason -> failtest reason

          Expect.isError
              (ShellTool.parse (ShellAccess.Workspace NetworkAccess.Offline) """{"command":"ls","command":"pwd"}""")
              "duplicate members"

          Expect.isError (FileTools.parseEdit """{"path":"a","old_string":"x","new_string":"x"}""") "identical edits"
          Expect.isError (FileTools.parseEdit """{"path":"a","old_string":"","new_string":"x"}""") "empty old_string"
          Expect.isError (FileTools.parseRead """{"path":"a","offset":0}""") "offsets start at 1"
          Expect.isError (FileTools.parseRead """{"path":"a","offset":"2"}""") "wrong JSON types are refused"
          Expect.isError (FileTools.parseWrite """{"path":"a"}""") "content is required"

          match FileTools.parseRead """{"path":"a"}""" with
          | Ok request -> Expect.equal (request.offset, request.limit) (1, 2000) "read defaults"
          | Error reason -> failtest reason ]

let tests =
    testList
        "tool adapters"
        [ testList
              "unit"
              (propertyTests
               @ readTests
               @ editTests
               @ fileTrackingTests
               @ targetTests
               @ sandboxTests
               @ pathPermissionTests
               @ skillTests
               @ optionalToolTests)
          testList "integration" (fifoTests @ [ shellBoundary; socketDiscovery ] @ shellTests @ mountPolicyTests) ]
