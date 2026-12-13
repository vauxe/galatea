module Galatea.Tests.WebTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Engine
open Galatea.Tests.EngineFixture

let private validators =
    testList
        "unit.web"
        [
            test "rejects special IPv4 ranges, including the edges of partial octets" {
                for ip in
                    [
                        "0.0.0.0"
                        "0.255.255.255"
                        "10.0.0.1"
                        "10.255.255.255"
                        "100.64.0.1"
                        "100.127.255.255"
                        "127.0.0.1"
                        "127.255.255.255"
                        "169.254.169.254"
                        "172.16.0.1"
                        "172.31.255.255"
                        "192.0.0.8"
                        "192.0.2.99"
                        "192.88.99.10"
                        "192.168.1.1"
                        "198.18.0.1"
                        "198.19.255.255"
                        "198.51.100.1"
                        "203.0.113.1"
                        "224.0.0.1"
                        "239.255.255.255"
                        "240.0.0.1"
                        "255.255.255.255"
                    ] do
                    Expect.isFalse (Web.isAllowedPublicIp (IPAddress.Parse ip)) ip
            }
            test "rejects IPv6 unspecified, mapped, scoped, transition, documentation and special ranges" {
                for ip in
                    [
                        "::"
                        "::1"
                        "::8.8.8.8"
                        "::ffff:127.0.0.1"
                        "::ffff:10.0.0.1"
                        "::ffff:8.8.8.8"
                        "64:ff9b::127.0.0.1"
                        "64:ff9b:1::1"
                        "2001::1"
                        "2001:0:ffff::"
                        "2001:2::1"
                        "2001:2:0:ffff::"
                        "2001:10::1"
                        "2001:1f::1"
                        "2001:20::1"
                        "2001:2f::1"
                        "2001:db8::1"
                        "2002:7f00:0001::1"
                        "3fff:fff::1"
                        "4000::1"
                        "fc00::1"
                        "fd00::1"
                        "fe80::1"
                        "ff02::1"
                        "2606:4700::1%3"
                    ] do
                    Expect.isFalse (Web.isAllowedPublicIp (IPAddress.Parse ip)) ip
            }
            test "accepts public unicast including neighbors outside reserved prefixes" {
                for ip in
                    [
                        "1.1.1.1"
                        "8.8.8.8"
                        "93.184.216.34"
                        "100.63.255.255"
                        "100.128.0.1"
                        "172.15.255.255"
                        "172.32.0.1"
                        "198.20.0.1"
                        "223.255.255.254"
                        "2606:4700:4700::1111"
                        "2001:2:1::1"
                        "2001:30::1"
                    ] do
                    Expect.isTrue (Web.isAllowedPublicIp (IPAddress.Parse ip)) ip
            }
            test "matches exact hosts and dotted suffixes on label boundaries" {
                let allowed host =
                    Web.isHostAllowlisted [ "Example.ORG"; ".test.org" ] (Uri $"https://{host}/")

                for host in [ "EXAMPLE.org"; "a.TEST.org"; "a.b.test.org" ] do
                    Expect.isTrue (allowed host) host

                for host in
                    [
                        "a.example.org"
                        "eviltest.org"
                        "test.org"
                        "test.org.evil"
                        "example.org@evil.org"
                    ] do
                    Expect.isFalse (allowed host) host
            }
            test "host auto-approval requires HTTP(S) and a nonempty normalized host and entry" {
                let allowed = Web.isHostAllowlisted [ ""; "."; "..."; "example.org."; ".test.org." ]
                Expect.isTrue (allowed (Uri "http://example.org/")) "trailing dot on entry"
                Expect.isTrue (allowed (Uri "https://sub.test.org./")) "dots on suffix and host"
                Expect.isFalse (allowed (Uri "https://other.org./")) "dot-only entries"
                Expect.isFalse (allowed (Uri "file:///etc/passwd")) "hostless URI"
                Expect.isFalse (allowed (Uri "ftp://example.org/")) "non-HTTP scheme"
                Expect.isFalse (allowed (Uri("", UriKind.Relative))) "empty URI"
                Expect.isFalse (allowed (Uri(".", UriKind.Relative))) "relative URI"
            }
            test "sanitizes every hop and forbids scheme changes to weaker transports" {
                let first = Web.sanitizeUri "https://user:pass@example.org:444/a/b?c=1" |> ok
                Expect.equal first.AbsoluteUri "https://example.org:444/a/b?c=1" "no credentials"
                let relative = Web.resolveRedirect first "../file" |> ok
                Expect.equal relative.AbsoluteUri "https://example.org:444/file" "relative"

                for location in [ "https://user:pw@other.org/"; "//user:pw@other.org/" ] do
                    let uri = Web.resolveRedirect first location |> ok
                    Expect.equal uri.AbsoluteUri "https://other.org/" "no userinfo"

                for url in [ "file:///tmp/file"; "ftp://example.org/file"; "data:text/plain,test" ] do
                    Expect.isError (Web.sanitizeUri url) url
                    Expect.isError (Web.resolveRedirect first url) url

                Expect.isError (Web.resolveRedirect first "http://example.org") "downgrade"
                Expect.isOk (Web.resolveRedirect (Uri "http://example.org") "https://example.org") "upgrade"
            }
        ]

let private request url =
    {
        url = url
        timeoutMs = Some 5000
        maxInlineBytes = 8192
        filesDir = None
        allowedHost = None
    }

let private ct = CancellationToken.None

let private fetch req =
    Web.fetchWith IPAddress.IsLoopback req ct

let private accept (listener: HttpListener) =
    listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds 3.)

let private redirect (context: HttpListenerContext) target =
    context.Response.StatusCode <- 302
    context.Response.RedirectLocation <- target
    context.Response.Close()

let private proxyTest =
    testCaseTask "ignores proxy, strips credentials, drops cookies and revalidates each hop"
    <| fun () ->
        task {
            let listener, url = LoopbackHttp.listenHttp ()
            use server = listener
            let saved = HttpClient.DefaultProxy
            let previous = Environment.GetEnvironmentVariable "HTTP_PROXY"

            try
                let proxy = "http://127.0.0.1:1/"
                Environment.SetEnvironmentVariable("HTTP_PROXY", proxy)

                HttpClient.DefaultProxy <-
                    { new IWebProxy with
                        member _.IsBypassed _ = false
                        member _.GetProxy _ = Uri proxy

                        member _.Credentials
                            with get () = null
                            and set _ = ()
                    }

                let mutable validations = 0

                let validate ip =
                    Interlocked.Increment &validations |> ignore
                    IPAddress.IsLoopback ip

                let withAuth (s: string) =
                    s.Replace("http://", "http://user:pass@")

                let work = Web.fetchWith validate (request (withAuth url + "start")) ct
                let! first = accept server
                Expect.isNull first.Request.Headers["Authorization"] "initial userinfo"
                first.Response.Headers.Add("Set-Cookie", "session=private; Path=/")
                redirect first "next"
                let! second = accept server
                Expect.isNull second.Request.Headers["Cookie"] "no cookies"
                Expect.equal second.Request.RawUrl "/next" "relative redirect"
                redirect second (withAuth url + "end")
                let! last = accept server
                Expect.isNull last.Request.Headers["Authorization"] "redirect userinfo"
                last.Response.Close(bytes "body", true)
                let! result = work
                let r = ok result
                Expect.equal (r.content, r.statusCode) ("body", 200) "body"
                Expect.equal r.finalUri.AbsoluteUri (url + "end") "clean final URL"
                Expect.equal validations 3 "three IP checks"
            finally
                Environment.SetEnvironmentVariable("HTTP_PROXY", previous)
                HttpClient.DefaultProxy <- saved
        }
    |> testSequenced

let private http =
    testList
        "integration.web"
        [
            testCaseTask "public fetch refuses loopback before sending HTTP"
            <| fun () ->
                task {
                    let listener, url = LoopbackHttp.listenHttp ()
                    use _server = listener
                    let! result = Web.fetch (request url) ct

                    match result with
                    | Ok _ -> failtest "loopback allowed"
                    | Error reason -> Expect.stringContains reason "non-public" "IP policy"
                }
            proxyTest
            testCaseTask "public fetch reports an unresolvable DNS name as an error"
            <| fun () ->
                task {
                    let! result = Web.fetch (request "https://galatea-nxdomain.invalid./") ct
                    Expect.isError result "NXDOMAIN"
                }
            testCaseTask "host allowlist stops a later redirect before connecting to the new host"
            <| fun () ->
                task {
                    let listener, url = LoopbackHttp.listenHttp ()
                    use server = listener

                    let req =
                        { request url with
                            allowedHost = Some(Web.isHostAllowlisted [ "127.0.0.1" ])
                        }

                    let work = fetch req
                    let! first = accept server
                    redirect first "/within"
                    let! next = accept server
                    redirect next (url.Replace("127.0.0.1", "localhost") + "outside")
                    let! result = work
                    Expect.equal result (Error "Host is not allowlisted.") "refuse host change after allowed hop"
                }
            testCaseTask "refuses after five redirects"
            <| fun () ->
                task {
                    let listener, url = LoopbackHttp.listenHttp ()
                    use server = listener
                    let work = fetch (request url)

                    for i in 1..6 do
                        let! ctx = accept server
                        redirect ctx $"/{i}"

                    let! result = work
                    Expect.equal result (Error "Too many redirects.") "five followups only"
                }
            testCaseTask "redirect cannot override IP validation or switch scheme"
            <| fun () ->
                task {
                    let listener, url = LoopbackHttp.listenHttp ()
                    use server = listener

                    for target in [ "file:///tmp/secret"; "http://192.0.2.1/" ] do
                        let work = fetch (request url)
                        let! ctx = accept server
                        redirect ctx target
                        let! result = work
                        Expect.isError result target
                }
            testCaseTask "stalled response body observes the same deadline as headers"
            <| fun () ->
                task {
                    let listener, url = LoopbackHttp.listenHttp ()
                    use server = listener

                    let work =
                        fetch
                            { request url with
                                timeoutMs = Some 400
                            }

                    let! ctx = accept server
                    ctx.Response.SendChunked <- true
                    do! ctx.Response.OutputStream.WriteAsync(ReadOnlyMemory("x"B))
                    let! result = work.WaitAsync(TimeSpan.FromSeconds 3.)
                    Expect.equal result (Error "Fetch timed out.") "body timeout"
                }
            testCaseTask "inline previews keep complete UTF-8 characters within the byte budget"
            <| fun () ->
                task {
                    let listener, url = LoopbackHttp.listenHttp ()
                    use server = listener

                    for limit, expected in [ 0, ""; 4, "a"; 5, "a🌱" ] do
                        let work =
                            fetch
                                { request url with
                                    maxInlineBytes = limit
                                }

                        let! ctx = accept server
                        ctx.Response.Close(bytes "a🌱b", true)
                        let! result = work
                        let r = ok result
                        Expect.equal r.content expected "only complete characters"
                        Expect.isTrue r.truncated "preview"
                }
            testCaseTask "accepts exactly 2 MiB and publishes full bytes when inline cap is exceeded"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let listener, url = LoopbackHttp.listenHttp ()
                    use server = listener
                    let files = dir.Path "files"

                    let work =
                        fetch
                            { request url with
                                filesDir = Some files
                                maxInlineBytes = 17
                            }

                    let! ctx = accept server
                    let body = Array.create (2 * 1024 * 1024) 97uy
                    ctx.Response.Close(body, false)
                    let! result = work
                    let r = ok result
                    Expect.equal r.content (String('a', 17)) "inline"
                    Expect.isTrue r.truncated "preview"
                    let path = Path.Combine(files, r.spillId.Value)
                    Expect.equal (mode path) 0o600 "private"
                    Expect.isTrue (body.AsSpan().SequenceEqual(File.ReadAllBytes path)) "complete"
                }
            testCaseTask "caps fixed and chunked responses without publishing partial files"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let listener, url = LoopbackHttp.listenHttp ()
                    use server = listener

                    for chunked in [ true; false ] do
                        let work =
                            fetch
                                { request url with
                                    filesDir = Some dir.Root
                                }

                        let! ctx = accept server
                        let size = 2 * 1024 * 1024 + 1

                        if chunked then
                            ctx.Response.SendChunked <- true
                            do! ctx.Response.OutputStream.WriteAsync(ReadOnlyMemory(Array.zeroCreate<byte> size))
                            ctx.Response.Close()
                        else
                            ctx.Response.ContentLength64 <- int64 size
                            do! ctx.Response.OutputStream.WriteAsync(ReadOnlyMemory("x"B))

                        let! result = work
                        Expect.equal result (Error "Response exceeds 2 MiB.") "hard limit"
                        Expect.isEmpty (Directory.GetFiles dir.Root) "no partial publication"
                }
        ]

let tests = testList "web" [ validators; http ]
