module Galatea.TestSupport

// Shared support for the Expecto suites (linked into all three test projects): the cross-platform skip guard and
// the FsCheck configuration. Assertions are native Expecto `Expect.*` at the call sites.

open System
open System.IO
open Expecto
open FsCheck
open FsCheck.FSharp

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

let private probeSymlink (createTarget: string -> unit) (createLink: string -> string -> unit) =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-symlink-probe-" + Guid.NewGuid().ToString "N")

    try
        try
            Directory.CreateDirectory root |> ignore
            let target = Path.Combine(root, "target")
            let link = Path.Combine(root, "link")
            createTarget target
            createLink link target
            true
        with _ ->
            false
    finally
        try
            Directory.Delete(root, true)
        with _ ->
            ()

let private canCreateDirectorySymlink () =
    probeSymlink (fun target -> Directory.CreateDirectory target |> ignore) (fun link target ->
        Directory.CreateSymbolicLink(link, target) |> ignore)

let private canCreateFileSymlink () =
    probeSymlink (fun target -> File.WriteAllText(target, "probe")) (fun link target ->
        File.CreateSymbolicLink(link, target) |> ignore)

let directorySymlinkCase (name: string) (body: unit -> unit) : Test =
    testCase name (fun () ->
        if canCreateDirectorySymlink () then
            body ()
        else
            skiptest "Symlink creation is not permitted on this host")

let fileSymlinkCase (name: string) (body: unit -> unit) : Test =
    testCase name (fun () ->
        if canCreateFileSymlink () then
            body ()
        else
            skiptest "Symlink creation is not permitted on this host")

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

// --- FsCheck ---
// Domain strings are never the CLR null (they come from JSON or a person), so exclude null from the default string
// generator: a counterexample then always means a real defect rather than null noise.
type Generators =
    static member String() =
        ArbMap.defaults
        |> ArbMap.arbitrary<string>
        |> Arb.filter (fun s -> not (isNull s))

let fsConfig =
    { FsCheckConfig.defaultConfig with
        arbitrary = [ typeof<Generators> ] }
