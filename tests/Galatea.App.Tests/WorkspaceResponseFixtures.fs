module Galatea.App.WorkspaceResponseFixtures

open System
open System.Security.Cryptography
open System.Text
open System.Text.Json

let digest (text: string) =
    SHA256.HashData(Encoding.UTF8.GetBytes text) |> Convert.ToHexStringLower

let captureFile token path (text: string) =
    JsonSerializer.SerializeToElement
        {| token = token
           digest = digest text
           media_type = "text/plain"
           byte_length = Encoding.UTF8.GetByteCount text
           preview = text
           preview_truncated = false
           preview_unavailable = false
           path = path
           range_start = 0
           range_end = Encoding.UTF8.GetByteCount text
           source_version = digest text
           source_verified = true |}

let captureText token (text: string) (source: JsonElement) =
    let version =
        match source.TryGetProperty "version" with
        | true, value -> value.GetString() |> Option.ofObj
        | _ -> None

    JsonSerializer.SerializeToElement
        {| token = token
           digest = digest text
           media_type = "text/plain; charset=utf-8"
           byte_length = Encoding.UTF8.GetByteCount text
           preview = text
           preview_truncated = false
           preview_unavailable = false
           source = source
           source_version = version
           source_verified = false |}

let emptyDirectory path =
    JsonSerializer.SerializeToElement
        {| path = path
           items = [||]
           repository = (None: string option)
           cursor = (None: string option)
           complete = true |}
