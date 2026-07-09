#!/usr/bin/env -S dotnet fsi

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading

let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let toolsRoot = Path.Combine(root, "tools")

let optionsJson =
    """
{
  "AutomaticWorkspaceInit": false,
  "WorkspaceModePeekDeepLevel": 2,
  "ExcludeProjectDirectories": [".git", "paket-files", ".fable", "packages", "node_modules"],
  "UnusedOpensAnalyzer": true,
  "UnusedOpensAnalyzerExclusions": [".*\\.g\\.fs", ".*\\.cg\\.fs"],
  "UnusedDeclarationsAnalyzer": true,
  "UnusedDeclarationsAnalyzerExclusions": [".*\\.g\\.fs", ".*\\.cg\\.fs"],
  "SimplifyNameAnalyzer": true,
  "SimplifyNameAnalyzerExclusions": [".*\\.g\\.fs", ".*\\.cg\\.fs"],
  "UnnecessaryParenthesesAnalyzer": true,
  "UnnecessaryParenthesesAnalyzerExclusions": [".*\\.g\\.fs", ".*\\.cg\\.fs"],
  "EnableAnalyzers": false,
  "Linter": false
}
"""

let jsonOptions = JsonSerializerOptions(WriteIndented = false)

let freshOptions () = JsonNode.Parse(optionsJson)

let jv (value: string) = JsonValue.Create(value) :> JsonNode
let ji (value: int) = JsonValue.Create(value) :> JsonNode
let jb (value: bool) = JsonValue.Create(value) :> JsonNode
let jp key value = key, value

let jobj (properties: (string * JsonNode) list) =
    let result = JsonObject()

    for key, value in properties do
        result[key] <- value

    result :> JsonNode

let jarr (items: JsonNode seq) =
    let result = JsonArray()

    for item in items do
        result.Add(item)

    result :> JsonNode

let asUri (path: string) = Uri(Path.GetFullPath(path)).AbsoluteUri

let rel (path: string) =
    Path.GetRelativePath(root, Path.GetFullPath(path)).Replace('\\', '/')

let pathComparison =
    match Environment.OSVersion.Platform with
    | PlatformID.Win32NT
    | PlatformID.Win32S
    | PlatformID.Win32Windows
    | PlatformID.WinCE
    | PlatformID.MacOSX -> StringComparison.OrdinalIgnoreCase
    | _ -> StringComparison.Ordinal

let pathStringComparer =
    match pathComparison with
    | StringComparison.OrdinalIgnoreCase -> StringComparer.OrdinalIgnoreCase
    | _ -> StringComparer.Ordinal

let pathEquals left right =
    String.Equals(Path.GetFullPath(left), Path.GetFullPath(right), pathComparison)

let isUnderDirectory directory file =
    let parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory))
    let child = Path.GetFullPath(file)
    let prefix = parent + string Path.DirectorySeparatorChar

    pathEquals parent child || child.StartsWith(prefix, pathComparison)

let nodeText (node: JsonNode) (name: string) =
    let value = node[name]

    if isNull value then
        ""
    else
        match value with
        | :? JsonValue ->
            match value.GetValueKind() with
            | JsonValueKind.String -> value.GetValue<string>()
            | _ -> value.ToJsonString(jsonOptions)
        | _ -> value.ToJsonString(jsonOptions)

let excludedProjectDirs =
    set
        [ ".git"
          ".galatea"
          ".ionide"
          ".vs"
          ".vscode"
          "artifacts"
          "build"
          "build-output"
          "bin"
          "dependency"
          "obj"
          "packages"
          "node_modules"
          "state"
          "TestResults"
          "BenchmarkDotNet.Artifacts"
          "vendor" ]

let usageError message =
    eprintfn "%s" message
    exit 2

let toolError message =
    eprintfn "%s" message
    exit 2

let sourceExtensions = set [ ".fs"; ".fsi"; ".fsx" ]

let hasSourceExtension (path: string) =
    sourceExtensions.Contains(Path.GetExtension(path).ToLowerInvariant())

let runDotnet (arguments: string list) =
    let startInfo = ProcessStartInfo("dotnet")

    do
        startInfo.WorkingDirectory <- root
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true
        startInfo.UseShellExecute <- false

        for argument in arguments do
            startInfo.ArgumentList.Add(argument)

    let proc = Process.Start(startInfo)
    let stdout = proc.StandardOutput.ReadToEndAsync()
    let stderr = proc.StandardError.ReadToEndAsync()

    proc.WaitForExit()

    if proc.ExitCode <> 0 then
        let command = String.concat " " ("dotnet" :: arguments)
        let errorText = stderr.Result.Trim()

        if String.IsNullOrWhiteSpace(errorText) then
            toolError $"{command} failed with exit code {proc.ExitCode}"
        else
            toolError $"{command} failed with exit code {proc.ExitCode}:\n{errorText}"

    stdout.Result

let discoverProjects () =
    let rec loop dir =
        let here = Directory.EnumerateFiles(dir, "*.fsproj") |> Seq.toList

        let children =
            Directory.EnumerateDirectories(dir)
            |> Seq.filter (fun child -> not (excludedProjectDirs.Contains(Path.GetFileName(child))))
            |> Seq.collect loop
            |> Seq.toList

        here @ children

    loop root |> List.sort

let compiledFiles (project: string) =
    let output = runDotnet [ "msbuild"; project; "-getItem:Compile"; "-nologo"; "-v:q" ]

    let parsed =
        try
            JsonNode.Parse(output)
        with ex ->
            toolError $"dotnet msbuild -getItem:Compile returned invalid JSON for {rel project}: {ex.Message}"

    let compileNode =
        if isNull parsed || isNull parsed["Items"] then
            null
        else
            parsed["Items"]["Compile"]

    match compileNode with
    | :? JsonArray as items ->
        items
        |> Seq.choose (fun item ->
            let file = nodeText item "FullPath"

            if String.IsNullOrWhiteSpace(file) then
                None
            else
                let fullPath = Path.GetFullPath(file)

                if File.Exists(fullPath) && hasSourceExtension fullPath then
                    Some fullPath
                else
                    None)
        |> Seq.toList
    | _ -> []

let readLineAscii (stream: Stream) =
    let bytes = ResizeArray<byte>()
    let mutable finished = false

    while not finished do
        let b = stream.ReadByte()

        if b < 0 then raise (EndOfStreamException())
        elif b = int '\n' then finished <- true
        else bytes.Add(byte b)

    Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r')

let readExact (stream: Stream) length =
    let buffer = Array.zeroCreate<byte> length
    let mutable offset = 0

    while offset < length do
        let read = stream.Read(buffer, offset, length - offset)

        if read = 0 then
            raise (EndOfStreamException())

        offset <- offset + read

    buffer

type LspClient(project: string, logLevel: string, stateDir: string) =
    let safeProjectName = (rel project).Replace("/", "_").Replace("\\", "_")

    let projectState = Path.Combine(stateDir, safeProjectName)
    do Directory.CreateDirectory(projectState) |> ignore

    let startInfo = ProcessStartInfo("dotnet")

    do
        startInfo.WorkingDirectory <- toolsRoot
        startInfo.RedirectStandardInput <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- false
        startInfo.UseShellExecute <- false
        startInfo.ArgumentList.Add("tool")
        startInfo.ArgumentList.Add("run")
        startInfo.ArgumentList.Add("fsautocomplete")
        startInfo.ArgumentList.Add("--log-level")
        startInfo.ArgumentList.Add(logLevel)
        startInfo.ArgumentList.Add("--state-directory")
        startInfo.ArgumentList.Add(projectState)

    let proc = Process.Start(startInfo)
    let messages = new BlockingCollection<JsonNode>()
    let responses = new Dictionary<int, JsonNode>()
    let diagnostics = new Dictionary<string, JsonArray>()
    let mutable nextId = 1
    let mutable diagnosticsVersion = 0

    let reader =
        Thread(
            ThreadStart(fun () ->
                try
                    let stream = proc.StandardOutput.BaseStream
                    let mutable keepReading = true

                    while keepReading do
                        let headers = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        let mutable inHeaders = true

                        while inHeaders do
                            let line = readLineAscii stream

                            if String.IsNullOrEmpty(line) then
                                inHeaders <- false
                            else
                                let separator = line.IndexOf(':')

                                if separator > 0 then
                                    headers[line.Substring(0, separator)] <- line.Substring(separator + 1).Trim()

                        match headers.TryGetValue("Content-Length") with
                        | true, lengthText ->
                            let body = readExact stream (Int32.Parse(lengthText))
                            JsonNode.Parse(Encoding.UTF8.GetString(body)) |> messages.Add
                        | false, _ -> keepReading <- false
                with _ ->
                    messages.CompleteAdding())
        )

    do
        reader.IsBackground <- true
        reader.Start()

    member _.Diagnostics = diagnostics

    member _.Send(payload: JsonNode) =
        let body = payload.ToJsonString(jsonOptions)
        let bodyBytes = Encoding.UTF8.GetBytes(body)

        let headerBytes =
            Encoding.ASCII.GetBytes($"Content-Length: {bodyBytes.Length}\r\n\r\n")

        let stream = proc.StandardInput.BaseStream
        stream.Write(headerBytes, 0, headerBytes.Length)
        stream.Write(bodyBytes, 0, bodyBytes.Length)
        stream.Flush()

    member this.Request(methodName: string, parameters: JsonNode option) =
        let requestId = nextId
        nextId <- nextId + 1

        let payload =
            match parameters with
            | Some p ->
                jobj
                    [ "jsonrpc", jv "2.0"
                      "id", ji requestId
                      "method", jv methodName
                      "params", p ]
            | None -> jobj [ "jsonrpc", jv "2.0"; "id", ji requestId; "method", jv methodName ]

        this.Send(payload)
        requestId

    member this.Notify(methodName: string, parameters: JsonNode option) =
        let payload =
            match parameters with
            | Some p -> jobj [ "jsonrpc", jv "2.0"; "method", jv methodName; "params", p ]
            | None -> jobj [ "jsonrpc", jv "2.0"; "method", jv methodName ]

        this.Send(payload)

    member this.Respond(requestId: JsonNode, result: JsonNode option) =
        let payload = JsonObject()
        payload["jsonrpc"] <- jv "2.0"
        payload["id"] <- requestId.DeepClone()

        match result with
        | Some r -> payload["result"] <- r
        | None -> payload["result"] <- null

        this.Send(payload)

    member this.HandleServerRequest(message: JsonNode) =
        let requestId = message["id"]
        let methodName = message["method"].GetValue<string>()

        match methodName with
        | "workspace/configuration" ->
            let items = message["params"]["items"] :?> JsonArray
            let values = JsonArray()

            for _ in items do
                values.Add(freshOptions ())

            this.Respond(requestId, Some(values :> JsonNode))
        | "workspace/workspaceFolders" ->
            this.Respond(
                requestId,
                Some(jarr [ jobj [ jp "uri" (jv (asUri root)); jp "name" (jv (Path.GetFileName(root))) ] ])
            )
        | _ -> this.Respond(requestId, None)

    member this.HandleMessage(message: JsonNode) =
        if not (isNull message["id"]) && not (isNull message["method"]) then
            this.HandleServerRequest(message)
        elif not (isNull message["id"]) then
            responses[message["id"].GetValue<int>()] <- message
        elif
            not (isNull message["method"])
            && message["method"].GetValue<string>() = "textDocument/publishDiagnostics"
        then
            let parameters = message["params"]
            diagnostics[parameters["uri"].GetValue<string>()] <- parameters["diagnostics"] :?> JsonArray
            diagnosticsVersion <- diagnosticsVersion + 1

    member this.PumpOnce(waitMilliseconds: int) =
        let mutable message = Unchecked.defaultof<JsonNode>

        if messages.TryTake(&message, waitMilliseconds) then
            this.HandleMessage(message)
            true
        else
            not (messages.IsCompleted && proc.HasExited)

    member this.PumpUntil(predicate: unit -> bool, timeout: TimeSpan) =
        let stopwatch = Stopwatch.StartNew()
        let mutable found = false
        let mutable stopped = false

        while not found && not stopped && stopwatch.Elapsed < timeout do
            if this.PumpOnce(200) then
                found <- predicate ()
            else
                stopped <- true

        found

    member this.WaitForStableDiagnostics(expected: Set<string>, timeout: TimeSpan, quiet: TimeSpan) =
        if expected.IsEmpty then
            true
        else
            // LSP has no "all diagnostics complete" signal; require every target file
            // to publish once, then wait for the diagnostics stream to become quiet.
            let stopwatch = Stopwatch.StartNew()
            let mutable quietSince = None
            let mutable lastDiagnosticsVersion = diagnosticsVersion
            let mutable completed = false
            let mutable stopped = false

            while not completed && not stopped && stopwatch.Elapsed < timeout do
                let running = this.PumpOnce(200)
                let now = stopwatch.Elapsed

                if diagnosticsVersion <> lastDiagnosticsVersion then
                    lastDiagnosticsVersion <- diagnosticsVersion
                    quietSince <- None

                if expected |> Set.forall diagnostics.ContainsKey then
                    match quietSince with
                    | None -> quietSince <- Some now
                    | Some since when now - since >= quiet -> completed <- true
                    | Some _ -> ()
                else
                    quietSince <- None

                if not running then
                    stopped <- true

            completed

    member this.WaitForResponse(requestId: int, timeout: TimeSpan) =
        this.PumpUntil((fun () -> responses.ContainsKey(requestId)), timeout) |> ignore

        match responses.TryGetValue(requestId) with
        | true, response -> Some response
        | false, _ -> None

    member this.Initialize() =
        let workspaceFolder =
            jobj [ jp "uri" (jv (asUri root)); jp "name" (jv (Path.GetFileName(root))) ]

        let capabilities =
            jobj
                [ jp "workspace" (jobj [ jp "configuration" (jb true); jp "workspaceFolders" (jb true) ])
                  jp
                      "textDocument"
                      (jobj
                          [ jp
                                "publishDiagnostics"
                                (jobj [ jp "relatedInformation" (jb true); jp "versionSupport" (jb true) ])
                            jp "codeAction" (jobj [ jp "dynamicRegistration" (jb false) ]) ]) ]

        let parameters =
            jobj
                [ jp "processId" (ji Environment.ProcessId)
                  jp "rootUri" (jv (asUri root))
                  jp "workspaceFolders" (jarr [ workspaceFolder ])
                  jp "capabilities" capabilities
                  jp "initializationOptions" (freshOptions ()) ]

        let requestId = this.Request("initialize", Some parameters)

        match this.WaitForResponse(requestId, TimeSpan.FromSeconds(30.0)) with
        | Some response when isNull response["error"] -> ()
        | Some response ->
            let error = response["error"].ToJsonString(jsonOptions)
            failwith $"FSAC initialize failed: {error}"
        | None ->
            if proc.HasExited then
                failwith $"FSAC exited before initialize completed with code {proc.ExitCode}"
            else
                failwith "FSAC initialize timed out"

        this.Notify("initialized", None)

    member this.LoadProject(project: string) =
        let parameters =
            jobj [ jp "TextDocuments" (jarr [ jobj [ jp "Uri" (jv (asUri project)) ] ]) ]

        let requestId = this.Request("fsharp/workspaceLoad", Some parameters)

        match this.WaitForResponse(requestId, TimeSpan.FromSeconds(120.0)) with
        | Some response when isNull response["error"] -> ()
        | Some response ->
            let error = response["error"].ToJsonString(jsonOptions)
            failwith $"FSAC workspaceLoad failed for {rel project}: {error}"
        | None -> failwith $"FSAC workspaceLoad timed out for {rel project}"

    member this.OpenFile(file: string) =
        let textDocument =
            jobj
                [ jp "uri" (jv (asUri file))
                  jp "languageId" (jv "fsharp")
                  jp "version" (ji 1)
                  jp "text" (jv (File.ReadAllText(file, Encoding.UTF8))) ]

        let parameters = jobj [ jp "textDocument" textDocument ]

        this.Notify("textDocument/didOpen", Some parameters)

    member this.Close() =
        try
            if not proc.HasExited then
                try
                    let requestId = this.Request("shutdown", None)
                    this.WaitForResponse(requestId, TimeSpan.FromSeconds(5.0)) |> ignore
                    this.Notify("exit", None)
                with _ ->
                    ()
        finally
            try
                if not proc.HasExited then
                    proc.Kill(true)
            with _ ->
                ()

    interface IDisposable with
        member this.Dispose() = this.Close()

type Args =
    { Projects: string list
      Paths: string list
      Codes: Set<string>
      SummaryOnly: bool
      Timeout: TimeSpan
      Settle: TimeSpan
      LogLevel: string
      StateDir: string }

let requireValue index optionName (values: string array) =
    if index + 1 >= values.Length then
        usageError $"Missing value for {optionName}"

    values[index + 1]

let parsePositiveSeconds optionName (value: string) =
    let mutable seconds = 0.0

    if not (Double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, &seconds)) then
        usageError $"{optionName} must be a positive number of seconds"

    if Double.IsNaN(seconds) || Double.IsInfinity(seconds) || seconds <= 0.0 then
        usageError $"{optionName} must be a positive number of seconds"

    try
        let duration = TimeSpan.FromSeconds(seconds)

        if duration > TimeSpan.Zero then
            duration
        else
            usageError $"{optionName} must be a positive representable duration"
    with :? OverflowException ->
        usageError $"{optionName} is too large"

let rec parseArgs index (args: Args) (values: string array) =
    if index >= values.Length then
        args
    else
        match values[index] with
        | "--project" ->
            let value = requireValue index "--project" values

            parseArgs
                (index + 2)
                { args with
                    Projects = Path.GetFullPath(value) :: args.Projects }
                values
        | "--code" ->
            let value = requireValue index "--code" values

            parseArgs
                (index + 2)
                { args with
                    Codes = args.Codes.Add(value) }
                values
        | "--fix-code" ->
            eprintfn "--fix-code is disabled: read-only diagnostics are supported, source edits are not."
            exit 2
        | "--summary-only" -> parseArgs (index + 1) { args with SummaryOnly = true } values
        | "--timeout" ->
            let value = requireValue index "--timeout" values

            parseArgs
                (index + 2)
                { args with
                    Timeout = parsePositiveSeconds "--timeout" value }
                values
        | "--settle" ->
            let value = requireValue index "--settle" values

            parseArgs
                (index + 2)
                { args with
                    Settle = parsePositiveSeconds "--settle" value }
                values
        | "--log-level" ->
            let value = requireValue index "--log-level" values
            parseArgs (index + 2) { args with LogLevel = value } values
        | "--state-dir" ->
            let value = requireValue index "--state-dir" values

            parseArgs
                (index + 2)
                { args with
                    StateDir = Path.GetFullPath(value) }
                values
        | value ->
            parseArgs
                (index + 1)
                { args with
                    Paths = Path.GetFullPath(value) :: args.Paths }
                values

let defaultArgs =
    { Projects = []
      Paths = []
      Codes = Set.empty
      SummaryOnly = false
      Timeout = TimeSpan.FromSeconds(45.0)
      Settle = TimeSpan.FromSeconds(2.0)
      LogLevel = "Error"
      StateDir = Path.Combine(root, ".galatea", "fsac-state") }

type TargetKind =
    | DirectoryTarget
    | ProjectSourceTarget
    | ScriptTarget

type Target = { Path: string; Kind: TargetKind }

let validateProjectPath project =
    let fullPath = Path.GetFullPath(project)

    if not (String.Equals(Path.GetExtension(fullPath), ".fsproj", StringComparison.OrdinalIgnoreCase)) then
        usageError $"--project expects a .fsproj file, got {rel fullPath}"

    if not (File.Exists(fullPath)) then
        usageError $"Project file does not exist: {rel fullPath}"

    fullPath

let validateTargetPath path =
    let fullPath = Path.GetFullPath(path)

    if Directory.Exists(fullPath) then
        { Path = fullPath
          Kind = DirectoryTarget }
    elif File.Exists(fullPath) then
        match Path.GetExtension(fullPath).ToLowerInvariant() with
        | ".fsx" -> { Path = fullPath; Kind = ScriptTarget }
        | ".fs"
        | ".fsi" ->
            { Path = fullPath
              Kind = ProjectSourceTarget }
        | _ -> usageError $"Target path must be a directory or an F# source file: {rel fullPath}"
    else
        usageError $"Target path does not exist: {rel fullPath}"

let targetMatchesFile target file =
    match target.Kind with
    | DirectoryTarget -> isUnderDirectory target.Path file
    | ProjectSourceTarget
    | ScriptTarget -> pathEquals target.Path file

let selectProjectFiles targets files =
    if List.isEmpty targets then
        files
    else
        files
        |> List.filter (fun file -> targets |> List.exists (fun target -> targetMatchesFile target file))

let targetLabel target =
    match target.Kind with
    | DirectoryTarget -> $"{rel target.Path}/"
    | ProjectSourceTarget
    | ScriptTarget -> rel target.Path

type DiagnosticResult = { File: string; Diagnostic: JsonNode }

type ScanResult =
    { Diagnostics: DiagnosticResult list
      MissingFiles: string list
      IncompleteReason: string option }

let diagnosticSortKey (item: DiagnosticResult) =
    let file = item.File
    let diagnostic = item.Diagnostic
    let start = diagnostic["range"]["start"]
    let finish = diagnostic["range"]["end"]

    rel file,
    start["line"].GetValue<int>(),
    start["character"].GetValue<int>(),
    finish["line"].GetValue<int>(),
    finish["character"].GetValue<int>(),
    nodeText diagnostic "source",
    nodeText diagnostic "code",
    nodeText diagnostic "severity",
    (nodeText diagnostic "message").ReplaceLineEndings(" ")

let diagnosticCode (diagnostic: JsonNode) = nodeText diagnostic "code"

let collectFiles (args: Args) stateKey scanName (load: LspClient -> unit) files =
    use client = new LspClient(stateKey, args.LogLevel, args.StateDir)
    let diagnostics = ResizeArray<DiagnosticResult>()

    try
        client.Initialize()
        load client

        for file in files do
            client.OpenFile(file)

        let expected = files |> List.map asUri |> Set.ofList

        let completed = client.WaitForStableDiagnostics(expected, args.Timeout, args.Settle)

        let missingFiles =
            if completed then
                []
            else
                files
                |> List.filter (fun file -> not (client.Diagnostics.ContainsKey(asUri file)))

        let incompleteReason =
            if completed then
                None
            elif List.isEmpty missingFiles then
                let settleSeconds =
                    args.Settle.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)

                Some $"{scanName}: FSAC diagnostics did not become quiet for {settleSeconds} seconds before timeout"
            else
                Some $"{scanName}: FSAC did not publish diagnostics for every opened file"

        for file in files do
            match client.Diagnostics.TryGetValue(asUri file) with
            | false, _ -> ()
            | true, fileDiagnostics ->
                for diagnostic in fileDiagnostics do
                    let code = diagnosticCode diagnostic

                    if args.Codes.IsEmpty || args.Codes.Contains(code) then
                        diagnostics.Add({ File = file; Diagnostic = diagnostic })

        { Diagnostics = diagnostics |> Seq.toList
          MissingFiles = missingFiles
          IncompleteReason = incompleteReason }
    finally
        client.Close()

let args = fsi.CommandLineArgs |> Array.skip 1 |> parseArgs 0 defaultArgs
Directory.CreateDirectory(args.StateDir) |> ignore

let projects =
    if List.isEmpty args.Projects then
        discoverProjects ()
    else
        args.Projects |> List.rev |> List.map validateProjectPath

let targets = args.Paths |> List.rev |> List.map validateTargetPath
let matchedTargets = HashSet<string>(pathStringComparer)

let projectPlans =
    projects
    |> List.choose (fun project ->
        let files = compiledFiles project
        let selectedFiles = selectProjectFiles targets files

        for target in targets do
            if selectedFiles |> List.exists (targetMatchesFile target) then
                matchedTargets.Add(target.Path) |> ignore

        if List.isEmpty selectedFiles then
            None
        else
            Some(project, selectedFiles))

let openedProjectFiles = HashSet<string>(pathStringComparer)

for _, files in projectPlans do
    for file in files do
        openedProjectFiles.Add(file) |> ignore

let standaloneFiles =
    targets
    |> List.choose (fun target ->
        match target.Kind with
        | ScriptTarget when not (openedProjectFiles.Contains(target.Path)) ->
            matchedTargets.Add(target.Path) |> ignore
            Some target.Path
        | _ -> None)

let unmatchedTargets =
    targets
    |> List.filter (fun target -> not (matchedTargets.Contains(target.Path)))

if not (List.isEmpty unmatchedTargets) then
    eprintfn "Target path(s) did not match any selected project source or standalone .fsx script:"

    for target in unmatchedTargets do
        eprintfn "  %s" (targetLabel target)

    exit 2

if List.isEmpty projectPlans && List.isEmpty standaloneFiles then
    usageError "No F# source files selected"

let allDiagnostics = ResizeArray<DiagnosticResult>()
let incompleteFiles = ResizeArray<string>()
let incompleteReasons = ResizeArray<string>()

for project, files in projectPlans do
    eprintfn "Scanning %s (%d files)..." (rel project) files.Length

    let result =
        collectFiles args project (rel project) (fun client -> client.LoadProject(project)) files

    allDiagnostics.AddRange(result.Diagnostics)

    incompleteFiles.AddRange(result.MissingFiles)

    match result.IncompleteReason with
    | Some reason -> incompleteReasons.Add(reason)
    | None -> ()

if not (List.isEmpty standaloneFiles) then
    eprintfn "Scanning standalone files (%d files)..." standaloneFiles.Length
    let stateKey = Path.Combine(root, "tools", "standalone.fsx")

    let result =
        collectFiles args stateKey "standalone files" (fun _ -> ()) standaloneFiles

    allDiagnostics.AddRange(result.Diagnostics)

    incompleteFiles.AddRange(result.MissingFiles)

    match result.IncompleteReason with
    | Some reason -> incompleteReasons.Add(reason)
    | None -> ()

if not args.SummaryOnly then
    for item in allDiagnostics |> Seq.sortBy diagnosticSortKey do
        let diagnostic = item.Diagnostic
        let start = diagnostic["range"]["start"]
        let source = nodeText diagnostic "source"
        let code = nodeText diagnostic "code"
        let message = (nodeText diagnostic "message").ReplaceLineEndings(" ")

        printfn
            "%s:%d:%d %s %s %s"
            (rel item.File)
            (start["line"].GetValue<int>() + 1)
            (start["character"].GetValue<int>() + 1)
            source
            code
            message

if incompleteReasons.Count > 0 then
    eprintfn "Incomplete scan:"

    for reason in incompleteReasons |> Seq.distinct |> Seq.sort do
        eprintfn "  %s" reason

    if incompleteFiles.Count > 0 then
        eprintfn "Missing diagnostics for %d file(s):" incompleteFiles.Count

        for file in incompleteFiles |> Seq.distinct |> Seq.sortBy rel do
            eprintfn "  %s" (rel file)

    if allDiagnostics.Count > 0 then
        eprintfn "%d diagnostics collected before scan became incomplete" allDiagnostics.Count

    exit 2
elif allDiagnostics.Count > 0 then
    eprintfn "%d diagnostics" allDiagnostics.Count
    exit 1
else
    eprintfn "0 diagnostics"
    exit 0
