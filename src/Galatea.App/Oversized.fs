namespace Galatea.App

open System
open System.Threading.Tasks
open Galatea.Core

// Oversized tool output: a result too large for one attention view is preserved LOSSLESSLY in a content-addressed
// blob, and only a preview + the ref + an honest, actionable signal folds into the context — never a silent
// truncation the model might mistake for the whole, and never a fabricated success. ("too large" is a mechanical fact,
// like disk-full — an honest boundary, not a judgment.) The full stays recoverable from the blob.
module Oversized =

    [<Literal>]
    let private threshold = 16384 // chars; comfortably under the working frame budget, so an over-budget output is blob'd

    let bound (blobs: BlobStore) (outcome: ToolOutcome) : Task<ToolOutcome> =
        task {
            match outcome with
            | Refused _ -> return outcome
            | Returned parts ->
                let textLen =
                    parts
                    |> List.sumBy (function
                        | Text t -> t.Length
                        | _ -> 0) // a tool result is Text / Image; only text counts toward the bound

                if textLen <= threshold then
                    return outcome
                else
                    let fullText =
                        parts
                        |> List.choose (function
                            | Text t -> Some t
                            | _ -> None)
                        |> String.concat ""

                    let images =
                        parts
                        |> List.filter (function
                            | Image _ -> true
                            | _ -> false)

                    let! ref = blobs.put "text/plain" (Text.Encoding.UTF8.GetBytes fullText)
                    // Reserve room for the signal so the bounded result is ITSELF ≤ threshold — then bound is idempotent
                    // (double-wrapping can't yield a ref to a truncated preview). 256 covers the signal + 64-char hash.
                    let previewBudget = threshold - 256

                    let cut =
                        if Char.IsHighSurrogate fullText.[previewBudget - 1] then
                            previewBudget - 1
                        else
                            previewBudget // never split a surrogate pair

                    let preview = fullText.Substring(0, cut)

                    let signal =
                        sprintf
                            "\n…(output is %d chars — too large for one view; the full output is preserved at blob %s. Refine the command (grep / head / a slice) or read it in pieces.)"
                            fullText.Length
                            ref.hash

                    return Returned(Text(preview + signal) :: images)
        }

    // Wrap a tool handler so its result is bounded at the boundary (applied to external tools — fs / run / mcp / spawn).
    let wrap (blobs: BlobStore) (h: ToolRegistry.Handler) : ToolRegistry.Handler =
        fun args ->
            task {
                let! o = h args
                return! bound blobs o
            }
