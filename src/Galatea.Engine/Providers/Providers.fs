namespace Galatea.Engine

open System
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open System.Collections.Concurrent
open System.Text
open Galatea.Core
open Galatea.Engine.ProviderCommon

[<NoEquality; NoComparison>]
type InferenceOptions =
    {
        model: string option
        fallbackModels: string list
        filesDir: string
        webSearch: bool option
        onPartialUsage: (Usage -> unit) option
        canContinue: (int64 -> bool) option
        onFallback: (ModelConfig -> string list -> ReplayScope -> int64 option) option
        sessionId: string option
        disableCache: bool
        jsonSchema: string option
        emitDelta: string -> unit
    }

[<Sealed; NoEquality; NoComparison>]
type ProviderDispatcher
    (
        home: string,
        config: AppConfig,
        ?handler: HttpMessageHandler,
        ?gate: SemaphoreSlim,
        ?issuer: string,
        ?clock: unit -> DateTimeOffset
    ) =
    let runtime =
        {
            http = createClient handler
            gate =
                gate
                |> Option.defaultWith (fun () ->
                    new SemaphoreSlim(config.maxConcurrentInfer, config.maxConcurrentInfer))
        }

    let accounts =
        ConcurrentDictionary<string, ChatGptAuthSession>(StringComparer.Ordinal)

    let accountPath (p: ProviderConfig) =
        IO.Path.GetFullPath(defaultArg p.authFile "chatgpt/default.json", IO.Path.GetFullPath home)

    let authorize (p: ProviderConfig) ct =
        task {
            match p.kind with
            | ProviderKind.ChatGpt ->
                let defaults = ChatGptAuth.options home p.authFile

                let opts =
                    { defaults with
                        handler = handler
                        issuer = defaultArg issuer defaults.issuer
                        clock = defaultArg clock defaults.clock
                    }

                let key = accountPath p

                let! activated =
                    match accounts.TryGetValue key with
                    | true, session -> Task.FromResult(Ok session)
                    | _ -> ChatGptAuth.activate opts ct

                match activated with
                | Error e -> return Error e
                | Ok session ->
                    let pinned = accounts.GetOrAdd(key, session)
                    let! token = pinned.authorize ct
                    return token |> Result.map (fun t -> Some t, pinned.accountDigest)
            | ProviderKind.OpenAI
            | ProviderKind.OpenAICompat
            | ProviderKind.Gemini
            | ProviderKind.Anthropic -> return resolveApiKey home p |> Result.map (fun k -> k, digest (defaultArg k ""))
        }

    let endpoint (p: ProviderConfig) =
        let defaultUrl =
            match p.kind with
            | ProviderKind.OpenAI
            | ProviderKind.ChatGpt -> ChatGptAuth.resource
            | ProviderKind.OpenAICompat -> ""
            | ProviderKind.Anthropic -> "https://api.anthropic.com"
            | ProviderKind.Gemini -> "https://generativelanguage.googleapis.com"

        match Uri.TryCreate(defaultArg p.baseUrl defaultUrl, UriKind.Absolute) with
        | true, NonNull uri when
            (uri.Scheme = "https" || (uri.Scheme = "http" && uri.IsLoopback))
            && uri.UserInfo = ""
            && uri.Fragment = ""
            && uri.Query = ""
            ->
            Ok(uri.AbsoluteUri.TrimEnd('/'))
        | _ -> Error $"Invalid or missing baseUrl for '{p.name}'. Use HTTPS or loopback HTTP."

    let lookup name =
        match config.models |> List.tryFind (fun m -> m.name = name) with
        | None -> Error $"Unknown model '{name}'."
        | Some m ->
            match config.providers |> List.tryFind (fun p -> p.name = m.provider) with
            | None -> Error $"Unknown provider '{m.provider}'."
            | Some p -> endpoint p |> Result.map (fun url -> p, m, url)

    let primary (opts: InferenceOptions) =
        opts.model
        |> Option.orElse config.defaultModel
        |> Option.orElseWith (fun () -> config.models |> List.tryHead |> Option.map _.name)

    let fingerprint (webSearch: bool) system (tools: ToolSpec list) =
        let specs =
            tools |> List.map (fun t -> t.name + "\000" + t.description + "\000" + t.schema)

        String.concat "\000" (system :: string webSearch :: specs) |> digest

    let replayScope (p: ProviderConfig) (model: ModelConfig) url prefix account =
        {
            provider = p.name
            model = model.model
            accountDigest = digest $"{Config.kindName p.kind}\000{url}\000{account}"
            prefixDigest = Some prefix
        }

    member internal _.Models = config.models

    member internal _.TargetScope opts system tools =
        primary opts
        |> Option.bind (lookup >> Result.toOption)
        |> Option.bind (fun (p, model, url) ->
            let account =
                match p.kind with
                | ProviderKind.ChatGpt ->
                    match accounts.TryGetValue(accountPath p) with
                    | true, session -> Some session.accountDigest
                    | false, _ -> None
                | ProviderKind.OpenAI
                | ProviderKind.OpenAICompat
                | ProviderKind.Anthropic
                | ProviderKind.Gemini ->
                    resolveApiKey home p
                    |> Result.toOption
                    |> Option.map (fun key -> digest (defaultArg key ""))

            account
            |> Option.map (
                replayScope p model url (fingerprint (defaultArg opts.webSearch model.webSearch) system tools)
            ))

    member internal _.Dispatch (opts: InferenceOptions) summary gateOverride (ctx: Context) (tools: ToolSpec list) ct =
        let primaryModel = primary opts

        let resolve name rest token =
            task {
                match lookup name with
                | Error e -> return Error(InferError.Other e)
                | Ok(p, model, url) ->
                    let search = defaultArg opts.webSearch model.webSearch
                    let prefix = fingerprint search ctx.systemPrefix tools

                    let request key scope markStarted =
                        {
                            model =
                                {
                                    config = model
                                    kind = p.kind
                                    key = key
                                    baseUrl = url
                                    scope = scope
                                }
                            context = ctx
                            tools = tools
                            image = loadImages opts.filesDir
                            webSearch = search
                            toolChoiceNone = summary
                            promptCacheKey = Option.map digest opts.sessionId
                            disableCache = opts.disableCache
                            continuationToken = None
                            jsonSchema = if summary then None else opts.jsonSchema
                            emitDelta =
                                fun s ->
                                    markStarted ()

                                    if not summary then
                                        opts.emitDelta s
                            markStarted = markStarted
                        }

                    let! auth = authorize p token

                    match auth with
                    | Error e -> return Error(InferError.Other e)
                    | Ok(key, account) ->
                        let scope = replayScope p model url prefix account

                        let threshold =
                            if Some name = primaryModel then
                                None
                            else
                                opts.onFallback |> Option.bind (fun select -> select model rest scope)

                        match threshold with
                        | Some n -> return Error(InferError.CompactAndRetry n)
                        | None -> return Ok(request key scope)
            }

        let prepare (req: ProviderRequest) =
            match req.model.kind with
            | ProviderKind.OpenAI
            | ProviderKind.ChatGpt
            | ProviderKind.OpenAICompat -> OpenAI.prepare req
            | ProviderKind.Anthropic -> Anthropic.prepare req
            | ProviderKind.Gemini -> Gemini.prepare req

        let candidates =
            match primaryModel with
            | Some m -> m :: opts.fallbackModels
            | None -> opts.fallbackModels

        let selected =
            { runtime with
                gate = defaultArg gateOverride runtime.gate
            }

        run selected resolve prepare (List.distinct candidates) opts.onPartialUsage opts.canContinue ct

    interface IDisposable with
        member _.Dispose() =
            runtime.http.Dispose()

            if gate.IsNone then
                runtime.gate.Dispose()

module Providers =
    let checkProviderCredential home provider =
        try
            resolveApiKey home provider |> Result.isOk
        with :? System.Text.DecoderFallbackException ->
            false

    let options filesDir =
        {
            model = None
            fallbackModels = []
            filesDir = filesDir
            webSearch = None
            onPartialUsage = None
            canContinue = None
            onFallback = None
            sessionId = None
            disableCache = false
            jsonSchema = None
            emitDelta = ignore
        }

    let listConfiguredModels (dispatcher: ProviderDispatcher) = dispatcher.Models

    let estimateTokens scope (ctx: Context) (tools: ToolSpec list) =
        let tokens (s: string) =
            (int64 (Encoding.UTF8.GetByteCount s) + 2L) / 3L

        let images (refs: MediaRef list) = int64 refs.Length * 1024L

        let cost =
            function
            | TurnBlock.Content(ContentBlock.Text s) -> tokens s
            | TurnBlock.Content(ContentBlock.Opaque(owner, s)) ->
                if Some owner <> scope then
                    0L
                else
                    // Native messages and signed calls have a portable copy in the same turn.
                    let native root =
                        match JsonPrimitives.tryGetString "type" root with
                        | Some("message" | "function_call") -> 0L
                        | Some "redacted_thinking" -> 0L
                        | Some "thinking" ->
                            JsonPrimitives.tryGetString "thinking" root
                            |> Option.map tokens
                            |> Option.defaultValue 0L
                        | Some("reasoning" | "thought") ->
                            JsonPrimitives.tryGetProperty "summary" root
                            |> Option.map (fun value -> tokens (value.GetRawText()))
                            |> Option.defaultValue 0L
                        | _ -> tokens s

                    JsonPrimitives.parseObject (ReadOnlyMemory(Encoding.UTF8.GetBytes s)) native
                    |> Result.defaultValue 0L
            | TurnBlock.Call c -> tokens c.id + tokens c.name + tokens c.args + 6L

        let message =
            function
            | Message.Prompt(_, s, i) -> tokens s + images i
            | Message.Model blocks -> List.sumBy cost blocks
            | Message.ToolResults results ->
                results
                |> List.sumBy (fun r -> tokens r.callId + tokens r.output.content + images r.output.images)

        tokens ctx.systemPrefix
        + tokens (defaultArg ctx.summary "")
        + List.sumBy (fun (t: ToolSpec) -> tokens t.name + tokens t.description + tokens t.schema + 8L) tools
        + List.sumBy
            (fun m ->
                let cost = message m

                match m with
                | Message.Model _ when cost = 0L -> 0L
                | Message.Model _
                | Message.Prompt _
                | Message.ToolResults _ -> cost + 4L)
            ctx.messages

    let internal inferWithGate (dispatcher: ProviderDispatcher) gate opts ctx tools ct =
        task {
            let! result = dispatcher.Dispatch opts false gate ctx tools ct
            return result |> Result.map (fun (value, _, _, _) -> value)
        }

    let infer dispatcher opts ctx tools ct =
        inferWithGate dispatcher None opts ctx tools ct

    let summarize (dispatcher: ProviderDispatcher) opts ctx tools ct =
        task {
            let prompt =
                "Summarize for continuation in four sections. Preserve the latest successful note.\nGoal & Verbatim Constraints\nLocked Decisions & Rejected Dead Ends\nModified Files / Git Anchors / Verified Test Refs\nNext Concrete Step"

            let prefix =
                { ctx with
                    messages = ctx.messages @ [ Message.Prompt(Notice, prompt, []) ]
                }

            let! result = dispatcher.Dispatch opts true None prefix tools ct

            return
                result
                |> Result.bind (fun ((turn, usage), _, _, _) ->
                    // Successful summaries return usage to the loop for accounting.
                    let failed reason =
                        Option.iter (defaultArg opts.onPartialUsage ignore) usage
                        Error(InferError.Other reason)

                    match turn with
                    | TurnContent.FinalText parts ->
                        let s =
                            parts
                            |> List.choose (function
                                | ContentBlock.Text t -> Some t
                                | ContentBlock.Opaque _ -> None)
                            |> String.concat ""

                        if String.IsNullOrWhiteSpace s then
                            failed "Empty summary."
                        else
                            Ok(s, usage)
                    | TurnContent.Refused reason -> failed reason
                    | TurnContent.ToolCalls _
                    | TurnContent.Truncated _ -> failed "Expected a complete tool-free summary.")
        }
