namespace Galatea.Engine

open System
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Galatea.Core

[<NoEquality; NoComparison>]
type InferenceOptions =
    {
        model: string option
        fallbackModels: string list
        filesDir: string
        webSearch: bool
        jsonSchema: string option
        emitDelta: string -> unit
    }

[<Sealed; NoEquality; NoComparison>]
type ProviderDispatcher =
    /// A supplied gate or HTTP handler is borrowed and remains caller-owned.
    new:
        home: string *
        config: AppConfig *
        ?handler: HttpMessageHandler *
        ?gate: SemaphoreSlim *
        ?issuer: string *
        ?clock: (unit -> DateTimeOffset) ->
            ProviderDispatcher

    interface IDisposable

module Providers =
    val checkProviderCredential: home: string -> provider: ProviderConfig -> bool
    val options: filesDir: string -> InferenceOptions
    val listConfiguredModels: dispatcher: ProviderDispatcher -> ModelConfig list
    val estimateTokens: ctx: Context -> tools: ToolSpec list -> int64

    val infer:
        dispatcher: ProviderDispatcher ->
        opts: InferenceOptions ->
        ctx: Context ->
        tools: ToolSpec list ->
        ct: CancellationToken ->
            Task<Result<TurnContent * Usage option, InferError>>

    val internal inferWithGate:
        dispatcher: ProviderDispatcher ->
        gate: SemaphoreSlim ->
        opts: InferenceOptions ->
        ctx: Context ->
        tools: ToolSpec list ->
        ct: CancellationToken ->
            Task<Result<TurnContent * Usage option, InferError>>

    /// Failed summaries report usage through recordSpend. Successful summaries return it to the caller.
    val summarize:
        dispatcher: ProviderDispatcher ->
        opts: InferenceOptions ->
        recordSpend: (Usage -> unit) option ->
        ctx: Context ->
        tools: ToolSpec list ->
        ct: CancellationToken ->
            Task<Result<string * Usage option, InferError>>
