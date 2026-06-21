namespace Galatea.App

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Core

// The membrane between her and the world: one capability = the world-effects a tool may reach. Not a judge of
// her intent — a bound on effects, enforced by mechanism. Her substrate is never grantable; egress default-deny.
type Egress =
    | NoNetwork
    | Domains of string list // exact host or "*.suffix"

type Capability =
    { reads: string list     // directories the tool may read
      writes: string list     // directories the tool may write (default: a fresh scratch dir)
      egress: Egress
      timeout: TimeSpan }

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module Capability =

    let scratchOnly (scratch: string) : Capability =
        { reads = [ scratch ]; writes = [ scratch ]; egress = NoNetwork; timeout = TimeSpan.FromSeconds 30.0 }

    // A real path: resolve EVERY component's symlinks (not just the leaf), so a path through a symlinked
    // intermediate directory (e.g. work/peek → store) canonicalizes to its true target. Path.GetFullPath resolves
    // `..` but no symlinks; resolving only the leaf (the old bug) misses an intermediate-dir link that escapes a
    // grant into the store. Resolve the parent first (recursively), then the leaf's own link chain. A path that
    // doesn't exist yet (a file about to be written) keeps its real, resolved parent.
    let rec private canon (p: string) : string =
        let full = Path.GetFullPath p
        match Path.GetDirectoryName full with
        | null | "" -> full // a root (e.g. "/")
        | parent ->
            let realParent = canon parent
            let combined = Path.Combine(realParent, Path.GetFileName full)
            // resolve the leaf's whole link chain (returnFinalTarget = true) whether it's a dir or a file link.
            let resolved =
                try
                    let di = DirectoryInfo combined
                    if di.Exists then (match di.ResolveLinkTarget true with null -> None | t -> Some t.FullName)
                    else
                        let fi = FileInfo combined
                        if fi.Exists then (match fi.ResolveLinkTarget true with null -> None | t -> Some t.FullName)
                        else None
                with _ -> None
            match resolved with
            | Some target -> canon target // re-normalize the resolved target (firmlinks, intermediate links) for a consistent realpath; a final target is never itself a link, so this terminates
            | None -> combined

    // Path comparison: case-insensitive on macOS/Windows (whose default filesystems are), case-sensitive on Linux.
    // So the store guard never misses a case-variant of the store on a case-insensitive FS, and a grant never
    // widens to a differently-cased sibling on a case-sensitive one. Both directions stay fail-closed.
    let private pathCmp =
        if RuntimeInformation.IsOSPlatform OSPlatform.Linux then StringComparison.Ordinal else StringComparison.OrdinalIgnoreCase

    let private eq (a: string) (b: string) = String.Equals(a, b, pathCmp)

    // `p` is strictly under `root` (root's subtree, not root itself). Don't double the separator when root is the
    // filesystem root "/" (else the prefix "//" matches nothing and a "/" grant would be silently accepted-but-inert).
    let private under (root: string) (p: string) =
        let sep = string Path.DirectorySeparatorChar
        let prefix = if root.EndsWith sep then root else root + sep
        p.StartsWith(prefix, pathCmp)

    // True if `path` canonicalizes to one of `roots` or somewhere under it (symlinks fully resolved). The fs
    // primitives use this to keep a tool inside its granted reads/writes — the same canonicalization `validate`
    // uses, so the store (already excluded from any grant) stays unreachable even through an intermediate link.
    let within (roots: string list) (path: string) : bool =
        let p = canon path
        roots |> List.exists (fun r -> let r = canon r in eq p r || under r p)

    // Reject a capability that would let a tool reach the being's own store — her ledger/seed/seal are never
    // grantable (the irreversible/identity edge that does not move). Rejects the store, anything under it, and
    // any ancestor that would contain it — after fully resolving symlinks and case.
    let validate (storeDir: string) (cap: Capability) : Result<Capability, string> =
        let store = canon storeDir
        let touchesStore (p: string) =
            let q = canon p
            eq q store || under store q || under q store
        if (cap.reads @ cap.writes) |> List.exists touchesStore then
            Error "capability must not name the being's store"
        else
            Ok cap

// Egress policy: a default-deny allowlist + a pure IP classifier (ported from openclaw net-policy/ip.ts) so a
// host that resolves into a private/loopback/metadata range can't be reached. Fail-closed on anything unparsed.
module NetPolicy =

    type Decision =
        | Allowed
        | Denied of string

    // True for non-global IPs we must never let a tool reach: loopback/private/link-local/CGNAT/benchmark/
    // multicast/reserved (v4) and loopback/link-local/ULA/multicast (v6), incl. IPv4-mapped IPv6.
    let rec isBlockedIp (s: string) : bool =
        match IPAddress.TryParse s with
        | false, _ -> true // unparseable → fail-closed
        | true, ip ->
            let b = ip.GetAddressBytes()
            if b.Length = 4 then
                let o0, o1 = int b.[0], int b.[1]
                o0 = 0 // 0.0.0.0/8
                || o0 = 10 // private
                || o0 = 127 // loopback
                || (o0 = 169 && o1 = 254) // link-local (incl. 169.254.169.254 metadata)
                || (o0 = 172 && o1 >= 16 && o1 <= 31) // private
                || (o0 = 192 && o1 = 168) // private
                || (o0 = 100 && o1 >= 64 && o1 <= 127) // CGNAT 100.64/10 (incl. 100.100.100.200 metadata)
                || (o0 = 198 && (o1 = 18 || o1 = 19)) // benchmark 198.18/15
                || o0 >= 224 // multicast / reserved / broadcast
            elif b.Length = 16 then
                // IPv4-mapped ::ffff:a.b.c.d — classify the embedded v4.
                let mappedV4 = (b.[0..9] |> Array.forall ((=) 0uy)) && b.[10] = 0xffuy && b.[11] = 0xffuy
                if mappedV4 then
                    isBlockedIp (IPAddress(b.[12..15]).ToString())
                else
                    let b0, b1 = int b.[0], int b.[1]
                    // transition forms that tunnel a v4 — classify the embedded address (NAT64, 6to4) or block (Teredo)
                    let nat64 = b0 = 0x00 && b1 = 0x64 && int b.[2] = 0xff && int b.[3] = 0x9b && (b.[4..11] |> Array.forall ((=) 0uy)) // 64:ff9b::/96
                    let sixToFour = b0 = 0x20 && b1 = 0x02 // 2002::/16
                    let teredo = b0 = 0x20 && b1 = 0x01 && b.[2] = 0uy && b.[3] = 0uy // 2001:0000::/32
                    if nat64 then isBlockedIp (IPAddress(b.[12..15]).ToString())
                    elif sixToFour then isBlockedIp (IPAddress(b.[2..5]).ToString())
                    elif teredo then true
                    else
                        IPAddress.IsLoopback ip // ::1
                        || (b |> Array.forall ((=) 0uy)) // ::
                        || b0 = 0xff // multicast ff00::/8
                        || (b0 = 0xfe && (b1 &&& 0xc0) = 0x80) // link-local fe80::/10
                        || (b0 &&& 0xfe) = 0xfc // unique-local fc00::/7
            else
                true

    let private hostAllowed (allow: string list) (host: string) =
        allow
        |> List.exists (fun a ->
            if a.StartsWith "*." then
                host.EndsWith(a.Substring 1, StringComparison.OrdinalIgnoreCase) // ".example.com"
                || String.Equals(host, a.Substring 2, StringComparison.OrdinalIgnoreCase) // bare apex
            else
                String.Equals(host, a, StringComparison.OrdinalIgnoreCase))

    // Pre-DNS check: http(s) only; host in the allowlist; a literal-IP host not in a blocked range.
    let check (allow: string list) (uri: Uri) : Decision =
        if uri.Scheme <> Uri.UriSchemeHttp && uri.Scheme <> Uri.UriSchemeHttps then
            Denied("scheme not allowed: " + uri.Scheme)
        else
            let host = uri.Host
            match IPAddress.TryParse host with
            | true, _ when isBlockedIp host -> Denied("blocked address: " + host)
            | _ -> if hostAllowed allow host then Allowed else Denied("host not in allowlist: " + host)

    // The post-DNS rebind defense is not a separate list-check here — it lives in net.fetch's connect callback
    // (WorldTools), which re-resolves the host and connects ONLY to a vetted global IP via `isBlockedIp`, pinning
    // the connection so a host can't resolve public at check time and private at connect time.

// Runs an external program for the `run` tool. The OS sandbox (Seatbelt/bwrap) that would confine it to the
// Capability's reads/writes/egress is SET ASIDE for now (built when load-bearing), so `run` executes UNCONFINED —
// the program has this process's full privileges; the Capability's fs/egress are advisory here, not enforced
// (`run` is owner-provisioned and the owner is warned at startup). When an OS backend returns, `run` becomes
// `backend wraps argv`, enforcing the Capability — the seam is this module and the unchanged `Capability` type.
module Sandbox =

    let private firstLine (s: string) =
        match s.Split('\n') |> Array.tryHead with
        | Some l -> l.Trim()
        | None -> ""

    // A nonzero exit whose stderr smells like an OS sandbox/permission denial → an honest Refused, not a
    // (still-untrusted) Returned. Best-effort heuristic, as codex's is.
    let private looksDenied (stderr: string) =
        let s = stderr.ToLowerInvariant()
        [ "operation not permitted"; "permission denied"; "read-only file system"; "sandbox"; "seccomp"; "landlock" ]
        |> List.exists s.Contains

    let private killQuietly (p: Process) = try p.Kill true with _ -> ()

    // Run a program to completion, mapping its result to an honest Outcome. A timeout is no honest answer (raises →
    // the shell folds it to Faulted); a launch failure is a Refused; a nonzero exit is the tool's own opaque
    // failure (Returned). When an OS sandbox backend returns, it prepends a launcher to the argv here.
    let run (cap: Capability) (program: string) (argv: string list) : Task<Outcome> =
        task {
            try
                let psi = ProcessStartInfo(program, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)
                for a in argv do psi.ArgumentList.Add a
                use proc = new Process(StartInfo = psi)
                proc.Start() |> ignore
                let outT = proc.StandardOutput.ReadToEndAsync()
                let errT = proc.StandardError.ReadToEndAsync()
                use cts = new CancellationTokenSource(cap.timeout)
                let! timedOut =
                    task {
                        try
                            do! proc.WaitForExitAsync cts.Token
                            return false
                        with :? OperationCanceledException -> return true
                    }
                if timedOut then
                    killQuietly proc
                    let! _ = outT // draining the abandoned pipes also waits out the (killed) tree's death
                    let! _ = errT
                    // a timeout is no honest answer (not a boundary refusal): raise → the shell folds it to Faulted.
                    return raise (TimeoutException(sprintf "timed out after %gs" cap.timeout.TotalSeconds))
                else
                    let! out = outT
                    let! err = errT
                    if proc.ExitCode = 0 then return Returned [ Text out ]
                    elif looksDenied err then return Refused("not permitted: " + firstLine err)
                    else return Returned [ Text(sprintf "exit %d: %s%s" proc.ExitCode out err) ] // the tool's own failure, opaque
            with
            | :? TimeoutException as ex -> return raise ex // no answer → Faulted, never a fabricated Refused/Returned
            | ex -> return Refused("could not run: " + ex.Message)
        }

    // ---- background (async) run: start a program, return a handle, poll later; never outlives her ----
    //
    // A long task shouldn't freeze her cognition. `startBackground` spawns detached and returns immediately with a
    // handle; `pollBackground` reports its status + drained output; `shutdownRuns` kills any survivor when she rests
    // or ceases (a background task never outlives her — symmetric with the MCP clients). Process-global: there is one
    // being per process, so the registry is the process's. Output is drained continuously (else a full pipe buffer
    // would block the child) into a bounded buffer. (Interrupt-one and durable cross-restart tracking are named
    // Honest-limits, built when load-bearing — a background run does not survive a restart.)

    [<Literal>]
    let private maxBgOutput = 262144 // 256 KiB — bound the captured output to one attention window

    type private BgRun = { proc: Process; output: StringBuilder; gate: obj }

    let private bgRuns = System.Collections.Concurrent.ConcurrentDictionary<string, BgRun>()

    let startBackground (program: string) (argv: string list) : Outcome =
        try
            let psi = ProcessStartInfo(program, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)
            for a in argv do psi.ArgumentList.Add a
            let bg = { proc = new Process(StartInfo = psi); output = StringBuilder(); gate = obj () }
            let append (s: string) = // OutputDataReceived fires on a threadpool thread → guard the buffer
                if not (isNull s) then lock bg.gate (fun () -> if bg.output.Length < maxBgOutput then bg.output.AppendLine s |> ignore)
            bg.proc.OutputDataReceived.Add(fun e -> append e.Data)
            bg.proc.ErrorDataReceived.Add(fun e -> append e.Data)
            bg.proc.Start() |> ignore
            bg.proc.BeginOutputReadLine()
            bg.proc.BeginErrorReadLine()
            let handle = Guid.NewGuid().ToString("N").Substring(0, 8)
            bgRuns.[handle] <- bg
            Returned [ Text(sprintf "started in the background (handle: %s) — use run_poll with this handle to check on it" handle) ]
        with ex ->
            Refused("could not run: " + ex.Message)

    let pollBackground (handle: string) : Outcome =
        if handle = "" then
            Refused "bad args: expected {handle}"
        else
            match bgRuns.TryGetValue handle with
            | false, _ -> Returned [ Text "(no such run handle — it may have finished and been cleared, or never existed)" ]
            | true, bg ->
                // HasExited is the authoritative, thread-safe terminal check (no cross-thread flag). On exit, block on
                // the parameterless WaitForExit FIRST — it returns only once the async readers have flushed the pipes,
                // so the captured output is complete; reading before it can drop the trailing output (a dishonest
                // "exited" with a truncated tail). The process has already exited, so this returns near-instantly.
                if bg.proc.HasExited then
                    (try bg.proc.WaitForExit() with _ -> ())
                    let out = lock bg.gate (fun () -> bg.output.ToString())
                    let code = bg.proc.ExitCode
                    bgRuns.TryRemove handle |> ignore // a finished run is reported once, then cleared
                    (try bg.proc.Dispose() with _ -> ())
                    Returned [ Text(sprintf "exited %d:\n%s" code out) ]
                else
                    let out = lock bg.gate (fun () -> bg.output.ToString())
                    Returned [ Text(sprintf "still running:\n%s" out) ]

    // Kill every surviving background run — called when the loop ends, so no spawned task outlives her.
    let shutdownRuns () =
        for kv in bgRuns do
            (try kv.Value.proc.Kill true with _ -> ())
            (try kv.Value.proc.Dispose() with _ -> ())
        bgRuns.Clear()
