module Galatea.App.ClientWorkspaceTests

open System
open System.IO
open System.Diagnostics
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private request (text: string) =
    use json = JsonDocument.Parse text in json.RootElement.Clone()

let private asText (value: JsonElement) =
    value.GetString()
    |> Option.ofObj
    |> Option.defaultWith (fun () -> failtest "Expected text")

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 262_144L
      maxPreviewUtf8Bytes = 4096L }

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-client-workspace-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            Directory.Delete(root, true)
    }

let private invoke store authority root raw =
    let body = request raw

    let decoded =
        JsonFixture.withRequestHead "workspace" [] body |> WorkspaceAction.decode

    decoded
    |> Result.bind (fun action ->
        ClientWorkspace.handle
            limits
            store
            authority
            root
            (fun _ _ -> Ok "host-issued-token")
            action
            Threading.CancellationToken.None)

    |> Result.map (fun reply ->
        let response = WorkspaceReply.toJson reply |> HostJson.serializeToElement

        Expect.isOk
            (WorkspaceResponse.decode (WorkspaceReply.operation reply) response)
            "backend emits a valid workspace response"

        response)

let private git = Galatea.GitFixture.run

let tests =
    testList
        "client workspace/integration"
        [ testSequenced (
              testCaseTask "Git cancellation covers output held after the command exits"
              <| fun () ->
                  task {
                      if OperatingSystem.IsWindows() then
                          skiptest "The fixture uses a Unix shell."

                      do!
                          temporary (fun root ->
                              task {
                                  let data = Path.Combine(root, "data")
                                  Directory.CreateDirectory data |> ignore
                                  use store = Store.openDirectory data |> ok
                                  let authority = HostFileAuthority.tryCreate root [ data ] |> ok
                                  let parentFile = Path.Combine(root, "parent")
                                  let childFile = Path.Combine(root, "child")
                                  let cli = Path.Combine(root, "git")

                                  let quote (text: string) =
                                      "'" + text.Replace("'", "'\"'\"'") + "'"

                                  File.WriteAllText(
                                      cli,
                                      "#!/bin/sh\nprintf '%s' $$ > "
                                      + quote parentFile
                                      + "\nsleep 30 &\nprintf '%s' $! > "
                                      + quote childFile
                                      + "\nprintf ok\nexit 0\n"
                                  )

                                  File.SetUnixFileMode(
                                      cli,
                                      UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                                  )

                                  let previousPath = Environment.GetEnvironmentVariable "PATH"

                                  Environment.SetEnvironmentVariable(
                                      "PATH",
                                      root + string Path.PathSeparator + previousPath
                                  )

                                  use cancellation = new CancellationTokenSource()

                                  let alive pid =
                                      try
                                          use child = Process.GetProcessById pid
                                          not child.HasExited
                                      with :? ArgumentException ->
                                          false

                                  let pending =
                                      Task.Run(fun () ->
                                          ClientWorkspace.handle
                                              limits
                                              store
                                              authority
                                              root
                                              (fun _ _ -> Ok "unused")
                                              (WorkspaceAction.GitStatus(".", None, 64))
                                              cancellation.Token)

                                  return!
                                      (Galatea.TestSupport.withAsyncCleanup
                                          (fun () ->
                                              task {
                                                  let! awaited1 =
                                                      Galatea.TestSupport.TestWait.Until(
                                                          (fun () ->
                                                              File.Exists parentFile
                                                              && File.Exists childFile
                                                              && (Int32.TryParse(File.ReadAllText parentFile) |> fst)
                                                              && (Int32.TryParse(File.ReadAllText childFile) |> fst)
                                                              && not (alive (int (File.ReadAllText parentFile)))),
                                                          TimeSpan.FromSeconds 5.
                                                      )

                                                  Expect.isTrue
                                                      (awaited1)
                                                      "the command exits while its child retains output"

                                                  Expect.isFalse pending.IsCompleted "output is still pending"
                                                  cancellation.Cancel()

                                                  do!
                                                      (Galatea.TestSupport.throwsTask<OperationCanceledException>
                                                          (fun () ->
                                                              task {
                                                                  let! _ = pending.WaitAsync(TimeSpan.FromSeconds 2.)

                                                                  return ()
                                                              })
                                                          "cancellation also interrupts output capture")
                                              })
                                          (fun () ->
                                              task {
                                                  Environment.SetEnvironmentVariable("PATH", previousPath)
                                                  cancellation.Cancel()

                                                  if File.Exists childFile then
                                                      let parsed, pid = Int32.TryParse(File.ReadAllText childFile)

                                                      if parsed && alive pid then
                                                          use child = Process.GetProcessById pid
                                                          child.Kill true

                                                  try
                                                      let! _ = pending.WaitAsync(TimeSpan.FromSeconds 5.)
                                                      return ()
                                                  with :? OperationCanceledException ->
                                                      return ()
                                              }))
                              }

                          )

                  }
          )

          testCaseTask "list, search and preview obey authority and expose limits"
          <| fun () ->
              task {
                  do!
                      temporary (fun root ->
                          task {
                              let data = Path.Combine(root, "data")
                              Directory.CreateDirectory data |> ignore
                              let path = Path.Combine(root, "one.txt")
                              File.WriteAllText(path, "first line\nsecond line")

                              let outside =
                                  Path.Combine(Path.GetTempPath(), "galatea-outside-" + Guid.NewGuid().ToString("N"))

                              File.WriteAllText(outside, "secret")

                              try
                                  use store = Store.openDirectory data |> ok
                                  let authority = HostFileAuthority.tryCreate root [ data ] |> ok
                                  let listed = invoke store authority root """{"operation":"list"}""" |> ok

                                  Expect.isTrue
                                      (listed.GetProperty("items").EnumerateArray()
                                       |> Seq.exists (fun item -> item.GetProperty("name").GetString() = "one.txt"))
                                      "lists file"

                                  Expect.isFalse
                                      (listed.GetProperty("items").EnumerateArray()
                                       |> Seq.exists (fun item -> item.GetProperty("name").GetString() = "data"))
                                      "excludes data"

                                  let preview =
                                      invoke
                                          store
                                          authority
                                          root
                                          """{"operation":"preview","path":"one.txt","maximum_bytes":5}"""
                                      |> ok

                                  Expect.equal (preview.GetProperty("text").GetString()) "first" "bounded preview"

                                  Expect.isFalse
                                      (preview.GetProperty("complete").GetBoolean())
                                      "reports incomplete preview"

                                  let search =
                                      invoke
                                          store
                                          authority
                                          root
                                          """{"operation":"search","query":"one","mode":"paths"}"""
                                      |> ok

                                  Expect.isTrue (search.GetProperty("hits").GetArrayLength() > 0) "path search"

                                  return
                                      Expect.isError
                                          (invoke
                                              store
                                              authority
                                              root
                                              (JsonSerializer.Serialize
                                                  {| operation = "preview"
                                                     path = outside |}))
                                          "outside path refused"
                              finally
                                  File.Delete outside
                          })

              }
          testCaseTask "directory cursor pages consistently and refuses stale pages"
          <| fun () ->
              task {
                  do!
                      temporary (fun root ->
                          task {
                              let data = Path.Combine(root, "data")
                              Directory.CreateDirectory data |> ignore
                              File.WriteAllText(Path.Combine(root, "a.txt"), "a")
                              File.WriteAllText(Path.Combine(root, "b.txt"), "b")
                              use store = Store.openDirectory data |> ok
                              let authority = HostFileAuthority.tryCreate root [ data ] |> ok

                              let first =
                                  invoke store authority root """{"operation":"list","page_size":1}""" |> ok

                              Expect.equal (first.GetProperty("items").GetArrayLength()) 1 "one item per page"
                              let cursor = first.GetProperty("cursor") |> asText

                              for raw in [ "null"; "[]"; "{}"; """{"path":false}""" ] do
                                  let malformed = Utf8.encode raw |> Convert.ToBase64String

                                  let request =
                                      JsonSerializer.Serialize
                                          {| operation = "list"
                                             cursor = malformed |}

                                  Expect.isError
                                      (invoke store authority root request)
                                      "malformed cursor is a request error"

                              let next =
                                  JsonSerializer.Serialize
                                      {| operation = "list"
                                         page_size = 1
                                         cursor = cursor |}

                              let second = invoke store authority root next |> ok
                              Expect.equal (second.GetProperty("items").GetArrayLength()) 1 "next page"
                              File.WriteAllText(Path.Combine(root, "c.txt"), "c")

                              return
                                  Expect.isError
                                      (invoke store authority root next)
                                      "changed directory refuses stale cursor"
                          })

              }
          testCaseTask "preview aligns UTF-8 pages and captures their exact byte ranges"
          <| fun () ->
              task {
                  do!
                      temporary (fun root ->
                          task {
                              let data = Path.Combine(root, "data")
                              use store = Store.openDirectory data |> ok
                              let authority = HostFileAuthority.tryCreate root [ data ] |> ok
                              let text = String.replicate 4000 "é猫🙂"
                              let bytes = Text.Encoding.UTF8.GetBytes text
                              File.WriteAllBytes(Path.Combine(root, "unicode.txt"), bytes)

                              let preview offset maximum =
                                  invoke
                                      store
                                      authority
                                      root
                                      (JsonSerializer.Serialize
                                          {| operation = "preview"
                                             path = "unicode.txt"
                                             offset = offset
                                             maximum_bytes = maximum |})

                              let verify (page: JsonElement) =
                                  let start = page.GetProperty("range_start").GetInt64()
                                  let ending = page.GetProperty("range_end").GetInt64()
                                  let pageBytes = bytes[int start .. int ending - 1]

                                  Expect.equal
                                      (page.GetProperty("text").GetString())
                                      (Text.Encoding.UTF8.GetString pageBytes)
                                      "text matches the returned range"

                                  Expect.equal
                                      (page.GetProperty("source_version").GetString())
                                      (ContentDigest.compute pageBytes |> ContentDigest.toText)
                                      "digest describes the same range"

                                  Expect.equal
                                      (page.GetProperty("media_type").GetString())
                                      "text/plain; charset=utf-8"
                                      "UTF-8 stays text"

                                  start, ending

                              let mutable offset = 0L
                              let combined = Text.StringBuilder()

                              while offset < int64 bytes.Length do
                                  let page = preview offset 8192 |> ok
                                  let start, ending = verify page
                                  Expect.equal start offset "forward pages are contiguous"
                                  Expect.isGreaterThan ending offset "each page advances"
                                  combined.Append(page.GetProperty("text").GetString()) |> ignore

                                  if start > 0L then
                                      let previous = preview (max 0L (start - 8192L)) 8192 |> ok
                                      let _, previousEnd = verify previous
                                      Expect.equal previousEnd start "backward preview ends at this page's start"

                                  offset <- ending

                              Expect.equal (combined.ToString()) text "paging preserves every character"
                              let first = preview 0L 8192 |> ok

                              let captured =
                                  invoke
                                      store
                                      authority
                                      root
                                      (JsonSerializer.Serialize
                                          {| operation = "capture"
                                             path = "unicode.txt"
                                             offset = 0L
                                             maximum_bytes = first.GetProperty("range_end").GetInt64()
                                             expected_version = first.GetProperty("source_version").GetString() |})
                                  |> ok

                              Expect.equal
                                  (captured.GetProperty("digest").GetString())
                                  (first.GetProperty("source_version").GetString())
                                  "capture retains the previewed bytes"

                              let middle = preview 1L 8192 |> ok
                              let start, _ = verify middle
                              Expect.equal start 2L "byte seek advances to the next character boundary"
                              Expect.isError (preview 0L 1) "a page must hold a complete character"
                              File.WriteAllBytes(Path.Combine(root, "unicode.txt"), [| byte 'a'; 0xFFuy |])
                              let invalid = preview 0L 8192 |> ok

                              Expect.isFalse
                                  (fst (invalid.TryGetProperty "text"))
                                  "invalid bytes remain unavailable as text"

                              File.WriteAllBytes(Path.Combine(root, "unicode.txt"), [| byte 'a'; 0xE7uy |])
                              let incomplete = preview 0L 8192 |> ok

                              return
                                  Expect.isFalse
                                      (fst (incomplete.TryGetProperty "text"))
                                      "incomplete UTF-8 at EOF is not hidden"
                          })

              }
          testCaseTask "preview line uses UTF-8 byte offsets and a bounded direct scan"
          <| fun () ->
              task {
                  do!
                      temporary (fun root ->
                          task {
                              let data = Path.Combine(root, "data")
                              Directory.CreateDirectory data |> ignore
                              File.WriteAllText(Path.Combine(root, "unicode.txt"), "猫🙂\nsecond\nthird")
                              use store = Store.openDirectory data |> ok
                              let authority = HostFileAuthority.tryCreate root [ data ] |> ok

                              let second =
                                  invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"preview","path":"unicode.txt","line":2,"maximum_bytes":6}"""
                                  |> ok

                              Expect.equal
                                  (second.GetProperty("range_start").GetInt64())
                                  8L
                                  "line starts after exact UTF-8 bytes"

                              Expect.equal (second.GetProperty("line_start").GetInt32()) 2 "line number reported"
                              Expect.equal (second.GetProperty("text").GetString()) "second" "selected line previewed"

                              let third =
                                  invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"preview","path":"unicode.txt","line":3}"""
                                  |> ok

                              Expect.equal (third.GetProperty("range_start").GetInt64()) 15L "next line byte position"

                              match
                                  invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"preview","path":"unicode.txt","line":4}"""
                              with
                              | Error problem ->
                                  Expect.stringContains problem "end of the file" "line past EOF is explicit"
                              | Ok _ -> failtest "Line past EOF unexpectedly succeeded"

                              Expect.isError
                                  (invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"preview","path":"unicode.txt","line":0}""")
                                  "zero line rejected"

                              Expect.isError
                                  (invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"preview","path":"unicode.txt","line":2,"offset":0}""")
                                  "ambiguous position rejected"

                              let byOffset =
                                  invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"preview","path":"unicode.txt","offset":8}"""
                                  |> ok

                              Expect.isFalse
                                  (fst (byOffset.TryGetProperty "line_start"))
                                  "byte offset does not invent a line number"

                              let oversized = Path.Combine(root, "large.txt")

                              do
                                  use large = new FileStream(oversized, FileMode.CreateNew, FileAccess.Write)
                                  large.SetLength(16_777_217L)
                                  large.Flush(true)

                              match
                                  invoke store authority root """{"operation":"preview","path":"large.txt","line":2}"""
                              with
                              | Error problem ->
                                  return Expect.stringContains problem "16 MiB" "bounded scan failure is explicit"
                              | Ok _ -> return failtest "Line beyond scan limit unexpectedly succeeded"
                          })

              }
          testCaseTask "capture replies bind retained bytes before returning and preserve issuance refusals"
          <| fun () ->
              task {
                  do!
                      temporary (fun root ->
                          task {
                              let data = Path.Combine(root, "data")
                              use store = Store.openDirectory data |> ok
                              let authority = HostFileAuthority.tryCreate root [ data ] |> ok
                              let path = Path.Combine(root, "note.txt")
                              File.WriteAllText(path, "retained bytes")

                              let source =
                                  { kind = CaptureKind.Text
                                    id = "selection"
                                    version = None
                                    path = None
                                    baseVersion = None
                                    target = None
                                    rangeStart = None
                                    rangeEnd = None }

                              let run issue action =
                                  ClientWorkspace.handle
                                      limits
                                      store
                                      authority
                                      root
                                      issue
                                      action
                                      Threading.CancellationToken.None

                              for action in
                                  [ WorkspaceAction.CaptureFile(path, 0L, None, None)
                                    WorkspaceAction.CaptureText("retained bytes", source) ] do
                                  let reply =
                                      run
                                          (fun digest byteLength ->
                                              let reference =
                                                  store.ContentReference(ContentDigest.tryParse digest |> ok)
                                                  |> ok
                                                  |> Option.get

                                              Expect.equal
                                                  (ExactContentRef.byteLength reference)
                                                  byteLength
                                                  "bytes exist before issuance"

                                              store.IssueCapture(None, root, digest, byteLength))
                                          action
                                      |> ok

                                  match reply with
                                  | WorkspaceReply.Capture captured ->
                                      Expect.equal
                                          (store.RedeemCaptures(None, root, [ captured.token ]))
                                          (Ok [ captured.digest ])
                                          "returned token binds the retained bytes"

                                      Expect.isError
                                          (store.RedeemCaptures(None, data, [ captured.token ]))
                                          "token remains bound to the selected directory"

                                      Expect.isOk
                                          (WorkspaceResponse.decode
                                              WorkspaceOperation.Capture
                                              (WorkspaceReply.toJson reply |> HostJson.serializeToElement))
                                          "reply is complete without token replacement"
                                  | _ -> failtest "Expected capture reply"

                                  Expect.equal
                                      (run (fun _ _ -> Error "issuance refused") action)
                                      (Error "issuance refused")
                                      "issuance refusal produces no capture reply"

                              let unexpectedIssue _ _ =
                                  failtest "Rejected captures must not issue a token"

                              Expect.isError
                                  (run unexpectedIssue (WorkspaceAction.CaptureText("", source)))
                                  "empty selection is refused before issuance"

                              return
                                  Expect.isError
                                      (run unexpectedIssue (WorkspaceAction.CaptureFile(path, 0L, None, Some "stale")))
                                      "stale file is refused before issuance"
                          })

              }
          testCaseTask "capture is immutable and user mkdir follows host boundaries"
          <| fun () ->
              task {
                  do!
                      temporary (fun root ->
                          task {
                              let data = Path.Combine(root, "data")
                              Directory.CreateDirectory data |> ignore
                              use store = Store.openDirectory data |> ok
                              let authority = HostFileAuthority.tryCreate root [ data ] |> ok

                              Expect.isError
                                  (invoke store authority root """{"operation":"mkdir","path":"data/blocked"}""")
                                  "host exclusions protect application data"

                              Expect.isFalse
                                  (Directory.Exists(Path.Combine(data, "blocked")))
                                  "refusal has no filesystem effect"

                              invoke store authority root """{"operation":"mkdir","path":"parent/child"}"""
                              |> ok
                              |> ignore

                              Expect.isTrue
                                  (Directory.Exists(Path.Combine(root, "parent", "child")))
                                  "user can create directories within the host boundary"

                              let path = Path.Combine(root, "note.txt")
                              File.WriteAllText(path, "original")

                              let captured =
                                  invoke store authority root """{"operation":"capture","path":"note.txt"}"""
                                  |> ok

                              let digest = captured.GetProperty("digest") |> asText

                              Expect.equal
                                  (captured.GetProperty("preview") |> asText)
                                  "original"
                                  "captured file preview comes from retained bytes"

                              Expect.isFalse
                                  (captured.GetProperty("preview_truncated").GetBoolean())
                                  "short preview complete"

                              File.WriteAllText(path, "changed")
                              let body = Content.text limits "use reference" |> ok
                              let content = ClientWorkspace.attachCaptured limits store body [ digest ] |> ok
                              let reference = AgentContent.references content |> List.exactlyOne

                              Expect.equal
                                  (store.ReadContent(reference, 0L, 100, 100) |> ok |> Utf8.decode)
                                  "original"
                                  "retained bytes"

                              let created =
                                  invoke store authority root """{"operation":"mkdir","path":"new"}""" |> ok

                              Expect.isTrue (created.GetProperty("created").GetBoolean()) "created once"

                              let repeated =
                                  invoke store authority root """{"operation":"mkdir","path":"new"}""" |> ok

                              Expect.isFalse
                                  (repeated.GetProperty("created").GetBoolean())
                                  "idempotent directory state"

                              File.WriteAllBytes(Path.Combine(root, "binary.dat"), [| 0xffuy; 0x00uy |])

                              let binary =
                                  invoke store authority root """{"operation":"capture","path":"binary.dat"}"""
                                  |> ok

                              Expect.isFalse
                                  (fst (binary.TryGetProperty "preview"))
                                  "binary capture has no fabricated text"

                              return
                                  Expect.isTrue
                                      (binary.GetProperty("preview_unavailable").GetBoolean())
                                      "binary preview absence is explicit"
                          })

              }
          testCaseTask "selected diff text retains exact bytes and source metadata"
          <| fun () ->
              task {
                  do!
                      temporary (fun root ->
                          task {
                              let data = Path.Combine(root, "data")
                              Directory.CreateDirectory data |> ignore
                              use store = Store.openDirectory data |> ok
                              let authority = HostFileAuthority.tryCreate root [ data ] |> ok
                              let selected = "+one\n-two\n"

                              let capture =
                                  JsonSerializer.Serialize
                                      {| operation = "capture"
                                         text = selected
                                         source =
                                          {| kind = "diff"
                                             id = "call-1"
                                             version = "diff-v1"
                                             ``base`` = "HEAD"
                                             target = "working-tree" |} |}
                                  |> invoke store authority root
                                  |> ok

                              Expect.equal
                                  (capture.GetProperty("source_version") |> asText)
                                  "diff-v1"
                                  "source version retained"

                              Expect.isFalse
                                  (capture.GetProperty("source_verified").GetBoolean())
                                  "client supplied provenance is labelled"

                              Expect.equal
                                  (capture.GetProperty("preview") |> asText)
                                  selected
                                  "text snapshot previews exact retained bytes"

                              let digest = capture.GetProperty("digest") |> asText
                              let body = Content.text limits "review" |> ok
                              let content = ClientWorkspace.attachCaptured limits store body [ digest ] |> ok
                              let reference = AgentContent.references content |> List.exactlyOne

                              Expect.equal
                                  (store.ReadContent(reference, 0L, 100, 100) |> ok |> Utf8.decode)
                                  selected
                                  "exact selected bytes"

                              let log =
                                  invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"capture","text":"log excerpt","source":{"kind":"log","id":"observation-1"}}"""
                                  |> ok

                              Expect.isFalse
                                  (fst (log.TryGetProperty "source_version"))
                                  "missing source version stays absent"

                              Expect.isError
                                  (invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"capture","text":"x","source":{"kind":"diff","id":"one","version":"v"}}""")
                                  "diff requires both comparison sides"

                              let invalidSource =
                                  { kind = CaptureKind.Diff
                                    id = "one"
                                    version = Some "v"
                                    path = None
                                    baseVersion = None
                                    target = None
                                    rangeStart = None
                                    rangeEnd = None }

                              Expect.isError
                                  (ClientWorkspace.handle
                                      limits
                                      store
                                      authority
                                      root
                                      (fun _ _ -> failtest "Invalid provenance must not issue a token")
                                      (WorkspaceAction.CaptureText("x", invalidSource))
                                      Threading.CancellationToken.None)
                                  "direct typed calls enforce the same provenance contract"

                              let longText = String.replicate 1366 "猫"

                              let longRequest =
                                  JsonSerializer.Serialize
                                      {| operation = "capture"
                                         text = longText
                                         source = {| kind = "text"; id = "long" |} |}

                              let bounded = invoke store authority root longRequest |> ok
                              let preview = bounded.GetProperty("preview") |> asText

                              Expect.isTrue
                                  (bounded.GetProperty("preview_truncated").GetBoolean())
                                  "long preview flags truncation"

                              Expect.isTrue
                                  (Text.Encoding.UTF8.GetByteCount preview <= 4096)
                                  "preview including marker stays bounded"

                              return Expect.stringEnds preview "…" "truncation marker is visible"
                          })

              }
          testCaseTask "Git workspace queries cannot execute repository filters or submodule monitors"
          <| fun () ->
              task {
                  if OperatingSystem.IsWindows() then
                      skiptest "Unix executable hook fixture"

                  do!
                      temporary (fun root ->
                          task {
                              git root [ "init"; "-q" ]
                              git root [ "config"; "user.email"; "test@example.invalid" ]
                              git root [ "config"; "user.name"; "Test" ]
                              File.WriteAllText(Path.Combine(root, "tracked.txt"), "before\n")
                              git root [ "add"; "tracked.txt" ]
                              git root [ "commit"; "-qm"; "base" ]
                              let nested = Path.Combine(root, "nested")
                              Directory.CreateDirectory nested |> ignore
                              git nested [ "init"; "-q" ]
                              git nested [ "config"; "user.email"; "test@example.invalid" ]
                              git nested [ "config"; "user.name"; "Test" ]
                              File.WriteAllText(Path.Combine(nested, "child.txt"), "child\n")
                              git nested [ "add"; "child.txt" ]
                              git nested [ "commit"; "-qm"; "child" ]
                              git root [ "add"; "nested" ]

                              File.WriteAllText(
                                  Path.Combine(root, ".gitmodules"),
                                  "[submodule \"nested\"]\npath = nested\nurl = ./nested\nignore = none\n"
                              )

                              let marker = Path.Combine(root, "executed")

                              let script name output =
                                  let path = Path.Combine(root, name)

                                  File.WriteAllText(
                                      path,
                                      "#!/bin/sh\nprintf executed >> '" + marker + "'\n" + output + "\n"
                                  )

                                  File.SetUnixFileMode(
                                      path,
                                      UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                                  )

                                  path

                              let monitor = script "monitor.sh" "printf 'token\\0'"
                              let filter = script "filter.sh" "cat"
                              git root [ "config"; "core.fsmonitor"; monitor ]
                              git nested [ "config"; "core.fsmonitor"; monitor ]
                              git root [ "config"; "filter.fixture.clean"; filter ]
                              File.WriteAllText(Path.Combine(root, ".gitattributes"), "tracked.txt filter=fixture\n")
                              File.WriteAllText(Path.Combine(root, "tracked.txt"), "after\n")
                              use store = Store.openDirectory (Path.Combine(root, "data")) |> ok
                              let authority = HostFileAuthority.tryCreate root [ store.Directory ] |> ok
                              invoke store authority root """{"operation":"git_status"}""" |> ok |> ignore

                              let diff =
                                  invoke store authority root """{"operation":"git_diff","path":"tracked.txt"}"""
                                  |> ok

                              Expect.stringContains
                                  (diff.GetProperty("diff") |> asText)
                                  "+after"
                                  "diff still compares working tree bytes"

                              return
                                  Expect.isFalse
                                      (File.Exists marker)
                                      "read-only queries never execute repository or submodule programs"
                          })

              }
          testCaseTask "Git views preserve linked worktrees split indexes and object formats"
          <| fun () ->
              task {
                  for layout in [ "worktree"; "split"; "sha256" ] do
                      do!
                          temporary (fun root ->
                              task {
                                  let repository = Path.Combine(root, "repository")
                                  Directory.CreateDirectory repository |> ignore

                                  git
                                      repository
                                      [ "init"
                                        "-q"
                                        "--object-format=" + (if layout = "sha256" then "sha256" else "sha1") ]

                                  git repository [ "config"; "user.email"; "test@example.invalid" ]
                                  git repository [ "config"; "user.name"; "Test" ]
                                  File.WriteAllText(Path.Combine(repository, "tracked.txt"), "before\n")
                                  git repository [ "add"; "tracked.txt" ]
                                  git repository [ "commit"; "-qm"; "base" ]

                                  let working =
                                      if layout = "worktree" then
                                          let path = Path.Combine(root, "worktree")
                                          git repository [ "worktree"; "add"; "--quiet"; "--detach"; path ]
                                          path
                                      else
                                          repository

                                  if layout = "split" then
                                      git working [ "update-index"; "--split-index" ]

                                  File.WriteAllText(
                                      Path.Combine(repository, ".git", "info", "exclude"),
                                      "local-ignored\n"
                                  )

                                  let globalIgnore = Path.Combine(root, "global-ignore")
                                  File.WriteAllText(globalIgnore, "global-ignored\n")
                                  git working [ "config"; "core.excludesFile"; globalIgnore ]
                                  File.WriteAllText(Path.Combine(working, "tracked.txt"), "after\n")
                                  File.WriteAllText(Path.Combine(working, "local-ignored"), "ignored")
                                  File.WriteAllText(Path.Combine(working, "global-ignored"), "ignored")
                                  use store = Store.openDirectory (Path.Combine(root, "data")) |> ok
                                  let authority = HostFileAuthority.tryCreate root [ store.Directory ] |> ok
                                  let status = invoke store authority working """{"operation":"git_status"}""" |> ok

                                  Expect.equal
                                      (status.GetProperty("total_entries").GetInt32())
                                      1
                                      "status retains common and global ignore rules"

                                  let diff =
                                      invoke
                                          store
                                          authority
                                          working
                                          """{"operation":"git_diff","path":"tracked.txt"}"""
                                      |> ok

                                  return
                                      Expect.stringContains
                                          (diff.GetProperty("diff") |> asText)
                                          "+after"
                                          "index and HEAD are from the selected worktree"
                              })

              }
          testCaseTask "oversized Git output reports its limit instead of a timeout"
          <| fun () ->
              task {
                  do!
                      temporary (fun root ->
                          task {
                              git root [ "init"; "-q" ]
                              git root [ "config"; "user.email"; "test@example.invalid" ]
                              git root [ "config"; "user.name"; "Test" ]
                              File.WriteAllText(Path.Combine(root, "large.txt"), "before\n")
                              git root [ "add"; "large.txt" ]
                              git root [ "commit"; "-qm"; "base" ]

                              File.WriteAllText(
                                  Path.Combine(root, "large.txt"),
                                  String.replicate 70_000 "changed line text\n"
                              )

                              let data = Path.Combine(root, "data")
                              Directory.CreateDirectory data |> ignore
                              use store = Store.openDirectory data |> ok
                              let authority = HostFileAuthority.tryCreate root [ data ] |> ok
                              let started = Diagnostics.Stopwatch.StartNew()

                              match invoke store authority root """{"operation":"git_diff","path":"large.txt"}""" with
                              | Ok _ -> failtest "a diff over the output limit was returned"
                              | Error error ->
                                  Expect.stringContains (string error) "exceeds 1 MiB" "the actual limit is reported"

                              return
                                  Expect.isLessThan
                                      started.Elapsed
                                      (TimeSpan.FromSeconds 4.)
                                      "Git stops without waiting for the timeout"
                          })

              }
          testCaseTask "Git reports unstaged and staged changes with explicit comparison"
          <| fun () ->
              task {
                  do!
                      temporary (fun root ->
                          task {
                              git root [ "init"; "-q" ]
                              git root [ "config"; "user.email"; "test@example.invalid" ]
                              git root [ "config"; "user.name"; "Test" ]
                              File.WriteAllText(Path.Combine(root, "tracked.txt"), "before\n")
                              git root [ "add"; "tracked.txt" ]
                              git root [ "commit"; "-qm"; "base" ]
                              File.WriteAllText(Path.Combine(root, "tracked.txt"), "after\n")
                              let data = Path.Combine(root, "data")
                              Directory.CreateDirectory data |> ignore
                              use store = Store.openDirectory data |> ok
                              let authority = HostFileAuthority.tryCreate root [ data ] |> ok
                              let status = invoke store authority root """{"operation":"git_status"}""" |> ok

                              Expect.isTrue
                                  (status.GetProperty("entries").EnumerateArray()
                                   |> Seq.exists (fun entry ->
                                       (entry.GetProperty("path") |> asText).Contains("tracked.txt")))
                                  "modified file listed"

                              let listed = invoke store authority root """{"operation":"list"}""" |> ok

                              let tracked =
                                  listed.GetProperty("items").EnumerateArray()
                                  |> Seq.find (fun entry -> entry.GetProperty("name") |> asText = "tracked.txt")

                              Expect.isTrue
                                  (tracked.GetProperty("git").GetProperty("unstaged").GetBoolean())
                                  "file item has Git status"

                              let unstaged =
                                  invoke store authority root """{"operation":"git_diff","path":"tracked.txt"}"""
                                  |> ok

                              Expect.equal
                                  (unstaged.GetProperty("comparison").GetString())
                                  "index to working tree"
                                  "comparison named"

                              Expect.stringContains (unstaged.GetProperty("diff") |> asText) "+after" "unstaged diff"
                              git root [ "add"; "tracked.txt" ]

                              let staged =
                                  invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"git_diff","path":"tracked.txt","staged":true}"""
                                  |> ok

                              Expect.equal
                                  (staged.GetProperty("comparison").GetString())
                                  "HEAD to index"
                                  "staged comparison named"

                              Expect.stringContains (staged.GetProperty("diff") |> asText) "+after" "staged diff"
                              File.WriteAllText(Path.Combine(root, "new.txt"), "untracked\n")

                              let untracked =
                                  invoke store authority root """{"operation":"git_diff","path":"new.txt"}"""
                                  |> ok

                              Expect.equal
                                  (untracked.GetProperty("comparison").GetString())
                                  "empty to working tree"
                                  "untracked comparison named"

                              Expect.stringContains
                                  (untracked.GetProperty("diff") |> asText)
                                  "+untracked"
                                  "untracked diff"

                              File.WriteAllText(Path.Combine(root, ".gitignore"), "hidden.txt\n")
                              File.WriteAllText(Path.Combine(root, "hidden.txt"), "ignored")
                              let hidden = invoke store authority root """{"operation":"list"}""" |> ok

                              Expect.isFalse
                                  (hidden.GetProperty("items").EnumerateArray()
                                   |> Seq.exists (fun entry -> entry.GetProperty("name") |> asText = "hidden.txt"))
                                  "ignored file hidden by default"

                              let shown =
                                  invoke store authority root """{"operation":"list","show_ignored":true}""" |> ok

                              return
                                  Expect.isTrue
                                      (shown.GetProperty("items").EnumerateArray()
                                       |> Seq.exists (fun entry -> entry.GetProperty("name") |> asText = "hidden.txt"))
                                      "ignored file available explicitly"
                          })

              }
          testCaseTask "Git status and diff pages are bounded and reject stale continuations"
          <| fun () ->
              task {
                  do!
                      temporary (fun root ->
                          task {
                              git root [ "init"; "-q" ]
                              git root [ "config"; "user.email"; "test@example.invalid" ]
                              git root [ "config"; "user.name"; "Test" ]
                              let tracked = Path.Combine(root, "tracked.txt")
                              File.WriteAllText(tracked, "before\n")
                              git root [ "add"; "tracked.txt" ]
                              git root [ "commit"; "-qm"; "base" ]
                              let data = Path.Combine(root, "data")
                              Directory.CreateDirectory data |> ignore
                              use store = Store.openDirectory data |> ok
                              let authority = HostFileAuthority.tryCreate root [ data ] |> ok
                              let clean = invoke store authority root """{"operation":"git_status"}""" |> ok

                              Expect.equal
                                  (clean.GetProperty("entries").GetArrayLength())
                                  0
                                  "clean repository has an empty page"

                              Expect.isTrue
                                  (clean.GetProperty("complete").GetBoolean())
                                  "clean status page is complete"

                              File.WriteAllText(tracked, String.replicate 6000 "猫 changed\n")
                              File.WriteAllText(Path.Combine(root, "another.txt"), "untracked")

                              let first =
                                  invoke store authority root """{"operation":"git_status","page_size":1}""" |> ok

                              Expect.equal
                                  (first.GetProperty("entries").GetArrayLength())
                                  1
                                  "status page size respected"

                              Expect.isFalse
                                  (first.GetProperty("complete").GetBoolean())
                                  "more status entries reported"

                              Expect.isTrue
                                  ((JsonSerializer.SerializeToUtf8Bytes first).Length < 1_048_576)
                                  "status response fits line envelope"

                              let cursor = first.GetProperty("cursor") |> asText

                              for raw in [ "null"; "[]"; "{}"; """{"directory":false}""" ] do
                                  let malformed = Utf8.encode raw |> Convert.ToBase64String

                                  let request =
                                      JsonSerializer.Serialize
                                          {| operation = "git_status"
                                             cursor = malformed |}

                                  Expect.isError
                                      (invoke store authority root request)
                                      "malformed cursor is a request error"

                              let nextRequest =
                                  JsonSerializer.Serialize
                                      {| operation = "git_status"
                                         page_size = 1
                                         cursor = cursor |}

                              let second = invoke store authority root nextRequest |> ok

                              Expect.equal
                                  (second.GetProperty("entries").GetArrayLength())
                                  1
                                  "second status page available"

                              File.WriteAllText(Path.Combine(root, "third.txt"), "new")

                              match invoke store authority root nextRequest with
                              | Error problem ->
                                  Expect.stringContains problem "changed" "stale status cursor is explicit"
                              | Ok _ -> failtest "Changed status unexpectedly accepted old cursor"

                              let firstDiff =
                                  invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"git_diff","path":"tracked.txt","maximum_bytes":1024}"""
                                  |> ok

                              Expect.isFalse
                                  (firstDiff.GetProperty("complete").GetBoolean())
                                  "diff page declares continuation"

                              Expect.isTrue
                                  (firstDiff.GetProperty("range_end").GetInt64() <= 1024L)
                                  "diff page has requested byte bound"

                              let version = firstDiff.GetProperty("source_version") |> asText
                              let nextOffset = firstDiff.GetProperty("range_end").GetInt64()

                              let continuation =
                                  JsonSerializer.Serialize
                                      {| operation = "git_diff"
                                         path = "tracked.txt"
                                         offset = nextOffset
                                         maximum_bytes = 1024
                                         expected_version = version |}

                              let nextDiff = invoke store authority root continuation |> ok

                              Expect.equal
                                  (nextDiff.GetProperty("range_start").GetInt64())
                                  nextOffset
                                  "diff continuation uses byte offset"

                              Expect.isTrue
                                  (nextDiff.GetProperty("range_end").GetInt64() > nextOffset)
                                  "diff page advances"

                              let missingVersion =
                                  JsonSerializer.Serialize
                                      {| operation = "git_diff"
                                         path = "tracked.txt"
                                         offset = nextOffset |}

                              Expect.isError
                                  (invoke store authority root missingVersion)
                                  "continuation requires version"

                              let all =
                                  invoke
                                      store
                                      authority
                                      root
                                      """{"operation":"git_diff","path":"tracked.txt","maximum_bytes":262144}"""
                                  |> ok

                              let allText = all.GetProperty("diff") |> asText
                              let bytes = Text.Encoding.UTF8.GetBytes allText
                              let multibyte = bytes |> Array.findIndex ((=) 0xe7uy)

                              let inside =
                                  JsonSerializer.Serialize
                                      {| operation = "git_diff"
                                         path = "tracked.txt"
                                         offset = int64 multibyte + 1L
                                         expected_version = version |}

                              Expect.isError (invoke store authority root inside) "offset inside UTF-8 rune rejected"
                              File.AppendAllText(tracked, "more\n")

                              match invoke store authority root continuation with
                              | Error problem ->
                                  return Expect.stringContains problem "changed" "stale diff version is explicit"
                              | Ok _ -> return failtest "Changed diff unexpectedly accepted old version"
                          })

              } ]
