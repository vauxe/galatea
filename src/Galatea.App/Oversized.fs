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

    let private referenced reference preview =
        Referenced { blob = reference; preview = preview }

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

    let private validateReferences (blobs: BlobStore) parts =
        let rec loop remaining =
            task {
                match remaining with
                | [] -> return ()
                | Text _ :: rest -> return! loop rest
                | Image reference :: rest
                | Referenced { blob = reference } :: rest ->
                    match! blobs.get reference with
                    | Some _ -> return! loop rest
                    | None -> return raise (InvalidOperationException "content references a missing or invalid blob")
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
            do! validateReferences blobs content

            if fits content then
                return Some content
            else
                let! reference, rendered = contentBlob blobs content

                let project preview =
                    [ referenced reference (prefix preview rendered) ]

                if fits (project 0) then
                    return maximize rendered.Length project fits
                else
                    return None
        }

    let private responseProjection reference response preview =
        let mutable remaining = preview
        let output = Collections.Generic.List<ModelResponsePart>()
        let contentRun = Collections.Generic.List<ContentPart>()

        let flushContent () =
            if contentRun.Count > 0 then
                let rendered = contentRun |> Seq.toList |> Format.partsText
                contentRun.Clear()

                if rendered <> "" then
                    let admitted = min remaining rendered.Length
                    remaining <- remaining - admitted
                    output.Add(ModelContent(referenced reference (prefix admitted rendered)))

        for part in response.parts do
            match part with
            | ModelContent content -> contentRun.Add content
            | ModelToolCall _ ->
                flushContent ()
                output.Add part

        flushContent ()

        { response with
            parts = List.ofSeq output }

    let admitResponse (blobs: BlobStore) (fits: ModelResponse -> bool) (response: ModelResponse) =
        task {
            do!
                response.parts
                |> List.choose (function
                    | ModelContent content -> Some content
                    | ModelToolCall _ -> None)
                |> validateReferences blobs

            if fits response then
                return Some response
            elif response.artifact.IsSome then
                return None
            else
                let totalPreview =
                    response.parts
                    |> List.sumBy (function
                        | ModelContent content -> int64 (ContentPart.render content).Length
                        | ModelToolCall _ -> 0L)
                    |> min (int64 Int32.MaxValue)
                    |> int

                if totalPreview = 0 then
                    return None
                else
                    let bytes = response.parts |> Json.serialize |> Text.Encoding.UTF8.GetBytes
                    let! reference = blobs.put responseMediaType bytes

                    let project preview =
                        responseProjection reference response preview

                    if fits (project 0) then
                        return maximize totalPreview project fits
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
            | Returned returned ->
                let withContent content =
                    Returned { returned with content = content }

                match! admitParts blobs (withContent >> fits) returned.content with
                | Some admitted -> return Some(withContent admitted)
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

    // The worst-case handle-shaped content reserved by standing-frame admission and variable-content admission. The
    // model-response media type is the longest composite type emitted here, so the same reservation safely covers
    // ordinary content blobs too.
    let reservedContent =
        Referenced
            { blob =
                { hash = String.replicate 64 "f"
                  mediaType = responseMediaType
                  byteLength = Int64.MaxValue }
              preview = "" }

    // The exact worst-case handle-shaped outcome reserved before a model reply with tool calls is accepted.
    let reservedOutcome =
        Uncertain
            { stage = ResponseReceived
              code = String.replicate 128 "x"
              detail = Format.partsText [ reservedContent ]
              evidence = None }
