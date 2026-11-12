module Galatea.App.WorkspaceResponseFixtures

open System
open Expecto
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

    Galatea.Protocol.HostJson.serializeToElement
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
    Galatea.Protocol.HostJson.serializeToElement
        {| path = path
           items = [||]
           repository = (None: string option)
           cursor = (None: string option)
           complete = true |}

let decoded operation data =
    Galatea.Protocol.WorkspaceResponse.decode operation data
    |> Result.defaultWith (fun error -> failtest error)

let captured token path text =
    match decoded Galatea.Protocol.WorkspaceOperation.Capture (captureFile token path text) with
    | Galatea.Protocol.WorkspaceReply.Capture value -> value
    | _ -> failtest "Expected captured content."

let notification operation id data =
    // Use the wire boundary for malformed fixtures as well as successful responses.
    let wire =
        JsonSerializer.Serialize
            {| kind = "workspace"
               id = id
               operation = Galatea.Protocol.WorkspaceOperation.name operation
               items = data |}

    Galatea.Protocol.ClientProtocol.decode 2_000_000 wire
    |> Result.defaultWith (fun error -> failtest error)

let forRequest id (request: Galatea.Protocol.Request option) (data: JsonElement) =
    let operation =
        match request with
        | Some(Galatea.Protocol.Request.Workspace(_, request)) ->
            Galatea.Protocol.WorkspaceAction.operation request.action
        | _ ->
            // Late fixture replies have no pending request; their shape identifies the fixture kind.
            if fst (data.TryGetProperty "source_verified") then
                Galatea.Protocol.WorkspaceOperation.Capture
            elif fst (data.TryGetProperty "file_byte_length") then
                Galatea.Protocol.WorkspaceOperation.Preview
            elif fst (data.TryGetProperty "total_bytes") then
                Galatea.Protocol.WorkspaceOperation.GitDiff
            elif fst (data.TryGetProperty "hits") then
                Galatea.Protocol.WorkspaceOperation.Search
            elif fst (data.TryGetProperty "entries") then
                Galatea.Protocol.WorkspaceOperation.GitStatus
            elif fst (data.TryGetProperty "created") then
                Galatea.Protocol.WorkspaceOperation.Mkdir
            else
                Galatea.Protocol.WorkspaceOperation.List

    notification operation id data

/// Decode wire-shaped test inputs before exercising client transitions.
let query operation fields state =
    JsonFixture.objectValue fields
    |> JsonFixture.withRequestHead "workspace" [ "operation", Galatea.Protocol.WorkspaceOperation.name operation ]
    |> Galatea.Protocol.WorkspaceAction.decode
    |> Result.defaultWith failwith
    |> fun action -> Galatea.Tui.ClientState.workspace action state

let request id operation fields =
    Galatea.Protocol.Request.Workspace(
        id,
        JsonFixture.objectValue fields
        |> JsonFixture.withRequestHead "workspace" [ "operation", Galatea.Protocol.WorkspaceOperation.name operation ]
        |> Galatea.Protocol.WorkspaceRequest.decode
        |> Result.defaultWith failwith
    )
