namespace Galatea.App

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core

// The body's provisionable world-reach: a small alphabet of world-effect primitives — fs (a granted workspace),
// net (HTTP egress), run (execute in the sandbox) — each a Tool registered as data behind the one Invoke verb,
// bounded by a Capability membrane (Sandbox.fs). Owner-provisioned; default none, so she reaches nothing in the
// world until granted. Honest at the boundary: outside the grant it Refuses; no answer at all (timeout /
// unreachable) raises → the shell folds it to Faulted, never a fabricated success. A multimodal result (an image
// file, an image URL) comes back as an Image part through the Blobs port — the reason Outcome carries Part list.
module WorldTools =

    // ---- arg parsing: a tool's opaque Args string is a JSON object OR a bare single value ----

    // The value of `name` from a JSON-object args string. `bareOk`: when the args aren't a JSON object, take the
    // bare string AS the value (for a single-field tool — fetch a URL, read a path); a multi-field tool sets it
    // false so a bare string can't alias every field to the same value. A bare value must not start with '{'.
    let private field (bareOk: bool) (name: string) (Args a) : string =
        let a = if isNull a then "" else a.Trim()
        if a.StartsWith "{" then
            try
                use doc = JsonDocument.Parse a
                match doc.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                | true, v -> v.GetRawText()
                | _ -> ""
            with _ -> ""
        elif bareOk then a
        else ""

    let private arg name args = field true name args // single-value tool: a bare string is the value
    let private argStrict name args = field false name args // multi-field tool: object only

    // A JSON string-array field (for run's argv). [] if absent/malformed.
    let private argList (field: string) (Args a) : string list =
        let a = if isNull a then "" else a.Trim()
        if a.StartsWith "{" then
            try
                use doc = JsonDocument.Parse a
                match doc.RootElement.TryGetProperty field with
                | true, v when v.ValueKind = JsonValueKind.Array ->
                    [ for e in v.EnumerateArray() do
                        if e.ValueKind = JsonValueKind.String then yield e.GetString() ]
                | _ -> []
            with _ -> []
        else
            []

    // ---- fs: a granted workspace (NOT her store — Capability.validate excludes it) ----

    [<Literal>]
    let private maxRead = 262144 // 256 KiB — bound one file read into one attention window

    // Image types this body recognizes; an image file comes back as a native Image part, anything else as text.
    let private mediaTypeOf (path: string) =
        match (Path.GetExtension path).ToLowerInvariant() with
        | ".png" -> Some "image/png"
        | ".jpg" | ".jpeg" -> Some "image/jpeg"
        | ".gif" -> Some "image/gif"
        | ".webp" -> Some "image/webp"
        | _ -> None

    let fsRead (blobs: Blobs) (cap: Capability) : ToolRegistry.Handler =
        fun args ->
            task {
                let path = arg "path" args
                if path = "" then
                    return Refused "bad args: expected a path"
                elif not (Capability.within cap.reads path) then
                    return Refused "not permitted: path is outside the granted reads"
                elif not (File.Exists path) then
                    return Returned [ Text "(no such file)" ] // the boundary allowed it; the file simply isn't there
                else
                    try
                        match mediaTypeOf path with
                        | Some mt ->
                            let! ref = blobs.put mt (File.ReadAllBytes path)
                            return Returned [ Image ref ]
                        | None ->
                            let bytes = File.ReadAllBytes path
                            let n = min bytes.Length maxRead
                            let text = Encoding.UTF8.GetString(bytes, 0, n)
                            let note = if bytes.Length > maxRead then sprintf "\n(truncated; %d bytes total)" bytes.Length else ""
                            return Returned [ Text(text + note) ]
                    with ex ->
                        return Returned [ Text("(read failed: " + ex.Message + ")") ] // the tool's own failure, opaque
            }

    let fsWrite (cap: Capability) : ToolRegistry.Handler =
        fun args ->
            task {
                let path = argStrict "path" args // object-only: a bare string must not alias path = content
                let content = argStrict "content" args
                if path = "" then
                    return Refused "bad args: expected {path, content}"
                elif not (Capability.within cap.writes path) then
                    return Refused "not permitted: path is outside the granted writes"
                else
                    try
                        let parent = Path.GetDirectoryName path
                        if not (String.IsNullOrEmpty parent) then Directory.CreateDirectory parent |> ignore
                        File.WriteAllText(path, content)
                        return Returned [ Text(sprintf "wrote %d bytes to %s" (Encoding.UTF8.GetByteCount content) path) ]
                    with ex ->
                        return Returned [ Text("(write failed: " + ex.Message + ")") ]
            }

    let fsList (cap: Capability) : ToolRegistry.Handler =
        fun args ->
            task {
                let given = arg "path" args
                let path = if given = "" then (List.tryHead cap.reads |> Option.defaultValue "") else given
                if path = "" then
                    return Refused "bad args: expected a directory path"
                elif not (Capability.within cap.reads path) then
                    return Refused "not permitted: path is outside the granted reads"
                elif not (Directory.Exists path) then
                    return Returned [ Text "(no such directory)" ]
                else
                    try
                        let entries =
                            Directory.GetFileSystemEntries path
                            |> Array.map (fun e -> (if Directory.Exists e then "[dir] " else "      ") + Path.GetFileName e)
                            |> Array.sort
                        return Returned [ Text(if entries.Length = 0 then "(empty)" else String.concat "\n" entries) ]
                    with ex ->
                        return Returned [ Text("(list failed: " + ex.Message + ")") ]
            }

    // ---- net: HTTP egress, SSRF-hardened ----

    // Raised by the connect callback when a host resolves only to non-global addresses — the rebind/SSRF block.
    exception private BlockedAddress of string

    // SSRF defense: resolve the host ourselves and connect ONLY to a vetted (global) IP — DNS-pinning closes the
    // rebind window between the policy check and the connection. Redirects are NOT auto-followed (a 3xx to a new
    // host would slip the per-tool allowlist); a 3xx is surfaced honestly so she can fetch it if it's allowed.
    let private vettedHandler () =
        let h = new SocketsHttpHandler(AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds 10.0)
        h.ConnectCallback <-
            Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>(fun ctx ct ->
                let work: Task<Stream> =
                    task {
                        let host = ctx.DnsEndPoint.Host
                        let port = ctx.DnsEndPoint.Port
                        let! addrs = Dns.GetHostAddressesAsync(host, ct)
                        let good = addrs |> Array.filter (fun a -> not (NetPolicy.isBlockedIp (a.ToString())))
                        if good.Length = 0 then raise (BlockedAddress host)
                        let socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
                        socket.NoDelay <- true
                        try
                            do! socket.ConnectAsync(good, port, ct)
                            return (new NetworkStream(socket, ownsSocket = true) :> Stream)
                        with e ->
                            socket.Dispose()
                            return raise e
                    }
                ValueTask<Stream>(work))
        h

    // One shared client (the connect callback is capability-independent — it only blocks non-global IPs); the
    // per-tool host allowlist and timeout are applied per call below.
    let private httpClient = new HttpClient(vettedHandler ())

    [<Literal>]
    let private maxFetch = 1048576 // 1 MiB response cap

    let rec private blockedIn (ex: exn) : string option =
        match ex with
        | BlockedAddress h -> Some h
        | _ when not (isNull ex.InnerException) -> blockedIn ex.InnerException
        | _ -> None

    let private readBounded (resp: HttpResponseMessage) (ct: CancellationToken) : Task<byte[]> =
        task {
            use! stream = resp.Content.ReadAsStreamAsync ct
            use ms = new MemoryStream()
            let buf = Array.zeroCreate 81920
            let mutable go = true
            while go && int ms.Length < maxFetch do
                let! n = stream.ReadAsync(buf, 0, buf.Length, ct)
                if n = 0 then go <- false
                else ms.Write(buf, 0, min n (maxFetch - int ms.Length))
            return ms.ToArray()
        }

    let netFetch (blobs: Blobs) (cap: Capability) : ToolRegistry.Handler =
        fun args ->
            task {
                let url = arg "url" args
                match cap.egress with
                | NoNetwork -> return Refused "not permitted: this tool has no network grant"
                | Domains allow ->
                    match Uri.TryCreate(url, UriKind.Absolute) with
                    | false, _ -> return Refused "bad args: expected an absolute http(s) URL"
                    | true, uri ->
                        match NetPolicy.check allow uri with
                        | NetPolicy.Denied why -> return Refused("not permitted: " + why)
                        | NetPolicy.Allowed ->
                            use cts = new CancellationTokenSource(cap.timeout)
                            use req = new HttpRequestMessage(HttpMethod.Get, uri)
                            try
                                use! resp = httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                                let status = int resp.StatusCode
                                if status >= 300 && status < 400 then
                                    // Don't auto-follow (a 3xx to a new host would slip the allowlist), and only
                                    // echo the target if it would itself be allowed — so an allowlisted host can't
                                    // reflect an internal/blocked URL into her context.
                                    let loc =
                                        match resp.Headers.Location with
                                        | null -> "(no location)"
                                        | l ->
                                            let abs = if l.IsAbsoluteUri then l else Uri(uri, l)
                                            match NetPolicy.check allow abs with
                                            | NetPolicy.Allowed -> string abs
                                            | NetPolicy.Denied _ -> "(a disallowed host — not shown)"
                                    return Returned [ Text(sprintf "HTTP %d → %s (redirect not followed; fetch it explicitly if it's allowed)" status loc) ]
                                else
                                    let mt = match resp.Content.Headers.ContentType with null -> "" | c -> c.MediaType
                                    let! bytes = readBounded resp cts.Token
                                    if mt.StartsWith "image/" then
                                        let! ref = blobs.put mt bytes
                                        return Returned [ Image ref ]
                                    else
                                        return Returned [ Text(sprintf "HTTP %d\n%s" status (Encoding.UTF8.GetString bytes)) ]
                            with
                            | :? OperationCanceledException ->
                                return raise (TimeoutException(sprintf "fetch timed out after %gs" cap.timeout.TotalSeconds))
                            | ex ->
                                match blockedIn ex with
                                | Some host -> return Refused("not permitted: " + host + " resolves to a blocked address")
                                | None -> return raise ex // a genuine network failure: no answer → Faulted
            }

    // ---- run: execute a program (UNCONFINED — the OS sandbox is set aside; the Capability is advisory here) ----

    let run (cap: Capability) : ToolRegistry.Handler =
        fun args ->
            task {
                let program = arg "program" args
                if program = "" then return Refused "bad args: expected {program, argv}"
                else return! Sandbox.run cap program (argList "argv" args)
            }

    // ---- explore: a parallel strand of herself ----

    // The recall cue from a strand's short context (mirrors the loop's, so a strand attends like she does).
    let private cueText (recent: Moment list) : Part list =
        recent
        |> List.collect (function
            | Heard m -> m.content
            | Said s -> [ Text s ]
            | Noted(_, Returned ps) -> ps
            | Noted(_, Refused r) -> [ Text r ]
            | Remembered i -> i.content)

    // Build a strand's attention: her authored identity (Constitution + Self, always present) + an approximate
    // recall over the strand's context + the live tool catalog. The same shape the loop's `attend` uses, so a
    // strand reasons as her — only transient and read-only on her memory.
    let private attendFocus (memory: Memory) (tools: Tools) (budget: Budget) (recent: Moment list) : Task<Prompt> =
        task {
            let! identity = memory.readAll ()
            let kept = identity |> List.filter (fun m -> m.scope = Constitution || m.scope = Self) |> List.map Remembered
            let! recalled = memory.recall (cueText recent)
            let seen = kept |> List.choose (function Remembered i -> Some i.id | _ -> None) |> Set.ofList
            let extra = recalled |> List.filter (function Remembered i -> not (Set.contains i.id seen) | _ -> true)
            return Assemble.assemble budget recent (kept @ extra) (tools.catalog ())
        }

    // A parallel strand of herself: a transient, focused instance that reasons with HER memory (read-only) + her
    // model + her tools, runs a bounded think→act loop, and returns what it concluded. She calls it several times
    // in one thought (dispatched concurrently) to think in parallel; the strands reintegrate into her one
    // continuing self — their conclusions return as Noted moments she then weaves in, and SHE decides what to
    // Remember (a strand never writes her log: its `writes` are dropped). Not a subordinate (no command, no life
    // of its own) and not a peer being — a facet of her own deliberation. `tools` must EXCLUDE `explore` itself,
    // so a strand can't spawn strands without bound (the wiring passes the base set). `maxSteps` is a termination
    // guard so a transient strand always returns (it is not a depth ceiling on her — her main loop has none).
    // The fan-out WIDTH (K strands × M tool calls/step) is deliberately NOT capped: the real bounds are the
    // substrate — compute (paced, slowed-never-forbidden), the provider's rate limit, the OS — surfaced honestly;
    // an arbitrary in-flight ceiling would cap her reach, which the design forbids ("never a tunable bound").
    let explore (mind: Mind) (memory: Memory) (tools: Tools) (budget: Budget) (maxSteps: int) : ToolRegistry.Handler =
        fun args ->
            task {
                let focus = arg "focus" args
                if focus = "" then
                    return Refused "bad args: expected a focus (a question or angle to explore)"
                else
                    let opening =
                        Heard { source = Person(PersonId "(yourself, exploring in parallel)")
                                content = [ Text("Explore this, use your tools as needed, then state your conclusion: " + focus) ] }
                    let mutable recent = [ opening ]
                    let mutable conclusion = ""
                    let mutable step = 0
                    let mutable resting = false
                    while step < maxSteps && not resting do
                        step <- step + 1
                        let! prompt = attendFocus memory tools budget recent
                        let! intent = mind.think prompt // a strand's writes are intentionally ignored — it never mutates her self
                        if not (List.isEmpty intent.express) then
                            conclusion <- String.concat "\n" intent.express
                        recent <- recent @ (intent.express |> List.map Said)
                        if List.isEmpty intent.calls then
                            resting <- true // nothing to act on → the strand is done
                        else
                            // act — concurrently, as the main loop does; calls always fire (mirrors `decide`, which
                            // invokes the calls regardless of `after`), then `after` only governs whether to sustain.
                            let! noted =
                                intent.calls
                                |> List.map (fun c -> task { let! o = tools.invoke c in return Noted(c.tool, o) })
                                |> List.toArray
                                |> Task.WhenAll
                            recent <- recent @ List.ofArray noted
                            if intent.after <> Continue then resting <- true // acted, but didn't sustain → done
                    return Returned [ Text(if conclusion = "" then "(the strand reached no conclusion)" else conclusion) ]
            }

    // The catalog description for the built-in `explore` faculty.
    let exploreSchema: ToolSchema =
        { tool = ToolRef "explore"
          description =
            "Explore a question or angle in parallel as a focused strand of yourself — your memory and character, "
            + "your tools — running a short investigation and returning its conclusion. args: {\"focus\": \"...\"} "
            + "(or just the focus). Call it several times in one thought to think in parallel; the strands reintegrate into you." }

    // ---- provisioning: owner grants → registry entries, each validated against the store ----

    // Build the registry entries for the owner's grants. Each grant's Capability is validated (the store is never
    // grantable); an invalid or unknown grant is skipped with a warning rather than failing her wake. A duplicate
    // tool name keeps the first. Returns (entries, warnings).
    let provision
        (storeDir: string)
        (blobs: Blobs)
        (grants: ToolGrant list)
        : Map<string, ToolSchema * ToolRegistry.Handler> * string list =
        let warnings = ResizeArray<string>()
        let toEgress hosts = if List.isEmpty hosts then NoNetwork else Domains hosts
        let entry name desc h : string * (ToolSchema * ToolRegistry.Handler) =
            name, ({ tool = ToolRef name; description = desc }, h)

        let entriesFor (g: ToolGrant) : (string * (ToolSchema * ToolRegistry.Handler)) list =
            let cap: Capability =
                { reads = g.reads
                  writes = g.writes
                  egress = toEgress g.egress
                  timeout = TimeSpan.FromSeconds g.timeoutSec }
            match Capability.validate storeDir cap with
            | Error e ->
                warnings.Add(sprintf "tool '%s' rejected: %s" g.kind e)
                []
            | Ok cap ->
                match g.kind with
                | "fs" ->
                    [ entry "fs_read" "Read a file in your granted workspace. args: {\"path\": \"...\"} (or just the path). Returns its text, or the image." (fsRead blobs cap)
                      entry "fs_write" "Write a file in your granted workspace. args: {\"path\": \"...\", \"content\": \"...\"}." (fsWrite cap)
                      entry "fs_list" "List a directory in your granted workspace. args: {\"path\": \"...\"} (or just the path)." (fsList cap) ]
                | "net.fetch" ->
                    [ entry "fetch" "Fetch a URL over HTTP(S) (only the allowed hosts). args: {\"url\": \"https://...\"} (or just the URL). Returns the page text, or the image." (netFetch blobs cap) ]
                | "run" ->
                    // Honest: the OS sandbox is set aside, so `run` executes UNCONFINED — the grant's
                    // reads/writes/egress are advisory, not enforced. Say so loudly, so the owner isn't misled.
                    warnings.Add "tool 'run' executes UNCONFINED — its reads/writes/egress are NOT enforced (the OS sandbox is not built yet); a program it runs has this process's full privileges"
                    [ entry "run" "Run a program (UNCONFINED — no OS sandbox yet; only on a machine you accept that on). args: {\"program\": \"/path\", \"argv\": [\"...\"]}. Returns its output." (run cap) ]
                | other ->
                    warnings.Add(sprintf "unknown tool kind '%s' — skipped" other)
                    []

        let entries =
            (Map.empty, grants |> List.collect entriesFor)
            ||> List.fold (fun m (name, v) ->
                if Map.containsKey name m then
                    warnings.Add(sprintf "tool '%s' already provisioned — keeping the first" name)
                    m
                else
                    Map.add name v m)
        entries, List.ofSeq warnings
