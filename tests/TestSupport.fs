module Galatea.TestSupport

// Shared support for the Expecto suites (linked into all three test projects): the cross-platform skip guard and
// the FsCheck configuration. Assertions are native Expecto `Expect.*` at the call sites.

open System
open Expecto
open FsCheck
open FsCheck.FSharp
open Galatea.Core

// --- cross-platform ---
// The run / session tests drive Unix shell commands (echo, head, /dev/zero, sleep), so they are Unix-only.
// `unixCase` runs the test on Unix and skips it elsewhere — reported as Ignored, never a failure, on a
// non-Unix host. (`run` itself resolves the shell per platform; only these command strings are Unix-bound.)
let isUnix = not (OperatingSystem.IsWindows())

let unixCase (name: string) (body: unit -> unit) : Test =
    testCase name (fun () ->
        if isUnix then
            body ()
        else
            skiptest "Unix-only: drives a Unix shell command")

let validateKnownTestFilter (argv: string[]) : int option =
    let known = set [ "unit"; "integration"; "e2e"; "live" ]
    let expected = "unit|integration|e2e|live"

    let rec scan i =
        if i >= argv.Length then
            None
        elif argv.[i] = "--filter-test-list" then
            let value = if i + 1 < argv.Length then argv.[i + 1] else ""

            if Set.contains value known then
                scan (i + 2)
            else
                Some value
        else
            scan (i + 1)

    match scan 0 with
    | Some value ->
        eprintfn "unknown --filter-test-list '%s' (expected: %s)" value expected
        Some 2
    | None -> None

let expectoDefaults = [ Sequenced; No_Spinner; Colours 0 ]

let attemptContext identity =
    let operation =
        match OperationId.tryParse identity with
        | Ok value -> value
        | Error _ ->
            OperationId.derive [ identity ]
            |> Result.defaultWith (fun error -> invalidOp (sprintf "invalid test operation identity: %A" error))

    let attempt =
        AttemptId.derive operation 1L
        |> Result.defaultWith (fun error -> invalidOp (sprintf "invalid test attempt identity: %A" error))

    { operationId = operation
      attemptId = attempt
      kind = AttemptKind.Execute
      deadline = Instant Int64.MaxValue }

// --- FsCheck ---
// FsCheck is a .NET boundary and may emit a CLR null despite the non-null F# annotation. Keep those values out of
// properties whose inputs represent already validated domain strings.
type Generators =
    static member String() =
        ArbMap.defaults
        |> ArbMap.arbitrary<string>
        |> Arb.filter (fun value -> not (obj.ReferenceEquals(value, null)))

let fsConfig =
    { FsCheckConfig.defaultConfig with
        arbitrary = [ typeof<Generators> ] }
