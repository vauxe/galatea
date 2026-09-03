namespace Galatea.App

open System
open Galatea.App.ProviderProtocol

module ProviderFormat =

    // Anthropic and OpenAI both require this shape for published tool names.
    let isValidToolName (name: string) =
        name.Length >= 1
        && name.Length <= 64
        && name
           |> Seq.forall (fun character -> Char.IsAsciiLetterOrDigit character || character = '_' || character = '-')

    let isImageMediaType =
        function
        | "image/png"
        | "image/jpeg"
        | "image/gif"
        | "image/webp" -> true
        | _ -> false

    let isAudioMediaType (mediaType: string) =
        mediaType.Length > "audio/".Length
        && mediaType.Length <= 256
        && mediaType.StartsWith("audio/", StringComparison.Ordinal)

    let renderParts (parts: ContentPart list) =
        parts |> List.map ContentPart.render |> String.concat ""
