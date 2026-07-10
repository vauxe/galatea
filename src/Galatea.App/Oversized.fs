namespace Galatea.App

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// Lossless content admission. The caller supplies the real frame-fit predicate; this module owns no guessed threshold.
// Any rejected payload becomes one typed composite blob and one bounded marker, so the minimum representation has a
// fixed upper bound independent of the original part count.
module Oversized =

    [<Literal>]
    let private contentMediaType = "application/vnd.galatea.content+json"

    [<Literal>]
    let private responseMediaType = "application/vnd.galatea.model-response+json"

    let private prefix length (text: string) =
        let length = min length text.Length

        let safeLength =
            if length > 0 && length < text.Length && Char.IsHighSurrogate text.[length - 1] then
                length - 1
            else
                length

        text.Substring(0, safeLength)

    let private marker (reference: BlobRef) previewLength fullLength =
        sprintf
            "\n…[content preview %d/%d chars; full content: blob %s, %s, %d bytes; use recall scope:blob with this hash]\n"
            previewLength
            fullLength
            reference.hash
            reference.mediaType
            reference.byteLength

    let private responseMarker (reference: BlobRef) previewLength fullLength =
        sprintf
            "\n…[response text preview %d/%d chars at this position; full ordered response: blob %s, %s, %d bytes; use recall scope:blob with this hash]\n"
            previewLength
            fullLength
            reference.hash
            reference.mediaType
            reference.byteLength

    let private maximize total project fits =
        let mutable low = 0
        let mutable high = total
        let mutable best = None

        while low <= high do
            let middle = low + (high - low) / 2
            let candidate = project middle

            if fits candidate then
                best <- Some candidate
                low <- middle + 1
            else
                high <- middle - 1

        best

    let private validateImages (blobs: BlobStore) parts =
        let rec loop remaining =
            task {
                match remaining with
                | [] -> return ()
                | Text _ :: rest -> return! loop rest
                | Image reference :: rest ->
                    match! blobs.get reference with
                    | Some _ -> return! loop rest
                    | None -> return raise (InvalidOperationException "content references a missing image blob")
            }

        loop parts

    let private contentBlob (blobs: BlobStore) content =
        task {
            match content with
            | [ Text text ] ->
                let! reference = blobs.put "text/plain" (Text.Encoding.UTF8.GetBytes text)
                return reference, text
            | _ ->
                let bytes = content |> Json.serialize |> Text.Encoding.UTF8.GetBytes
                let! reference = blobs.put contentMediaType bytes
                return reference, Format.partsText content
        }

    let admitParts (blobs: BlobStore) (fits: ContentPart list -> bool) (content: ContentPart list) =
        task {
            do! validateImages blobs content

            if fits content then
                return Some content
            else
                let! reference, rendered = contentBlob blobs content

                let project preview =
                    [ Text(prefix preview rendered + marker reference preview rendered.Length) ]

                if fits (project 0) then
                    return maximize rendered.Length project fits
                else
                    return None
        }

    let private coalesceTextRuns parts =
        let output = Collections.Generic.List<ModelResponsePart>()
        let text = Text.StringBuilder()

        let flushText () =
            if text.Length > 0 then
                output.Add(ModelText(text.ToString()))
                text.Clear() |> ignore

        for part in parts do
            match part with
            | ModelText value -> text.Append value |> ignore
            | ModelToolCall _ ->
                flushText ()
                output.Add part

        flushText ()
        List.ofSeq output

    let private responseProjection reference response preview =
        let mutable remaining = preview

        let parts =
            response.parts
            |> coalesceTextRuns
            |> List.map (function
                | ModelText text ->
                    let admitted = min remaining text.Length
                    remaining <- remaining - admitted
                    ModelText(prefix admitted text + responseMarker reference admitted text.Length)
                | ModelToolCall call -> ModelToolCall call)

        { response with parts = parts }

    let admitResponse (blobs: BlobStore) (fits: ModelResponse -> bool) (response: ModelResponse) =
        task {
            if fits response then
                return Some response
            else
                let totalText =
                    response.parts
                    |> List.sumBy (function
                        | ModelText text -> int64 text.Length
                        | ModelToolCall _ -> 0L)
                    |> min (int64 Int32.MaxValue)
                    |> int

                if totalText = 0 then
                    return None
                else
                    let bytes = response.parts |> Json.serialize |> Text.Encoding.UTF8.GetBytes
                    let! reference = blobs.put responseMediaType bytes

                    let project preview =
                        responseProjection reference response preview

                    if fits (project 0) then
                        return maximize totalText project fits
                    else
                        return None
        }

    let private admitText blobs fits make text =
        task {
            match! admitParts blobs (fun parts -> make (Format.partsText parts) |> fits) [ Text text ] with
            | Some parts -> return Some(make (Format.partsText parts))
            | None -> return None
        }

    let admitOutcome (blobs: BlobStore) (fits: ToolOutcome -> bool) (outcome: ToolOutcome) =
        task {
            match outcome with
            | Uncertain { evidence = Some evidence } ->
                match! blobs.get evidence with
                | Some _ -> ()
                | None -> raise (InvalidOperationException "uncertainty references missing evidence")
            | _ -> ()

            match outcome with
            | Returned content ->
                match! admitParts blobs (Returned >> fits) content with
                | Some admitted -> return Some(Returned admitted)
                | None -> return None
            | Refused refusal ->
                let normalized =
                    if refusal.code.Length <= 128 then
                        refusal
                    else
                        { code = "oversized_code"
                          detail = "code=" + refusal.code + "\ndetail=" + refusal.detail }

                return!
                    admitText blobs fits (fun detail -> Refused { normalized with detail = detail }) normalized.detail
            | Uncertain uncertainty ->
                let normalized =
                    if uncertainty.code.Length <= 128 then
                        uncertainty
                    else
                        { uncertainty with
                            code = "oversized_code"
                            detail = "code=" + uncertainty.code + "\ndetail=" + uncertainty.detail }

                match!
                    admitText blobs fits (fun detail -> Uncertain { normalized with detail = detail }) normalized.detail
                with
                | Some admitted -> return Some admitted
                | None ->
                    match normalized.evidence with
                    | None -> return None
                    | Some evidence ->
                        let detail =
                            normalized.detail + "\nevidence: " + Format.partsText [ Image evidence ]

                        return!
                            admitText
                                blobs
                                fits
                                (fun admittedDetail ->
                                    Uncertain
                                        { normalized with
                                            detail = admittedDetail
                                            evidence = None })
                                detail
        }

    // The exact worst-case handle-shaped outcome reserved before a model reply with tool calls is accepted.
    let reservedOutcome =
        let reference =
            { hash = String.replicate 64 "f"
              mediaType = contentMediaType
              byteLength = Int64.MaxValue }

        Uncertain
            { stage = ResponseReceived
              code = String.replicate 128 "x"
              detail = marker reference 0 Int32.MaxValue
              evidence = None }
