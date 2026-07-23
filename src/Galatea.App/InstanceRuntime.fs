namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime

// The root process and each spawned child differ in lifecycle and tool surface, but run the same bounded Runtime loop.
// Keep that shared execution policy and LoopEnv assembly in one place so their safety wiring cannot drift.
module InstanceRuntime =

    type Settings =
        { blobs: BlobStore
          clock: Clock
          admissionCapacity: FrameBudget
          contextTarget: int option
          modelTimeout: TimeSpan
          reconcileTimeout: TimeSpan
          maxCadenceSteps: int
          authorities: AuthoritySet }

    type Environment =
        { storeDir: string
          model: ModelClient
          tools: ToolRuntime
          output: OutputSink
          genesis: Genesis
          memory: CuratedMemory
          recordUsage: ModelUsage option -> unit
          report: RuntimeStatus -> unit }

    let createEnvironment (settings: Settings) (environment: Environment) : LoopEnv =
        let frameSizing =
            FrameSizing.create settings.admissionCapacity settings.contextTarget

        { storeDir = environment.storeDir
          model = environment.model
          tools = environment.tools
          output = environment.output
          clock = settings.clock
          admissionCapacity = settings.admissionCapacity
          preferredCapacity = frameSizing.preferred
          observeUsage =
            fun frame usage ->
                environment.recordUsage usage
                usage |> Option.iter (frameSizing.observe frame)
          genesis = environment.genesis
          standing = FileMemory.standing environment.memory
          providerAuthorityRevision = settings.authorities.providerRevision
          toolAuthorityRevision = settings.authorities.toolRevision
          modelTimeout = settings.modelTimeout
          reconcileTimeout = settings.reconcileTimeout
          maxCadenceSteps = settings.maxCadenceSteps
          admitContent = Oversized.admitParts settings.blobs
          admitResponse = Oversized.admitResponse settings.blobs
          admitOutcome = Oversized.admitOutcome settings.blobs
          responseReservation = Oversized.reservedContent
          outcomeReservation = Oversized.reservedOutcome
          outcomeProjection = InstanceProjection.outcome environment.memory environment.storeDir
          report = environment.report }
