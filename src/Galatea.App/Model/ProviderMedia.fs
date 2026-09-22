namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime
open ProviderJson

module internal ProviderMedia =
    let hasMedia content =
        AgentContent.content content
        |> List.exists (function
            | ContentPart.Media _ -> true
            | _ -> false)

    let bounded maximumBytes resolve =
        let mutable remaining = maximumBytes

        fun reference ->
            let length = ExactContentRef.byteLength reference

            if length > remaining then
                raise (ProviderHttp.ProviderTooLarge "Media in this request exceeds the content byte limit.")

            remaining <- remaining - length
            resolve reference

    let private image (resolve: ExactContentRef -> Result<byte[], string>) reference =
        let media = ExactContentRef.mediaType reference

        if not (List.contains media [ "image/png"; "image/jpeg"; "image/gif"; "image/webp" ]) then
            raise (InvalidRequest("Unsupported model media type: " + media))

        let bytes =
            resolve reference
            |> Result.defaultWith (fun detail -> raise (InvalidRequest detail))

        if
            bytes.LongLength <> ExactContentRef.byteLength reference
            || ContentDigest.compute Int64.MaxValue bytes |> require
               <> ExactContentRef.digest reference
        then
            raise (InvalidRequest "Stored media does not match its reference.")

        media, Convert.ToBase64String bytes

    let private description reference =
        let preview =
            ExactContentRef.preview reference
            |> Option.map ExactText.value
            |> Option.defaultValue ""

        sprintf
            "[content sha256:%s; %d bytes; %s]\n%s"
            (ExactContentRef.digest reference |> ContentDigest.toText)
            (ExactContentRef.byteLength reference)
            (ExactContentRef.mediaType reference)
            preview

    let blocks dialect resolve attribution content =
        let textBlock value =
            node
                [ "type", text (if dialect = "responses" then "input_text" else "text")
                  "text", text value ]

        [ yield!
              attribution
              |> Option.map (textBlock >> List.singleton)
              |> Option.defaultValue []
          for part in AgentContent.content content do
              match part with
              | ContentPart.Text value -> yield textBlock (ExactText.value value)
              | ContentPart.Reference reference -> yield textBlock (description reference)
              | ContentPart.Media reference ->
                  yield textBlock (description reference)

                  if
                      not (
                          List.contains
                              (ExactContentRef.mediaType reference)
                              [ "image/png"; "image/jpeg"; "image/gif"; "image/webp" ]
                      )
                  then
                      yield textBlock "This adapter cannot present this media type; use the retained content reference."
                  else
                      let media, data = image resolve reference

                      match dialect with
                      | "messages" ->
                          yield
                              node
                                  [ "type", text "image"
                                    "source",
                                    node [ "type", text "base64"; "media_type", text media; "data", text data ] ]
                      | "chat" ->
                          yield
                              node
                                  [ "type", text "image_url"
                                    "image_url", node [ "url", text ("data:" + media + ";base64," + data) ] ]
                      | _ ->
                          yield
                              node
                                  [ "type", text "input_image"
                                    "image_url", text ("data:" + media + ";base64," + data) ] ]

    let value dialect resolve source body =
        if hasMedia body then
            blocks dialect resolve (source |> Option.map sourceHeader) body
            |> List.map (fun value -> value :> System.Text.Json.Nodes.JsonNode)
            |> array
            :> System.Text.Json.Nodes.JsonNode
        else
            text (
                source
                |> Option.map (fun source -> sourceText source body)
                |> Option.defaultWith (fun () -> Content.preview body)
            )
