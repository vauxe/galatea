namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime

module FrameFit =

    let private progressFrontiers =
        let impossibleOldContent =
            Image
                { hash = String.replicate 64 "f"
                  mediaType = "image/png"
                  byteLength = Int64.MaxValue }

        let old = Input(Principal "substrate", [ impossibleOldContent ])

        [ [ old; Input(Principal "substrate", [ Oversized.reservedContent ]) ]
          [ old; Reply [ ReplyPart.Content Oversized.reservedContent ] ] ]

    // Input and reply are independently meaningful frontiers. Derive the smallest budget for each from Assemble,
    // then reserve the larger value so neither kind of semantic progress can be hidden by prefix elision.
    let requiredChars (genesis: Genesis) (standing: StandingMaterial) (catalog: ToolCatalogView) =
        let rec minimum events budget =
            match Assemble.assemble { chars = budget } genesis standing catalog events with
            | Fit _ -> budget
            | Overflow overflow when overflow.requiredChars > budget && overflow.requiredChars < Int32.MaxValue ->
                minimum events overflow.requiredChars
            | Overflow _ -> Int32.MaxValue

        progressFrontiers |> List.map (fun events -> minimum events 0) |> List.max

    let check (budget: FrameBudget) (genesis: Genesis) (standing: StandingMaterial) (catalog: ToolCatalogView) =
        let required = requiredChars genesis standing catalog

        if max 0 budget.chars >= required then
            Ok()
        else
            Error(
                sprintf
                    "standing frame plus each minimum semantic progress frontier requires %d chars, but the budget is %d"
                    required
                    budget.chars
            )

    let require budget genesis standing catalog =
        match check budget genesis standing catalog with
        | Ok() -> ()
        | Error reason -> invalidOp reason

    let guardMemory
        (blobs: BlobStore)
        (budget: unit -> FrameBudget)
        (genesis: Genesis)
        (standingForPinned: ContentPart list -> StandingMaterial)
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
                                    match check (budget ()) genesis (standingForPinned pinned) current with
                                    | Ok() -> return Ok()
                                    | Error reason -> return Error reason
                                | None -> return Error "tool catalog is not ready for FrameFit admission"
                    } }
