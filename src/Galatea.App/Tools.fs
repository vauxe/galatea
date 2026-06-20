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
                    // The OS sandbox is not built, so `run` cannot be confined IN-PROCESS — a spawned program has
                    // this process's full privileges and can reach her store, voiding the whole membrane. So it is
                    // OFF by default and registers ONLY on an explicit `unconfined: true` opt-in (the owner, on
                    // their own hardware, accepting arbitrary code execution). Default: skipped, never a silent gun.
                    if not g.unconfined then
                        warnings.Add "tool 'run' skipped — it cannot be confined in-process (no OS sandbox yet); set \"unconfined\": true to register it anyway, only on a machine where you accept arbitrary code execution that can reach her store"
                        []
                    else
                        warnings.Add "tool 'run' registered UNCONFINED (you opted in) — its reads/writes/egress are NOT enforced; a program it runs has this process's full privileges and can reach her store"
                        [ entry "run" "Run a program (UNCONFINED — no OS sandbox; the owner opted in). args: {\"program\": \"/path\", \"argv\": [\"...\"]}. Returns its output." (run cap) ]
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
