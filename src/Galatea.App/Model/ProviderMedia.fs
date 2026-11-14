namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime
open JsonValue
open ProviderJson

module internal ProviderMedia =
    let private failLocal kind detail =
        raise (ProviderErrors.local kind detail)

    let hasMedia content =
        AgentContent.parts content
        |> List.exists (function
            | ContentPart.Media _
            | ContentPart.Image _ -> true
            | _ -> false)

    let bounded maximumBytes resolve =
        let mutable remaining = maximumBytes

        fun reference ->
            let length = ExactContentRef.byteLength reference

            if length > remaining then
                failLocal ProviderErrorKind.RequestTooLarge "Media in this request exceeds the content byte limit."

            remaining <- remaining - length
            resolve reference

    let private image
        (configuration: ProviderConfiguration)
        policy
        requestedDetail
        (resolve: ExactContentRef -> Result<byte[], string>)
        reference
        =
        if not (fst (ModelCapabilities.image configuration configuration.model)) then
            failLocal ProviderErrorKind.InvalidRequest "The selected model does not support image inputs."

        let bytes =
            resolve reference
            |> Result.defaultWith (failLocal ProviderErrorKind.InvalidRequest)

        if
            bytes.LongLength <> ExactContentRef.byteLength reference
            || ContentDigest.compute bytes <> ExactContentRef.digest reference
        then
            failLocal ProviderErrorKind.InvalidRequest "Stored media does not match its reference."

        let detail = ImageDetailPolicy.resolve policy requestedDetail

        match ImagePreparation.tryPrepare detail bytes with
        | Ok prepared -> prepared, detail
        | Error(ImagePreparation.DecodeFailure.TooLarge reason) -> failLocal ProviderErrorKind.RequestTooLarge reason
        | Error(ImagePreparation.DecodeFailure.Invalid reason) -> failLocal ProviderErrorKind.InvalidRequest reason

    let blocks (configuration: ProviderConfiguration) policy resolve attribution content =
        let dialect = ProviderKind.dialect configuration.kind

        let blockType =
            if dialect = ProviderDialect.Responses then
                "input_text"
            else
                "text"

        let textBlock value =
            node [ "type", text blockType; "text", text value ]

        [ yield! attribution |> Option.map textBlock |> Option.toList
          for part in AgentContent.parts content do
              match part with
              | ContentPart.Text value -> yield textBlock (ExactText.value value)
              | ContentPart.Reference reference -> yield textBlock (ExactContentRef.describe reference)
              | ContentPart.Media reference
              | ContentPart.Image(reference, _) ->
                  yield textBlock (ExactContentRef.describe reference)

                  match ExactContentRef.mediaType reference with
                  | "image/png"
                  | "image/jpeg"
                  | "image/gif"
                  | "image/webp" ->
                      let requested =
                          match part with
                          | ContentPart.Image(_, detail) -> detail
                          | _ -> ImageDetail.High

                      let prepared, detail = image configuration policy requested resolve reference
                      let media, data = prepared.mediaType, Convert.ToBase64String prepared.bytes
                      let dataUrl = $"data:%s{media};base64,%s{data}"
                      let detail = if detail = ImageDetail.Original then "original" else "high"

                      if
                          prepared.width <> prepared.sourceWidth
                          || prepared.height <> prepared.sourceHeight
                      then
                          yield
                              textBlock
                                  $"Image resized from %d{prepared.sourceWidth}x%d{prepared.sourceHeight} to %d{prepared.width}x%d{prepared.height} pixels."

                      match dialect with
                      | ProviderDialect.Messages ->
                          yield
                              node
                                  [ "type", text "image"
                                    "source",
                                    node [ "type", text "base64"; "media_type", text media; "data", text data ] ]
                      | ProviderDialect.Chat ->
                          yield
                              node
                                  [ "type", text "image_url"
                                    "image_url", node [ "url", text dataUrl; "detail", text detail ] ]
                      | _ -> yield node [ "type", text "input_image"; "image_url", text dataUrl; "detail", text detail ]
                  | _ ->
                      yield textBlock "This adapter cannot present this media type; use the retained content reference." ]

    let value configuration policy resolve source body =
        if hasMedia body then
            blocks configuration policy resolve (Option.map InputSource.header source) body
            |> List.map (fun value -> value :> System.Text.Json.Nodes.JsonNode)
            |> array
            :> System.Text.Json.Nodes.JsonNode
        else
            text (
                source
                |> Option.map (fun source -> sourceText source body)
                |> Option.defaultWith (fun () -> Content.preview body)
            )
