namespace Galatea.Engine

open System
open System.Net.Http
open System.Threading
open System.Threading.Tasks

[<NoEquality; NoComparison>]
type ChatGptAuthOptions =
    {
        home: string
        authFile: string option
        issuer: string
        handler: HttpMessageHandler option
        clock: unit -> DateTimeOffset
    }

[<NoEquality; NoComparison>]
type ChatGptAuthSession =
    {
        authorize: CancellationToken -> Task<Result<string, string>>
        accountDigest: string
    }

module ChatGptAuth =
    val options: home: string -> authFile: string option -> ChatGptAuthOptions
    val internal resource: string

    type internal CallbackError =
        | Denied
        | InvalidCallback

    val internal callback:
        state: string -> client: string option -> query: string -> Result<string * string, CallbackError>

    val internal verifyIdentity:
        opts: ChatGptAuthOptions ->
        keys: byte[] ->
        client: string ->
        nonce: string option ->
        token: string ->
            Result<string, string>

    val login:
        opts: ChatGptAuthOptions -> showUrl: (string -> unit) -> ct: CancellationToken -> Task<Result<string, string>>

    val status: opts: ChatGptAuthOptions -> ct: CancellationToken -> Task<Result<string option, string>>
    /// Returns true if there was no remote token or revocation was confirmed.
    val logout: opts: ChatGptAuthOptions -> ct: CancellationToken -> Task<Result<bool, string>>
    val activate: opts: ChatGptAuthOptions -> ct: CancellationToken -> Task<Result<ChatGptAuthSession, string>>
