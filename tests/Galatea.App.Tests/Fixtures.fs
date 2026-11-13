module Galatea.App.Fixtures

// Shared helpers for App host, tool, and provider tests.

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 4096L }

let body text = Content.text limits text |> ok
let exact text = ExactText.tryCreate 65_536L text |> ok

let now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let json (value: 'T) = JsonSerializer.Serialize value

let parseJson (raw: string) =
    use doc = JsonDocument.Parse raw
    doc.RootElement.Clone()

let withDirectory prefix (action: string -> Task<'T>) =
    task {
        let root = TestPaths.temporaryPath prefix
        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

let executePrepared
    contentLimits
    (adapter: ToolAdapter)
    (context: OperationContext)
    request
    (cancellation: CancellationToken)
    =
    match adapter.prepare context.callId request with
    | Ok prepared -> prepared.run context cancellation
    | Error reason -> Task.FromResult(CallOutcome.Refused(Problem.create (Content.text contentLimits reason |> ok)))
