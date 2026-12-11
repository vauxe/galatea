namespace Galatea.Agent

open Galatea.Core
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks

// Shared Session settings, assistant turns, and scripted model, linked into the Agent and App test projects.

module internal ModelFixture =
    /// Settings for a Session in `/work`; tests vary only the model, tools, and permission mode.
    let settings model tools mode : Settings =
        {
            providerProfile = None
            instructions = None
            model = model
            effort = None
            profile = None
            rawPrompt = false
            workspace = Workspace.Dir("/work", WorkspaceAccess.ReadWrite)
            extraDirs = []
            tools = Set.ofList tools
            mode = mode
            escalation = EscalationPolicy.Auto
        }

    /// A text turn that stops for tool use exactly when it calls tools.
    let turn model text calls usage : AssistantTurn =
        {
            model = model
            parts = [ Part.Text text ]
            calls = calls
            reasoning = None
            native = None
            usage = usage
            stop =
                (if List.isEmpty calls then
                     StopReason.Natural
                 else
                     StopReason.ToolUse)
        }

    /// A scripted model: each request is answered by the next responder, which sees the request.
    /// An answered request first streams `delta`.
    type FakeModel(delta: string) =
        let responders =
            ConcurrentQueue<bool * (ModelRequest -> CancellationToken -> Task<Result<AssistantTurn, ProviderError>>)>()

        let requests = ConcurrentQueue<ModelRequest>()
        let enqueue emitDelta respond = responders.Enqueue(emitDelta, respond)

        member _.Requests = List.ofSeq requests

        member _.Reply(respond: ModelRequest -> AssistantTurn) =
            enqueue true (fun request _ -> Task.FromResult(Ok(respond request)))

        member _.ReplyAsync respond =
            enqueue true (fun request cancellation ->
                task {
                    let! answer = respond request cancellation
                    return Ok answer
                })

        member _.Fail(error: ProviderError) =
            enqueue error.started (fun _ _ -> Task.FromResult(Error error))

        member _.Block() =
            enqueue true (fun _ cancellation ->
                task {
                    do! Task.Delay(Timeout.Infinite, cancellation)

                    return
                        Error
                            {
                                kind = ProviderErrorKind.Other
                                message = "unreachable"
                                started = false
                                retryOverride = None
                                retryAfter = None
                            }
                })

        member _.Adapter =
            {
                stream =
                    fun request emit cancellation ->
                        requests.Enqueue request

                        match responders.TryDequeue() with
                        | true, (emitDelta, respond) ->
                            if emitDelta then
                                emit false delta

                            respond request cancellation
                        | _ ->
                            Task.FromResult(
                                Error
                                    {
                                        kind = ProviderErrorKind.Other
                                        message = "No scripted reply."
                                        started = false
                                        retryOverride = None
                                        retryAfter = None
                                    }
                            )
            }
