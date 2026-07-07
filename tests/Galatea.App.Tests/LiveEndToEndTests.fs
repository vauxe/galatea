module Galatea.App.LiveEndToEndTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.RuntimeEndToEndSupport


let ``LIVE (opt-in): the model produces a spoken reply to a greeting`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        let b = liveHarness cfg [] ""
        hears b "Hello — please greet me back in one short sentence." |> ignore
        Expect.isNonEmpty (b.said) "should be non-empty" // the real model actually produced words

let ``LIVE (opt-in): the models endpoint discovers the window (Anthropic) or honestly reports none (OpenAI)`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        let p = Config.activeProvider cfg |> Option.get
        let key = Config.resolveKey p |> Option.defaultValue ""
        let kindName = ModelAdapter.activeKindName cfg |> Option.defaultValue cfg.active

        let baseUrl =
            p.baseUrl |> Option.defaultValue (ModelAdapter.defaultBaseUrl kindName)

        let (maxIn, maxOut) =
            (ModelAdapter.discoverModel kindName baseUrl key p.model).Result

        match kindName with
        | "anthropic" ->
            // Anthropic GET /v1/models/{id} reports max_input_tokens (the input window) AND max_tokens (the output cap)
            Expect.isTrue
                (maxIn |> Option.exists (fun w -> w >= 100000))
                "anthropic discovery yields a real, large input window"

            Expect.isSome maxOut "anthropic discovery yields the output cap (so maxTokens need not be hand-set)"
        | _ ->
            // OpenAI's /v1/models/{id} reports neither, so discovery is honestly empty — there the owner must set contextWindow
            Expect.isNone maxIn "openai discovery yields no window (the owner must set contextWindow explicitly)"

let ``LIVE (opt-in): the model writes a file when asked, using the fs tool`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        let ws = tmp ()
        let path = Path.Combine(ws, "live-note.txt")
        let b = liveHarness cfg [ fsAccess ws ] ""

        hears
            b
            (sprintf
                "Use your fs_write tool to write exactly the word BANANA into the file at %s, then tell me it's done."
                path)
        |> ignore

        Expect.isTrue (File.Exists path) ("the model should have written the file via fs_write")
        Expect.stringContains (File.ReadAllText path) ("BANANA") "should contain"

let ``LIVE (opt-in): the model remembers a fact and recalls it on a later message`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        let b = liveHarness cfg [] ""

        hears b "Please remember this for later: my favorite number is 42. Just acknowledge briefly."
        |> ignore

        hears b "What is my favorite number? Use your recall tool if you need to."
        |> ignore

        Expect.stringContains (String.concat " " (List.ofSeq b.said)) ("42") "should contain"

let ``LIVE (opt-in): the model keeps the conversation thread across messages`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        let b = liveHarness cfg [] ""
        hears b "My name is Kai. Please remember it for this conversation." |> ignore
        hears b "What is my name?" |> ignore
        Expect.stringContains (String.concat " " (List.ofSeq b.said)) ("Kai") "should contain"

let ``LIVE (opt-in): prompt caching is wired — a later message READS the cached prefix`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        // Two messages over a STABLE prefix: message 1 writes the cache, a later message READS it (cache_read in usage).
        // Anthropic caches via explicit cache_control breakpoints (the real frame clears its minimum). OpenAI/ChatGPT prefix
        // caching is AUTOMATIC and only engages above ~1024 prefix tokens, so we pad the first message with a large stable
        // block to clear that threshold deterministically (a short prefix would not hit — that is a threshold, not a bug).
        let anthropic = ModelAdapter.activeKindName cfg = Some "anthropic"

        let firstMsg =
            if anthropic then
                "Hello. Please reply in one short sentence."
            else
                "Please reply in one short sentence. Stable context: "
                + String.replicate 500 "alpha beta gamma delta "

        let b = liveHarness cfg [] ""
        hears b firstMsg |> ignore
        hears b "Thanks. Please reply in one short sentence." |> ignore
        let usage = String.concat " | " (List.ofSeq b.usage)

        Expect.stringContains
            usage
            "cache_read="
            (sprintf "a later message must READ the cached prefix (prompt caching wired) — usage seen: [%s]" usage)


let tests =
    testList
        "Galatea.App.LiveEndToEndTests"
        [ testList
              "live"
              [ testCase
                    "LIVE (opt-in): the model produces a spoken reply to a greeting"
                    ``LIVE (opt-in): the model produces a spoken reply to a greeting``
                testCase
                    "LIVE (opt-in): the models endpoint discovers the window (Anthropic) or honestly reports none (OpenAI)"
                    ``LIVE (opt-in): the models endpoint discovers the window (Anthropic) or honestly reports none (OpenAI)``
                testCase
                    "LIVE (opt-in): the model writes a file when asked, using the fs tool"
                    ``LIVE (opt-in): the model writes a file when asked, using the fs tool``
                testCase
                    "LIVE (opt-in): the model remembers a fact and recalls it on a later message"
                    ``LIVE (opt-in): the model remembers a fact and recalls it on a later message``
                testCase
                    "LIVE (opt-in): the model keeps the conversation thread across messages"
                    ``LIVE (opt-in): the model keeps the conversation thread across messages``
                testCase
                    "LIVE (opt-in): prompt caching is wired — a later message READS the cached prefix"
                    ``LIVE (opt-in): prompt caching is wired — a later message READS the cached prefix`` ] ]
