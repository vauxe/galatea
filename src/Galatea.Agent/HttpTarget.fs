namespace Galatea.Agent

open System
open System.Net
open System.Net.Sockets
open System.Text.RegularExpressions

/// Canonical HTTP endpoints shared by static rules and web_fetch redirect checks.
module HttpTarget =
    let private parseIp (host: string) =
        match IPAddress.TryParse(host.Trim('[', ']').TrimEnd('.')) with
        | true, NonNull ip -> Some ip
        | _ -> None

    let hostName (uri: Uri) =
        match parseIp uri.IdnHost with
        | Some ip when ip.IsIPv4MappedToIPv6 -> ip.MapToIPv4().ToString()
        | Some ip when ip.AddressFamily = AddressFamily.InterNetworkV6 -> "[" + ip.ToString() + "]"
        | Some ip -> ip.ToString()
        | None -> uri.IdnHost.ToLowerInvariant().TrimEnd('.')

    let private validHostSpelling (authority: string) (uri: Uri) =
        let rawHost =
            if authority.StartsWith '[' then
                authority.Substring(0, authority.IndexOf(']') + 1)
            else
                let port = authority.IndexOf ':'
                if port < 0 then authority else authority.Substring(0, port)

        match parseIp rawHost, parseIp uri.IdnHost with
        | None, None ->
            uri.HostNameType <> UriHostNameType.IPv4
            && uri.HostNameType <> UriHostNameType.IPv6
        | Some ip, Some parsed when ip.Equals parsed && ip.AddressFamily = AddressFamily.InterNetworkV6 ->
            rawHost.StartsWith '['
            && not ip.IsIPv4MappedToIPv6
            && not (rawHost.Contains '%')
        | Some ip, Some parsed when ip.Equals parsed -> rawHost = ip.ToString()
        | _ -> false

    let tryParse (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, NonNull uri when
            (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps)
            && value.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase)
            && not (String.IsNullOrEmpty uri.IdnHost)
            && uri.UserInfo = ""
            ->
            // Uri normalizes empty user information away. Check the original authority too.
            let start = uri.Scheme.Length + 3
            let ending = value.IndexOfAny([| '/'; '?'; '#' |], start)

            let authority =
                if ending < 0 then
                    value.Substring start
                else
                    value.Substring(start, ending - start)

            if
                authority <> ""
                && not (
                    authority.Contains '@'
                    || authority.Contains '\\'
                    || Seq.exists Char.IsWhiteSpace authority
                )
                && hostName uri <> ""
                && validHostSpelling authority uri
            then
                Some uri
            else
                None
        | _ -> None

    let private repeatedSlashes =
        Regex("/{2,}", RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant)

    let private urlPath (uri: Uri) =
        repeatedSlashes.Replace(uri.AbsolutePath, "/")

    let internal matches (matchPath: string -> string -> bool) (pattern: string) (url: string) =
        let scheme, rest =
            if pattern.StartsWith("https://", StringComparison.OrdinalIgnoreCase) then
                "https", pattern.Substring 8
            elif pattern.StartsWith("http://", StringComparison.OrdinalIgnoreCase) then
                "http", pattern.Substring 7
            else
                "", pattern

        let slash = rest.IndexOf '/'
        let authority = if slash < 0 then rest else rest.Substring(0, slash)

        let hasWildcard =
            authority = "*" || authority.StartsWith("*:", StringComparison.Ordinal)

        let subdomain = authority.StartsWith("*.", StringComparison.Ordinal)

        let authorityPattern =
            if hasWildcard then
                "example.invalid" + authority.Substring 1
            elif subdomain then
                authority.Substring 2
            else
                authority

        match tryParse url with
        | Some uri when
            (scheme = "" || scheme = uri.Scheme)
            && authorityPattern <> ""
            && not (
                authorityPattern.Contains '*'
                || authorityPattern.IndexOfAny([| '?'; '#'; '%' |]) >= 0
            )
            && not (authorityPattern.EndsWith ':')
            ->
            match tryParse (uri.Scheme + "://" + authorityPattern) with
            | Some parsed ->
                let host = hostName uri
                let expected = hostName parsed

                let hostMatches =
                    hasWildcard
                    || (if subdomain then
                            host.EndsWith("." + expected, StringComparison.Ordinal)
                        else
                            host = expected)

                hostMatches
                && uri.Port = parsed.Port
                && (slash < 0
                    || matchPath (repeatedSlashes.Replace(rest.Substring slash, "/")) (urlPath uri))
            | None -> false
        | _ -> false
