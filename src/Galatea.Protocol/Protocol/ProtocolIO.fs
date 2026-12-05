namespace Galatea.Protocol

open System.Text.Json
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module Protocol =
    let private validate request =
        result {
            match request with
            | Request.Message message ->
                do!
                    check
                        (int64 (Utf8.byteCount message.text) <= ClientLimits.maxMessageUtf8Bytes)
                        "$.args.text exceeds the message byte limit."

                match message.target with
                | MessageTarget.Selector(selector, setup) ->
                    let! _ = RequestChecks.identity "$.session" selector
                    do! SessionSetup.validate setup
                | MessageTarget.Session session ->
                    let! _ = RequestChecks.identity "$.session_id" session
                    ()

                match message.admission with
                | MessageAdmission.RequireIdle(Some overrides) ->
                    do!
                        check
                            (overrides.max_budget |> Option.forall (fun limit -> limit > 0L))
                            "$.idle_overrides.max_budget must be positive."

                    let! _ = traverseOption BindingRequest.validate overrides.binding
                    ()
                | _ -> ()

                return request
            | Request.Answer(_, session, question, text) ->
                do! RequestChecks.answer session question text
                return request
            | Request.Rename(id, rename) ->
                let! session = RequestChecks.identity "$.session_id" rename.session_id
                return Request.Rename(id, { rename with session_id = session })
            | Request.SubscribeSession(_, target)
            | Request.GetSession(_, target) ->
                let! _ = RequestChecks.identity "$.args.target" target
                return request
            | Request.ContinueSession(_, workdir) ->
                do! check (System.IO.Path.IsPathFullyQualified workdir) "$.args.workdir must be absolute."
                return request
            | Request.Subscribe(_, session) ->
                let! _ = traverseOption (RequestChecks.identity "$.session_id") session
                return request
            | Request.DeleteSession(_, session, _) ->
                let! _ = RequestChecks.identity "$.session_id" session
                return request
            | Request.Btw(_, session, question) ->
                let! _ = RequestChecks.identity "$.session_id" session

                let! _ =
                    RequestChecks.boundedText "$.question" ClientLimits.maxQuestionUtf8Bytes question

                return request
            | Request.Sessions(id, query) ->
                let! query = SessionsQuery.validate query
                return Request.Sessions(id, query)
            | Request.Control(id, control) ->
                let! control = ControlRequest.validate control
                return Request.Control(id, control)
            | Request.ReadHistory(id, history) ->
                let! history = HistoryRead.validate history
                return Request.ReadHistory(id, history)
            | Request.Settings(id, settings) ->
                let! settings = SettingsRequest.validate settings
                return Request.Settings(id, settings)
            | Request.Profile(id, profile) ->
                let! profile = ProfileRequest.validate profile
                return Request.Profile(id, profile)
            | Request.Worktree(id, req) ->
                let! req = WorktreeRequest.validate req
                return Request.Worktree(id, req)
            | Request.GroupPreset(id, group_preset) ->
                let! group_preset = GroupPresetRequest.validate group_preset
                return Request.GroupPreset(id, group_preset)
            | Request.Group(id, group) ->
                let! group = GroupRequest.validate group
                return Request.Group(id, group)
            | Request.HostStatus _
            | Request.QuitAgent _ -> return request
        }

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

    /// Reads `id` first, so that every later failure names the request it belongs to.
    let private decodeRoot (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            problem None "$ must be an object"
        else
            match StrictJson.uniqueProperty "id" root |> Result.bind readId with
            | Error text -> problem None text
            | Ok id ->
                match
                    JsonCodec.decode FrameCodec.request root
                    |> Result.mapError string
                    |> Result.bind validate
                with
                | Ok request -> Ok request
                | Error text -> problem (Some id) text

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
