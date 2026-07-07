module Galatea.App.ExternalToolTests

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


// ================= ExternalTools: the fs + run primitives + provisioning =================

let private blobsIn () = FileBlobStore.create (tmpDir ())

// a fresh store dir (the substrate that is never exposable through fs tools) for provisioning tests
let private storeDir () =
    let s = Path.Combine(tmpDir (), "store")
    Directory.CreateDirectory s |> ignore
    s

let ``ExternalTools.provision builds the fs + run external tool set, refuses an entry touching the store, warns on an unknown kind``
    ()
    =
    let store = storeDir ()
    let work = tmpDir ()

    let toolAccess: ToolAccessConfig list =
        [ { kind = "fs"
            reads = [ work ]
            writes = [ work ]
            timeoutSec = 10.0
            command = ""
            commandArgs = []
            url = ""
            prefix = ""
            unconfined = false
            shell = ""
            shellArgs = [] }
          { kind = "run"
            reads = [ work ]
            writes = [ work ]
            timeoutSec = 10.0
            command = ""
            commandArgs = []
            url = ""
            prefix = ""
            unconfined = true
            shell = ""
            shellArgs = [] }
          { kind = "fs"
            reads = [ store ]
            writes = []
            timeoutSec = 10.0
            command = ""
            commandArgs = []
            url = ""
            prefix = ""
            unconfined = false
            shell = ""
            shellArgs = [] } // touches the store → rejected
          { kind = "frobnicate"
            reads = []
            writes = []
            timeoutSec = 10.0
            command = ""
            commandArgs = []
            url = ""
            prefix = ""
            unconfined = false
            shell = ""
            shellArgs = [] } ] // unknown → warned

    let tools, warnings = ExternalTools.provision store (blobsIn ()) toolAccess
    // the complete local external tool set: structured / multimodal file I/O + the shell. (search / net / sequencing are run.)
    for name in [ "fs_read"; "fs_write"; "fs_edit"; "run" ] do
        Expect.isTrue (Map.containsKey name tools) (name)
    // the retired tools are gone — folded into run (search / net), or dropped with the old async-run handle dance
    for gone in [ "fs_list"; "fs_glob"; "fs_grep"; "fetch"; "send"; "run_async"; "run_poll" ] do
        Expect.isFalse (Map.containsKey gone tools) (gone + " must no longer be registered")

    Expect.isTrue (warnings |> List.exists (fun w -> w.Contains "store")) ("the store access entry must be refused")
    Expect.isTrue (warnings |> List.exists (fun w -> w.Contains "frobnicate")) ("an unknown kind must be warned")

let ``fs tools round-trip within the allowed workspace, refuse a path outside it, and read an image as an Image part``
    ()
    =
    let work = tmpDir ()

    let tools, _ =
        ExternalTools.provision
            (storeDir ())
            (blobsIn ())
            [ { kind = "fs"
                reads = [ work ]
                writes = [ work ]
                timeoutSec = 10.0
                command = ""
                commandArgs = []
                url = ""
                prefix = ""
                unconfined = false
                shell = ""
                shellArgs = [] } ]

    let reg = ToolRegistry.create tools

    let call name (args: string) =
        (reg.call
            { tool = ToolName name
              args = Args args })
            .Result
    // write then read back, within ToolAccess
    let f = Path.Combine(work, "note.txt")

    match call "fs_write" (sprintf "{\"path\": %s, \"content\": \"hi there\"}" (JsonSerializer.Serialize f)) with
    | Returned _ -> ()
    | Refused e -> failwith ("write should succeed: " + e)

    match call "fs_read" f with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("hi there") "should contain"
    | Refused e -> failwith ("read should succeed: " + e)
    // a path outside ToolAccess is refused — never permitted
    match call "fs_read" "/etc/hosts" with
    | Refused msg -> Expect.stringContains (msg) ("not permitted") "should contain"
    | Returned _ -> failwith "a path outside the allowed reads must be refused"
    // an image file reads back as a native Image part (the multimodal ToolOutcome)
    let img = Path.Combine(work, "p.png")
    File.WriteAllBytes(img, [| 0x89uy; 0x50uy; 0x4Euy; 0x47uy |])

    match call "fs_read" img with
    | Returned [ Image _ ] -> ()
    | _ -> failwith "an image file must read back as an Image part"

let ``fs_edit replaces a unique snippet; refuses outside ToolAccess; honest on not-found and non-unique`` () =
    let work = tmpDir ()

    let tools, _ =
        ExternalTools.provision
            (storeDir ())
            (blobsIn ())
            [ { kind = "fs"
                reads = [ work ]
                writes = [ work ]
                timeoutSec = 10.0
                command = ""
                commandArgs = []
                url = ""
                prefix = ""
                unconfined = false
                shell = ""
                shellArgs = [] } ]

    let reg = ToolRegistry.create tools

    let call name (args: string) =
        (reg.call
            { tool = ToolName name
              args = Args args })
            .Result

    let f = Path.Combine(work, "code.txt")
    File.WriteAllText(f, "alpha\nBETA\nalpha\n")

    let editArgs old' new' =
        sprintf
            "{\"path\": %s, \"old\": %s, \"new\": %s}"
            (JsonSerializer.Serialize f)
            (JsonSerializer.Serialize(old': string))
            (JsonSerializer.Serialize(new': string))
    // a unique snippet → replaced
    match call "fs_edit" (editArgs "BETA" "GAMMA") with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("1 replacement") "should contain"
    | Refused e -> failwith ("edit should succeed: " + e)

    Expect.equal (File.ReadAllText f) ("alpha\nGAMMA\nalpha\n") "should be equal"
    // not found → honest no-change, file untouched
    match call "fs_edit" (editArgs "missing" "x") with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("not found") "should contain"
    | Refused e -> failwith ("not-found should be an honest no-change, not: " + e)
    // non-unique → honest no-change (never an ambiguous edit)
    match call "fs_edit" (editArgs "alpha" "x") with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("not unique") "should contain"
    | Refused e -> failwith ("non-unique should be an honest no-change, not: " + e)

    Expect.equal (File.ReadAllText f) ("alpha\nGAMMA\nalpha\n") "should be equal" // unchanged by the two no-ops
    // outside ToolAccess → refused
    match call "fs_edit" (sprintf "{\"path\": \"/etc/hosts\", \"old\": \"a\", \"new\": \"b\"}") with
    | Refused msg -> Expect.stringContains (msg) ("not permitted") "should contain"
    | Returned _ -> failwith "a path outside the allowed writes must be refused"

let ``fs_read offset/limit returns a 1-based line slice; absent reads the whole file`` () =
    let work = tmpDir ()

    let tools, _ =
        ExternalTools.provision
            (storeDir ())
            (blobsIn ())
            [ { kind = "fs"
                reads = [ work ]
                writes = [ work ]
                timeoutSec = 10.0
                command = ""
                commandArgs = []
                url = ""
                prefix = ""
                unconfined = false
                shell = ""
                shellArgs = [] } ]

    let reg = ToolRegistry.create tools

    let call name (args: string) =
        (reg.call
            { tool = ToolName name
              args = Args args })
            .Result

    let f = Path.Combine(work, "lines.txt")
    File.WriteAllText(f, "one\ntwo\nthree\nfour\nfive\n")
    // offset (1-based) + limit picks a window
    match call "fs_read" (sprintf "{\"path\": %s, \"offset\": 2, \"limit\": 2}" (JsonSerializer.Serialize f)) with
    | Returned parts -> Expect.equal (Format.partsText parts) ("two\nthree") "should be equal"
    | Refused e -> failwith ("read slice should succeed: " + e)
    // offset alone reads from that line to the end
    match call "fs_read" (sprintf "{\"path\": %s, \"offset\": 4}" (JsonSerializer.Serialize f)) with
    | Returned parts -> Expect.equal (Format.partsText parts) ("four\nfive\n") "should be equal"
    | Refused e -> failwith ("read from offset should succeed: " + e)
    // no offset/limit reads the whole file
    match call "fs_read" f with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("five") "should contain"
    | Refused e -> failwith ("whole read should succeed: " + e)
    // boundary cases: offset past EOF → empty; limit 0 → empty; offset 0 / negative → clamp to line 1
    let body args =
        match call "fs_read" (sprintf "{\"path\": %s, %s}" (JsonSerializer.Serialize f) args) with
        | Returned p -> Format.partsText p
        | Refused e -> failwith e

    Expect.equal (body "\"offset\": 99") ("") "should be equal"
    Expect.equal (body "\"limit\": 0") ("") "should be equal"
    Expect.stringStarts (body "\"offset\": 0, \"limit\": 1") ("one") "should start with" // clamps to the first line, never throws
    Expect.stringStarts (body "\"offset\": -5, \"limit\": 1") ("one") "should start with"
    // a binary file (NUL in the preview) reads back as an honest marker, never mojibake
    let bin = Path.Combine(work, "blob.bin")
    File.WriteAllBytes(bin, [| 0x00uy; 0x01uy; 0x02uy; 0xffuy |])

    match call "fs_read" bin with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("binary file") "should contain"
    | Refused e -> failwith ("binary read should return an honest marker: " + e)

let ``fs_read slice preserves CRLF so a multi-line snippet still round-trips through fs_edit`` () =
    // regression guard: normalizing CRLF→LF in a slice would make a read snippet fail to match on disk.
    let work = tmpDir ()

    let tools, _ =
        ExternalTools.provision
            (storeDir ())
            (blobsIn ())
            [ { kind = "fs"
                reads = [ work ]
                writes = [ work ]
                timeoutSec = 10.0
                command = ""
                commandArgs = []
                url = ""
                prefix = ""
                unconfined = false
                shell = ""
                shellArgs = [] } ]

    let reg = ToolRegistry.create tools

    let call name (args: string) =
        (reg.call
            { tool = ToolName name
              args = Args args })
            .Result

    let f = Path.Combine(work, "crlf.txt")
    File.WriteAllText(f, "header line\r\nTODO: fix me\r\nfooter line\r\n")
    // read the first two lines as a slice
    let snippet =
        match call "fs_read" (sprintf "{\"path\": %s, \"offset\": 1, \"limit\": 2}" (JsonSerializer.Serialize f)) with
        | Returned p -> Format.partsText p
        | Refused e -> failwith e

    Expect.stringContains (snippet) ("\r") "should contain" // the CR survived the slice (not normalized to LF)
    // the read snippet matches on disk → fs_edit replaces it (1 replacement), not "(no change: not found)"
    let editArgs =
        sprintf
            "{\"path\": %s, \"old\": %s, \"new\": %s}"
            (JsonSerializer.Serialize f)
            (JsonSerializer.Serialize snippet)
            (JsonSerializer.Serialize "DONE")

    match call "fs_edit" editArgs with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("1 replacement") "should contain"
    | Refused e -> failwith ("edit of a just-read CRLF snippet should match: " + e)

let ``run executes a shell command via bash -lc (unconfined — sandbox set aside), sequences, and refuses bad args; provisioning warns it is unconfined``
    ()
    =
    let work = tmpDir ()

    let tools, warnings =
        ExternalTools.provision
            (storeDir ())
            (blobsIn ())
            [ { kind = "run"
                reads = [ work ]
                writes = [ work ]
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
        ("the owner must be warned run is unconfined")

    let reg = ToolRegistry.create tools
    // a shell command runs, with sequencing (a && b) in ONE call
    match
        (reg.call
            { tool = ToolName "run"
              args = Args "{\"command\": \"echo hi && echo bye\"}" })
            .Result
    with
    | Returned parts ->
        let t = Format.partsText parts
        Expect.stringContains (t) ("hi") "should contain"
        Expect.stringContains (t) ("bye") "should contain" // the && sequence ran in one round-trip
    | Refused e -> failwith ("run should execute, got Refused: " + e)

    match
        (reg.call
            { tool = ToolName "run"
              args = Args "{}" })
            .Result
    with
    | Refused msg -> Expect.stringContains (msg) ("bad args") "should contain"
    | Returned _ -> failwith "run with no command must refuse"

let ``run is NOT registered without the unconfined opt-in`` () =
    let work = tmpDir ()

    let tools, warnings =
        ExternalTools.provision
            (storeDir ())
            (blobsIn ())
            [ { kind = "run"
                reads = [ work ]
                writes = [ work ]
                timeoutSec = 5.0
                command = ""
                commandArgs = []
                url = ""
                prefix = ""
                unconfined = false
                shell = ""
                shellArgs = [] } ]

    Expect.isFalse (Map.containsKey "run" tools) ("run must not register without unconfined: true")
    Expect.isTrue (warnings |> List.exists (fun w -> w.Contains "skipped")) ("the owner must be told run was skipped")

// ================= run sessions (non-blocking / interactive; output → Input) =================

let ``a run session streams output back (as Input), takes a verbatim write, lists while alive, and closes`` () =
    wireSessions ()
    // a `cat` session echoes its stdin: open it, write, and watch the echo arrive through the emitter (the inbox)
    let id = sessionIdOf (Sessions.openSession "" [] "" "cat")

    let write input =
        (Sessions.writeSession (TimeSpan.FromSeconds 5.0) id input).Result

    Expect.contains (Sessions.openSessions () |> List.map fst) (id) "should contain" // listed while alive (this is what status reads)

    match write "ping\n" with
    | Returned _ -> ()
    | Refused e -> failwith ("write should succeed: " + e)

    waitUntil (fun () -> (capturedFor id).Contains "ping")
    Expect.stringContains (capturedFor id) ("ping") "should contain" // its output reached the inbox, verbatim

    match Sessions.closeSession id with
    | Returned p -> Expect.stringContains (Format.partsText p) ("closed") "should contain"
    | Refused e -> failwith e
    // a write to a closed session is honestly refused — never a fabricated success
    match write "more\n" with
    | Refused _ -> ()
    | Returned _ -> failwith "a write to a closed session must refuse"

let ``writeSession to an unknown session refuses honestly`` () =
    match (Sessions.writeSession (TimeSpan.FromSeconds 5.0) "deadbeef" "x").Result with
    | Refused m -> Expect.stringContains (m) ("no such session") "should contain"
    | Returned _ -> failwith "an unknown session must refuse, never fabricate a write"

let ``an exiting session flushes its output, reports the exit, and leaves the open set`` () =
    wireSessions ()
    let id = sessionIdOf (Sessions.openSession "" [] "" "echo done-here")
    waitUntil (fun () -> (capturedFor id).Contains "done-here" && (capturedFor id).Contains "exited")
    let got = capturedFor id
    Expect.stringContains (got) ("done-here") "should contain" // its output, coalesced
    Expect.stringContains (got) ("exited") "should contain" // and an honest exit notice — the end is surfaced

    Expect.isTrue
        (got.IndexOf "done-here" < got.IndexOf "exited")
        ("the output must reach the inbox BEFORE the exit notice (honest ordering)")

    Expect.isFalse (Seq.contains id (Sessions.openSessions () |> List.map fst)) "should not contain" // removed from the open set

let ``a session that fails to start refuses honestly and leaves no phantom entry`` () =
    wireSessions ()
    let before = Sessions.openSessions () |> List.length
    // an invalid working directory makes proc.Start() throw — the entry is registered before Start, so the failure
    // path must clean it up (else a leaked Process/Timer lingers and closeSession would fabricate a "closed" success).
    match Sessions.openSession "" [] "/no/such/dir/definitely-absent-xyz" "echo hi" with
    | Refused _ -> () // honest boundary
    | Returned _ -> failwith "an invalid working directory must refuse, never fabricate an opened session"

    Expect.equal (Sessions.openSessions () |> List.length) (before) "should be equal" // no phantom entry lingered

let tests =
    testList
        "Galatea.App.ExternalToolTests"
        [ testList
              "integration"
              [ testCase
                    "ExternalTools.provision builds the fs + run external tool set, refuses an entry touching the store, warns on an unknown kind"
                    ``ExternalTools.provision builds the fs + run external tool set, refuses an entry touching the store, warns on an unknown kind``
                testCase
                    "fs tools round-trip within the allowed workspace, refuse a path outside it, and read an image as an Image part"
                    ``fs tools round-trip within the allowed workspace, refuse a path outside it, and read an image as an Image part``
                testCase
                    "fs_edit replaces a unique snippet; refuses outside ToolAccess; honest on not-found and non-unique"
                    ``fs_edit replaces a unique snippet; refuses outside ToolAccess; honest on not-found and non-unique``
                testCase
                    "fs_read offset/limit returns a 1-based line slice; absent reads the whole file"
                    ``fs_read offset/limit returns a 1-based line slice; absent reads the whole file``
                testCase
                    "fs_read slice preserves CRLF so a multi-line snippet still round-trips through fs_edit"
                    ``fs_read slice preserves CRLF so a multi-line snippet still round-trips through fs_edit``
                unixCase
                    "run executes a shell command via bash -lc (unconfined — sandbox set aside), sequences, and refuses bad args; provisioning warns it is unconfined"
                    ``run executes a shell command via bash -lc (unconfined — sandbox set aside), sequences, and refuses bad args; provisioning warns it is unconfined``
                testCase
                    "run is NOT registered without the unconfined opt-in"
                    ``run is NOT registered without the unconfined opt-in``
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
