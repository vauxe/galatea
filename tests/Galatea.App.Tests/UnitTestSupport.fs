module Galatea.App.UnitTestSupport

open System
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App

let now0 = Instant 1000L
let clock: Clock = { now = fun () -> now0 }
let clockRef (r: int64 ref) : Clock = { now = fun () -> Instant r.Value }

let tmpDir () =
    let d =
        Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString "N")

    Directory.CreateDirectory d |> ignore
    d

let blobsIn () = FileBlobStore.create (tmpDir ())

let invokeTool (tools: ToolRuntime) (name: ToolName) (args: ToolArgs) =
    let contract =
        tools.catalog.tools
        |> List.tryFind (fun definition -> definition.tool = name)
        |> Option.map _.contract
        |> Option.defaultValue
            { name = name
              contractDigest = Digest "not-presented" }

    match ToolRuntime.resolve contract tools with
    | Some(Immediate binding) -> binding.invoke args
    | Some(Effectful binding) ->
        let activation = tools.activation

        match binding.preflight args with
        | Error refusal -> Task.FromResult(Refused refusal)
        | Ok invoke ->
            task {
                let! observation =
                    invoke
                        { call =
                            { id = ToolCallId(SemanticSeq 0L, 0)
                              contract = contract
                              args = args }
                          implementationDigest = binding.implementationDigest
                          activation = activation
                          progress = EffectAttemptProgress.Open }

                return EffectObservation.outcome observation
            }
    | None -> Task.FromResult(ToolOutcome.refused "binding_unavailable" "tool binding is unavailable")

let immediateEntry (definition: ToolDefinition) (handler: ToolRegistry.Handler) =
    let (ToolName name) = definition.tool
    ToolRegistry.immediate ("test/" + name + ":v1") definition handler

let callTool (tools: ToolRuntime) (name: ToolName) (args: ToolArgs) = (invokeTool tools name args).Result

let refusalText = ToolOutcome.refusalText

let memoryTool (memory: CuratedMemory) (name: string) (args: string) : ToolOutcome =
    let definition, handler = (BuiltinTools.memoryAndWakeTools memory).[name]
    let toolArgs = ToolArgs args

    let outcome = (handler toolArgs).Result
    let (Instant committedAt) = clock.now ()

    let call =
        { id = ToolCallId(SemanticSeq 0L, 0)
          contract = definition.contract
          args = toolArgs }

    FileMemory.projectResolved memory committedAt call outcome
    |> _.GetAwaiter().GetResult()

    outcome

// Production wiring (Program) branches on readiness itself; tests keep this compact construct-or-reject helper.
let modelSessionFromConfig
    (blobs: BlobStore)
    (reportUsage: string -> unit)
    (cfg: ModelConfig)
    : ModelRegistry.ModelSession =
    let resolved = ModelRegistry.resolve cfg

    if cfg.active.IsNone then
        new ModelRegistry.ModelSession(ModelRegistry.stub, ignore)
    elif resolved.canUseProvider then
        ModelRegistry.sessionFactoryFromResolvedConfig
            (Config.parseLimits "{}").maxResponseBytes
            (TimeSpan.FromMinutes 10.0)
            blobs
            reportUsage
            cfg
            ()
    else
        invalidOp (resolved.readinessError |> Option.defaultValue "active provider is unavailable")

let semanticRecordsAfter dir watermark =
    let rec read cursor reversed =
        match Store.readSemanticPageAfter dir cursor 256 with
        | [] -> List.rev reversed
        | page -> read (List.last page).sequence (List.rev page @ reversed)

    read watermark []

let modelAttemptRecords dir =
    let rec read cursor reversed =
        match Store.readModelAttemptsPageAfter dir cursor 256 with
        | [] -> List.rev reversed
        | page -> read (Some((List.last page).basedOn)) (List.rev page @ reversed)

    read None []
