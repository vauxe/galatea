namespace Galatea.Engine

open System
open System.Net
open System.Threading
open System.Threading.Tasks

[<NoEquality; NoComparison>]
type WebFetchRequest =
    {
        url: string
        timeoutMs: int option
        maxInlineBytes: int
        filesDir: string option
        allowedHost: (Uri -> bool) option
    }

[<NoComparison>]
type WebFetchResult =
    {
        finalUri: Uri
        statusCode: int
        content: string
        truncated: bool
        spillId: string option
    }

module Web =
    val isAllowedPublicIp: ip: IPAddress -> bool
    val isHostAllowlisted: allowlist: string list -> uri: Uri -> bool
    val sanitizeUri: rawUrl: string -> Result<Uri, string>
    val resolveRedirect: current: Uri -> location: string -> Result<Uri, string>

    val internal fetchWith:
        ipValidator: (IPAddress -> bool) ->
        request: WebFetchRequest ->
        ct: CancellationToken ->
            Task<Result<WebFetchResult, string>>

    val fetch: request: WebFetchRequest -> ct: CancellationToken -> Task<Result<WebFetchResult, string>>
