namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime

module FrameFit =

    let private maximumSequence = SemanticSeq Int64.MaxValue

    let private maximumCut =
        Some
            { first = SemanticSeq 1L
              last = SemanticSeq(Int64.MaxValue - 1L) }

    // Input and reply are independently meaningful frontiers. Measure their bounded worst cases directly: maximal
    // source/elision coordinates, the maximal semantic principal, and the canonical minimal lossless content handle.
    // This is a uniform future reserve, not an estimate derived from one short synthetic history.
    let requiredUnits (genesis: Genesis) (standing: StandingMaterial) (catalog: ToolCatalogView) =
        let prompt event =
            { system = Assemble.frameSystem genesis standing
              elision = maximumCut
              recent = [ Assemble.projectEventAt maximumSequence event ]
              catalog = catalog
              basedOn = maximumSequence
              frameDigest = Digest "" }

        [ Input(Principal(String.replicate Principal.maxUtf8Bytes "p"), [ Oversized.reservedContent ])
          Reply [ ReplyPart.Content Oversized.reservedContent ] ]
        |> List.map (prompt >> Assemble.frameMeasure)
        |> List.max

    let check
        (admissionCapacity: FrameBudget)
        (genesis: Genesis)
        (standing: StandingMaterial)
        (catalog: ToolCatalogView)
        =
        let required = requiredUnits genesis standing catalog

        if int64 (max 0 admissionCapacity.units) >= required then
            Ok()
        else
            Error(
                sprintf
                    "standing frame plus the bounded semantic progress reserve requires %d measure units; the admission capacity provides %d"
                    required
                    admissionCapacity.units
            )

    let require admissionCapacity genesis standing catalog =
        match check admissionCapacity genesis standing catalog with
        | Ok() -> ()
        | Error reason -> invalidOp reason

    let guardMemory
        (blobs: BlobStore)
        (admissionCapacity: FrameBudget)
        (genesis: Genesis)
        (catalog: unit -> ToolCatalogView option)
        (memory: CuratedMemory)
        : CuratedMemory =
        let rec validateImages parts =
            task {
                match parts with
                | [] -> return Ok()
                | Text _ :: rest -> return! validateImages rest
                | Image image :: rest
                | Referenced { blob = image } :: rest ->
                    try
                        match! blobs.find image.hash with
                        | Some(actual, _) when actual = image -> return! validateImages rest
                        | _ -> return Error "memory content handle does not match a durable blob"
                    with error ->
                        return Error("memory content blob failed integrity validation: " + error.Message)
            }

        { memory with
            validate =
                fun edit ->
                    task {
                        match! memory.validate edit with
                        | Error reason -> return Error reason
                        | Ok() ->
                            let content =
                                match edit with
                                | Upsert(_, parts, _) -> parts
                                | Retire _ -> []

                            match! validateImages content with
                            | Error reason -> return Error reason
                            | Ok() ->
                                let! pinned = memory.previewPinned edit

                                match catalog () with
                                | Some current ->
                                    match check admissionCapacity genesis (StandingMaterial pinned) current with
                                    | Ok() -> return Ok()
                                    | Error reason -> return Error reason
                                | None -> return Error "tool catalog is not ready for FrameFit admission"
                    } }

// Provider token counts are observations, not Core semantics. Each runtime session keeps one small calibration over
// its completed calls; the admission capacity remains the hard boundary and caps every preferred value.
module FrameSizing =

    type Estimator =
        { preferred: unit -> FrameBudget
          observe: ModelFrame -> ModelUsage -> unit }

    let create (admissionCapacity: FrameBudget) (contextTarget: int option) : Estimator =
        let capacityUnits = max 0 admissionCapacity.units
        let mutable measured = 0M
        let mutable tokens = 0M
        let mutable preferred = capacityUnits

        let observe frame usage =
            match contextTarget with
            | Some target when target > 0 && usage.totalInputTokens > 0L ->
                measured <- measured + decimal (Assemble.frameMeasure frame)
                tokens <- tokens + decimal usage.totalInputTokens

                let projected =
                    Decimal.Floor(decimal target * measured / tokens)
                    |> min (decimal capacityUnits)
                    |> max 0M
                    |> int

                preferred <- projected
            | _ -> ()

        { preferred = fun () -> { units = preferred }
          observe = observe }
