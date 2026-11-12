#r "FSharp.Compiler.Service.dll"

open System
open System.IO
open Microsoft.FSharp.Reflection
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text

// The pinned SDK supplies the parser. Inspect catch patterns, not text inside matches or strings.
// Each count is a reviewed boundary inventory, not permission to add another catch in that file.
// Cleanup-and-rethrow handlers also need an owner. Keep this list current when moving one.
let boundaries =
    [ "src/Galatea.App/AgentHost.fs",
      (10, "Host activation, request execution, and ordered shutdown retain every resource failure.")
      "src/Galatea.App/Avatar/FrameCoordinator.fs",
      (1, "The render worker records failure and signals the UI before rethrowing.")
      "src/Galatea.App/Avatar/GpuRaster.fs",
      (3, "Failed GPU construction disposes partially constructed native resources and rethrows.")
      "src/Galatea.App/Avatar/WorkerProcess.fs",
      (6, "Worker startup, pipe operations, and GPU thread completion own process failure and cleanup.")
      "src/Galatea.App/Avatar/WorkerProtocol.fs",
      (1, "A failed frame decode disposes the newly allocated frame before rethrowing.")
      "src/Galatea.App/BoundedIO.fs",
      (1, "Failed FileStream construction releases its native handle before rethrowing.")
      "src/Galatea.App/ExecutionEnvironment.fs",
      (2, "Command dispatch distinguishes undispatched failure from an uncertain external effect.")
      "src/Galatea.App/HttpClientConnection.fs",
      (3, "Connection send and event loops close their owned stream and report disconnection.")
      "src/Galatea.App/HttpInput.fs",
      (4, "HTTP request and client loops record failures and release owned connections.")
      "src/Galatea.App/ImagePreparation.fs",
      (1, "A failed image render disposes its allocated bitmap before rethrowing.")
      "src/Galatea.App/InProcessTransport.fs",
      (1, "The transport request boundary returns the operation failure to its caller.")
      "src/Galatea.App/McpDiscovery.fs",
      (1, "A failed server mount is released before its discovery failure is rethrown.")
      "src/Galatea.App/McpHttpClient.fs",
      (4, "HTTP session execution closes streams, abandons failed sessions, and reports transport failure.")
      "src/Galatea.App/McpJsonRpcClient.fs",
      (7, "The connection owner completes pending requests after physical transport cleanup.")
      "src/Galatea.App/McpStdioTransport.fs", (2, "Transport shutdown and failed startup own child-process cleanup.")
      "src/Galatea.App/McpTools.fs",
      (2, "Failed MCP activation releases its mount; tool invocation reports transport failure.")
      "src/Galatea.App/Model/ChatGptCredentials.fs",
      (1, "Failed credential-file creation deletes the partial file before rethrowing.")
      "src/Galatea.App/Model/ChatGptLogin.fs", (3, "Login owns browser, listener, and best-effort polling cleanup.")
      "src/Galatea.App/Model/ProviderErrors.fs",
      (1, "The provider invocation boundary preserves error evidence and classifies failed calls.")
      "src/Galatea.App/Model/ProviderHttp.fs",
      (1, "The HTTP response boundary enriches the original exception before rethrowing.")
      "src/Galatea.App/Model/ProviderMedia.fs",
      (1, "Media loading reports a local provider request failure at its file boundary.")
      "src/Galatea.App/Model/ResponsesTransport.fs",
      (1, "A failed subscription request releases its connection before rethrowing.")
      "src/Galatea.App/OwnedProcess.fs",
      (6, "Process startup, lifetime monitoring, and shutdown release owned operating-system handles.")
      "src/Galatea.App/Program.fs", (2, "The process entry and owned shutdown report unhandled failures.")
      "src/Galatea.App/ResourceCleanup.fs",
      (1, "Ordered disposal continues through every resource and retains cleanup failures.")
      "src/Galatea.App/ResultWorkflow.fs",
      (1, "The computation-expression TryWith member delegates to the caller-provided handler.")
      "src/Galatea.App/ScriptClient.fs", (1, "The script process boundary restores its terminal before rethrowing.")
      "src/Galatea.App/ShellCommands.fs",
      (11, "Command owners retain launch and pipe failures while completing bounded process cleanup.")
      "src/Galatea.App/Terminal/LinuxCommandProcess.fs",
      (2, "Failed native command startup releases both partial process and terminal resources.")
      "src/Galatea.App/Terminal/TerminalPresentation.fs",
      (1, "Terminal shutdown attempts every restoration action after an earlier failure.")
      "src/Galatea.App/Terminal/TerminalWriter.fs", (1, "The output loop reports device failure to the terminal owner.")
      "src/Galatea.App/Terminal/UiApp.fs",
      (4, "The UI event loop records its first failure and completes owned terminal restoration.")
      "src/Galatea.App/Terminal/WindowsCommandProcess.fs",
      (2, "Failed native command startup closes every partially constructed handle.")
      "src/Galatea.App/ToolApprovalReviewer.fs",
      (1, "The isolated review invocation reports a failed review, never an approval.")
      "src/Galatea.App/ToolAuthorizationCoordinator.fs",
      (1, "Unexpected tool execution exceptions become failed outcomes.")
      "src/Galatea.App/ToolContracts.fs", (1, "Unexpected tool execution exceptions become failed outcomes.")
      "src/Galatea.App/Tui/AvatarView.fs",
      (2, "Optional renderer failure disables presentation without ending the conversation.")
      "src/Galatea.App/Tui/ClientEffects.fs", (1, "The ordered sender records the physical send outcome.")
      "src/Galatea.App/Tui/ClientGit.fs",
      (3, "Best-effort branch discovery owns the helper process and returns no label after failure.")
      "src/Galatea.App/Tui/ClientPreferences.fs",
      (2, "Clipboard helper attempts own subprocess cleanup and report failure evidence.")
      "src/Galatea.App/Tui/TerminalClientRuntime.fs",
      (12, "Effect, connection, and shutdown owners deliver failure feedback without mutating worker state.")
      "src/Galatea.App/Tui/UserShell.fs",
      (3, "Pipe and process tasks complete the command result and stop owned work after failure.")
      "src/Galatea.App/WindowsProcessJob.fs",
      (1, "Failed Job Object setup closes its partially constructed native handle.")
      "src/Galatea.Runtime/Backup.fs",
      (2, "The backup and restore operation boundaries return failed filesystem or validation outcomes.")
      "src/Galatea.Runtime/ContentStore.fs",
      (2, "Content publication preserves fatal StoreFailure and returns failed external file operations.")
      "src/Galatea.Runtime/Execution.fs",
      (14, "Runtime adapter, preparation, scheduler, and shutdown boundaries retain physical work and failures.")
      "src/Galatea.Runtime/HistoryStore.fs",
      (1, "The Call-owner read boundary reports unreadable storage instead of claiming the owner stopped.")
      "src/Galatea.Runtime/RetentionStore.fs",
      (1, "Retention preserves fatal StoreFailure and reports failed filesystem cleanup.")
      "src/Galatea.Runtime/Store.fs",
      (3, "Transaction and store-open boundaries roll back or release ownership and preserve fatal causes.") ]
    |> Map.ofList

let rec catchesEverything =
    function
    | SynPat.Wild _
    | SynPat.Named _ -> true
    | SynPat.Paren(pattern, _)
    | SynPat.As(lhsPat = pattern) -> catchesEverything pattern
    | SynPat.Or(lhsPat = left; rhsPat = right) -> catchesEverything left || catchesEverything right
    | _ -> false

let rec inspect record (value: obj) =
    if not (isNull value) then
        let target = value.GetType()

        if
            target = typeof<string>
            || target.IsPrimitive
            || target.Namespace = "FSharp.Compiler.Text"
        then
            ()
        elif target.IsArray then
            for item in value :?> Array do
                inspect record item
        elif FSharpType.IsUnion(target, true) then
            let _, fields = FSharpValue.GetUnionFields(value, target, true)

            match value with
            | :? SynExpr as expression ->
                match expression with
                | SynExpr.TryWith(withCases = clauses) ->
                    for SynMatchClause(pat = pattern; range = range) in clauses do
                        if catchesEverything pattern then
                            record range.StartLine
                | _ -> ()
            | _ -> ()

            for field in fields do
                inspect record field
        elif FSharpType.IsRecord(target, true) then
            for field in FSharpValue.GetRecordFields(value, true) do
                inspect record field

let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))
let checker = FSharpChecker.Create()
let mutable observed = Map.empty
let failures = ResizeArray<string>()

for path in Directory.EnumerateFiles(Path.Combine(repo, "src"), "*.fs", SearchOption.AllDirectories) do
    let relative = Path.GetRelativePath(repo, path).Replace('\\', '/')

    if not (relative.Contains "/obj/" || relative.Contains "/bin/") then
        let source = File.ReadAllText path

        if source.Contains "try" then
            let options =
                { FSharpParsingOptions.Default with
                    SourceFiles = [| path |] }

            let parsed =
                checker.ParseFile(path, SourceText.ofString source, options)
                |> Async.RunSynchronously

            let lines = ResizeArray<int>()
            inspect lines.Add (box parsed.ParseTree)

            if lines.Count > 0 then
                observed <- observed.Add(relative, lines.Count)

                match boundaries.TryFind relative with
                | Some(expected, _) when expected = lines.Count -> ()
                | _ ->
                    let locations = lines |> Seq.map string |> String.concat ", "
                    failures.Add($"{relative}: review catch-all boundaries at lines {locations}.")

for KeyValue(path, _) in boundaries do
    if not (observed.ContainsKey path) then
        failures.Add($"{path}: remove its stale catch-all boundary entry.")

if failures.Count > 0 then
    for failure in failures do
        eprintfn "%s" failure

    exit 1

printfn "Reviewed catch-all boundaries: %d in %d files." (observed |> Map.toSeq |> Seq.sumBy snd) observed.Count
