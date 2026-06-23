module Galatea.TestSupport

// Shared support for the Expecto suites (linked into all three test projects): the cross-platform skip guard and
// the FsCheck configuration. Assertions are native Expecto `Expect.*` at the call sites.

open System
open Expecto
open FsCheck

// --- cross-platform ---
// The run / session tests drive Unix shell commands (echo, head, /dev/zero, sleep), so they are Unix-only.
// `unixCase` runs the test on Unix and skips it elsewhere — reported as Ignored (honest), never a failure, on a
// non-Unix host. (`run` itself resolves the shell per platform; only these command strings are Unix-bound.)
let isUnix = not (OperatingSystem.IsWindows())

let unixCase (name: string) (body: unit -> unit) : Test =
    testCase name (fun () ->
        if isUnix then body ()
        else skiptest "Unix-only: drives a Unix shell command")

// --- FsCheck ---
// Domain strings are never the CLR null (they come from JSON or a person), so exclude null from the default string
// generator: a counterexample then always means a real defect rather than null noise.
type Generators =
    static member String() =
        Arb.Default.String() |> Arb.filter (fun (s: string) -> not (isNull s))

let fsConfig = { FsCheckConfig.defaultConfig with arbitrary = [ typeof<Generators> ] }
