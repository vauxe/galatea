module Galatea.TestSupport

// Shared support for the Expecto suites (linked into all three test projects).
//
// `Assert` is a thin, faithful adapter: the migrated test bodies keep their xUnit call-shape (argument order,
// the optional message overloads) while every assertion runs through Expecto's `Expect`. This kept the framework
// switch from churning ~480 well-tested assertion sites — the runner, the test-as-values model, the property
// integration and the cross-platform skip below are all genuine Expecto.

open System
open Expecto
open FsCheck

type Assert =
    static member Equal(expected: 'T, actual: 'T) = Expect.equal actual expected "should be equal"
    static member True(condition: bool) = Expect.isTrue condition "should be true"
    static member True(condition: bool, message: string) = Expect.isTrue condition message
    static member False(condition: bool) = Expect.isFalse condition "should be false"
    static member False(condition: bool, message: string) = Expect.isFalse condition message
    static member Empty(xs: 'T seq) = Expect.isEmpty xs "should be empty"
    static member NotEmpty(xs: 'T seq) = Expect.isNonEmpty xs "should be non-empty"
    static member Contains(substring: string, str: string) = Expect.stringContains str substring "should contain the substring"
    static member Contains(item: 'T, collection: 'T seq) = Expect.contains collection item "should contain the item"
    static member DoesNotContain(substring: string, str: string) = Expect.isFalse (str.Contains substring) "should not contain the substring"
    static member DoesNotContain(item: 'T, collection: 'T seq) = Expect.isFalse (Seq.contains item collection) "should not contain the item"
    static member StartsWith(prefix: string, str: string) = Expect.stringStarts str prefix "should start with the prefix"
    static member IsType<'T>(x: obj) = Expect.isTrue (not (isNull x) && x.GetType() = typeof<'T>) (sprintf "should be exactly %s" typeof<'T>.Name)

    // Returns the caught exception (xUnit semantics) — the failure is raised OUTSIDE the try, so a ThrowsAny<exn>
    // can't catch its own "nothing was thrown" failure.
    static member Throws<'T when 'T :> exn>(f: unit -> unit) : 'T =
        let outcome =
            try f (); Choice2Of2 None
            with
            | :? 'T as e -> Choice1Of2 e
            | e -> Choice2Of2(Some e)
        match outcome with
        | Choice1Of2 e -> e
        | Choice2Of2(Some e) -> failtest (sprintf "expected %s but got %s: %s" typeof<'T>.Name (e.GetType().Name) e.Message)
        | Choice2Of2 None -> failtest (sprintf "expected %s to be thrown, but nothing was" typeof<'T>.Name)

    static member ThrowsAny<'T when 'T :> exn>(f: unit -> unit) : 'T = Assert.Throws<'T> f

// --- cross-platform ---
// The run / session features execute via /bin/bash and Unix tools (the product itself hardcodes them — Sandbox.fs),
// so the tests that exercise them are Unix-only. `unixCase` runs the test on Unix and skips it elsewhere — reported
// as Ignored (honest), never a failure, on a non-Unix host.
let isUnix = not (OperatingSystem.IsWindows())

let unixCase (name: string) (body: unit -> unit) : Test =
    testCase name (fun () ->
        if isUnix then body ()
        else skiptest "Unix-only: exercises /bin/bash or a Unix tool")

// --- FsCheck ---
// Domain strings are never the CLR null (they come from JSON or a person), so exclude null from the default string
// generator: a counterexample then always means a real defect rather than null noise.
type Generators =
    static member String() =
        Arb.Default.String() |> Arb.filter (fun (s: string) -> not (isNull s))

let fsConfig = { FsCheckConfig.defaultConfig with arbitrary = [ typeof<Generators> ] }
