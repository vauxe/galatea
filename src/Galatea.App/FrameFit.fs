namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime

module FrameFit =

    [<Literal>]
    let repairReserveChars = 2000

    let check (budget: FrameBudget) (genesis: Genesis) (catalog: ToolCatalogView) =
        let admitted = { chars = max 0 (budget.chars - repairReserveChars) }

        match Assemble.assemble admitted genesis catalog [] with
        | Fit _ -> Ok()
        | Overflow overflow ->
            Error(
                sprintf
                    "standing frame requires %d chars plus a %d-char repair reserve, but the budget is %d"
                    overflow.requiredChars
                    repairReserveChars
                    budget.chars
            )

    let require budget genesis catalog =
        match check budget genesis catalog with
        | Ok() -> ()
        | Error reason -> invalidOp reason

    let guardMemory
        (blobs: BlobStore)
        (budget: unit -> FrameBudget)
        (frameForPinned: ContentPart list -> Genesis)
        (catalog: unit -> ToolCatalogView option)
        (memory: CuratedMemory)
        : CuratedMemory =
        let rec validateImages parts =
            task {
                match parts with
                | [] -> return Ok()
                | Text _ :: rest -> return! validateImages rest
                | Image image :: rest ->
                    try
                        match! blobs.find image.hash with
                        | Some(actual, _) when actual = image -> return! validateImages rest
                        | _ -> return Error "memory image handle does not match a durable blob"
                    with error ->
                        return Error("memory image blob failed integrity validation: " + error.Message)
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
                                    match check (budget ()) (frameForPinned pinned) current with
                                    | Ok() -> return Ok()
                                    | Error reason -> return Error reason
                                | None -> return Error "tool catalog is not ready for FrameFit admission"
                    } }
