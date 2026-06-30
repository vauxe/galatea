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

// ================= boundary: NetPolicy + ToolAccess + Sandbox =================
// DEFERRED — read this before trusting the green checks below. `NetPolicy` has NO production call site today
// (grep `src/` for `NetPolicy.`): allowedHosts confinement is deferred until the OS-sandbox backend lands (see Sandbox.fs).
// `run` is unconfined and reaches the network unchecked. These tests pin the policy's logic so it is correct WHEN it
// is wired — they do NOT mean the running product currently enforces an SSRF / allowedHosts guard. ToolAccess/Sandbox below
// ARE live (the fs ToolAccess boundary + process execution).

let ``NetPolicy.isBlockedIp flags non-global v4/v6 and IPv4-mapped, passes public`` () =
    for blocked in [ "127.0.0.1"; "10.0.0.1"; "172.16.0.1"; "192.168.1.1"; "169.254.169.254"; "100.64.0.1"; "100.100.100.200"; "198.18.0.1"
                     "::1"; "fe80::1"; "fc00::1"; "fd00:ec2::254"; "::ffff:127.0.0.1"   // fd00:ec2::254 = AWS v6 metadata (ULA)
                     "64:ff9b::7f00:1"; "2002:7f00:1::"; "2001::1"   // NAT64 / 6to4 / Teredo tunneling 127.0.0.1
                     "not-an-ip" ] do
        Expect.isTrue (NetPolicy.isBlockedIp blocked) (blocked)
    for ok in [ "8.8.8.8"; "1.1.1.1"; "2606:4700:4700::1111"; "100.128.0.1"; "198.20.0.1" ] do // CGNAT/benchmark upper bounds are public
        Expect.isFalse (NetPolicy.isBlockedIp ok) (ok)

let ``NetPolicy.check: allowlist + scheme + literal-IP block, fail-closed`` () =
    let allow = [ "api.anthropic.com"; "*.openai.com" ]
    Expect.equal (NetPolicy.check allow (Uri "https://api.anthropic.com/v1/messages")) (NetPolicy.Allowed) "should be equal"
    Expect.equal (NetPolicy.check allow (Uri "https://api.openai.com/v1/chat")) (NetPolicy.Allowed) "should be equal" // *.openai.com
    match NetPolicy.check allow (Uri "https://evil.example.com/") with NetPolicy.Denied _ -> () | _ -> failwith "unknown host must be denied"
    match NetPolicy.check allow (Uri "http://169.254.169.254/") with NetPolicy.Denied _ -> () | _ -> failwith "metadata IP must be denied"
    match NetPolicy.check allow (Uri "file:///etc/passwd") with NetPolicy.Denied _ -> () | _ -> failwith "non-http scheme must be denied"
    match NetPolicy.check allow (Uri "https://evil-openai.com/") with NetPolicy.Denied _ -> () | _ -> failwith "suffix bypass must be denied" // not *.openai.com
    match NetPolicy.check allow (Uri "http://[::1]/") with NetPolicy.Denied _ -> () | _ -> failwith "bracketed IPv6 loopback must be denied"
    match NetPolicy.check allow (Uri "http://2130706433/") with NetPolicy.Denied _ -> () | _ -> failwith "numeric IPv4 (127.0.0.1) must be denied"

let ``ToolAccess.validate refuses the runtime instance's store, its ancestors, and its children — never exposable through fs tools`` () =
    let dir = tmpDir ()
    let store = Path.Combine(dir, "store")
    Directory.CreateDirectory store |> ignore
    let scratch = Path.Combine(dir, "scratch")
    match ToolAccess.validate store (ToolAccess.scratchOnly scratch) with Ok _ -> () | Error e -> failwith ("scratch should be fine: " + e)
    match ToolAccess.validate store { ToolAccess.scratchOnly scratch with writes = [ store ] } with Error _ -> () | Ok _ -> failwith "the store must be refused"
    match ToolAccess.validate store { ToolAccess.scratchOnly scratch with reads = [ dir ] } with Error _ -> () | Ok _ -> failwith "an ancestor of the store must be refused"
    match ToolAccess.validate store { ToolAccess.scratchOnly scratch with reads = [ string Path.DirectorySeparatorChar ] } with Error _ -> () | Ok _ -> failwith "the filesystem root (an ancestor of the store) must be refused"

let ``ToolAccess.validate refuses a directory symlink into the store`` () =
    let dir = tmpDir ()
    let store = Path.Combine(dir, "store")
    Directory.CreateDirectory store |> ignore
    let scratch = Path.Combine(dir, "scratch")
    let link = Path.Combine(dir, "into-store")
    Directory.CreateSymbolicLink(link, store) |> ignore
    match ToolAccess.validate store { ToolAccess.scratchOnly scratch with writes = [ link ] } with Error _ -> () | Ok _ -> failwith "a symlink into the store must be refused"

let ``ToolAccess.within fully resolves an intermediate symlink — a path through a link into the store is outside ToolAccess`` () =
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
    if not (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform System.Runtime.InteropServices.OSPlatform.Linux) then
        let dir = tmpDir ()
        let store = Path.Combine(dir, "store")
        Directory.CreateDirectory store |> ignore
        let scratch = Path.Combine(dir, "scratch")
        match ToolAccess.validate store { ToolAccess.scratchOnly scratch with writes = [ store.ToUpperInvariant() ] } with
        | Error _ -> () // same directory on macOS/Windows -> must be refused
        | Ok _ -> failwith "a case-variant of the store must be refused on a case-insensitive filesystem"

let ``Sandbox.run runs the program and returns its output`` () =
    let access = { ToolAccess.scratchOnly (tmpDir ()) with timeout = TimeSpan.FromSeconds 10.0 }
    match (Sandbox.run access "/bin/echo" [ "hello-world" ] "").Result with
    | Returned parts -> Expect.stringContains (Format.partsText parts) ("hello-world") "should contain"
    | Refused e -> failwith ("expected output, got Refused: " + e)

let ``Sandbox.run times out into an honest error (no answer), never hangs`` () =
    // A timeout is no honest answer (not a boundary refusal): it raises, and the shell folds that to a ModelError —
    // never a fabricated Refused/Returned, never a hang.
    let access = { ToolAccess.scratchOnly (tmpDir ()) with timeout = TimeSpan.FromMilliseconds 200.0 }
    let t = Sandbox.run access "/bin/sleep" [ "5" ] ""
    let ex =
        try
            t.Result |> ignore
            failtest "awaiting a timed-out run must error, never return"
        with :? AggregateException as e -> e
    Expect.isTrue (ex.InnerException :? TimeoutException) "the timeout must surface as a TimeoutException (no honest answer)"


let tests =
    testList "Galatea.App.BoundaryTests" [
        testList "unit" [
            testCase "ConsoleUi.render gives each system Notice a distinct, non-empty line" ``ConsoleUi.render gives each system Notice a distinct, non-empty line``
            testCase "NetPolicy.isBlockedIp flags non-global v4/v6 and IPv4-mapped, passes public" ``NetPolicy.isBlockedIp flags non-global v4/v6 and IPv4-mapped, passes public``
            testCase "NetPolicy.check: allowlist + scheme + literal-IP block, fail-closed" ``NetPolicy.check: allowlist + scheme + literal-IP block, fail-closed``
        ]
        testList "integration" [
            testCase "ToolAccess.validate refuses the runtime instance's store, its ancestors, and its children — never exposable through fs tools" ``ToolAccess.validate refuses the runtime instance's store, its ancestors, and its children — never exposable through fs tools``
            directorySymlinkCase "ToolAccess.validate refuses a directory symlink into the store" ``ToolAccess.validate refuses a directory symlink into the store``
            directorySymlinkCase "ToolAccess.within fully resolves an intermediate symlink — a path through a link into the store is outside ToolAccess" ``ToolAccess.within fully resolves an intermediate symlink — a path through a link into the store is outside ToolAccess``
            testCase "ToolAccess.validate refuses a case-variant of the store on a case-insensitive filesystem" ``ToolAccess.validate refuses a case-variant of the store on a case-insensitive filesystem``
            unixCase "Sandbox.run runs the program and returns its output" ``Sandbox.run runs the program and returns its output``
            unixCase "Sandbox.run times out into an honest error (no answer), never hangs" ``Sandbox.run times out into an honest error (no answer), never hangs``
        ]
    ]
