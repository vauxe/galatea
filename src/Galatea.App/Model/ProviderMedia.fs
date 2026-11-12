namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime
open JsonValue
open ProviderJson

module internal ProviderMedia =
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
                raise (
                    ProviderErrors.local
                        ProviderErrorKind.RequestTooLarge
                        "Media in this request exceeds the content byte limit."
                )

            remaining <- remaining - length
            resolve reference

    let private image
        (configuration: ProviderConfiguration)
        policy
        requestedDetail
        (resolve: ExactContentRef -> Result<byte[], string>)
        reference
        =
        let imageInput, _ = ModelCapabilities.image configuration configuration.model

        if not imageInput then
            raise (
                ProviderErrors.local
                    ProviderErrorKind.InvalidRequest
                    "The selected model does not support image inputs."
            )

        let bytes =
            resolve reference
            |> Result.defaultWith (fun detail -> raise (ProviderErrors.local ProviderErrorKind.InvalidRequest detail))

        if
            bytes.LongLength <> ExactContentRef.byteLength reference
            || ContentDigest.compute bytes <> ExactContentRef.digest reference
        then
            raise (ProviderErrors.local ProviderErrorKind.InvalidRequest "Stored media does not match its reference.")

        let detail = ImageDetailPolicy.resolve policy requestedDetail

        try
            ImagePreparation.prepare detail bytes, detail
        with
        | ImagePreparation.SizeLimitExceeded detail ->
            raise (ProviderErrors.local ProviderErrorKind.RequestTooLarge detail)
        | failure -> raise (ProviderErrors.local ProviderErrorKind.InvalidRequest failure.Message)

    let blocks (configuration: ProviderConfiguration) policy resolve attribution content =
        let dialect = ProviderKind.dialect configuration.kind

        let textBlock value =
            node
                [ "type",
                  text (
                      if dialect = ProviderDialect.Responses then
                          "input_text"
                      else
                          "text"
                  )
                  "text", text value ]

        [ yield!
              attribution
              |> Option.map (textBlock >> List.singleton)
              |> Option.defaultValue []
          for part in AgentContent.parts content do
              match part with
              | ContentPart.Text value -> yield textBlock (ExactText.value value)
              | ContentPart.Reference reference -> yield textBlock (ExactContentRef.describe reference)
              | ContentPart.Media reference
              | ContentPart.Image(reference, _) ->
                  yield textBlock (ExactContentRef.describe reference)

                  if
                      not (
                          List.contains
                              (ExactContentRef.mediaType reference)
                              [ "image/png"; "image/jpeg"; "image/gif"; "image/webp" ]
                      )
                  then
                      yield textBlock "This adapter cannot present this media type; use the retained content reference."
                  else
                      let requested =
                          match part with
                          | ContentPart.Image(_, detail) -> detail
                          | _ -> ImageDetail.High

                      let prepared, detail = image configuration policy requested resolve reference
                      let media, data = prepared.mediaType, Convert.ToBase64String prepared.bytes
                      let detail = if detail = ImageDetail.Original then "original" else "high"

                      if
                          prepared.width <> prepared.sourceWidth
                          || prepared.height <> prepared.sourceHeight
                      then
                          yield
                              textBlock (
                                  sprintf
                                      "Image resized from %dx%d to %dx%d pixels."
                                      prepared.sourceWidth
                                      prepared.sourceHeight
                                      prepared.width
                                      prepared.height
                              )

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
                                    "image_url",
                                    node [ "url", text ("data:" + media + ";base64," + data); "detail", text detail ] ]
                      | _ ->
                          yield
                              node
                                  [ "type", text "input_image"
                                    "image_url", text ("data:" + media + ";base64," + data)
                                    "detail", text detail ] ]

    let value configuration policy resolve source body =
        if hasMedia body then
            blocks configuration policy resolve (source |> Option.map InputSource.header) body
            |> List.map (fun value -> value :> System.Text.Json.Nodes.JsonNode)
            |> array
            :> System.Text.Json.Nodes.JsonNode
        else
            text (
                source
                |> Option.map (fun source -> sourceText source body)
                |> Option.defaultWith (fun () -> Content.preview body)
            )
