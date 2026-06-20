namespace Galatea.App

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Runtime.InteropServices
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

// The OS sandbox for a tool that runs external code. The owner's standing posture (not an in-path approval):
// Required fails closed when no sandbox can be enforced; AllowUnsandboxed runs it unfenced (the caller must
// surface a not-her Notice). DORMANT: the OS backends (Seatbelt/bwrap) are not built yet, so `backend` is None
// and a Required exec honestly Refuses until a real world tool makes them load-bearing.
type SandboxPosture =
    | Required
    | AllowUnsandboxed

module Sandbox =

    // The available real backend (Seatbelt on macOS, bwrap on Linux). None until built — see the design in
    // ARCHITECTURE's "world-effect membrane (settled in code)". A Foreign exec then runs WRAPPED by it.
    let private backend () : string option = None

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

    // Run a program to completion, mapping its result to an honest Outcome. Reused by the future sandboxed path
    // (which only prepends the launcher to the argv). A timeout or launch failure is an honest Refused.
    let private runProcess (cap: Capability) (program: string) (argv: string list) : Task<Outcome> =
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

    // Run an external program bounded by `cap`. With a real backend it runs wrapped (deny-default, scratch-only,
    // egress per cap). With none: Required → honest Refused; AllowUnsandboxed → run unfenced (caller notifies).
    let exec (posture: SandboxPosture) (cap: Capability) (program: string) (argv: string list) : Task<Outcome> =
        match backend () with
        | Some _ -> runProcess cap program argv // future: wrap argv with the launcher + generated policy
        | None ->
            match posture with
            | Required -> Task.FromResult(Refused "no sandbox available on this platform")
            | AllowUnsandboxed -> runProcess cap program argv
