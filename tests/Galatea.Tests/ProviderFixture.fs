module internal Galatea.Tests.ProviderFixture

open System
open System.IO
open System.Net
open Expecto
open Galatea
open Galatea.Engine
open Galatea.Engine.JsonPrimitives
open Galatea.Tests.EngineFixture

let accept (server: HttpListener) =
    server.GetContextAsync().WaitAsync(TimeSpan.FromSeconds 5.)

let readBody (ctx: HttpListenerContext) =
    task {
        use reader = new StreamReader(ctx.Request.InputStream)
        return! reader.ReadToEndAsync()
    }

let reply (ctx: HttpListenerContext) status mime body =
    let data = bytes body
    ctx.Response.ContentType <- mime
    ctx.Response.StatusCode <- status
    ctx.Response.ContentLength64 <- int64 data.Length
    ctx.Response.Close(data, false)

let credentials path issuer client subject expires =
    Config.ensurePrivateDir (Path.GetDirectoryName(path: string) |> nonNull)

    let data =
        writeBytes (fun w ->
            str w "issuer" issuer
            str w "client_id" client
            str w "subject" subject
            str w "access_token" "access"
            str w "refresh_token" "single-use"
            str w "id_token" "old"
            number w "expires_at" expires
            strings w "scopes" [ "chatgpt.tokens.use.direct" ])

    UnixFileStatus.atomicWrite path false (fun stream -> stream.Write data)

let getPath (ctx: HttpListenerContext) = (nonNull ctx.Request.Url).PathAndQuery

let equalHeader (ctx: HttpListenerContext) (name: string) expected =
    Expect.equal (ctx.Request.Headers[name] |> Option.ofObj) (Some expected) name
