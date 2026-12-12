namespace Galatea.App.Tools

open System
open System.Collections.Generic
open System.Text
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.App.Providers
open Galatea.Protocol

module internal McpHttpSettings =
    let private require path message condition = check condition (path + " " + message)

    let private withinUtf8 maximum (value: string) =
        try
            Utf8.byteCount value <= maximum
        with :? EncoderFallbackException ->
            false

    let validateHeaderValue path (value: string) =
        require
            path
            "must contain no control characters and fit within 16384 UTF-8 bytes."
            (withinUtf8 16_384 value && not (Seq.exists Char.IsControl value))

    let private validateFilePath path file =
        ApiKeyStore.normalizePath file
        |> Result.map ignore
        |> Result.mapError (fun message -> path + " " + message)

    let private validateCredential environmentName path source =
        match source with
        | CredentialSource.Environment name ->
            require path "needs one environment name or absolute token-file path." (environmentName name)
        | CredentialSource.File file -> validateFilePath (path + ".file") file

    let private reservedHeaders =
        HashSet<string>(
            [
                "Host"
                "Allow"
                "Expires"
                "Last-Modified"
                "Transfer-Encoding"
                "Connection"
                "Proxy-Authorization"
                "Upgrade"
                "TE"
                "Trailer"
            ],
            StringComparer.OrdinalIgnoreCase
        )

    let private validHeaderName (value: string) =
        value.Length >= 1
        && value.Length <= 128
        && Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || "!#$%&'*+-.^_`|~".Contains c) value

    let private validateHeaders environmentName authenticated path (headers: McpHeaderDto list) =
        result {
            do! require path "must contain at most 32 headers." (headers.Length <= 32)

            let names = HashSet<string>(StringComparer.OrdinalIgnoreCase)

            for index, header in List.indexed headers do
                let entry = $"{path}[{index}]"
                let name = entry + ".name"

                do! require name "must be an HTTP token of 1 to 128 ASCII characters." (validHeaderName header.name)

                do! require name "duplicates an earlier header name." (names.Add header.name)

                do!
                    require
                        name
                        "is reserved for the HTTP transport or configured authentication."
                        (not (reservedHeaders.Contains header.name)
                         && not (header.name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                         && (not authenticated
                             || not (String.Equals(header.name, "Authorization", StringComparison.OrdinalIgnoreCase))))

                match header.value with
                | McpHeaderValueDto.Value value -> do! validateHeaderValue (entry + ".value") value
                | McpHeaderValueDto.Environment name ->
                    do! require (entry + ".env") "must name an environment variable." (environmentName name)
                | McpHeaderValueDto.File file -> do! validateFilePath (entry + ".file") file
        }

    let validate environmentName path auth headers =
        result {
            for source in Option.toList auth do
                do! validateCredential environmentName (path + ".auth") source

            do! validateHeaders environmentName auth.IsSome (path + ".headers") headers
        }
