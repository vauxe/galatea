module Galatea.App.Fixtures

// Shared helpers for App host, tool, and provider tests.

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Transport
open Expecto

let ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let json (value: 'T) = JsonSerializer.Serialize value

let parseJson (raw: string) =
    use doc = JsonDocument.Parse raw
    doc.RootElement.Clone()

let withDirectorySync prefix (action: string -> 'T) =
    let root = TestPaths.temporaryPath prefix
    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let withDirectory prefix (action: string -> Task<'T>) =
    task {
        let root = TestPaths.temporaryPath prefix
        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

let eventually (seconds: float) label predicate =
    task {
        let timer = Stopwatch.StartNew()

        while not (predicate ()) do
            Expect.isLessThan timer.Elapsed (TimeSpan.FromSeconds seconds) ("timeout: " + label)
            do! Task.Delay 20
    }

/// The endpoint `galatea attach` would choose: the only live shared host, or None when there is none.
let internal sharedEndpoint directory =
    match
        BackendDiscovery.list directory
        |> Result.defaultWith failtest
        |> BackendDiscovery.select None
    with
    | Ok endpoint -> Some endpoint
    | Error None -> None
    | Error(Some listing) -> failtestf "several shared hosts are running:\n%s" listing

/// Whether a shared host of `directory` is live and listening.
let internal hasSharedHost directory =
    sharedEndpoint directory |> Option.isSome

/// The registry record of the only live shared host.
let internal sharedRecordPath directory =
    let endpoint =
        sharedEndpoint directory
        |> Option.defaultWith (fun () -> failtest "no shared host is running")

    Path.Combine(directory, "hosts", endpoint.instance + ".json")
