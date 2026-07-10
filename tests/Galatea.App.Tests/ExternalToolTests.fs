module Galatea.App.ExternalToolTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open Galatea.Core
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= ExternalTools: owner-trusted run + provisioning =================

let ``ExternalTools.provision exposes no path-string filesystem capability`` () =
    let toolAccess: ToolAccessConfig list =
        [ { kind = "fs"
            timeoutSec = 10.0
            command = ""
            commandArgs = []
            url = ""
            prefix = ""
            unconfined = false
            shell = ""
            shellArgs = [] }
          { kind = "run"
            timeoutSec = 10.0
            command = ""
            commandArgs = []
            url = ""
            prefix = ""
            unconfined = true
            shell = ""
            shellArgs = [] }
          { kind = "frobnicate"
            timeoutSec = 10.0
            command = ""
            commandArgs = []
            url = ""
            prefix = ""
            unconfined = false
            shell = ""
            shellArgs = [] } ] // unknown → warned

    let tools, warnings = ExternalTools.provision toolAccess
    Expect.isTrue (Map.containsKey "run" tools) "the explicit owner-trusted process tool remains available"

    for name in [ "fs_read"; "fs_write"; "fs_edit" ] do
        Expect.isFalse (Map.containsKey name tools) (name + " must not claim a path-string security boundary")
    // the retired tools are gone — folded into run (search / net), or dropped with the old async-run handle dance
    for gone in [ "fs_list"; "fs_glob"; "fs_grep"; "fetch"; "send"; "run_async"; "run_poll" ] do
        Expect.isFalse (Map.containsKey gone tools) (gone + " must no longer be registered")

    Expect.isTrue (warnings |> List.exists (fun w -> w.Contains "fs")) "removed fs entries are diagnosed"
    Expect.isTrue (warnings |> List.exists (fun w -> w.Contains "frobnicate")) "an unknown kind must be warned"

let ``run executes a shell command via bash -lc (unconfined — sandbox set aside), sequences, and refuses bad args; provisioning warns it is unconfined``
    ()
    =
    let tools, warnings =
        ExternalTools.provision
            [ { kind = "run"
                timeoutSec = 5.0
                command = ""
                commandArgs = []
                url = ""
                prefix = ""
                unconfined = true
                shell = ""
                shellArgs = [] } ]

    Expect.isTrue
        (warnings |> List.exists (fun w -> w.Contains "UNCONFINED"))
        "the owner must be warned run is unconfined"

    let reg = ToolRegistry.create tools
    // a shell command runs, with sequencing (a && b) in ONE call
    match callTool reg (ToolName "run") (Args "{\"command\": \"echo hi && echo bye\"}") with
    | Returned parts ->
        let t = Format.partsText parts
        Expect.stringContains t "hi" "should contain"
        Expect.stringContains t "bye" "should contain" // the && sequence ran in one round-trip
    | Refused e -> failwith ("run should execute, got Refused: " + refusalText e)

    match callTool reg (ToolName "run") (Args "{}") with
    | Refused msg -> Expect.stringContains (refusalText msg) "invalid_args" "should contain"
    | Returned _ -> failwith "run with no command must refuse"

let ``run is NOT registered without the unconfined opt-in`` () =
    let tools, warnings =
        ExternalTools.provision
            [ { kind = "run"
                timeoutSec = 5.0
                command = ""
                commandArgs = []
                url = ""
                prefix = ""
                unconfined = false
                shell = ""
                shellArgs = [] } ]

    Expect.isFalse (Map.containsKey "run" tools) "run must not register without unconfined: true"
    Expect.isTrue (warnings |> List.exists (fun w -> w.Contains "skipped")) "the owner must be told run was skipped"

let ``run reports a started command as Returned even when stderr looks denied`` () =
    let work = tmpDir ()
    let marker = Path.Combine(work, "started.txt")

    let access = { timeout = TimeSpan.FromSeconds 5.0 }

    try
        match
            (Exec.run
                access
                "/bin/sh"
                [ "-lc"
                  sprintf "printf touched > %s; printf 'permission denied' >&2; exit 1" marker ]
                "")
                .Result
        with
        | Returned [ Text output ] ->
            Expect.stringContains output "exit 1" "a started command is an opaque tool result"
            Expect.isTrue (File.Exists marker) "the command's side effect occurred"
        | Refused refusal -> failwithf "a started command was incorrectly refused: %A" refusal
        | other -> failwithf "unexpected execution outcome: %A" other
    finally
        try
            Directory.Delete(work, true)
        with _ ->
            ()

// ================= run sessions (non-blocking / interactive; output → Input) =================

let ``a run session streams output back (as Input), takes a verbatim write, lists while alive, and closes`` () =
    wireSessions ()
    // a `cat` session echoes its stdin: open it, write, and watch the echo arrive through the emitter (the inbox)
    let id = sessionIdOf (Sessions.openSession "" [] "" "cat")

    let write input =
        (Sessions.writeSession (TimeSpan.FromSeconds 5.0) id input).Result

    Expect.contains (Sessions.openSessions () |> List.map fst) id "should contain" // listed while alive (this is what status reads)

    match write "ping\n" with
    | Returned _ -> ()
    | Refused e -> failwith ("write should succeed: " + refusalText e)

    waitUntil (fun () -> (capturedFor id).Contains "ping")
    Expect.stringContains (capturedFor id) "ping" "should contain" // its output reached the inbox, verbatim

    match Sessions.closeSession id with
    | Returned p -> Expect.stringContains (Format.partsText p) "closed" "should contain"
    | Refused e -> failwith (refusalText e)
    // a write to a closed session is honestly refused — never a fabricated success
    match write "more\n" with
    | Refused _ -> ()
    | Returned _ -> failwith "a write to a closed session must refuse"

let ``writeSession to an unknown session refuses honestly`` () =
    match (Sessions.writeSession (TimeSpan.FromSeconds 5.0) "deadbeef" "x").Result with
    | Refused m -> Expect.stringContains (refusalText m) "no such session" "should contain"
    | Returned _ -> failwith "an unknown session must refuse, never fabricate a write"

let ``an exiting session flushes its output, reports the exit, and leaves the open set`` () =
    wireSessions ()
    let id = sessionIdOf (Sessions.openSession "" [] "" "echo done-here")
    waitUntil (fun () -> (capturedFor id).Contains "done-here" && (capturedFor id).Contains "exited")
    let got = capturedFor id
    Expect.stringContains got "done-here" "should contain" // its output, coalesced
    Expect.stringContains got "exited" "should contain" // and an honest exit notice — the end is surfaced

    Expect.isTrue
        (got.IndexOf "done-here" < got.IndexOf "exited")
        "the output must reach the inbox BEFORE the exit notice (honest ordering)"

    Expect.isFalse (Seq.contains id (Sessions.openSessions () |> List.map fst)) "should not contain" // removed from the open set

let ``a session that fails to start refuses honestly and leaves no phantom entry`` () =
    wireSessions ()
    let before = Sessions.openSessions () |> List.length
    // an invalid working directory makes proc.Start() throw — the entry is registered before Start, so the failure
    // path must clean it up (else a leaked Process/Timer lingers and closeSession would fabricate a "closed" success).
    match Sessions.openSession "" [] "/no/such/dir/definitely-absent-xyz" "echo hi" with
    | Refused _ -> () // honest boundary
    | Returned _ -> failwith "an invalid working directory must refuse, never fabricate an opened session"

    Expect.equal (Sessions.openSessions () |> List.length) before "should be equal" // no phantom entry lingered

let tests =
    testList
        "Galatea.App.ExternalToolTests"
        [ testList
              "integration"
              [ testCase
                    "ExternalTools.provision exposes no path-string filesystem capability"
                    ``ExternalTools.provision exposes no path-string filesystem capability``
                unixCase
                    "run executes a shell command via bash -lc (unconfined — sandbox set aside), sequences, and refuses bad args; provisioning warns it is unconfined"
                    ``run executes a shell command via bash -lc (unconfined — sandbox set aside), sequences, and refuses bad args; provisioning warns it is unconfined``
                testCase
                    "run is NOT registered without the unconfined opt-in"
                    ``run is NOT registered without the unconfined opt-in``
                unixCase
                    "run reports a started command as Returned even when stderr looks denied"
                    ``run reports a started command as Returned even when stderr looks denied``
                unixCase
                    "a run session streams output back (as Input), takes a verbatim write, lists while alive, and closes"
                    ``a run session streams output back (as Input), takes a verbatim write, lists while alive, and closes``
                testCase
                    "writeSession to an unknown session refuses honestly"
                    ``writeSession to an unknown session refuses honestly``
                unixCase
                    "an exiting session flushes its output, reports the exit, and leaves the open set"
                    ``an exiting session flushes its output, reports the exit, and leaves the open set``
                unixCase
                    "a session that fails to start refuses honestly and leaves no phantom entry"
                    ``a session that fails to start refuses honestly and leaves no phantom entry`` ] ]
