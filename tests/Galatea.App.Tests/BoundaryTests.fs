module Galatea.App.BoundaryTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= ConsoleUi =================

let ``ConsoleUi.render gives each system Notice a distinct, non-empty line`` () =
    Expect.stringContains (ConsoleUi.render ModelUnavailable) ("unreachable") "should contain"

    for n in [ ModelUnavailable ] do
        Expect.isFalse (String.IsNullOrWhiteSpace(ConsoleUi.render n)) "should not hold"

// ================= boundary: ToolAccess + Exec (the live fs boundary + process execution) =================

let private scratchOnly (scratch: string) : ToolAccess =
    { reads = [ scratch ]
      writes = [ scratch ]
      timeout = TimeSpan.FromSeconds 30.0 }

let ``ToolAccess.validate refuses the runtime instance's store, its ancestors, and its children — never exposable through fs tools``
    ()
    =
    let dir = tmpDir ()
    let store = Path.Combine(dir, "store")
    Directory.CreateDirectory store |> ignore
    let scratch = Path.Combine(dir, "scratch")

    match ToolAccess.validate store (scratchOnly scratch) with
    | Ok _ -> ()
    | Error e -> failwith ("scratch should be fine: " + e)

    match
        ToolAccess.validate
            store
            { scratchOnly scratch with
                writes = [ store ] }
    with
    | Error _ -> ()
    | Ok _ -> failwith "the store must be refused"

    match
        ToolAccess.validate
            store
            { scratchOnly scratch with
                reads = [ dir ] }
    with
    | Error _ -> ()
    | Ok _ -> failwith "an ancestor of the store must be refused"

    match
        ToolAccess.validate
            store
            { scratchOnly scratch with
                reads = [ string Path.DirectorySeparatorChar ] }
    with
    | Error _ -> ()
    | Ok _ -> failwith "the filesystem root (an ancestor of the store) must be refused"

let ``ToolAccess.validate refuses a directory symlink into the store`` () =
    let dir = tmpDir ()
    let store = Path.Combine(dir, "store")
    Directory.CreateDirectory store |> ignore
    let scratch = Path.Combine(dir, "scratch")
    let link = Path.Combine(dir, "into-store")
    Directory.CreateSymbolicLink(link, store) |> ignore

    match
        ToolAccess.validate
            store
            { scratchOnly scratch with
                writes = [ link ] }
    with
    | Error _ -> ()
    | Ok _ -> failwith "a symlink into the store must be refused"

let ``ToolAccess.within fully resolves an intermediate symlink — a path through a link into the store is outside ToolAccess``
    ()
    =
    let dir = tmpDir ()
    let store = Path.Combine(dir, "store")
    Directory.CreateDirectory store |> ignore
    let work = Path.Combine(dir, "work")
    Directory.CreateDirectory work |> ignore
    let link = Path.Combine(work, "peek") // work/peek → store: a symlinked INTERMEDIATE dir inside ToolAccess
    Directory.CreateSymbolicLink(link, store) |> ignore
    Expect.isTrue (ToolAccess.within [ work ] (Path.Combine(work, "ok.txt"))) "should hold" // a real path in ToolAccess is fine
    Expect.isFalse (ToolAccess.within [ work ] (Path.Combine(link, "state.sqlite"))) "should not hold" // through the link into the store: outside

let ``ToolAccess.validate refuses a case-variant of the store on a case-insensitive filesystem`` () =
    if
        System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform System.Runtime.InteropServices.OSPlatform.Linux
    then
        skiptest "case-insensitive filesystem check requires macOS/Windows"
    else
        let dir = tmpDir ()
        let store = Path.Combine(dir, "store")
        Directory.CreateDirectory store |> ignore
        let scratch = Path.Combine(dir, "scratch")

        match
            ToolAccess.validate
                store
                { scratchOnly scratch with
                    writes = [ store.ToUpperInvariant() ] }
        with
        | Error _ -> () // same directory on macOS/Windows -> must be refused
        | Ok _ -> failwith "a case-variant of the store must be refused on a case-insensitive filesystem"

let ``Exec.run runs the program and returns its output`` () =
    let access =
        { scratchOnly (tmpDir ()) with
            timeout = TimeSpan.FromSeconds 10.0 }

    match (Exec.run access "/bin/echo" [ "hello-world" ] "").Result with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("hello-world") "should contain"
    | Refused e -> failwith ("expected output, got Refused: " + e)

let ``Exec.run times out into an honest error (no answer), never hangs`` () =
    // A timeout is no honest answer (not a boundary refusal): it raises, and the shell folds that to a ModelError —
    // never a fabricated Refused/Returned, never a hang.
    let access =
        { scratchOnly (tmpDir ()) with
            timeout = TimeSpan.FromMilliseconds 200.0 }

    let t = Exec.run access "/bin/sleep" [ "5" ] ""

    let ex =
        try
            t.Result |> ignore
            failtest "awaiting a timed-out run must error, never return"
        with :? AggregateException as e ->
            e

    Expect.isTrue
        (ex.InnerException :? TimeoutException)
        "the timeout must surface as a TimeoutException (no honest answer)"


let tests =
    testList
        "Galatea.App.BoundaryTests"
        [ testList
              "unit"
              [ testCase
                    "ConsoleUi.render gives each system Notice a distinct, non-empty line"
                    ``ConsoleUi.render gives each system Notice a distinct, non-empty line`` ]
          testList
              "integration"
              [ testCase
                    "ToolAccess.validate refuses the runtime instance's store, its ancestors, and its children — never exposable through fs tools"
                    ``ToolAccess.validate refuses the runtime instance's store, its ancestors, and its children — never exposable through fs tools``
                directorySymlinkCase
                    "ToolAccess.validate refuses a directory symlink into the store"
                    ``ToolAccess.validate refuses a directory symlink into the store``
                directorySymlinkCase
                    "ToolAccess.within fully resolves an intermediate symlink — a path through a link into the store is outside ToolAccess"
                    ``ToolAccess.within fully resolves an intermediate symlink — a path through a link into the store is outside ToolAccess``
                testCase
                    "ToolAccess.validate refuses a case-variant of the store on a case-insensitive filesystem"
                    ``ToolAccess.validate refuses a case-variant of the store on a case-insensitive filesystem``
                unixCase
                    "Exec.run runs the program and returns its output"
                    ``Exec.run runs the program and returns its output``
                unixCase
                    "Exec.run times out into an honest error (no answer), never hangs"
                    ``Exec.run times out into an honest error (no answer), never hangs`` ] ]
