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

    // Input and reply are independently meaningful frontiers. Charge their bounded worst cases directly: maximal
    // source/elision coordinates, the maximal semantic principal, and the canonical minimal lossless content handle.
    // This is a uniform future reserve, not an estimate derived from one short synthetic history.
    let requiredCodeUnits (genesis: Genesis) (standing: StandingMaterial) (catalog: ToolCatalogView) =
        let prompt event =
            { system = Assemble.frameSystem genesis standing
              elision = maximumCut
              recent = [ Assemble.projectEventAt maximumSequence event ]
              catalog = catalog
              basedOn = maximumSequence
              frameDigest = Digest "" }

        [ Input(Principal(String.replicate Principal.maxLength "p"), [ Oversized.reservedContent ])
          Reply [ ReplyPart.Content Oversized.reservedContent ] ]
        |> List.map (prompt >> Assemble.frameCharge)
        |> List.max

    let check (budget: FrameBudget) (genesis: Genesis) (standing: StandingMaterial) (catalog: ToolCatalogView) =
        let required = requiredCodeUnits genesis standing catalog

        if int64 (max 0 budget.codeUnits) >= required then
            Ok()
        else
            Error(
                sprintf
                    "standing frame plus the bounded semantic progress reserve requires %d UTF-16-based charge units; the budget provides %d"
                    required
                    budget.codeUnits
            )

    let require budget genesis standing catalog =
        match check budget genesis standing catalog with
        | Ok() -> ()
        | Error reason -> invalidOp reason

    let guardMemory
        (blobs: BlobStore)
        (budget: unit -> FrameBudget)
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
                                    match check (budget ()) genesis (StandingMaterial pinned) current with
                                    | Ok() -> return Ok()
                                    | Error reason -> return Error reason
                                | None -> return Error "tool catalog is not ready for FrameFit admission"
                    } }
