namespace Galatea.Protocol

open System.Text.Json
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module Protocol =
    let private readId =
        function
        | ValueSome(value: JsonElement) when value.ValueKind = JsonValueKind.String ->
            StrictJson.text value
            |> ofOption "$.id must be valid text."
            |> Result.bind (RequestChecks.identity "$.id")
        | ValueSome _ -> Error "$.id has the wrong value type"
        | ValueNone -> Error "$.id is required"

    let private problem id text =
        Error
            {
                owner = ProblemOwner.ofRequest id
                code = ProblemCode.InvalidRequest
                text = text
            }

    /// Recover a unique correlation ID when decoding a request fails.
    let private decodeRoot (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            problem None "$ must be an object"
        else
            match JsonCodec.decode FrameCodec.request root with
            | Ok request -> Ok request
            | Error failure ->
                match StrictJson.uniqueProperty "id" root |> Result.bind readId with
                | Error text -> problem None text
                | Ok id -> problem (Some id) (string failure)

    let decode maximumBytes (line: string) : Result<Request, ProtocolProblem> =
        match
            RequestChecks.parseLine
                maximumBytes
                "Input is not valid UTF-8 text."
                "Input line exceeds its byte limit."
                line
        with
        | Error detail -> problem None detail
        | Ok document ->
            use document = document
            decodeRoot document.RootElement

    let encode = JsonCodec.encodeToString FrameCodec.server
    let encodeStatus = JsonCodec.encodeToString ProtocolCodecs.hostStatusSnapshot
    let encodeWorktreeReply = JsonCodec.encodeToString ProtocolCodecs.worktreeReply
